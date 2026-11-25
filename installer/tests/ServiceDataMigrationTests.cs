using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using FocusApp.Service;
using Microsoft.Data.Sqlite;
using Xunit;
using static FocusApp.Service.SafeDataMigrationFileSystem;

namespace FocusApp.Tests.Service;

// Linked by FocusApp.Tests. Isolated fixture paths only: no SCM or live VSS changes.
public sealed class ServiceDataMigrationTests
{
    [Theory]
    [InlineData("O:SYG:SYD:AI(A;;0x12019f;;;WD)(A;OICIIO;GA;;;CO)(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;CI;0x116;;;BU)(A;OICI;0x1200a9;;;BU)")]
    [InlineData("O:SYG:SYD:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;CI;GW;;;BU)(A;OICIIO;GA;;;CO)")]
    [InlineData("O:SYG:SYD:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICIIO;GA;;;BU)")]
    public void SharedParentAllowsCreationAndAttributesWithoutRelaxingPrivatePolicy(string sddl)
    {
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(sddl);
        var before = security.GetSecurityDescriptorBinaryForm();
        ServiceDataDirectory.AssertAncestor(security, "ProgramData fixture", false);
        Assert.Throws<UnauthorizedAccessException>(() => ServiceDataDirectory.AssertPrivate(security, "private fixture"));
        Assert.Equal(before, security.GetSecurityDescriptorBinaryForm());
    }

    [Theory]
    [InlineData("WD", "0x40000", "")]
    [InlineData("BU", "0x80000", "")]
    [InlineData("BU", "0x40", "")]
    [InlineData("BU", "0x10000", "")]
    [InlineData("BU", "GA", "")]
    [InlineData("BU", "0x40", "OICIID")]
    public void SharedParentStillRejectsNamespaceAndAclControl(string sid, string rights, string flags)
    {
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm($"O:SYG:SYD:(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;{flags};{rights};;;{sid})");
        Assert.Throws<UnauthorizedAccessException>(() => ServiceDataDirectory.AssertAncestor(security, "fixture", false));
    }

    [Fact]
    public void ProductionPreflightChecksActualProgramDataWithoutChangingDataOrAcl()
    {
        var application = ServiceDataDirectory.ApplicationPath;
        var parent = Directory.GetParent(application)!;
        var acl = parent.GetAccessControl().GetSecurityDescriptorBinaryForm();
        var existed = Directory.Exists(application);
        var maintenanceExisted = Directory.Exists(ServiceDataMigration.MaintenanceRoot(application));
        // Exercise Run -> PinAncestors -> Preflight, not the internal Prepare seam.
        Assert.Equal(0, ServiceDataMigration.Run("Preflight"));
        Assert.Equal(acl, parent.GetAccessControl().GetSecurityDescriptorBinaryForm());
        Assert.Equal(existed, Directory.Exists(application));
        Assert.Equal(maintenanceExisted, Directory.Exists(ServiceDataMigration.MaintenanceRoot(application)));
    }

    [Fact]
    public void PreflightDoesNotCreateMissingDataOrRepairLegacyPermissions()
    {
        using var fixture = new Fixture();
        ServiceDataMigration.Preflight(fixture.Application);
        Assert.False(Directory.Exists(fixture.Application));
        Assert.False(Directory.Exists(fixture.Maintenance));
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        var before = new DirectoryInfo(fixture.Application).GetAccessControl().GetSecurityDescriptorBinaryForm();
        ServiceDataMigration.Preflight(fixture.Application);
        Assert.Equal(before, new DirectoryInfo(fixture.Application).GetAccessControl().GetSecurityDescriptorBinaryForm());
        Assert.False(Directory.Exists(fixture.Maintenance));
    }

    [Fact]
    public void PrivateCreationAndPublicationNeverReplaceExistingObjects()
    {
        using var fixture = new Fixture();
        var existing = Path.Combine(fixture.Root, "existing");
        CreatePrivateDirectory(existing);
        Assert.Throws<IOException>(() => CreatePrivateDirectory(existing));
        var file = Path.Combine(existing, "keep.txt");
        File.WriteAllText(file, "retained");
        Assert.Throws<IOException>(() => CreatePrivateFile(file));
        var source = Path.Combine(fixture.Root, "source");
        CreatePrivateDirectory(source);
        using var handle = Open(source, true, rename: true);
        Assert.Throws<IOException>(() => Rename(handle, existing));
        Assert.Equal("retained", File.ReadAllText(file));
    }

