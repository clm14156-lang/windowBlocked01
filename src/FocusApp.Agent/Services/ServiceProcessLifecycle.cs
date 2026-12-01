using System.ComponentModel;
using System.Diagnostics;
using System.ServiceProcess;

namespace FocusApp.Agent.Services;

internal static class ServiceProcessLifecycle
{
    private const string ServiceName = "FocusAppService";

    internal static void EnsureStarted()
    {
        using var service = new ServiceController(ServiceName);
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

        using var service = new ServiceController(ServiceName);
        if (await WaitForRegisteredServiceStopAsync(service, token)) return;

        // The development launcher can run the service as a console process without registering it.
        TrayExitDiagnostics.Record("wait-console-process", $"servicePid={processId}");
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return; }
        using (process) await process.WaitForExitAsync(token);
    }

    // Exit recovery is deliberately separate from startup's synchronous waits.
    // Never change the service configuration, elevate, or launch an unregistered dev service.
    internal static async Task RecoverForExitAsync(CancellationToken token, string serviceName = ServiceName)
    {
        using var service = new ServiceController(serviceName);
        var startRequested = false;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            service.Refresh();
            var status = service.Status;
            if (status == ServiceControllerStatus.Running) return;
            if (status == ServiceControllerStatus.Stopped && !startRequested)
            {
                startRequested = true;
                await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    using var starter = new ServiceController(serviceName);
                    starter.Start();
                }, token).WaitAsync(token).ConfigureAwait(false);
            }
            await Task.Delay(200, token).ConfigureAwait(false);
        }
    }

    private static async Task<bool> WaitForRegisteredServiceStopAsync(ServiceController service, CancellationToken token)
    {
        var registered = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                service.Refresh();
                var status = service.Status;
                if (!registered) TrayExitDiagnostics.Record("wait-scm-status", $"service={service.ServiceName} status={status}");
                registered = true;
                if (status == ServiceControllerStatus.Stopped) return true;
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException error) when (error.InnerException is Win32Exception { NativeErrorCode: 1060 })
        {
            // SCM cannot finish removing a registered service while it is still running.
            return registered;
        }
    }
}
