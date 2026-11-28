namespace FocusApp.Contracts.Updates;

public sealed record UpdateFile(string Component, string Path, long Size, string Sha256, string Download);
public sealed record UpdateInstaller(long Size, string Sha256, string Download);
public sealed record UpdateManifest(int SchemaVersion, string Version, string Platform, string MinUpdaterVersion,
    string Notes, UpdateFile[] Files, UpdateInstaller? FullInstaller);
public sealed record UpdateIndex(string Version, string Manifest, string Signature);
public sealed record SignedUpdate(UpdateManifest Manifest, byte[] ManifestBytes, byte[] SignatureBytes);
public sealed record UpdateProgress(int CompletedFiles, int TotalFiles, long DownloadedBytes, long? TotalDownloadBytes = null);
public sealed record PreparedUpdate(string Directory, string Version, int DownloadedFiles, int ReusedFiles,
    long DownloadedBytes, bool FullInstaller);

public interface IUpdateSource
{
    Task<UpdateIndex> GetLatestAsync(CancellationToken cancellationToken);
    Task<Stream> OpenReadAsync(string download, CancellationToken cancellationToken);
}

public static class UpdateFormat
{
    public static readonly Version UpdaterVersion = new(1, 0, 0);
    public const int MaximumManifestBytes = 8 * 1024 * 1024;
    public const long MaximumFileBytes = 8L * 1024 * 1024 * 1024;
    public static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow
    };
}