    [Fact]
    public void FreshInstallRequiresExplicitActivationAndIsRepeatable()
    {
        using var fixture = new Fixture();
        fixture.Prepare();
        Assert.Throws<IOException>(() => ServiceDataMigration.AssertStartupAllowed(fixture.Application));
        Assert.True(Directory.Exists(Path.Combine(fixture.Application, "Data")));
        ServiceDataMigration.Activate(fixture.Application);
        ServiceDataMigration.AssertStartupAllowed(fixture.Application);
        ServiceDataDirectory.AssertPrivateTree(fixture.Application);
        var identity = GetIdentity(fixture.Application, true);
        fixture.Prepare();
        ServiceDataMigration.Activate(fixture.Application);
        Assert.Equal(identity, GetIdentity(fixture.Application, true));
    }

    [Fact]
    public void UserOwnedLegacyTreeKeepsAllDatabasesBackupsAndOriginalBytes()
    {
        using var fixture = new Fixture();
        foreach (var path in new[] { "Data/user/focusapp.db", "Data/user/accounts/guest.db",
            "Data/user/accounts/api/00000000000000000000000000000001.db", "Data/user/Backups/history.db" })
            fixture.Database(path);
        File.WriteAllText(Path.Combine(fixture.Application, "Data", "retained.bin"), "opaque user data");
        fixture.MakeLegacy();
        var original = GetIdentity(fixture.Application, true);
        var before = fixture.Bytes();
        fixture.Snapshot();
        fixture.Prepare();
        var state = ServiceDataMigration.Load(fixture.Application)!;
        Assert.Equal(4, state.Databases.Count);
        Assert.All(state.Databases, item => Assert.Equal(1, item.Rows["tasks"]));
        Assert.NotEqual(original, GetIdentity(fixture.Application, true));
        var retained = Path.Combine(fixture.Maintenance, state.Transaction, "original");
        Assert.Equal(original, GetIdentity(retained, true));
        foreach (var file in before)
        {
            Assert.Equal(file.Value, File.ReadAllBytes(Path.Combine(retained, file.Key)));
            Assert.Equal(file.Value, File.ReadAllBytes(Path.Combine(fixture.Application, file.Key)));
        }
        ServiceDataDirectory.AssertPrivateTree(fixture.Application);
        ServiceDataMigration.Activate(fixture.Application);
        ServiceDataMigration.AssertStartupAllowed(fixture.Application);
    }

