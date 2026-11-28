using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using FocusApp.Contracts;
using FocusApp.Contracts.Updates;
using Microsoft.Win32;

namespace FocusApp.Service;

// Never elevates or executes code from a per-user download directory. The installed,
// protected service bootstraps an independent copy before any installed files change.
internal static class SoftwareUpdateMaintenance
{
    internal const string Command = "--software-update";
    internal const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}_is1";
    private static string ServiceRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FocusApp Service");
    private static string TransactionsRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FocusApp.Updates", "transactions");

    internal static async Task<int> RunAsync(string[] args)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("更新维护需要管理员权限。");
            if (args is ["prepare", var source])
            {
                // Reserve before copying or checking free space. The synchronous
                // wait keeps acquisition/release on one thread (Windows mutexes
                // are thread-affine), while BootstrapAsync can still use async I/O.
                using var reservation = new Mutex(false, @"Global\FocusApp.Setup");
                var acquired = false;
                try { acquired = reservation.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
                if (!acquired) throw new UpdateInProgressException("另一个安装或更新正在进行，请等待完成。");
                try { BootstrapAsync(source).GetAwaiter().GetResult(); }
                finally { reservation.ReleaseMutex(); }
            }
            else if (args is ["apply", var transaction, var parent] && int.TryParse(parent, out var parentId))
            {
                try { using var process = Process.GetProcessById(parentId); await process.WaitForExitAsync(); }
                catch (ArgumentException) { }
                Apply(transaction, recovery: false);
            }
            else if (args is ["recover", var recoveryTransaction]) Apply(recoveryTransaction, recovery: true);
            else throw new ArgumentException("无效的更新维护参数。");
            return 0;
        }
        catch (UpdateInProgressException error)
        {
            // A duplicate must exit immediately. Keeping a second Service-named
            // process alive in a modal dialog would obstruct data maintenance.
            Console.Error.WriteLine(error.Message);
            return 62;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            _ = MessageBox(IntPtr.Zero, error.Message, "专注时光更新未完成", 0x10);
            return 60;
        }
    }

    private static async Task BootstrapAsync(string source)
    {
        if (!SamePath(AppContext.BaseDirectory, ServiceRoot)) throw new UnauthorizedAccessException("请使用已安装的受保护更新入口。");
        using var serviceParents = SafeDataMigrationFileSystem.PinAncestors(ServiceRoot);
        using var installedTree = SafeDataMigrationFileSystem.Capture(ServiceRoot, readFiles: true);
        AssertProtected(installedTree);
        var config = UpdateConfiguration.ReadEmbedded(); // Environment overrides are deliberately not accepted when elevated.
        var manifestBytes = await ReadAsync(source, "manifest.json", UpdateFormat.MaximumManifestBytes);
        var signature = await ReadAsync(source, "manifest.sig", 1024);
        var manifest = UpdateSecurity.Verify(manifestBytes, signature, config.PublicKeyPem);
        var clientRoot = ReadClientRoot();
        RejectDowngrade(manifest, clientRoot);
        var full = File.Exists(UpdatePaths.Resolve(source, "installer.exe"));
        if (!full && (UsesUserDeployment() || UpdateSecurity.ParseVersion(manifest.MinUpdaterVersion) > UpdateFormat.UpdaterVersion))
            throw new InvalidDataException("当前安装方式或更新器版本需要使用完整安装包。");
        if (!full) ValidatePayload(manifest);
        long clientBytes;
        using (var clientTree = SafeDataMigrationFileSystem.Capture(clientRoot))
        {
            AssertProtected(clientTree);
            clientBytes = clientTree.Items.Sum(item => item.Length);
        }
        var serviceBytes = installedTree.Items.Sum(item => item.Length);
        var targetBytes = full ? manifest.FullInstaller?.Size ?? throw new InvalidDataException("缺少完整安装包。")
            : manifest.Files.Sum(file => file.Size);
        // Reserve the independent helper, protected payload, and existing lifecycle backups
        // before closing a client or stopping a service. Inno checks its own space again.
        var requiredBytes = checked(serviceBytes * 2 + clientBytes + targetBytes + 32L * 1024 * 1024);
        if (new DriveInfo(Path.GetPathRoot(TransactionsRoot)!).AvailableFreeSpace < requiredBytes)
            throw new IOException($"系统盘空间不足，更新至少需要 {Math.Ceiling(requiredBytes / 1024d / 1024d)} MB 可用空间。");
        if (!full && new DriveInfo(Path.GetPathRoot(clientRoot)!).AvailableFreeSpace < manifest.Files.Where(file => file.Component == "client").Sum(file => file.Size))
            throw new IOException("客户端所在磁盘空间不足，无法安全应用更新。");

        var updateRoot = Path.GetDirectoryName(TransactionsRoot)!;
        using var dataParents = SafeDataMigrationFileSystem.PinAncestors(updateRoot);
        EnsurePrivateDirectory(updateRoot);
        EnsurePrivateDirectory(TransactionsRoot);
        using var transactionParents = SafeDataMigrationFileSystem.PinAncestors(Path.Combine(TransactionsRoot, "new"));
        foreach (var existing in Directory.GetDirectories(TransactionsRoot))
        {
            AssertUpdateTree(existing);
            var status = Path.Combine(existing, "status.json");
            using var state = File.Exists(status) ? JsonDocument.Parse(await File.ReadAllTextAsync(status)) : null;
            if (state is null || state.RootElement.GetProperty("state").GetString() is "preparing" or "staged" or "applying" or "recovering")
                throw new UpdateInProgressException("存在未完成的更新，请先使用该事务 helper 中的 --software-update recover 入口恢复：" + existing);
        }
        var transaction = Path.Combine(TransactionsRoot, Guid.NewGuid().ToString("N"));
        SafeDataMigrationFileSystem.CreatePrivateDirectory(transaction);
        WriteStatus(transaction, "preparing");
        try
        {
            var helper = Path.Combine(transaction, "helper");
            _ = SafeDataMigrationFileSystem.CopySnapshot(installedTree, helper);
            await WritePrivateAsync(Path.Combine(transaction, "manifest.json"), manifestBytes);
            await WritePrivateAsync(Path.Combine(transaction, "manifest.sig"), signature);
            if (full)
            {
                var installer = manifest.FullInstaller ?? throw new InvalidDataException("清单未提供完整安装包。");
                await CopyVerifiedAsync(UpdatePaths.Resolve(source, "installer.exe"), Path.Combine(transaction, "installer.exe"), installer.Size, installer.Sha256);
            }
            else
            {
                SafeDataMigrationFileSystem.CreatePrivateDirectory(Path.Combine(transaction, "payload"));
                foreach (var component in new[] { "client", "service" })
                    SafeDataMigrationFileSystem.CreatePrivateDirectory(Path.Combine(transaction, "payload", component));
                foreach (var file in manifest.Files)
                {
                    var relative = "payload/" + file.Component + "/" + file.Path;
                    var target = UpdatePaths.Resolve(transaction, relative);
                    CreatePrivateParents(Path.GetDirectoryName(target)!, transaction);
                    await CopyVerifiedAsync(UpdatePaths.Resolve(source, relative), target, file.Size, file.Sha256);
                }
                ValidateStagedInventory(transaction, manifest);
            }
            WriteStatus(transaction, "staged");
            // This coordinator never opens business databases. A distinct process
            // name keeps the unchanged data-maintenance guard checking only the
            // actual Service/Desktop/Agent processes that must have stopped.
            var updateHost = Path.Combine(helper, "FocusTime.UpdateHost.exe");
            File.Copy(Path.Combine(helper, "FocusApp.Service.exe"), updateHost);
            var start = new ProcessStartInfo(updateHost)
            { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = helper };
            start.ArgumentList.Add(Command);
            start.ArgumentList.Add("apply");
            start.ArgumentList.Add(transaction);
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            using var process = Process.Start(start) ?? throw new IOException("无法启动独立更新维护进程。");
        }
        catch (Exception error) { WriteStatus(transaction, "failed", error.Message); throw; }
    }

    // A Windows mutex is thread-affine. Keep the complete maintenance transaction
    // on this helper thread, including releasing it before starting Inno.
    private static void Apply(string transaction, bool recovery)
    {
        transaction = Path.GetFullPath(transaction);
        if (!SamePath(Path.GetDirectoryName(transaction)!, TransactionsRoot) ||
            !Guid.TryParseExact(Path.GetFileName(transaction), "N", out _) ||
            !SamePath(AppContext.BaseDirectory, Path.Combine(transaction, "helper")))
            throw new UnauthorizedAccessException("更新事务路径不可信。");
        using var parents = SafeDataMigrationFileSystem.PinAncestors(transaction);
        AssertUpdateTree(transaction);
        using var mutex = new Mutex(false, @"Global\FocusApp.Setup");
        var acquired = false;
        try { acquired = mutex.WaitOne(0); } catch (AbandonedMutexException) { acquired = true; }
        if (!acquired) throw new InvalidOperationException("另一个安装或更新正在进行。");
        try
        {
            var manifest = UpdateSecurity.Verify(ReadAsync(transaction, "manifest.json", UpdateFormat.MaximumManifestBytes).GetAwaiter().GetResult(),
                ReadAsync(transaction, "manifest.sig", 1024).GetAwaiter().GetResult(), UpdateConfiguration.ReadEmbedded().PublicKeyPem);
            var clientRoot = ReadClientRoot();
            using var clientParents = SafeDataMigrationFileSystem.PinAncestors(clientRoot);
            using var serviceParents = SafeDataMigrationFileSystem.PinAncestors(ServiceRoot);
            WriteStatus(transaction, recovery ? "recovering" : "applying");
            try
            {
                var full = File.Exists(Path.Combine(transaction, "installer.exe"));
                if (recovery && full) throw new InvalidOperationException("完整安装包中断后，请重新运行完整安装包进行修复。");
                if (!recovery)
                {
                    RejectDowngrade(manifest, clientRoot);
                    if (ClientProcessShutdown.RunAsync(clientRoot).GetAwaiter().GetResult() != 0)
                        throw new InvalidOperationException("客户端尚未退出。请结束专注并保存后重试。");
                }
                if (full)
                {
                    var installer = manifest.FullInstaller ?? throw new InvalidDataException("缺少安装包校验信息。");
                    if (!UpdateSecurity.MatchesAsync(Path.Combine(transaction, "installer.exe"), installer.Size, installer.Sha256).GetAwaiter().GetResult())
                        throw new InvalidDataException("安装包内容已改变。");
                    // Inno owns Global\FocusApp.Setup while running, so release our reservation first.
                    mutex.ReleaseMutex();
                    using var process = Process.Start(new ProcessStartInfo(Path.Combine(transaction, "installer.exe"))
                        { UseShellExecute = true, WorkingDirectory = transaction }) ?? throw new IOException("无法启动完整安装程序。");
                    process.WaitForExit();
                    if (process.ExitCode != 0) throw new IOException("完整安装程序未成功完成，错误代码：" + process.ExitCode);
                    WriteStatus(transaction, "completed");
                    return;
                }
                if (!recovery)
                {
                    ValidatePayload(manifest);
                    foreach (var file in manifest.Files)
                        if (!UpdateSecurity.MatchesAsync(UpdatePaths.Resolve(transaction, "payload/" + file.Component + "/" + file.Path), file.Size, file.Sha256).GetAwaiter().GetResult())
                            throw new InvalidDataException("暂存文件校验失败：" + file.Path);
                    ValidateStagedInventory(transaction, manifest);
                }
                var script = Path.Combine(AppContext.BaseDirectory, "Apply-FocusTimeUpdate.ps1");
                var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"))
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8, StandardErrorEncoding = System.Text.Encoding.UTF8 };
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                    "-TransactionDirectory", transaction, "-InstallDirectory", clientRoot, "-ReleaseVersion", manifest.Version }) start.ArgumentList.Add(arg);
                if (recovery) start.ArgumentList.Add("-RecoveryOnly");
                using var worker = Process.Start(start) ?? throw new IOException("无法运行安装维护流程。");
                var stdout = worker.StandardOutput.ReadToEndAsync();
                var stderr = worker.StandardError.ReadToEndAsync();
                worker.WaitForExit();
                File.WriteAllText(Path.Combine(transaction, "update.log"), stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
                if (worker.ExitCode != 0) throw new IOException("更新维护未完成，错误代码：" + worker.ExitCode + "。日志：" + Path.Combine(transaction, "update.log"));
                WriteStatus(transaction, recovery ? "recovered" : "completed");
            }
            catch (Exception error) { WriteStatus(transaction, "failed", error.Message); throw; }
        }
        finally { try { mutex.ReleaseMutex(); } catch (ApplicationException) { } }
    }

    internal static void ValidatePayload(UpdateManifest manifest)
    {
        foreach (var component in new[] { "client", "service" })
        {
            var paths = manifest.Files.Where(f => f.Component == component).Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var required = component == "client"
                ? new[] { "FocusApp.Desktop.exe", "FocusApp.Desktop.dll", "FocusApp.Desktop.deps.json", "FocusApp.Desktop.runtimeconfig.json",
                    "FocusApp.Agent.exe", "FocusApp.Agent.dll", "FocusApp.Agent.deps.json", "FocusApp.Agent.runtimeconfig.json",
                    "FocusTime.ReleaseVersion.txt", "FocusTime.InstallManifest.txt", "hostfxr.dll", "coreclr.dll" }
                : new[] { "FocusApp.Service.exe", "FocusApp.Service.dll", "FocusApp.Service.deps.json", "FocusApp.Service.runtimeconfig.json",
                    "FocusTime.InstallManifest.txt", "Install-FocusAppService.ps1", "InstallerLifecycle.ps1", "FocusAppInstallDirectory.ps1",
                    "Apply-FocusTimeUpdate.ps1", "Launch-FocusApp.ps1", "hostfxr.dll", "coreclr.dll" };
            if (required.Any(path => !paths.Contains(path))) throw new InvalidDataException("更新载荷不完整：" + component);
        }
    }

    internal static void ValidateStagedInventory(string transaction, UpdateManifest manifest)
    {
        foreach (var component in new[] { "client", "service" })
        {
            var expected = manifest.Files.Where(f => f.Component == component && f.Path != "FocusTime.InstallManifest.txt")
                .Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inventory = File.ReadAllLines(UpdatePaths.Resolve(transaction, "payload/" + component + "/FocusTime.InstallManifest.txt"))
                .Select(p => p.Replace('\\', '/')).ToArray();
            foreach (var path in inventory) UpdatePaths.Validate(path);
            if (inventory.Distinct(StringComparer.OrdinalIgnoreCase).Count() != inventory.Length || !expected.SetEquals(inventory))
                throw new InvalidDataException("安装文件清单与签名更新清单不一致：" + component);
        }
        if (File.ReadAllText(UpdatePaths.Resolve(transaction, "payload/client/FocusTime.ReleaseVersion.txt")).Trim() != manifest.Version)
            throw new InvalidDataException("客户端版本标记与签名更新版本不一致。");
    }

    private static string ReadClientRoot()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var registration = machine.OpenSubKey(UninstallKey);
        var root = registration?.GetValue("Inno Setup: App Path") as string;
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) throw new InvalidOperationException("请先使用完整安装包安装具备更新能力的版本。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }
    private static bool UsesUserDeployment()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(@"SOFTWARE\FocusTime\Deployments\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}");
        return key?.GetValue("ClientLocation") is string { Length: > 0 };
    }
    private static void RejectDowngrade(UpdateManifest manifest, string clientRoot)
    {
        var current = File.ReadAllText(Path.Combine(clientRoot, "FocusTime.ReleaseVersion.txt")).Trim();
        if (UpdateSecurity.ParseVersion(manifest.Version) <= UpdateSecurity.ParseVersion(current)) throw new InvalidDataException("更新版本必须高于已安装版本。");
    }
    private static void AssertProtected(SafeDataMigrationFileSystem.Tree tree)
    {
        foreach (var item in tree.Items)
            AssertProtectedItem(item.Security, item.FullPath);
    }
    internal static void AssertProtectedItem(FileSystemSecurity security, string path)
    {
        var raw = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        if (raw.Owner?.Value is not ("S-1-5-18" or "S-1-5-32-544" or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464") ||
            InstalledPipeClientIdentityResolver.FindPathGrant(raw.DiscretionaryAcl, InstalledPipeClientIdentityResolver.PathScope.Payload) is not null)
            throw new UnauthorizedAccessException("更新维护目录权限不可信：" + path);
    }
    private static void AssertUpdateTree(string path)
    {
        using var tree = SafeDataMigrationFileSystem.Capture(path);
        var root = tree.Items.Single(item => item.RelativePath.Length == 0);
        ServiceDataDirectory.AssertPrivate(root.Security, path);
        if (!root.Security.AreAccessRulesProtected)
            throw new UnauthorizedAccessException("更新事务根目录必须禁用权限继承：" + path);
        // The reused installer lifecycle grants Users read access to its program
        // backups and journals. Require a private transaction root and reject
        // every untrusted write grant without changing business-data ACL rules.
        AssertProtected(tree);
    }
    private static void EnsurePrivateDirectory(string path)
    {
        if (!Directory.Exists(path)) SafeDataMigrationFileSystem.CreatePrivateDirectory(path);
        AssertUpdateTree(path);
    }
    private static void CreatePrivateParents(string path, string root)
    {
        if (Directory.Exists(path)) return;
        if (SamePath(path, root)) throw new IOException("更新事务目录丢失。");
        CreatePrivateParents(Path.GetDirectoryName(path)!, root);
        SafeDataMigrationFileSystem.CreatePrivateDirectory(path);
    }
    private static async Task CopyVerifiedAsync(string source, string target, long size, string sha256)
    {
        await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        await using (var output = SafeDataMigrationFileSystem.CreatePrivateFile(target))
        {
            if (input.Length != size) throw new InvalidDataException("更新文件大小不一致。");
            await input.CopyToAsync(output);
        }
        if (!await UpdateSecurity.MatchesAsync(target, size, sha256)) throw new InvalidDataException("受保护的更新文件校验失败。");
    }
    private static async Task WritePrivateAsync(string path, byte[] bytes)
    {
        await using var stream = SafeDataMigrationFileSystem.CreatePrivateFile(path);
        await stream.WriteAsync(bytes);
    }
    private static async Task<byte[]> ReadAsync(string root, string path, int limit)
    {
        await using var stream = File.OpenRead(UpdatePaths.Resolve(root, path));
        return await UpdateSecurity.ReadBoundedAsync(stream, limit, default);
    }
    private static void WriteStatus(string root, string state, string? error = null)
    {
        var temporary = Path.Combine(root, "status-" + Guid.NewGuid().ToString("N") + ".tmp");
        using (var stream = SafeDataMigrationFileSystem.CreatePrivateFile(temporary))
        {
            JsonSerializer.Serialize(stream, new { state, error, at = DateTimeOffset.UtcNow });
            stream.Flush(true);
        }
        File.Move(temporary, Path.Combine(root, "status.json"), true);
    }
    private static bool SamePath(string left, string right) => string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)), StringComparison.OrdinalIgnoreCase);
    private sealed class UpdateInProgressException(string message) : InvalidOperationException(message);

    [DllImport("user32.dll", EntryPoint = "MessageBoxW", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(IntPtr window, string text, string caption, uint type);
}
