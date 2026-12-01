using System.Diagnostics;
using System.IO;
using FocusApp.Contracts;

namespace FocusApp.Agent.Services;

internal interface IDesktopProcessLauncher
{
    bool IsRunning { get; }
    void StartDesktop();
}

internal sealed class DesktopProcessLauncher : IDesktopProcessLauncher
{
    private readonly int _sessionId;
    private readonly string _baseDirectory;
    private readonly object _launchGate = new();

    public DesktopProcessLauncher() : this(AppContext.BaseDirectory) { }

    internal DesktopProcessLauncher(string baseDirectory)
    {
        _baseDirectory = baseDirectory;
        using var current = Process.GetCurrentProcess();
        _sessionId = current.SessionId;
    }

    public bool IsRunning
    {
        get
        {
            using var desktop = FindRunningDesktop();
            return desktop is not null;
        }
    }

    public Process? FindRunningDesktop()
    {
        Process? match = null;
        foreach (var process in Process.GetProcessesByName("FocusApp.Desktop"))
        {
            try
            {
                if (match is null && process.SessionId == _sessionId && !process.HasExited &&
                    string.Equals(process.MainModule?.FileName, DesktopPath(), StringComparison.OrdinalIgnoreCase))
                {
                    match = process;
                    continue;
                }
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            process.Dispose();
        }
        return match;
    }

    public void StartDesktop()
    {
        lock (_launchGate)
        {
            if (DesktopWindowCommands.IsAgentExiting()) return;
            using var existing = FindRunningDesktop();
            if (existing is not null) return;

            var path = DesktopPath();
            if (!File.Exists(path)) throw new InvalidOperationException($"找不到桌面程序：{path}");

            using var started = Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(path)!
            });
        }
    }

    private string DesktopPath() => ResolveDesktopPath(_baseDirectory);

    internal static string ResolveDesktopPath(string baseDirectory)
    {
        var output = new DirectoryInfo(Path.GetFullPath(baseDirectory));
        var path = Path.Combine(output.FullName, "FocusApp.Desktop.exe");
        if (File.Exists(path)) return path;

        // Development outputs are bin/<configuration>/<TFM>[/<RID>]. Match the
        // running Agent's output, rather than falling back to an older framework.
        var framework = output.Name.StartsWith("net", StringComparison.OrdinalIgnoreCase) ? output : output.Parent;
        var configuration = framework?.Parent;
        var project = configuration?.Parent?.Parent;
        if (framework?.Name.StartsWith("net", StringComparison.OrdinalIgnoreCase) != true ||
            configuration?.Name is not ("Debug" or "Release") || configuration.Parent?.Name != "bin" ||
            project?.Name != "FocusApp.Agent" || project.Parent is null)
            return path;

        var desktopOutput = Path.Combine(project.Parent.FullName, "FocusApp.Desktop", "bin", configuration.Name, framework.Name);
        if (framework.FullName != output.FullName) desktopOutput = Path.Combine(desktopOutput, output.Name);
        return Path.Combine(desktopOutput, "FocusApp.Desktop.exe");
    }

    public void OpenDesktop()
    {
        if (DesktopWindowCommands.IsAgentExiting()) return;
        using var process = FindRunningDesktop();
        if (process is null) StartDesktop();
        else DesktopWindowCommands.Post(process.Id, DesktopWindowCommands.Activate);
    }
}
