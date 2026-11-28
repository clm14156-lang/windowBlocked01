#Requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ManifestPath,
    [Parameter(Mandatory)][string]$PublicKeyFile,
    [Parameter(Mandatory)][string]$OutputFile
)
$ErrorActionPreference = 'Stop'
$bytes = [IO.File]::ReadAllBytes((Get-Item -LiteralPath $ManifestPath).FullName)
$signature = [IO.File]::ReadAllBytes((Join-Path ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($ManifestPath))) 'manifest.sig'))
$rsa = [Security.Cryptography.RSA]::Create()
try {
    $rsa.ImportFromPem([IO.File]::ReadAllText((Get-Item -LiteralPath $PublicKeyFile).FullName))
    if ($rsa.KeySize -lt 3072 -or !$rsa.VerifyData($bytes,$signature,[Security.Cryptography.HashAlgorithmName]::SHA256,[Security.Cryptography.RSASignaturePadding]::Pss)) {
        throw 'Update manifest signature is not valid.'
    }
} finally { $rsa.Dispose() }
$manifest = [Text.Encoding]::UTF8.GetString($bytes) | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or $manifest.platform -ne 'win-x64') { throw 'Unsupported manifest.' }
$registration = Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}_is1'
$roots = @{ client=$registration.'Inno Setup: App Path'; service=(Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'FocusApp Service') }
$results = foreach ($file in $manifest.files) {
    if (!$roots.ContainsKey($file.component)) { throw 'Unknown component.' }
    $prefix = [IO.Path]::GetFullPath($roots[$file.component]).TrimEnd('\') + '\'
    $path = [IO.Path]::GetFullPath((Join-Path $prefix $file.path.Replace('/','\')))
    if (!$path.StartsWith($prefix,[StringComparison]::OrdinalIgnoreCase)) { throw 'Manifest path escaped the installed root.' }
    $exists = Test-Path -LiteralPath $path -PathType Leaf
    $matches = $exists -and (Get-Item -LiteralPath $path).Length -eq $file.size -and (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -eq $file.sha256
    [ordered]@{ component=$file.component; path=$file.path; matches=$matches }
}
$failed = @($results | Where-Object { !$_.matches })
$report = [ordered]@{ capturedAt=[DateTimeOffset]::Now; manifestVersion=$manifest.version; signatureVerified=$true;
    installedVersion=$registration.DisplayVersion; checkedFiles=$results.Count; mismatchedFiles=$failed.Count; files=@($results) }
$parent = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($OutputFile))
[IO.Directory]::CreateDirectory($parent) | Out-Null
$report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $OutputFile -Encoding utf8
Write-Output "Signature verified; $($results.Count) installed files checked; $($failed.Count) mismatches."
if ($failed.Count -gt 0 -or $registration.DisplayVersion -ne $manifest.version) { throw 'Installed files or registration do not match the signed target version.' }
