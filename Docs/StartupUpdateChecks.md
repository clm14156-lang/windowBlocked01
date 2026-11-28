# 启动更新检查机制

本轮按 **5 天** 实现。需求中一次“7 天”的表述按其余明确要求统一为 5 天；没有加入运行期间的软件更新轮询。

## 实现

`App.OnStartup` 显示主窗口后，在已有 `DispatcherPriority.ContextIdle` 回调中发起 `SoftwareUpdates.InitializeOnStartupAsync()`，不等待检查完成。配置读取、缓存读取和验签、更新源检查及状态写入在后台执行，界面状态回到 WPF Dispatcher 更新。

首次没有有效成功记录时立即检查；此后计算 `UTC now - lastSuccessfulCheckUtc >= TimeSpan.FromDays(5)`，仅在满足条件的下一次启动检查。实例入口使用 `Interlocked.Exchange`，同一次运行最多自动检查一次；运行中跨过 5 天不会检查。单次 60 秒超时只限制本次请求，不是轮询周期。

成功取得并验签检查结果后，无论有无新版本，都以完成时的 UTC 写入成功检查时间。检查失败只记诊断日志，不更改原状态文件、不弹窗；下一次启动仍可重试。到期检查失败时继续保留此前验签通过的更新提示。

状态文件：`%LocalAppData%\FocusApp\Updates\state.json`，由 `SoftwareUpdateStateStore` 使用同目录临时文件和原子替换保存。内容包括格式版本、更新源与公钥标识、UTC 成功检查时间、原始签名清单及签名；不保存可直接执行的安装命令。恢复时再次验签，并过滤已经安装的版本。更换更新目录/HTTPS 地址或公钥、缓存损坏或不可信时，重新检查。缓存时间异常地处于未来时也重新检查。

持久化范围是成功检查时间和已发现版本的签名元数据。已下载内容仍使用原有按 SHA-256 缓存；重启后重新准备会复用已验证内容，不把未经重新校验的暂存目录直接恢复为可安装状态。

## 界面

- 没有更新：原图标和位置保留，无提示点；点击无面板和检查请求，悬停也不打开面板。
- 有更新：橙色点可见；点击原位置展开面板，包含版本、说明、下载入口；反复开关不请求更新源，也不清除更新状态。
- 下载中：比较本机及缓存文件后，按唯一缺失内容块计算下载总大小，读取数据时报告实际字节；显示百分比、已下载/总大小、文件准备数和进度条。比较阶段显示准备中；全复用时下载量为 0。
- 下载完成：显示“更新已准备好/安装更新”，继续使用既有安装入口、专注保护、提权验签和安装维护流程。
- 关于页：移除检查按钮、命令、事件订阅及按钮样式，保留版本、链接和其他内容。

`LocalUpdateSource` 与 `HttpUpdateSource` 的索引和文件协议没有修改，仅提供缓存隔离标识。下载引擎的签名验证、文件哈希、内容缓存和安装维护接口保持原有流程；本轮补充字节总量规划及流式进度报告，没有修改服务端接口。

## 本轮修改文件

| 文件 | 修改内容 |
| --- | --- |
| `src/FocusApp.Desktop/App.xaml.cs` | 首帧后发起唯一启动检查 |
| `src/FocusApp.Desktop/ViewModels/SoftwareUpdateViewModel.cs` | 5 天判断、后台检查、恢复签名状态、静默失败、下载状态与进度 |
| `src/FocusApp.Desktop/Services/SoftwareUpdateStateStore.cs` | 新增 UTC 与签名清单的原子持久化 |
| `src/FocusApp.Desktop/MainWindow.xaml`、`.xaml.cs` | 提示点、说明和进度；按钮只开关面板，移除悬停打开及点击检查 |
| `src/FocusApp.Desktop/ViewModels/AboutAppModalViewModel.cs`、`Views/AboutAppModal.xaml` | 删除手动检查及绑定 |
| `src/FocusApp.Desktop/ViewModels/MainWindowViewModel.cs` | 关于页解耦，更新状态可注入独立界面测试 |
| `src/FocusApp.Contracts/Updates/UpdateSources.cs` | 本地/HTTP 源的缓存标识 |
| `src/FocusApp.Contracts/Updates/UpdateModels.cs`、`UpdatePreparation.cs` | 下载总字节与流式进度，保留原有校验及准备结果 |
| `tests/FocusApp.Tests/Updates/SoftwareUpdateTests.cs` | 周期、静默重试、缓存验签、已安装版本过滤、后台执行和字节进度测试 |
| `tests/FocusApp.Tests/Desktop/AboutAppModalTests.cs` | 移除旧检查按钮断言 |
| `tests/FocusApp.UpdatePresentationSmoke/` | 独立进程的实际 WPF 界面验收，不触发真实提权安装 |
| `Docs/IncrementalUpdates.md`、本文 | 同步机制和验收说明 |

## 验收结果与边界

更新与发布安全回归 **57/57 通过**，失败/跳过均 0。首次检查、有/无更新、5 天前一刻跳过、满 5 天的下次启动检查、运行中不轮询、同次启动不重复、失败后重启重试、失败时保留旧时间和更新信息、缓存篡改拒绝、升级后隐藏已安装版本、增量复用与实际字节数均已验证。周期测试使用可控制的 UTC 时钟，没有实际等待 5 天。

独立 WPF 进程验收通过：无更新图标点击无操作，橙色点和更新说明可见，开关面板不检查，限速文件读取期间显示百分比和字节总量，下载后进入待安装，重建状态对象恢复更新且不访问源，关于页没有检查按钮和命令、版本信息仍存在。界面截图位于 `.verify/startup-updates/ui-evidence/`，日志为 `.verify/startup-updates/ui-smoke-final.log`。

既有 `Test-StagedUpdateLifecycle.ps1` 的客户端/服务文件应用、回滚、新增文件移除、服务就绪失败回滚、无基线拒绝均通过；`Test-UpdateProductionConfiguration.ps1` 通过，正式构建继续忽略开发环境源/公钥覆盖。

**本轮没有重新打包和安装到真实服务环境**：WPF 验收的安装器为记录调用的测试替身，维护分支测试使用隔离文件和 SCM 替身。因此不能将本轮结果报告为普通用户 UAC、真实服务重启、真实安装替换或正式 HTTPS 服务器验证通过。上一轮 0.2.0→0.2.1 安装实测属于旧交互版本的历史证据；现有 D 盘安装包和已安装客户端未被本轮覆盖。

测试目录目前受本机 `.git/info/exclude` 中 `/tests/` 规则排除，测试源码保存在上述本地目录；保持该 Git 规则，本次功能提交不包含这些测试源码。

复测命令：

```powershell
dotnet test tests/FocusApp.Tests/FocusApp.Tests.csproj --filter 'FullyQualifiedName~SoftwareUpdateTests|FullyQualifiedName~ReleaseSecurityTests'
dotnet run --project tests/FocusApp.UpdatePresentationSmoke/FocusApp.UpdatePresentationSmoke.csproj
powershell -NoProfile -File installer/tests/Test-StagedUpdateLifecycle.ps1
pwsh -NoProfile -File installer/tests/Test-UpdateProductionConfiguration.ps1
```
