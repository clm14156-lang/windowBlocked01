# 专注时光 Windows 安装程序

文件级增量更新、本地更新源联调和后续安装包服务器接口接入见 [增量更新说明](../Docs/IncrementalUpdates.md)。

在仓库根目录运行以下命令生成未签名的内部测试包。编译需要 `global.json` 固定的 .NET SDK 及 Inno Setup 7。

```powershell
.\installer\Publish-Installer.ps1 -UnsignedTestBuild -InnoCompiler 'C:\Program Files\Inno Setup 7\ISCC.exe'
```

固定输出目录为 `.codex-build\installer\dist`。脚本会重新发布 Desktop、Agent 和 Service，校验同名文件，打包 Windows x64 自包含安装程序。省略 `-InnoCompiler` 时会查找项目临时工具目录和系统常用安装位置。

产品版本统一在仓库根目录 `Directory.Build.props` 的 `Version` 中维护。正常开发构建和未指定 `-Version` 的打包默认使用此值；关于应用弹窗读取当前 Desktop 程序集中的构建版本，不单独维护 UI 版本号。正常发布前先更新这一项目级版本，使开发构建、发布程序与安装包保持一致。临时构建仍可显式传入 `-Version major.minor.patch`，该值同时用于三个程序和安装包，但不会写回项目默认版本；对应开发构建可使用 `dotnet build -p:Version=major.minor.patch`。

正式构建还须显式传入 `-MembershipUrl https://实际官网域名/membership/`。账号菜单的会员中心直接打开该页面，功能页的会员购买入口也复用该地址。打包器将地址写入安装清单中的 `FocusTime.MembershipUrl.txt`，要求 HTTPS，不接受凭据、查询参数或片段；缺少地址时停止正式发布。开发环境可设置 `FOCUSTIME_MEMBERSHIP_URL`，正式版忽略环境覆盖。

正式构建从干净的 Git 检出运行，同时传入 `-ApiBaseUrl`、`-InnoCompilerSha256`、Windows SDK `signtool.exe` 的 `-SignToolPath`、代码签名证书的 `-SigningCertificateThumbprint` 及证书服务商的 RFC 3161 HTTPS `-TimestampUrl`。`-InnoCompilerSha256` 应取自发布团队已审批的 Inno 工具基线。默认从当前用户的 Personal 证书存储读取证书。机器证书使用 `-LocalMachineCertificate`。签名流程覆盖本项目的程序、程序集和维护脚本，Inno 在编译时签署安装包及卸载器。脚本验证签名、指定发布者和时间戳后才写入分发目录。在干净机器安装正式候选包后，用 `signtool verify /pa /v /tw` 验证实际生成的卸载器。未签名测试包文件名以 `-unsigned-test.exe` 结尾。

安装包的最低系统版本为 Windows 10 1607 x64。自包含发布携带固定补丁版本的 .NET 10 Desktop Runtime。对外支持范围需要同时满足微软的运行时支持矩阵及产品实机验收。

系统支持时，安装和卸载继续启用 RedirectionGuard。较旧 Windows 没有此功能时，在提取和运行维护脚本前锁定临时目录及全部上级目录，并对临时目录、客户端目录的不受信任上级使用禁止写入和删除共享的目录句柄，防止被改为重解析点或替换。安装目标和临时目录本身由管理员权限保护，允许正常文件写入和重命名；上级目录已有写句柄冲突时停止操作，不跳过保护。现有目录权限、重解析点检查、受保护的服务目录和失败回滚均保留。

交互安装需要在首页勾选同意协议。当前《用户协议》和《隐私政策》链接是可点击的占位。静默安装需传入 `/ACCEPTAGREEMENTS=1` 显式确认。

安装窗口使用 550 × 380 DIP，点击“安装路径”后从底部展开为 550 × 472 DIP。展开和收起保持窗口顶部、左侧及已有内容的位置固定。启动时一次性预留向下展开的空间。安装位置、32 DIP 路径框和浏览按钮在同一行。安装时自动创建桌面快捷方式。

标题版本号与打包参数一致。窗口保留 8 DIP 圆角，独立透明阴影层使用约 4 DIP 的边缘范围和 12% 黑色透明度。收起、展开两种阴影在启动时预先生成并复用，DPI 变化时重新准备。点击展开时一次性提交窗口高度、底部内容和阴影的切换。图标与圆形勾选框使用按 DPI 绘制的 GDI+ 抗锯齿图形。

正式包必须指定 HTTPS API 基址。客户端仅使用包内地址，地址不得包含凭据、查询字符串或片段。开发和未签名测试包可沿用本机默认地址。

