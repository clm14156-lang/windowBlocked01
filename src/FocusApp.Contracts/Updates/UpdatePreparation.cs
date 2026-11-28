using System.Security.Cryptography;

namespace FocusApp.Contracts.Updates;

public sealed class UpdatePreparation(IUpdateSource source, string publicKeyPem)
{
    public async Task<SignedUpdate?> CheckAsync(Version installedVersion, CancellationToken token = default)
    {
        var index = await source.GetLatestAsync(token);
        _ = UpdateSecurity.ParseVersion(index.Version);
        await using var data = await source.OpenReadAsync(index.Manifest, token);
        var bytes = await UpdateSecurity.ReadBoundedAsync(data, UpdateFormat.MaximumManifestBytes, token);
        await using var signature = await source.OpenReadAsync(index.Signature, token);
        var sig = await UpdateSecurity.ReadBoundedAsync(signature, 1024, token);
        var manifest = UpdateSecurity.Verify(bytes, sig, publicKeyPem);
        if (manifest.Version != index.Version) throw new InvalidDataException("更新索引与签名版本不一致。");
        return UpdateSecurity.ParseVersion(manifest.Version) <= installedVersion ? null : new(manifest, bytes, sig);
    }

    public async Task<PreparedUpdate> PrepareAsync(SignedUpdate offer, IReadOnlyDictionary<string, string> installedRoots,
        string cacheRoot, bool fullInstaller = false, IProgress<UpdateProgress>? progress = null, CancellationToken token = default)
    {
        // SignedUpdate is an input boundary too; never trust a caller-created model or stale mutable arrays.
        var manifest = UpdateSecurity.Verify(offer.ManifestBytes, offer.SignatureBytes, publicKeyPem);
        fullInstaller |= UpdateSecurity.ParseVersion(manifest.MinUpdaterVersion) > UpdateFormat.UpdaterVersion;
        var stage = UpdatePaths.Resolve(cacheRoot, "staging/" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        await File.WriteAllBytesAsync(Path.Combine(stage, "manifest.json"), offer.ManifestBytes, token);
        await File.WriteAllBytesAsync(Path.Combine(stage, "manifest.sig"), offer.SignatureBytes, token);
        var downloaded = 0;
        var reused = 0;
        long bytes = 0;
        long totalDownloadBytes = 0;
        var plannedInstalled = new Dictionary<string, string>();
        var plannedHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pendingDownloads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var totalFiles = fullInstaller ? 1 : manifest.Files.Length;
        if (fullInstaller)
        {
            var installer = manifest.FullInstaller ?? throw new InvalidDataException("此版本需要完整安装包，但发布清单未提供。");
            await PlanBlobAsync(installer.Size, installer.Sha256);
        }
        else
        {
            foreach (var file in manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                var installed = installedRoots.TryGetValue(file.Component, out var root) ? UpdatePaths.Resolve(root, file.Path) : null;
                if (installed is not null && await UpdateSecurity.MatchesAsync(installed, file.Size, file.Sha256, token))
                    plannedInstalled.Add(file.Component + "/" + file.Path, installed);
                else await PlanBlobAsync(file.Size, file.Sha256);
            }
        }
        progress?.Report(new(0, totalFiles, 0, totalDownloadBytes));
        if (fullInstaller)
        {
            var installer = manifest.FullInstaller ?? throw new InvalidDataException("此版本需要完整安装包，但发布清单未提供。");
            var blob = await GetBlobAsync(installer.Download, installer.Size, installer.Sha256);
            File.Copy(blob, Path.Combine(stage, "installer.exe"));
            progress?.Report(new(1, 1, bytes, totalDownloadBytes));
        }
        else
        {
            foreach (var file in manifest.Files)
            {
                token.ThrowIfCancellationRequested();
                var target = UpdatePaths.Resolve(stage, "payload/" + file.Component + "/" + file.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                if (plannedInstalled.TryGetValue(file.Component + "/" + file.Path, out var installed))
                {
                    File.Copy(installed, target);
                    if (!await UpdateSecurity.MatchesAsync(target, file.Size, file.Sha256, token))
                        throw new IOException("复用文件在暂存期间发生变化，请重试。");
                    reused++;
                }
                else File.Copy(await GetBlobAsync(file.Download, file.Size, file.Sha256), target);
                progress?.Report(new(downloaded + reused, totalFiles, bytes, totalDownloadBytes));
            }
        }
        var result = new PreparedUpdate(stage, manifest.Version, downloaded, reused, bytes, fullInstaller);
        await File.WriteAllTextAsync(Path.Combine(stage, "preparation.json"),
            System.Text.Json.JsonSerializer.Serialize(result, UpdateFormat.Json), token);
        return result;

        async Task PlanBlobAsync(long size, string hash)
        {
            if (plannedHashes.Add(hash) && !await UpdateSecurity.MatchesAsync(UpdatePaths.Resolve(cacheRoot, "blobs/" + hash.ToLowerInvariant()), size, hash, token))
            {
                pendingDownloads.Add(hash);
                totalDownloadBytes = checked(totalDownloadBytes + size);
            }
        }

        async Task<string> GetBlobAsync(string download, long size, string hash)
        {
            var blob = UpdatePaths.Resolve(cacheRoot, "blobs/" + hash.ToLowerInvariant());
            Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
            if (await UpdateSecurity.MatchesAsync(blob, size, hash, token))
            {
                if (pendingDownloads.Remove(hash)) totalDownloadBytes -= size;
                reused++; return blob;
            }
            // The cache may have changed since planning; keep the byte total
            // accurate without changing any signature/hash verification rules.
            if (pendingDownloads.Add(hash)) totalDownloadBytes = checked(totalDownloadBytes + size);
            var partial = blob + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                await using (var input = await source.OpenReadAsync(download, token))
                await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
                {
                    var buffer = new byte[131072];
                    long written = 0;
                    int count;
                    var lastReport = System.Diagnostics.Stopwatch.StartNew();
                    while ((count = await input.ReadAsync(buffer, token)) > 0)
                    {
                        written += count;
                        if (written > size) throw new InvalidDataException("下载文件超过清单声明大小。");
                        await output.WriteAsync(buffer.AsMemory(0, count), token);
                        if (lastReport.ElapsedMilliseconds >= 100 || written == size)
                        {
                            progress?.Report(new(downloaded + reused, totalFiles, bytes + written, totalDownloadBytes));
                            lastReport.Restart();
                        }
                    }
                }
                if (!await UpdateSecurity.MatchesAsync(partial, size, hash, token)) throw new CryptographicException("下载文件校验失败。");
                File.Move(partial, blob, true);
                pendingDownloads.Remove(hash);
                downloaded++;
                bytes += size;
                return blob;
            }
            finally { if (File.Exists(partial)) File.Delete(partial); }
        }
    }
}
