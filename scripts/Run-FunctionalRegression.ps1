[CmdletBinding()]
param(
    [ValidateSet('Build','P0','P1','P2')][string]$Phase = 'Build',
    [string]$RunDirectory = '.verify/functional-regression-20261202',
    [string]$Filter = '',
    [ValidatePattern('^[A-Za-z0-9-]+$')][string]$Label = '',
    [string]$TemporaryDirectory = ''
)
$ErrorActionPreference = 'Stop'
$repository = Split-Path -Parent $PSScriptRoot
$runRoot = [IO.Path]::GetFullPath((Join-Path $repository $RunDirectory))
if (-not $runRoot.StartsWith($repository + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase)) { throw 'Run directory must stay inside this workspace.' }
foreach ($part in @('logs','results','temp','cli')) { [IO.Directory]::CreateDirectory((Join-Path $runRoot $part)) | Out-Null }
$sdkRoot = Join-Path $repository '.dotnet/sdk-10.0.404'
$sdkExecutable = Join-Path $sdkRoot 'dotnet.exe'
if (-not (Test-Path -LiteralPath $sdkExecutable)) { throw 'The repository-local .NET 10.0.404 SDK is required.' }
$env:DOTNET_ROOT = $sdkRoot
$env:DOTNET_ROOT_X64 = $sdkRoot
$env:PATH = $sdkRoot + ';' + $env:PATH
$env:DOTNET_CLI_HOME = Join-Path $runRoot 'cli'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$testTemp = if ($TemporaryDirectory) { [IO.Path]::GetFullPath($TemporaryDirectory) } else { Join-Path $repository '.verify/ft' }
$windowsTestTemp = Join-Path $env:SystemRoot 'Temp/FocusQA-'
if (-not $testTemp.StartsWith($repository + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -and
    -not $testTemp.StartsWith($windowsTestTemp, [StringComparison]::OrdinalIgnoreCase)) { throw 'TEMP must be workspace-local or a dedicated Windows Temp/FocusQA- directory.' }
$env:TEMP = $testTemp
[IO.Directory]::CreateDirectory($env:TEMP) | Out-Null
$env:TMP = $env:TEMP
# Test API/SCM/visual-QA opt-ins from the host must not leak into this process.
Get-ChildItem Env: | Where-Object { $_.Name -match '^FOCUSTIME_|^FOCUSAPP_' } | ForEach-Object { Remove-Item -LiteralPath ('Env:' + $_.Name) }
$project = Join-Path $repository 'tests/FocusApp.Tests/FocusApp.Tests.csproj'
$artifacts = Join-Path $runRoot 'build'
if ([string]::IsNullOrWhiteSpace($Label)) { $Label = $Phase }
$log = Join-Path $runRoot ('logs/' + $Label + '.log')
Push-Location $repository
try {
    if ($Phase -eq 'Build') {
        $files = & rg --files src installer scripts -g '!**/obj/**' -g '!**/bin/**' -g '!**/artifacts/**' -g '*.cs' -g '*.xaml' -g '*.csproj' -g '*.iss' -g '*.ps1' -g '*.json'
        $fingerprints = foreach ($file in $files) { [pscustomobject]@{ Path = $file; SHA256 = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash } }
        $fingerprints | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $runRoot 'source-before.json') -Encoding utf8
        & $sdkExecutable --info 2>&1 | Tee-Object -FilePath $log
        & $sdkExecutable restore $project --artifacts-path $artifacts --locked-mode --source (Join-Path $env:USERPROFILE '.nuget/packages') '-p:NuGetAudit=false' --disable-parallel -m:1 2>&1 | Tee-Object -FilePath $log -Append
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        & $sdkExecutable build $project --no-restore --artifacts-path $artifacts '-p:NuGetAudit=false' -m:1 2>&1 | Tee-Object -FilePath $log -Append
        exit $LASTEXITCODE
    }
    if ([string]::IsNullOrWhiteSpace($Filter)) {
        $suites = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'functional-regression-suites.json') -Raw | ConvertFrom-Json
        $Filter = $suites.$Phase
        if ([string]::IsNullOrWhiteSpace($Filter)) { throw 'No reviewed suite filter is configured.' }
    }
    $settings = Join-Path $runRoot 'isolated.runsettings'
    '<RunSettings><RunConfiguration><MaxCpuCount>1</MaxCpuCount><TestSessionTimeout>600000</TestSessionTimeout></RunConfiguration><xUnit><ParallelizeTestCollections>false</ParallelizeTestCollections><MaxParallelThreads>1</MaxParallelThreads></xUnit></RunSettings>' | Set-Content -LiteralPath $settings -Encoding utf8
    [pscustomobject]@{ Phase=$Phase; Label=$Label; Filter=$Filter; Temp=$env:TEMP; StartedUtc=[DateTime]::UtcNow.ToString('o') } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $runRoot ('results/' + $Label + '-execution.json')) -Encoding utf8
    # A reviewed filter is mandatory: do not accidentally opt into live accounts or SCM.
    $arguments = @('test',$project,'--no-build','--no-restore','--artifacts-path',$artifacts,'-p:NuGetAudit=false',
        '--filter',$Filter,'--settings',$settings,'--results-directory',(Join-Path $runRoot 'results'),
        '--logger',('trx;LogFileName=' + $Label + '.trx'),'--logger','console;verbosity=normal',
        '--','RunConfiguration.MaxCpuCount=1','RunConfiguration.DisableAppDomain=true')
    & $sdkExecutable @arguments 2>&1 | Tee-Object -FilePath $log
    exit $LASTEXITCODE
}
finally { Pop-Location }
