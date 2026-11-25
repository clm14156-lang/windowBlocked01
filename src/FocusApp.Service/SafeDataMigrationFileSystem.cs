using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace FocusApp.Service;

// Source ACLs are never changed. User-owned data is copied from an immutable VSS
// view into newly created private objects; a mutable tree is not a snapshot.
internal static class SafeDataMigrationFileSystem
{
    internal sealed record Identity(uint Volume, ulong File);
    internal sealed record Entry(string RelativePath, string FullPath, bool Directory, Identity Id,
        long Length, FileSystemSecurity Security, SafeFileHandle Handle);
    internal sealed record ManifestEntry(string Path, bool Directory, long Length, string? Sha256);

    internal sealed class HandleSet : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = [];
        public void Dispose() { for (var i = Handles.Count - 1; i >= 0; i--) Handles[i].Dispose(); }
    }

    internal sealed class Tree : IDisposable
    {
        internal List<Entry> Items { get; } = [];
        public void Dispose() { for (var i = Items.Count - 1; i >= 0; i--) Items[i].Handle.Dispose(); }
    }

    internal static HandleSet PinAncestors(string path)
    {
        path = Path.GetFullPath(path);
        var chain = new Stack<DirectoryInfo>();
        for (var parent = Directory.GetParent(path); parent is not null; parent = parent.Parent) chain.Push(parent);
        var pins = new HandleSet();
        try
        {
            while (chain.TryPop(out var parent))
            {
                // These ancestors are administrator-managed and validated below.
                // Allow child-entry writes, but pin the ancestor against deletion.
                var handle = pins.Handles.Count == 0
                    ? Open(parent.FullName, directory: true, writableParent: true)
                    : OpenRelative(pins.Handles[^1], parent.Name, directory: true, readData: false,
                        exclusive: false, writableParent: true);
                pins.Handles.Add(handle);
                ServiceDataDirectory.AssertAncestor(ReadSecurity(handle, true), parent.FullName,
                    string.Equals(parent.FullName, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase));
            }
            return pins;
        }
        catch { pins.Dispose(); throw; }
    }

    internal static SafeFileHandle Open(string path, bool directory, bool readData = false,
        bool exclusive = false, bool rename = false, bool writableParent = false)
    {
        const uint readControl = 0x00020000, readAttributes = 0x80, delete = 0x00010000;
        var handle = CreateFile(path, readControl | readAttributes | (readData || directory ? 1u : 0u) | (rename ? delete : 0u),
            exclusive ? FileShare.None : writableParent ? FileShare.ReadWrite : FileShare.Read,
            IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        try { _ = GetInfo(handle, path, directory); return handle; }
        catch { handle.Dispose(); throw; }
    }

    internal static Identity GetIdentity(string path, bool directory)
    {
        using var handle = Open(path, directory);
        return Id(GetInfo(handle, path, directory));
    }

    private static Identity Id(FileInformation info) => new(info.VolumeSerialNumber,
        ((ulong)info.IndexHigh << 32) | info.IndexLow);

    private static FileInformation GetInfo(SafeFileHandle handle, string path, bool directory)
    {
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            throw new IOException($"无法安全打开服务数据项：{path}", new Win32Exception(Marshal.GetLastWin32Error()));
        if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
            ((info.Attributes & FileAttributes.Directory) != 0) != directory || (!directory && info.LinkCount != 1))
            throw new IOException($"服务数据项包含重解析点或其他不受支持的链接：{path}");
        return info;
    }

    internal static FileSystemSecurity ReadSecurity(SafeFileHandle handle, bool directory)
    {
        var result = GetSecurityInfo(handle, 1, 5, out _, out _, out _, out _, out var descriptor);
        if (result != 0) throw new Win32Exception((int)result);
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
            security.SetSecurityDescriptorBinaryForm(bytes, AccessControlSections.Owner | AccessControlSections.Access);
            return security;
        }
        finally { _ = LocalFree(descriptor); }
    }

    internal static Tree Capture(string root, bool readFiles = false, bool exclusiveFiles = false, bool renameRoot = false)
    {
        var tree = new Tree();
        try { Visit(root, "", true, null, null); return tree; }
        catch { tree.Dispose(); throw; }

        void Visit(string path, string relative, bool directory, SafeFileHandle? parent, string? name)
        {
            var handle = parent is null
                ? Open(path, directory, readFiles && !directory, exclusiveFiles && !directory, renameRoot)
                : OpenRelative(parent, name!, directory, readFiles && !directory, exclusiveFiles && !directory);
            try
            {
                var info = GetInfo(handle, path, directory);
                if (!directory && readFiles) AssertUnnamedStreamOnly(handle, path);
                tree.Items.Add(new Entry(relative, path, directory, Id(info),
                    ((long)info.SizeHigh << 32) | info.SizeLow, ReadSecurity(handle, directory), handle));
            }
            catch { handle.Dispose(); throw; }
            if (!directory) return;
            foreach (var child in Enumerate(handle))
            {
                ValidateName(child.Name);
                Visit(Path.Combine(path, child.Name), relative.Length == 0 ? child.Name : Path.Combine(relative, child.Name),
                    child.Directory, handle, child.Name);
            }
        }
    }

    private static SafeFileHandle OpenRelative(SafeFileHandle parent, string name, bool directory, bool readData,
        bool exclusive, bool writableParent = false, bool create = false, IntPtr descriptor = default)
    {
        ValidateName(name);
        var text = Marshal.StringToHGlobalUni(name);
        var unicode = new UnicodeString { Length = checked((ushort)(name.Length * 2)), MaximumLength = checked((ushort)(name.Length * 2)), Buffer = text };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            Marshal.StructureToPtr(unicode, pointer, false);
            var attributes = new ObjectAttributes
            {
                Length = Marshal.SizeOf<ObjectAttributes>(), RootDirectory = parent.DangerousGetHandle(),
                // A single validated component cannot traverse an intermediate
                // link. Open the reparse point itself, then reject it via GetInfo.
                ObjectName = pointer, Attributes = 0x40, SecurityDescriptor = descriptor
            };
            var access = 0x00120080u | (directory || readData ? 1u : 0u) | (create && !directory ? 2u : 0u);
            var status = NtCreateFile(out var handle, access,
                ref attributes, out _, IntPtr.Zero, 0, exclusive ? FileShare.None : writableParent ? FileShare.ReadWrite : FileShare.Read,
                create ? 2u : 1u, 0x00204020u | (directory ? 1u : 0x40u), IntPtr.Zero, 0);
            if (status < 0) { handle?.Dispose(); throw new IOException($"无法安全打开数据子项：{name}", new Win32Exception((int)RtlNtStatusToDosError(status))); }
            try { _ = GetInfo(handle, name, directory); return handle; }
            catch { handle.Dispose(); throw; }
        }
        finally { Marshal.FreeHGlobal(pointer); Marshal.FreeHGlobal(text); }
    }

    private static List<(string Name, bool Directory)> Enumerate(SafeFileHandle directory)
    {
        const int size = 64 * 1024;
        var buffer = Marshal.AllocHGlobal(size);
        var result = new List<(string, bool)>();
        try
        {
            var restart = true;
            while (true)
            {
                if (!GetFileInformationByHandleEx(directory, restart ? 11 : 10, buffer, size))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == 18) break;
                    throw new Win32Exception(error);
                }
                restart = false;
                var offset = 0;
                while (true)
                {
                    var item = buffer + offset;
                    var length = Marshal.ReadInt32(item, 60);
                    if (length < 0 || (length & 1) != 0 || offset + 104 + length > size) throw new IOException("目录枚举结果无效。");
                    var name = Marshal.PtrToStringUni(item + 104, length / 2)!;
                    if (name is not ("." or "..")) result.Add((name, (Marshal.ReadInt32(item, 56) & 0x10) != 0));
                    var next = Marshal.ReadInt32(item);
                    if (next == 0) break;
                    if (next < 104 || offset + next >= size) throw new IOException("目录枚举偏移无效。");
                    offset += next;
                }
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        result.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(left.Item1, right.Item1));
        return result;
    }

    private static void ValidateName(string name)
    {
        if (name is "." or ".." || name.IndexOfAny([':', '\\', '/', '\0']) >= 0 || name.EndsWith('.') || name.EndsWith(' '))
            throw new IOException($"服务数据项名称不受支持：{name}");
    }

    private static void AssertUnnamedStreamOnly(SafeFileHandle handle, string path)
    {
        const int size = 64 * 1024;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var status = NtQueryInformationFile(handle, out var information, buffer, size, 22);
            if (status < 0) throw new Win32Exception((int)RtlNtStatusToDosError(status), path);
            if (information.Information.ToInt64() == 0) return;
            var offset = 0;
            while (true)
            {
                var item = buffer + offset;
                var length = Marshal.ReadInt32(item, 4);
                if (length < 0 || (length & 1) != 0 || offset + 24 + length > size ||
                    Marshal.PtrToStringUni(item + 24, length / 2) != "::$DATA")
                    throw new IOException($"迁移不支持附加数据流，原件已保留：{path}");
                var next = Marshal.ReadInt32(item);
                if (next == 0) break;
                if (next < 24 || offset + next >= size) throw new IOException("文件数据流信息无效。");
                offset += next;
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal sealed class BackupPrivilege : IDisposable
    {
        private readonly SafeAccessTokenHandle token;
        private TokenPrivileges previous;

        internal BackupPrivilege()
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token)) throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                if (!LookupPrivilegeValue(null, "SeBackupPrivilege", out var luid)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var requested = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };
                if (!AdjustTokenPrivileges(token, false, ref requested, Marshal.SizeOf<TokenPrivileges>(), out previous, out _) ||
                    Marshal.GetLastWin32Error() != 0)
                    throw new UnauthorizedAccessException("当前管理员无法启用只读备份权限；请在受控维护环境重试。");
            }
            catch { token.Dispose(); throw; }
        }

        public void Dispose()
        {
            _ = AdjustTokenPrivileges(token, false, ref previous, Marshal.SizeOf<TokenPrivileges>(), out _, out _);
            token.Dispose();
        }
    }

    internal static void CreatePrivateDirectory(string path)
    {
        path = Path.GetFullPath(path);
        using var parent = Open(Path.GetDirectoryName(path)!, true, writableParent: true);
        WithDescriptor(ServiceDataDirectory.CreateDirectorySecurity().GetSecurityDescriptorBinaryForm(), pointer =>
        {
            using var created = OpenRelative(parent, Path.GetFileName(path), true, false, false, create: true, descriptor: pointer);
            ServiceDataDirectory.AssertPrivate(ReadSecurity(created, true), path);
        });
    }

    internal static FileStream CreatePrivateFile(string path)
    {
        path = Path.GetFullPath(path);
        using var parent = Open(Path.GetDirectoryName(path)!, true, writableParent: true);
        SafeFileHandle? handle = null;
        WithDescriptor(ServiceDataDirectory.CreateFileSecurity().GetSecurityDescriptorBinaryForm(), pointer =>
        {
            handle = OpenRelative(parent, Path.GetFileName(path), false, false, true, create: true, descriptor: pointer);
        });
        try { return new FileStream(handle!, FileAccess.Write); }
        catch { handle?.Dispose(); throw; }
    }

    private static void WithDescriptor(byte[] bytes, Action<IntPtr> action)
    {
        var pointer = Marshal.AllocHGlobal(bytes.Length);
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); action(pointer); }
        finally { Marshal.FreeHGlobal(pointer); }
    }

    internal static bool Exists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static string Hash(Entry item)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[128 * 1024];
        long offset = 0;
        int count;
        while ((count = RandomAccess.Read(item.Handle, buffer, offset)) != 0)
        {
            hash.AppendData(buffer, 0, count);
            offset += count;
        }
        if (offset != item.Length) throw new IOException($"迁移期间文件长度改变：{item.FullPath}");
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static List<ManifestEntry> CopySnapshot(Tree source, string destination)
    {
        CreatePrivateDirectory(destination);
        var manifest = new List<ManifestEntry>();
        foreach (var entry in source.Items)
        {
            if (entry.RelativePath.Length == 0) { manifest.Add(new("", true, 0, null)); continue; }
            var target = Path.Combine(destination, entry.RelativePath);
            if (entry.Directory)
            {
                CreatePrivateDirectory(target);
                manifest.Add(new(entry.RelativePath, true, 0, null));
                continue;
            }
            using var output = CreatePrivateFile(target);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long offset = 0;
            int count;
            while ((count = RandomAccess.Read(entry.Handle, buffer, offset)) != 0)
            {
                output.Write(buffer, 0, count);
                hash.AppendData(buffer, 0, count);
                offset += count;
            }
            output.Flush(flushToDisk: true);
            if (offset != entry.Length) throw new IOException($"快照文件长度不匹配：{entry.FullPath}");
            manifest.Add(new(entry.RelativePath, false, offset, Convert.ToHexString(hash.GetHashAndReset())));
        }
        return manifest;
    }

    internal static void VerifyManifest(string root, IReadOnlyList<ManifestEntry> expected)
    {
        using var tree = Capture(root, readFiles: true, exclusiveFiles: true);
        if (tree.Items.Count != expected.Count) throw new IOException("迁移目录的文件清单发生变化。");
        var entries = expected.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
        foreach (var item in tree.Items)
        {
            ServiceDataDirectory.AssertPrivate(item.Security, item.FullPath);
            if (!entries.TryGetValue(item.RelativePath, out var before) || before.Directory != item.Directory ||
                (!item.Directory && (before.Length != item.Length || before.Sha256 != Hash(item))))
                throw new IOException($"迁移目录的内容校验失败：{item.FullPath}");
        }
    }

    // Rename this exact directory handle without replacing another namespace entry.
    internal static void Rename(SafeFileHandle directory, string target)
    {
        // The source is identified by its handle. Pin the destination parent and
        // keep ReplaceIfExists false, including when publishing into ProgramData.
        using var parent = Open(Path.GetDirectoryName(Path.GetFullPath(target))!, true, writableParent: true);
        var name = Encoding.Unicode.GetBytes(Path.GetFullPath(target));
        var offset = IntPtr.Size == 8 ? 20 : 12;
        // The Win32 DOS-path conversion also consumes the terminating WCHAR;
        // include it even though FileNameLength excludes that terminator.
        var buffer = Marshal.AllocHGlobal(offset + name.Length + 2);
        try
        {
            for (var i = 0; i < offset; i++) Marshal.WriteByte(buffer, i, 0);
            Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 16 : 8, name.Length);
            Marshal.Copy(name, 0, buffer + offset, name.Length);
            Marshal.WriteInt16(buffer, offset + name.Length, 0);
            if (!SetFileInformationByHandle(directory, 3, buffer, (uint)(offset + name.Length + 2)))
            {
                var error = Marshal.GetLastWin32Error();
                throw new IOException($"无法发布或保留迁移目录：{target}（Windows {error}）", new Win32Exception(error));
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static void ReplaceJournal(string source, string destination)
    {
        if (!MoveFileEx(source, destination, 0x9)) // REPLACE_EXISTING | WRITE_THROUGH
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法持久保存数据迁移状态。");
    }

    internal sealed record Snapshot(string Id, string DeviceObject, string VolumeName)
    {
        internal string Resolve(string liveRoot)
        {
            if (!Guid.TryParse(Id, out _) || !System.Text.RegularExpressions.Regex.IsMatch(DeviceObject,
                @"^\\\\\?\\GLOBALROOT\\Device\\HarddiskVolumeShadowCopy[0-9]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant))
                throw new IOException("VSS 返回了无效的快照设备路径。");
            var volume = Path.GetPathRoot(liveRoot)!;
            var guid = new StringBuilder(100);
            if (!GetVolumeNameForVolumeMountPoint(volume, guid, guid.Capacity) ||
                !string.Equals(guid.ToString(), VolumeName, StringComparison.OrdinalIgnoreCase))
                throw new IOException("VSS 快照与服务数据卷不匹配。");
            return DeviceObject + "\\" + liveRoot[volume.Length..];
        }
    }

    internal static Snapshot CreateSnapshot(string application)
    {
        // Fixed code and system executable: no command interpolation of path arguments.
        const string script = """
            $ErrorActionPreference = 'Stop'
            $env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
            $result = Invoke-CimMethod -ClassName Win32_ShadowCopy -MethodName Create -Arguments @{ Volume = $env:FOCUSTIME_DATA_VOLUME; Context = 'ClientAccessible' }
            if ($result.ReturnValue -ne 0) { throw "VSS error $($result.ReturnValue); close applications or use isolated maintenance." }
            $copy = Get-CimInstance Win32_ShadowCopy -Filter ("ID='" + $result.ShadowID + "'")
            @{ Id = $copy.ID; DeviceObject = $copy.DeviceObject; VolumeName = $copy.VolumeName } | ConvertTo-Json -Compress
            """;
        var json = RunSnapshotCommand(script, new Dictionary<string, string>
        {
            ["FOCUSTIME_DATA_VOLUME"] = Path.GetPathRoot(application)!
        });
        var snapshot = JsonSerializer.Deserialize<Snapshot>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
            ?? throw new IOException("VSS 未返回快照信息。");
        _ = snapshot.Resolve(application);
        return snapshot;
    }

    internal static void ReleaseSnapshot(Snapshot snapshot)
    {
        if (!Guid.TryParse(snapshot.Id, out var id)) throw new IOException("不能释放身份无效的快照。");
        const string script = """
            $ErrorActionPreference = 'Stop'
            $env:PSModulePath = [IO.Path]::Combine($PSHOME, 'Modules')
            $copy = Get-CimInstance Win32_ShadowCopy -Filter ("ID='" + $env:FOCUSTIME_SNAPSHOT_ID + "'")
            if (!$copy) { exit 0 }
            if ($copy.DeviceObject -ne $env:FOCUSTIME_SNAPSHOT_DEVICE -or $copy.VolumeName -ne $env:FOCUSTIME_SNAPSHOT_VOLUME) { throw 'Snapshot identity mismatch.' }
            $copy | Remove-CimInstance
            """;
        _ = RunSnapshotCommand(script, new Dictionary<string, string>
        {
            ["FOCUSTIME_SNAPSHOT_ID"] = id.ToString("B"), ["FOCUSTIME_SNAPSHOT_DEVICE"] = snapshot.DeviceObject,
            ["FOCUSTIME_SNAPSHOT_VOLUME"] = snapshot.VolumeName
        });
    }

    private static string RunSnapshotCommand(string script, Dictionary<string, string> environment)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(argument);
        foreach (var pair in environment) start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start) ?? throw new IOException("无法启动系统 VSS 维护进程。");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(120000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            throw new IOException("VSS 维护超时；原数据已保留，需检查后重试。");
        }
        var json = output.GetAwaiter().GetResult();
        var error = errors.GetAwaiter().GetResult();
        if (process.ExitCode != 0) throw new IOException($"VSS 数据维护失败；原数据未删除。{error}");
        return json;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int Inherit; }
    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory, ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor, SecurityQualityOfService;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock { public IntPtr Status, Information; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges { public uint Count; public Luid Luid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, SizeHigh, SizeLow, LinkCount, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreatePrivateFileNative(string path, uint access, FileShare share, ref SecurityAttributes security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectory(string path, ref SecurityAttributes attributes);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int type, IntPtr info, int length);
    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock status, IntPtr allocation, uint fileAttributes, FileShare share, uint disposition,
        uint options, IntPtr ea, uint eaLength);
    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);
    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationFile(SafeFileHandle handle, out IoStatusBlock status, IntPtr info, int length, int type);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out Luid luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, [MarshalAs(UnmanagedType.Bool)] bool disable,
        ref TokenPrivileges requested, int length, out TokenPrivileges previous, out int returned);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(SafeFileHandle handle, int objectType, uint information,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr descriptor);
    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr descriptor);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int type, IntPtr information, uint length);
    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string source, string destination, uint flags);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string path, StringBuilder name, int length);
}
