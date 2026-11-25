[CmdletBinding(SupportsShouldProcess)]
param()

# Executes the registration script's top-level control flow with process/SCM
# doubles. Native operations are replaced explicitly before any script runs.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$path = Join-Path $repo 'scripts\Install-FocusAppService.ps1'
$tokens = $null; $errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$errors)
if ($errors) { throw ($errors | Out-String) }
$body = ($ast.EndBlock.Statements | Where-Object {
    $_ -isnot [Management.Automation.Language.FunctionDefinitionAst] -and $_.Extent.Text -notlike '. (Join-Path $PSScriptRoot*'
} | ForEach-Object { $_.Extent.Text }) -join [Environment]::NewLine
$controller = '[System.ServiceProcess.ServiceController]::new($serviceName)'
$recovery = '& (Join-Path ([Environment]::SystemDirectory) ''sc.exe'') failure $serviceName ''reset='' 86400 ''actions='' ''restart/3000/restart/10000/restart/30000'''
if (!$body.Contains($controller) -or !$body.Contains($recovery)) { throw 'Review the script doubles after a control-flow change.' }
$body = $body.Replace($controller, '(New-TestController)').Replace($recovery, '$script:Events.Add(''recovery''); $global:LASTEXITCODE=0')
$run = [scriptblock]::Create($body)

function Get-FocusAppInstallPath([string]$Path) { $Path }
function Assert-FocusAppInstallDirectory([string]$Path) { }
function Test-Path { $true }
function Get-CimInstance([string]$ClassName, [string]$Filter) {
    if ($ClassName -eq 'Win32_Service') { $script:Registered }
}
function Set-Service([string]$Name, [string]$StartupType) {
    $script:Events.Add('mode:' + $StartupType); $script:Registered.StartMode = $StartupType
}
function Get-Process([int]$Id) {
    $process = [pscustomobject]@{}
    $process | Add-Member ScriptMethod WaitForExit { param($Timeout) $script:Events.Add('process-exited'); $true }
    $process | Add-Member ScriptMethod Dispose { }
    $process
}
function New-TestController {
    $controller = [pscustomobject]@{}
    $controller | Add-Member ScriptMethod get_Status { 'Running' }
    $controller | Add-Member ScriptMethod Stop { $script:Events.Add('stop') }
    $controller | Add-Member ScriptMethod WaitForStatus { param($Status,$Timeout) $script:Events.Add('scm-stopped') }
    $controller | Add-Member ScriptMethod Dispose { }
    $controller
}
function Set-DataMaintenanceStage([string]$Stage) { $script:Events.Add('stage:' + $Stage) }
function Invoke-FocusAppDataMaintenance([string]$Executable, [string]$Action) {
    $script:Events.Add($Action)
    if ($script:Failure -eq $Action) { throw "FOCUSTIME_DATA_MAINTENANCE: $Action C:\ProgramData specific error" }
}
function Invoke-CimMethod($InputObject,[string]$MethodName,$Arguments) {
    $script:Events.Add('account:' + $Arguments.StartName)
    $script:Registered.StartName = $Arguments.StartName
    if ($script:Failure -eq 'Account') { $script:Registered.StartName = 'other-user' }
    [pscustomobject]@{ ReturnValue=0 }
}
function New-Service([string]$Name,[string]$BinaryPathName,[string]$DisplayName,[string]$StartupType) {
    $script:Events.Add('create-disabled')
    $script:Registered = [pscustomobject]@{ PathName=$BinaryPathName; StartName='LocalSystem'; StartMode=$StartupType; ProcessId=0 }
}
function Get-FocusAppServiceDacl([string]$Name) { 'D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;RP;;;BU)' }
function Set-FocusAppServiceDacl { throw 'The existing fixture DACL should not require modification.' }
function Start-Service([string]$Name) { $script:Events.Add('start') }

$InstallDirectory = 'C:\FocusTime-Test-Only'
foreach ($case in 'Existing','New','Preflight','Prepare','Activate','Account') {
    $script:Events = [Collections.Generic.List[string]]::new()
    $script:Failure = $case
    $script:Registered = if ($case -eq 'New') { $null } else {
        [pscustomobject]@{ PathName='"C:\FocusTime-Test-Only\FocusApp.Service.exe"'; StartName='other-user'; StartMode='Auto'; ProcessId=42 }
    }
    try {
        . $run
        if ($case -notin 'Existing','New') { throw "Expected failure: $case" }
    } catch {
        if ($case -in 'Existing','New') { throw }
        if ($case -eq 'Account') {
            if ($_.Exception.Message -notlike 'FOCUSTIME_SERVICE_ACCOUNT:*') { throw }
        } elseif ($_.Exception.Message -notlike "FOCUSTIME_DATA_MAINTENANCE: $case*C:\ProgramData specific error") { throw }
    }
    $events = $script:Events
    if ($case -eq 'Preflight') {
        if (($events -join ',') -ne 'Preflight') { throw 'Preflight failure changed service/data state.' }
    } else {
        if ($events.IndexOf('Preflight') -gt $events.IndexOf('Prepare')) { throw 'Preflight ran too late.' }
        if ($case -eq 'Existing' -and $events.IndexOf('process-exited') -gt $events.IndexOf('Prepare')) { throw 'Database work preceded process exit.' }
        if ($case -in 'Existing','New') {
            if ($events.IndexOf('Prepare') -gt $events.IndexOf('Activate') -or
                $events.IndexOf('stage:ActivationAuthorized') -gt $events.IndexOf('mode:Manual') -or
                $events.IndexOf('mode:Manual') -gt $events.IndexOf('start')) { throw 'Unsafe activation/start ordering.' }
            if ($script:Registered.StartName -ne 'LocalSystem') { throw 'Successful registration retained the old account.' }
        } elseif ($events.Contains('start') -or $events.Contains('mode:Manual')) { throw "Failed $case enabled the service." }
        if ($case -eq 'Prepare' -and $events.Contains('account:LocalSystem')) { throw 'Failed preparation changed the old account.' }
    }
    "PASS registration flow: $case"
}
