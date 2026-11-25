$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '..\..\scripts\FocusAppInstallDirectory.ps1')

$trusted = 'S-1-5-18', 'S-1-5-32-544'
$cases = @(
    @{ Scope = 'Volume'; Dacl = '(A;;0x1301bf;;;AU)'; Expected = $null },
    @{ Scope = 'Volume'; Dacl = '(A;;GW;;;AU)'; Expected = $null },
    @{ Scope = 'Volume'; Dacl = '(A;;0x40;;;AU)'; Expected = 'PATH_DELETE_CHILD' },
    @{ Scope = 'Volume'; Dacl = '(A;;0x40000;;;AU)'; Expected = 'PATH_CHANGE_ACL' },
    @{ Scope = 'Volume'; Dacl = '(A;;GA;;;AU)'; Expected = 'PATH_DELETE_CHILD' },
    @{ Scope = 'Volume'; Dacl = '(A;OICIIO;GA;;;AU)'; Expected = $null },
    @{ Scope = 'Volume'; Dacl = '(D;;0x40;;;AU)(A;;0x40;;;AU)'; Expected = $null },
    @{ Scope = 'Volume'; Dacl = '(D;;0x40;;;BU)(A;;0x40;;;AU)'; Expected = 'PATH_DELETE_CHILD' },
    @{ Scope = 'Volume'; Dacl = '(A;;0x40;;;AU)(D;;0x40;;;AU)'; Expected = 'PATH_DELETE_CHILD' },
    @{ Scope = 'Volume'; Dacl = '(A;;GA;;;BA)'; Expected = $null },
    @{ Scope = 'Ancestor'; Dacl = '(A;;0x4;;;AU)'; Expected = $null },
    @{ Scope = 'Ancestor'; Dacl = '(A;;SD;;;AU)'; Expected = 'PATH_DELETE' },
    @{ Scope = 'Ancestor'; Dacl = '(A;;0x100;;;AU)'; Expected = 'PATH_REDIRECT' },
    @{ Scope = 'Payload'; Dacl = '(A;;0x4;;;AU)'; Expected = 'PATH_WRITE' }
)
foreach ($case in $cases) {
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new('O:BAD:P' + $case.Dacl)
    $actual = (Get-FocusAppPathGrant $descriptor.DiscretionaryAcl $trusted $case.Scope).Reason
    if ($actual -ne $case.Expected) { throw "$($case.Scope) $($case.Dacl): expected '$($case.Expected)', got '$actual'." }
}
'PASS the install path ACL policy for disk roots, ancestors and payloads'

$base = Join-Path $PSScriptRoot '..\..\.verify\install-path-acl'
$fixture = Join-Path $base ([guid]::NewGuid().ToString('N'))
$target = Join-Path $fixture 'actual'
$link = Join-Path $fixture 'junction'
try {
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    New-Item -ItemType Junction -Path $link -Target $target | Out-Null
    try { $null = Assert-FocusAppPlainDirectory $link; throw 'Unexpectedly accepted a directory junction.' }
    catch { if ($_.Exception.Message -notlike 'FOCUSTIME_REPARSE:*') { throw } }
    'PASS a directory junction is rejected without following its target'
} finally {
    foreach ($directory in $link,$target,$fixture) {
        if ([IO.Directory]::Exists($directory)) { [IO.Directory]::Delete($directory) }
    }
}
