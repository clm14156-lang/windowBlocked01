using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FocusApp.Contracts.Updates;

namespace FocusApp.Tests.Updates;

internal sealed class PresignedUpdateFixture : IDisposable
{
    private static readonly string PrivateKey = RSA.Create(3072).ExportPkcs8PrivateKeyPem();
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "presigned-update-" + Guid.NewGuid().ToString("N"));
    public string Cache => Path.Combine(Root, "cache");
    public string PublicKey { get; }
    public FakeClock Clock { get; } = new();
    public List<TimeSpan> Waits { get; } = [];
    public List<string> DownloadedKeys { get; } = [];
    public List<string?> Ranges { get; } = [];
    public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
    public Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage?>>? ApiOverride;
    public Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage?>>? CosOverride;
    public Func<string, int, object>? TicketOverride;
    public int ApiCalls, CosCalls, TicketCalls, LatestCalls;
    public bool ApiDisposed, CosDisposed;
    public PresignedUpdateSource Source { get; }

    public PresignedUpdateFixture(string endpoint = "https://updates.example/", TimeSpan? timeout = null)
    {
        Directory.CreateDirectory(Root);
        using var rsa = RSA.Create(); rsa.ImportFromPem(PrivateKey); PublicKey = rsa.ExportSubjectPublicKeyInfoPem();
        Source = new(new Uri(endpoint), new Handler(ApiAsync, () => ApiDisposed = true), new Handler(CosAsync, () => CosDisposed = true),
            Clock, (duration, token) => { token.ThrowIfCancellationRequested(); Waits.Add(duration); Clock.Now += duration; return Task.CompletedTask; }, timeout);
        Objects["2.0.0/files/client/file.dll"] = Encoding.UTF8.GetBytes("abcdefgh");
    }

    public object Ticket(string download, DateTimeOffset? issued = null)
    {
        var start = (issued ?? Clock.Now.AddSeconds(TicketCalls)).ToUnixTimeSeconds();
        var time = start + ";" + (start + 600);
        var url = "https://" + PresignedUpdateSource.DownloadHost + "/" + PresignedUpdateSource.ObjectPrefix +
            string.Join('/', download.Split('/').Select(Uri.EscapeDataString)) +
            "?q-sign-algorithm=sha1&q-ak=fake-test-id&q-sign-time=" + time + "&q-key-time=" + time +
            "&q-header-list=host&q-url-param-list=&q-signature=" + new string('a', 40);
        return new { url, expiresAtUtc = DateTimeOffset.FromUnixTimeSeconds(start + 600) };
    }

    private async Task<HttpResponseMessage> ApiAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ApiCalls++;
        if (request.Headers.Authorization is not null || request.Headers.Contains("Cookie")) throw new InvalidOperationException("Credentials sent to update API.");
        if (ApiOverride is { } custom && await custom(request, ApiCalls, token) is { } response) return response;
        if (request.Method == HttpMethod.Get)
        {
            LatestCalls++;
            return Json(new UpdateIndex("2.0.0", "2.0.0/manifest.json", "2.0.0/manifest.sig"));
        }
        TicketCalls++;
        var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token)).RootElement;
        if (body.GetProperty("platform").GetString() != "win-x64" || body.GetProperty("channel").GetString() != "stable")
            throw new InvalidOperationException("Unexpected target.");
        var download = body.GetProperty("download").GetString()!;
        return Json(TicketOverride?.Invoke(download, TicketCalls) ?? Ticket(download));
    }

    private async Task<HttpResponseMessage> CosAsync(HttpRequestMessage request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        CosCalls++;
        var key = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath)[("/" + PresignedUpdateSource.ObjectPrefix).Length..];
        DownloadedKeys.Add(key); Ranges.Add(request.Headers.Range?.ToString());
        if (request.Headers.Authorization is not null || request.Headers.Contains("Cookie")) throw new InvalidOperationException("Credentials forwarded to COS.");
        if (CosOverride is { } custom && await custom(request, CosCalls, token) is { } response) return response;
        return Bytes(Objects[key]);
    }

    public SignedUpdate Publish(params (string Component, string Path, string Contents)[] items)
    {
        var files = items.Select(item =>
        {
            var bytes = Encoding.UTF8.GetBytes(item.Contents);
            var download = $"2.0.0/files/{item.Component}/{item.Path}";
            Objects[download] = bytes;
            return new UpdateFile(item.Component, item.Path, bytes.Length, Hash(bytes), download);
        }).ToArray();
        return Sign(new(1, "2.0.0", "win-x64", "1.0.0", "云端测试更新", files, null));
    }
    public SignedUpdate Sign(UpdateManifest manifest)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, UpdateFormat.Json);
        using var rsa = RSA.Create(); rsa.ImportFromPem(PrivateKey);
        var signature = rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        Objects["2.0.0/manifest.json"] = bytes; Objects["2.0.0/manifest.sig"] = signature;
        return new(manifest, bytes, signature);
    }
    public static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    public static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value, UpdateFormat.Json), Encoding.UTF8, "application/json") };
    public static HttpResponseMessage Bytes(byte[] bytes, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    { Content = new ByteArrayContent(bytes), Headers = { ETag = new EntityTagHeaderValue("\"stable\"") } };
    public static HttpResponseMessage Status(HttpStatusCode status, string message = "") => new(status)
    { Content = new StringContent(message) };
    public void Dispose()
    {
        Source.Dispose();
        var target = Path.GetFullPath(Root);
        var allowed = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        if (!target.StartsWith(allowed, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(target).StartsWith("presigned-update-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unsafe fixture cleanup path.");
        if (Directory.Exists(target)) Directory.Delete(target, true);
    }
    internal sealed class FakeClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    internal sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send, Action dispose) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
        protected override void Dispose(bool disposing) { if (disposing) dispose(); base.Dispose(disposing); }
    }
    internal sealed class InterruptedStream(byte[] bytes, int firstBytes) : MemoryStream(bytes)
    {
        private bool sent;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (sent) throw new IOException("q-ak=fake-test-id&q-signature=do-not-log-this");
            sent = true;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, firstBytes)], cancellationToken);
        }
    }
    internal sealed class StalledStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        { await Task.Delay(Timeout.Infinite, cancellationToken); return 0; }
    }
}
