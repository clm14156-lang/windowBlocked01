# 专注时光 Windows 安装程序

在仓库根目录运行以下命令生成未签名的内部测试包。编译需要 `global.json` 固定的 .NET SDK 及 Inno Setup 7。

```powershell
.\installer\Publish-Installer.ps1 -Version 0.1.9 -UnsignedTestBuild -InnoCompiler 'C:\Program Files\Inno Setup 7\ISCC.exe'
```

固定输出目录为 `.codex-build\installer\dist`。脚本会重新发布 Desktop、Agent 和 Service，校验同名文件，打包 Windows x64 自包含安装程序。省略 `-InnoCompiler` 时会查找项目临时工具目录和系统常用安装位置。

正式构建从干净的 Git 检出运行，同时传入 `-ApiBaseUrl`、`-InnoCompilerSha256`、Windows SDK `signtool.exe` 的 `-SignToolPath`、代码签名证书的 `-SigningCertificateThumbprint` 及证书服务商的 RFC 3161 HTTPS `-TimestampUrl`。`-InnoCompilerSha256` 应取自发布团队已审批的 Inno 工具基线。默认从当前用户的 Personal 证书存储读取证书。机器证书使用 `-LocalMachineCertificate`。签名流程覆盖本项目的程序、程序集和维护脚本，Inno 在编译时签署安装包及卸载器。脚本验证签名、指定发布者和时间戳后才写入分发目录。在干净机器安装正式候选包后，用 `signtool verify /pa /v /tw` 验证实际生成的卸载器。未签名测试包文件名以 `-unsigned-test.exe` 结尾。

安装包的最低系统版本为 Windows 10 1607 x64。自包含发布携带固定补丁版本的 .NET 10 Desktop Runtime。对外支持范围需要同时满足微软的运行时支持矩阵及产品实机验收。

系统支持时，安装和卸载继续启用 RedirectionGuard。较旧 Windows 没有此功能时，在提取和运行维护脚本前锁定临时目录及全部上级目录，并对临时目录、客户端目录的不受信任上级使用禁止写入和删除共享的目录句柄，防止被改为重解析点或替换。安装目标和临时目录本身由管理员权限保护，允许正常文件写入和重命名；上级目录已有写句柄冲突时停止操作，不跳过保护。现有目录权限、重解析点检查、受保护的服务目录和失败回滚均保留。

交互安装需要在首页勾选同意协议。当前《用户协议》和《隐私政策》链接是可点击的占位。静默安装需传入 `/ACCEPTAGREEMENTS=1` 显式确认。

安装窗口使用 550 × 380 DIP，点击“安装路径”后从底部展开为 550 × 472 DIP。展开和收起保持窗口顶部、左侧及已有内容的位置固定。启动时一次性预留向下展开的空间。安装位置、32 DIP 路径框和浏览按钮在同一行。安装时自动创建桌面快捷方式。

标题版本号与打包参数一致。窗口保留 8 DIP 圆角，独立透明阴影层使用约 4 DIP 的边缘范围和 12% 黑色透明度。收起、展开两种阴影在启动时预先生成并复用，DPI 变化时重新准备。点击展开时一次性提交窗口高度、底部内容和阴影的切换。图标与圆形勾选框使用按 DPI 绘制的 GDI+ 抗锯齿图形。

正式包必须指定 HTTPS API 基址。客户端仅使用包内地址，地址不得包含凭据、查询字符串或片段。开发和未签名测试包可沿用本机默认地址。

发布脚本以锁定模式还原依赖，并校验 NuGet 签名、运行时及 SQLite 包版本。服务项目对开发和安装发布各使用一份锁文件，因为安装发布会包含共享的 Desktop Runtime。升级依赖时使用仓库的 `NuGet.Config`，分别按开发设置及发布所需的 `win-x64`、自包含属性还原，审阅锁文件变化后一起提交。正式包内的 `FocusTime.BuildInfo.json` 记录源码提交和构建输入摘要。

