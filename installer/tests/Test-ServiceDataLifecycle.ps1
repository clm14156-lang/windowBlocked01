param([Parameter(Mandatory)][string]$ServiceExecutable)

# Isolated files and controller doubles only: never changes SCM or ProgramData.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$lifecycle = Join-Path $repo 'installer\InstallerLifecycle.ps1'
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($lifecycle, [ref]$tokens, [ref]$errors)
if ($errors) { throw ($errors | Out-String) }
foreach ($name in 'Test-RecoverableServiceInstall', 'Test-DataMaintenanceMayHaveChanged', 'Get-PayloadFiles') {
    $definition = $ast.FindAll({ param($node)
        $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false)
    . ([scriptblock]::Create($definition.Extent.Text))
}
function Assert-FocusAppInstallDirectory([string]$Path) { if ($script:UnsafeDirectory) { throw 'unsafe fixture' } }
$base = [IO.Path]::GetFullPath((Join-Path $repo '.verify\service-data-lifecycle'))
$fixture = Join-Path $base ([guid]::NewGuid().ToString('N'))
$serviceRoot = Join-Path $fixture 'service'
$dataProgress = Join-Path $fixture 'data.stage'
$servicePath = '"' + (Join-Path $serviceRoot 'FocusApp.Service.exe') + '"'
$manifestName = 'FocusTime.InstallManifest.txt'
$ReleaseVersion = [version]'99.0.0'
New-Item -ItemType Directory -Path $serviceRoot -Force | Out-Null
try {
    $files = @('FocusApp.Service.exe', 'FocusApp.Service.dll', 'FocusApp.Service.deps.json', 'FocusApp.Service.runtimeconfig.json')
    Copy-Item -LiteralPath $ServiceExecutable -Destination (Join-Path $serviceRoot 'FocusApp.Service.exe')
    foreach ($file in $files | Select-Object -Skip 1) { [IO.File]::WriteAllText((Join-Path $serviceRoot $file), '') }
    $files | Set-Content -LiteralPath (Join-Path $serviceRoot $manifestName) -Encoding UTF8
    $service = [pscustomobject]@{ PathName=$servicePath; StartMode='Disabled'; State='Stopped'; StartName='LocalSystem' }
    if (!(Test-RecoverableServiceInstall $service)) { throw 'A protected stopped failed-install payload was not recoverable.' }
    'PASS standard-path stopped LocalSystem payload can be repaired'
    foreach ($case in @(@('State','Running'), @('StartMode','Manual'), @('StartName','other-user'), @('PathName','"C:\foreign.exe"'))) {
        $saved = $service.($case[0]); $service.($case[0]) = $case[1]
        if (Test-RecoverableServiceInstall $service) { throw "Unsafe service was adopted: $($case[0])" }
        $service.($case[0]) = $saved
    }
    $script:UnsafeDirectory = $true
    try { $null = Test-RecoverableServiceInstall $service; throw 'Expected directory rejection.' }
    catch { if ($_.Exception.Message -ne 'unsafe fixture') { throw } }
    $script:UnsafeDirectory = $false
    'PASS foreign/running/user-account services and unsafe directories are rejected'
    $foreign = Join-Path $serviceRoot 'foreign.txt'
    [IO.File]::WriteAllText($foreign, 'keep')
    if (Test-RecoverableServiceInstall $service) { throw 'Unlisted program files were adopted.' }
    [IO.File]::Delete($foreign)
    [IO.File]::Delete((Join-Path $serviceRoot 'FocusApp.Service.runtimeconfig.json'))
    if (Test-RecoverableServiceInstall $service) { throw 'Incomplete product payload was adopted.' }
    'PASS unlisted and incomplete program payloads require explicit repair'
    $state = [pscustomobject]@{ DataMaintenanceStarted=$false }
    if (Test-DataMaintenanceMayHaveChanged $state) { throw 'Preflight incorrectly marked data as changed.' }
    $state.DataMaintenanceStarted = $true
    if (!(Test-DataMaintenanceMayHaveChanged $state)) { throw 'Missing progress did not fail closed.' }
    [IO.File]::WriteAllText($dataProgress, 'NotStarted')
    if (Test-DataMaintenanceMayHaveChanged $state) { throw 'Pre-data failure unnecessarily blocked old service restoration.' }
    foreach ($phase in 'Preparing','Prepared','Activating','ActivationAuthorized','ServiceStarted','', 'unknown') {
        [IO.File]::WriteAllText($dataProgress, $phase)
        if (!(Test-DataMaintenanceMayHaveChanged $state)) { throw "Unsafe rollback after stage: $phase" }
    }
    'PASS rollback distinguishes pre-data failure and conservatively blocks all changed/unknown states'
} finally {
    $resolved = [IO.Path]::GetFullPath($fixture)
    if (!$resolved.StartsWith($base.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected fixture cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