    [Theory]
    [InlineData(ServiceDataMigration.Verified)]
    [InlineData(ServiceDataMigration.OriginalRetained)]
    [InlineData(ServiceDataMigration.Published)]
    public void InterruptedPublicationRecoversWithoutAnEmptyDataFallback(string phase)
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        fixture.Snapshot();
        Assert.Throws<Interrupted>(() => fixture.Prepare(at => { if (at == phase) throw new Interrupted(); }));
        Assert.Throws<IOException>(() => ServiceDataMigration.AssertStartupAllowed(fixture.Application));
        if (phase == ServiceDataMigration.OriginalRetained) Assert.False(Directory.Exists(fixture.Application));
        fixture.Prepare();
        ServiceDataMigration.Activate(fixture.Application);
        Assert.Equal(1, CountTasks(Path.Combine(fixture.Application, "Data/user/focusapp.db")));
        var state = ServiceDataMigration.Load(fixture.Application)!;
        Assert.True(File.Exists(Path.Combine(fixture.Maintenance, state.Transaction, "original", "Data/user/focusapp.db")));
    }

    [Fact]
    public void ActivationMakesCurrentWritesAuthoritativeAcrossReinstallation()
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        fixture.Snapshot();
        fixture.Prepare();
        ServiceDataMigration.Activate(fixture.Application);
        var first = ServiceDataMigration.Load(fixture.Application)!;
        var path = Path.Combine(fixture.Application, "Data/user/focusapp.db");
        using (var connection = Connect(path))
        {
            using var command = connection.CreateCommand();
            command.CommandText = "INSERT INTO tasks VALUES(2, 'after activation');";
            command.ExecuteNonQuery();
        }
        fixture.Prepare();
        ServiceDataMigration.Activate(fixture.Application);
        Assert.Equal(2, CountTasks(path));
        Assert.Equal(1, CountTasks(Path.Combine(fixture.Maintenance, first.Transaction, "original", "Data/user/focusapp.db")));
    }

    [Fact]
    public void WalOnlyCommittedRowsSurviveValidationAndPublication()
    {
        using var fixture = new Fixture();
        var database = fixture.Database("Data/user/focusapp.db");
        using (var connection = Connect(database))
        {
            var persist = 1;
            Assert.Equal(0, FileControl(connection.Handle!, "main", 10, ref persist)); // SQLITE_FCNTL_PERSIST_WAL
            Assert.Equal(0, DbConfig(connection.Handle!, 1006, 1, out _)); // SQLITE_DBCONFIG_NO_CKPT_ON_CLOSE
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0; INSERT INTO tasks VALUES(2, 'only in WAL');";
            command.ExecuteNonQuery();
        }
        Assert.True(File.Exists(database + "-wal"));
        var onlyMain = Path.Combine(fixture.Root, "main-only.db");
        File.Copy(database, onlyMain);
        Assert.Equal(1, CountTasks(onlyMain));
        fixture.MakeLegacy();
        fixture.Snapshot();
        var before = fixture.Bytes();
        fixture.Prepare();
        var state = ServiceDataMigration.Load(fixture.Application)!;
        Assert.Equal(2, Assert.Single(state.Databases).Rows["tasks"]);
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var relative = "Data/user/focusapp.db" + suffix;
            if (before.TryGetValue(relative.Replace('/', Path.DirectorySeparatorChar), out var bytes))
                Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(fixture.Application, relative)));
        }
        ServiceDataMigration.Activate(fixture.Application);
        Assert.Equal(2, CountTasks(Path.Combine(fixture.Application, "Data/user/focusapp.db")));
    }

    [Fact]
    public void CorruptHistoricalBackupStopsBeforeRenamingOriginal()
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        Directory.CreateDirectory(Path.Combine(fixture.Application, "Data/user/Backups"));
        File.WriteAllText(Path.Combine(fixture.Application, "Data/user/Backups/corrupt.db"), "not SQLite");
        fixture.MakeLegacy();
        fixture.Snapshot();
        var identity = GetIdentity(fixture.Application, true);
        var bytes = fixture.Bytes();
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal(identity, GetIdentity(fixture.Application, true));
        foreach (var item in bytes) Assert.Equal(item.Value, File.ReadAllBytes(Path.Combine(fixture.Application, item.Key)));
        Assert.Equal(ServiceDataMigration.Copying, ServiceDataMigration.Load(fixture.Application)!.Phase);
    }

    [Fact]
    public void ForeignPublishedPathIsNeverOverwrittenOnRecovery()
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        fixture.Snapshot();
        Assert.Throws<Interrupted>(() => fixture.Prepare(at => { if (at == ServiceDataMigration.OriginalRetained) throw new Interrupted(); }));
        Directory.CreateDirectory(fixture.Application);
        var foreign = Path.Combine(fixture.Application, "foreign.txt");
        File.WriteAllText(foreign, "do not overwrite");
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal("do not overwrite", File.ReadAllText(foreign));
        Assert.Throws<IOException>(() => ServiceDataMigration.AssertStartupAllowed(fixture.Application));
    }

    [Fact]
    public void OpenSourceConnectionBlocksMigrationBeforeSnapshotCreation()
    {
        using var fixture = new Fixture();
        var path = fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        using var connection = Connect(path);
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal(0, fixture.SnapshotsRequested);
        Assert.True(File.Exists(path));
    }

    [Fact]
    public void SourceMutationAfterVerificationDoesNotReplaceOriginal()
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        fixture.Snapshot();
        var identity = GetIdentity(fixture.Application, true);
        Assert.ThrowsAny<IOException>(() => fixture.Prepare(at =>
        {
            if (at == ServiceDataMigration.Verified) File.WriteAllText(Path.Combine(fixture.Application, "new.txt"), "new source data");
        }));
        Assert.Equal(identity, GetIdentity(fixture.Application, true));
        Assert.Equal("new source data", File.ReadAllText(Path.Combine(fixture.Application, "new.txt")));
        Assert.Equal(ServiceDataMigration.Copying, ServiceDataMigration.Load(fixture.Application)!.Phase);
        fixture.Snapshot();
        fixture.Prepare();
        ServiceDataMigration.Activate(fixture.Application);
        Assert.Equal("new source data", File.ReadAllText(Path.Combine(fixture.Application, "new.txt")));
    }

    [Fact]
    public void HandleRenamePreservesIdentityAndExactTargetName()
    {
        using var fixture = new Fixture();
        for (var index = 0; index < 20; index++)
        {
            var source = Path.Combine(fixture.Root, "source-" + index);
            var target = Path.Combine(fixture.Root, "target-" + index);
            CreatePrivateDirectory(source);
            var identity = GetIdentity(source, true);
            using (var handle = Open(source, true, rename: true)) Rename(handle, target);
            Assert.False(Directory.Exists(source));
            Assert.Equal(identity, GetIdentity(target, true));
        }
    }

    [Fact]
    public void HardLinksAndReparsePointsAreRejectedWithoutTouchingExternalObjects()
    {
        using var fixture = new Fixture();
        var source = fixture.Database("Data/user/focusapp.db");
        var linked = Path.Combine(fixture.Application, "Data/user/linked.db");
        Assert.True(CreateHardLink(linked, source, IntPtr.Zero));
        var before = File.ReadAllBytes(source);
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal(before, File.ReadAllBytes(source));
        File.Delete(linked);
        var outside = Directory.CreateDirectory(Path.Combine(fixture.Root, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "outside");
        Directory.CreateSymbolicLink(Path.Combine(fixture.Application, "Data/link"), outside);
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "keep.txt")));
    }

    [Fact]
    public void AdditionalDataStreamsAreRejectedRatherThanSilentlyDiscarded()
    {
        using var fixture = new Fixture();
        var path = fixture.Database("Data/user/focusapp.db");
        File.WriteAllText(path + ":retained", "named stream data");
        fixture.MakeLegacy();
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal("named stream data", File.ReadAllText(path + ":retained"));
    }

    [Fact]
    public void PrivateValidationRejectsUserOwnerAndUserWriteWithoutRepairingThem()
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        var before = new DirectoryInfo(fixture.Application).GetAccessControl().GetSecurityDescriptorBinaryForm();
        Assert.Throws<UnauthorizedAccessException>(() => ServiceDataDirectory.AssertPrivateTree(fixture.Application));
        Assert.Equal(before, new DirectoryInfo(fixture.Application).GetAccessControl().GetSecurityDescriptorBinaryForm());
    }

    [Theory]
    [InlineData("missing-system")]
    [InlineData("deny")]
    [InlineData("users-read")]
    public void PrivatePolicyRequiresBothTrustedAccountsAndRejectsBroadAccess(string kind)
    {
        var security = ServiceDataDirectory.CreateDirectorySecurity();
        if (kind == "missing-system") security.PurgeAccessRules(ServiceDataDirectory.SystemAccount);
        else if (kind == "deny") security.AddAccessRule(new FileSystemAccessRule(
            ServiceDataDirectory.SystemAccount, FileSystemRights.Read, AccessControlType.Deny));
        else security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        Assert.Throws<UnauthorizedAccessException>(() => ServiceDataDirectory.AssertPrivate(security, "fixture"));
    }

    [Fact]
    public void SnapshotFailureKeepsOriginalAndBlocksAnEmptyStartupFallback()
    {
        using var fixture = new Fixture();
        var database = fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        var bytes = File.ReadAllBytes(database);
        var identity = GetIdentity(fixture.Application, true);
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal(1, fixture.SnapshotsRequested);
        Assert.Equal(identity, GetIdentity(fixture.Application, true));
        Assert.Equal(bytes, File.ReadAllBytes(database));
        Assert.Throws<IOException>(() => ServiceDataMigration.AssertStartupAllowed(fixture.Application));
    }

    [Fact]
    public void MaintenanceLockRejectsConcurrentMutationWithoutReplacingTheJournal()
    {
        using var fixture = new Fixture();
        fixture.Prepare();
        var transaction = ServiceDataMigration.Load(fixture.Application)!.Transaction;
        using var locked = File.Open(Path.Combine(fixture.Maintenance, "maintenance.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Equal(transaction, ServiceDataMigration.Load(fixture.Application)!.Transaction);
    }

    [Fact]
    public void ReplacingAnActivatedTreeWithAnotherPrivateDirectoryIsRejected()
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        fixture.Snapshot();
        fixture.Prepare();
        ServiceDataMigration.Activate(fixture.Application);
        var retained = Path.Combine(fixture.Root, "retained-active");
        Directory.Move(fixture.Application, retained);
        CreatePrivateDirectory(fixture.Application);
        CreatePrivateDirectory(Path.Combine(fixture.Application, "Data"));
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Throws<IOException>(() => ServiceDataMigration.AssertStartupAllowed(fixture.Application));
        Assert.Equal(1, CountTasks(Path.Combine(retained, "Data/user/focusapp.db")));
    }

    [Fact]
    public void MissingRetainedOriginalPreventsCompletingAnOtherwiseValidPublication()
    {
        using var fixture = new Fixture();
        fixture.Database("Data/user/focusapp.db");
        fixture.MakeLegacy();
        fixture.Snapshot();
        Assert.Throws<Interrupted>(() => fixture.Prepare(at => { if (at == ServiceDataMigration.Published) throw new Interrupted(); }));
        var state = ServiceDataMigration.Load(fixture.Application)!;
        var original = Path.Combine(fixture.Maintenance, state.Transaction, "original");
        Directory.Move(original, Path.Combine(fixture.Root, "retained-original"));
        Assert.Throws<IOException>(() => fixture.Prepare());
        Assert.Throws<IOException>(() => ServiceDataMigration.Activate(fixture.Application));
        Assert.Equal(1, CountTasks(Path.Combine(fixture.Application, "Data/user/focusapp.db")));
    }

    private static SqliteConnection Connect(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static long CountTasks(string path)
    {
        using var connection = Connect(path);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT count(*) FROM tasks;";
        return Convert.ToInt64(command.ExecuteScalar());
    }

    private sealed class Interrupted : Exception;

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(Path.GetTempPath(), "FocusTime-DataMigrationTests", Guid.NewGuid().ToString("N"));
        internal string Application => Path.Combine(Root, "FocusApp");
        internal string Maintenance => ServiceDataMigration.MaintenanceRoot(Application);
        private string? snapshotPath;
        internal int SnapshotsRequested { get; private set; }

        internal Fixture() => Directory.CreateDirectory(Root);

        internal string Database(string relative)
        {
            var path = Path.Combine(Application, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var connection = Connect(path);
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE tasks(id INTEGER PRIMARY KEY, title TEXT); INSERT INTO tasks VALUES(1, 'retained task'); PRAGMA user_version=1;";
            command.ExecuteNonQuery();
            return path;
        }

        internal Dictionary<string, byte[]> Bytes() => Directory.EnumerateFiles(Application, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(Application, path), File.ReadAllBytes, StringComparer.OrdinalIgnoreCase);

        internal void MakeLegacy()
        {
            using var identity = WindowsIdentity.GetCurrent();
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var paths = Directory.EnumerateFileSystemEntries(Application, "*", SearchOption.AllDirectories).Prepend(Application)
                .OrderByDescending(path => path.Length).ToArray();
            foreach (var path in paths)
            {
                var directory = Directory.Exists(path);
                FileSystemSecurity security = directory ? new DirectorySecurity() : new FileSecurity();
                security.SetOwner(identity.User!);
                security.SetAccessRuleProtection(true, false);
                foreach (var sid in new[] { ServiceDataDirectory.Administrators, ServiceDataDirectory.SystemAccount, identity.User! })
                    security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
                security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.Write, AccessControlType.Allow));
                if (directory) new DirectoryInfo(path).SetAccessControl((DirectorySecurity)security);
                else new FileInfo(path).SetAccessControl((FileSecurity)security);
            }
        }

        internal void Snapshot()
        {
            snapshotPath = Path.Combine(Root, "snapshot-" + Guid.NewGuid().ToString("N"));
            using var source = Capture(Application, readFiles: true);
            _ = CopySnapshot(source, snapshotPath);
        }

        internal void Prepare(Action<string>? checkpoint = null) => ServiceDataMigration.Prepare(Application, _ =>
        {
            SnapshotsRequested++;
            if (snapshotPath is null) throw new IOException("No fixture snapshot expected/available.");
            return new Snapshot("fixture", "fixture", "fixture");
        }, checkpoint, (_, _) => snapshotPath!);

        public void Dispose()
        {
            var basePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "FocusTime-DataMigrationTests")) + Path.DirectorySeparatorChar;
            var resolved = Path.GetFullPath(Root);
            if (!resolved.StartsWith(basePath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Unexpected fixture cleanup path.");
            if (Directory.Exists(resolved)) Directory.Delete(resolved, recursive: true);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);
    [DllImport("e_sqlite3", EntryPoint = "sqlite3_file_control", CallingConvention = CallingConvention.Cdecl)]
    private static extern int FileControl(SQLitePCL.sqlite3 database, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int operation, ref int argument);
    [DllImport("e_sqlite3", EntryPoint = "sqlite3_db_config", CallingConvention = CallingConvention.Cdecl)]
    private static extern int DbConfig(SQLitePCL.sqlite3 database, int operation, int argument, out int result);
}
