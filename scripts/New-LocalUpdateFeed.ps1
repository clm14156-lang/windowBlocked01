#Requires -Version 7.2
[CmdletBinding()]
param(
    [string]$ClientPayload,
    [string]$ServicePayload,
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [string]$InstallerPath,
    [string]$Notes = '本地增量更新验证',
    [string]$OutputDirectory = (Join-Path (Split-Path -Parent $PSScriptRoot) '.verify\local-update-feed'),
    [switch]$InitializeOnly
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($OutputDirectory)
[IO.Directory]::CreateDirectory($root) | Out-Null
$private = Join-Path $root 'test-signing-private.pem'
$public = Join-Path $root 'test-signing-public.pem'
if (!(Test-Path -LiteralPath $private)) {
    $rsa = [Security.Cryptography.RSA]::Create(3072)
    try {
        [IO.File]::WriteAllText($private, $rsa.ExportPkcs8PrivateKeyPem())
        [IO.File]::WriteAllText($public, $rsa.ExportSubjectPublicKeyInfoPem())
    } finally { $rsa.Dispose() }
}
if ($InitializeOnly) { Write-Output "Development public key: $public"; return }
if (!$ClientPayload -or !$ServicePayload -or !$Version) { throw 'Supply ClientPayload, ServicePayload and Version, or use -InitializeOnly.' }
$arguments = @{ ClientPayload=$ClientPayload; ServicePayload=$ServicePayload; Version=$Version; SigningKeyFile=$private;
    FeedDirectory=(Join-Path $root 'feed'); Notes=$Notes }
if ($InstallerPath) { $arguments.InstallerPath = $InstallerPath }
& (Join-Path (Split-Path -Parent $PSScriptRoot) 'installer\Publish-Update.ps1') @arguments
Write-Output "Development source: `$env:FOCUSTIME_UPDATE_DIRECTORY = '$(Join-Path $root 'feed')'"
Write-Output "Development public key: `$env:FOCUSTIME_UPDATE_PUBLIC_KEY = '$public'"