发布脚本以锁定模式还原依赖，并校验 NuGet 签名、运行时及 SQLite 包版本。Desktop 和 Agent 携带 WPF Desktop Runtime；Service 仅携带 .NET Core Runtime，不引用 Windows Desktop 框架。服务项目对开发和安装发布仍各使用一份锁文件。升级依赖时使用仓库的 `NuGet.Config`，分别按开发设置及发布所需的 `win-x64`、自包含属性还原，审阅锁文件变化后一起提交。正式包内的 `FocusTime.BuildInfo.json` 记录源码提交和构建输入摘要。

公共项目配置仅保留 `zh-Hans` 卫星资源；其他 Windows 界面语言回退到框架内置的中性资源，不启用全球化不变模式。Desktop 项目通过 `Resource Remove` 排除已归档图片，原图保留在源码中；项目资源规则变化时会自动刷新 WPF 生成资源，正常构建和发布无需手动清理发布文件。

客户端默认安装到系统 `Program Files` 下的 `FocusApp`。自定义安装可选择 C、D、E 等已挂载的本地卷。选择盘符根目录时使用该盘下的 `FocusApp` 子目录。选择已有文件的普通目录时，安装器会确认后使用其 `FocusApp` 子目录。

受保护的 NTFS 或 ReFS 路径沿用现有安装方式。位置可能被普通用户替换或位于 FAT、FAT32、exFAT 上时，安装器用登录用户的权限落盘到所选位置的 `FocusTime.Client` 子目录。这个位置须允许登录用户写入。保护不足时，系统会从程序自带的安装载荷直接部署一套受保护的运行副本到 `FocusApp Service\ClientRuntime`，所以系统盘也需要容纳完整客户端。快捷方式和托盘从运行副本启动客户端。网络位置、虚拟盘符、目录链接和过长路径会被拒绝。

用户部署准备完成后才停止旧服务。安装失败时，客户端目录和系统服务分别回滚。升级保留客户端原有位置。旧版在该位置的程序文件需要保留时会留在原目录，当前版本使用独立子目录，机级卸载记录只覆盖受保护运行副本。用户部署的卸载按当前登录用户权限清理产品文件。所选卷离线或原盘符已分配给另一个卷时，卸载保留该卷上的文件，并清理系统组件。

Windows 服务、卸载程序和维护工具安装到系统 `Program Files` 下仅管理员和系统可写的 `FocusApp Service`。卸载时，受保护的维护入口通知已运行的客户端在其自身身份下保存并退出。原客户端目录通过安全检查时可覆盖升级。安装失败时恢复程序文件和服务路径；已进入数据维护时，服务保持禁用，重新运行安装程序验证并恢复，避免旧程序覆盖新数据或退回异常服务账户。要更换客户端安装位置，请先卸载旧版。跨 Windows 会话运行的客户端应从对应会话的托盘退出。卸载保留 `%ProgramData%\FocusApp\Data` 中的本地记录、设置和未同步数据。安装的服务仅允许 SYSTEM 与管理员直接访问该目录，交互式开发服务使用 `%LocalAppData%\FocusApp\DevData`。

打包时按相对路径和 SHA-256 匹配客户端与服务的文件。匹配的文件使用同一份 Inno Setup 源文件，由 `MergeDuplicateFiles` 去重。安装时服务文件先释放到受保护的临时目录，再按原流程部署到服务目录。

安装器使用 .NET 文件接口复制暂存和回滚文件。升级替换文件前暂时禁用并停止已确认归属的服务，注册完成后恢复按需启动。卸载在用户确认后才请求客户端退出，禁用并停止服务后等待 SCM 确认删除，再清理受管理的程序文件。服务待删除时，关闭持有服务句柄的管理窗口后可重试。

分别在旧版 Windows 10 x64、Windows 10 22H2 x64 和 Windows 11 x64 机器上验收以下流程。Windows 11 上的构建或检查不代表已完成 Windows 10 实机验证；可用 `/NOREDIRECTIONGUARD` 在隔离测试中验证目录句柄保护分支。

- 首次安装和自定义目录，核对快捷方式、`FocusAppService` 和普通用户启动。
- 安装中取消，核对服务、程序文件和快捷方式的清理结果。
- 覆盖升级和安装失败恢复，核对服务路径、旧版本状态和本地数据。
- 使用网站屏蔽后退出并卸载，核对原代理设置、服务移除和数据保留。
- 使用普通用户运行已安装客户端，验证客户端与 SCM 服务互相识别，并检查普通模式和强制模式的托盘退出行为。

在 Windows 开发机用 `dotnet test tests/FocusApp.Tests/FocusApp.Tests.csproj --filter FullyQualifiedName~ReleaseSecurityTests` 验证 IPC 角色、正式 API 地址和 SQLite 版本。维护文件和数据目录 ACL 的隔离测试位于 `installer/tests`。

## 会员信任发布与升级

