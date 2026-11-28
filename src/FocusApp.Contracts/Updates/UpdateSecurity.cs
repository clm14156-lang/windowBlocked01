using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FocusApp.Contracts.Updates;

public static partial class UpdateSecurity
{
    public static Version ParseVersion(string value) => value is not null && VersionPattern().IsMatch(value) &&
        Version.TryParse(value, out var version) ? version : throw new InvalidDataException("更新版本号格式无效。");

    public static UpdateManifest Verify(byte[] bytes, byte[] signature, string publicKeyPem)
    {
        if (bytes.Length > UpdateFormat.MaximumManifestBytes || signature.Length > 1024)
            throw new InvalidDataException("更新清单超出大小限制。");
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        if (rsa.KeySize < 3072 || !rsa.VerifyData(bytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new CryptographicException("更新清单签名验证失败。");
        var manifest = JsonSerializer.Deserialize<UpdateManifest>(bytes, UpdateFormat.Json)
            ?? throw new InvalidDataException("更新清单为空。");
        Validate(manifest);
        return manifest;
    }

    public static void Validate(UpdateManifest manifest)
    {
        if (manifest.SchemaVersion != 1 || manifest.Platform != "win-x64" || manifest.Files is not { Length: > 0 and <= 20000 } ||
            manifest.Notes is null || manifest.Notes.Length > 16000)
            throw new InvalidDataException("不支持的更新清单。");
        _ = ParseVersion(manifest.Version);
        _ = ParseVersion(manifest.MinUpdaterVersion);
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null || file.Component is not ("client" or "service"))
                throw new InvalidDataException("未知的更新组件。");
            UpdatePaths.Validate(file.Path);
            ValidateArtifact(file.Size, file.Sha256, file.Download);
            if (!paths.Add(file.Component + "/" + file.Path)) throw new InvalidDataException("更新文件路径重复。");
            total = checked(total + file.Size);
        }
        foreach (var path in paths)
        {
            var parent = path;
            while (parent.LastIndexOf('/') is var slash && slash >= 0)
            {
                parent = parent[..slash];
                if (paths.Contains(parent)) throw new InvalidDataException("更新文件和目录路径冲突。");
            }
        }
        if (total > 32L * 1024 * 1024 * 1024) throw new InvalidDataException("更新文件总量超出限制。");
        if (manifest.FullInstaller is { } installer) ValidateArtifact(installer.Size, installer.Sha256, installer.Download);
    }

    private static void ValidateArtifact(long size, string hash, string download)
    {
        if (size < 0 || size > UpdateFormat.MaximumFileBytes || hash is null || !HashPattern().IsMatch(hash))
            throw new InvalidDataException("更新文件大小或 SHA-256 无效。");
        UpdatePaths.Validate(download);
    }

    public static async Task<bool> MatchesAsync(string path, long size, string sha256, CancellationToken token = default)
    {
        if (!File.Exists(path)) return false;
        try
        {
            UpdatePaths.AssertNoLinks(path);
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
            return stream.Length == size && Convert.ToHexString(await SHA256.HashDataAsync(stream, token))
                .Equals(sha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException) { return false; }
    }

    public static async Task<byte[]> ReadBoundedAsync(Stream stream, int maximum, CancellationToken token)
    {
        using var output = new MemoryStream();
        var buffer = new byte[32768];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (output.Length + count > maximum) throw new InvalidDataException("更新响应超出大小限制。");
            output.Write(buffer, 0, count);
        }
        return output.ToArray();
    }

    [GeneratedRegex(@"\A\d+\.\d+\.\d+\z", RegexOptions.CultureInvariant)] private static partial Regex VersionPattern();
    [GeneratedRegex(@"\A[0-9a-fA-F]{64}\z", RegexOptions.CultureInvariant)] private static partial Regex HashPattern();
}

public static class UpdatePaths
{
    public static void Validate(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 220 || path.Contains('\\') || path.Contains(':') ||
            path.Any(c => c < 32 || "<>\"|?*%#".Contains(c))) throw new InvalidDataException("更新路径无效。");
        foreach (var part in path.Split('/'))
        {
            var stem = part.Split('.')[0].ToUpperInvariant();
            if (part.Length == 0 || part is "." or ".." || part.EndsWith('.') || part.EndsWith(' ') ||
                stem is "CON" or "PRN" or "AUX" or "NUL" ||
                (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '1' and <= '9'))
                throw new InvalidDataException("更新路径包含不支持的名称。");
        }
    }

    public static string Resolve(string root, string relative)
    {
        Validate(relative);
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(prefix, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("更新路径越界。");
        AssertNoLinks(path);
        return path;
    }

    public static void AssertNoLinks(string path)
    {
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if ((File.Exists(current) || Directory.Exists(current)) &&
                (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("更新路径不允许目录链接或重解析点。");
        }
    }
}
