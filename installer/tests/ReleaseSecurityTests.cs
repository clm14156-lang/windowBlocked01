using System.Reflection;
using System.Security.AccessControl;
using FocusApp.Contracts;
using FocusApp.Desktop.Services.Cloud;
using FocusApp.Service;
using Microsoft.Data.Sqlite;
using Xunit;

namespace FocusApp.Tests;

public sealed class ReleaseSecurityTests
{
    [Fact]
    public void UserDeploymentRestoresThePreviousVersionAndPreservesUserFiles()
    {
        var fixture = Path.Combine(Path.GetTempPath(), "FocusTime-Deployment-" + Guid.NewGuid().ToString("N"));
        var source = Directory.CreateDirectory(Path.Combine(fixture, "source")).FullName;
        var destination = Path.Combine(fixture, "selected");
        var client = Path.Combine(destination, "FocusTime.Client");
        var manifest = "FocusTime.InstallManifest.txt";
        try
        {
            File.WriteAllText(Path.Combine(source, manifest), "client.dll\n");
            File.WriteAllText(Path.Combine(source, "client.dll"), "old");
            var install = Guid.NewGuid().ToString("N");
            Assert.Equal(0, UserClientDeployment.Deploy(["Prepare", destination, source, install]));
            Assert.False(Directory.Exists(client));
            Assert.Equal(0, UserClientDeployment.Deploy(["Apply", destination, source, install]));
            Assert.Equal(0, UserClientDeployment.Deploy(["Commit", destination, source, install]));
            File.WriteAllText(Path.Combine(client, "notes.txt"), "keep");

            File.WriteAllText(Path.Combine(source, "client.dll"), "new");
            var upgrade = Guid.NewGuid().ToString("N");
            Assert.Equal(0, UserClientDeployment.Deploy(["Prepare", destination, source, upgrade]));
            Assert.Equal("old", File.ReadAllText(Path.Combine(client, "client.dll")));
            Assert.Equal(0, UserClientDeployment.Deploy(["Apply", destination, source, upgrade]));
            Assert.Equal("new", File.ReadAllText(Path.Combine(client, "client.dll")));
            Assert.Equal(0, UserClientDeployment.Deploy(["Rollback", destination, source, upgrade]));
            Assert.Equal("old", File.ReadAllText(Path.Combine(client, "client.dll")));

            Assert.Equal(0, UserClientDeployment.Deploy(["Uninstall", destination, source, upgrade]));
            Assert.False(File.Exists(Path.Combine(client, "client.dll")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(client, "notes.txt")));
        }
        finally { Directory.Delete(fixture, recursive: true); }
    }

    [Theory]
    [InlineData("Volume", "(A;;0x1301bf;;;AU)", null)]
    [InlineData("Volume", "(A;;GW;;;AU)", null)]
    [InlineData("Volume", "(A;;0x40;;;AU)", "PATH_DELETE_CHILD")]
    [InlineData("Volume", "(A;;0x40000;;;AU)", "PATH_CHANGE_ACL")]
    [InlineData("Volume", "(A;;GA;;;AU)", "PATH_DELETE_CHILD")]
    [InlineData("Volume", "(A;OICIIO;GA;;;AU)", null)]
    [InlineData("Volume", "(D;;0x40;;;AU)(A;;0x40;;;AU)", null)]
    [InlineData("Volume", "(D;;0x40;;;BU)(A;;0x40;;;AU)", "PATH_DELETE_CHILD")]
    [InlineData("Volume", "(A;;0x40;;;AU)(D;;0x40;;;AU)", "PATH_DELETE_CHILD")]
    [InlineData("Volume", "(A;;GA;;;BA)", null)]
    [InlineData("Ancestor", "(A;;0x4;;;AU)", null)]
    [InlineData("Ancestor", "(A;;SD;;;AU)", "PATH_DELETE")]
    [InlineData("Ancestor", "(A;;0x100;;;AU)", "PATH_REDIRECT")]
    [InlineData("Payload", "(A;;0x4;;;AU)", "PATH_WRITE")]
    public void ServiceAndInstallerUseTheSamePathAccessPolicy(string scope, string acl, string? expected)
    {
        var descriptor = new RawSecurityDescriptor("O:BAD:P" + acl);
        var pathScope = Enum.Parse<InstalledPipeClientIdentityResolver.PathScope>(scope);
        Assert.Equal(expected, InstalledPipeClientIdentityResolver.FindPathGrant(descriptor.DiscretionaryAcl, pathScope));
    }

