# Execute the real rollback branch with isolated file/SCM doubles, never a real service.
$ErrorActionPreference = 'Stop'
$fixture = Join-Path ([IO.Path]::GetTempPath()) ('membership-rollback-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    $TransactionDirectory = $fixture
    [IO.File]::WriteAllText((Join-Path $fixture 'membership-trust-state.json'), '{}')
    $stagedService = Join-Path $fixture 'absent-stage'
    $serviceBackup = Join-Path $fixture 'absent-backup'
    $manifestName = 'FocusTime.InstallManifest.txt'
    $script:restoredService = $false
    function Invoke-StagedMembershipTrust { throw 'Administrator changed trust after migration.' }
    function Stop-AndRestoreService { $script:restoredService = $true }
    $state = [pscustomobject]@{
        MaintenanceStarted=$true; Upgrade=$false; CreatedClient=$false; OriginalClientSecurity=$null
        CreatedServiceDirectory=$false; UserDeployment=$false; HadService=$false
    }
    $tokens=$null; $errors=$null
    $ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $PSScriptRoot '../InstallerLifecycle.ps1'), [ref]$tokens, [ref]$errors)
    if ($errors) { throw ($errors | Out-String) }
    $switch=$ast.Find({param($node) $node -is [Management.Automation.Language.SwitchStatementAst] -and $node.Condition.Extent.Text -eq '$Action'}, $true)
    $branch=@($switch.Clauses | Where-Object {$_.Item1.Value -eq 'Rollback'})[0].Item2
    $work=[scriptblock]::Create(($branch.Statements | ForEach-Object {$_.Extent.Text}) -join [Environment]::NewLine)
    $failure=$null
    try { & $work } catch { $failure=$_.Exception.Message }
    if (!$script:restoredService -or $failure -ne 'Administrator changed trust after migration.') {
        throw 'Trust rollback conflict prevented service rollback or was hidden.'
    }
    'PASS: trust rollback preserves administrator changes, continues service rollback and reports the conflict.'
} finally {
    $resolved=[IO.Path]::GetFullPath($fixture)
    if (!$resolved.StartsWith([IO.Path]::GetFullPath([IO.Path]::GetTempPath()), [StringComparison]::OrdinalIgnoreCase) -or
        [IO.Path]::GetFileName($resolved) -notlike 'membership-rollback-*') { throw 'Unexpected cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
