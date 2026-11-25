using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FocusApp.Contracts;

internal static class InstalledServicePipe
{
    internal static void Verify(SafePipeHandle pipe, string serviceName)
    {
        const uint connectToScm = 0x0001;
        const uint queryServiceStatus = 0x0004;
        const uint serviceRunning = 0x0004;
        const int processInfo = 0;
        if (!GetNamedPipeServerProcessId(pipe, out var pipeProcessId) || pipeProcessId == 0)
            throw VerificationFailed();

        using var scm = OpenSCManager(null, null, connectToScm);
        if (scm.IsInvalid) throw VerificationFailed();
        using var service = OpenService(scm, serviceName, queryServiceStatus);
        if (service.IsInvalid || !QueryServiceStatusEx(service, processInfo, out var status,
                (uint)Marshal.SizeOf<ServiceStatusProcess>(), out _))
            throw VerificationFailed();
        if (status.CurrentState != serviceRunning || status.ProcessId != pipeProcessId)
            throw new UnauthorizedAccessException("命名管道未连接到正在运行的 FocusApp Windows 服务。");
    }

    private static IOException VerificationFailed() =>
        new("无法验证 FocusApp 命名管道服务端。", new Win32Exception());

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatusProcess
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode;
        public uint CheckPoint, WaitHint, ProcessId, ServiceFlags;
    }

    private sealed class SafeServiceHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        private SafeServiceHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseServiceHandle(handle);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeServiceHandle OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeServiceHandle OpenService(SafeServiceHandle scm, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatusEx(SafeServiceHandle service, int level, out ServiceStatusProcess status, uint size, out uint needed);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr service);
}
