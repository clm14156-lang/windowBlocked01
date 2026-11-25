param([Parameter(Mandatory)][string]$ServiceAssembly)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if (![Security.Principal.WindowsPrincipal]::new($identity).IsInRole('Administrator')) {
        throw 'The isolated permissions test requires an elevated session.'
    }
} finally { $identity.Dispose() }
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ServiceAssembly).ProviderPath)
$policy = $assembly.GetType('FocusApp.Service.ServiceDataDirectory', $true)
$assertPrivate = $policy.GetMethod('AssertPrivateTree', [Reflection.BindingFlags]'Static, NonPublic').CreateDelegate([Action[string]])
$assertParent = $policy.GetMethod('AssertAncestor', [Reflection.BindingFlags]'Static, NonPublic').CreateDelegate(
    [Action[Security.AccessControl.FileSystemSecurity,string,bool]])
$base = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\..\.verify\service-data-permissions'))
$fixture = (New-Item -ItemType Directory -Path (Join-Path $base ([guid]::NewGuid().ToString('N'))) -Force).FullName
$application = Join-Path $fixture 'FocusApp'
$legacy = Join-Path $application 'Data\existing\accounts'
$admin = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$system = [Security.Principal.SecurityIdentifier]::new('S-1-5-18')
$users = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-545')
try {
    New-Item -ItemType Directory -Path $legacy -Force | Out-Null
    $database = Join-Path $legacy 'guest.db'
    [IO.File]::WriteAllText($database, 'existing fixture data')
    # Set leaves before parents, so removing inherited permissions on a parent
    # cannot temporarily strand fixture descendants during setup.
    foreach ($path in $database,$legacy,(Split-Path -Parent $legacy),(Join-Path $application 'Data'),$application,$fixture) {
        $acl = if ([IO.Directory]::Exists($path)) { [Security.AccessControl.DirectorySecurity]::new() }
            else { [Security.AccessControl.FileSecurity]::new() }
        $acl.SetOwner($admin)
        $acl.SetAccessRuleProtection($true, $false)
        $inherit = if ([IO.Directory]::Exists($path)) { [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit' }
            else { [Security.AccessControl.InheritanceFlags]::None }
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($admin, 'FullControl', $inherit, 'None', 'Allow'))
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($system, 'FullControl', $inherit, 'None', 'Allow'))
        Set-Acl -LiteralPath $path -AclObject $acl
    }
    $assertPrivate.Invoke($application)
    $assertPrivate.Invoke($application)
    if ([IO.File]::ReadAllText($database) -ne 'existing fixture data') { throw 'Fixture bytes changed.' }
    'PASS private data validation is repeatable and does not modify contents'

    $privateRoot = Get-Acl -LiteralPath $application
    $privateBytes = $privateRoot.GetSecurityDescriptorBinaryForm()
    $privateRoot.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'Write', 'Allow'))
    Set-Acl -LiteralPath $application -AclObject $privateRoot
    $untrustedBytes = (Get-Acl -LiteralPath $application).GetSecurityDescriptorBinaryForm()
    try { $assertPrivate.Invoke($application); throw 'User-writable data accepted.' }
    catch { if ($_.Exception.GetBaseException() -isnot [UnauthorizedAccessException]) { throw } }
    if ([Convert]::ToBase64String($untrustedBytes) -ne [Convert]::ToBase64String((Get-Acl -LiteralPath $application).GetSecurityDescriptorBinaryForm())) {
        throw 'Startup validation changed the untrusted ACL.'
    }
    $privateRoot.SetSecurityDescriptorBinaryForm($privateBytes)
    Set-Acl -LiteralPath $application -AclObject $privateRoot
    'PASS ordinary user write is rejected without automatic ACL repair'

    $missing = Join-Path $fixture 'missing'
    try { $assertPrivate.Invoke($missing); throw 'Missing data root accepted.' }
    catch {
        $cause = $_.Exception.GetBaseException()
        if ($cause -isnot [IO.IOException] -and
            ($cause -isnot [ComponentModel.Win32Exception] -or $cause.NativeErrorCode -notin 2,3)) { throw }
    }
    if (Test-Path -LiteralPath $missing) { throw 'Startup validation created a missing directory.' }
    'PASS missing data is not replaced by an empty directory'

    $extra = Join-Path $fixture 'outside.db'
    [IO.File]::WriteAllText($extra, 'separate fixture file')
    $link = Join-Path $legacy 'link.db'
    New-Item -ItemType HardLink -Path $link -Target $extra | Out-Null
    try { $assertPrivate.Invoke($application); throw 'Hard link accepted.' }
    catch { if ($_.Exception.GetBaseException().Message -notlike '*链接*') { throw } }
    'PASS unexpected linked files are rejected'

    $acl = Get-Acl -LiteralPath $fixture
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'DeleteSubdirectoriesAndFiles', 'Allow'))
    Set-Acl -LiteralPath $fixture -AclObject $acl
    try { $assertParent.Invoke((Get-Acl -LiteralPath $fixture), $fixture, $false); throw 'Replaceable data root accepted.' }
    catch { if ($_.Exception.GetBaseException() -isnot [UnauthorizedAccessException]) { throw } }
    'PASS parent directory cannot grant ordinary users permission to replace service data'
} finally {
    if (!$fixture.StartsWith($base.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Unexpected fixture path $fixture"
    }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
