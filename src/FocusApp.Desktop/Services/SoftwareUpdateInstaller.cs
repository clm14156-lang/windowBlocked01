using System.Diagnostics;
using System.IO;
using FocusApp.Contracts.Updates;
using Microsoft.Win32;

namespace FocusApp.Desktop.Services;

public interface ISoftwareUpdateInstaller
{
    bool RequiresFullInstaller { get; }
    Task StartAsync(PreparedUpdate update);
}

public sealed class SoftwareUpdateInstaller : ISoftwareUpdateInstaller
{
    public bool RequiresFullInstaller
    {
        get
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var deployment = machine.OpenSubKey(@"SOFTWARE\FocusTime\Deployments\{9ED4ACF8-F19E-4DFD-863D-38E7CA3DEA62}");
            return deployment?.GetValue("ClientLocation") is string { Length: > 0 };
        }
    }

    public Task StartAsync(PreparedUpdate update)
    {
        var helper = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FocusApp Service", "FocusApp.Service.exe");
        var maintenance = Path.Combine(Path.GetDirectoryName(helper)!, "Apply-FocusTimeUpdate.ps1");
        if (!File.Exists(helper) || !File.Exists(maintenance))
            throw new InvalidOperationException("请先用完整安装包安装支持更新的版本，再使用应用内更新。");
        var start = new ProcessStartInfo(helper) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
        start.ArgumentList.Add("--software-update");
        start.ArgumentList.Add("prepare");
        start.ArgumentList.Add(update.Directory);
        using var process = Process.Start(start) ?? throw new IOException("无法启动更新维护程序。");
        return Task.CompletedTask;
    }
}
