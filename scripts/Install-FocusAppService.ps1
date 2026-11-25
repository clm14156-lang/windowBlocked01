#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$InstallDirectory,
    [string]$PreviousBinaryPath,
    [string]$MaintenanceProgressFile
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'FocusAppInstallDirectory.ps1')
if (!$InstallDirectory) { $InstallDirectory = Get-FocusAppServiceDirectory }
$installRoot = Get-FocusAppInstallPath $InstallDirectory
Assert-FocusAppInstallDirectory $installRoot

if (!(Test-Path -LiteralPath (Join-Path $installRoot 'FocusApp.Service.exe') -PathType Leaf)) {
    throw 'The FocusApp service installation is missing FocusApp.Service.exe.'
}

$serviceName = 'FocusAppService'
$binaryPath = '"{0}"' -f (Join-Path $installRoot 'FocusApp.Service.exe')
$registered = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
if ($registered -and $registered.PathName -notin @($binaryPath, $PreviousBinaryPath)) {
    throw "The existing $serviceName service uses a different executable path."
}
if (-not $PSCmdlet.ShouldProcess($binaryPath, 'Prepare service data and configure LocalSystem Windows service')) { return }

function Set-DataMaintenanceStage([string]$Stage) {
    if ($MaintenanceProgressFile) {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Stage)
        $stream = [IO.FileStream]::new($MaintenanceProgressFile, [IO.FileMode]::Create, [IO.FileAccess]::Write, [IO.FileShare]::Read)
        try { $stream.Write($bytes, 0, $bytes.Length); $stream.Flush($true) } finally { $stream.Dispose() }
    }
    [Console]::WriteLine('FOCUSTIME_DATA_STAGE: ' + $Stage)
}

function Invoke-FocusAppDataMaintenance([string]$Executable, [string]$Action) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable, ('--service-data-maintenance ' + $Action))
    $start.WorkingDirectory = [IO.Path]::GetDirectoryName($Executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $helper = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $helper.StandardOutput.ReadToEndAsync()
        $stderr = $helper.StandardError.ReadToEndAsync()
        $helper.WaitForExit()
        $output = ($stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()).Trim()
        if ($output) { [Console]::WriteLine($output) }
        if ($helper.ExitCode -ne 0) {
            throw "FOCUSTIME_DATA_MAINTENANCE: $Action failed (exit $($helper.ExitCode)). $output"
        }
    } finally { $helper.Dispose() }
}

$maintenance = Join-Path $installRoot 'FocusApp.Service.exe'
Invoke-FocusAppDataMaintenance $maintenance 'Preflight'

# Standalone registration observes the same maintenance boundary as Inno. Never
# migrate while a client/old console service may still have a database connection.
$clients = @(Get-CimInstance Win32_Process -Filter "Name='FocusApp.Desktop.exe' OR Name='FocusApp.Agent.exe'")
if ($clients.Count) { throw 'FOCUSTIME_DATA_BUSY: Save and exit all FocusApp clients before installing the service.' }
if ($registered) {
    Set-Service -Name $serviceName -StartupType Disabled
    $previousProcess = if ($registered.ProcessId) {
        try { Get-Process -Id $registered.ProcessId -ErrorAction Stop }
        catch [Microsoft.PowerShell.Commands.ProcessCommandException] { $null }
    } else { $null }
    Add-Type -AssemblyName System.ServiceProcess
    $controller = [System.ServiceProcess.ServiceController]::new($serviceName)
    try {
        if ($controller.get_Status() -ne 'Stopped') {
            if ($controller.get_Status() -ne 'StopPending') { $controller.Stop() }
            $controller.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(25))
        }
        if ($previousProcess -and !$previousProcess.WaitForExit(30000)) {
            throw 'FOCUSTIME_DATA_BUSY: The old service process has not exited.'
        }
    } finally {
        $controller.Dispose()
        if ($previousProcess) { $previousProcess.Dispose() }
    }
}

Set-DataMaintenanceStage 'Preparing'
Invoke-FocusAppDataMaintenance $maintenance 'Prepare'
Set-DataMaintenanceStage 'Prepared'

if ($registered) {
    $result = Invoke-CimMethod -InputObject $registered -MethodName Change -Arguments @{
        PathName = $binaryPath; StartName = 'LocalSystem'; StartPassword = ''
    }
    if ($result.ReturnValue -ne 0) { throw "Configuring the LocalSystem service failed: $($result.ReturnValue)." }
} else {
    New-Service -Name $serviceName -BinaryPathName $binaryPath -DisplayName 'FocusApp Service' -StartupType Disabled | Out-Null
}

$configured = Get-CimInstance Win32_Service -Filter "Name='$serviceName'"
if ($configured.StartName -notin 'LocalSystem', 'NT AUTHORITY\SYSTEM' -or
    $configured.PathName -ne $binaryPath -or $configured.StartMode -ne 'Disabled') {
    throw 'FOCUSTIME_SERVICE_ACCOUNT: Could not verify the disabled LocalSystem service configuration.'
}

# Users may start the protected service on demand, but may not stop it through
# SCM and thereby bypass the service-side forced-focus exit decision.
$descriptor = [Security.AccessControl.RawSecurityDescriptor]::new((Get-FocusAppServiceDacl $serviceName))
$users = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
$hasStart = $false
foreach ($ace in $descriptor.DiscretionaryAcl) {
    if ($ace -is [Security.AccessControl.CommonAce] -and $ace.SecurityIdentifier -eq $users -and
        $ace.AceQualifier -eq [Security.AccessControl.AceQualifier]::AccessAllowed -and ($ace.AccessMask -band 0x10)) { $hasStart = $true }
}
if (!$hasStart) {
    $descriptor.DiscretionaryAcl.InsertAce($descriptor.DiscretionaryAcl.Count,
        [Security.AccessControl.CommonAce]::new([Security.AccessControl.AceFlags]::None,
            [Security.AccessControl.AceQualifier]::AccessAllowed, 0x10, $users, $false, $null))
    Set-FocusAppServiceDacl $serviceName $descriptor.GetSddlForm([Security.AccessControl.AccessControlSections]::Access)
}

if (!$registered) {
    & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') failure $serviceName 'reset=' 86400 'actions=' 'restart/3000/restart/10000/restart/30000'
    if ($LASTEXITCODE -ne 0) { throw 'Could not configure Windows service recovery.' }
}

# Persist permission to start BEFORE enabling SCM starts (including Agent starts).
Set-DataMaintenanceStage 'Activating'
Invoke-FocusAppDataMaintenance $maintenance 'Activate'
Set-DataMaintenanceStage 'ActivationAuthorized'
Set-Service -Name $serviceName -StartupType Manual
Start-Service -Name $serviceName
Set-DataMaintenanceStage 'ServiceStarted'
