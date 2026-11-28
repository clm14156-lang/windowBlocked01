using System.Diagnostics;
using System.IO;

namespace FocusApp.Contracts;

public static class ClientProcessShutdown
{
    public static async Task<int> RunAsync(string installDirectory)
    {
        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDirectory));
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
                    if (!string.Equals(Path.GetDirectoryName(path), directory, StringComparison.OrdinalIgnoreCase))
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

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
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
                // The tray also asks the desktop to exit. Wait for the desktop's
                // asynchronous save/close before requesting tray exit, otherwise
                // the duplicate request can be refused while the window is closing.
                await process.WaitForExitAsync(timeout.Token);
            }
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
