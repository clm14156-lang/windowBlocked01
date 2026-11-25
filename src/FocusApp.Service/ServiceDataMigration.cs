using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using static FocusApp.Service.SafeDataMigrationFileSystem;

namespace FocusApp.Service;

internal static class ServiceDataMigration
{
    internal const string Command = "--service-data-maintenance";
    internal const string Copying = "Copying", Verified = "Verified", OriginalRetained = "OriginalRetained",
        Published = "Published", ActivationAuthorized = "ActivationAuthorized";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private sealed class SourceChangedException(string message) : IOException(message);

    internal sealed record SourceItem(string Path, bool Directory, Identity Id, long Length, string? Sha256);
    internal sealed record Journal
    {
        public int Format { get; init; } = 1;
        public required string Application { get; init; }
        public required string Transaction { get; init; }
        public required string Phase { get; set; }
        public bool Reuse { get; init; }
        public Identity? Original { get; init; }
        public Identity? Candidate { get; set; }
        public Snapshot? Snapshot { get; set; }
        public bool SnapshotReleased { get; set; }
        public List<SourceItem> Source { get; set; } = [];
        public List<ManifestEntry> Manifest { get; set; } = [];
        public List<SqliteDataMigrationValidator.DatabaseCheck> Databases { get; set; } = [];
    }

    internal static string MaintenanceRoot(string application) => Path.Combine(
        Path.GetDirectoryName(Path.GetFullPath(application))!, "FocusApp.Maintenance");

