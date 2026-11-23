using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using FocusApp.Contracts;

namespace FocusApp.Desktop.Services;

internal static class TrayAgentLauncher
{
    public static bool EnsureRunning()
    {
        try
        {
            if (Mutex.TryOpenExisting(DesktopWindowCommands.AgentMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }

            var path = Path.Combine(AppContext.BaseDirectory, "FocusApp.Agent.exe");
            if (!File.Exists(path)) path = FindDevelopmentAgent() ?? path;
            using var agent = Process.Start(new ProcessStartInfo(path)
            {
                WorkingDirectory = Path.GetDirectoryName(path)!,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            return agent is not null;
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or UnauthorizedAccessException)
        {
            DesktopDiagnostics.RecordException("Tray.StartAgent", error);
            return false;
        }
    }

    private static string? FindDevelopmentAgent()
    {
        var framework = new DirectoryInfo(AppContext.BaseDirectory);
        if (framework.Name.StartsWith("win-", StringComparison.OrdinalIgnoreCase)) framework = framework.Parent!;
        var configuration = framework.Parent;
        var project = configuration?.Parent?.Parent;
        if (configuration?.Parent?.Name != "bin" || project?.Name != "FocusApp.Desktop" || project.Parent is null) return null;

        return Path.Combine(project.Parent.FullName, "FocusApp.Agent", "bin", configuration.Name,
            framework.Name, "FocusApp.Agent.exe");
    }
}