客户端默认安装到系统 `Program Files` 下的 `FocusApp`。自定义安装可选择 C、D、E 等已挂载的本地卷。选择盘符根目录时使用该盘下的 `FocusApp` 子目录。选择已有文件的普通目录时，安装器会确认后使用其 `FocusApp` 子目录。

受保护的 NTFS 或 ReFS 路径沿用现有安装方式。位置可能被普通用户替换或位于 FAT、FAT32、exFAT 上时，安装器用登录用户的权限落盘到所选位置的 `FocusTime.Client` 子目录。这个位置须允许登录用户写入。保护不足时，系统会从程序自带的安装载荷直接部署一套受保护的运行副本到 `FocusApp Service\ClientRuntime`，所以系统盘也需要容纳完整客户端。快捷方式和托盘从运行副本启动客户端。网络位置、虚拟盘符、目录链接和过长路径会被拒绝。

用户部署准备完成后才停止旧服务。安装失败时，客户端目录和系统服务分别回滚。升级保留客户端原有位置。旧版在该位置的程序文件需要保留时会留在原目录，当前版本使用独立子目录，机级卸载记录只覆盖受保护运行副本。用户部署的卸载按当前登录用户权限清理产品文件。所选卷离线或原盘符已分配给另一个卷时，卸载保留该卷上的文件，并清理系统组件。

Windows 服务、卸载程序和维护工具安装到系统 `Program Files` 下仅管理员和系统可写的 `FocusApp Service`。卸载时，受保护的维护入口通知已运行的客户端在其自身身份下保存并退出。原客户端目录通过安全检查时可覆盖升级。安装失败时恢复原服务路径、访问权限和启动设置。要更换客户端安装位置，请先卸载旧版。跨 Windows 会话运行的客户端应从对应会话的托盘退出。卸载保留 `%ProgramData%\FocusApp\Data` 中的本地记录、设置和未同步数据。安装的服务仅允许 SYSTEM 与管理员直接访问该目录，交互式开发服务使用 `%LocalAppData%\FocusApp\DevData`。

打包时按相对路径和 SHA-256 匹配客户端与服务的文件。匹配的文件使用同一份 Inno Setup 源文件，由 `MergeDuplicateFiles` 去重。安装时服务文件先释放到受保护的临时目录，再按原流程部署到服务目录。

安装器使用 .NET 文件接口复制暂存和回滚文件。升级替换文件前暂时禁用并停止已确认归属的服务，注册完成后恢复按需启动。卸载在用户确认后才请求客户端退出，禁用并停止服务后等待 SCM 确认删除，再清理受管理的程序文件。服务待删除时，关闭持有服务句柄的管理窗口后可重试。

分别在旧版 Windows 10 x64、Windows 10 22H2 x64 和 Windows 11 x64 机器上验收以下流程。Windows 11 上的构建或检查不代表已完成 Windows 10 实机验证；可用 `/NOREDIRECTIONGUARD` 在隔离测试中验证目录句柄保护分支。

- 首次安装和自定义目录，核对快捷方式、`FocusAppService` 和普通用户启动。
- 安装中取消，核对服务、程序文件和快捷方式的清理结果。
- 覆盖升级和安装失败恢复，核对服务路径、旧版本状态和本地数据。
- 使用网站屏蔽后退出并卸载，核对原代理设置、服务移除和数据保留。
- 使用普通用户运行已安装客户端，验证客户端与 SCM 服务互相识别，并检查普通模式和强制模式的托盘退出行为。

在 Windows 开发机用 `dotnet test tests/FocusApp.Tests/FocusApp.Tests.csproj --filter FullyQualifiedName~ReleaseSecurityTests` 验证 IPC 角色、正式 API 地址和 SQLite 版本。维护文件和数据目录 ACL 的隔离测试位于 `installer/tests`。

对外发布前检查受支持的运行时、安装包签名和实际 HTTPS 环境。
