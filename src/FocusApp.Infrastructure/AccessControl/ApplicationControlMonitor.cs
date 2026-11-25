using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using FocusApp.Core;
using Microsoft.Win32.SafeHandles;

namespace FocusApp.Infrastructure.AccessControl;

public sealed record RunningProcessInfo(int ProcessId, string ExecutablePath, string UserSid)
{
    internal long CreationTime { get; init; }
}

public sealed record ApplicationBlockedEventArgs(BlockedAccessResult Result, RunningProcessInfo Process);

public sealed record ApplicationBlockFailureEventArgs(RunningProcessInfo Process, string ErrorMessage);

public interface IRunningProcessProvider
{
    event EventHandler<string>? ProcessReadFailed;

    IReadOnlyList<RunningProcessInfo> GetProcesses();
}

public interface IProcessTerminator
{
    Task TerminateAsync(RunningProcessInfo process, CancellationToken cancellationToken = default);
}

public interface IApplicationControlMonitor : IAsyncDisposable
{
    event EventHandler<ApplicationBlockedEventArgs>? ApplicationBlocked;

    event EventHandler<ApplicationBlockFailureEventArgs>? TerminationFailed;

    event EventHandler<string>? ExecutionFailed;

    bool IsRunning { get; }

    Task StartAsync(
        string userSid,
        IReadOnlyCollection<ApplicationAccessRule> rules,
        CancellationToken cancellationToken = default);

    void UpdateRules(IReadOnlyCollection<ApplicationAccessRule> rules);

    Task StopAsync(CancellationToken cancellationToken = default);
}

public sealed class ApplicationControlMonitor : IApplicationControlMonitor
{
    private readonly IRunningProcessProvider _processProvider;
    private readonly IProcessTerminator _terminator;
    private readonly AccessControlService _accessControl = new();
    private readonly TimeSpan _scanInterval;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private ApplicationAccessRule[] _rules = [];
    private string? _userSid;
    private CancellationTokenSource? _runCancellation;
    private Task? _runTask;

    public ApplicationControlMonitor(
        IRunningProcessProvider? processProvider = null,
        IProcessTerminator? terminator = null,
        TimeSpan? scanInterval = null)
    {
        _processProvider = processProvider ?? new WindowsRunningProcessProvider();
        _terminator = terminator ?? new WindowsProcessTerminator();
        _scanInterval = scanInterval ?? TimeSpan.FromMilliseconds(500);
        if (_scanInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(scanInterval));
        }

        _processProvider.ProcessReadFailed += ProcessProvider_ProcessReadFailed;
    }

    public event EventHandler<ApplicationBlockedEventArgs>? ApplicationBlocked;

    public event EventHandler<ApplicationBlockFailureEventArgs>? TerminationFailed;

    public event EventHandler<string>? ExecutionFailed;

    public bool IsRunning => _runTask is { IsCompleted: false };

    public async Task StartAsync(
        string userSid,
        IReadOnlyCollection<ApplicationAccessRule> rules,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(userSid))
        {
            throw new ArgumentException("Windows 用户 SID 不能为空。", nameof(userSid));
        }

        ArgumentNullException.ThrowIfNull(rules);
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            _userSid = userSid;
            UpdateRules(rules);
            if (IsRunning)
            {
                return;
            }

            _runCancellation = new CancellationTokenSource();
            _runTask = RunAsync(_runCancellation.Token);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public void UpdateRules(IReadOnlyCollection<ApplicationAccessRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        Volatile.Write(ref _rules, rules.ToArray());
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            var cancellation = _runCancellation;
            var task = _runTask;
            _runCancellation = null;
            _runTask = null;
            _userSid = null;
            cancellation?.Cancel();
            if (task is not null)
            {
                try
                {
                    await task;
                }
                catch (OperationCanceledException)
                {
                }
            }

            cancellation?.Dispose();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _processProvider.ProcessReadFailed -= ProcessProvider_ProcessReadFailed;
        _lifecycleGate.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_scanInterval);
        do
        {
            try
            {
                await ScanOnceAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                ExecutionFailed?.Invoke(this, $"应用屏蔽扫描失败：{exception.Message}");
            }
        }
        while (await timer.WaitForNextTickAsync(cancellationToken));
    }

    private async Task ScanOnceAsync(CancellationToken cancellationToken)
    {
        var userSid = _userSid;
        if (userSid is null)
        {
            return;
        }

        foreach (var process in _processProvider.GetProcesses()
                     .Where(process => string.Equals(process.UserSid, userSid, StringComparison.OrdinalIgnoreCase)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = _accessControl.EvaluateApplication(process.ExecutablePath, Volatile.Read(ref _rules));
            if (!result.IsBlocked)
            {
                continue;
            }

            try
            {
                await _terminator.TerminateAsync(process, cancellationToken);
                ApplicationBlocked?.Invoke(this, new ApplicationBlockedEventArgs(result, process));
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                TerminationFailed?.Invoke(this, new ApplicationBlockFailureEventArgs(process, exception.Message));
            }
        }
    }

    private void ProcessProvider_ProcessReadFailed(object? sender, string error)
        => ExecutionFailed?.Invoke(this, error);
}

