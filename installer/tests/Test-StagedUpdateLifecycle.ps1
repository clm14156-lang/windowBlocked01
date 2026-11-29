# Executes the real Install and Rollback branches with isolated file and SCM doubles.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$base = [IO.Path]::GetFullPath((Join-Path $repo '.verify\staged-update-lifecycle'))
$fixture = Join-Path $base ([guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($fixture) | Out-Null
$tokens=$null; $errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile((Join-Path $repo 'installer\InstallerLifecycle.ps1'), [ref]$tokens, [ref]$errors)
if ($errors) { throw ($errors | Out-String) }
foreach ($name in 'Copy-InstallTree','Get-PayloadFiles','Remove-PayloadFiles') {
    $definition = $ast.Find({param($node) $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name}, $true)
    . ([scriptblock]::Create($definition.Extent.Text))
}
$switch=$ast.Find({param($node) $node -is [Management.Automation.Language.SwitchStatementAst] -and $node.Condition.Extent.Text -eq '$Action'}, $true)
function Get-Branch([string]$Name) {
    $branch=@($switch.Clauses | Where-Object {$_.Item1.Value -eq $Name})[0].Item2
    [scriptblock]::Create(($branch.Statements | ForEach-Object {$_.Extent.Text}) -join [Environment]::NewLine)
}
function Assert-FocusAppInstallDirectory { }
function Assert-FocusAppPlainDirectory([string]$Path) { return [IO.Directory]::Exists($Path) }
function Test-FocusAppDirectoryPath([string]$Path) { return [IO.Directory]::Exists($Path) }
function Invoke-StagedMembershipTrust { }
function Assert-AllClientsClosed { }
function Start-SetupRecovery { }
function Stop-OwnedServiceForMaintenance { }
function Stop-AndRestoreService { }
function Confirm-ServiceReady { if ($script:failReady) { throw 'simulated service readiness failure' } }
$ApplyStagedClient=$true; $UserDeployment=$false
$manifestName='FocusTime.InstallManifest.txt'
$TransactionDirectory=$fixture
$journal=Join-Path $fixture 'state.clixml'
$dataProgress=Join-Path $fixture 'data.stage'
$installRoot=Join-Path $fixture 'client'
$serviceRoot=Join-Path $fixture 'service'
$stagedClient=Join-Path $fixture 'client-staging'
$stagedService=Join-Path $fixture 'service-staging'
$clientBackup=Join-Path $fixture 'client-backup'
$serviceBackup=Join-Path $fixture 'service-backup'
$ServiceScript=Join-Path $fixture 'register.ps1'
[IO.File]::WriteAllText($ServiceScript, '# isolated registration double')
try {
    foreach ($root in $installRoot,$serviceRoot,$stagedClient,$stagedService,$clientBackup,$serviceBackup) {
        [IO.Directory]::CreateDirectory($root) | Out-Null
        [IO.File]::WriteAllText((Join-Path $root 'program.dll'), 'old')
        [IO.File]::WriteAllLines((Join-Path $root $manifestName), [string[]]@('program.dll'))
    }
    foreach ($root in $stagedClient,$stagedService) {
        [IO.File]::WriteAllText((Join-Path $root 'program.dll'), 'new')
        [IO.File]::WriteAllText((Join-Path $root 'added.dll'), 'added')
        [IO.File]::WriteAllLines((Join-Path $root $manifestName), [string[]]@('program.dll','added.dll'))
    }
    $state=[pscustomobject]@{ Upgrade=$true; MaintenanceStarted=$true; DataMaintenanceStarted=$false;
        TrustUpdateApproved=$false; UserDeployment=$false; CreatedClient=$false; OriginalClientSecurity=$null;
        CreatedServiceDirectory=$false; HadService=$false; StagedClientApplied=$false; PreviousFiles=@('program.dll'); PreviousServiceFiles=@('program.dll') }
    & (Get-Branch 'Install')
    foreach ($root in $installRoot,$serviceRoot) {
        if ([IO.File]::ReadAllText((Join-Path $root 'program.dll')) -ne 'new') { throw 'Staged client/service not applied.' }
    }
    'PASS real Install branch replaces both client and service from staged files'
    & (Get-Branch 'Rollback')
    foreach ($root in $installRoot,$serviceRoot) {
        if ([IO.File]::ReadAllText((Join-Path $root 'program.dll')) -ne 'old' -or (Test-Path -LiteralPath (Join-Path $root 'added.dll'))) {
            throw 'Rollback did not restore the complete previous program inventory.'
        }
    }
    'PASS real Rollback branch restores both components and removes newly added files'
    $script:failReady=$true
    $failure=$null
    try { & (Get-Branch 'Install') } catch { $failure=$_.Exception.Message }
    if ($failure -ne 'simulated service readiness failure') { throw 'Readiness failure was hidden.' }
    & (Get-Branch 'Rollback')
    if ([IO.File]::ReadAllText((Join-Path $installRoot 'program.dll')) -ne 'old') { throw 'Failed update rollback lost old client.' }
    'PASS readiness failure is reported and the old client can be restored'
    $state.Upgrade=$false
    try { & (Get-Branch 'Install'); throw 'Expected baseline rejection.' }
    catch { if ($_.Exception.Message -notlike 'Staged updates require*') { throw } }
    'PASS missing installation baseline cannot use the staged update entry'
    # A first-install rollback may already have removed its newly created service
    # directory before an exit callback retries another cleanup step.
    $resolvedBackup=[IO.Path]::GetFullPath($serviceBackup)
    if (!$resolvedBackup.StartsWith($fixture+'\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected fixture backup path.' }
    [IO.Directory]::Delete($resolvedBackup,$true)
    $state.PreviousServiceFiles=@();$state.CreatedServiceDirectory=$true
    & (Get-Branch 'Rollback')
    & (Get-Branch 'Rollback')
    if ([IO.Directory]::Exists($serviceRoot) -or [IO.File]::ReadAllText((Join-Path $installRoot 'program.dll')) -ne 'old') {
        throw 'Repeated first-install cleanup changed unrelated client files.'
    }
    'PASS repeated first-install rollback tolerates its already-removed service directory'
} finally {
    $resolved=[IO.Path]::GetFullPath($fixture)
    if (!$resolved.StartsWith($base.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) { throw 'Unexpected cleanup path.' }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
