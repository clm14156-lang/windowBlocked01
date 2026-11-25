param([Parameter(Mandatory)][string]$ServiceAssembly)

$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if (![Security.Principal.WindowsPrincipal]::new($identity).IsInRole('Administrator')) {
        throw 'The isolated permissions test requires an elevated session.'
    }
} finally { $identity.Dispose() }
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path -LiteralPath $ServiceAssembly).ProviderPath)
$prepare = $assembly.GetType('FocusApp.Service.ServiceDataDirectory', $true).GetMethod('Prepare',
    [Reflection.BindingFlags]'Static, NonPublic').CreateDelegate([Func[string,string]])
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
    foreach ($path in $fixture,$application,(Join-Path $application 'Data'),(Split-Path -Parent $legacy),$legacy,$database) {
        $acl = if ([IO.Directory]::Exists($path)) { [Security.AccessControl.DirectorySecurity]::new() }
            else { [Security.AccessControl.FileSecurity]::new() }
        $acl.SetOwner($admin)
        $acl.SetAccessRuleProtection($true, $false)
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($admin, 'FullControl', 'Allow'))
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($system, 'FullControl', 'Allow'))
        $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'ReadAndExecute', 'Allow'))
        Set-Acl -LiteralPath $path -AclObject $acl
    }
    $secured = $prepare.Invoke($application)
    if ($secured -ne (Join-Path $application 'Data') -or [IO.File]::ReadAllText($database) -ne 'existing fixture data') {
        throw 'The existing data path or contents changed.'
    }
    foreach ($path in $application,$secured,$legacy,$database) {
        $acl = Get-Acl -LiteralPath $path
        $rules = $acl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])
        if (!$acl.AreAccessRulesProtected -or @($rules | Where-Object { $_.IdentityReference -notin $admin,$system }).Count) {
            throw "Unexpected data access rule at $path"
        }
    }
    $null = $prepare.Invoke($application)
    'PASS legacy data preserved, ordinary user ACE removed, startup repeatable'
    $freshApplication = Join-Path $fixture 'fresh'
    $freshData = $prepare.Invoke($freshApplication)
    $null = $prepare.Invoke($freshApplication)
    if (!(Test-Path -LiteralPath $freshData -PathType Container)) { throw 'New data root missing.' }
    'PASS new service data root uses the protected ACL from creation'

    $extra = Join-Path $fixture 'outside.db'
    [IO.File]::WriteAllText($extra, 'separate fixture file')
    $link = Join-Path $legacy 'link.db'
    New-Item -ItemType HardLink -Path $link -Target $extra | Out-Null
    try { $null = $prepare.Invoke($application); throw 'Hard link accepted.' }
    catch { if ($_.Exception.GetBaseException().Message -notlike '*链接*') { throw } }
    'PASS unexpected linked files are rejected'

    $acl = Get-Acl -LiteralPath $fixture
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($users, 'DeleteSubdirectoriesAndFiles', 'Allow'))
    Set-Acl -LiteralPath $fixture -AclObject $acl
    try { $null = $prepare.Invoke($freshApplication); throw 'Replaceable data root accepted.' }
    catch { if ($_.Exception.GetBaseException() -isnot [UnauthorizedAccessException]) { throw } }
    'PASS parent directory cannot grant ordinary users permission to replace service data'
} finally {
    if (!$fixture.StartsWith($base.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
        throw "Unexpected fixture path $fixture"
    }
    Remove-Item -LiteralPath $fixture -Recurse -Force
}
