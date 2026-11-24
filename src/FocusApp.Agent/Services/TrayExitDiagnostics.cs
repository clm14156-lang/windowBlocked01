using System.Diagnostics;
using System.IO;
using System.Security;

namespace FocusApp.Agent.Services;

internal static class TrayExitDiagnostics
{
    private const long MaxLogBytes = 256 * 1024;

    internal static void Record(string phase, string? detail = null, Exception? error = null)
    {
        var entry = $"{DateTimeOffset.Now:O} agentPid={Environment.ProcessId} phase={phase} {detail}";
        if (error is not null) entry += Environment.NewLine + error;
        Trace.WriteLine(entry);

        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusApp", "Logs");
            Directory.CreateDirectory(directory);
            var log = new FileInfo(Path.Combine(directory, "tray-exit.log"));
            if (log.Exists && log.Length >= MaxLogBytes)
                File.Move(log.FullName, Path.Combine(directory, "tray-exit.previous.log"), overwrite: true);
            File.AppendAllText(log.FullName, entry + Environment.NewLine);
        }
        catch (Exception loggingError) when (loggingError is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceWarning("Unable to write tray exit diagnostics: {0}", loggingError.Message);
        }
    }
}
