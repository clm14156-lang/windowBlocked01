using System.IO;
using System.Text.Json;
using FocusApp.Contracts.Updates;

namespace FocusApp.Desktop.Services;

// Only signed metadata and a UTC timestamp are cached. Never persist a trusted
// deserialized manifest or an executable installation command here.
public sealed record SoftwareUpdateState(int SchemaVersion, string SourceIdentity,
    DateTimeOffset LastSuccessfulCheckUtc, byte[]? ManifestBytes, byte[]? SignatureBytes);

public sealed class SoftwareUpdateStateStore(string cacheRoot)
{
    private string StatePath => UpdatePaths.Resolve(cacheRoot, "state.json");

    public async Task<SoftwareUpdateState?> ReadAsync(CancellationToken token)
    {
        if (!File.Exists(StatePath)) return null;
        await using var stream = File.OpenRead(StatePath);
        var bytes = await UpdateSecurity.ReadBoundedAsync(stream, UpdateFormat.MaximumManifestBytes * 2 + 16384, token);
        var state = JsonSerializer.Deserialize<SoftwareUpdateState>(bytes, UpdateFormat.Json);
        if (state is null || state.SchemaVersion != 1 || state.LastSuccessfulCheckUtc.Offset != TimeSpan.Zero ||
            state.LastSuccessfulCheckUtc == default || (state.ManifestBytes is null) != (state.SignatureBytes is null))
            throw new InvalidDataException("更新状态文件无效。");
        return state;
    }

    public async Task WriteAsync(SoftwareUpdateState state, CancellationToken token)
    {
        var path = StatePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(state, UpdateFormat.Json), token);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
