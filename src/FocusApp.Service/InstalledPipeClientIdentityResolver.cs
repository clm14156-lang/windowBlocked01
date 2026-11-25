using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using FocusApp.Contracts;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace FocusApp.Service;

internal interface IVerifiedPipeClientRole
{
    IpcClientRole ResolveRole(NamedPipeServerStream pipe, string userSid);
}

internal sealed class InstalledPipeClientIdentityResolver : IClientIdentityResolver, IVerifiedPipeClientRole
{
    private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}_is1";
    private readonly NamedPipeClientIdentityResolver _identity = new();

    internal enum PathScope { Volume, Ancestor, Payload }

    public string Resolve(NamedPipeServerStream pipe) => _identity.Resolve(pipe);

    public IpcClientRole ResolveRole(NamedPipeServerStream pipe, string userSid)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var processId) || processId == 0 ||
            !GetNamedPipeClientSessionId(pipe.SafePipeHandle, out var sessionId) || sessionId == 0 ||
            !ProcessIdToSessionId(processId, out var processSessionId) || processSessionId != sessionId)
            throw new UnauthorizedAccessException("无法验证 IPC 客户端进程或交互会话。");

        using var process = OpenProcess(0x1000, inheritHandle: false, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process.IsInvalid || !OpenProcessToken(process, 0x0008, out var token)) // TOKEN_QUERY
            throw new UnauthorizedAccessException("无法验证 IPC 客户端进程令牌。");
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            if (!string.Equals(identity.User?.Value, userSid, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("IPC 连接与客户端进程的用户身份不一致。");
        }

        var image = new StringBuilder(32768);
        var length = image.Capacity;
        if (!QueryFullProcessImageName(process, 0, image, ref length))
            throw new UnauthorizedAccessException("无法验证 IPC 客户端程序路径。");

        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var registration = machine.OpenSubKey(UninstallKey);
        var installedPath = registration?.GetValue("Inno Setup: App Path") as string;
        if (string.IsNullOrWhiteSpace(installedPath) || !Path.IsPathFullyQualified(installedPath))
            throw new UnauthorizedAccessException("找不到可信的 FocusTime 客户端安装记录。");

        var directory = new DirectoryInfo(Path.GetFullPath(installedPath));
        var imagePath = image.ToString();
        var role = MatchInstalledRole(directory.FullName, imagePath);
        VerifyProtectedImage(directory, new FileInfo(imagePath));
        return role;
    }

    internal static IpcClientRole MatchInstalledRole(string directory, string imagePath)
    {
        if (string.Equals(imagePath, Path.Combine(directory, "FocusApp.Agent.exe"), StringComparison.OrdinalIgnoreCase))
            return IpcClientRole.Agent;
        if (string.Equals(imagePath, Path.Combine(directory, "FocusApp.Desktop.exe"), StringComparison.OrdinalIgnoreCase))
            return IpcClientRole.Desktop;
        throw new UnauthorizedAccessException("IPC 客户端不属于已注册的 FocusTime 安装。");
    }

    private static void VerifyProtectedImage(DirectoryInfo directory, FileInfo image)
    {
        var directories = new Stack<DirectoryInfo>();
        for (DirectoryInfo? parent = directory; parent is not null; parent = parent.Parent)
            directories.Push(parent);
        foreach (var parent in directories)
        {
            RejectReparsePoint(parent);
            var scope = parent == directory ? PathScope.Payload : parent.Parent is null ? PathScope.Volume : PathScope.Ancestor;
            VerifyProtectedItem(parent, parent.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), scope);
        }
        RejectReparsePoint(image);
        VerifyProtectedItem(image, image.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), PathScope.Payload);
    }

    private static void RejectReparsePoint(FileSystemInfo item)
    {
        if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException($"IPC 客户端路径包含重解析点：{item.FullName}");
    }

    private static void VerifyProtectedItem(FileSystemInfo item, FileSystemSecurity security, PathScope scope)
    {
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var reason = !IsTrusted(descriptor.Owner?.Value) ? "PATH_OWNER" : FindPathGrant(descriptor.DiscretionaryAcl, scope);
        if (reason is not null)
            throw new UnauthorizedAccessException($"IPC 客户端路径未通过安全检查 ({reason})：{item.FullName}");
    }

    // Keep these decisions in sync with Get-FocusAppPathGrant in FocusAppInstallDirectory.ps1.
    internal static string? FindPathGrant(RawAcl? dacl, PathScope scope)
    {
        if (dacl is null) return "PATH_DACL";
        var denied = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (GenericAce entry in dacl)
        {
            if ((entry.AceFlags & AceFlags.InheritOnly) != 0) continue;
            if (entry is not QualifiedAce ace) return "PATH_DACL";
            var sid = ace.SecurityIdentifier.Value;
            if (IsTrusted(sid)) continue;
            var mask = ace.AccessMask;
            if ((mask & 0x10000000) != 0) mask |= 0x1F01FF; // GENERIC_ALL
            if ((mask & 0x40000000) != 0) mask |= 0x120116; // GENERIC_WRITE
            if (ace.AceQualifier == AceQualifier.AccessDenied && ace is CommonAce && !ace.IsCallback)
                denied[sid] = denied.GetValueOrDefault(sid) | mask;
            if (ace.AceQualifier != AceQualifier.AccessAllowed) continue;

            mask &= ~denied.GetValueOrDefault(sid);
            if ((mask & (int)FileSystemRights.DeleteSubdirectoriesAndFiles) != 0) return "PATH_DELETE_CHILD";
            if ((mask & (int)(FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership)) != 0) return "PATH_CHANGE_ACL";
            if (scope == PathScope.Volume) continue;
            if ((mask & (int)FileSystemRights.Delete) != 0) return "PATH_DELETE";
            if ((mask & (int)(FileSystemRights.WriteData | FileSystemRights.WriteAttributes)) != 0) return "PATH_REDIRECT";
            if (scope == PathScope.Payload && (mask & (int)(FileSystemRights.AppendData | FileSystemRights.WriteExtendedAttributes)) != 0)
                return "PATH_WRITE";
        }
        return null;
    }

    private static bool IsTrusted(string? sid) => sid is
        "S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder image, ref int length);
}
