function Get-FocusAppProgramFilesDirectory {
    $windows = [Microsoft.Win32.RegistryKey]::OpenBaseKey(
        [Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $windows.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion')
        try { [IO.Path]::GetFullPath($key.GetValue('ProgramFilesDir')).TrimEnd('\') }
        finally { $key.Dispose() }
    } finally { $windows.Dispose() }
}

function Get-FocusAppServiceDirectory {
    Join-Path (Get-FocusAppProgramFilesDirectory) 'FocusApp Service'
}

function Get-FocusAppServiceDacl([string]$Name) {
    $output = & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') sdshow $Name
    if ($LASTEXITCODE -ne 0) { throw "Could not read the $Name service DACL." }
    $sddl = $output | ForEach-Object { $_.Trim() } | Where-Object { $_ -match '^D:' } | Select-Object -First 1
    if (!$sddl) { throw "The $Name service DACL was missing." }
    $descriptor = [Security.AccessControl.RawSecurityDescriptor]::new($sddl)
    $descriptor.GetSddlForm([Security.AccessControl.AccessControlSections]::Access)
}

function Set-FocusAppServiceDacl([string]$Name, [string]$Dacl) {
    & (Join-Path ([Environment]::SystemDirectory) 'sc.exe') sdset $Name $Dacl | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Could not set the $Name service DACL." }
}

function Get-FocusAppInstallVolume([string]$Root) {
    $drive = [IO.DriveInfo]::new($Root)
    if (!$drive.IsReady -or $drive.DriveType -notin @([IO.DriveType]::Fixed, [IO.DriveType]::Removable)) { return }
    $letter = $Root.TrimEnd('\')
    if (Get-CimInstance Win32_Volume -Filter "DriveLetter='$letter'") { $drive.DriveFormat }
}

function Get-FocusAppVolumeIdentity([string]$Path) {
    $letter = [IO.Path]::GetPathRoot($Path).TrimEnd('\')
    (Get-CimInstance Win32_Volume -Filter "DriveLetter='$letter'").DeviceID
}

function Get-FocusAppInstallPath([string]$Path, [switch]$UserVolumes) {
    $Path = $Path.TrimEnd('\')
    if ($Path -notmatch '^[A-Za-z]:\\[^\\]+(?:\\[^\\]+)*$') { throw "FOCUSTIME_PATH: $Path" }
    foreach ($part in $Path.Substring(3).Split('\')) {
        if ($part -match '[\x00-\x1f<>:"/|?*]|[ .]$' -or
            $part -match '^(CON|PRN|AUX|NUL|COM[1-9\u00b9\u00b2\u00b3]|LPT[1-9\u00b9\u00b2\u00b3]) *(\.|$)') { throw "FOCUSTIME_PATH: $Path" }
    }
    $fullPath = [IO.Path]::GetFullPath($Path)
    $root = [IO.Path]::GetPathRoot($fullPath)
    $format = Get-FocusAppInstallVolume $root
    if (!$format) { throw "FOCUSTIME_VOLUME: $root" }
    if ($format -notin 'NTFS', 'ReFS' -and (!$UserVolumes -or $format -notin 'FAT32', 'FAT', 'exFAT')) {
        throw "FOCUSTIME_FILESYSTEM: $root ($format)"
    }
    $fullPath
}

function Test-FocusAppProtectedClientPath([string]$Path) {
    if ([IO.DriveInfo]::new([IO.Path]::GetPathRoot($Path)).DriveFormat -notin 'NTFS', 'ReFS') { return $false }
    try {
        Assert-FocusAppInstallParent $Path -ClientAncestors -AllowMissing
        if (Test-FocusAppDirectoryPath $Path) { Assert-FocusAppProtectedItem (Get-Item -LiteralPath $Path -Force) }
        return $true
    } catch {
        if ($_.Exception.Message -match '^FOCUSTIME_PATH_(OWNER|DACL|DELETE_CHILD|CHANGE_ACL|DELETE|REDIRECT|WRITE):') { return $false }
        throw
    }
}

function Assert-FocusAppPlainDirectory([string]$Path) {
    try { $attributes = [IO.File]::GetAttributes($Path) }
    catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { return $false }
    if ($attributes -band [IO.FileAttributes]::ReparsePoint) { throw "FOCUSTIME_REPARSE: $Path" }
    if (!($attributes -band [IO.FileAttributes]::Directory)) { throw "FOCUSTIME_NOT_DIRECTORY: $Path" }
    $true
}

function Test-FocusAppDirectoryPath([string]$Path) {
    $current = [IO.Path]::GetPathRoot($Path)
    foreach ($part in $Path.Substring($current.Length).Split('\')) {
        $current = Join-Path $current $part
        if (!(Assert-FocusAppPlainDirectory $current)) { return $false }
    }
    $true
}

function Get-FocusAppProtectedDirectorySecurity {
    $administrators = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
    $security = [Security.AccessControl.DirectorySecurity]::new()
    $security.SetOwner($administrators)
    $security.SetAccessRuleProtection($true, $false)
    $inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
    foreach ($entry in @(
        @{ Sid = 'S-1-5-32-544'; Rights = 'FullControl' }
        @{ Sid = 'S-1-5-18'; Rights = 'FullControl' }
        @{ Sid = 'S-1-5-32-545'; Rights = 'ReadAndExecute' }
    )) {
        $sid = [Security.Principal.SecurityIdentifier]::new($entry.Sid)
        $security.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
            $sid, [Security.AccessControl.FileSystemRights]$entry.Rights, $inherit, 'None', 'Allow'))
    }
    $security
}

function Assert-FocusAppProtectedItem($Item, [switch]$VolumeRoot, [switch]$ClientAncestor) {
    if ($Item.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "FOCUSTIME_REPARSE: $($Item.FullName)"
    }
    $acl = [Security.AccessControl.RawSecurityDescriptor]::new(
        (Get-Acl -LiteralPath $Item.FullName).GetSecurityDescriptorBinaryForm(), 0)
    $trusted = 'S-1-5-18', 'S-1-5-32-544', 'S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'
    if ($acl.Owner.Value -notin $trusted) {
        throw "FOCUSTIME_PATH_OWNER: $($Item.FullName) [SID=$($acl.Owner.Value)]"
    }
    if ($null -eq $acl.DiscretionaryAcl) { throw "FOCUSTIME_PATH_DACL: $($Item.FullName)" }

    $scope = if ($VolumeRoot) { 'Volume' } elseif ($ClientAncestor) { 'Ancestor' } else { 'Payload' }
    $grant = Get-FocusAppPathGrant $acl.DiscretionaryAcl $trusted $scope
    if ($grant) {
        throw "FOCUSTIME_$($grant.Reason): $($Item.FullName) [SID=$($grant.Sid)]"
    }
}

# Keep these decisions in sync with InstalledPipeClientIdentityResolver.FindPathGrant.
function Get-FocusAppPathGrant($Dacl, [string[]]$Trusted, [string]$Scope) {
    $checks = [ordered]@{
        PATH_DELETE_CHILD = 0x000040
        PATH_CHANGE_ACL = 0x0C0000
    }
    if ($Scope -ne 'Volume') {
        $checks.PATH_DELETE = 0x010000
        # On a directory FILE_WRITE_DATA is FILE_ADD_FILE. Both it and
        # FILE_WRITE_ATTRIBUTES can grant access to set a reparse point.
        $checks.PATH_REDIRECT = 0x000102
        if ($Scope -eq 'Payload') { $checks.PATH_WRITE = 0x000014 }
    }
    $denied = @{}
    foreach ($ace in $Dacl) {
        if ([int]$ace.AceFlags -band [int][Security.AccessControl.AceFlags]::InheritOnly) { continue }
        if ($ace -isnot [Security.AccessControl.QualifiedAce]) {
            return @{ Reason = 'PATH_DACL'; Sid = '?' }
        }
        $sid = $ace.SecurityIdentifier.Value
        if ($sid -in $Trusted) { continue }
        $mask = $ace.AccessMask
        if ($mask -band 0x10000000) { $mask = $mask -bor 0x1F01FF } # GENERIC_ALL
        if ($mask -band 0x40000000) { $mask = $mask -bor 0x120116 } # GENERIC_WRITE
        if ($ace.AceQualifier -eq 'AccessDenied') {
            # A deny for the same SID applies before a later allow. Do not
            # assume membership in unrelated local or domain groups.
            if ($ace -is [Security.AccessControl.CommonAce] -and !$ace.IsCallback) {
                $denied[$sid] = [int]$denied[$sid] -bor $mask
            }
        } elseif ($ace.AceQualifier -eq 'AccessAllowed') {
            $mask = $mask -band (-bnot [int]$denied[$sid])
            foreach ($check in $checks.GetEnumerator()) {
                if ($mask -band $check.Value) { return @{ Reason = $check.Key; Sid = $sid } }
            }
        }
    }
}

function Assert-FocusAppInstallParent([string]$Path, [switch]$ClientAncestors, [switch]$AllowMissing) {
    $root = [IO.Path]::GetPathRoot($Path)
    $ancestors = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $parent = [IO.Directory]::GetParent($Path)
    while ($parent) {
        $ancestors.Push($parent)
        $parent = $parent.Parent
    }
    while ($ancestors.Count -gt 0) {
        $parent = $ancestors.Pop()
        if (!(Assert-FocusAppPlainDirectory $parent.FullName)) {
            if ($AllowMissing) { return }
            throw "FOCUSTIME_MISSING_PARENT: $($parent.FullName)"
        }
        Assert-FocusAppProtectedItem $parent -VolumeRoot:($parent.FullName -eq $root) -ClientAncestor:$ClientAncestors
    }
}

function Assert-FocusAppInstallDirectory([string]$Path, [switch]$Client) {
    # The installer pins the client directory chain for the duration of elevated writes.
    if (!$Client) { Assert-FocusAppInstallParent $Path }
    $root = Get-Item -LiteralPath $Path -Force
    if (!$root.PSIsContainer) { throw "FOCUSTIME_PATH: $Path" }
    Assert-FocusAppProtectedItem $root
    $pending = [Collections.Generic.Queue[string]]::new()
    $pending.Enqueue($root.FullName)
    while ($pending.Count -gt 0) {
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Dequeue()) -Force) {
            Assert-FocusAppProtectedItem $item
            if ($item.PSIsContainer) { $pending.Enqueue($item.FullName) }
        }
    }
}
