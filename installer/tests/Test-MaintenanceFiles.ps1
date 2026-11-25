# Runs without elevation and never calls the live Service Control Manager.
$ErrorActionPreference = 'Stop'
$lifecycle = Join-Path (Split-Path -Parent $PSScriptRoot) 'InstallerLifecycle.ps1'
$policy = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'scripts\FocusAppInstallDirectory.ps1'
. $policy
$tokens = $null
$errors = $null
$ast = [Management.Automation.Language.Parser]::ParseFile($lifecycle, [ref]$tokens, [ref]$errors)
if ($errors) { throw ($errors | Out-String) }
$functions = $ast.FindAll({ param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] }, $false)
foreach ($name in 'Copy-InstallTree', 'Get-PayloadFiles', 'Get-UninstallServiceFiles', 'Remove-UninstallServiceFiles', 'Remove-PayloadFiles', 'Get-LegacyUninstaller') {
    . ([scriptblock]::Create(($functions | Where-Object Name -eq $name).Extent.Text))
}

# The test owns its temporary paths. Production ACL validation is exercised by Inno tests.
function Assert-FocusAppInstallDirectory([string]$Path) {
    if (!(Test-FocusAppDirectoryPath $Path)) { throw "Missing fixture directory: $Path" }
}

$verificationRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\.verify\installer-maintenance-files'))
$root = (New-Item -ItemType Directory -Path (Join-Path $verificationRoot ([guid]::NewGuid().ToString('N'))) -Force).FullName
$source = Join-Path $root 'source'
$backup = Join-Path $root 'backup'
$serviceRoot = Join-Path $root 'service'
$manifestName = 'FocusTime.InstallManifest.txt'
$fixture = Join-Path $source 'data.dll'
$backupFile = Join-Path $backup 'data.dll'
$target = Join-Path $serviceRoot 'data.dll'
try {
    $legacyExe = Join-Path $source 'unins012.exe'
    if ((Get-LegacyUninstaller ('"' + $legacyExe + '" /LOG') $source) -ne $legacyExe -or
        (Get-LegacyUninstaller ('"' + $legacyExe + '"') $source) -ne $legacyExe -or
        (Get-LegacyUninstaller ('"' + (Join-Path $backup 'unins012.exe') + '" /LOG') $source) -or
        (Get-LegacyUninstaller ('"' + (Join-Path $source 'other.exe') + '"') $source)) {
        throw 'Unexpected registered legacy uninstaller selection.'
    }
    Write-Output 'PASS registered legacy uninstaller permits arguments and is confined to the product directory'

    [IO.Directory]::CreateDirectory((Join-Path $source 'assets\empty')) | Out-Null
    $data = [byte[]](255, 42, 7, 1, 0)
    [IO.File]::WriteAllBytes($fixture, $data)
    $stamp = [datetime]::UtcNow.AddDays(-2)
    [IO.File]::SetLastWriteTimeUtc($fixture, $stamp)
    [IO.File]::SetAttributes($fixture, [IO.FileAttributes]'ReadOnly, Hidden')
    Copy-InstallTree $source $backup
    if (!(Test-Path -LiteralPath (Join-Path $backup 'assets\empty') -PathType Container) -or
        [IO.File]::GetAttributes($backupFile) -ne [IO.File]::GetAttributes($fixture) -or
        [IO.File]::GetLastWriteTimeUtc($backupFile) -ne [IO.File]::GetLastWriteTimeUtc($fixture)) {
        throw 'The backup did not preserve empty directories, file attributes and modification times.'
    }
    Copy-InstallTree $source $serviceRoot
    Copy-InstallTree $backup $serviceRoot
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($target)) -ne [Convert]::ToBase64String($data)) {
        throw 'The restore did not preserve the contents of the original file.'
    }
    [IO.File]::SetAttributes($target, [IO.FileAttributes]::Normal)
    Write-Output 'PASS copy and rollback restoration preserve files, attributes, times and empty directories'

    try { $null = Get-UninstallServiceFiles; throw 'Expected missing manifest check' }
    catch { if ($_.Exception.Message -notlike 'FOCUSTIME_UNINSTALL_FILES:*') { throw } }
    if (!(Test-Path -LiteralPath $target)) { throw 'Manifest preflight deleted a file.' }
    $manifest = Join-Path $serviceRoot $manifestName
    [IO.File]::WriteAllLines($manifest, [string[]]@('data.dll'))
    $files = @(Get-UninstallServiceFiles)
    $handle = [IO.File]::Open($target, 'Open', 'Read', 'None')
    try {
        try { Remove-UninstallServiceFiles $files; throw 'Expected locked file error' }
        catch { if ($_.Exception.Message -notlike '*data.dll:*') { throw } }
        if (!(Test-Path -LiteralPath $manifest)) { throw 'The manifest was deleted after partial cleanup.' }
    } finally { $handle.Dispose() }
    Remove-UninstallServiceFiles $files
    [IO.File]::WriteAllText((Join-Path $serviceRoot 'unins000.exe'), 'Inno owns this fixture')
    [IO.Directory]::Delete((Join-Path $serviceRoot 'assets\empty'))
    [IO.Directory]::Delete((Join-Path $serviceRoot 'assets'))
    if (@(Get-UninstallServiceFiles).Count -ne 0 -or (Test-Path -LiteralPath $target) -or (Test-Path -LiteralPath $manifest)) {
        throw 'Uninstall cleanup retry did not finish.'
    }
    Write-Output 'PASS manifest preflight prevents accidental cleanup, locked file preserves manifest, retry succeeds'
} finally {
    $resolved = [IO.Path]::GetFullPath($root)
    if (!$resolved.StartsWith($verificationRoot.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Unexpected fixture path: $resolved"
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