打包脚本使用 PowerShell 7.2 或更高版本。`-MembershipTrustFile` 指向经可信管理渠道确认的公开公钥配置，格式同 `src/FocusApp.Service/Config/MembershipTrust.json`。正式包必须为 `-ApiBaseUrl` 提供对应映射。脚本对照目标 API 当前公钥，未知公钥、作用域缺失、网络失败均停止发布，不从网络自动安装公钥。选定的 API 和公钥编译进 Service；打包后运行实际 EXE 验证嵌入资源，阻止旧发布产物混入。`FocusTime.BuildInfo.json` 记录 API、公钥 ID 和信任配置摘要。

仅内部未签名测试包可显式使用 `-SkipMembershipServerCheck`；该配置仍需有效 RSA 公钥、准确作用域和 `requiredKeyId`。正式包禁止跳过在线对照。默认开发 API 是 `http://127.0.0.1:5080/`，不代表正式发布地址。

干净机器直接使用包内信任。旧管理员覆盖文件继续完整生效，安装前发现缺少本次公钥时提示管理员；只有明确同意才备份并新增该映射。无人值守部署须显式传入 `/UPDATEMEMBERSHIPTRUST=1`。未批准、配置损坏或 ACL 不安全时停止安装，不静默放开授权。安装失败回滚信任迁移，备份保存在 `%ProgramData%\FocusTime.ServerTrust\entitlement-trust.backup-*.json`。

发布前运行 `installer/tests/Test-MembershipReleaseTrust.ps1`、`installer/tests/Test-MembershipInstallerRollback.ps1`，以及 `dotnet test installer/tests/FocusApp.Membership.Tests.csproj -p:RestoreLockedMode=true`。ACL 测试需要管理员身份，夹具只修改隔离临时目录。另用真实安装包验收干净机器和旧覆盖配置升级。服务器私钥必须跨重新部署保留；公钥轮换要先审核、更新发布配置，不能只修改 API 地址。详见 `Docs/MembershipLogin.md`。

## 数据目录准备、迁移和恢复

安装器负责数据维护，常驻服务仅校验身份、目录和迁移状态。安装器先禁用服务，等待 SCM 停止并等待原服务进程退出；退出进程才能释放该进程的 SQLite 连接池和映射。所有 Desktop、Agent 和遗留控制台服务也必须退出。服务的新安装、升级、重装统一验证为 `LocalSystem`，服务运行时再次检查实际 SID `S-1-5-18`。

已合规目录保持身份和路径，检查使用独立私有副本。普通用户所有者、继承宽权限等不合规旧树使用停机后的 VSS 只读快照作为迁移来源，拒绝从活动目录直接递归复制。VSS 不可用、存在占用、链接或内容改变时停止并保留数据，不跳过检查。此路径需要本机 VSS/CIM 可用和足够空间容纳候选与检查副本；源卷的快照差异区也可能额外占用空间。

复制覆盖整个产品树，包括全部 Windows 用户作用域的 `focusapp.db`、`accounts/guest.db`、各账户数据库、所有 `Backups` 和已有 WAL/SHM/journal。新目录和文件从创建时即使用 Administrators 所有者、SYSTEM/Administrators 完全控制。按句柄枚举并打开子项，拒绝重解析点、多硬链接及未支持的命名数据流；不对旧树执行递归 takeown、Set-Acl 或内容修复。

SQLite 检查仅打开检查副本，关闭连接池，不调用应用 schema 初始化器。全部数据库和备份须通过 `integrity_check` 与 `foreign_key_check`，并记录 schema 版本及关键表行数；随后复核未打开的候选树的完整 SHA-256 清单。SQLite 在检查副本或正常业务运行中可自行恢复/检查点化 WAL；安装维护不删除原件的 WAL/SHM。

`%ProgramData%\FocusApp.Maintenance\current.json` 持久记录事务、卷/文件 ID、快照、内容清单和检查结果。每个事务有独立目录。先保留原树，再将已验证候选树按句柄重命名到正式路径；每次重命名单独原子，日志和目录身份用于恢复中间状态。未完成状态下，服务拒绝启动和自动创建空数据目录。授权启动状态在启用 SCM 启动前持久保存；此后可能已有新写入，重装只能验证当前正式树，不能自动切回旧副本。

原树以原对象身份和字节保留在事务的 `original` 中，**其历史 ACL 不通过迁移递归改写，也不被宣称为已修复的私有备份**。新正式树、候选及检查副本均使用私有 ACL。遗留树过去的访问或已打开句柄不能通过复制追溯撤销；需要进一步收紧保留原件时，应在隔离维护窗口检查并处理。卸载不移除数据维护目录。成功发布后仅释放本事务明确记录且设备/卷身份匹配的 VSS 快照；失败留下的快照 ID 保留用于检查，绝不批量删除系统快照。

