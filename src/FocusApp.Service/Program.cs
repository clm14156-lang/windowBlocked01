using FocusApp.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using FocusApp.Infrastructure.Persistence;

namespace FocusApp.Service;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var installed = WindowsServiceHelpers.IsWindowsService();
        if (!installed && args is ["--software-update-trust", var configuration])
        {
            var expected = System.Text.Json.JsonSerializer.Deserialize<FocusApp.Contracts.Updates.UpdateConfiguration>(
                File.ReadAllText(configuration), FocusApp.Contracts.Updates.UpdateFormat.Json);
            if (expected != FocusApp.Contracts.Updates.UpdateConfiguration.ReadEmbedded()) return 61;
            return 0;
        }
        if (!installed && args is [SoftwareUpdateMaintenance.Command, .. var updateArguments])
            return await SoftwareUpdateMaintenance.RunAsync(updateArguments);
        if (!installed && args is ["--membership-trust", .. var trustArguments])
        {
            Console.OutputEncoding = new System.Text.UTF8Encoding(false);
            return MembershipTrustDeployment.Run(trustArguments);
        }
        if (!installed && args is [ServiceDataMigration.Command, var maintenanceAction])
            return ServiceDataMigration.Run(maintenanceAction);
        if (!installed && args is [UserClientDeployment.Command, .. var userDeployment])
            return UserClientDeployment.Run(userDeployment);
        if (!installed && args is [InteractiveClientDeployment.Command, .. var interactiveDeployment])
            return InteractiveClientDeployment.Run(interactiveDeployment);
        if (!installed && args is ["--request-client-exit", var clientDirectory])
            return await ClientProcessShutdown.RunAsync(clientDirectory);

        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddWindowsService(options =>
        {
            options.ServiceName = "FocusAppService";
        });
        if (installed)
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (identity.User != ServiceDataDirectory.SystemAccount)
                throw new UnauthorizedAccessException("FocusAppService 必须使用 LocalSystem 账户运行。");
        }
        var dataRoot = installed
            ? ServiceDataDirectory.Prepare(ServiceDataDirectory.ApplicationPath)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FocusApp", "DevData");
        builder.Services.AddSingleton<ILocalDataPathProvider>(new LocalDataPathProvider(dataRoot));
        builder.Services.AddSingleton<IAccessControlExecutionHostFactory, AccessControlExecutionHostFactory>();
        builder.Services.AddSingleton<IUserStateCoordinatorProvider, UserStateCoordinatorProvider>();
        builder.Services.AddSingleton<IClientIdentityResolver>(installed
            ? new InstalledPipeClientIdentityResolver()
            : new NamedPipeClientIdentityResolver());
        builder.Services.AddHostedService<NamedPipeServiceWorker>();

        var host = builder.Build();
        await host.RunAsync();
        return 0;
    }
}
