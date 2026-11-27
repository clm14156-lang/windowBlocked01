#Requires -Version 7.2
# Network responses confirm reviewed keys; they never add trust.
function Get-FocusTimeMembershipReleaseTrust {
    param([Parameter(Mandatory)][uri]$ApiBaseUrl, [Parameter(Mandatory)][string]$TrustFile, [switch]$SkipServerCheck)
    $ErrorActionPreference = 'Stop'
    if (!$ApiBaseUrl.IsAbsoluteUri -or ($ApiBaseUrl.Scheme -ne 'https' -and
        ($ApiBaseUrl.Scheme -ne 'http' -or !$ApiBaseUrl.IsLoopback)) -or $ApiBaseUrl.UserInfo -or
        $ApiBaseUrl.Query -or $ApiBaseUrl.Fragment -or !$ApiBaseUrl.AbsoluteUri.EndsWith('/')) { throw 'Invalid membership API base URL.' }
    $config = Get-Content -LiteralPath $TrustFile -Raw | ConvertFrom-Json
    if (!$config.keys -or $config.keys.Count -gt 128) { throw 'Missing or oversized membership trust list.' }
    $seen = @{}
    foreach ($key in $config.keys) {
        if ($key.apiScope -cnotmatch '^[a-f0-9]{64}$' -or $key.algorithm -cne 'RS256') { throw 'Invalid membership scope or algorithm.' }
        $id = $key.apiScope + ':' + $key.keyId
        if ($seen.ContainsKey($id)) { throw 'Duplicate membership trust entry.' }
        $seen[$id] = $true
        $bytes = [Convert]::FromBase64String($key.subjectPublicKeyInfo)
        if ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant() -cne $key.keyId) { throw 'Membership public key fingerprint mismatch.' }
        $rsa = [Security.Cryptography.RSA]::Create()
        try {
            $consumed = 0
            $rsa.ImportSubjectPublicKeyInfo($bytes, [ref]$consumed)
            if ($consumed -ne $bytes.Length -or $rsa.KeySize -lt 2048) { throw 'Invalid RSA membership key.' }
        } finally { $rsa.Dispose() }
    }
    $scope = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($ApiBaseUrl.AbsoluteUri))).ToLowerInvariant()
    $allowed = @($config.keys | Where-Object apiScope -CEQ $scope)
    if (!$allowed.Count) { throw 'The packaged API has no reviewed membership public key. Supply -MembershipTrustFile.' }
    if ($SkipServerCheck) {
        $selected = @($allowed | Where-Object keyId -CEQ $config.requiredKeyId)
        if ($selected.Count -ne 1) { throw 'Offline test packaging requires an explicit requiredKeyId for the selected API.' }
    } else {
        $public = Invoke-RestMethod -Uri ([uri]::new($ApiBaseUrl, 'api/v1/entitlement-keys')) -TimeoutSec 10 -MaximumRedirection 0
        if ($public.issuer -cne 'FocusTime_Server' -or @($public.keys).Count -ne 1) { throw 'Unexpected membership signing key response.' }
        $selected = @($allowed | Where-Object {
            $_.keyId -ceq $public.keys[0].keyId -and $_.algorithm -ceq $public.keys[0].algorithm -and
            $_.subjectPublicKeyInfo -ceq $public.keys[0].subjectPublicKeyInfo
        })
        if ($selected.Count -ne 1) { throw 'The running server key differs from reviewed release trust. Verify it through a trusted management channel.' }
    }
    [ordered]@{ apiBaseUrl = $ApiBaseUrl.AbsoluteUri; requiredKeyId = $selected[0].keyId; keys = @($config.keys) }
}
