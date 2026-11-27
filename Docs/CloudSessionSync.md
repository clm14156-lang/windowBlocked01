# PC 会话与 HTTP 云端恢复

客户端项目为 `windowBlocked01`，本次核实的服务端项目为 `E:\FocusTime_Server`。两者需要配套发布；本轮源码修改不等于已替换本机安装程序或已部署 Linux。

Desktop 独立承担云端 HTTP。Agent、Windows Service 仍通过本机命名管道通信。已移除云端 WebSocket、保活、订阅、通知及重连，没有新增定时数据轮询。启动、登录、网络恢复、手动同步、统计查看和本地记录变更仍可触发 HTTP；本地队列、幂等回执、增量游标、分页、失败重试和换机下载保留。

## 账号与同步窗口主动上传（2026-11-28）

网站配置继续使用 5 分钟后台合并上传。账号与同步窗口从关闭变为打开时，只检查本地 Service 的专注队列及网站增量状态；存在待上传操作时，使用原上传流程立即处理该类别，取消其剩余批次等待。没有待上传操作时不发送云端 HTTP，复用已有同步确认。首次下载未初始化或已有真实错误时，不能仅凭空队列伪装为已同步。

打开窗口、后台上传、手动重试共用每类数据的执行锁。上传中再次打开窗口会复用已有工作，不在其后追加一轮完整同步。已由主动上传处理的延迟调度会被取消；上传期间的新编辑继续保留原本地版本及队列，旧回执不能清除较新的编辑。成功状态根据最后一次队列检查对应的编辑版本判断，避免新修改已经上传却仍停留在待同步。

界面区分“已同步 / 待同步 / 正在同步 / 同步失败”。等待批次、等执行锁及读取本地队列时不转圈；旋转动画只跟随同步 HTTP 请求的实际发送与结束。应用程序屏蔽规则继续只保存在本机，不改变 API 或数据格式。

回归测试 `WindowTriggeredSyncTests` 覆盖空队列反复打开零 HTTP、立即上传、重复打开复用、失败保留后重试、上传中继续编辑、后台合并等待、专注队列，以及等待认证锁时不显示网络同步。独立测试产物位于 `E:\FocusTime_Server\.artifacts\window-sync-20261128`，不使用业务库。

本轮验证：新增 7 项验收测试通过；相关回归按测试类串行运行，122 项通过、3 项需要独立后端的联调用例跳过，报告为 `results/sync-serial-verified.trx`。正式编译分支的全解决方案 Release 构建通过，0 警告、0 错误。已查看待同步、正在同步、已同步、同步失败截图，动画只在正在同步时出现。

扩展回归在默认并行模式下曾出现 `SessionReplacementPersistenceTests` 管道帧读取异常和 `FocusSyncIpcTests.NormalCompletionRecoverySurvivesDisconnectedServiceAndNewRecoveryInstance` 恢复文件断言失败；这两类用例单独复测及上述串行回归均通过。修改前副本的对照运行也通过，不能据此将并行异常认定为既有问题，归因仍待独立排查。报告保存在 `results/sync-verified.trx`、`results/current-client-isolated.trx`、`results/previous-client-parallel.trx`。本轮保留原 IPC 和恢复实现及测试夹具，没有通过放宽断言掩盖问题。

每个账号最多一个未撤销的 PC 会话。服务端在现有账号级 PostgreSQL 事务锁内校验登录，检查配额，撤销旧 PC 会话并创建新会话。部分唯一索引提供数据库兜底。网页与管理员会话单独分类；PC 数据同步与会员签名凭证接口只接受 PC 会话，网页和管理后台的账号、会员、设备管理接口保留。

旧会话在下一次受保护 HTTP 请求或 Token 刷新时失效。HTTP 401 保留已有 `authentication_required` / `invalid_session` 错误码，并通过 `reason: session_replaced` 告知新版客户端显示“账号已在其他设备登录，请重新登录。”网络异常、超时和 HTTP 5xx 不作为账号被替换的依据。

自动失效先禁止云端请求，再等待本地专注保存和待写入任务完成，最后通知本地账号切换。强制专注进行中保留原本地账号范围至完成；保存失败也保留范围供恢复重试。不会删除账号数据库或待上传队列。未与服务器通信的离线设备仍按原签名凭证执行；7 天最大离线授权、到期、设备绑定、签名与版本检查没有放宽。

`/auth/me` 后台兜底周期为 24 小时，启动、网络恢复及现有前台激活检查保留。刷新响应中的新用户资料可复用，避免紧接着重复请求 `/auth/me`；会员版本变化仍须重新获取签名凭证，不能直接用资料字段授予权益。

