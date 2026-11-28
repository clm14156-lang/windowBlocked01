#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ClientPayload,
    [Parameter(Mandatory)][string]$ServicePayload,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][string]$SigningKeyFile,
    [Parameter(Mandatory)][string]$FeedDirectory,
    [string]$InstallerPath,
    [string]$Notes = '',
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$MinUpdaterVersion = '1.0.0'
)

$ErrorActionPreference = 'Stop'
$ClientPayload = (Get-Item -LiteralPath $ClientPayload).FullName
$ServicePayload = (Get-Item -LiteralPath $ServicePayload).FullName
$feed = [IO.Path]::GetFullPath($FeedDirectory)
foreach ($root in $ClientPayload,$ServicePayload) {
    if ($feed -eq $root -or $feed.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw 'The update feed must be outside the source payload directories.'
    }
    foreach ($directory in @((Get-Item -LiteralPath $root)) + @(Get-ChildItem -LiteralPath $root -Directory -Recurse -Force)) {
        if ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Payload directories cannot be links.' }
    }
}
if ([IO.File]::ReadAllText((Join-Path $ClientPayload 'FocusTime.ReleaseVersion.txt')).Trim() -ne $Version) {
    throw 'Client release marker differs from the update version.'
}
$release = Join-Path $feed $Version
if (Test-Path -LiteralPath $release) { throw "A published version is immutable: $Version" }
if ($Notes.Length -gt 16000) { throw 'Release notes are too long.' }
$rsa = [Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem([IO.File]::ReadAllText((Get-Item -LiteralPath $SigningKeyFile).FullName))
    if ($rsa.KeySize -lt 3072) { throw 'Update signing requires RSA 3072 bits or stronger.' }
    # Build in a sibling candidate; latest.json is promoted only after all artifacts exist.
    [IO.Directory]::CreateDirectory($feed) | Out-Null
    $candidate = Join-Path $feed ('.candidate-' + [guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($candidate) | Out-Null
    $files = @()
    foreach ($component in 'client','service') {
        $root = if ($component -eq 'client') { $ClientPayload } else { $ServicePayload }
        foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File | Sort-Object FullName) {
            if ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Release files cannot be links.' }
            $relative = $file.FullName.Substring($root.Length + 1).Replace('\','/')
            if ($relative -match '(^|/)(\.\.?|[^/]*[ .])(/|$)' -or $relative -match '[\\:<>"|?*%#\x00-\x1f]') { throw "Unsupported release path: $relative" }
            $destination = Join-Path $candidate "files/$component/$relative"
            [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination)) | Out-Null
            [IO.File]::Copy($file.FullName, $destination)
            $files += [ordered]@{ component=$component; path=$relative; size=([IO.FileInfo]$destination).Length;
                sha256=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant(); download="$Version/files/$component/$relative" }
        }
        $expected = @($files | Where-Object { $_.component -eq $component -and $_.path -ne 'FocusTime.InstallManifest.txt' } | ForEach-Object path | Sort-Object)
        $inventory = @([IO.File]::ReadAllLines((Join-Path $root 'FocusTime.InstallManifest.txt')) | ForEach-Object { $_.Replace('\','/') } | Sort-Object)
        if (@(Compare-Object $expected $inventory).Count -ne 0) { throw "Install manifest does not match the complete $component payload." }
    }
    $installer = $null
    if ($InstallerPath) {
        $destination = Join-Path $candidate 'installer.exe'
        [IO.File]::Copy((Get-Item -LiteralPath $InstallerPath).FullName, $destination)
        $installer = [ordered]@{ size=([IO.FileInfo]$destination).Length;
            sha256=(Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant(); download="$Version/installer.exe" }
    }
    if (!$files.Count -or $files.Count -gt 20000) { throw 'Unexpected release file count.' }
    $manifest = [ordered]@{ schemaVersion=1; version=$Version; platform='win-x64'; minUpdaterVersion=$MinUpdaterVersion;
        notes=$Notes; files=@($files); fullInstaller=$installer }
    $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($manifest | ConvertTo-Json -Depth 8))
    if ($bytes.Length -gt 8MB) { throw 'Update manifest exceeds the size limit.' }
    $signature = $rsa.SignData($bytes, [Security.Cryptography.HashAlgorithmName]::SHA256, [Security.Cryptography.RSASignaturePadding]::Pss)
    [IO.File]::WriteAllBytes((Join-Path $candidate 'manifest.json'), $bytes)
    [IO.File]::WriteAllBytes((Join-Path $candidate 'manifest.sig'), $signature)
    [IO.Directory]::Move($candidate, $release)
    $index = [ordered]@{ version=$Version; manifest="$Version/manifest.json"; signature="$Version/manifest.sig" } | ConvertTo-Json
    $temporaryIndex = Join-Path $feed ('latest-' + [guid]::NewGuid().ToString('N') + '.tmp')
    [IO.File]::WriteAllText($temporaryIndex, $index, [Text.UTF8Encoding]::new($false))
    [IO.File]::Move($temporaryIndex, (Join-Path $feed 'latest.json'), $true)
    Write-Output "Published signed file update $Version ($($files.Count) files): $feed"
} finally { $rsa.Dispose() }
