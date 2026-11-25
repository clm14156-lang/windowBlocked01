# Pure controller/process doubles: never touches SCM, registry, real processes or data.
$ErrorActionPreference = 'Stop'
$lifecycle = Join-Path (Split-Path -Parent $PSScriptRoot) 'InstallerLifecycle.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($lifecycle, [ref]$tokens, [ref]$errors)
if ($errors) { throw ($errors | Out-String) }
$definition = $ast.FindAll({ param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Stop-OwnedServiceForMaintenance'
}, $false)
. ([scriptblock]::Create($definition.Extent.Text))
$serviceName = 'FocusAppService'

function Get-OwnedService { $script:FakeService }
function Set-Service([string]$Name, [string]$StartupType) { $script:Events.Add("startup:$StartupType") }
function Get-Process([int]$Id) { $script:Events.Add('capture-process'); $script:FakeProcess }
function New-ServiceController { $script:FakeController }

function New-Fixture([string]$Status, [bool]$ProcessExits) {
    $script:Events = [Collections.Generic.List[string]]::new()
    $script:InitialStatus = $Status
    $script:ProcessExits = $ProcessExits
    $script:FakeService = [pscustomobject]@{ ProcessId = 42; StartMode = 'Auto' }
    $script:FakeProcess = [pscustomobject]@{}
    $script:FakeProcess | Add-Member ScriptMethod WaitForExit { param($Timeout) $script:Events.Add('process-exit'); $script:ProcessExits }
    $script:FakeProcess | Add-Member ScriptMethod Dispose { $script:Events.Add('dispose-process') }
    $script:FakeController = [pscustomobject]@{}
    $script:FakeController | Add-Member ScriptMethod get_Status { $script:InitialStatus }
    $script:FakeController | Add-Member ScriptMethod Stop { $script:Events.Add('stop') }
    $script:FakeController | Add-Member ScriptMethod WaitForStatus { param($Status, $Timeout) $script:Events.Add('scm-stopped') }
    $script:FakeController | Add-Member ScriptMethod Dispose { $script:Events.Add('dispose-controller') }
}

New-Fixture 'Running' $true
Stop-OwnedServiceForMaintenance
$actual = $script:Events -join ','
if ($actual -ne 'startup:Disabled,capture-process,stop,scm-stopped,process-exit,dispose-controller,dispose-process') {
    throw "Unexpected stop/wait ordering: $actual"
}
'PASS disable precedes stopping; process exit follows SCM stop; both handles disposed'

New-Fixture 'Stopped' $true
Stop-OwnedServiceForMaintenance
if ($script:Events -notcontains 'process-exit' -or $script:Events -contains 'stop') {
    throw 'SCM Stopped incorrectly bypassed process teardown verification.'
}
'PASS SCM Stopped still waits for a lingering process'

New-Fixture 'Running' $false
try { Stop-OwnedServiceForMaintenance; throw 'Expected a process-exit timeout.' }
catch { if ($_.Exception.Message -notlike 'FOCUSTIME_DATA_BUSY:*') { throw } }
if ($script:Events -notcontains 'dispose-controller' -or $script:Events -notcontains 'dispose-process') {
    throw 'The timeout leaked a controller/process handle.'
}
'PASS process-exit timeout stops maintenance and disposes handles'

$script:FakeService = $null
$script:Events.Clear()
Stop-OwnedServiceForMaintenance
if ($script:Events.Count) { throw 'Missing service performed maintenance actions.' }
'PASS a missing service does not invoke SCM or process operations'