账号与同步窗口移除登录设备行。账号菜单的会员中心直接打开官网；功能页的会员开通弹窗与按钮保留。正式打包必须传入 `-MembershipUrl https://实际官网域名/membership/`，打包器写入清单管理的 `FocusTime.MembershipUrl.txt`。开发可用 `FOCUSTIME_MEMBERSHIP_URL`，正式版忽略环境覆盖并要求 HTTPS。没有正式域名时不能假定 API 域名就是官网域名。

服务端升级前备份数据库，停用旧 API 实例，使用新版执行迁移，再启动新版 API。会话迁移保留网页、管理后台和最近的 PC 会话，撤销其他旧 PC 会话，不删除业务记录。不要让旧 API 与新 API 在新会话结构上混跑。随后发布新版客户端。移除长连接后，不承诺远端撤销会被立即主动推送；发现时机是后续 HTTP 或已有授权续期，不用高频轮询代替通知。

测试临时数据库必须与业务库隔离。回归至少覆盖并发 PC 登录、旧 Token 和刷新重放、官网/后台不互踢、旧结构迁移、离线错误、未上传队列、强制专注期间失效、7 天离线授权、会员撤销后签名复核和换机恢复。

## 本次修改范围

- 客户端 `CloudAccountClient` 处理撤销原因、禁止撤销后的刷新恢复，并复用刷新返回的用户资料；`ICloudSessionEvents` 在账号范围变化前保存本地专注；`FocusUploadCoordinator` 移除云端通知任务，保留 HTTP 队列与下载。
- `MainWindowViewModel` 将账号后台检查改为 24 小时，处理自动退出及普通/强制专注保存，账号菜单直接打开会员官网。账号同步窗口删除设备管理行及分隔线；功能页的会员开通弹窗保留。
- 删除 `CloudAccountClient.SyncNotifications.cs`、`IDeviceSessionClient.cs`、`MembershipCenterViewModel.cs`、`MembershipCenterModal.xaml/.xaml.cs`、旧会员中心的 `MemberCenter_Crown.png`、`MemberCenter_Background.png`、`MenberCenter_check.png` 及其资源引用、专属字符串和事件。账户皇冠仍使用原 `vip_logo.png`。
- 后端修改身份会话、认证、事务校验、PC 接口策略及数据库模型，新增 `SessionKinds.cs` 和 `20261127065404_SinglePcSession` 迁移，删除 `SyncNotifications.cs` 及注册、发布调用。请求通过认证后在事务锁内发现撤销，同样返回明确的替换原因。
- 打包器新增必填的正式会员官网地址，安装清单管理该配置文件；不改动本机已安装软件的配置或业务数据库。

## 2026-11-27 验证结果

使用 .NET SDK 10.0.404，在隔离副本、全新本地 PostgreSQL 集群及临时 SQLite 上验证。服务端真实工作区源码与测试副本已逐文件核对。真实 HTTP 联调使用 Windows Kestrel 和测试签名密钥，不代表已在 Linux 生产环境部署或完成生产验收。

| 检查 | 结果 |
| --- | --- |
| 客户端全解决方案 Release、正式编译分支 | 0 警告、0 错误 |
| 真实后端项目 Release | 0 警告、0 错误 |
| 服务端完整 PostgreSQL 测试 | 128 通过，0 跳过 |
| 客户端相关回归 | 156 通过，2 个实时 API 用例在此轮跳过后另行执行 |
| 真实 HTTP 联调 | 3 通过：换机恢复与离线队列、网络/API 失败重试、单 PC 签名会员与撤销 |
| 普通/强制专注被挤出 | 普通专注保存已用时长；强制专注完成后再切换账号；原账号待上传记录保留 |
| 发布参数检查 | 缺少会员 URL 或使用非 HTTPS 地址时拒绝正式打包 |
| 窗口截图 | 已检查账号与同步窗口日间/夜间布局；设备管理行已移除 |

报告保存在 `E:\FocusTime_Server\.artifacts\single-pc-http-20261127\results`：`server/server-final.trx`、`client/client-verified.trx`、`client/http-live-final.trx`、`client/local-focus-verified.trx`。

本次相关回归排除三个已在修改前基线上复现的既有失败：`CustomDuration_SelectingCommonTimeLeavesTheInputUnchanged`、`CustomDuration_OpensWithZeroMinutesAndValidatesBoundariesInRealTime`、`ManageNextAutomaticRule_NavigatesToSettingsAndHighlightsTheExactRuleId`。基线报告为 `baseline/baseline-unrelated.trx`，涉及时长输入默认值及自动规则导航，本轮保留原状。

正式官网会员页面完整 URL 仍需提供，不能将示例域名用于发布。本轮未安装新 EXE、未迁移业务库、未部署 Linux。后端本地分支为 `codex/http-single-pc-20261127`，提交 `de400a9`；推送因自动审批未确认外部仓库授权而被拒绝，尚未推送或合并。
