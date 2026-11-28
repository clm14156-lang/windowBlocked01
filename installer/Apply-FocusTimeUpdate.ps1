#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TransactionDirectory,
    [Parameter(Mandatory)][string]$InstallDirectory,
    [Parameter(Mandatory)][version]$ReleaseVersion,
    [switch]$RecoveryOnly
)

$ErrorActionPreference = 'Stop'
$env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
. (Join-Path $PSScriptRoot 'FocusAppInstallDirectory.ps1')
$lifecycle = Join-Path $PSScriptRoot 'InstallerLifecycle.ps1'
$maintenance = Join-Path $TransactionDirectory 'maintenance'
$registry = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}_is1'
$powershell = Join-Path $PSHOME 'powershell.exe'
if (!(Test-Path -LiteralPath $powershell)) { $powershell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe' }

function Invoke-UpdateLifecycle([string]$Action) {
    $arguments = @('-NoProfile','-NonInteractive','-ExecutionPolicy','Bypass','-File',$lifecycle,
        '-Action',$Action,'-InstallDirectory',$InstallDirectory,'-TransactionDirectory',$maintenance,
        '-ReleaseVersion',$ReleaseVersion.ToString())
    if ($Action -eq 'Install') {
        $arguments += @('-ApplyStagedClient','-ServiceScript',(Join-Path $maintenance 'service-staging\Install-FocusAppService.ps1'))
    }
    & $powershell @arguments
    if ($LASTEXITCODE -ne 0) { throw "Update lifecycle $Action failed: $LASTEXITCODE" }
}

try {
    Assert-FocusAppInstallDirectory $InstallDirectory -Client
    Assert-FocusAppInstallDirectory (Get-FocusAppServiceDirectory)
    if ($RecoveryOnly) {
        if (!(Test-Path -LiteralPath (Join-Path $maintenance 'state.clixml'))) { throw 'No prepared maintenance transaction to recover.' }
        Invoke-UpdateLifecycle 'Rollback'
        $restoredVersion = [version]([IO.File]::ReadAllText((Join-Path $InstallDirectory 'FocusTime.ReleaseVersion.txt')).Trim())
        Set-ItemProperty -LiteralPath $registry -Name DisplayVersion -Value $restoredVersion.ToString()
        exit 0
    }
    if (Test-Path -LiteralPath $maintenance) { throw 'Maintenance transaction already exists; use recovery.' }
    [IO.Directory]::CreateDirectory($maintenance, (Get-FocusAppProtectedDirectorySecurity)) | Out-Null
    # The C# helper already verified and copied every signed file into this private tree.
    foreach ($part in @(@('client','client-staging'), @('service','service-staging'))) {
        [IO.Directory]::Move((Join-Path $TransactionDirectory ('payload\' + $part[0])), (Join-Path $maintenance $part[1]))
    }
    $previousVersion = (Get-ItemProperty -LiteralPath $registry).DisplayVersion
    try {
        Invoke-UpdateLifecycle 'Prepare'
        Invoke-UpdateLifecycle 'Verify'
        Invoke-UpdateLifecycle 'Install'
        Set-ItemProperty -LiteralPath $registry -Name DisplayVersion -Value $ReleaseVersion.ToString()
        Invoke-UpdateLifecycle 'Commit'
    } catch {
        $failure = $_
        try {
            Invoke-UpdateLifecycle 'Rollback'
            Set-ItemProperty -LiteralPath $registry -Name DisplayVersion -Value $previousVersion
        } catch { Write-Error -ErrorAction Continue "Rollback requires repair: $_" }
        throw $failure
    }
    try { & (Join-Path $PSScriptRoot 'Launch-FocusApp.ps1') -InstallDirectory $InstallDirectory }
    catch { Write-Warning "Update committed. Please start the client from its shortcut: $_" }
    exit 0
} catch {
    Write-Error -ErrorAction Continue $_
    exit 1
}
