using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FocusApp.Service;

internal static class ServiceDataDirectory
{
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private const FileSystemRights ChangeSecurity = FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership;

    internal static string Prepare(string applicationDirectory)
    {
        var parent = Directory.GetParent(applicationDirectory) ?? throw new InvalidOperationException("无法确定服务数据目录。");
        using var parentHandle = OpenPlainItem(parent.FullName, directory: true);
        AssertTrusted(parent.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), parent,
            ChangeSecurity | FileSystemRights.DeleteSubdirectoriesAndFiles);
        var application = EnsureDirectory(applicationDirectory);
        using var applicationHandle = OpenPlainItem(application.FullName, directory: true);
        Restrict(application.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), application);

        var data = EnsureDirectory(Path.Combine(application.FullName, "Data"));
        ProtectTree(data);
        return data.FullName;
    }

    private static DirectoryInfo EnsureDirectory(string path)
    {
        var directory = new DirectoryInfo(path);
        try { _ = File.GetAttributes(path); }
        catch (FileNotFoundException) { directory.Create(CreateDirectorySecurity()); }
        catch (DirectoryNotFoundException) { directory.Create(CreateDirectorySecurity()); }
        return directory;
    }

    private static void ProtectTree(DirectoryInfo directory)
    {
        using var handle = OpenPlainItem(directory.FullName, directory: true);
        Restrict(directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), directory);
        foreach (var item in directory.EnumerateFileSystemInfos())
        {
            if (item is DirectoryInfo child)
            {
                ProtectTree(child);
            }
            else if (item is FileInfo file)
            {
                using var fileHandle = OpenPlainItem(file.FullName, directory: false);
                Restrict(file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), file);
            }
        }
    }

    private static void Restrict(FileSystemSecurity previous, FileSystemInfo item)
    {
        AssertTrusted(previous, item, ChangeSecurity);
        if (item is DirectoryInfo directory)
            directory.SetAccessControl(CreateDirectorySecurity());
        else if (item is FileInfo file)
        {
            var security = new FileSecurity();
            SetPrivateRules(security, InheritanceFlags.None);
            file.SetAccessControl(security);
        }
    }

    private static void AssertTrusted(FileSystemSecurity security, FileSystemInfo item, FileSystemRights restrictedRights)
    {
        if (!IsTrusted(security.GetOwner(typeof(SecurityIdentifier))) || security
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                !IsTrusted(rule.IdentityReference) && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                (rule.FileSystemRights & restrictedRights) != 0))
        {
            throw new UnauthorizedAccessException($"服务数据项的所有者或权限不受信任：{item.FullName}");
        }
    }

    private static bool IsTrusted(IdentityReference? identity) => identity == SystemAccount || identity == Administrators;

    private static DirectorySecurity CreateDirectorySecurity()
    {
        var security = new DirectorySecurity();
        SetPrivateRules(security, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
        return security;
    }

    private static void SetPrivateRules(FileSystemSecurity security, InheritanceFlags inheritance)
    {
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var account in new[] { SystemAccount, Administrators })
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, inheritance,
                PropagationFlags.None, AccessControlType.Allow));
    }

    private static SafeFileHandle OpenPlainItem(string path, bool directory)
    {
        const uint fileReadAttributes = 0x80;
        const uint openExisting = 3;
        const uint openReparsePoint = 0x00200000;
        const uint backupSemantics = 0x02000000;
        var handle = CreateFile(path, fileReadAttributes, FileShare.Read, IntPtr.Zero, openExisting,
            openReparsePoint | backupSemantics, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
                throw new IOException($"无法安全打开服务数据项：{path}", new Win32Exception(Marshal.GetLastWin32Error()));
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                ((info.Attributes & FileAttributes.Directory) != 0) != directory || (!directory && info.LinkCount != 1))
                throw new IOException($"服务数据项包含重解析点或其他不受支持的链接：{path}");
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}
