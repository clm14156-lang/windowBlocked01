# Builds the actual Contracts project in production mode in an isolated artifacts tree.
# No external packages, services, registry writes, or production trust changes.
[CmdletBinding()]
param([string]$Dotnet)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (!$Dotnet) { $Dotnet = Join-Path $repo '.dotnet\sdk-10.0.404\dotnet.exe' }
$fixture = Join-Path $repo ('.verify\update-production\' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($fixture) | Out-Null
$project = Join-Path $fixture 'ProductionProbe.csproj'
$reference = [Security.SecurityElement]::Escape((Join-Path $repo 'src\FocusApp.Contracts\FocusApp.Contracts.csproj'))
[IO.File]::WriteAllText($project, @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>
  <ItemGroup><ProjectReference Include="$reference" /></ItemGroup>
</Project>
"@)
[IO.File]::WriteAllText((Join-Path $fixture 'Program.cs'), @'
using FocusApp.Contracts.Updates;
var config = UpdateConfiguration.CreateSource();
if (config.Source is not null || config.PublicKey.Length != 0) return 1;
var cloud = UpdateConfiguration.CreateSource(new("test-public-key", null, ApiBaseUrl: "https://updates.example/"));
if (cloud.Source is not PresignedUpdateSource) return 2;
((IDisposable)cloud.Source).Dispose();
try { using var insecure = new PresignedUpdateSource(new Uri("http://127.0.0.1:5080/")); return 3; }
catch (ArgumentException) { }
Console.WriteLine("PASS production cloud source uses HTTPS and ignores development update directory, API and public-key overrides");
return 0;
'@)
[IO.File]::WriteAllText((Join-Path $fixture 'NuGet.Config'), '<configuration><packageSources><clear /></packageSources></configuration>')
$artifacts = Join-Path $fixture 'artifacts'
$saved = @{}
foreach ($name in 'DOTNET_CLI_HOME','FOCUSTIME_UPDATE_DIRECTORY','FOCUSTIME_UPDATE_PUBLIC_KEY','FOCUSTIME_UPDATE_API_BASE_URL') { $saved[$name]=[Environment]::GetEnvironmentVariable($name,'Process') }
try {
    $env:DOTNET_CLI_HOME = Join-Path $repo '.dotnet-cli'
    & $Dotnet restore $project --artifacts-path $artifacts --configfile (Join-Path $fixture 'NuGet.Config') -p:FocusTimeProduction=true -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Production probe restore failed.' }
    & $Dotnet build $project --no-restore --artifacts-path $artifacts -p:FocusTimeProduction=true -m:1 -v:minimal
    if ($LASTEXITCODE -ne 0) { throw 'Production probe build failed.' }
    $env:FOCUSTIME_UPDATE_DIRECTORY = $fixture
    $env:FOCUSTIME_UPDATE_PUBLIC_KEY = Join-Path $fixture 'untrusted-key-does-not-exist.pem'
    $env:FOCUSTIME_UPDATE_API_BASE_URL = 'http://127.0.0.1:1/'
    & $Dotnet (Join-Path $artifacts 'bin\ProductionProbe\debug\ProductionProbe.dll')
    if ($LASTEXITCODE -ne 0) { throw 'Production update source accepted a development override.' }
} finally {
    foreach ($name in $saved.Keys) { [Environment]::SetEnvironmentVariable($name,$saved[$name],'Process') }
}
