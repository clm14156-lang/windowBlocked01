# 安装版本地文件级增量更新测试

测试目录：`D:\CodexLocalUpdateTest\windowBlocked01`。基线 `0.2.0`，目标 `0.2.1`。两者均为 Windows x64 自包含内部测试安装包，嵌入同一测试更新公钥和本地更新目录，不使用正式安装包服务器。

本机最终实测已完成升级；结果和未覆盖范围见 `InstalledLocalUpdateTestReport.md`，交付目录内为 `TEST-REPORT.md`。

## 产物

- `packages\FocusTime-Setup-0.2.0-win-x64-unsigned-test.exe`
- `packages\FocusTime-Setup-0.2.1-win-x64-unsigned-test.exe`
- `packages\test-signing-public.pem`
- `feed\latest.json`
- `feed\0.2.1\manifest.json`、`manifest.sig`、`files` 和整包兜底 `installer.exe`
- `packages\Get-InstalledUpdateSnapshot.ps1`：只读数据库、版本和服务快照。
- `packages\Test-InstalledUpdateFiles.ps1`：验证更新清单签名，逐文件校验实际安装内容。
- `packages\Compare-InstalledUpdateSnapshots.ps1`：比较更新前后全部数据库表的行数与内容摘要。

测试私钥保留在受限的 `keys` 目录，不在安装包、更新目录或交付包目录中。安装包本身没有正式 Windows 代码签名，文件更新清单使用 RSA-PSS/SHA-256 测试签名。

## 配置

测试安装包编译进 `LocalUpdateSource` 的目录是 `D:\CodexLocalUpdateTest\windowBlocked01\feed`，从安装目录或快捷方式启动即可检查更新，无需开发启动脚本和公钥环境变量。

账号 API 使用 `http://127.0.0.1:5099/` 作为离线占位；本轮不启动账号服务器，不登录、不测试会员和云同步。界面的离线提示不影响本地更新。

内部测试打包新增参数：

```powershell
-UnsignedTestBuild -SkipMembershipServerCheck `
-UpdatePublicKeyFile '<测试公钥文件>' `
-LocalUpdateDirectory 'D:\CodexLocalUpdateTest\windowBlocked01\feed' `
-WorkDirectory '<空间充足的构建目录>'
```

正式构建拒绝 `LocalUpdateDirectory`，并忽略开发更新源环境变量。`WorkDirectory` 仅改变生成物位置；清理生成物前仍检查路径边界。

## 复测步骤

1. 先备份本地数据。若当前已安装 `0.2.1`，通过正常卸载流程移除测试版，再安装基线；版本防降级不允许直接以 `0.2.0` 覆盖 `0.2.1`。卸载保留 `%ProgramData%\FocusApp` 数据。
2. 安装 `0.2.0` 到受保护目录 `C:\Program Files\FocusApp`，不要选择用户卷部署，否则会使用完整安装包兜底。确认注册版本 `0.2.0`、`FocusAppService` 使用 `LocalSystem`。
   如需复测实际增量读取量，保持客户端退出，在与客户端相同的 Windows 用户下归档旧更新缓存：

   ```powershell
   $cache = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'FocusApp\Updates'
   if (Test-Path -LiteralPath $cache) {
     Rename-Item -LiteralPath $cache -NewName ('Updates.before-retest-' + [DateTime]::Now.ToString('yyyyMMdd-HHmmss'))
   }
   ```

   缓存未归档时，合法内容块会再次复用，下载字节数可能小于首次测试。
3. 从安装目录或桌面快捷方式启动。基线主页标题为“准备开始专注”。在自定义时长中添加并选择“5 分钟”，作为不依赖登录的非空设置样本。
4. 保存更新前快照。以管理员身份打开 PowerShell 7，在产物目录执行：

   ```powershell
   .\Get-InstalledUpdateSnapshot.ps1 -OutputFile '..\evidence\before-retest.json'
   ```

5. 点击右上角更新按钮，确认发现 `v0.2.1`，点击“下载更新”。检查 `%LocalAppData%\FocusApp\Updates\staging\<本次目录>\preparation.json`：`fullInstaller` 应为 `false`；暂存目录不应出现 `installer.exe`。下载缓存与暂存使用完整文件，不使用二进制补丁。
6. 等待“更新已准备好”，点击一次“安装更新”；按钮随后禁用并显示“正在安装”。若系统出现 UAC，由操作者手动确认。不要手动再次启动程序，以免混淆自动启动验证。
7. 观察旧 Desktop、Agent 退出，维护结束后程序自动出现。目标主页标题应为“本地增量更新已完成”；关于页和卸载记录应为 `0.2.1`。
8. 核验实际文件及数据：

   ```powershell
   .\Test-InstalledUpdateFiles.ps1 `
     -ManifestPath '..\feed\0.2.1\manifest.json' `
     -PublicKeyFile '.\test-signing-public.pem' `
     -OutputFile '..\evidence\files-after-retest.json'
   .\Get-InstalledUpdateSnapshot.ps1 -OutputFile '..\evidence\after-retest.json'
   .\Compare-InstalledUpdateSnapshots.ps1 `
     -BeforeFile '..\evidence\before-retest.json' `
     -AfterFile '..\evidence\after-retest.json' `
     -OutputFile '..\evidence\data-comparison-retest.json'
   Get-Service FocusAppService
   ```

9. 比较两个快照中各数据库表的行数和行内容摘要，尤其是 `duration_presets`、`app_settings`、`website_rules`。快照不输出业务记录明文；运行中的数据库通过 SQLite 只读事务读取，不直接哈希被占用的数据库文件。

## 本轮验收边界

实际系统信息、最终结果和日志位于测试目录 `evidence`，以最终报告为准。不得把编译通过、下载成功或事务启动当作安装成功。

本轮离线未登录，开始专注会要求登录，因此没有新建专注记录。非空数据保留样本采用实际已有的网站规则，以及通过安装版界面添加的 5 分钟时长设置。不能据此宣称已覆盖非空专注记录、任务、跨账户登录或云同步。

实际测试发现并修正：

- 维护退出需先等待 Desktop 保存关闭，再请求 Agent 退出，避免重复退出请求竞态。
- Windows PowerShell 5.1 的维护脚本必须重置为自身模块目录，避免继承 PowerShell 7 的模块路径。
- 只负责文件和进程协调的独立宿主使用 `FocusTime.UpdateHost.exe`；它不打开业务数据库。原有针对 Service、Desktop、Agent 的停机检查保持不变。
- 下载进度回调与最终状态更新串行化，丢弃过期回调，避免覆盖“准备好”或错误提示。
- 更新事务根目录保持私有；复用的安装维护目录允许普通用户只读，所有后代仍拒绝不可信账户写入，避免旧事务阻断下一次更新。业务数据目录权限校验不变。
- 安装入口启动后禁用再次操作；提权入口在复制文件前取得安装互斥锁，并将 preparing/staged 事务视为未完成，避免重复点击造成并发暂存和空间耗尽。

初始测试客户端使用管理员令牌启动以支持无人值守维护；不能把该测试报告为普通用户 UAC 确认流程已验证。正常更新后自动启动须通过新进程和新窗口单独确认。
