# 本地安装版增量更新实测报告

2026-11-28，Windows x64 25H2，系统构建 26200.9974。测试根目录：`D:\CodexLocalUpdateTest\windowBlocked01`。

最终结论：真实安装版从 **0.2.0 升级到 0.2.1 成功**，使用 `LocalUpdateSource`，不依赖正式安装包或账号服务器。当前机器保留已升级的 0.2.1 测试版。

## 交付物与配置

| 产物 | 路径 |
| --- | --- |
| 基线安装包，含更新器和测试公钥 | `packages\FocusTime-Setup-0.2.0-win-x64-unsigned-test.exe` |
| 目标版本完整安装包 | `packages\FocusTime-Setup-0.2.1-win-x64-unsigned-test.exe` |
| 本地签名更新源 | `feed\latest.json`、`feed\0.2.1\manifest.json`、`manifest.sig`、`files`、`installer.exe` |
| 公钥、安装包哈希、复测步骤 | `packages\test-signing-public.pem`、`SHA256.json`、`TEST-STEPS.md` |
| 只读验收脚本 | `packages\Get-InstalledUpdateSnapshot.ps1`、`Test-InstalledUpdateFiles.ps1`、`Compare-InstalledUpdateSnapshots.ps1` |

两个安装包编译进同一 RSA 3072 位测试公钥和本地源 `D:\CodexLocalUpdateTest\windowBlocked01\feed`。从安装目录或快捷方式启动即可使用，无需开发环境变量。客户端安装于 `C:\Program Files\FocusApp`，服务安装于 `C:\Program Files\FocusApp Service`。

私钥仅保留在受限的 `keys` 目录，没有放入交付包、更新目录或源码。安装包标记为 `unsigned-test`，不具备正式 Windows 代码签名；更新清单使用 RSA-PSS/SHA-256 签名。账号 API 为离线占位 `http://127.0.0.1:5099/`，本轮未启动账号服务器。

基线主页标题为“准备开始专注”；目标版本为“本地增量更新已完成”。此标记只用于目标测试产物，打包后已恢复源码原文。

## 最终实测结果

| 检查项 | 实测结果 | 证据，均位于 `evidence` |
| --- | --- | --- |
| 真实基线安装 | 安装器退出 0；注册版本 0.2.0；已安装服务 DLL 与最终构建一致 | `install-baseline-serial-fixed.log`、`before-update.json` |
| 本地检查更新 | 安装版按钮发现 v0.2.1；更新后识别当前 v0.2.1 | `update-found-final.png`、`updated-version-ui.png` |
| 文件级增量下载 | 冷缓存中实际读取 13 个唯一内容块，41,725,791 字节；复用 953 个文件；没有整包暂存 | `pre-launch-clean-state.json`、`final-download-verification.json` |
| 文件替换 | 验签成功，966 个实际安装文件的大小和 SHA-256 全部匹配，0 项不匹配 | `file-verification.json` |
| 安装事务 | 单次点击；事务 completed；数据准备、激活和服务验证完成 | `final-update-status.json`、`final-update.log` |
| 服务运行 | 更新后 Running、LocalSystem；进程创建时间为 19:51:00 | `after-update.json`、`processes-after-update.json` |
| 数据保留 | 3 个数据库、81 张表的行数和内容摘要全部一致；完整性均 ok，外键错误 0 | `before-update.json`、`after-update.json`、`data-comparison.json` |
| 更新后自动启动 | 未手动启动；Agent 25344 于 19:51:27 启动，Desktop 22380 于 19:51:32 启动；界面标记和 5 分钟设置可见 | `auto-launch-verification.json`、`updated-ui.png` |
| 重复请求防护 | 持有安装锁时，真实安装更新入口立即退出 62，事务数为 0；安装启动后界面按钮禁用 | `duplicate-preparation-probe.json`、`install-started-final.png` |
| 回归 | 更新与发布安全测试 50/50，通过，失败/跳过均 0 | `tests\local-installed-update-final.trx` |

最终事务：`C:\ProgramData\FocusApp.Updates\transactions\1bc035844d0644799270efa639faee4b`。安装点击时间 19:48:31，事务完成时间 19:51:27。维护期间观察到旧服务退出；Windows 将其 PID 6280 复用于新服务，创建时间已改变。

966 个目标文件中有 16 个发生变化，950 个可从安装目录复用。变化文件包含 3 份相同内容，因此从源读取 13 个唯一内容块，另外 3 个从本轮内容缓存复用。41,725,791 字节为载荷读取量，不包含清单和签名；约为完整目标安装包 94,612,260 字节的 44.1%。差异单位为完整文件，暂存时补齐完整目标集合，再复用现有安装维护流程。

非空数据保留样本包括既有网站规则，以及通过真实安装版界面添加的 5 分钟时长设置。数据库由 SQLite 只读事务读取，比较各表排序后的行内容摘要；不依靠运行中数据库文件的直接文件哈希。

## 测试中修正的问题

此前失败尝试未计为通过。发现并修复了 Desktop/Agent 退出竞态、Windows PowerShell 5.1 继承 PowerShell 7 模块路径、协调宿主进程名称误触数据停机检查、维护目录只读权限与更新校验不一致、下载进度回调覆盖最终提示，以及重复点击造成并发准备和磁盘耗尽的问题。业务数据目录严格权限和停机检查保持不变。

失败事务已归档到根目录权限受限的 `archived-transactions`，旧测试缓存归档到 `archived-builds`，保留日志。为腾出系统盘空间，原有部分未跟踪构建缓存也归档到了 D 盘；未清理业务数据。最终两个安装包均在上述修复后重新构建，并重新完成真实升级。

## 未覆盖的验证

- 本轮使用管理员会话；普通用户 UAC 同意/取消、跨用户身份和不同 Windows 系统未实际验证。
- 离线未登录，开始专注会要求登录，未创建非空专注记录；不能据此声称覆盖非空专注记录、任务、跨账户登录、会员或云同步。
- 未进行断电、强杀或操作系统重启恢复测试。
- 0.2.1 完整安装包已生成；本轮执行的是 0.2.0 安装后文件级增量升级，没有单独执行 0.2.1 完整包安装或整包兜底流程。
- 未接入正式 HTTPS 更新服务器，也未验证正式 Windows 代码签名发布。

复测见交付目录的 `TEST-STEPS.md`，源码中对应 `Docs\InstalledLocalUpdateTest.md`。后续正式接口继续通过 `IUpdateSource` 接入，替换更新源和正式公钥，复用清单验签、内容缓存、暂存、安装维护与启动流程。

## 最终安装包 SHA-256

```text
0.2.0  446DC3094C98E117622B85FAADC5FDC31A07BC15A78B048C172E8FE84B594F2E
0.2.1  BACE6FB9094C3F0F656967471DADA02BCCE9F7EEA347DC1D629945ACC38290B9
```
