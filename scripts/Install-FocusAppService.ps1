#Requires -RunAsAdministrator
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$InstallDirectory,
    [string]$PreviousBinaryPath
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
if (-not $PSCmdlet.ShouldProcess($binaryPath, 'Configure and start FocusApp Windows service')) { return }

if ($registered) {
    if ($registered.PathName -ne $binaryPath) {
        $result = Invoke-CimMethod -InputObject $registered -MethodName Change -Arguments @{ PathName = $binaryPath }
        if ($result.ReturnValue -ne 0) { throw "Changing the FocusApp service executable failed: $($result.ReturnValue)." }
    }
    Set-Service -Name $serviceName -StartupType Manual
} else {
    New-Service -Name $serviceName -BinaryPathName $binaryPath -DisplayName 'FocusApp Service' -StartupType Manual | Out-Null
}

# Users may start the protected service on demand, but may not stop it through
# SCM and thereby bypass the service-side forced-focus exit decision.
$sc = Join-Path ([Environment]::SystemDirectory) 'sc.exe'
$sddlOutput = & $sc sdshow $serviceName
if ($LASTEXITCODE -ne 0) { throw 'Could not read the service access descriptor.' }
$sddl = ($sddlOutput | Where-Object { $_ -match '^D:' } | Select-Object -First 1).Trim()
$descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($sddl)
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
    & $sc sdset $serviceName $descriptor.GetSddlForm([Security.AccessControl.AccessControlSections]::All) | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Could not grant on-demand service start access.' }
}

& (Join-Path ([Environment]::SystemDirectory) 'sc.exe') failure $serviceName 'reset=' 86400 'actions=' 'restart/3000/restart/10000/restart/30000'
if ($LASTEXITCODE -ne 0) { throw 'Could not configure Windows service recovery.' }

Start-Service -Name $serviceName
