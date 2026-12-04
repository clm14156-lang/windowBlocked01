# 后端签链更新源

`PresignedUpdateSource` 实现现有 `IUpdateSource`。客户端先向后端申请临时下载链接，再直接从私有 COS 下载；现有 `UpdatePreparation` 的文件比较、RSA-PSS/SHA-256 验签、完整文件 SHA-256、内容缓存、暂存及完整安装包兜底继续使用。安装、维护、回滚代码没有改动。

## 发布配置

使用现有 `installer/Publish-Installer.ps1`，新增参数：

```powershell
-UpdateApiBaseUrl 'https://api.example.com/' `
-UpdatePublicKeyFile 'C:\release\update-public.pem'
```

上面域名仅为示例。这里填写后端根地址，适配器会追加 `api/v1/client-updates/`。公钥必须与后端登记版本的更新签名公钥一致，至少 RSA 3072 位；签名私钥不放入客户端。

打包器将 `apiBaseUrl` 和公钥写入原有嵌入式 `UpdateTrust.json`。`-UpdateApiBaseUrl` 与静态源 `-UpdateFeedUrl`、本地源 `-LocalUpdateDirectory` 互斥。旧静态源继续使用 `HttpUpdateSource`。仓库默认信任配置仍未填写正式服务器或正式公钥，因此不会自行启用线上更新。

正式构建仅接受 HTTPS，忽略开发环境覆盖。未签名开发构建可以使用回环 HTTP 做本地联调；不允许外部 HTTP，也不跳过 TLS 证书验证。

## 开发和本地测试

```powershell
$env:FOCUSTIME_UPDATE_API_BASE_URL = 'http://127.0.0.1:5080/'
$env:FOCUSTIME_UPDATE_PUBLIC_KEY = 'C:\test\update-public.pem'
```

原有 `FOCUSTIME_UPDATE_DIRECTORY` 与 `FOCUSTIME_UPDATE_PUBLIC_KEY` 本地源方式保持可用。开发配置中本地目录优先；切换到云端测试前先清除本地目录覆盖。正式构建不会接受这些环境变量。

云端身份包含后端根地址及可信 COS 位置，保存成功检查时间时仍与公钥一起计算身份哈希；切换后端不会误用另一个源的五天检查时间。临时 URL 不进入状态文件或内容缓存。

## 协议

- `GET api/v1/client-updates/latest?platform=win-x64&channel=stable`：返回原有 `version`、`manifest`、`signature`。
- `POST api/v1/client-updates/download-url`：提交 `download` 相对键及固定平台/通道，返回 `url`、`expiresAtUtc`。
- 接口使用独立 HTTP 客户端，不携带账号会话、会员凭证或 Cookie。
- 仅接受 HTTPS 下载，固定域名 `yinianshiguang-download-1258833567.cos.ap-chengdu.myqcloud.com`、前缀 `updates/stable/win-x64/`，路径必须与申请的相对键一致；禁止重定向和自动解压。
- 校验签名 URL 的 Host、600 秒时间区间及到期时间等协议字段。客户端不计算 COS HMAC，也不读取或保存 COS SecretKey。`q-ak` 是 COS 必需的 URL 参数，仅随内存中的临时链接使用。
- API JSON 上限 16 KiB，COS 错误正文上限 8 KiB。网络异常经过安全转换，不把响应正文、签名 URL 或内部异常写入桌面诊断。

后端必须使用与上述可信位置一致的配置。之前 COS 联调使用了独立测试前缀；该隔离副本与正式前缀不同，不应直接作为正式客户端的下载源。

## 重试和失败处理

| 情况 | 行为 |
| --- | --- |
| 链接已经到期或距到期不足 5 秒 | 有限重新申请；不会持久缓存链接 |
| COS 明确返回链接过期 | 最多换签一次，重新下载/续读 |
| COS 普通 403、封停或授权拒绝 | 立即停止，提示下载暂停；不反复签链、不绕过封停 |
| API/COS 429 | 遵守 `Retry-After` 的秒数或日期；最多 3 次，单次自动等待最多 30 秒；更长等待直接结束并记录实例内冷却时间，阻止立即连点 |
| 连接失败、超时、可重试 HTTP 408/500/502/503/504 | 有限退避；API 每请求最多 3 次，单文件最多 3 次连接尝试 |
| 下载中断、声明长度未读完 | 重新申请链接；已收到字节后用 Range/If-Range 续读，要求 206、正确 Content-Range、稳定总长度和 ETag |
| 续读返回 200、范围错误或对象变化 | 停止；不把重复/错误字节追加进更新文件 |
| 数据/清单/哈希无效 | 停止，沿用现有验证与临时文件清理；已完成且哈希正确的缓存供稍后重试复用 |
| 用户取消或关闭 | 取消请求和等待，释放响应流和 HTTP 客户端 |

请求及单次流读取使用 30 秒超时，沿用现有上层检查/准备取消范围。增量引擎继续以签名清单大小和 SHA-256 作为最终依据；下载续读不替代完整性校验。

## 自动化验证

```powershell
.\.dotnet\sdk-10.0.404\dotnet.exe test tests\FocusApp.Tests\FocusApp.Tests.csproj `
  --filter 'FullyQualifiedName~PresignedUpdate|FullyQualifiedName~SoftwareUpdate'
.\installer\tests\Test-UpdateProductionConfiguration.ps1
.\installer\tests\Test-StagedUpdateLifecycle.ps1
.\installer\tests\Test-MaintenanceFiles.ps1
```

新适配器测试位于 `installer/tests/PresignedUpdateSourceTests.cs` 与 `PresignedUpdateTestFixture.cs`，链接到既有测试项目。测试使用模拟 HTTP 处理器、测试 RSA 密钥及独立临时目录，验证后端合同、真实字节读取、续读、重试上限、403/429、异常脱敏及原引擎的缓存/验签/安装包兜底。安装维护和回滚脚本测试使用文件及服务替身，不操作真实 SCM、安装目录或用户数据库。

本轮没有重新部署后端、调用真实 COS 或执行真实安装升级。客户端真实 HTTPS 后端/COS 联测及安装版验收，应在后续配置正式更新源或专用匹配测试构建后进行。
