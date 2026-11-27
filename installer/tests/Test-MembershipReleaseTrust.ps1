#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../MembershipReleaseTrust.ps1')
$repository = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('membership-release-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
$source = Join-Path $repository 'src/FocusApp.Service/Config/MembershipTrust.json'
$script:reviewed = Get-Content -LiteralPath $source -Raw | ConvertFrom-Json
$script:serverKey = @($reviewed.keys | Where-Object keyId -CEQ $reviewed.requiredKeyId)[0]
$script:serverOffline = $false
$script:requests = 0
# A controlled transport checks release decisions without contacting or trusting a live endpoint.
function Invoke-RestMethod {
    param([uri]$Uri, [int]$TimeoutSec, [int]$MaximumRedirection)
    $script:requests++
    if ($MaximumRedirection -ne 0 -or $Uri.AbsolutePath -ne '/api/v1/entitlement-keys') { throw 'Unexpected release probe.' }
    if ($script:serverOffline) { throw 'Connection refused.' }
    @{ issuer='FocusTime_Server'; keys=@($script:serverKey) }
}
function Assert-Rejected([scriptblock]$Work) {
    $rejected = $false
    try { & $Work | Out-Null } catch { $rejected = $true }
    if (!$rejected) { throw 'An invalid release configuration was accepted.' }
}
try {
    $valid = Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'http://127.0.0.1:5080/' -TrustFile $source
    if ($valid.requiredKeyId -cne $reviewed.requiredKeyId -or $script:requests -ne 1) { throw 'Default API trust regression.' }
    Assert-Rejected { Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'https://unconfigured.example.test/' -TrustFile $source }
    Assert-Rejected { Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'http://example.test/' -TrustFile $source }
    $script:serverKey = $reviewed.keys[0]
    Assert-Rejected { Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'http://127.0.0.1:5080/' -TrustFile $source }
    $script:serverKey = @($reviewed.keys | Where-Object keyId -CEQ $reviewed.requiredKeyId)[0]
    $script:serverOffline = $true
    Assert-Rejected { Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'http://127.0.0.1:5080/' -TrustFile $source }
    $offline = Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'http://127.0.0.1:5080/' -TrustFile $source -SkipServerCheck
    if ($offline.requiredKeyId -cne $reviewed.requiredKeyId) { throw 'Explicit offline test build changed trust.' }

    $candidate = Join-Path $fixture 'trust.json'
    $reviewed.keys = @($reviewed.keys) + $reviewed.keys[0]
    $reviewed | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $candidate
    Assert-Rejected { Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'http://127.0.0.1:5080/' -TrustFile $candidate -SkipServerCheck }
    $reviewed = Get-Content -LiteralPath $source -Raw | ConvertFrom-Json
    $reviewed.keys[0].keyId = 'a' * 64
    $reviewed | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $candidate
    Assert-Rejected { Get-FocusTimeMembershipReleaseTrust -ApiBaseUrl 'http://127.0.0.1:5080/' -TrustFile $candidate -SkipServerCheck }
    Write-Output 'PASS: default endpoint, wrong scope, unsafe HTTP, server key drift, outage, explicit offline test mode, duplicates and tampered fingerprints.'
} finally {
    $resolved = [IO.Path]::GetFullPath($fixture)
    if (!$resolved.StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()), [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolved) -notlike 'membership-release-*') { throw 'Unexpected fixture cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
