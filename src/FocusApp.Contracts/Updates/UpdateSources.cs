using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FocusApp.Contracts.Updates;

public sealed class LocalUpdateSource : IUpdateSource
{
    private readonly string root;
    public string Identity => "local:" + root;
    public LocalUpdateSource(string directory)
    {
        root = Path.GetFullPath(directory);
        UpdatePaths.AssertNoLinks(root);
    }
    public async Task<UpdateIndex> GetLatestAsync(CancellationToken cancellationToken)
    {
        await using var stream = await OpenReadAsync("latest.json", cancellationToken);
        return JsonSerializer.Deserialize<UpdateIndex>(await UpdateSecurity.ReadBoundedAsync(stream, 16384, cancellationToken), UpdateFormat.Json)
            ?? throw new InvalidDataException("没有可用的更新索引。");
    }
    public Task<Stream> OpenReadAsync(string download, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<Stream>(new FileStream(UpdatePaths.Resolve(root, download), FileMode.Open, FileAccess.Read,
            FileShare.Read, 131072, true));
    }
}

// Wire-specific API responses belong in this adapter; the update engine only sees IUpdateSource.
public sealed class HttpUpdateSource : IUpdateSource, IDisposable
{
    private readonly Uri root;
    public string Identity => root.AbsoluteUri;
    private readonly HttpClient client;
    public HttpUpdateSource(Uri baseAddress)
    {
        if (!baseAddress.IsAbsoluteUri || baseAddress.Scheme != "https" || baseAddress.UserInfo.Length != 0 ||
            baseAddress.Query.Length != 0 || baseAddress.Fragment.Length != 0 || !baseAddress.AbsolutePath.EndsWith('/'))
            throw new ArgumentException("更新服务地址必须是以 / 结尾的 HTTPS 地址。", nameof(baseAddress));
        root = baseAddress;
        client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };
    }
    public async Task<UpdateIndex> GetLatestAsync(CancellationToken cancellationToken)
    {
        await using var stream = await OpenReadAsync("latest.json", cancellationToken);
        return JsonSerializer.Deserialize<UpdateIndex>(await UpdateSecurity.ReadBoundedAsync(stream, 16384, cancellationToken), UpdateFormat.Json)
            ?? throw new InvalidDataException("没有可用的更新索引。");
    }
    public async Task<Stream> OpenReadAsync(string download, CancellationToken cancellationToken)
    {
        UpdatePaths.Validate(download);
        var uri = new Uri(root, string.Join('/', download.Split('/').Select(Uri.EscapeDataString)));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.CacheControl = new() { NoCache = true };
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        try
        {
            if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException($"更新下载失败：HTTP {(int)response.StatusCode}。");
            return new ResponseStream(await response.Content.ReadAsStreamAsync(cancellationToken), response);
        }
        catch { response.Dispose(); throw; }
    }
    public void Dispose() => client.Dispose();

    private sealed class ResponseStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) { inner.Dispose(); response.Dispose(); } base.Dispose(disposing); }
    }
}