    [Fact]
    public void ExitAndAgentResponsesRequireTheVerifiedRole()
    {
        Assert.Null(ValidateRequest(IpcClientRole.Agent, IpcClientRole.Agent, ApplicationExitIpc.Prepare));
        Assert.Equal(IpcErrorCode.UnauthorizedClient,
            ValidateRequest(IpcClientRole.Agent, IpcClientRole.Desktop, ApplicationExitIpc.Prepare)?.Code);
        Assert.Equal(IpcErrorCode.UnauthorizedClient,
            ValidateRequest(IpcClientRole.Desktop, IpcClientRole.Desktop, IpcOperations.AgentProxyActionResult)?.Code);
        Assert.Equal(IpcErrorCode.InvalidRequest, ValidateRequest((IpcClientRole)999, null, IpcOperations.Ping)?.Code);
    }

    [Fact]
    public void LookalikeExecutablesOutsideTheRegisteredInstallationAreRejected()
    {
        var resolver = typeof(NamedPipeServiceWorker).Assembly.GetType("FocusApp.Service.InstalledPipeClientIdentityResolver", true)!;
        var match = resolver.GetMethod("MatchInstalledRole", BindingFlags.Static | BindingFlags.NonPublic)!
            .CreateDelegate<Func<string, string, IpcClientRole>>();
        Assert.Equal(IpcClientRole.Agent, match(@"E:\FocusTime", @"E:\FocusTime\FocusApp.Agent.exe"));
        Assert.Equal(IpcClientRole.Desktop, match(@"E:\FocusTime", @"E:\FocusTime\FocusApp.Desktop.exe"));
        Assert.Throws<UnauthorizedAccessException>(() => match(@"E:\FocusTime", @"E:\other\FocusApp.Agent.exe"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://127.0.0.1:5080/")]
    [InlineData("http://example.invalid/")]
    [InlineData("https://name:password@example.invalid/")]
    [InlineData("https://example.invalid/?debug=true")]
    [InlineData("https://example.invalid/api")]
    public void ProductionRejectsMissingOrUnsafeInstalledAddresses(string? endpoint)
    {
        Assert.Throws<InvalidOperationException>(() =>
            CloudAccountClient.ResolveApiEndpoint(endpoint, "https://override.invalid/", production: true));
    }

    [Fact]
    public void ProductionUsesThePackagedEndpointAndDevelopmentKeepsLoopbackSupport()
    {
        var production = CloudAccountClient.ResolveApiEndpoint("https://release.invalid/api/", "http://localhost/", true);
        Assert.Equal("https://release.invalid/api/", production.AbsoluteUri);
        Assert.Equal("http://127.0.0.1:5080/", CloudAccountClient.ResolveApiEndpoint(null, null, false).AbsoluteUri);
    }

    [Fact]
    public async Task NativeSqliteIncludesTheReviewedSecurityFix()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version();";
        Assert.True(Version.Parse((string)(await command.ExecuteScalarAsync())!) >= new Version(3, 50, 2));
    }

    private static IpcErrorResult? ValidateRequest(IpcClientRole claimed, IpcClientRole? verified, string operation)
    {
        var validate = typeof(NamedPipeServiceWorker).GetMethod("ValidateRequest", BindingFlags.Static | BindingFlags.NonPublic)!;
        var request = IpcEnvelope.CreateRequest(Guid.NewGuid(), claimed, operation, new EmptyPayload());
        return (IpcErrorResult?)validate.Invoke(null, [request, verified]);
    }
}
