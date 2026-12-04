using System.Net;
using System.Net.Http.Headers;

namespace FocusApp.Contracts.Updates;

public sealed partial class PresignedUpdateSource
{
    // A read reconnects at the exact byte already delivered. The update engine still
    // writes its own .part file and validates the complete signed size and SHA-256.
    private sealed class DownloadStream(PresignedUpdateSource owner, string download, CancellationToken openToken) : Stream
    {
        private readonly CancellationTokenSource closed = new();
        private readonly SemaphoreSlim readGate = new(1, 1);
        private HttpResponseMessage? response;
        private Stream? input;
        private long offset;
        private long? total;
        private string? etag;
        private int attempts;
        private int renewals;
        private bool isDisposed;

        public async Task ConnectAsync(CancellationToken token)
        {
            CloseResponse();
            while (true)
            {
                if (++attempts > MaximumAttempts) throw NetworkFailure();
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, openToken, owner.lifetime.Token, closed.Token);
                deadline.CancelAfter(owner.timeout);
                try
                {
                    owner.CheckCooldown();
                    var ticket = await owner.GetTicketAsync(download, deadline.Token).ConfigureAwait(false);
                    if (ticket.ExpiresAtUtc <= owner.clock.GetUtcNow().AddSeconds(5))
                    {
                        if (++renewals > 1) throw InvalidResponse();
                        continue;
                    }
                    using var request = new HttpRequestMessage(HttpMethod.Get, ticket.Url);
                    request.Headers.CacheControl = new() { NoCache = true };
                    request.Headers.AcceptEncoding.Add(new("identity"));
                    if (offset > 0)
                    {
                        request.Headers.Range = new(offset, null);
                        if (etag is not null && EntityTagHeaderValue.TryParse(etag, out var tag) && !tag.IsWeak)
                            request.Headers.IfRange = new(tag);
                    }
                    response = await owner.downloads.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        var expired = ticket.ExpiresAtUtc <= owner.clock.GetUtcNow() ||
                            await IsExpiredAsync(response, deadline.Token).ConfigureAwait(false);
                        CloseResponse();
                        if (expired && renewals++ == 0 && attempts < MaximumAttempts) continue;
                        throw Forbidden();
                    }
                    if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    {
                        var retry = response.Headers.RetryAfter;
                        CloseResponse();
                        await owner.RateLimitedAsync(retry, attempts, token).ConfigureAwait(false);
                        continue;
                    }
                    if (IsTransient(response.StatusCode) && attempts < MaximumAttempts)
                    {
                        CloseResponse();
                        await owner.BackoffAsync(attempts, token).ConfigureAwait(false);
                        continue;
                    }
                    ValidateResponse();
                    input = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested || openToken.IsCancellationRequested ||
                    owner.lifetime.IsCancellationRequested || closed.IsCancellationRequested)
                { CloseResponse(); throw new OperationCanceledException("更新请求已取消。", token); }
                catch (Exception error) when (IsNetworkFailure(error))
                {
                    CloseResponse();
                    if (attempts >= MaximumAttempts) throw NetworkFailure();
                    await owner.BackoffAsync(attempts, token).ConfigureAwait(false);
                }
                catch { CloseResponse(); throw; }
            }
        }

        private void ValidateResponse()
        {
            var current = response!;
            if (current.StatusCode != (offset == 0 ? HttpStatusCode.OK : HttpStatusCode.PartialContent))
                throw current.StatusCode == HttpStatusCode.OK ? InvalidResponse() : Unavailable();
            if (current.Content.Headers.ContentEncoding.Any(e => !e.Equals("identity", StringComparison.OrdinalIgnoreCase)) ||
                current.Content.Headers.ContentLength is not { } length || length < 0 || length > UpdateFormat.MaximumFileBytes)
                throw InvalidResponse();
            var currentTotal = length;
            if (offset > 0)
            {
                var range = current.Content.Headers.ContentRange;
                if (range is null || range.Unit != "bytes" || range.From != offset || range.To is null || range.Length is null ||
                    range.To < range.From || range.To >= range.Length || range.To - range.From + 1 != length ||
                    range.Length > UpdateFormat.MaximumFileBytes) throw InvalidResponse();
                currentTotal = range.Length.Value;
            }
            if (total is { } expected && expected != currentTotal) throw InvalidResponse();
            var currentEtag = current.Headers.ETag?.ToString();
            if (etag is not null && currentEtag != etag) throw InvalidResponse();
            total = currentTotal;
            etag = currentEtag;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, openToken, owner.lifetime.Token, closed.Token);
            await readGate.WaitAsync(linked.Token).ConfigureAwait(false);
            try
            {
                if (buffer.Length == 0 || offset == total) return 0;
                while (true)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    deadline.CancelAfter(owner.timeout);
                    try
                    {
                        var count = await input!.ReadAsync(buffer, deadline.Token).ConfigureAwait(false);
                        if (count == 0 && offset < total) throw new IOException();
                        offset += count;
                        if (offset > total) throw InvalidResponse();
                        return count;
                    }
                    catch (OperationCanceledException) when (linked.IsCancellationRequested)
                    { throw new OperationCanceledException("更新请求已取消。", cancellationToken); }
                    catch (Exception error) when (IsNetworkFailure(error))
                    {
                        CloseResponse();
                        if (attempts >= MaximumAttempts) throw NetworkFailure();
                        await owner.BackoffAsync(attempts, linked.Token).ConfigureAwait(false);
                        await ConnectAsync(linked.Token).ConfigureAwait(false);
                    }
                }
            }
            finally { readGate.Release(); }
        }

        private void CloseResponse() { input?.Dispose(); input = null; response?.Dispose(); response = null; }
        protected override void Dispose(bool disposing)
        {
            if (disposing && !isDisposed) { isDisposed = true; closed.Cancel(); CloseResponse(); }
            base.Dispose(disposing);
        }
        public override bool CanRead => !isDisposed;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
