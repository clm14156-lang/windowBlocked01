using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FocusApp.Contracts.Updates;
using FocusApp.Desktop.Services;
using FocusApp.Desktop.ViewModels;
using FocusApp.Service;
using Xunit;

namespace FocusApp.Tests.Updates;

public sealed class SoftwareUpdateTests
{
    [Theory]
    [InlineData("O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FRFX;;;BU)", true)]
    [InlineData("O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FW;;;BU)", false)]
    [InlineData("O:BAD:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;WD;;;BU)", false)]
    [InlineData("O:BUD:P(A;;FA;;;SY)(A;;FA;;;BA)", false)]
    public void UpdateArtifactsAllowReadAccessButRejectUntrustedWritesAndOwners(string sddl, bool trusted)
    {
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm(sddl);
        if (trusted) SoftwareUpdateMaintenance.AssertProtectedItem(security, "artifact");
        else Assert.Throws<UnauthorizedAccessException>(() => SoftwareUpdateMaintenance.AssertProtectedItem(security, "artifact"));
    }

    private static readonly string PrivateKey = CreateKey();
    private static string CreateKey() { using var rsa = RSA.Create(3072); return rsa.ExportPkcs8PrivateKeyPem(); }

    [Fact]
    public async Task OnlyChangedAndAddedFilesAreDownloadedAndObsoleteFilesAreAbsentFromStage()
    {
        using var fixture = new Fixture();
        fixture.Install("client", "same.dll", "same");
        fixture.Install("client", "changed.dll", "old");
        fixture.Install("client", "obsolete.dll", "old");
        var offer = fixture.Publish(("client", "same.dll", "same"), ("client", "changed.dll", "new"), ("service", "added.dll", "added"));
        var result = await fixture.Engine.PrepareAsync(offer, fixture.Roots, fixture.Cache);
        Assert.Equal(2, result.DownloadedFiles);
        Assert.Equal(1, result.ReusedFiles);
        Assert.Equal(8, result.DownloadedBytes);
        Assert.Equal("new", File.ReadAllText(Path.Combine(result.Directory, "payload/client/changed.dll")));
        Assert.False(File.Exists(Path.Combine(result.Directory, "payload/client/obsolete.dll")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(fixture.Roots["client"], "changed.dll")));
        Assert.DoesNotContain(fixture.Source.Opened, p => p.EndsWith("same.dll", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CachedFilesAreReusedAfterAnotherFileFailsAndInstallationIsNeverTouched()
    {
        using var fixture = new Fixture();
        var offer = fixture.Publish(("client", "first.dll", "first"), ("service", "second.dll", "second"));
        var second = Path.Combine(fixture.Feed, offer.Manifest.Files[1].Download);
        File.WriteAllText(second, "bad");
        await Assert.ThrowsAsync<CryptographicException>(() => fixture.Engine.PrepareAsync(offer, fixture.Roots, fixture.Cache));
        File.WriteAllText(second, "second");
        fixture.Source.Opened.Clear();
        var result = await fixture.Engine.PrepareAsync(offer, fixture.Roots, fixture.Cache);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(1, result.ReusedFiles);
        Assert.DoesNotContain(fixture.Source.Opened, p => p.EndsWith("first.dll", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(fixture.Roots["client"]));
        Assert.Empty(Directory.GetFiles(fixture.Cache, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task CheckVerifiesTheSignedVersionAndRejectsRollbackAndIndexMismatch()
    {
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "data"));
        Assert.NotNull(await fixture.Engine.CheckAsync(new(1, 0, 0)));
        Assert.Null(await fixture.Engine.CheckAsync(new(2, 0, 0)));
        Assert.Null(await fixture.Engine.CheckAsync(new(3, 0, 0)));
        File.WriteAllText(Path.Combine(fixture.Feed, "latest.json"), JsonSerializer.Serialize(new UpdateIndex("3.0.0", "2.0.0/manifest.json", "2.0.0/manifest.sig"), UpdateFormat.Json));
        await Assert.ThrowsAsync<InvalidDataException>(() => fixture.Engine.CheckAsync(new(1, 0, 0)));
    }

    [Fact]
    public async Task ModifiedManifestAndDownloadedContentFailVerification()
    {
        using var fixture = new Fixture();
        var offer = fixture.Publish(("client", "file.dll", "data"));
        var damaged = offer.ManifestBytes.ToArray(); damaged[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => UpdateSecurity.Verify(damaged, offer.SignatureBytes, fixture.PublicKey));
        File.WriteAllText(Path.Combine(fixture.Feed, offer.Manifest.Files[0].Download), "xxxx");
        await Assert.ThrowsAsync<CryptographicException>(() => fixture.Engine.PrepareAsync(offer, fixture.Roots, fixture.Cache));
        Assert.Empty(Directory.GetFiles(fixture.Roots["client"]));
    }

    [Fact]
    public async Task FutureUpdaterVersionUsesOnlyTheSignedFullInstaller()
    {
        using var fixture = new Fixture();
        var offer = fixture.Publish(("client", "file.dll", "data"));
        var data = Encoding.UTF8.GetBytes("installer");
        File.WriteAllBytes(Path.Combine(fixture.Feed, "installer.exe"), data);
        offer = fixture.Sign(offer.Manifest with { MinUpdaterVersion = "9.0.0", FullInstaller = new(data.Length, Hash(data), "installer.exe") });
        var result = await fixture.Engine.PrepareAsync(offer, fixture.Roots, fixture.Cache);
        Assert.True(result.FullInstaller);
        Assert.Equal("installer", File.ReadAllText(Path.Combine(result.Directory, "installer.exe")));
        Assert.False(Directory.Exists(Path.Combine(result.Directory, "payload")));
        Assert.DoesNotContain(fixture.Source.Opened, p => p.EndsWith("file.dll", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellationLeavesInstalledFilesUntouched()
    {
        using var fixture = new Fixture();
        fixture.Install("client", "file.dll", "old");
        var offer = fixture.Publish(("client", "file.dll", "new"));
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Engine.PrepareAsync(offer, fixture.Roots, fixture.Cache, token: cancellation.Token));
        Assert.Equal("old", File.ReadAllText(Path.Combine(fixture.Roots["client"], "file.dll")));
    }

    [Theory]
    [InlineData("../outside.dll")][InlineData("/absolute")][InlineData("C:/outside")][InlineData("a\\b")]
    [InlineData("a/../b")][InlineData("a/CON.txt")][InlineData("a/b. ")][InlineData("a/file:stream")]
    [InlineData("a/%2e%2e/b")][InlineData("a//b")][InlineData("a/LPT1")]
    public void UnsafePathsAreRejected(string path) => Assert.Throws<InvalidDataException>(() => UpdatePaths.Validate(path));

    [Fact]
    public void DuplicateCaseAndFileDirectoryConflictsAreRejected()
    {
        using var fixture = new Fixture();
        var offer = fixture.Publish(("client", "a.dll", "a"));
        var file = offer.Manifest.Files[0];
        Assert.Throws<InvalidDataException>(() => UpdateSecurity.Validate(offer.Manifest with { Files = [file, file with { Path = "A.DLL" }] }));
        Assert.Throws<InvalidDataException>(() => UpdateSecurity.Validate(offer.Manifest with { Files = [file, file with { Path = "a.dll/child" }] }));
        Assert.Throws<InvalidDataException>(() => SoftwareUpdateMaintenance.ValidatePayload(offer.Manifest));
    }

    [Fact]
    public async Task StartupOfferPreservesFocusInstallGuardAndPreventsRepeatedInstallation()
    {
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "data"));
        var blocked = true;
        var installer = new RecordingInstaller();
        var updates = new SoftwareUpdateViewModel(() => blocked, () => (fixture.Source, fixture.PublicKey), installer,
            fixture.Roots, fixture.Cache, new(1, 0, 0));
        await updates.InitializeOnStartupAsync(); Assert.Equal("下载更新", updates.ActionText);
        await updates.ActAsync(); Assert.Equal("安装更新", updates.ActionText);
        await updates.ActAsync(); Assert.Equal(0, installer.Calls);
        Assert.Contains("专注结束", updates.Description);
        blocked = false;
        await updates.ActAsync(); Assert.Equal(1, installer.Calls);
        Assert.False(updates.ActionCommand.CanExecute(null));
        await updates.ActAsync();
        await updates.InitializeOnStartupAsync();
        await updates.ActAsync();
        Assert.Equal(1, installer.Calls);
        Assert.Equal("正在安装", updates.ActionText);
    }

    [Fact]
    public async Task UnconfiguredSourceShowsNoInventedVersionOrSuccessfulUpdate()
    {
        var updates = new SoftwareUpdateViewModel(sourceFactory: () => (null, ""), currentVersion: new(1, 0, 0));
        await updates.InitializeOnStartupAsync();
        Assert.Equal("暂无可用更新", updates.Description);
        Assert.False(updates.HasUpdate);
        Assert.False(updates.ActionCommand.CanExecute(null));
        Assert.DoesNotContain("v1.1.0", updates.Title);
    }

    [Fact]
    public async Task RealPublisherProducesVerifiableImmutableFeedAndPromotesLatestAfterSigning()
    {
        using var fixture = new Fixture();
        fixture.Install("client", "FocusTime.ReleaseVersion.txt", "2.0.0");
        fixture.Install("client", "program.dll", "client");
        fixture.Install("client", "FocusTime.InstallManifest.txt", "FocusTime.ReleaseVersion.txt\nprogram.dll\n");
        fixture.Install("service", "program.dll", "service");
        fixture.Install("service", "FocusTime.InstallManifest.txt", "program.dll\n");
        var key = Path.Combine(fixture.Root, "private.pem"); File.WriteAllText(key, PrivateKey);
        var repo = new DirectoryInfo(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "installer/Publish-Update.ps1"))) repo = repo.Parent;
        Assert.NotNull(repo);
        async Task<(int Exit, string Output)> Publish()
        {
            var start = new ProcessStartInfo("pwsh.exe") { UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoProfile", "-File", Path.Combine(repo.FullName, "installer/Publish-Update.ps1"),
                "-ClientPayload", fixture.Roots["client"], "-ServicePayload", fixture.Roots["service"], "-Version", "2.0.0",
                "-SigningKeyFile", key, "-FeedDirectory", fixture.Feed }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, await output + await error);
        }
        var first = await Publish(); Assert.True(first.Exit == 0, first.Output);
        var offer = await fixture.Engine.CheckAsync(new(1, 0, 0)); Assert.NotNull(offer);
        var prepared = await fixture.Engine.PrepareAsync(offer, new Dictionary<string, string>(), fixture.Cache);
        SoftwareUpdateMaintenance.ValidateStagedInventory(prepared.Directory, offer.Manifest);
        Assert.Equal(5, prepared.DownloadedFiles);
        var index = File.ReadAllBytes(Path.Combine(fixture.Feed, "latest.json"));
        Assert.NotEqual(0, (await Publish()).Exit);
        Assert.Equal(index, File.ReadAllBytes(Path.Combine(fixture.Feed, "latest.json")));
        File.WriteAllText(Path.Combine(prepared.Directory, "payload/client/FocusTime.ReleaseVersion.txt"), "1.0.0");
        Assert.Throws<InvalidDataException>(() => SoftwareUpdateMaintenance.ValidateStagedInventory(prepared.Directory, offer.Manifest));
    }

    private static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartupChecksOnceAndPersistsUtcWithSevenDayBoundary(bool hasUpdate)
    {
        Assert.Equal(TimeSpan.FromDays(7), SoftwareUpdateViewModel.CheckInterval);
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "new"));
        var clock = new UpdateClock();
        var current = hasUpdate ? new Version(1, 0, 0) : new Version(2, 0, 0);
        SoftwareUpdateViewModel Create() => new(sourceFactory: () => (fixture.Source, fixture.PublicKey),
            installedRoots: fixture.Roots, cacheRoot: fixture.Cache, currentVersion: current, clock: clock);
        using (var first = Create())
        {
            await first.InitializeOnStartupAsync();
            Assert.Equal(1, fixture.Source.Checks);
            Assert.Equal(hasUpdate, first.HasUpdate);
            Assert.Equal(clock.Now, first.LastSuccessfulCheckUtc);
            await first.InitializeOnStartupAsync();
            Assert.Equal(1, fixture.Source.Checks);
        }
        var saved = await new SoftwareUpdateStateStore(fixture.Cache).ReadAsync(default);
        Assert.Equal(TimeSpan.Zero, saved!.LastSuccessfulCheckUtc.Offset);
        clock.Now += TimeSpan.FromDays(7) - TimeSpan.FromTicks(1);
        using (var restart = Create())
        {
            await restart.InitializeOnStartupAsync();
            Assert.Equal(hasUpdate, restart.HasUpdate);
            Assert.Equal(1, fixture.Source.Checks);
            if (hasUpdate) Assert.Equal("测试更新", restart.ReleaseNotes);
            clock.Now += TimeSpan.FromTicks(1);
            await restart.InitializeOnStartupAsync(); // crossing the boundary while running does nothing
            Assert.Equal(1, fixture.Source.Checks);
        }
        using var due = Create();
        await due.InitializeOnStartupAsync();
        Assert.Equal(2, fixture.Source.Checks);
        Assert.Equal(clock.Now, due.LastSuccessfulCheckUtc);
        clock.Now += TimeSpan.FromDays(100);
        await due.InitializeOnStartupAsync();
        Assert.Equal(2, fixture.Source.Checks);
    }

