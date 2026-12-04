using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FocusApp.Contracts.Updates;
using FocusApp.Desktop.Services;
using FocusApp.Desktop.ViewModels;
using Xunit;
using static FocusApp.Tests.Updates.PresignedUpdateFixture;

namespace FocusApp.Tests.Updates;

public sealed class PresignedUpdateSourceTests
{
    private const string Key = "2.0.0/files/client/file.dll";
    private static async Task<byte[]> ReadAsync(Stream stream)
    { using var output = new MemoryStream(); await stream.CopyToAsync(output); return output.ToArray(); }

    [Fact]
    public async Task GuestContractAndUnicodePath_WorkWithoutSharingCredentials()
    {
        using var f = new PresignedUpdateFixture();
        var offer = f.Publish(("client", "中文 空格 (1).dll", "真实字节"));
        var checkedOffer = await new UpdatePreparation(f.Source, f.PublicKey).CheckAsync(new(1, 0, 0));
        Assert.NotNull(checkedOffer);
        await using var stream = await f.Source.OpenReadAsync(offer.Manifest.Files[0].Download, default);
        Assert.Equal(Encoding.UTF8.GetBytes("真实字节"), await ReadAsync(stream));
        Assert.Equal(1, f.LatestCalls); Assert.Equal(3, f.TicketCalls);
        Assert.StartsWith("presigned:https://updates.example/", f.Source.Identity);
        Assert.DoesNotContain("q-ak", f.Source.Identity);
    }

    [Theory]
    [InlineData("http://remote.example/")]
    [InlineData("https://user:password@updates.example/")]
    [InlineData("https://updates.example/?token=x")]
    [InlineData("https://updates.example/#x")]
    [InlineData("https://updates.example/api")]
    public void UnsafeApiConfigurationIsRejected(string address) =>
        Assert.Throws<ArgumentException>(() => new PresignedUpdateSource(new Uri(address)));

