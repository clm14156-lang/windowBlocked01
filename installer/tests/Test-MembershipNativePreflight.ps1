param([Parameter(Mandatory)][string]$ServicePayload)
# Read-only native CLI test. Does not install, migrate trust, stop services or change accounts.
$ErrorActionPreference = 'Stop'
$executable = Join-Path (Resolve-Path -LiteralPath $ServicePayload).ProviderPath 'FocusApp.Service.exe'
$trustFile = Join-Path (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent) '.codex-build/installer/release-input/MembershipTrust.json'
$config = Get-Content -LiteralPath $trustFile -Raw | ConvertFrom-Json
$start = [Diagnostics.ProcessStartInfo]::new($executable, ('--membership-trust validate ' + $config.apiBaseUrl + ' ' + $config.requiredKeyId + ' ' + ('A' * 64)))
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardOutput = $true
$start.StandardOutputEncoding = [Text.Encoding]::UTF8
$process = [Diagnostics.Process]::Start($start)
try {
    $output = $process.StandardOutput.ReadToEnd()
    $process.WaitForExit()
    if ($process.ExitCode -ne 42 -or !$output.StartsWith('FOCUSTIME_MEMBERSHIP_TRUST_ERROR:') -or
        !$output.Contains([char]0x8bf7) -or $output.Contains([char]0xfffd)) {
        throw 'Native preflight did not reject stale resources with readable UTF-8 diagnostics.'
    }
    'PASS: packaged EXE rejects stale resources and its installer diagnostics decode correctly as UTF-8.'
} finally { $process.Dispose() }
