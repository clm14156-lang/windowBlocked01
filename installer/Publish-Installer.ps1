[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')]
    [string]$Version,
    [string]$InnoCompiler,
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string]$InnoCompilerSha256,
    [uri]$ApiBaseUrl,
    [uri]$MembershipUrl,
    [string]$MembershipTrustFile,
    [switch]$SkipMembershipServerCheck,
    [switch]$ReusePublish,
    [switch]$UnsignedTestBuild,
    [string]$SignToolPath,
    [ValidatePattern('^[0-9a-fA-F]{40}$')]
    [string]$SigningCertificateThumbprint,
    [switch]$LocalMachineCertificate,
    [uri]$TimestampUrl,
    [string]$UpdatePublicKeyFile,
    [uri]$UpdateFeedUrl,
    [uri]$UpdateApiBaseUrl,
    [string]$UpdateSigningKeyFile,
    [string]$UpdateFeedDirectory,
    [string]$UpdateNotes = '',
    [string]$LocalUpdateDirectory,
    [string]$WorkDirectory
)

$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
if (!$PSBoundParameters.ContainsKey('Version')) {
    $buildProperties = [xml](Get-Content -LiteralPath (Join-Path $repository 'Directory.Build.props') -Raw)
    $versionNode = $buildProperties.SelectSingleNode('/Project/PropertyGroup/Version')
    if ($null -eq $versionNode) { throw 'Directory.Build.props must define the default product Version.' }
    $Version = $versionNode.InnerText.Trim()
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    throw 'The product Version must contain three numeric components (major.minor.patch).'
}
$work = if ($WorkDirectory) { [IO.Path]::GetFullPath($WorkDirectory).TrimEnd('\') } else { Join-Path $repository '.codex-build\installer' }
if ($work -eq [IO.Path]::GetPathRoot($work).TrimEnd('\') -or $work -eq $repository -or
    $repository.StartsWith($work + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unsafe installer work directory.' }
$payload = Join-Path $work 'payload'
$servicePayload = Join-Path $work 'service-payload'
$installerHelpers = Join-Path $work 'installer-helpers'
$distribution = Join-Path $work 'dist'
$components = 'FocusApp.Desktop', 'FocusApp.Agent', 'FocusApp.Service'
$sdkVersion = (Get-Content -LiteralPath (Join-Path $repository 'global.json') -Raw | ConvertFrom-Json).sdk.version
$runtimeVersion = ([xml](Get-Content -LiteralPath (Join-Path $repository 'Directory.Build.props') -Raw)).Project.PropertyGroup.FocusTimeRuntimeVersion
$nugetConfig = Join-Path $repository 'NuGet.Config'
$dotnetCli = Join-Path $repository ".dotnet\sdk-$sdkVersion\dotnet.exe"
if (!(Test-Path -LiteralPath $dotnetCli -PathType Leaf)) {
    $dotnetCli = (Get-Command dotnet.exe -CommandType Application | Select-Object -First 1).Source
}

if (!$UnsignedTestBuild -and !$ApiBaseUrl) {
    throw 'A formal release requires an explicit HTTPS -ApiBaseUrl.'
}
if ($ApiBaseUrl -and (!$ApiBaseUrl.IsAbsoluteUri -or
        ($ApiBaseUrl.Scheme -ne 'https' -and !($UnsignedTestBuild -and $ApiBaseUrl.Scheme -eq 'http' -and $ApiBaseUrl.IsLoopback)) -or
        $ApiBaseUrl.UserInfo -or $ApiBaseUrl.Query -or $ApiBaseUrl.Fragment -or !$ApiBaseUrl.AbsolutePath.EndsWith('/'))) {
    throw 'The release API URL must be absolute HTTPS, end in /, and contain no credentials, query or fragment.'
}
if (!$UnsignedTestBuild -and !$MembershipUrl) {
    throw 'A formal release requires an explicit HTTPS -MembershipUrl.'
}
if ($MembershipUrl -and (!$MembershipUrl.IsAbsoluteUri -or $MembershipUrl.Scheme -ne 'https' -or
        $MembershipUrl.UserInfo -or $MembershipUrl.Query -or $MembershipUrl.Fragment)) {
    throw 'The membership page URL must be absolute HTTPS and contain no credentials, query or fragment.'
}
if (!$UnsignedTestBuild -and $ReusePublish) {
    throw 'A formal release requires a fresh production publish. -ReusePublish is only for unsigned test builds.'
}
$productionBuild = (!$UnsignedTestBuild).ToString().ToLowerInvariant()
if ($PSVersionTable.PSVersion -lt [version]'7.2') { throw 'Packaging requires PowerShell 7.2 or later.' }
if ($SkipMembershipServerCheck -and !$UnsignedTestBuild) { throw 'A formal release must verify the running membership signing key.' }
if ($LocalUpdateDirectory -and (!$UnsignedTestBuild -or $UpdateFeedUrl -or $UpdateApiBaseUrl -or !$UpdatePublicKeyFile -or ![IO.Path]::IsPathFullyQualified($LocalUpdateDirectory))) {
    throw 'A packaged local update directory requires an unsigned test build, a public key, an absolute path and no HTTPS update feed.'
}
if ($LocalUpdateDirectory) { $LocalUpdateDirectory = [IO.Path]::GetFullPath($LocalUpdateDirectory) }
if ($UpdateApiBaseUrl -and ($UpdateFeedUrl -or !$UpdatePublicKeyFile -or !$UpdateApiBaseUrl.IsAbsoluteUri -or
    ($UpdateApiBaseUrl.Scheme -ne 'https' -and !($UnsignedTestBuild -and $UpdateApiBaseUrl.Scheme -eq 'http' -and $UpdateApiBaseUrl.IsLoopback)) -or
    $UpdateApiBaseUrl.UserInfo -or $UpdateApiBaseUrl.Query -or $UpdateApiBaseUrl.Fragment -or !$UpdateApiBaseUrl.AbsolutePath.EndsWith('/'))) {
    throw 'An update API requires a public key, HTTPS (unsigned tests may use loopback HTTP), a trailing / and no static/local feed.'
}
. (Join-Path $PSScriptRoot 'MembershipReleaseTrust.ps1')
if (!$MembershipTrustFile) { $MembershipTrustFile = Join-Path $repository 'src\FocusApp.Service\Config\MembershipTrust.json' }
$effectiveApi = if ($ApiBaseUrl) { $ApiBaseUrl } else { [uri]'http://127.0.0.1:5080/' }
$releaseTrust = Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl $effectiveApi -TrustFile $MembershipTrustFile -SkipServerCheck:$SkipMembershipServerCheck
$trustInputDirectory = Join-Path $work 'release-input'
New-Item -ItemType Directory -Path $trustInputDirectory -Force | Out-Null
$trustInput = Join-Path $trustInputDirectory 'MembershipTrust.json'
$releaseTrust | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $trustInput -Encoding utf8
$updateTrustInput = Join-Path $trustInputDirectory 'UpdateTrust.json'
$updatePublicKey = ''
if ($UpdatePublicKeyFile) {
    $updatePublicKey = [IO.File]::ReadAllText((Get-Item -LiteralPath $UpdatePublicKeyFile).FullName)
    $updateRsa = [Security.Cryptography.RSA]::Create()
    try {
        $updateRsa.ImportFromPem($updatePublicKey)
        if ($updateRsa.KeySize -lt 3072 -or $updatePublicKey -match 'PRIVATE KEY') { throw 'Supply a public RSA 3072-bit update key.' }
    } finally { $updateRsa.Dispose() }
}
if ($UpdateFeedUrl -and (!$updatePublicKey -or !$UpdateFeedUrl.IsAbsoluteUri -or $UpdateFeedUrl.Scheme -ne 'https' -or
    $UpdateFeedUrl.UserInfo -or $UpdateFeedUrl.Query -or $UpdateFeedUrl.Fragment -or !$UpdateFeedUrl.AbsolutePath.EndsWith('/'))) {
    throw 'An update feed requires a trusted public key and an absolute HTTPS URL ending in /.'
}
if ([bool]$UpdateSigningKeyFile -ne [bool]$UpdateFeedDirectory) { throw 'Specify both -UpdateSigningKeyFile and -UpdateFeedDirectory.' }
if ($UpdateSigningKeyFile) {
    $signingRsa = [Security.Cryptography.RSA]::Create()
    try {
        $signingRsa.ImportFromPem([IO.File]::ReadAllText((Get-Item -LiteralPath $UpdateSigningKeyFile).FullName))
        if (!$updatePublicKey -or $signingRsa.ExportSubjectPublicKeyInfoPem().Trim() -ne $updatePublicKey.Trim()) {
            throw 'The update signing key must match the public key embedded in the installer.'
        }
    } finally { $signingRsa.Dispose() }
}
@{ publicKeyPem=$updatePublicKey; feedUrl=$(if ($UpdateFeedUrl) { $UpdateFeedUrl.AbsoluteUri } else { $null }); localDirectory=$LocalUpdateDirectory;
    apiBaseUrl=$(if ($UpdateApiBaseUrl) { $UpdateApiBaseUrl.AbsoluteUri } else { $null }) } |
    ConvertTo-Json | Set-Content -LiteralPath $updateTrustInput -Encoding utf8

function Assert-ToolPublisher([string]$Path, [string]$Organization) {
    $tool = Get-Item -LiteralPath $Path
    if ($tool.PSIsContainer -or ($tool.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Invalid tool file: $Path"
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $tool.FullName
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch
        ('(?:^|,\s*)O=' + [regex]::Escape($Organization) + '(?:,|$)')) {
        throw "Expected a valid $Organization signature for $Path."
    }
}

$signingArguments = @()
if ($UnsignedTestBuild) {
    if ($SignToolPath -or $SigningCertificateThumbprint -or $LocalMachineCertificate -or $TimestampUrl) {
        throw '-UnsignedTestBuild cannot be combined with signing settings.'
    }
    $signingArguments += '/DUnsignedTestBuild=1'
    Write-Warning 'Building an unsigned test installer. Do not distribute it as a signed release.'
} else {
    if (!$SignToolPath -or !$SigningCertificateThumbprint -or !$TimestampUrl) {
        throw 'A release requires -SignToolPath, -SigningCertificateThumbprint and -TimestampUrl. Use -UnsignedTestBuild for internal testing.'
    }
    if (!$TimestampUrl.IsAbsoluteUri -or $TimestampUrl.Scheme -ne 'https' -or $TimestampUrl.UserInfo -or
        $TimestampUrl.Query -or $TimestampUrl.Fragment) {
        throw 'The RFC 3161 timestamp service must be an HTTPS URL without credentials, query or fragment.'
    }
    $SignToolPath = (Get-Item -LiteralPath $SignToolPath).FullName
    if (!(Test-Path -LiteralPath $SignToolPath -PathType Leaf)) { throw 'The SignTool executable is missing.' }
    Assert-ToolPublisher $SignToolPath 'Microsoft Corporation'
    $store = if ($LocalMachineCertificate) { 'LocalMachine' } else { 'CurrentUser' }
    $certificate = Get-Item -LiteralPath "Cert:\$store\My\$SigningCertificateThumbprint"
    $usage = $certificate.Extensions | Where-Object { $_ -is [Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension] }
    $now = Get-Date
    if (!$certificate.HasPrivateKey -or $now -lt $certificate.NotBefore -or $now -gt $certificate.NotAfter -or
        '1.3.6.1.5.5.7.3.3' -notin $usage.EnhancedKeyUsages.Value) {
        throw 'The selected certificate must be valid for code signing and have a private key.'
    }
    $machineOption = if ($LocalMachineCertificate) { ' /sm' } else { '' }
    $sign = 'sign /sha1 {0}{1} /fd SHA256 /tr $q{2}$q /td SHA256' -f $SigningCertificateThumbprint, $machineOption, $TimestampUrl.AbsoluteUri.Replace('$', '$$')
    $command = '$q{0}$q {1} $f' -f $SignToolPath.Replace('$', '$$'), $sign
    $signingArguments += '/DProductionSigning=1', ('/SFocusTimeRelease=' + $command)
}

if (!$InnoCompiler) {
    $InnoCompiler = @(
        (Join-Path $work 'tools\InnoSetup\ISCC.exe')
        (Join-Path $env:ProgramFiles 'Inno Setup 7\ISCC.exe')
        (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 7\ISCC.exe')
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
}
if (!$InnoCompiler -or !(Test-Path -LiteralPath $InnoCompiler -PathType Leaf)) {
    throw 'Inno Setup 7 compiler not found. Pass its ISCC.exe path using -InnoCompiler.'
}
$InnoCompiler = (Get-Item -LiteralPath $InnoCompiler).FullName
$compilerHash = (Get-FileHash -LiteralPath $InnoCompiler -Algorithm SHA256).Hash
if ((!$UnsignedTestBuild -and !$InnoCompilerSha256) -or ($InnoCompilerSha256 -and $compilerHash -ne $InnoCompilerSha256)) {
    throw 'Supply the approved Inno compiler SHA-256 with -InnoCompilerSha256. The signature and hash must both match.'
}
Assert-ToolPublisher $InnoCompiler 'Pyrsys B.V.'
foreach ($library in 'ISCmplr.dll', 'ISPP.dll') {
    Assert-ToolPublisher (Join-Path (Split-Path -Parent $InnoCompiler) $library) 'Pyrsys B.V.'
}
Assert-ToolPublisher $dotnetCli 'Microsoft Corporation'
$sdkDirectory = Join-Path (Split-Path -Parent $dotnetCli) "sdk\$sdkVersion"
foreach ($assembly in 'dotnet.dll', 'MSBuild.dll', 'Roslyn\bincore\csc.dll') {
    Assert-ToolPublisher (Join-Path $sdkDirectory $assembly) 'Microsoft Corporation'
}
$sdk = & $dotnetCli --version
if ($LASTEXITCODE -ne 0 -or $sdk -ne $sdkVersion) { throw "The pinned SDK $sdkVersion is required." }

$restoreArguments = @("-p:RestoreConfigFile=$nugetConfig", '-p:RestoreLockedMode=true')
$sourceRevision = $null
if (!$UnsignedTestBuild) {
    $changes = & git -C $repository status --porcelain --untracked-files=normal
    if ($LASTEXITCODE -ne 0 -or $changes) { throw 'A formal release requires a clean committed Git checkout.' }
    $sourceRevision = & git -C $repository rev-parse HEAD
    if ($LASTEXITCODE -ne 0 -or $sourceRevision -notmatch '^[0-9a-f]{40,64}$') { throw 'Cannot resolve the build revision.' }
    # An empty cache verifies package signatures and locked content hashes on fresh downloads.
    $restoreArguments += '-p:ContinuousIntegrationBuild=true',
        ('-p:RestorePackagesPath=' + (Join-Path $work ('release-restore-' + [guid]::NewGuid().ToString('N'))))
}

function Reset-OutputDirectory([string]$Path) {
    if (Test-Path -LiteralPath $Path) {
        $resolved = (Resolve-Path -LiteralPath $Path).ProviderPath
        if (!$resolved.StartsWith($work + '\', [StringComparison]::OrdinalIgnoreCase) -or
            (Get-Item -LiteralPath $resolved -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) {
            throw "Refusing to clear an unexpected output directory: $resolved"
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
    New-Item -ItemType Directory -Path $Path -Force | Out-Null
}

function Get-InnoFileEntry([string]$Source, [string]$Destination, [string]$RelativePath, [string]$Flags) {
    $subdirectory = [IO.Path]::GetDirectoryName($RelativePath)
    if ($subdirectory) { $Destination = Join-Path $Destination $subdirectory.Replace('{', '{{') }
    'Source: "{0}"; DestDir: "{1}"; Flags: {2}' -f $Source, $Destination, $Flags
}

function Assert-ReleaseSignature([string]$Path) {
    & $SignToolPath verify /pa /v /tw $Path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Authenticode or timestamp verification failed: $Path" }
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ne $SigningCertificateThumbprint -or
        !$signature.TimeStamperCertificate) {
        throw "The signing identity or timestamp is unexpected: $Path"
    }
}

function Sign-ReleaseFile([string]$Path) {
    $arguments = @('sign', '/sha1', $SigningCertificateThumbprint, '/fd', 'SHA256', '/tr', $TimestampUrl.AbsoluteUri, '/td', 'SHA256')
    if ($LocalMachineCertificate) { $arguments += '/sm' }
    & $SignToolPath @arguments $Path | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Release signing failed: $Path" }
    Assert-ReleaseSignature $Path
}

New-Item -ItemType Directory -Path $distribution -Force | Out-Null
Reset-OutputDirectory $payload
Reset-OutputDirectory $servicePayload
Reset-OutputDirectory $installerHelpers
$merged = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($component in $components) {
    $output = Join-Path $work "publish\$component"
    if (!$ReusePublish) {
        Reset-OutputDirectory $output
        $project = Join-Path $repository "src\$component\$component.csproj"
        & $dotnetCli publish $project -c Release -r win-x64 --self-contained true -o $output `
            "-p:Version=$Version" -p:PublishSingleFile=false -p:PublishTrimmed=false -p:InstallerBuild=true `
            "-p:FocusTimeProduction=$productionBuild" "-p:RuntimeFrameworkVersion=$runtimeVersion" `
            "-p:MembershipTrustConfiguration=$trustInput" "-p:UpdateTrustConfiguration=$updateTrustInput" @restoreArguments
        if ($LASTEXITCODE -ne 0) { throw "Publish failed for $component." }
    }
    $executable = Get-Item -LiteralPath (Join-Path $output "$component.exe")
    if ($executable.PSIsContainer -or ($executable.VersionInfo.ProductVersion -split '\+', 2)[0] -ne $Version) {
        throw "Unexpected publish output version: $component.exe. Publish again without -ReusePublish."
    }
    $deps = Get-Content -LiteralPath (Join-Path $output "$component.deps.json") -Raw | ConvertFrom-Json
    $libraries = $deps.libraries.PSObject.Properties.Name
    $requiresDesktopRuntime = $component -ne 'FocusApp.Service'
    $hasDesktopRuntime = "runtimepack.Microsoft.WindowsDesktop.App.Runtime.win-x64/$runtimeVersion" -in $libraries
    if ("runtimepack.Microsoft.NETCore.App.Runtime.win-x64/$runtimeVersion" -notin $libraries -or
        ($hasDesktopRuntime -ne $requiresDesktopRuntime) -or
        'SQLitePCLRaw.lib.e_sqlite3/2.1.14' -notin $libraries) {
        throw "Unexpected runtime or SQLite versions in $component publish output."
    }
    foreach ($file in Get-ChildItem -LiteralPath $output -Recurse -File) {
        if ($file.Extension -eq '.pdb') { continue }
        $relative = $file.FullName.Substring($output.Length + 1)
        if ($component -eq 'FocusApp.Service') {
            $destination = Join-Path $servicePayload $relative
            New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
            Copy-Item -LiteralPath $file.FullName -Destination $destination
            continue
        }
        $destination = Join-Path $payload $relative
        if ($merged.ContainsKey($relative)) {
            if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath $destination).Hash) {
                throw "The publish outputs contain incompatible copies of $relative ($($merged[$relative]) and $component)."
            }
            continue
        }
        $merged.Add($relative, $component)
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }
}

foreach ($required in 'hostfxr.dll', 'coreclr.dll', 'PresentationFramework.dll', 'e_sqlite3.dll', 'Assets\Audio\focus.mp3') {
    if (!$merged.ContainsKey($required)) { throw "Incomplete publish output: $required" }
}

# Also rejects stale -ReusePublish output: check the resource inside the executable that will ship.
& (Join-Path $servicePayload 'FocusApp.Service.exe') --membership-trust validate $effectiveApi.AbsoluteUri $releaseTrust.requiredKeyId (Get-FileHash -LiteralPath $trustInput -Algorithm SHA256).Hash
if ($LASTEXITCODE -ne 0) { throw 'Published service membership trust does not match the selected API/server. Rebuild without -ReusePublish.' }
$trustCheck = [Diagnostics.ProcessStartInfo]::new((Join-Path $servicePayload 'FocusApp.Service.exe'))
$trustCheck.UseShellExecute = $false
$trustCheck.CreateNoWindow = $true
$trustCheck.ArgumentList.Add('--software-update-trust')
$trustCheck.ArgumentList.Add($updateTrustInput)
$trustCheckProcess = [Diagnostics.Process]::Start($trustCheck)
try {
    if (!$trustCheckProcess.WaitForExit(15000)) { $trustCheckProcess.Kill(); throw 'Published service does not support the update trust check. Rebuild without -ReusePublish.' }
    if ($trustCheckProcess.ExitCode -ne 0) { throw 'Published update trust differs from the release inputs. Rebuild without -ReusePublish.' }
} finally { $trustCheckProcess.Dispose() }

foreach ($required in 'FocusApp.Service.exe', 'hostfxr.dll', 'coreclr.dll', 'e_sqlite3.dll') {
    if (!(Test-Path -LiteralPath (Join-Path $servicePayload $required) -PathType Leaf)) { throw "Incomplete service publish output: $required" }
}

# Elevated maintenance always runs from the protected service directory or the packaged installer.
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'InstallerLifecycle.ps1'), (Join-Path $PSScriptRoot 'Launch-FocusApp.ps1'),
    (Join-Path $repository 'scripts\FocusAppInstallDirectory.ps1') -Destination $installerHelpers
$registrationScript = Join-Path $installerHelpers 'Install-FocusAppService.ps1'
Copy-Item -LiteralPath (Join-Path $repository 'scripts\Install-FocusAppService.ps1') -Destination $registrationScript
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Apply-FocusTimeUpdate.ps1') -Destination $installerHelpers
if (!$UnsignedTestBuild) {
    $signedCopies = @{}
    foreach ($file in (Get-ChildItem -LiteralPath $payload,$servicePayload -File | Where-Object Name -match '^FocusApp\..+\.(exe|dll)$')) {
        $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        if ($signedCopies.ContainsKey($hash)) {
            Copy-Item -LiteralPath $signedCopies[$hash] -Destination $file.FullName -Force
        } else {
            Sign-ReleaseFile $file.FullName
            $signedCopies[$hash] = $file.FullName
        }
    }
    Get-ChildItem -LiteralPath $installerHelpers -Filter '*.ps1' -File | ForEach-Object { Sign-ReleaseFile $_.FullName }
}
$logo = Join-Path $repository 'src\FocusApp.Desktop\Assets\Icons\Common\logo01.png'
$icon = Join-Path $payload 'FocusTime.ico'
Copy-Item -LiteralPath ([IO.Path]::ChangeExtension($logo, '.ico')) -Destination $icon
$releaseFile = 'FocusTime.ReleaseVersion.txt'
Set-Content -LiteralPath (Join-Path $payload $releaseFile) -Value $Version -Encoding ASCII
$installedFiles = @($merged.Keys) + @($releaseFile, 'FocusTime.ico')
if ($ApiBaseUrl) {
    Set-Content -LiteralPath (Join-Path $payload 'FocusTime.ApiBaseUrl.txt') -Value $ApiBaseUrl.AbsoluteUri -Encoding UTF8
    $installedFiles += 'FocusTime.ApiBaseUrl.txt'
} else {
    Write-Warning 'No HTTPS API URL is configured. This package uses the existing local development endpoint.'
}
if ($MembershipUrl) {
    Set-Content -LiteralPath (Join-Path $payload 'FocusTime.MembershipUrl.txt') -Value $MembershipUrl.AbsoluteUri -Encoding UTF8
    $installedFiles += 'FocusTime.MembershipUrl.txt'
} else {
    Write-Warning 'No membership page URL is configured. Account menu website navigation is unavailable in this test package.'
}
if (!$UnsignedTestBuild) {
    $buildInfo = 'FocusTime.BuildInfo.json'
    $lockHashes = Get-ChildItem -LiteralPath (Join-Path $repository 'src') -Filter 'packages*.lock.json' -Recurse -File |
        Where-Object { $_.DirectoryName -eq (Join-Path $repository "src\$($_.Directory.Name)") } |
        ForEach-Object { [ordered]@{ project = $_.Directory.Name; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash } }
    [ordered]@{ version = $Version; revision = $sourceRevision; sdk = $sdkVersion; runtime = $runtimeVersion;
        compilerSha256 = $compilerHash; dependencyLocks = @($lockHashes);
        membershipApiBaseUrl = $effectiveApi.AbsoluteUri; membershipKeyId = $releaseTrust.requiredKeyId;
        membershipTrustSha256 = (Get-FileHash -LiteralPath $trustInput -Algorithm SHA256).Hash } | ConvertTo-Json -Depth 4 |
        Set-Content -LiteralPath (Join-Path $payload $buildInfo) -Encoding UTF8
    $installedFiles += $buildInfo
}
# Keep maintenance tools in the protected service's managed payload, so updates and
# uninstall share the same file inventory. The Inno entries use these same bytes.
Get-ChildItem -LiteralPath $installerHelpers -Filter '*.ps1' -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $servicePayload $_.Name) -Force
}
$manifest = 'FocusTime.InstallManifest.txt'
Set-Content -LiteralPath (Join-Path $payload $manifest) -Value ($installedFiles | Sort-Object) -Encoding UTF8
$serviceFiles = Get-ChildItem -LiteralPath $servicePayload -Recurse -File | ForEach-Object { $_.FullName.Substring($servicePayload.Length + 1) }
Set-Content -LiteralPath (Join-Path $servicePayload $manifest) -Value ($serviceFiles | Sort-Object) -Encoding UTF8

# Inno Setup stores entries with the same source path once, even with different destinations.
$payloadEntries = Join-Path $work 'PayloadFiles.iss'
$shared = [Collections.Generic.List[string]]::new()
$serviceEntries = foreach ($relative in @($serviceFiles | Sort-Object) + @($manifest)) {
    $source = Get-Item -LiteralPath (Join-Path $servicePayload $relative)
    $clientFile = Get-Item -LiteralPath (Join-Path $payload $relative) -ErrorAction SilentlyContinue
    if ($clientFile -and !$clientFile.PSIsContainer -and $clientFile.Length -eq $source.Length -and
        (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash -eq
        (Get-FileHash -LiteralPath $clientFile.FullName -Algorithm SHA256).Hash) {
        $source = $clientFile
        $shared.Add($relative)
    }
    Get-InnoFileEntry $source.FullName '{tmp}\FocusTimeTransaction\service-staging' $relative 'dontcopy noencryption'
}

# Read shared files in the same order for both destinations to avoid seeking backwards in the solid stream.
$clientOnly = @($installedFiles + $manifest | Where-Object { $_ -notin $shared } | Sort-Object)
$clientOrder = @($shared.ToArray()) + $clientOnly
$clientEntries = foreach ($relative in $clientOrder) {
    (Get-InnoFileEntry (Join-Path $payload $relative) '{app}' $relative 'ignoreversion') + '; Check: IsProtectedClientMode'
}
$userEntries = foreach ($relative in $clientOrder) {
    Get-InnoFileEntry (Join-Path $payload $relative) '{tmp}\FocusTimeTransaction\client-staging' $relative 'dontcopy noencryption'
}
Set-Content -LiteralPath $payloadEntries -Value ($serviceEntries + $clientEntries + $userEntries) -Encoding UTF8
Write-Output "Inno Setup service files: $($serviceEntries.Count), including $($shared.Count) shared with the client by SHA-256."

# Compile extraction order and sizes into Setup, using the same order as storage.
$extractionPlan = Join-Path $work 'ExtractionPlan.iss'
$plan = foreach ($part in @(
    @{ Name='ExtractServiceStaging'; Root=$servicePayload; Destination='service-staging'; Files=@($serviceFiles | Sort-Object) + @($manifest) },
    @{ Name='ExtractClientStaging'; Root=$payload; Destination='client-staging'; Files=$clientOrder }
)) {
    'procedure {0};' -f $part.Name
    'begin'
    foreach ($relative in $part.Files) {
        $size = (Get-Item -LiteralPath (Join-Path $part.Root $relative)).Length
        $pattern = '{tmp}\FocusTimeTransaction\' + $part.Destination + '\' + $relative.Replace('{', '{{')
        "  ExtractStagedFile('{0}', {1});" -f $pattern.Replace("'", "''"), $size
    }
    'end;'
}
Set-Content -LiteralPath $extractionPlan -Value $plan -Encoding UTF8

$clientBytes = (Get-ChildItem -LiteralPath $payload -Recurse -File | Measure-Object -Property Length -Sum).Sum
$serviceBytes = (Get-ChildItem -LiteralPath $servicePayload -Recurse -File | Measure-Object -Property Length -Sum).Sum
$helperBytes = (Get-ChildItem -LiteralPath $installerHelpers -Filter '*.ps1' -File | Measure-Object -Property Length -Sum).Sum
$script = Join-Path $PSScriptRoot 'FocusTimeSetup.iss'
$compilerOutput = if ($UnsignedTestBuild) { $distribution } else {
    (New-Item -ItemType Directory -Path (Join-Path $work ('signed-candidate-' + [guid]::NewGuid().ToString('N')))).FullName
}
& $InnoCompiler /Q @signingArguments "/DAppReleaseVersion=$Version" "/DPayloadDir=$payload" "/DInstallerHelpersDir=$installerHelpers" "/DPayloadFileEntries=$payloadEntries" "/DServiceFileCount=$($serviceEntries.Count)" "/DDistributionDir=$compilerOutput" `
    "/DClientFileCount=$($userEntries.Count)" `
    "/DExtractionPlan=$extractionPlan" `
    "/DClientBytes=$clientBytes" "/DServiceBytes=$serviceBytes" "/DHelperBytes=$helperBytes" `
    "/DAppLogo=$logo" "/DAppIcon=$icon" "/DRegisterServiceScript=$registrationScript" $script
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compilation failed.' }

$fileName = if ($UnsignedTestBuild) { "FocusTime-Setup-$Version-win-x64-unsigned-test.exe" } else { "FocusTime-Setup-$Version-win-x64.exe" }
$setup = Join-Path $distribution $fileName
if (!$UnsignedTestBuild) {
    $candidate = Join-Path $compilerOutput $fileName
    Assert-ReleaseSignature $candidate
    Move-Item -LiteralPath $candidate -Destination $setup -Force
    Remove-Item -LiteralPath $compilerOutput
}
Get-Item -LiteralPath $setup
Get-FileHash -LiteralPath $setup -Algorithm SHA256
if ($UpdateSigningKeyFile) {
    & (Join-Path $PSScriptRoot 'Publish-Update.ps1') -ClientPayload $payload -ServicePayload $servicePayload -Version $Version `
        -SigningKeyFile $UpdateSigningKeyFile -FeedDirectory $UpdateFeedDirectory -InstallerPath $setup -Notes $UpdateNotes
}