    internal static int Run(string action)
    {
        try
        {
            // Windows PowerShell 5.1 may launch us with a legacy console code
            // page. Both installer wrappers deliberately decode UTF-8 streams.
            Console.OutputEncoding = new UTF8Encoding(false);
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("数据维护需要已提升的管理员身份。");
            if (action is not ("Preflight" or "Prepare" or "Activate")) throw new ArgumentException("不支持的数据维护操作。");
            using var ancestors = PinAncestors(ServiceDataDirectory.ApplicationPath);
            if (action == "Preflight")
            {
                Preflight(ServiceDataDirectory.ApplicationPath);
                Console.WriteLine("FOCUSTIME_DATA_PREFLIGHT_READY");
                return 0;
            }
            AssertStopped();
            if (action == "Prepare")
            {
                using var backupPrivilege = new BackupPrivilege();
                Prepare(ServiceDataDirectory.ApplicationPath, CreateSnapshot, releaseSnapshot: ReleaseSnapshot);
            }
            else Activate(ServiceDataDirectory.ApplicationPath);
            Console.WriteLine("FOCUSTIME_DATA_READY");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"FOCUSTIME_DATA_MAINTENANCE: {action}: {error.Message}");
            return 1;
        }
    }

    // Read-only. This must run before the installer stops/reconfigures a service.
    // Legacy data may be user-owned: validate its object type, never repair its ACL.
    internal static void Preflight(string application)
    {
        if (Exists(application))
        {
            using var source = Open(application, true, writableParent: true);
        }
        var root = MaintenanceRoot(application);
        if (!Exists(root)) return;
        using var maintenance = Open(root, true, writableParent: true);
        ServiceDataDirectory.AssertPrivate(ReadSecurity(maintenance, true), root);
        _ = Load(application);
    }

    private static void AssertStopped()
    {
        using var service = new ServiceController("FocusAppService");
        try
        {
            if (service.Status != ServiceControllerStatus.Stopped || service.StartType != ServiceStartMode.Disabled)
                throw new IOException("数据维护前必须禁用并完全停止 FocusAppService。");
        }
        catch (InvalidOperationException error) when (error.InnerException is Win32Exception { NativeErrorCode: 1060 }) { }
        foreach (var name in new[] { "FocusApp.Service", "FocusApp.Desktop", "FocusApp.Agent" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                using (process)
                    if (process.Id != Environment.ProcessId)
                        throw new IOException($"数据维护期间仍有产品进程：{name} PID={process.Id}。请完成保存并退出后重试。");
            }
        }
    }

    internal static void AssertStartupAllowed(string application)
    {
        var root = MaintenanceRoot(application);
        if (!Exists(root)) return; // Already-private installations from before installer migration.
        using var rootHandle = Open(root, true, writableParent: true);
        ServiceDataDirectory.AssertPrivate(ReadSecurity(rootHandle, true), root);
        var journal = Load(application);
        if (journal is null) return;
        if (journal.Phase != ActivationAuthorized || journal.Candidate is null ||
            !Exists(application) || GetIdentity(application, true) != journal.Candidate)
            throw new IOException("服务数据迁移尚未完成；请重新运行安装程序恢复。服务不会创建空数据库覆盖迁移状态。");
    }

    // The test seam supplies an immutable fixture snapshot; production supplies VSS
    // and only accepts the fixed ProgramData product path through Run().
    internal static void Prepare(string application, Func<string, Snapshot> snapshotFactory,
        Action<string>? checkpoint = null, Func<Snapshot, string, string>? resolveSnapshot = null,
        Action<Snapshot>? releaseSnapshot = null)
    {
        application = Path.GetFullPath(application);
        var root = MaintenanceRoot(application);
        if (!Exists(root)) CreatePrivateDirectory(root);
        using var rootHandle = Open(root, true, writableParent: true);
        ServiceDataDirectory.AssertPrivate(ReadSecurity(rootHandle, true), root);
        using var maintenanceLock = AcquireLock(root);
        var previous = Load(application);
        if (previous is { Phase: Verified or OriginalRetained or Published })
        {
            try { Publish(application, previous, checkpoint); }
            catch (SourceChangedException)
            {
                previous.Phase = Copying;
                Save(previous);
                throw;
            }
            ReleaseOwnedSnapshot(previous, releaseSnapshot);
            return;
        }
        if (previous is { Phase: ActivationAuthorized } &&
            (!Exists(application) || previous.Candidate != GetIdentity(application, true)))
            throw new IOException("正式数据目录身份改变；拒绝使用旧副本覆盖可能已有的新数据。");
        if (previous is { Phase: Copying, Original: not null } &&
            (!Exists(application) || previous.Original != GetIdentity(application, true)))
            throw new IOException("未完成事务的原始目录身份不匹配；请保留维护目录并检查。");

        var transaction = Guid.NewGuid().ToString("N");
        var work = Path.Combine(root, transaction);
        CreatePrivateDirectory(work);
        var exists = Exists(application);
        var reuse = false;
        if (exists)
        {
            try { ServiceDataDirectory.AssertPrivateTree(application); reuse = Exists(Path.Combine(application, "Data")); }
            catch (UnauthorizedAccessException) { }
        }
        var state = new Journal
        {
            Application = application, Transaction = transaction, Phase = Copying, Reuse = reuse,
            Original = exists ? GetIdentity(application, true) : null
        };
        Save(state);
        checkpoint?.Invoke(Copying);
        var candidate = Path.Combine(work, "candidate");
        if (reuse)
        {
            using var tree = Capture(application, readFiles: true, exclusiveFiles: true);
            AssertCapacity(application, tree);
            state.Manifest = CopySnapshot(tree, candidate);
            state.Candidate = state.Original;
        }
        else if (exists)
        {
            // Acquire all live file handles before VSS, so existing product/native
            // SQLite handles cause a sharing error rather than a mixed-file copy.
            using var live = Capture(application, readFiles: true, exclusiveFiles: true);
            AssertCapacity(application, live);
            state.Snapshot = snapshotFactory(application);
            Save(state); // Retain the snapshot ID even if later copy/verification fails.
            var snapshotPath = resolveSnapshot is null ? state.Snapshot.Resolve(application) : resolveSnapshot(state.Snapshot, application);
            using var snapshot = Capture(snapshotPath, readFiles: true);
            if (snapshot.Items.Count != live.Items.Count) throw new IOException("快照与停机后的文件清单不匹配。");
            var liveEntries = live.Items.ToDictionary(item => item.RelativePath, StringComparer.OrdinalIgnoreCase);
            foreach (var item in snapshot.Items)
            {
                if (!liveEntries.TryGetValue(item.RelativePath, out var current) || item.Directory != current.Directory ||
                    (resolveSnapshot is null && item.Id.File != current.Id.File) ||
                    (!item.Directory && (item.Length != current.Length || Hash(item) != Hash(current))))
                    throw new IOException($"数据在快照期间发生变化：{item.RelativePath}");
                state.Source.Add(new(item.RelativePath, item.Directory, current.Id, item.Length, item.Directory ? null : Hash(item)));
            }
            state.Manifest = CopySnapshot(snapshot, candidate);
            state.Candidate = GetIdentity(candidate, true);
        }
        else
        {
            CreatePrivateDirectory(candidate);
            state.Manifest.Add(new("", true, 0, null));
            state.Candidate = GetIdentity(candidate, true);
        }
        if (!Exists(Path.Combine(candidate, "Data")))
        {
            CreatePrivateDirectory(Path.Combine(candidate, "Data"));
            state.Manifest.Add(new("Data", true, 0, null));
        }
        state.Databases = SqliteDataMigrationValidator.Validate(candidate, Path.Combine(work, "verification"));
        VerifyManifest(candidate, state.Manifest);
        state.Phase = Verified;
        Save(state);
        checkpoint?.Invoke(Verified);
        try { Publish(application, state, checkpoint); }
        catch (SourceChangedException)
        {
            state.Phase = Copying;
            Save(state);
            throw;
        }
        ReleaseOwnedSnapshot(state, releaseSnapshot);
    }

    private static IDisposable AcquireLock(string root)
    {
        var path = Path.Combine(root, "maintenance.lock");
        if (!Exists(path)) return CreatePrivateFile(path);
        var handle = Open(path, false, readData: true, exclusive: true);
        try { ServiceDataDirectory.AssertPrivate(ReadSecurity(handle, false), path); return handle; }
        catch { handle.Dispose(); throw; }
    }

    private static void ReleaseOwnedSnapshot(Journal state, Action<Snapshot>? release)
    {
        if (release is null || state.Snapshot is null || state.SnapshotReleased) return;
        try { release(state.Snapshot); state.SnapshotReleased = true; Save(state); }
        catch (Exception error) { Console.WriteLine($"FOCUSTIME_DATA_SNAPSHOT_RETAINED: {state.Snapshot.Id}: {error.Message}"); }
    }

    private static void AssertCapacity(string application, Tree source)
    {
        var bytes = source.Items.Where(item => !item.Directory).Aggregate(0L, (sum, item) => checked(sum + item.Length));
        var required = checked(bytes * 2 + 16 * 1024 * 1024); // candidate + verification; snapshot COW can require more
        if (new DriveInfo(Path.GetPathRoot(application)!).AvailableFreeSpace < required)
            throw new IOException($"数据迁移空间不足，至少需要 {required} 字节；原始数据已保留。");
    }

    private static void Publish(string application, Journal state, Action<string>? checkpoint)
    {
        var work = Path.Combine(MaintenanceRoot(application), state.Transaction);
        var candidate = Path.Combine(work, "candidate");
        var original = Path.Combine(work, "original");
        if (state.Candidate is null) throw new IOException("迁移记录缺少已验证目录身份。");
        if (state.Reuse)
        {
            if (!Exists(application) || GetIdentity(application, true) != state.Candidate)
                throw new IOException("已有可信数据目录身份改变。");
            VerifyManifest(application, state.Manifest);
        }
        else
        {
            if (Exists(application) && GetIdentity(application, true) == state.Candidate)
                VerifyManifest(application, state.Manifest);
            else
            {
                if (!Exists(candidate) || GetIdentity(candidate, true) != state.Candidate)
                    throw new IOException("已验证的候选目录丢失或被替换。");
                VerifyManifest(candidate, state.Manifest);
                if (state.Original is not null && !Exists(original))
                {
                    using var source = Capture(application, readFiles: true, exclusiveFiles: true, renameRoot: true);
                    if (source.Items[0].Id != state.Original) throw new IOException("原始数据目录身份改变。");
                    var expected = state.Source.ToDictionary(item => item.Path, StringComparer.OrdinalIgnoreCase);
                    if (source.Items.Count != expected.Count) throw new SourceChangedException("原始数据目录新增或丢失文件，请重新运行安装维护。");
                    foreach (var item in source.Items)
                        if (!expected.TryGetValue(item.RelativePath, out var before) || before.Id != item.Id || before.Directory != item.Directory ||
                            (!item.Directory && (before.Length != item.Length || before.Sha256 != Hash(item))))
                            throw new SourceChangedException($"原始数据已改变；拒绝覆盖或删除：{item.RelativePath}");
                    // Child handles are no longer needed after the immutable copy is
                    // sealed. Keep the exact source root pinned through its rename.
                    foreach (var item in source.Items.Skip(1)) item.Handle.Dispose();
                    Rename(source.Items[0].Handle, original);
                }
                if (state.Original is not null && (!Exists(original) || GetIdentity(original, true) != state.Original))
                    throw new IOException("保留原件的身份不匹配。");
                state.Phase = OriginalRetained;
                Save(state);
                checkpoint?.Invoke(OriginalRetained);
                if (Exists(application)) throw new IOException("正式数据路径已被占用；拒绝覆盖。");
                using var publishHandle = Open(candidate, true, rename: true);
                Rename(publishHandle, application);
            }
        }
        AssertRetainedOriginal(state);
        state.Phase = Published;
        Save(state);
        checkpoint?.Invoke(Published);
    }

    internal static void Activate(string application)
    {
        var root = MaintenanceRoot(application);
        using var rootHandle = Open(root, true, writableParent: true);
        ServiceDataDirectory.AssertPrivate(ReadSecurity(rootHandle, true), root);
        using var maintenanceLock = AcquireLock(root);
        var state = Load(application) ?? throw new IOException("缺少数据准备记录；请先完成安装维护。");
        if (state.Phase == ActivationAuthorized) { AssertStartupAllowed(application); return; }
        if (state.Phase != Published || state.Candidate != GetIdentity(application, true))
            throw new IOException("数据目录尚未验证并发布，不能启动服务。");
        VerifyManifest(application, state.Manifest);
        AssertRetainedOriginal(state);
        state.Phase = ActivationAuthorized;
        Save(state); // Durable BEFORE the installer enables service starts.
    }

    private static void AssertRetainedOriginal(Journal state)
    {
        if (state.Reuse || state.Original is null) return;
        var original = Path.Combine(MaintenanceRoot(state.Application), state.Transaction, "original");
        if (!Exists(original) || GetIdentity(original, true) != state.Original)
            throw new IOException("保留的原始数据丢失或身份改变；拒绝完成迁移。");
    }

    internal static Journal? Load(string application)
    {
        var file = Path.Combine(MaintenanceRoot(application), "current.json");
        if (!Exists(file)) return null;
        using var handle = Open(file, false, readData: true);
        ServiceDataDirectory.AssertPrivate(ReadSecurity(handle, false), file);
        var length = RandomAccess.GetLength(handle);
        if (length is <= 0 or > 64 * 1024 * 1024) throw new IOException("数据迁移日志大小无效。");
        var bytes = new byte[(int)length];
        var offset = 0;
        while (offset < bytes.Length)
        {
            var read = RandomAccess.Read(handle, bytes.AsSpan(offset), offset);
            if (read == 0) throw new IOException("数据迁移日志不完整。");
            offset += read;
        }
        var state = JsonSerializer.Deserialize<Journal>(bytes, Json) ?? throw new IOException("数据迁移日志无效。");
        if (state.Format != 1 || !string.Equals(Path.GetFullPath(application), state.Application, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(state.Transaction, "N", out _) ||
            state.Phase is not (Copying or Verified or OriginalRetained or Published or ActivationAuthorized))
            throw new IOException("数据迁移日志的身份或状态无效。");
        foreach (var entry in state.Manifest)
            if (entry.Path.Length != 0 && (Path.IsPathRooted(entry.Path) || entry.Path.Split('\\', '/').Any(part => part is "" or "." or ".." || part.Contains(':'))))
                throw new IOException("迁移清单包含无效路径。");
        return state;
    }

    private static void Save(Journal state)
    {
        var root = MaintenanceRoot(state.Application);
        // Keep transaction history even when a later retry replaces current.json;
        // in particular never lose the ID of an unreleased snapshot after failure.
        Write(Path.Combine(root, state.Transaction, "state.json"));
        Write(Path.Combine(root, "current.json"));

        void Write(string target)
        {
            var temporary = Path.Combine(Path.GetDirectoryName(target)!, "journal-" + Guid.NewGuid().ToString("N") + ".json");
            using (var output = CreatePrivateFile(temporary))
            {
                JsonSerializer.Serialize(output, state, Json);
                output.Flush(flushToDisk: true);
            }
            ReplaceJournal(temporary, target);
        }
    }
}
