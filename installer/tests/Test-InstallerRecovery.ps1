# Isolated filesystem tests; SCM/registry/process queries are doubles. No real product paths are changed.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$FixtureRoot)
$ErrorActionPreference='Stop'
$env:PSModulePath=Join-Path $PSHOME 'Modules'
$repo=Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $repo 'scripts\FocusAppInstallDirectory.ps1')
$lifecycle=Join-Path $repo 'installer\InstallerLifecycle.ps1'
$tokens=$null;$errors=$null
$ast=[Management.Automation.Language.Parser]::ParseFile($lifecycle,[ref]$tokens,[ref]$errors)
if($errors){throw ($errors|Out-String)}
foreach($name in 'Read-SetupRecovery','Write-SetupRecovery','Clear-SetupRecovery','Start-SetupRecovery',
    'Assert-SafeSetupRecovery','Invoke-SetupRecovery','Assert-AllClientsClosed','Remove-PayloadFiles','Copy-InstallTree'){
    $definition=$ast.Find({param($node)$node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name},$true)
    if(!$definition){throw "Missing actual production helper: $name"}
    . ([scriptblock]::Create($definition.Extent.Text))
}
$base=[IO.Path]::GetFullPath($FixtureRoot).TrimEnd('\')
if($base -eq [IO.Path]::GetPathRoot($base).TrimEnd('\')){throw 'A dedicated fixture directory is required'}
function New-ProtectedFixtureDirectory([string]$Path){
    [IO.Directory]::CreateDirectory($Path)|Out-Null
    Set-Acl -LiteralPath $Path -AclObject (Get-FocusAppProtectedDirectorySecurity)
}
New-ProtectedFixtureDirectory $base
$script:fixturePrefix=$base+'\'
function Assert-InFixture([string]$Path){
    if(![IO.Path]::GetFullPath($Path).StartsWith($script:fixturePrefix,[StringComparison]::OrdinalIgnoreCase)){throw "Unexpected fixture path: $Path"}
}
function Assert-FocusAppInstallParent([string]$Path){Assert-InFixture $Path}
function Get-SetupRecoveryDirectory {return $script:recoveryDirectory}
function Get-OwnedService {return $script:fakeService}
function Get-CimInstance {param($ClassName,$Filter) if($ClassName -ne 'Win32_Process'){throw 'Unexpected native query'};return $script:fakeProcesses}
function Get-FocusAppVolumeIdentity {param($Path)return $script:fakeVolume}
function Assert-True($Value,[string]$Message){if(!$Value){throw $Message}}
function Expect-Failure([scriptblock]$Action,[string]$Pattern){
    $failure=$null;try{& $Action|Out-Null}catch{$failure=$_.Exception.Message}
    if(!$failure -or $failure -notmatch $Pattern){throw "Expected $Pattern; actual: $failure"}
}
function New-Case {
    $script:case=Join-Path $base ([guid]::NewGuid().ToString('N'))
    $script:serviceRoot=Join-Path $case 'service'
    $script:stagedService=Join-Path $case 'stage'
    $script:recoveryDirectory=Join-Path $case 'recovery'
    $script:installRoot=Join-Path $case 'user-client'
    $script:journal=Join-Path $case 'state.clixml'
    $script:registryPath=Join-Path $case 'registration.marker'
    $script:deploymentRegistryPath=Join-Path $case 'deployment.marker'
    $script:fakeProcesses=@();$script:fakeService=$null;$script:fakeVolume='volume-a'
    $script:UserDeployment=$true
    foreach($directory in $case,$serviceRoot,$stagedService,(Join-Path $stagedService 'ClientRuntime')){
        New-ProtectedFixtureDirectory $directory
    }
    [IO.File]::WriteAllText((Join-Path $stagedService 'service.bin'),'service bytes')
    [IO.File]::WriteAllText((Join-Path $stagedService 'ClientRuntime\client.bin'),'client bytes')
    $script:state=[pscustomobject]@{Upgrade=$false;HadService=$false;Recovering=$false;TrustUpdateApproved=$false;
        UserTransaction=[guid]::NewGuid().ToString('N');UserVolume='volume-a';CreatedServiceDirectory=$false}
}
function Copy-And-Record {Start-SetupRecovery;Copy-InstallTree $stagedService $serviceRoot}
$passed=0
try {
    New-Case
    $fakeProcesses=@([pscustomobject]@{Name='FocusApp.Desktop.exe';ProcessId=1234;SessionId=7;ExecutablePath='C:\dev\bin\Debug\FocusApp.Desktop.exe'})
    Expect-Failure {Assert-AllClientsClosed} 'CLIENTS_RUNNING.*PID=1234.*Session=7.*Debug'
    Assert-True (!(Test-Path (Join-Path $recoveryDirectory 'pending.json'))) 'A development process was not blocked before writes'
    $passed++;'PASS development and other-session clients are reported before installed file writes'

    New-Case;Copy-And-Record
    $record=Read-SetupRecovery
    # Delete only this bounded fixture's temporary inputs, proving recovery does not need them.
    Assert-InFixture $stagedService;Remove-Item -LiteralPath $stagedService -Recurse -Force
    [IO.File]::Delete($journal)
    Invoke-SetupRecovery|Out-Null
    Invoke-SetupRecovery|Out-Null
    Assert-True (@(Get-ChildItem $serviceRoot -Recurse -File).Count -eq 0) 'Copied payload survived recovery'
    Assert-True ((Read-SetupRecovery).Id -eq $record.Id) 'Proof disappeared before original-user cleanup completed'
    Expect-Failure {Clear-SetupRecovery ([guid]::NewGuid().ToString('N'))} 'transaction changed'
    Clear-SetupRecovery $record.Id
    Invoke-SetupRecovery|Out-Null
    $passed++;'PASS recovery survives loss of temporary inputs and is repeatable; proof is retained until completion'

    New-Case;Copy-And-Record
    [IO.File]::Delete((Join-Path $serviceRoot 'service.bin'))
    Invoke-SetupRecovery|Out-Null
    Assert-True (@(Get-ChildItem $serviceRoot -Recurse -File).Count -eq 0) 'A partial earlier cleanup was not recoverable'
    $passed++;'PASS already-missing managed files do not obstruct repeated recovery'

    foreach($kind in 'unknown-file','changed-file','unknown-directory'){
        New-Case;Copy-And-Record
        switch($kind){
            'unknown-file'{[IO.File]::WriteAllText((Join-Path $serviceRoot 'user.txt'),'keep')}
            'changed-file'{[IO.File]::WriteAllText((Join-Path $serviceRoot 'service.bin'),'changed')}
            'unknown-directory'{New-ProtectedFixtureDirectory (Join-Path $serviceRoot 'foreign')}
        }
        Expect-Failure {Invoke-SetupRecovery} 'Unknown|changed'
        Assert-True (Test-Path (Join-Path $serviceRoot 'ClientRuntime\client.bin')) 'Validation deleted a valid file before rejecting another item'
        Assert-True (Test-Path (Join-Path $recoveryDirectory 'pending.json')) 'Rejected recovery lost its proof'
        $passed++;"PASS $kind blocks the entire cleanup without deleting known files"
    }

    foreach($phase in 'Preparing','Prepared','Activating','ServiceStarted','unknown',''){
        New-Case;Copy-And-Record
        [IO.File]::WriteAllText($dataProgress,$phase)
        Invoke-SetupRecovery|Out-Null
        Assert-True (Test-Path (Join-Path $serviceRoot 'service.bin')) 'An uncertain data phase was automatically removed'
        Expect-Failure {Assert-SafeSetupRecovery (Read-SetupRecovery)} 'Data maintenance'
        $passed++;"PASS data phase '$phase' preserves files for normal repair checks"
    }
    New-Case;Copy-And-Record
    [IO.File]::Delete($dataProgress)
    Invoke-SetupRecovery|Out-Null
    Assert-True (Test-Path (Join-Path $serviceRoot 'service.bin')) 'A missing progress record allowed deletion'
    $passed++;'PASS missing progress fails closed'

    foreach($kind in 'service','registration','volume'){
        New-Case;Copy-And-Record
        switch($kind){
            'service'{$fakeService=[pscustomobject]@{State='Running'}}
            'registration'{[IO.File]::WriteAllText($registryPath,'registered')}
            'volume'{$fakeVolume='different-volume'}
        }
        Expect-Failure {Invoke-SetupRecovery} 'registered|volume'
        Assert-True (Test-Path (Join-Path $serviceRoot 'service.bin')) 'Changed system state allowed cleanup'
        $passed++;"PASS changed $kind state blocks recovery"
    }

    New-Case;Copy-And-Record
    [IO.File]::WriteAllText($dataProgress,'Preparing')
    Start-SetupRecovery
    Assert-True (!(Read-SetupRecovery).AutoRecover) 'A repair re-enabled automatic cleanup'
    Invoke-SetupRecovery|Out-Null
    Assert-True (Test-Path (Join-Path $serviceRoot 'service.bin')) 'A repair reset earlier data uncertainty'
    $passed++;'PASS repair never reclassifies an uncertain old phase as safe'

    New-Case;Copy-And-Record
    $record=Read-SetupRecovery
    $acl=Get-Acl -LiteralPath $recoveryDirectory
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545'),'Modify','ContainerInherit,ObjectInherit','None','Allow'))
    Set-Acl -LiteralPath $recoveryDirectory -AclObject $acl
    Expect-Failure {Invoke-SetupRecovery} 'FOCUSTIME_PATH_'
    Assert-True (Test-Path (Join-Path $serviceRoot 'service.bin')) 'An untrusted record directory allowed cleanup'
    $passed++;'PASS writable recovery proof is rejected'

    New-Case;Copy-And-Record
    $target=Join-Path $case 'foreign-target'
    New-ProtectedFixtureDirectory $target
    [IO.File]::WriteAllText((Join-Path $target 'keep.txt'),'keep')
    New-Item -ItemType Junction -Path (Join-Path $serviceRoot 'redirect') -Target $target|Out-Null
    Expect-Failure {Invoke-SetupRecovery} 'FOCUSTIME_REPARSE'
    Assert-True (Test-Path (Join-Path $target 'keep.txt')) 'A redirected target was changed'
    $passed++;'PASS directory redirection is rejected'
    Write-Output "PASS installer recovery: $passed scenarios"
} finally {
    # Every junction created above points into the same bounded test fixture.
    foreach($directory in Get-ChildItem -LiteralPath $base -Directory){
        Assert-InFixture $directory.FullName
        Remove-Item -LiteralPath $directory.FullName -Recurse -Force
    }
}