public sealed class WindowsRunningProcessProvider : IRunningProcessProvider
{
    public event EventHandler<string>? ProcessReadFailed;

    public IReadOnlyList<RunningProcessInfo> GetProcesses()
    {
        var values = new List<RunningProcessInfo>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == 0 || process.Id == Environment.ProcessId)
                {
                    continue;
                }

                try
                {
                    using var handle = WindowsProcessAccess.Open(process.Id, WindowsProcessAccess.Query);
                    if (!handle.IsInvalid)
                    {
                        values.Add(WindowsProcessAccess.ReadIdentity(handle, process.Id));
                    }
                }
                catch (Win32Exception exception) when (exception.NativeErrorCode != 87)
                {
                    ProcessReadFailed?.Invoke(this, $"无法读取进程 {process.Id} 的完整路径或用户身份：{exception.Message}");
                }
                catch (Win32Exception exception) when (exception.NativeErrorCode == 87)
                {
                    // The process exited during enumeration.
                }
            }
        }

        return values;
    }

}

public sealed class WindowsProcessTerminator : IProcessTerminator
{
    public async Task TerminateAsync(RunningProcessInfo processInfo, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var root = WindowsProcessAccess.Open(processInfo.ProcessId, WindowsProcessAccess.Query | WindowsProcessAccess.Synchronize);
        if (root.IsInvalid)
        {
            throw new Win32Exception();
        }

        var current = WindowsProcessAccess.ReadIdentity(root, processInfo.ProcessId);
        if (current.CreationTime != processInfo.CreationTime || !IsSameUser(current, processInfo) ||
            !string.Equals(AccessControlService.NormalizeApplicationPath(current.ExecutablePath),
                AccessControlService.NormalizeApplicationPath(processInfo.ExecutablePath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("进程已退出或 PID 已被其他程序复用。");
        }

        if (IsFocusApp(current))
        {
            throw new UnauthorizedAccessException("FocusApp 不会终止自身组件。");
        }

        var descendants = new List<(RunningProcessInfo Process, SafeProcessHandle IdentityHandle)>();
        try
        {
            var beforeSnapshot = DateTime.UtcNow.ToFileTimeUtc();
            var children = WindowsProcessAccess.SnapshotChildren();
            var parents = new Queue<RunningProcessInfo>();
            var visited = new HashSet<int> { current.ProcessId, Environment.ProcessId };
            parents.Enqueue(current);
            while (parents.TryDequeue(out var parent))
            {
                foreach (var id in children[parent.ProcessId])
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!visited.Add(id)) continue;
                    var child = WindowsProcessAccess.Open(id, WindowsProcessAccess.Query);
                    var keep = false;
                    try
                    {
                        if (child.IsInvalid) continue;
                        var identity = WindowsProcessAccess.ReadIdentity(child, id);
                        if (identity.CreationTime < parent.CreationTime || identity.CreationTime > beforeSnapshot ||
                            !IsSameUser(identity, current) || IsFocusApp(identity)) continue;
                        descendants.Add((identity, child));
                        keep = true;
                        parents.Enqueue(identity);
                    }
                    catch (Win32Exception)
                    {
                        // A disappearing or uninspectable descendant has no verified identity.
                    }
                    finally
                    {
                        if (!keep) child.Dispose();
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            WindowsProcessAccess.Terminate(current);
            Win32Exception? descendantFailure = null;
            foreach (var (child, _) in descendants)
            {
                try { WindowsProcessAccess.Terminate(child); }
                catch (Win32Exception exception) { descendantFailure ??= exception; }
            }

            while (WindowsProcessAccess.IsRunning(root))
            {
                await Task.Delay(50, cancellationToken);
            }
            if (descendantFailure is not null) throw descendantFailure;
        }
        finally
        {
            foreach (var (_, handle) in descendants) handle.Dispose();
        }
    }

    private static bool IsSameUser(RunningProcessInfo first, RunningProcessInfo second) =>
        string.Equals(first.UserSid, second.UserSid, StringComparison.OrdinalIgnoreCase);

    private static bool IsFocusApp(RunningProcessInfo process) =>
        process.ProcessId == Environment.ProcessId ||
        Path.GetFileNameWithoutExtension(process.ExecutablePath).StartsWith("FocusApp.", StringComparison.OrdinalIgnoreCase);
}

internal static class WindowsProcessAccess
{
    internal const uint Query = 0x1000;
    internal const uint Synchronize = 0x100000;
    private const uint TerminateAccess = 0x0001;
    private const uint TokenQuery = 0x0008;
    private const uint ProcessSnapshot = 0x00000002;

    internal static SafeProcessHandle Open(int id, uint access) => OpenProcess(access, false, id);

    internal static RunningProcessInfo ReadIdentity(SafeProcessHandle process, int id)
    {
        if (!GetProcessTimes(process, out var created, out _, out _, out _)) throw new Win32Exception();
        if (!OpenProcessToken(process, TokenQuery, out var token)) throw new Win32Exception();
        using (token)
        using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
        {
            var sid = identity.User?.Value ?? throw new Win32Exception(1332);
            var path = new StringBuilder(1024);
            var size = path.Capacity;
            if (!QueryFullProcessImageName(process, 0, path, ref size))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != 122) throw new Win32Exception(error);
                path.EnsureCapacity(32768);
                size = path.Capacity;
                if (!QueryFullProcessImageName(process, 0, path, ref size)) throw new Win32Exception();
            }
            return new RunningProcessInfo(id, path.ToString(), sid) { CreationTime = created };
        }
    }

    internal static ILookup<int, int> SnapshotChildren()
    {
        using var snapshot = CreateToolhelp32Snapshot(ProcessSnapshot, 0);
        if (snapshot.IsInvalid) throw new Win32Exception();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        var entries = new List<(int Parent, int Child)>();
        if (!Process32First(snapshot, ref entry)) throw new Win32Exception();
        do { entries.Add((entry.ParentProcessId, entry.ProcessId)); }
        while (Process32Next(snapshot, ref entry));
        var error = Marshal.GetLastWin32Error();
        if (error != 18) throw new Win32Exception(error);
        return entries.ToLookup(entry => entry.Parent, entry => entry.Child);
    }

    internal static void Terminate(RunningProcessInfo expected)
    {
        // The caller retains the original identity handle. The action handle is
        // still checked before use, including the token and process start time.
        using var process = Open(expected.ProcessId, Query | Synchronize | TerminateAccess);
        if (process.IsInvalid) throw new Win32Exception();
        if (!IsRunning(process)) return;
        if (ReadIdentity(process, expected.ProcessId) != expected) throw new UnauthorizedAccessException("进程身份已变化。");
        if (!TerminateProcess(process, 1))
        {
            var error = Marshal.GetLastWin32Error();
            if (IsRunning(process)) throw new Win32Exception(error);
        }
    }

    internal static bool IsRunning(SafeProcessHandle process) => WaitForSingleObject(process, 0) switch
    {
        0 => false,
        258 => true,
        _ => throw new Win32Exception()
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public int ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint ThreadCount;
        public int ParentProcessId;
        public int BasePriority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Executable;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, int flags, StringBuilder path, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32First(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32Next(SafeFileHandle snapshot, ref ProcessEntry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
}
