[CmdletBinding()]
param([string]$RunDirectory = '.verify/functional-regression-20261202')
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$runRoot = [IO.Path]::GetFullPath((Join-Path $repo $RunDirectory))
if (!$runRoot.StartsWith($repo + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Invalid run directory.' }
$coverage = (Import-PowerShellDataFile (Join-Path $PSScriptRoot 'FunctionalRegressionCoverage.psd1')).Cases
$runs = @('P0-short-temp','P0-boundaries-final','P0-migration-short','P0-security','P1','P1-confirm','P1-additional','P1-inputs','P2')
$observed = @{}
$runSummary = @()
foreach ($run in $runs) {
    $file = Join-Path $runRoot "results/$run.trx"
    if (!(Test-Path -LiteralPath $file)) { continue }
    [xml]$trx = Get-Content -LiteralPath $file -Raw
    $values = @($trx.TestRun.Results.UnitTestResult)
    $runSummary += [pscustomobject]@{ Run=$run; Total=$values.Count; Passed=@($values | Where-Object outcome -eq Passed).Count; Failed=@($values | Where-Object outcome -eq Failed).Count }
    foreach ($item in $values) {
        $observed[$item.testName] = [pscustomobject]@{
            Test=$item.testName; Outcome=$item.outcome; Run=$run; Duration=$item.duration
            Message=[string]$item.Output.ErrorInfo.Message; Stack=[string]$item.Output.ErrorInfo.StackTrace
        }
    }
}
$observations = @($observed.Values | Sort-Object Test)
$path = Join-Path $repo 'Docs/TEST_CASES.md'
$source = Get-Content -LiteralPath $path
$cases = @()
$updated = foreach ($line in $source) {
    if ($line -notmatch '^\| (TC-\d{2}-\d{3}) ') { $line; continue }
    $id = $matches[1]
    $cells = $line.Split('|')
    $definition = $coverage[$id]
    $questions = @([regex]::Matches($cells[7], 'Q-\d+') | ForEach-Object Value | Sort-Object -Unique)
    $pending = $cells[3] -match '规则确认' -or $cells[7] -match 'Q-\d+|待确认|待产品确认'
    $status = if ($pending) {'待确认'} elseif ($definition) {$definition[0]} elseif ($cells[4].Trim() -eq '人工') {'待人工测试'} else {'受阻'}
    $actual = if ($definition) { $definition[1] } elseif ($pending) {
        '业务规则尚待确认' + $(if ($questions.Count) { '（' + ($questions -join '、') + '）' } else { '' }) + '；本次不按当前实现或旧测试推定正确预期。'
    } elseif ($status -eq '待人工测试') {
        '保留原操作步骤；需独立Windows用户/可还原VM的实际客户端、交互或安装版证据，本次隔离夹具不替代人工验收。'
    } else { '未具备覆盖全部参数/故障点的完整隔离夹具；未满足整例通过条件。' }
    $evidence = @()
    $missing = @()
    if ($definition -and $definition.Count -gt 2) {
        foreach ($query in $definition[2..($definition.Count - 1)]) {
            $found = @($observations | Where-Object { $_.Test.Contains($query, [StringComparison]::Ordinal) })
            if (!$found.Count) { $missing += $query }
            $evidence += $found
        }
        $evidence = @($evidence | Sort-Object Test -Unique)
    }
    if ($status -eq '通过' -and (!$evidence.Count -or $missing.Count -or @($evidence | Where-Object Outcome -ne Passed).Count)) {
        $status = '受阻'
        $actual = '证据核对未满足通过条件；' + $actual + ' 缺失/未通过：' + ($missing -join '、')
    }
    $cases += [pscustomobject]@{
        Id=$id; Title=$cells[1].Trim(); Priority=$cells[8].Trim(); Mode=$cells[4].Trim(); Status=$status
        Actual=$actual; Questions=$questions; Evidence=$evidence; MissingEvidence=$missing
    }
    $cells[9] = ' ' + $status + ' '
    $cells -join '|'
}
if ($cases.Count -ne 249 -or @($cases.Id | Sort-Object -Unique).Count -ne 249) { throw 'Expected exactly 249 unique test cases.' }
$out = Join-Path $repo 'Docs/TestResults/20261202'
[IO.Directory]::CreateDirectory($out) | Out-Null
$cases | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $out 'case-results.json') -Encoding utf8
$observations | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'automated-results.json') -Encoding utf8
$failures = @($observations | Where-Object Outcome -eq Failed)
$failures | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $out 'automated-failures.json') -Encoding utf8
$counts = [ordered]@{}
foreach ($status in '通过','失败','待人工测试','待确认','受阻') { $counts[$status] = @($cases | Where-Object Status -eq $status).Count }
$summary = [pscustomobject]@{ Date='2026-12-02'; TimeZone='Asia/Shanghai'; Cases=249; Counts=$counts; AutomatedUnique=$observations.Count; AutomatedPassed=@($observations | Where-Object Outcome -eq Passed).Count; AutomatedFailed=$failures.Count; Runs=$runSummary }
$summary | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $out 'summary.json') -Encoding utf8