隔离测试：`dotnet test tests/FocusApp.Tests/FocusApp.Tests.csproj --filter FullyQualifiedName~ServiceDataMigrationTests`。测试需要管理员权限以构建真实 NTFS ACL，但只操作独立临时目录，不改 SCM、不创建本机 VSS；只读快照使用固定测试视图注入。覆盖用户所有者、数据库/备份、仅在 WAL 中的已提交记录、链接/数据流/占用拒绝、发布中断、重装及激活后的新写入。VSS/CIM 和实际 SCM 账户切换仍需在隔离系统验收。

Windows 10 x64 与 Windows 11 x64 均须实测：全新安装、合规/不合规旧版升级、卸载重装、跨账户安装、禁用 VSS、目录占用、两次重命名之间中断、启动后安装失败。每项核对 LocalSystem、客户端 IPC 功能、任务/记录/账户数据、历史备份和普通用户直接访问被拒绝。若继续声明 Windows 10 1607 为最低版本，该版本必须另行验证。

对外发布前检查受支持的运行时、安装包签名和实际 HTTPS 环境。

### ProgramData 共享父目录与失败重装回归

共享祖先目录允许普通用户创建文件、创建目录及写属性；这不放宽产品私有树的 ACL。祖先仍要求可信所有者及非空 DACL，并拒绝生效的普通用户修改 DACL、接管、删除子项权限，以及非卷根目录的删除权限。通用权限先映射为文件系统权限；仅继承到子项的 ACE 不被误当作祖先自身的授权。根数据目录仍禁用继承，整个私有树仍只接受 SYSTEM/Administrators。

祖先逐级按父句柄打开，单组件打开使用 OPEN_REPARSE_POINT 并检查返回对象，维护期间不共享删除。私有对象通过父句柄以 FILE_CREATE 和显式安全描述符创建，不覆盖已有对象；发布锁定目标父目录且禁止替换已有目标。不会更改整个 ProgramData 的 ACL。

安装器在安全临时目录释放新服务后，先运行 `--service-data-maintenance Preflight`，再停止原服务、覆盖程序。该入口只读取路径、ACL 和已有恢复记录，不检查停机条件、不创建目录或数据库。服务脚本在独立调用时也先预检；Prepare 完成后才注册/规范化 LocalSystem。维护子进程的标准输出与错误均以 UTF-8 捕获，弹窗保留阶段、路径和底层原因。

安装事务以刷盘的 `data-maintenance.stage` 区分 NotStarted、Preparing、Prepared、Activating、ActivationAuthorized、ServiceStarted。仅 NotStarted 允许恢复旧服务启动策略；丢失、空或未知记录一律保守处理。正式发布/启动许可仍由私有维护日志决定，不能凭临时安装标记启用服务或覆盖数据。

无 Inno 注册的失败残留仅在标准服务路径、受保护的完整程序清单、停止且禁用的 LocalSystem 服务、无未登记文件、版本不降级时接续。只备份/替换明确属于产品的程序文件；不同服务路径、运行中服务、非预期账户、不完整或混杂目录均拒绝自动接管。卸载不执行数据维护、不删除 ProgramData 数据与恢复记录。

新增回归：迁移测试包括截图环境的完整 SDDL、继承范围、通用权限、只读正式 Run/Preflight 入口和当前系统真实 ProgramData（只读，不改 ACL/SCM）。`installer/tests/Test-ServiceDataLifecycle.ps1 -ServiceExecutable <新构建的 FocusApp.Service.exe>` 使用隔离文件及测试替身验证残留接续和回滚阶段，不操作真实服务。现有迁移内部测试仍使用隔离快照，不能替代实际 VSS/完整安装验收。

`Test-ServiceRegistrationFlow.ps1` 在 PowerShell 5.1/7 上以测试替身执行真实注册脚本的顶层流程，覆盖新装/已有服务和预检、准备、激活、账户检查失败，验证失败不会启用服务、准备完成前不会更换账户。`Test-ServiceDataPreflight.ps1 -ServicePayload <发布后的服务目录>` 在 Windows PowerShell 5.1 中通过两种真实包装启动新服务程序，仅运行只读 Preflight 和无效动作，验证中文错误完整保留且真实 ACL、目录存在性和服务配置不变。维护程序显式设置 UTF-8，避免继承旧控制台代码页造成底层错误乱码。

发布门槛：Windows 10 x64（最低声明版本及 22H2）、Windows 11 x64（至少 23H2/24H2 及本次失败环境）分别完成全新安装、遗留权限升级、同版本重复安装、卸载重装、失败状态重试、各发布阶段中断、重启后使用。每项覆盖管理员、标准用户提权、另一管理员安装；核对业务数据、账户数据库、Backups、WAL 已提交记录及客户端 IPC。另验证危险父 ACL、重解析点、硬链接、占用和损坏数据库会保留数据并明确失败。未完成这些机器上的实测前，不宣称 Windows 10/11 全矩阵已通过。
