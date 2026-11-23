using System.Diagnostics;
using System.IO;
using FocusApp.Contracts;

namespace FocusApp.Agent.Services;

internal static class ClientProcessShutdown
{
    internal static async Task<int> RunAsync()
    {
        using var self = Process.GetCurrentProcess();
        var processes = new List<Process>();
        try
        {
            foreach (var name in new[] { "FocusApp.Desktop", "FocusApp.Agent" })
            foreach (var process in Process.GetProcessesByName(name))
            {
                if (process.Id == self.Id) { process.Dispose(); continue; }
                try
                {
                    if (process.HasExited) { process.Dispose(); continue; }
                    var path = process.MainModule?.FileName;
                    if (path is null) throw new InvalidOperationException($"Cannot determine executable path for PID {process.Id}.");
                    if (!string.Equals(Path.GetDirectoryName(path)?.TrimEnd(Path.DirectorySeparatorChar),
                        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                    { process.Dispose(); continue; }
                    processes.Add(process);
                }
                catch { process.Dispose(); throw; }
            }

            var otherSessions = processes.Where(process => process.SessionId != self.SessionId).ToArray();
            if (otherSessions.Length > 0)
            {
                Console.WriteLine("Other Windows sessions are running this client: " +
                    string.Join(", ", otherSessions.Select(p => $"{p.ProcessName} PID={p.Id} Session={p.SessionId}")));
                return 2;
            }

            foreach (var process in processes)
            {
                if (process.HasExited) continue;
                var accepted = process.ProcessName == "FocusApp.Agent"
                    ? DesktopWindowCommands.TryRequestAgentExit(process.Id)
                    : DesktopWindowCommands.TryRequestExit(process.Id);
                if (!accepted && !process.HasExited)
                {
                    Console.WriteLine($"Exit refused or unavailable: {process.ProcessName} PID={process.Id} Session={process.SessionId}. Check forced focus and pending saves.");
                    return 3;
                }
            }
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await Task.WhenAll(processes.Select(p => p.WaitForExitAsync(timeout.Token)));
            return 0;
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            Console.WriteLine("Client shutdown did not complete: " + error.Message);
            return 4;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }
}
