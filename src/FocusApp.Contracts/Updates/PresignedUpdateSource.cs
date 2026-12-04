using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Xml;

namespace FocusApp.Contracts.Updates;

public sealed class UpdateSourceException(string message, TimeSpan? retryAfter = null) : InvalidOperationException(message)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

// This adapter owns no account credentials. Tickets live only in the active download session.
public sealed partial class PresignedUpdateSource : IUpdateSource, IDisposable
{
    internal const string DownloadHost = "yinianshiguang-download-1258833567.cos.ap-chengdu.myqcloud.com";
    internal const string ObjectPrefix = "updates/stable/win-x64/";
    internal const int MaximumAttempts = 3;
    private static readonly TimeSpan MaximumAutomaticWait = TimeSpan.FromSeconds(30);
    private readonly Uri root;
    private readonly HttpClient api;
    private readonly HttpClient downloads;
    private readonly TimeProvider clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object cooldownGate = new();
    private DateTimeOffset retryNotBefore;
    private bool disposed;
    public string Identity => "presigned:" + root.AbsoluteUri + "|" + DownloadHost + "/" + ObjectPrefix;

    public PresignedUpdateSource(Uri apiBaseAddress) : this(apiBaseAddress, NewHandler(), NewHandler(),
        TimeProvider.System, static (duration, token) => Task.Delay(duration, token)) { }

