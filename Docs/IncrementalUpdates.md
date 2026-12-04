# 文件级增量更新

当前支持本地发布目录、HTTPS 静态源及后端签链的 COS 更新源。后端签链配置、重试及安全边界见 [后端签链更新源](PresignedUpdates.md)。尚未配置正式更新签名公钥或在线发布地址；未配置更新源时不显示更新提示点。

安装版本地测试包、打包配置及复测步骤见 [安装版本地更新测试](InstalledLocalUpdateTest.md)。内部测试包可用 `-LocalUpdateDirectory` 编译进本地源，无需开发启动脚本；正式包拒绝该参数。

## 流程与边界

`SoftwareUpdateViewModel` 在软件启动后后台检查，首次立即检查，此后仅在距离上次成功检查满 7 天的启动时检查；运行期间不轮询。右上角按钮只展示已发现的更新，无有效更新时图标折叠且不保留占位；关于页保留版本信息，移除手动检查。版本号和说明来自验签后的清单。专注进行中允许下载，安装需等待专注结束；维护入口还会通过现有客户端退出协议确认保存和退出，不强杀进程。

检查时间和签名清单保存在 `%LocalAppData%\FocusApp\Updates\state.json`，时间为 UTC。缓存按更新源地址和公钥隔离，恢复时重新验签；检查失败不更新时间，也不显示启动错误弹窗。详细实现和本轮验收范围见 [启动更新检查机制](StartupUpdateChecks.md)。

`IUpdateSource` 提供最新索引和文件读取；`LocalUpdateSource` 读取本地目录，`HttpUpdateSource` 使用同源 HTTPS、不跟随重定向。以后实际 API 的字段映射放在 HTTP 适配器中，公共流程无需依赖后端返回格式。

清单采用 RSA-PSS/SHA-256 签名，公钥至少 3072 位。完整目标文件表含组件、相对路径、大小、SHA-256、下载键；索引声明版本须与签名版本相同。平台固定为 win-x64，版本采用三段数字。拒绝重复路径、文件/目录冲突、Windows 特殊文件名、路径越界及重解析点。清单和下载均有大小限制。

客户端先比较本机文件哈希，只下载变化或缺失文件。已验证下载按内容哈希缓存；失败重试可复用已完成文件，未完成的单文件重新下载。它不是 HTTP 字节断点续传。完整目标文件集仍会在磁盘暂存，因此需要足够空间容纳暂存、缓存和安装备份。编译进程序集的资源变化会使整个程序集重新下载。

提权边界不信任客户端传入的模型或公钥。已安装 Service 使用包内公钥再次验签，将签名清单声明的文件复制进管理员私有事务目录并校验。维护程序从已安装的受保护 Service 复制独立运行副本，等待引导进程退出后执行，避免替换自己的运行文件。提权进程不接受开发环境公钥覆盖。

安装复用 `InstallerLifecycle.ps1` 的 Prepare、Verify、Install、Commit、Rollback，以及既有目录、会员信任和数据维护检查。新增 `ApplyStagedClient` 入口负责暂存客户端文件及新增文件回滚；成功后更新卸载记录版本并按原用户身份启动客户端。更新不会修改已配置的会员信任规则。

当前受保护目录安装支持文件级更新。既有“用户卷部署 + ClientRuntime”安装方式，以及清单要求更高更新器版本时，使用签名清单绑定的完整安装包兜底。首次从没有更新器的旧版过渡也需要完整安装包。没有完整包时明确失败，不报告安装成功。

更新事务保存在 `%ProgramData%\FocusApp.Updates\transactions\<id>`，包含私有 helper、清单、维护备份、`status.json` 和 `update.log`。文件替换过程异常会调用原有回滚；发生进程/断电中断且事务停留在 applying/recovering 时，下一次更新停止并要求恢复。管理员可使用该事务 helper 执行：

```powershell
& '<事务目录>\helper\FocusTime.UpdateHost.exe' --software-update recover '<事务目录>'
```

数据维护开始后可能已有数据库迁移/新写入，既有维护规则会保留数据并禁用异常服务，不能直接重启旧服务。这种情况应使用完整安装包修复。完整安装包自身中断也交由安装器修复。当前不自动清理历史事务，便于检查和恢复。

