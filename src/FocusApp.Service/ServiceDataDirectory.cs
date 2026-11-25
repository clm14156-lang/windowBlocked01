using System.Security.AccessControl;
using System.Security.Principal;

namespace FocusApp.Service;

internal static class ServiceDataDirectory
{
    internal static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    internal static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier TrustedInstaller = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    internal static string ApplicationPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FocusApp");

    internal static string Prepare(string applicationDirectory)
    {
        // Installed startup validates only. The installer owns creation and migration.
        using var ancestors = SafeDataMigrationFileSystem.PinAncestors(applicationDirectory);
        ServiceDataMigration.AssertStartupAllowed(applicationDirectory);
        AssertPrivateTree(applicationDirectory);
        var data = Path.Combine(applicationDirectory, "Data");
        using var handle = SafeDataMigrationFileSystem.Open(data, directory: true);
        return data;
    }

    internal static void AssertPrivateTree(string root)
    {
        using var tree = SafeDataMigrationFileSystem.Capture(root);
        foreach (var item in tree.Items)
        {
            AssertPrivate(item.Security, item.FullPath);
            if (item.RelativePath.Length == 0 && !item.Security.AreAccessRulesProtected)
                throw new UnauthorizedAccessException($"正式数据根目录必须禁用权限继承：{root}");
        }
    }

    internal static void AssertPrivate(FileSystemSecurity security, string path)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        if (!IsTrusted(descriptor.Owner) || descriptor.DiscretionaryAcl is null ||
            rules.Any(rule => rule.AccessControlType != AccessControlType.Allow || !IsTrusted(rule.IdentityReference)) ||
            new[] { SystemAccount, Administrators }.Any(account => !rules.Any(rule =>
                rule.IdentityReference == account && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (ExpandRights(rule.FileSystemRights) & FileSystemRights.FullControl) == FileSystemRights.FullControl)))
            throw new UnauthorizedAccessException($"服务数据项的所有者或权限不受信任：{path}");
    }

    internal static void AssertAncestor(FileSystemSecurity security, string path, bool volumeRoot)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var owner = descriptor.Owner;
        var forbidden = FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership |
            FileSystemRights.DeleteSubdirectoriesAndFiles;
        // ProgramData is shared. FILE_WRITE_DATA on a directory means ADD_FILE,
        // not permission to write an existing, protected descendant. Attribute
        // writes are also allowed here; path handles/reparse checks and private
        // child ACLs enforce the namespace boundary. Never relax AssertPrivate.
        if (!volumeRoot) forbidden |= FileSystemRights.Delete;
        if ((!IsTrusted(owner) && owner != TrustedInstaller) || descriptor.DiscretionaryAcl is null)
            throw new UnauthorizedAccessException($"服务数据父路径的所有者或 DACL 不可信：{path}");
        var unsafeRule = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().FirstOrDefault(rule =>
                rule.AccessControlType == AccessControlType.Allow && !IsTrusted(rule.IdentityReference) &&
                rule.IdentityReference != TrustedInstaller &&
                (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (ExpandRights(rule.FileSystemRights) & forbidden) != 0);
        if (unsafeRule is not null)
            throw new UnauthorizedAccessException($"服务数据父路径可被不可信账户控制：{path}；账户 {unsafeRule.IdentityReference.Value}，危险权限 {ExpandRights(unsafeRule.FileSystemRights) & forbidden}");
    }

    private static FileSystemRights ExpandRights(FileSystemRights rights)
    {
        var mask = unchecked((uint)rights);
        var expanded = mask & 0x0FFFFFFF;
        if ((mask & 0x10000000) != 0) expanded |= 0x001F01FF; // GENERIC_ALL
        if ((mask & 0x80000000) != 0) expanded |= 0x00120089; // FILE_GENERIC_READ
        if ((mask & 0x40000000) != 0) expanded |= 0x00120116; // FILE_GENERIC_WRITE
        if ((mask & 0x20000000) != 0) expanded |= 0x001200A0; // FILE_GENERIC_EXECUTE
        return (FileSystemRights)expanded;
    }

    private static bool IsTrusted(IdentityReference? identity) => identity == SystemAccount || identity == Administrators;

    internal static DirectorySecurity CreateDirectorySecurity()
    {
        var security = new DirectorySecurity();
        SetPrivateRules(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        return security;
    }

    internal static FileSecurity CreateFileSecurity()
    {
        var security = new FileSecurity();
        SetPrivateRules(security, InheritanceFlags.None);
        return security;
    }

    private static void SetPrivateRules(FileSystemSecurity security, InheritanceFlags inheritance)
    {
        security.SetOwner(Administrators);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { SystemAccount, Administrators })
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
    }

}
