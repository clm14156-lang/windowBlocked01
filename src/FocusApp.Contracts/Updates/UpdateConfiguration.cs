using System.Text.Json;

namespace FocusApp.Contracts.Updates;

public sealed record UpdateConfiguration(string PublicKeyPem, string? FeedUrl, string? LocalDirectory = null)
{
    public static UpdateConfiguration ReadEmbedded()
    {
        using var stream = typeof(UpdateConfiguration).Assembly.GetManifestResourceStream("FocusApp.Contracts.UpdateTrust.json")
            ?? throw new InvalidDataException("缺少更新信任配置。");
        return JsonSerializer.Deserialize<UpdateConfiguration>(stream, UpdateFormat.Json)
            ?? throw new InvalidDataException("更新信任配置无效。");
    }

    public static (IUpdateSource? Source, string PublicKey) CreateSource()
    {
        var config = ReadEmbedded();
#if !FOCUSTIME_PRODUCTION
        var local = Environment.GetEnvironmentVariable("FOCUSTIME_UPDATE_DIRECTORY") ?? config.LocalDirectory;
        var testKey = Environment.GetEnvironmentVariable("FOCUSTIME_UPDATE_PUBLIC_KEY");
        if (!string.IsNullOrWhiteSpace(local))
            return (new LocalUpdateSource(local), string.IsNullOrWhiteSpace(testKey) ? config.PublicKeyPem : File.ReadAllText(testKey));
#endif
        return string.IsNullOrWhiteSpace(config.FeedUrl) || string.IsNullOrWhiteSpace(config.PublicKeyPem)
            ? (null, config.PublicKeyPem) : (new HttpUpdateSource(new Uri(config.FeedUrl)), config.PublicKeyPem);
    }
}