## 本地联调

使用 PowerShell 7.2+。先创建专用测试签名材料；默认输出在 Git 忽略的 `.verify` 下，私钥不进入客户端安装包。

```powershell
.\scripts\New-LocalUpdateFeed.ps1 -InitializeOnly
```

先发布并在隔离机器安装一个含更新器的基线版本，为现有打包参数额外传入：

```powershell
-UpdatePublicKeyFile '.verify\local-update-feed\test-signing-public.pem'
```

基线和目标版本须使用相同的公钥。下一版使用现有打包器发布，额外传入以下参数，可在完整安装包完成后自动发布签名文件更新：

```powershell
-UpdatePublicKeyFile '.verify\local-update-feed\test-signing-public.pem' `
-UpdateSigningKeyFile '.verify\local-update-feed\test-signing-private.pem' `
-UpdateFeedDirectory '.verify\local-update-feed\feed' `
-UpdateNotes '优化专注体验并修复问题'
```

也可针对已有最终发布载荷生成本地更新源：

```powershell
.\scripts\New-LocalUpdateFeed.ps1 `
  -ClientPayload '.codex-build\installer\payload' `
  -ServicePayload '.codex-build\installer\service-payload' `
  -Version '0.2.0' `
  -InstallerPath '.codex-build\installer\dist\FocusTime-Setup-0.2.0-win-x64-unsigned-test.exe'
```

版本目录发布后不可覆盖；所有文件和签名就绪后才原子替换 `latest.json`。不要将客户端目录与服务目录混用，也不要改写已经签名的文件。

开发/内部未签名客户端通过环境变量选择本地源：

```powershell
$env:FOCUSTIME_UPDATE_DIRECTORY = Join-Path $PWD '.verify\local-update-feed\feed'
$env:FOCUSTIME_UPDATE_PUBLIC_KEY = Join-Path $PWD '.verify\local-update-feed\test-signing-public.pem'
.\scripts\Start-FocusApp.ps1
```

开发目录可以验证检查、文件比较和下载；真正替换 Windows 服务的流程须使用安装版在隔离系统验证。提权入口只认编译进基线版本的公钥，因此仅设置环境变量不能改变安装版的提权信任。

## 后续接入安装包服务

正式打包增加 `-UpdateFeedUrl 'https://实际域名/updates/'` 和正式 `-UpdatePublicKeyFile`。正式构建忽略上述开发环境变量。签名私钥仅由发布端保管，与会员凭证签名密钥分开。

默认 HTTP 契约为：

```json
{"version":"0.2.0","manifest":"0.2.0/manifest.json","signature":"0.2.0/manifest.sig"}
```

`latest.json` 返回上述索引；清单与文件下载键相对更新根地址。后端可通过专用 HTTPS 静态文件目录提供这些产物。实际接口若采用其他路径、认证或对象存储签名 URL，调整 `HttpUpdateSource` 或新增 `IUpdateSource` 适配器，保留签名、大小和哈希约束。当前适配器不接受跨源跳转。

## 验证

```powershell
dotnet test tests/FocusApp.Tests/FocusApp.Tests.csproj --filter FullyQualifiedName~SoftwareUpdateTests
powershell -NoProfile -File installer/tests/Test-StagedUpdateLifecycle.ps1
powershell -NoProfile -File installer/tests/Test-MaintenanceFiles.ps1
powershell -NoProfile -File installer/tests/Test-MembershipInstallerRollback.ps1
powershell -NoProfile -File installer/tests/Test-UpdateProductionConfiguration.ps1
```

覆盖只下载变化文件、缓存重试、篡改拒绝、版本比较、路径校验、完整包兜底、专注期间延期安装、真实维护分支的文件替换与回滚。上述隔离测试不操作真实 SCM 或用户数据库。

本机安装版已完成一次 `0.2.0 → 0.2.1` 本地文件级升级，核验了真实文件替换、LocalSystem 服务、数据库保留和自动启动，见 [安装版实测报告](InstalledLocalUpdateTestReport.md)。该结果仅适用于报告中的管理员会话和测试系统；跨用户 UAC、不同 Windows 系统、断电恢复及正式服务器仍需另行验收。
