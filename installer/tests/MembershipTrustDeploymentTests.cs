using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FocusApp.Service;
using Xunit;

namespace FocusApp.Tests.Membership;

public sealed class MembershipTrustDeploymentTests : IDisposable
{
    private readonly string temporary = Path.Combine(Path.GetTempPath(), "membership-upgrade-" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(temporary, "ServerTrust");
    private string Transaction => Path.Combine(temporary, "Transaction");
    private string FilePath => Path.Combine(Root, "entitlement-trust.json");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public void DefaultClientEndpointHasBundledLinuxTrustOnACleanMachine()
    {
        var config = MembershipTrust.BundledConfiguration;
        Assert.Equal("http://127.0.0.1:5080/", config.ApiBaseUrl);
        var required = MembershipTrustDeployment.RequiredKey(config);
        Assert.Equal("add61da38f6b971694bc85416532121216d7d16129e7aa3fbd656d1d756e94b9", required.KeyId);
        Assert.Equal(required.SubjectPublicKeyInfo, MembershipTrust.ResolveAtRoot(Root, required.ApiScope, required.KeyId));
        Assert.True(MembershipTrustDeployment.Check(Root, config));
        Assert.False(Directory.Exists(Root));
    }

    [Fact]
    public void PublisherChecksTheEmbeddedResourceRatherThanASeparateJsonCopy()
    {
        var config = MembershipTrust.BundledConfiguration;
        var hash = MembershipTrust.BundledConfigurationHash;
        Assert.Equal(0, MembershipTrustDeployment.Run(["validate", config.ApiBaseUrl!, config.RequiredKeyId!, hash]));
        Assert.NotEqual(0, MembershipTrustDeployment.Run(["validate", "https://another.example.test/", config.RequiredKeyId!, hash]));
        Assert.NotEqual(0, MembershipTrustDeployment.Run(["validate", config.ApiBaseUrl!, new string('f', 64), hash]));
        Assert.NotEqual(0, MembershipTrustDeployment.Run(["validate", config.ApiBaseUrl!, config.RequiredKeyId!, new string('A', 64)]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpgradePreservesOverrideUntilExplicitMigrationAndCanRollbackExactly(bool bom)
    {
        var package = MembershipTrust.BundledConfiguration;
        var required = MembershipTrustDeployment.RequiredKey(package);
        var previous = package with { Keys = package.Keys.Where(x => x != required).ToArray() };
        WriteOverride(previous, bom);
        var original = File.ReadAllBytes(FilePath);
        var acl = new FileInfo(FilePath).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access);
        Assert.False(MembershipTrustDeployment.Check(Root, package));
        Assert.Null(MembershipTrust.ResolveAtRoot(Root, required.ApiScope, required.KeyId));
        Assert.Equal(original, File.ReadAllBytes(FilePath));

        MembershipTrustDeployment.Update(Root, Transaction, package);
        Assert.True(MembershipTrustDeployment.Check(Root, package));
        var updated = JsonSerializer.Deserialize<MembershipTrust.TrustFile>(File.ReadAllBytes(FilePath), Json)!;
        Assert.All(previous.Keys, key => Assert.Contains(key, updated.Keys));
        Assert.Equal(previous.Keys.Length + 1, updated.Keys.Length);
        Assert.Equal(acl, new FileInfo(FilePath).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access));
        Assert.Single(Directory.GetFiles(Root, "entitlement-trust.backup-*.json"));

        MembershipTrustDeployment.Rollback(Root, Transaction);
        Assert.Equal(original, File.ReadAllBytes(FilePath));
        Assert.False(MembershipTrustDeployment.Check(Root, package));
    }

    [Fact]
    public void ExplicitAdministratorDenialDoesNotSilentlyEnableBundledTrust()
    {
        var package = MembershipTrust.BundledConfiguration;
        var required = MembershipTrustDeployment.RequiredKey(package);
        WriteOverride(new([]));
        Assert.False(MembershipTrustDeployment.Check(Root, package));
        Assert.Null(MembershipTrust.ResolveAtRoot(Root, required.ApiScope, required.KeyId));
        // Only the installer path following explicit administrator approval invokes Update.
        MembershipTrustDeployment.Update(Root, Transaction, package);
        Assert.True(MembershipTrustDeployment.Check(Root, package));
        Assert.Single(JsonSerializer.Deserialize<MembershipTrust.TrustFile>(File.ReadAllBytes(FilePath), Json)!.Keys);
    }

    [Fact]
    public void RollbackNeverOverwritesASubsequentAdministratorChange()
    {
        var package = MembershipTrust.BundledConfiguration;
        WriteOverride(new([]));
        MembershipTrustDeployment.Update(Root, Transaction, package);
        File.WriteAllText(FilePath, "{\"keys\":[]}");
        Assert.Throws<IOException>(() => MembershipTrustDeployment.Rollback(Root, Transaction));
        Assert.Equal("{\"keys\":[]}", File.ReadAllText(FilePath));
    }

    [Theory]
    [InlineData("corrupt")]
    [InlineData("missing")]
    [InlineData("unsafe")]
    public void InvalidOverridesCannotBeRepairedByFallingBackOrBlindMerging(string failure)
    {
        var package = MembershipTrust.BundledConfiguration;
        WriteOverride(new([]));
        if (failure == "corrupt") File.WriteAllText(FilePath, "broken");
        if (failure == "missing") File.Delete(FilePath);
        if (failure == "unsafe")
        {
            var acl = new DirectoryInfo(Root).GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Write, AccessControlType.Allow));
            new DirectoryInfo(Root).SetAccessControl(acl);
        }
        Assert.ThrowsAny<Exception>(() => MembershipTrustDeployment.Check(Root, package));
        Assert.ThrowsAny<Exception>(() => MembershipTrustDeployment.Update(Root, Transaction, package));
        Assert.False(File.Exists(Path.Combine(Transaction, "membership-trust-state.json")));
    }

    [Fact]
    public void InvalidReleaseScopesAndKeyMaterialAreRejected()
    {
        var package = MembershipTrust.BundledConfiguration;
        Assert.Throws<InvalidOperationException>(() => MembershipTrustDeployment.RequiredKey(package with { ApiBaseUrl = "https://unconfigured.example.test/" }));
        Assert.Throws<InvalidOperationException>(() => MembershipTrustDeployment.Validate(package with { Keys = [package.Keys[0], package.Keys[0]] }));
        Assert.Throws<InvalidOperationException>(() => MembershipTrustDeployment.Validate(package with { Keys = [package.Keys[0] with { KeyId = new string('a', 64) }] }));
    }

    private void WriteOverride(MembershipTrust.TrustFile config, bool bom = false)
    {
        foreach (var directory in new[] { Root, Transaction })
        {
            Directory.CreateDirectory(directory);
            new DirectoryInfo(directory).SetAccessControl(ServiceDataDirectory.CreateDirectorySecurity());
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config, Json);
        File.WriteAllBytes(FilePath, bom ? [0xef, 0xbb, 0xbf, .. bytes] : bytes);
        new FileInfo(FilePath).SetAccessControl(ServiceDataDirectory.CreateFileSecurity());
    }

    public void Dispose() { if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true); }
}
