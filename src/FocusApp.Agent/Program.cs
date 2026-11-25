using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using FocusApp.Infrastructure.AccessControl;
using FocusApp.Agent.Services;
using FocusApp.Contracts;
using System.Security.Principal;

namespace FocusApp.Agent;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--exit-for-uninstall", StringComparer.OrdinalIgnoreCase))
            return ClientProcessShutdown.RunAsync(AppContext.BaseDirectory).GetAwaiter().GetResult();
        var launchAfterSetup = args.Contains("--launch-after-setup", StringComparer.OrdinalIgnoreCase);
        var openDesktop = launchAfterSetup || args.Contains("--open", StringComparer.OrdinalIgnoreCase);
        if (launchAfterSetup)
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 1;
        }

        using var instance = new Mutex(true, DesktopWindowCommands.AgentMutexName, out var acquired);
        if (!acquired)
        {
            if (openDesktop) new DesktopProcessLauncher().OpenDesktop();
            return 0;
        }

        var hostArguments = args.Where(arg => !arg.Equals("--open", StringComparison.OrdinalIgnoreCase) &&
            !arg.Equals("--launch-after-setup", StringComparison.OrdinalIgnoreCase)).ToArray();
        var builder = Host.CreateApplicationBuilder(hostArguments);
        ServiceProcessLifecycle.EnsureStarted();
        builder.Services.AddSingleton<IUserProxyManager, UserProxyManager>();
        builder.Services.AddSingleton<StartupRegistrationService>();
        builder.Services.AddSingleton<DesktopProcessLauncher>();
        builder.Services.AddSingleton<IDesktopProcessLauncher>(services => services.GetRequiredService<DesktopProcessLauncher>());
        builder.Services.AddHostedService<AgentWorker>();

        using var host = builder.Build();
        host.StartAsync().GetAwaiter().GetResult();
        var application = new System.Windows.Application
        {
            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
        };
        var desktopLauncher = host.Services.GetRequiredService<DesktopProcessLauncher>();
        try
        {
            using var tray = new TrayApplication(desktopLauncher, application.Dispatcher);
            if (openDesktop) desktopLauncher.OpenDesktop();
            application.Run();
        }
        finally
        {
            host.StopAsync().GetAwaiter().GetResult();
            instance.ReleaseMutex();
        }
        return 0;
    }
}