    internal PresignedUpdateSource(Uri apiBaseAddress, HttpMessageHandler apiHandler, HttpMessageHandler downloadHandler,
        TimeProvider clock, Func<TimeSpan, CancellationToken, Task> delay, TimeSpan? timeout = null)
    {
        ValidateApiAddress(apiBaseAddress);
        root = apiBaseAddress;
        this.clock = clock;
        this.delay = delay;
        this.timeout = timeout ?? TimeSpan.FromSeconds(30);
        api = new(apiHandler) { Timeout = Timeout.InfiniteTimeSpan };
        downloads = new(downloadHandler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    private static HttpClientHandler NewHandler() => new()
    { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None };

    internal static void ValidateApiAddress(Uri address)
    {
        var allowed = address.IsAbsoluteUri && address.Scheme == Uri.UriSchemeHttps;
#if !FOCUSTIME_PRODUCTION
        allowed |= address.IsAbsoluteUri && address.Scheme == Uri.UriSchemeHttp && address.IsLoopback;
#endif
        if (!allowed || address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0 ||
            !address.AbsolutePath.EndsWith('/'))
            throw new ArgumentException("更新接口需要以 / 结尾的 HTTPS 地址。", nameof(address));
    }

    public async Task<UpdateIndex> GetLatestAsync(CancellationToken cancellationToken)
    {
        var index = await ReadApiAsync<UpdateIndex>("latest?platform=win-x64&channel=stable", null, cancellationToken).ConfigureAwait(false);
        _ = UpdateSecurity.ParseVersion(index.Version);
        if (index.Manifest != index.Version + "/manifest.json" || index.Signature != index.Version + "/manifest.sig")
            throw InvalidResponse();
        return index;
    }

    public async Task<Stream> OpenReadAsync(string download, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        UpdatePaths.Validate(download);
        _ = UpdateSecurity.ParseVersion(download.Split('/')[0]);
        var stream = new DownloadStream(this, download, cancellationToken);
        try { await stream.ConnectAsync(cancellationToken).ConfigureAwait(false); return stream; }
        catch { await stream.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private sealed record Ticket(string Url, DateTimeOffset ExpiresAtUtc);

    private async Task<Ticket> GetTicketAsync(string download, CancellationToken token)
    {
        var ticket = await ReadApiAsync<Ticket>("download-url", new { download, platform = "win-x64", channel = "stable" }, token).ConfigureAwait(false);
        try
        {
            if (!Uri.TryCreate(ticket.Url, UriKind.Absolute, out var url) || url.Scheme != Uri.UriSchemeHttps ||
                url.Host != DownloadHost || url.Port != 443 || url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
                url.AbsolutePath != "/" + ObjectPrefix + string.Join('/', download.Split('/').Select(Uri.EscapeDataString)))
                throw InvalidResponse();
            var query = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in url.Query.TrimStart('?').Split('&'))
            {
                var pair = part.Split('=', 2);
                if (pair.Length != 2 || !query.TryAdd(Uri.UnescapeDataString(pair[0]), Uri.UnescapeDataString(pair[1])))
                    throw InvalidResponse();
            }
            if (query.Count != 7 || query.GetValueOrDefault("q-sign-algorithm") != "sha1" ||
                query.GetValueOrDefault("q-header-list") != "host" || query.GetValueOrDefault("q-url-param-list") != "" ||
                query.GetValueOrDefault("q-key-time") != query.GetValueOrDefault("q-sign-time") ||
                query.GetValueOrDefault("q-ak") is not { Length: > 0 and <= 128 } ||
                query.GetValueOrDefault("q-signature") is not { Length: 40 } signature || !signature.All(Uri.IsHexDigit))
                throw InvalidResponse();
            var times = query["q-sign-time"].Split(';');
            if (times.Length != 2 || !long.TryParse(times[0], NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                !long.TryParse(times[1], NumberStyles.None, CultureInfo.InvariantCulture, out var end) || end - start != 600 ||
                ticket.ExpiresAtUtc != DateTimeOffset.FromUnixTimeSeconds(end)) throw InvalidResponse();
            return ticket;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        { throw InvalidResponse(); }
    }

    private async Task<T> ReadApiAsync<T>(string path, object? body, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        CheckCooldown();
        for (var attempt = 1; ; attempt++)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
            deadline.CancelAfter(timeout);
            try
            {
                using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post,
                    new Uri(root, "api/v1/client-updates/" + path));
                request.Headers.CacheControl = new() { NoCache = true, NoStore = true };
                request.Headers.Accept.Add(new("application/json"));
                if (body is not null) request.Content = JsonContent.Create(body, options: UpdateFormat.Json);
                using var response = await api.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    await RateLimitedAsync(response.Headers.RetryAfter, attempt, token).ConfigureAwait(false);
                    continue;
                }
                if (IsTransient(response.StatusCode) && attempt < MaximumAttempts)
                { await BackoffAsync(attempt, token).ConfigureAwait(false); continue; }
                if (response.StatusCode == HttpStatusCode.Forbidden) throw Forbidden();
                if (response.StatusCode != HttpStatusCode.OK) throw Unavailable();
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                var bytes = await UpdateSecurity.ReadBoundedAsync(stream, 16384, deadline.Token).ConfigureAwait(false);
                return JsonSerializer.Deserialize<T>(bytes, UpdateFormat.Json) ?? throw InvalidResponse();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested || lifetime.IsCancellationRequested)
            { throw new OperationCanceledException("更新请求已取消。", token); }
            catch (Exception error) when (IsNetworkFailure(error))
            {
                if (attempt >= MaximumAttempts) throw NetworkFailure();
                await BackoffAsync(attempt, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is JsonException or InvalidDataException)
            { throw InvalidResponse(); }
        }
    }

    private void CheckCooldown()
    {
        lock (cooldownGate)
            if (retryNotBefore > clock.GetUtcNow()) throw RateLimit(retryNotBefore - clock.GetUtcNow());
    }

    private async Task RateLimitedAsync(RetryConditionHeaderValue? header, int attempt, CancellationToken token)
    {
        var wait = header?.Delta ?? (header?.Date - clock.GetUtcNow()) ?? TimeSpan.FromSeconds(attempt);
        if (wait < TimeSpan.FromSeconds(1)) wait = TimeSpan.FromSeconds(1);
        lock (cooldownGate)
        {
            var now = clock.GetUtcNow();
            var next = wait > DateTimeOffset.MaxValue - now ? DateTimeOffset.MaxValue : now + wait;
            if (next > retryNotBefore) retryNotBefore = next;
        }
        if (attempt >= MaximumAttempts || wait > MaximumAutomaticWait) throw RateLimit(wait);
        await PauseAsync(wait, token).ConfigureAwait(false);
    }

    private Task BackoffAsync(int attempt, CancellationToken token) => PauseAsync(TimeSpan.FromSeconds(Math.Min(attempt, 2)), token);
    private async Task PauseAsync(TimeSpan wait, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        try { await delay(wait, linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw new OperationCanceledException("更新请求已取消。", token); }
    }

    private static bool IsTransient(HttpStatusCode status) => status is HttpStatusCode.RequestTimeout or
        HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
    private static bool IsNetworkFailure(Exception error) => error is HttpRequestException or OperationCanceledException or IOException;
    private static UpdateSourceException InvalidResponse() => new("更新服务返回的数据无效，请稍后重试。");
    private static UpdateSourceException NetworkFailure() => new("更新下载连接中断或超时，请稍后重试。");
    private static UpdateSourceException Unavailable() => new("更新服务暂时不可用，请稍后重试。");
    private static UpdateSourceException Forbidden() => new("更新下载暂时被暂停，请稍后重试。");
    private static UpdateSourceException RateLimit(TimeSpan wait) => new("更新请求较频繁，请稍后重试。", wait);

    private static async Task<bool> IsExpiredAsync(HttpResponseMessage response, CancellationToken token)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var bytes = await UpdateSecurity.ReadBoundedAsync(stream, 8192, token).ConfigureAwait(false);
            using var xml = XmlReader.Create(new MemoryStream(bytes), new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 8192 });
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Message" &&
                    xml.ReadElementContentAsString().Contains("expired", StringComparison.OrdinalIgnoreCase)) return true;
        }
        catch (Exception error) when (error is XmlException or InvalidDataException or IOException or HttpRequestException) { }
        return false;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        api.Dispose(); downloads.Dispose();
        lifetime.Dispose();
    }
}