# Preserve original design and expectations; update only provenance/status text.
$text = $updated -join "`n"
$text = $text.Replace('- 本文是待执行的用例设计，**不表示已有自动化脚本、不表示现有测试通过**。本次未启动软件/服务、调用云端、安装卸载、运行构建或任何测试；只新增本文。', '- 本文已更新2026-12-02隔离功能测试结果。执行详情、缺陷、复现命令和逐例证据见[测试报告](TEST_RESULTS_20261202.md)及[机器可读结果](TestResults/20261202/case-results.json)。未修改业务代码；未执行真实安装/卸载或生产账号操作。')
$text = $text.Replace('自动化表示建议通过Core/VM/IPC/存储/HTTP替身或隔离维护夹具执行；不是本次编写或执行自动化代码。', '自动化用例已按覆盖情况实际执行或标受阻；Core/VM/IPC/存储/HTTP替身与隔离维护夹具的结果不得替代真实安装版验收。')
$text = $text.Replace('- **所有测试状态均为「未测试」**。预期列中的「待确认（Q-xx）」属于业务规则状态，不能改写成测试“通过”“阻塞”或推定预期。', '- 测试状态使用「通过、失败、待人工测试、待确认、受阻」。规则未确认的整例保留待确认；参数/故障组不完整的整例标受阻并记录已有部分证据，不按子集推定通过。统计见下方执行摘要。')
$text = $text.Replace('本次没有执行。', '是否实际执行及覆盖限制以本次报告为准。')
$text = $text.Replace('只在未来实现/复用夹具时适用，不是生产调试后门。', '本次使用独立临时文件、管道和操作替身；不提供生产调试后门。')
$text = $text.Replace('| 合计 | 全部状态：未测试 | 249 | 109 | 140 |', '| 合计 | 执行状态见1.3节及逐例行 | 249 | 109 | 140 |')
$text = $text.Replace('后续可复用现有 `tests/FocusApp.Tests`、`installer/tests` 的Core/VM/IPC/SQLite/更新及隔离维护夹具，但本次没有执行、扩写或判定这些测试。', '本次已实际复用并扩写 `tests/FocusApp.Tests`、`installer/tests` 的Core/VM/IPC/SQLite/更新及隔离维护夹具；原始TRX、控制台日志与逐例证据见测试报告。')
if (!$text.Contains('### 1.3 本次执行摘要')) {
    $heading = "### 1.3 本次执行摘要`n`n| 通过 | 失败 | 待人工测试 | 待确认 | 受阻 | 总计 |`n| --- | --- | --- | --- | --- | --- |`n| $($counts['通过']) | $($counts['失败']) | $($counts['待人工测试']) | $($counts['待确认']) | $($counts['受阻']) | 249 |`n`n自动化方法数与清单用例数分开计数；只覆盖部分参数的用例不标通过。完整记录见[本次报告](TEST_RESULTS_20261202.md)。`n`n"
    $text = $text.Replace('## 2. 功能清单与当前源码差异', $heading + '## 2. 功能清单与当前源码差异')
} else {
    $text = [regex]::Replace($text, '(?m)^\| \d+ \| \d+ \| \d+ \| \d+ \| \d+ \| 249 \|$', "| $($counts['通过']) | $($counts['失败']) | $($counts['待人工测试']) | $($counts['待确认']) | $($counts['受阻']) | 249 |")
}
Set-Content -LiteralPath $path -Value $text -Encoding utf8
$lines = [Collections.Generic.List[string]]::new()
$lines.Add('# windowBlocked01 功能测试结果 — 2026-12-02')
$lines.Add('')
$lines.Add('按P0、P1、P2执行，随后对失败和覆盖缺口补测。源码基线为 `89cb16d585a8ca9db282747c21e7dd5e82b9b302` 加任务开始时已有修改。业务源码未改动；原有用户修改保留。')
$lines.Add('')
$lines.Add('| 通过 | 失败 | 待人工测试 | 待确认 | 受阻 | 合计 |')
$lines.Add('| --- | --- | --- | --- | --- | --- |')
$lines.Add("| $($counts['通过']) | $($counts['失败']) | $($counts['待人工测试']) | $($counts['待确认']) | $($counts['受阻']) | 249 |")
$lines.Add('')
$lines.Add("去重并采用最后有效复测结果，共实际执行 **$($summary.AutomatedUnique)** 个自动化参数实例：**$($summary.AutomatedPassed)通过、$($summary.AutomatedFailed)断言失败**。这些是方法/参数实例，不是249条功能用例数量。另有5个安装维护脚本运行成功，其中恢复脚本覆盖19个场景。")
$lines.Add('')
$lines.Add('Windows NT 10.0.26200；仓库本地.NET SDK 10.0.404 / Runtime 10.0.15；Debug 0.3.4。离线锁定依赖构建成功，0警告、0错误；未执行联网漏洞审计，不以构建通过替代功能验证。')
$lines.Add('')
$lines.Add('隔离范围：构建输出、CLI Home、日志、临时库位于 `.verify/functional-regression-20261202` / `.verify/ft`；迁移长路径对照单例使用专用 `C:\Windows\Temp\FocusQA-20261202`。每例独立GUID目录、随机管道、回环代理和HTTP/SCM/注册表/进程操作替身。未对真实服务执行安装、停止或卸载，未使用真实账号、修改系统代理或用户数据库。真实Windows用户、安装版、DPI/多屏、声音、UAC/SCM/VSS及两设备云联调仍需人工/专用环境。')
$lines.Add('')
$lines.Add('## 已确认失败：BUG-001（TC-03-003，P0）')
$lines.Add('')
$lines.Add('预期：不同粒度累计达到配置时长时自然完成，剩余不为正，完成只结算一次。实际：配置1分钟并完成5秒准备后，反复推进1ms共60000ms，仍是Focusing，内部有效时长59.9985105秒、显示剩余1秒；推进137ms组累计60000ms时有效时长59.9999986秒，也未完成。一次推进60000ms正常。共5个边界参数失败，137ms累计60001ms及单次60000ms对照通过。该问题表现为小量累计误差和延迟结算；不代表整条普通专注端到端失败。')
$lines.Add('')
$lines.Add('复现：1.创建固定时钟的FocusSessionEngine；2.Start(1)；3.AdvancePreparationBy(5秒)；4.循环60000次AdvanceFocusBy(1ms)；5.读取State、RemainingFocusSeconds和RemainingFocusProgress；6.对照单次AdvanceFocusBy(60秒)。测试只调用真实计时对象，不改墙钟或业务代码。')
$lines.Add('')
$lines.Add('```powershell')
$lines.Add('.\scripts\Run-FunctionalRegression.ps1 -Phase Build')
$lines.Add(".\scripts\Run-FunctionalRegression.ps1 -Phase P0 -Label reproduce-timer -Filter 'FullyQualifiedName~TC_03_003_' ")
$lines.Add('```')
$lines.Add('')
$lines.Add('证据：[失败详情和堆栈](TestResults/20261202/automated-failures.json)、[原始边界日志](../.verify/functional-regression-20261202/logs/P0-boundaries-final.log)、[TRX](../.verify/functional-regression-20261202/results/P0-boundaries-final.trx)。测试代码：[ChecklistP0Tests.cs](../scripts/functional-regression-tests/ChecklistP0Tests.cs)。')
$lines.Add('')
$lines.Add('## 其余断言失败的处理')
$lines.Add('')
$lines.Add('- 7项旧断言假设强制模式全用户开放或CanUseForcedMode对所有账号返回真；与当前Core/设置行为冲突。TC-04-002及关联权限用例按Q-02待确认，不擅自判业务失败。')
$lines.Add('- 2项抽屉旧断言期望普通夹具子任务上限20，实际显示5。对应Q-07的免费/VIP额度仍待确认；不改断言或业务代码迎合其中一方。')
$lines.Add('- 11项自动规则/提示旧夹具未建立当前实现需要的登录会员条件，出现不启动或无预览。补充明确V前置条件的普通/强制边界测试均通过；这11项保留为夹具/前置条件问题，不能据此认定有效会员路径失败，也不能据此解决Q-06等产品争议。旧失败完整保留于JSON。')
$lines.Add('')
$lines.Add('以上合计20项，加BUG-001的5项，构成25项最终保留的自动化断言失败。原始旧测试没有删除、跳过或改成通过。新增导出测试初版误将RelayCommand当作AsyncCommand，已仅修正新增夹具并复测通过；不计产品缺陷。')
$lines.Add('')
$lines.Add('## 环境问题与复测')
$lines.Add('')
$lines.Add('- 沙箱内VSTest诊断采集/testhost通信超时，在实际用例执行前中止。使用经审查的沙箱外隔离命令后运行正常；未增加生产权限路径。保留[中止日志](../.verify/functional-regression-20261202/logs/P0-collector-aborted.log)。')
$lines.Add('- 首轮长TEMP造成多项SQLite/迁移文件错误。缩短到工作区`.verify/ft`后账号/同步矩阵通过；仅迁移深目录单例进一步用专用Windows临时目录复测通过。长路径失败记录保留，但本次不将夹具异常标为功能失败；也未证明产品任意长部署路径可用。')
$lines.Add('')
$lines.Add('## 执行批次与原始证据')
$lines.Add('')
$lines.Add('| 批次 | 方法/参数数 | 通过 | 失败 | 原始日志 / TRX |')
$lines.Add('| --- | --- | --- | --- | --- |')
foreach ($item in $runSummary) { $lines.Add("| $($item.Run) | $($item.Total) | $($item.Passed) | $($item.Failed) | [日志](../.verify/functional-regression-20261202/logs/$($item.Run).log) / [TRX](../.verify/functional-regression-20261202/results/$($item.Run).trx) |") }
$lines.Add('')
$lines.Add('批次包含重复复测，不能直接相加。每批执行filter、TEMP、UTC起始时间保存在同目录 `results/*-execution.json`；保留完整对象级证据：[全部去重自动化结果](TestResults/20261202/automated-results.json)、[249条结果映射](TestResults/20261202/case-results.json)、[汇总JSON](TestResults/20261202/summary.json)。所有通过项均绑定实际Passed记录；源码阅读、XAML字面检查或子集通过不单独用作整例通过依据。')
$lines.Add('')
$lines.Add('新增4个测试源码文件位于 `scripts/functional-regression-tests/`，由测试项目Compile Link引入；只修改测试工程编译项，业务工程不变。复跑入口：[Run-FunctionalRegression.ps1](../scripts/Run-FunctionalRegression.ps1)，默认P0/P1/P2读取[已审查过滤器](../scripts/functional-regression-suites.json)，清除外部真实账号/SCM opt-in环境变量，测试串行运行。构建后可分别运行 `-Phase P0`、`-Phase P1`、`-Phase P2`；需允许VSTest宿主进程通信。')
$lines.Add('')
$lines.Add('业务源码完整性：[384个源码文件SHA256比对](TestResults/20261202/source-integrity.json)；任务期间变化为0。任务开始时已有Desktop与测试修改未回退或覆盖。')
$lines.Add('')
$lines.Add('安装维护脚本：[恢复19场景](../.verify/functional-regression-20261202/logs/installer-recovery.log)、[分阶段更新回滚](../.verify/functional-regression-20261202/logs/staged-update-lifecycle.log)、[维护文件](../.verify/functional-regression-20261202/logs/maintenance-files.log)、[注册流程替身](../.verify/functional-regression-20261202/logs/service-registration-flow.log)、[ACL/junction](../.verify/functional-regression-20261202/logs/install-path-acl.log)。脚本运行真实生产函数/分支，但SCM与注册表用替身；不能替代真实安装版验收。')
$lines.Add('')
$lines.Add('## 逐例实际结果及未完成部分')
$lines.Add('')
$lines.Add('待人工项沿用TEST_CASES.md原前置条件和操作步骤；待确认项沿用原Q编号。受阻包含部分已经执行但整组未覆盖的情况，原因明确列出；不能解读为产品已经失败。每条自动化方法名称及最终Outcome可在case-results.json展开核对。')
$lines.Add('')
$lines.Add('| 用例 | 优先级 | 状态 | 实际结果 / 剩余条件 | 运行证据 |')
$lines.Add('| --- | --- | --- | --- | --- |')
foreach ($case in $cases) {
    $proof = if ($case.Evidence.Count) { (@($case.Evidence.Run | Sort-Object -Unique) -join '、') + '；' + $case.Evidence.Count + '条' } else { '—' }
    $lines.Add("| $($case.Id) | $($case.Priority) | $($case.Status) | $($case.Actual.Replace('|','/')) | $proof |")
}
Set-Content -LiteralPath (Join-Path $repo 'Docs/TEST_RESULTS_20261202.md') -Value $lines -Encoding utf8
$summary | ConvertTo-Json -Depth 4