    [Theory]
    [InlineData("../x")]
    [InlineData("https://evil.example/x")]
    [InlineData("2.0.0/%2e%2e/x")]
    [InlineData("2.0.0/a\\b")]
    [InlineData("latest.json")]
    public async Task UnsafeKeysNeverReachBackend(string key)
    {
        using var f = new PresignedUpdateFixture();
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Source.OpenReadAsync(key, default));
        Assert.Equal(0, f.ApiCalls); Assert.Equal(0, f.CosCalls);
    }

    [Theory]
    [InlineData("host")]
    [InlineData("http")]
    [InlineData("userinfo")]
    [InlineData("port")]
    [InlineData("fragment")]
    [InlineData("path")]
    [InlineData("duplicate-query")]
    [InlineData("long-lifetime")]
    public async Task MaliciousDownloadTicketsAreRejectedBeforeNetworkAccess(string mutation)
    {
        using var f = new PresignedUpdateFixture();
        f.TicketOverride = (key, _) =>
        {
            var json = JsonSerializer.SerializeToElement(f.Ticket(key), UpdateFormat.Json);
            var url = json.GetProperty("url").GetString()!;
            url = mutation switch
            {
                "host" => url.Replace(DownloadHost, "evil.example"),
                "http" => url.Replace("https:", "http:"),
                "userinfo" => url.Replace("https://", "https://user:password@"),
                "port" => url.Replace(DownloadHost, DownloadHost + ":8443"),
                "fragment" => url + "#x", "path" => url.Replace("file.dll", "different.dll"),
                "duplicate-query" => url + "&q-ak=other", _ => url.Replace("q-key-time=", "q-key-time=0;")
            };
            return new { url, expiresAtUtc = json.GetProperty("expiresAtUtc").GetDateTimeOffset() };
        };
        var error = await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(0, f.CosCalls); Assert.Null(error.InnerException);
        Assert.DoesNotContain("q-ak", error.ToString());
    }
    private const string DownloadHost = "yinianshiguang-download-1258833567.cos.ap-chengdu.myqcloud.com";

    [Fact]
    public async Task ExpiredTicketBeforeGet_IsReplacedOnce()
    {
        using var f = new PresignedUpdateFixture();
        f.TicketOverride = (key, call) => f.Ticket(key, call == 1 ? f.Clock.Now.AddSeconds(-601) : f.Clock.Now);
        await using var stream = await f.Source.OpenReadAsync(Key, default);
        Assert.Equal("abcdefgh", Encoding.UTF8.GetString(await ReadAsync(stream)));
        Assert.Equal(2, f.TicketCalls); Assert.Equal(1, f.CosCalls);
    }

    [Fact]
    public async Task RepeatedExpiredTicketsStopWithoutDownloading()
    {
        using var f = new PresignedUpdateFixture();
        f.TicketOverride = (key, _) => f.Ticket(key, f.Clock.Now.AddSeconds(-601));
        await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(2, f.TicketCalls); Assert.Equal(0, f.CosCalls);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task OnlyExplicitCosExpiryTriggersOneRefresh(int expiredResponses, bool succeeds)
    {
        using var f = new PresignedUpdateFixture();
        f.CosOverride = (_, call, _) => Task.FromResult<HttpResponseMessage?>(call <= expiredResponses
            ? Status(HttpStatusCode.Forbidden, "<Error><Code>AccessDenied</Code><Message>Request has expired</Message></Error>") : null);
        if (succeeds)
        {
            await using var input = await f.Source.OpenReadAsync(Key, default);
            Assert.Equal("abcdefgh", Encoding.UTF8.GetString(await ReadAsync(input)));
        }
        else await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(2, f.CosCalls); Assert.Equal(2, f.TicketCalls);
    }

    [Fact]
    public async Task Generic403StopsImmediatelyAndNeverLogsUrlOrBody()
    {
        using var f = new PresignedUpdateFixture();
        f.CosOverride = (_, _, _) => Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.Forbidden,
            "<Error><Message>Access Denied q-ak=fake-test-id q-signature=private-url</Message></Error>"));
        var error = await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(1, f.CosCalls); Assert.Equal(1, f.TicketCalls); Assert.Empty(f.Waits);
        Assert.Null(error.InnerException); Assert.DoesNotContain("q-ak", error.ToString());
        Assert.DoesNotContain("private-url", error.ToString()); Assert.Contains("暂停", error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Short429HonorsRetryAfterForApiAndCos(bool cos)
    {
        using var f = new PresignedUpdateFixture();
        Task<HttpResponseMessage?> Limited(HttpRequestMessage _, int call, CancellationToken token)
        {
            var response = call == 1 ? Status(HttpStatusCode.TooManyRequests) : null;
            if (response is not null) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
            return Task.FromResult(response);
        }
        if (cos) f.CosOverride = Limited; else f.ApiOverride = Limited;
        await using var input = await f.Source.OpenReadAsync(Key, default);
        Assert.Equal(8, (await ReadAsync(input)).Length);
        Assert.Equal(TimeSpan.FromSeconds(2), Assert.Single(f.Waits));
    }

    [Fact]
    public async Task Long429StopsAndCooldownBlocksRepeatedClicksUntilAllowedTime()
    {
        using var f = new PresignedUpdateFixture();
        f.ApiOverride = (_, call, _) =>
        {
            var response = call == 1 ? Status(HttpStatusCode.TooManyRequests) : null;
            if (response is not null) response.Headers.RetryAfter = new(f.Clock.Now.AddSeconds(120));
            return Task.FromResult(response);
        };
        var error = await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(TimeSpan.FromSeconds(120), error.RetryAfter);
        await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(1, f.ApiCalls); Assert.Empty(f.Waits);
        f.Clock.Now += TimeSpan.FromSeconds(120);
        await using var input = await f.Source.OpenReadAsync(Key, default);
        Assert.Equal(8, (await ReadAsync(input)).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Repeated429IsBounded(bool cos)
    {
        using var f = new PresignedUpdateFixture();
        Task<HttpResponseMessage?> Limited(HttpRequestMessage _, int call, CancellationToken token) =>
            Task.FromResult<HttpResponseMessage?>(Status(HttpStatusCode.TooManyRequests));
        if (cos) f.CosOverride = Limited; else f.ApiOverride = Limited;
        await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(3, cos ? f.CosCalls : f.ApiCalls); Assert.Equal(2, f.Waits.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepeatedNetworkErrorsAreBoundedAndSanitized(bool cos)
    {
        using var f = new PresignedUpdateFixture();
        Task<HttpResponseMessage?> Broken(HttpRequestMessage request, int call, CancellationToken token) =>
            throw new HttpRequestException("fake-secret-key: " + request.RequestUri);
        if (cos) f.CosOverride = Broken; else f.ApiOverride = Broken;
        var error = cos ? await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default)) :
            await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.GetLatestAsync(default));
        Assert.Equal(3, cos ? f.CosCalls : f.ApiCalls);
        Assert.DoesNotContain("fake-secret-key", error.ToString()); Assert.DoesNotContain("q-ak", error.ToString());
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task InterruptedBodyUsesFreshTicketAndValidatedRangeWithoutDuplicatingBytes()
    {
        using var f = new PresignedUpdateFixture();
        f.CosOverride = (request, call, _) =>
        {
            if (call == 1)
            {
                var first = Bytes([]); first.Content = new StreamContent(new InterruptedStream(Encoding.UTF8.GetBytes("abcdefgh"), 3));
                first.Content.Headers.ContentLength = 8; return Task.FromResult<HttpResponseMessage?>(first);
            }
            Assert.Equal("bytes=3-", request.Headers.Range!.ToString());
            var resumed = Bytes(Encoding.UTF8.GetBytes("defgh"), HttpStatusCode.PartialContent);
            resumed.Content.Headers.ContentRange = new(3, 7, 8);
            return Task.FromResult<HttpResponseMessage?>(resumed);
        };
        await using var input = await f.Source.OpenReadAsync(Key, default);
        Assert.Equal("abcdefgh", Encoding.UTF8.GetString(await ReadAsync(input)));
        Assert.Equal(2, f.CosCalls); Assert.Equal(2, f.TicketCalls);
    }

    [Theory]
    [InlineData("ignored")]
    [InlineData("offset")]
    [InlineData("total")]
    [InlineData("etag")]
    public async Task InvalidResumeResponsesAreRejected(string mode)
    {
        using var f = new PresignedUpdateFixture();
        f.CosOverride = (_, call, _) =>
        {
            if (call == 1)
            {
                var first = Bytes([]); first.Content = new StreamContent(new InterruptedStream(Encoding.UTF8.GetBytes("abcdefgh"), 3));
                first.Content.Headers.ContentLength = 8; return Task.FromResult<HttpResponseMessage?>(first);
            }
            var result = Bytes(Encoding.UTF8.GetBytes("defgh"), mode == "ignored" ? HttpStatusCode.OK : HttpStatusCode.PartialContent);
            result.Content.Headers.ContentRange = mode == "offset" ? new(2, 6, 8) : mode == "total" ? new(3, 7, 9) : new(3, 7, 8);
            if (mode == "etag") result.Headers.ETag = new("\"changed\"");
            return Task.FromResult<HttpResponseMessage?>(result);
        };
        await using var input = await f.Source.OpenReadAsync(Key, default);
        await Assert.ThrowsAsync<UpdateSourceException>(() => ReadAsync(input)); Assert.Equal(2, f.CosCalls);
    }

    [Fact]
    public async Task PrematureEofReconnectsAndPersistentBodyFailureStops()
    {
        using var f = new PresignedUpdateFixture();
        f.CosOverride = (request, _, _) =>
        {
            var offset = request.Headers.Range?.Ranges.Single().From ?? 0;
            var result = Bytes([] , offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent);
            result.Content.Headers.ContentLength = 8 - offset;
            if (offset > 0) result.Content.Headers.ContentRange = new(offset, 7, 8);
            return Task.FromResult<HttpResponseMessage?>(result);
        };
        await using var input = await f.Source.OpenReadAsync(Key, default);
        await Assert.ThrowsAsync<UpdateSourceException>(() => ReadAsync(input)); Assert.Equal(3, f.CosCalls);
    }

    [Fact]
    public async Task StalledReadTimesOutAndStopsWithinBudget()
    {
        using var f = new PresignedUpdateFixture(timeout: TimeSpan.FromMilliseconds(40));
        f.CosOverride = (_, _, _) =>
        {
            var result = Bytes([]); result.Content = new StreamContent(new StalledStream()); result.Content.Headers.ContentLength = 8;
            return Task.FromResult<HttpResponseMessage?>(result);
        };
        await using var input = await f.Source.OpenReadAsync(Key, default);
        await Assert.ThrowsAsync<UpdateSourceException>(() => ReadAsync(input).WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(3, f.CosCalls);
    }

    [Fact]
    public async Task CallerCancellationIsImmediateAndDisposalClosesBothClients()
    {
        using var f = new PresignedUpdateFixture();
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.Source.GetLatestAsync(canceled.Token));
        Assert.Equal(0, f.ApiCalls);
        await using var input = await f.Source.OpenReadAsync(Key, default);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => input.ReadAsync(new byte[1], canceled.Token).AsTask());
        Assert.Equal(1, f.CosCalls);
        f.Source.Dispose(); Assert.True(f.ApiDisposed); Assert.True(f.CosDisposed);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(401)]
    [InlineData(404)]
    [InlineData(503)]
    public async Task ApiErrorsAreBoundedAndNeverFollowRedirects(int code)
    {
        using var f = new PresignedUpdateFixture();
        f.ApiOverride = (_, _, _) => Task.FromResult<HttpResponseMessage?>(new((HttpStatusCode)code)
        { Headers = { Location = new Uri("https://evil.example/") }, Content = new StringContent("private error") });
        var error = await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.GetLatestAsync(default));
        Assert.Equal(code == 503 ? 3 : 1, f.ApiCalls); Assert.DoesNotContain("private error", error.ToString());
    }

    [Fact]
    public async Task IncrementalEngineKeepsReuseHashChecksAndCacheAcrossCloudFailure()
    {
        using var f = new PresignedUpdateFixture();
        var installed = Path.Combine(f.Root, "installed"); Directory.CreateDirectory(installed);
        File.WriteAllText(Path.Combine(installed, "same.dll"), "same");
        var offer = f.Publish(("client", "same.dll", "same"), ("client", "first.dll", "first"), ("service", "second.dll", "second"));
        var blocked = true;
        f.CosOverride = (request, _, _) => Task.FromResult<HttpResponseMessage?>(blocked && request.RequestUri!.AbsolutePath.EndsWith("second.dll", StringComparison.Ordinal)
            ? Status(HttpStatusCode.Forbidden, "<Error><Message>Access Denied</Message></Error>") : null);
        var engine = new UpdatePreparation(f.Source, f.PublicKey);
        var checkedOffer = await engine.CheckAsync(new(1, 0, 0)); Assert.NotNull(checkedOffer);
        await Assert.ThrowsAsync<UpdateSourceException>(() => engine.PrepareAsync(checkedOffer, new Dictionary<string, string> { ["client"] = installed }, f.Cache));
        blocked = false;
        var prepared = await engine.PrepareAsync(checkedOffer, new Dictionary<string, string> { ["client"] = installed }, f.Cache);
        Assert.Equal(1, prepared.DownloadedFiles); Assert.Equal(2, prepared.ReusedFiles);
        Assert.Equal(1, f.DownloadedKeys.Count(k => k.EndsWith("first.dll", StringComparison.Ordinal)));
        Assert.DoesNotContain(f.DownloadedKeys, k => k.EndsWith("same.dll", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(f.Cache, "*.part", SearchOption.AllDirectories));
        Assert.Single(Directory.GetFiles(installed)); Assert.Equal("same", File.ReadAllText(Path.Combine(installed, "same.dll")));
    }

    [Fact]
    public async Task CloudBytesAndManifestRemainSubjectToOriginalCryptographicChecks()
    {
        using var f = new PresignedUpdateFixture();
        var offer = f.Publish(("client", "file.dll", "original"));
        f.Objects[Key] = Encoding.UTF8.GetBytes("tampered");
        await Assert.ThrowsAsync<CryptographicException>(() => new UpdatePreparation(f.Source, f.PublicKey)
            .PrepareAsync(offer, new Dictionary<string, string>(), f.Cache));
        f.Objects["2.0.0/manifest.json"][0] ^= 1;
        await Assert.ThrowsAsync<CryptographicException>(() => new UpdatePreparation(f.Source, f.PublicKey).CheckAsync(new(1, 0, 0)));
        Assert.Empty(Directory.GetFiles(f.Cache, "*.part", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task FullInstallerFallbackAndStateContainNoPresignedUrls()
    {
        using var f = new PresignedUpdateFixture();
        var offer = f.Publish(("client", "file.dll", "data"));
        var installer = Encoding.UTF8.GetBytes("installer"); f.Objects["2.0.0/installer.exe"] = installer;
        offer = f.Sign(offer.Manifest with { MinUpdaterVersion = "9.0.0", FullInstaller = new(installer.Length, Hash(installer), "2.0.0/installer.exe") });
        var engine = new UpdatePreparation(f.Source, f.PublicKey);
        var checkedOffer = (await engine.CheckAsync(new(1, 0, 0)))!;
        var prepared = await engine.PrepareAsync(checkedOffer, new Dictionary<string, string>(), f.Cache);
        Assert.True(prepared.FullInstaller); Assert.Equal(installer, File.ReadAllBytes(Path.Combine(prepared.Directory, "installer.exe")));
        using var updates = new SoftwareUpdateViewModel(sourceFactory: () => (f.Source, f.PublicKey), cacheRoot: f.Cache, currentVersion: new(1, 0, 0));
        await updates.InitializeOnStartupAsync(); Assert.True(updates.HasUpdate);
        var state = File.ReadAllText(Path.Combine(f.Cache, "state.json"));
        Assert.DoesNotContain("q-ak", state); Assert.DoesNotContain("q-signature", state); Assert.DoesNotContain("fake-test-id", state);
    }

    [Fact]
    public void ConfigurationSupportsCloudAndLegacySourcesWithoutEnablingAnUnconfiguredFeed()
    {
        var cloud = UpdateConfiguration.CreateSource(new("public-key", null, ApiBaseUrl: "https://updates.example/"));
        using var source = Assert.IsType<PresignedUpdateSource>(cloud.Source);
        var legacy = UpdateConfiguration.CreateSource(new("public-key", "https://legacy.example/"));
        using var oldSource = Assert.IsType<HttpUpdateSource>(legacy.Source);
        Assert.Null(UpdateConfiguration.CreateSource(new("", null, ApiBaseUrl: "https://updates.example/")).Source);
        Assert.Throws<InvalidDataException>(() => UpdateConfiguration.CreateSource(new("public-key", "https://legacy.example/", ApiBaseUrl: "https://updates.example/")));
    }

    [Theory]
    [InlineData("{broken")]
    [InlineData("{\"version\":\"2.0.0\",\"manifest\":\"../manifest.json\",\"signature\":\"2.0.0/manifest.sig\"}")]
    [InlineData("{\"version\":\"2.0.0\",\"manifest\":\"2.0.0/manifest.json\",\"signature\":\"2.0.0/manifest.sig\",\"unknown\":true}")]
    public async Task InvalidApiMetadataFailsWithoutRetriesOrCosAccess(string body)
    {
        using var f = new PresignedUpdateFixture();
        f.ApiOverride = (_, _, _) => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent(body) });
        await Assert.ThrowsAnyAsync<Exception>(() => f.Source.GetLatestAsync(default));
        Assert.Equal(1, f.ApiCalls); Assert.Equal(0, f.CosCalls);
    }

    [Fact]
    public async Task OversizedApiResponseIsNotRetried()
    {
        using var f = new PresignedUpdateFixture();
        f.ApiOverride = (_, _, _) => Task.FromResult<HttpResponseMessage?>(new(HttpStatusCode.OK) { Content = new StringContent(new string('x', 16385)) });
        await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.GetLatestAsync(default)); Assert.Equal(1, f.ApiCalls);
    }

    [Fact]
    public async Task DifferentBackendIdentitiesDoNotShareSuccessfulCheckTimestamp()
    {
        using var first = new PresignedUpdateFixture("https://first.example/");
        using var second = new PresignedUpdateFixture("https://second.example/");
        first.Publish(("client", "file.dll", "data")); second.Publish(("client", "file.dll", "data"));
        using (var updates = new SoftwareUpdateViewModel(sourceFactory: () => (first.Source, first.PublicKey), cacheRoot: first.Cache, currentVersion: new(1, 0, 0)))
            await updates.InitializeOnStartupAsync();
        using (var updates = new SoftwareUpdateViewModel(sourceFactory: () => (second.Source, second.PublicKey), cacheRoot: first.Cache, currentVersion: new(1, 0, 0)))
            await updates.InitializeOnStartupAsync();
        Assert.Equal(1, second.LatestCalls);
        Assert.NotEqual(first.Source.Identity, second.Source.Identity);
    }

    [Fact]
    public async Task ZeroByteCloudFileRemainsVerifiable()
    {
        using var f = new PresignedUpdateFixture();
        var offer = f.Publish(("client", "empty.bin", ""));
        var result = await new UpdatePreparation(f.Source, f.PublicKey).PrepareAsync(offer, new Dictionary<string, string>(), f.Cache);
        Assert.Equal(0, result.DownloadedBytes); Assert.Equal(1, result.DownloadedFiles);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("compressed")]
    [InlineData("oversized")]
    public async Task UnsafeCosResponsesStopImmediately(string mode)
    {
        using var f = new PresignedUpdateFixture();
        f.CosOverride = (_, _, _) =>
        {
            var response = Bytes([]);
            if (mode == "redirect") { response.StatusCode = HttpStatusCode.Redirect; response.Headers.Location = new Uri("https://evil.example/"); }
            if (mode == "compressed") response.Content.Headers.ContentEncoding.Add("gzip");
            if (mode == "oversized") response.Content.Headers.ContentLength = UpdateFormat.MaximumFileBytes + 1;
            return Task.FromResult<HttpResponseMessage?>(response);
        };
        await Assert.ThrowsAsync<UpdateSourceException>(() => f.Source.OpenReadAsync(Key, default));
        Assert.Equal(1, f.CosCalls);
    }

    [Fact]
    public void DevelopmentConfigurationStillSupportsLocalSource()
    {
        using var f = new PresignedUpdateFixture();
        var result = UpdateConfiguration.CreateSource(new(f.PublicKey, null, LocalDirectory: f.Root));
        Assert.IsType<LocalUpdateSource>(result.Source);
    }

    [Fact]
    public async Task ReceivingTheDeclaredLengthDoesNotReconnectAfterTheBodyIsComplete()
    {
        using var f = new PresignedUpdateFixture();
        f.CosOverride = (_, _, _) =>
        {
            var response = Bytes([]);
            response.Content = new StreamContent(new InterruptedStream(Encoding.UTF8.GetBytes("abcdefgh"), 8));
            response.Content.Headers.ContentLength = 8;
            return Task.FromResult<HttpResponseMessage?>(response);
        };
        await using var input = await f.Source.OpenReadAsync(Key, default);
        Assert.Equal("abcdefgh", Encoding.UTF8.GetString(await ReadAsync(input)));
        Assert.Equal(1, f.CosCalls);
    }
}