    [Fact]
    public async Task FailedFirstCheckIsSilentAndNextStartupRetries()
    {
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "data"));
        fixture.Source.Fail = true;
        SoftwareUpdateViewModel Create() => new(sourceFactory: () => (fixture.Source, fixture.PublicKey),
            installedRoots: fixture.Roots, cacheRoot: fixture.Cache, currentVersion: new(1, 0, 0));
        using (var first = Create())
        {
            await first.InitializeOnStartupAsync();
            await first.InitializeOnStartupAsync();
            Assert.Equal(1, fixture.Source.Checks);
            Assert.Null(first.LastSuccessfulCheckUtc);
            Assert.False(first.HasUpdate);
            Assert.Equal("暂无可用更新", first.Description);
            Assert.False(first.ActionCommand.CanExecute(null));
            await first.ActAsync();
            Assert.Equal(1, fixture.Source.Checks);
            Assert.False(File.Exists(Path.Combine(fixture.Cache, "state.json")));
        }
        fixture.Source.Fail = false;
        using var retry = Create();
        await retry.InitializeOnStartupAsync();
        Assert.Equal(2, fixture.Source.Checks);
        Assert.True(retry.HasUpdate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDueCheckKeepsSignedOfferAndTimestampAndRetriesNextStartup(bool hasUpdate)
    {
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "data"));
        var clock = new UpdateClock();
        SoftwareUpdateViewModel Create() => new(sourceFactory: () => (fixture.Source, fixture.PublicKey),
            installedRoots: fixture.Roots, cacheRoot: fixture.Cache, currentVersion: hasUpdate ? new(1, 0, 0) : new(2, 0, 0), clock: clock);
        using (var initial = Create()) await initial.InitializeOnStartupAsync();
        var path = Path.Combine(fixture.Cache, "state.json");
        var original = File.ReadAllBytes(path);
        clock.Now += TimeSpan.FromDays(7);
        fixture.Source.Fail = true;
        using (var offline = Create())
        {
            await offline.InitializeOnStartupAsync();
            Assert.Equal(hasUpdate, offline.HasUpdate);
            Assert.Equal(original, File.ReadAllBytes(path));
            Assert.Equal(clock.Now - TimeSpan.FromDays(7), offline.LastSuccessfulCheckUtc);
        }
        fixture.Source.Fail = false;
        using var retry = Create();
        await retry.InitializeOnStartupAsync();
        Assert.Equal(3, fixture.Source.Checks);
        Assert.Equal(clock.Now, retry.LastSuccessfulCheckUtc);
    }

    [Fact]
    public async Task RestoredMetadataIsReverifiedAndAlreadyInstalledOfferIsHidden()
    {
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "data"));
        SoftwareUpdateViewModel Create(Version version) => new(sourceFactory: () => (fixture.Source, fixture.PublicKey),
            installedRoots: fixture.Roots, cacheRoot: fixture.Cache, currentVersion: version);
        using (var initial = Create(new(1, 0, 0))) await initial.InitializeOnStartupAsync();
        using (var upgraded = Create(new(2, 0, 0)))
        {
            await upgraded.InitializeOnStartupAsync();
            Assert.False(upgraded.HasUpdate);
            Assert.Equal(1, fixture.Source.Checks);
            await upgraded.ActAsync();
            Assert.Equal(1, fixture.Source.Checks);
        }
        var store = new SoftwareUpdateStateStore(fixture.Cache);
        var state = (await store.ReadAsync(default))!;
        state.ManifestBytes![0] ^= 1;
        await store.WriteAsync(state, default);
        fixture.Source.Fail = true;
        using var tampered = Create(new(1, 0, 0));
        await tampered.InitializeOnStartupAsync();
        Assert.False(tampered.HasUpdate);
        Assert.Null(tampered.LastSuccessfulCheckUtc);
        Assert.Equal(2, fixture.Source.Checks);
    }

    [Theory]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(2, 7)]
    [InlineData(3, 7)]
    public async Task UpgradedOfflineStartupFiltersEqualAndOlderCachedOffers(int major, int days)
    {
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "data"));
        var clock = new UpdateClock();
        using (var initial = new SoftwareUpdateViewModel(sourceFactory: () => (fixture.Source, fixture.PublicKey),
            cacheRoot: fixture.Cache, currentVersion: new(1, 0, 0), clock: clock))
            await initial.InitializeOnStartupAsync();
        var saved = File.ReadAllBytes(Path.Combine(fixture.Cache, "state.json"));
        clock.Now += TimeSpan.FromDays(days);
        fixture.Source.Fail = true;
        using var upgraded = new SoftwareUpdateViewModel(sourceFactory: () => (fixture.Source, fixture.PublicKey),
            cacheRoot: fixture.Cache, currentVersion: new(major, 0, 0), clock: clock);
        await upgraded.InitializeOnStartupAsync();
        Assert.False(upgraded.HasUpdate);
        Assert.False(upgraded.ActionCommand.CanExecute(null));
        Assert.Equal(days == 7 ? 2 : 1, fixture.Source.Checks);
        Assert.Equal(saved, File.ReadAllBytes(Path.Combine(fixture.Cache, "state.json")));
    }

    [Fact]
    public async Task FailedDownloadRetainsVerifiedOfferAndCanBecomeReadyOnRetry()
    {
        using var fixture = new Fixture();
        var offer = fixture.Publish(("client", "file.dll", "data"));
        using var updates = new SoftwareUpdateViewModel(sourceFactory: () => (fixture.Source, fixture.PublicKey), installer: new RecordingInstaller(),
            installedRoots: fixture.Roots, cacheRoot: fixture.Cache, currentVersion: new(1, 0, 0));
        await updates.InitializeOnStartupAsync();
        var file = Path.Combine(fixture.Feed, offer.Manifest.Files[0].Download);
        File.WriteAllText(file, "bad");
        await updates.ActAsync();
        Assert.True(updates.HasUpdate);
        Assert.Equal("更新未完成", updates.Title);
        Assert.True(updates.ActionCommand.CanExecute(null));
        File.WriteAllText(file, "data");
        await updates.ActAsync();
        Assert.True(updates.HasUpdate);
        Assert.Equal("安装更新", updates.ActionText);
        Assert.Equal(1, fixture.Source.Checks);
    }

    [Fact]
    public async Task StartupDoesNotBlockCallerAndConcurrentInvocationsDoNotCheckTwice()
    {
        using var fixture = new Fixture();
        fixture.Publish(("client", "file.dll", "data"));
        fixture.Source.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var updates = new SoftwareUpdateViewModel(sourceFactory: () => (fixture.Source, fixture.PublicKey),
            installedRoots: fixture.Roots, cacheRoot: fixture.Cache, currentVersion: new(1, 0, 0));
        var startup = updates.InitializeOnStartupAsync();
        Assert.False(startup.IsCompleted);
        await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => updates.InitializeOnStartupAsync()));
        fixture.Source.Gate.SetResult(true);
        await startup;
        Assert.Equal(1, fixture.Source.Checks);
    }

    [Fact]
    public async Task ProgressReportsActualDeltaBytesAndDeduplicatesReusedContent()
    {
        using var fixture = new Fixture();
        fixture.Install("client", "same.dll", "same");
        var offer = fixture.Publish(("client", "same.dll", "same"), ("client", "new.dll", "download"), ("service", "new.dll", "download"));
        var values = new List<UpdateProgress>();
        var prepared = await fixture.Engine.PrepareAsync(offer, fixture.Roots, fixture.Cache, progress: new InlineProgress(values.Add));
        Assert.Equal(1, prepared.DownloadedFiles);
        Assert.All(values, v => Assert.Equal(8L, v.TotalDownloadBytes));
        Assert.Equal(0, values[0].DownloadedBytes);
        Assert.Equal(8, values[^1].DownloadedBytes);
        Assert.Equal(3, values[^1].CompletedFiles);
        Assert.Contains(values, v => v.DownloadedBytes > 0 && v.CompletedFiles < 3);
    }

    private sealed class InlineProgress(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    { public void Report(UpdateProgress value) => report(value); }
    private sealed class UpdateClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => throw new InvalidOperationException("Automatic update checks must not create timers.");
    }
    private sealed class RecordingInstaller : ISoftwareUpdateInstaller
    {
        public bool RequiresFullInstaller => false;
        public int Calls { get; private set; }
        public Task StartAsync(PreparedUpdate update) { Calls++; return Task.CompletedTask; }
    }
    private sealed class CountingSource(string root) : IUpdateSource
    {
        private readonly LocalUpdateSource inner = new(root);
        public List<string> Opened { get; } = [];
        public int Checks;
        public bool Fail;
        public TaskCompletionSource<bool>? Gate;
        public async Task<UpdateIndex> GetLatestAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Checks);
            if (Gate is not null) await Gate.Task.WaitAsync(cancellationToken);
            if (Fail) throw new IOException("Test source offline.");
            return await inner.GetLatestAsync(cancellationToken);
        }
        public Task<Stream> OpenReadAsync(string download, CancellationToken cancellationToken)
        { Opened.Add(download); return inner.OpenReadAsync(download, cancellationToken); }
    }
    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "focus-update-test-" + Guid.NewGuid().ToString("N"));
        public string Feed => Path.Combine(Root, "feed");
        public string Cache => Path.Combine(Root, "cache");
        public CountingSource Source { get; }
        public UpdatePreparation Engine { get; }
        public string PublicKey { get; }
        public Dictionary<string, string> Roots { get; }
        public Fixture()
        {
            Directory.CreateDirectory(Feed);
            Roots = new() { ["client"] = Path.Combine(Root, "client"), ["service"] = Path.Combine(Root, "service") };
            foreach (var path in Roots.Values) Directory.CreateDirectory(path);
            using var rsa = RSA.Create(); rsa.ImportFromPem(PrivateKey); PublicKey = rsa.ExportSubjectPublicKeyInfoPem();
            Source = new(Feed); Engine = new(Source, PublicKey);
        }
        public void Install(string component, string path, string contents) => File.WriteAllText(Path.Combine(Roots[component], path), contents);
        public SignedUpdate Publish(params (string Component, string Path, string Contents)[] files)
        {
            var entries = files.Select(f =>
            {
                var data = Encoding.UTF8.GetBytes(f.Contents);
                var download = $"2.0.0/files/{f.Component}/{f.Path}";
                var target = UpdatePaths.Resolve(Feed, download); Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllBytes(target, data);
                return new UpdateFile(f.Component, f.Path, data.Length, Hash(data), download);
            }).ToArray();
            return Sign(new(1, "2.0.0", "win-x64", "1.0.0", "测试更新", entries, null));
        }
        public SignedUpdate Sign(UpdateManifest manifest)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateFormat.Json);
            using var rsa = RSA.Create(); rsa.ImportFromPem(PrivateKey);
            var signature = rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
            Directory.CreateDirectory(Path.Combine(Feed, "2.0.0"));
            File.WriteAllBytes(Path.Combine(Feed, "2.0.0/manifest.json"), bytes);
            File.WriteAllBytes(Path.Combine(Feed, "2.0.0/manifest.sig"), signature);
            File.WriteAllText(Path.Combine(Feed, "latest.json"), JsonSerializer.Serialize(new UpdateIndex("2.0.0", "2.0.0/manifest.json", "2.0.0/manifest.sig"), UpdateFormat.Json));
            return new(manifest, bytes, signature);
        }
        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
