using System.Diagnostics;
using System.ServiceProcess;
using System.ComponentModel;

namespace FocusApp.Agent.Services;

internal static class ServiceProcessLifecycle
{
    internal static void EnsureStarted()
    {
        using var service = new ServiceController("FocusAppService");
        try { service.Refresh(); if (service.Status == ServiceControllerStatus.Running) return; }
        catch (InvalidOperationException error) when (error.InnerException is Win32Exception { NativeErrorCode: 1060 }) { return; }
        if (service.Status == ServiceControllerStatus.StopPending)
            service.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        if (service.Status == ServiceControllerStatus.Stopped) service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
    }

    internal static async Task WaitForExitAsync(int processId, CancellationToken token)
    {
        if (processId <= 0 || processId == Environment.ProcessId)
            throw new InvalidOperationException("后台服务返回了无效的进程身份。");
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return; }
        using (process) await process.WaitForExitAsync(token);
    }
}
