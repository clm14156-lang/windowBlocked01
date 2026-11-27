using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace FocusApp.Service;

// Installer maintenance only. Runtime verification never merges an administrator override.
internal static class MembershipTrustDeployment
{
    internal const int Conflict = 41;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { PropertyNameCaseInsensitive = true };
    private const string FileName = "entitlement-trust.json";
    private const string JournalName = "membership-trust-state.json";
    private sealed record Journal(string BackupName, string BeforeHash, string AfterHash);

    internal static MembershipTrust.TrustKey RequiredKey(MembershipTrust.TrustFile config)
    {
        Validate(config);
        if (!Uri.TryCreate(config.ApiBaseUrl, UriKind.Absolute, out var api) ||
            (api.Scheme != "https" && (api.Scheme != "http" || !api.IsLoopback)) ||
            api.UserInfo.Length != 0 || api.Query.Length != 0 || api.Fragment.Length != 0 || !api.AbsoluteUri.EndsWith('/'))
            throw new InvalidOperationException("安装包会员 API 地址无效。");
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(api.AbsoluteUri))).ToLowerInvariant();
        return config.Keys.SingleOrDefault(x => x.ApiScope == scope && x.KeyId == config.RequiredKeyId)
            ?? throw new InvalidOperationException("安装包 API 地址与会员公钥不匹配。");
    }

    internal static void Validate(MembershipTrust.TrustFile config)
    {
        if (config.Keys is not { Length: <= 128 } ||
            config.Keys.Select(x => x is null ? "" : x.ApiScope + ":" + x.KeyId).Distinct(StringComparer.Ordinal).Count() != config.Keys.Length)
            throw new InvalidOperationException("会员信任配置包含重复或过多公钥。");
        foreach (var key in config.Keys)
        {
            if (key is null || key.ApiScope is not { Length: 64 } || key.ApiScope.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) || key.Algorithm != "RS256")
                throw new InvalidOperationException("会员公钥作用域或算法无效。");
            var bytes = Convert.FromBase64String(key.SubjectPublicKeyInfo);
            if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() != key.KeyId)
                throw new InvalidOperationException("会员公钥指纹不匹配。");
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(bytes, out var consumed);
            if (consumed != bytes.Length || rsa.KeySize < 2048) throw new InvalidOperationException("会员 RSA 公钥无效。");
        }
    }

    private static void AssertDirectory(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory ||
            !MembershipTrust.Protected(new DirectoryInfo(path).GetAccessControl()))
            throw new UnauthorizedAccessException("会员信任维护目录不受保护。");
    }

    private static byte[] ReadProtected(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            new FileInfo(path).Length > 262144 || !MembershipTrust.Protected(new FileInfo(path).GetAccessControl()))
            throw new UnauthorizedAccessException("会员信任维护文件不受保护。");
        // Reject hard links as well as reparse points before reading or replacing a privileged file.
        using var handle = SafeDataMigrationFileSystem.Open(path, directory: false, readData: true);
        return File.ReadAllBytes(path);
    }

    private static MembershipTrust.TrustFile ReadConfig(byte[] bytes)
    {
        // Windows PowerShell 5.1 writes UTF-8 BOMs; match runtime File.ReadAllText decoding.
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var config = JsonSerializer.Deserialize<MembershipTrust.TrustFile>(reader.ReadToEnd(), JsonOptions) ?? throw new JsonException();
        Validate(config);
        return config;
    }

    internal static bool Check(string root, MembershipTrust.TrustFile package)
    {
        var required = RequiredKey(package);
        // A missing root uses the package's embedded trust; an existing root is always authoritative.
        try { _ = File.GetAttributes(root); }
        catch (DirectoryNotFoundException) { return true; }
        catch (FileNotFoundException) { return true; }
        AssertDirectory(root);
        var config = ReadConfig(ReadProtected(Path.Combine(root, FileName)));
        return config.Keys.Any(x => x == required);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void WriteProtectedNew(string path, byte[] bytes)
    {
        using var stream = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            4096, FileOptions.WriteThrough, ServiceDataDirectory.CreateFileSecurity());
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    internal static void Update(string root, string transaction, MembershipTrust.TrustFile package)
    {
        var required = RequiredKey(package);
        AssertDirectory(transaction);
        if (Check(root, package)) return;
        var target = Path.Combine(root, FileName);
        var original = ReadProtected(target);
        var config = ReadConfig(original);
        if (config.Keys.Length >= 128) throw new InvalidOperationException("会员信任列表已满，请由管理员检查。");
        var replacement = JsonSerializer.SerializeToUtf8Bytes(config with { Keys = [.. config.Keys, required] }, JsonOptions);
        var journal = new Journal("entitlement-trust.backup-" + Guid.NewGuid().ToString("N") + ".json", Hash(original), Hash(replacement));
        var journalPath = Path.Combine(transaction, JournalName);
        if (File.Exists(journalPath)) throw new InvalidOperationException("会员信任迁移尚未结束，请先回滚原安装事务。");
        // Journal before replacement: cancellation/crash recovery can distinguish pre- and post-write states.
        WriteProtectedNew(journalPath, JsonSerializer.SerializeToUtf8Bytes(journal, JsonOptions));
        var temporary = Path.Combine(root, "entitlement-trust.new-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            WriteProtectedNew(temporary, replacement);
            if (Hash(ReadProtected(target)) != journal.BeforeHash) throw new IOException("会员信任配置在迁移期间发生变化。");
            File.Replace(temporary, target, Path.Combine(root, journal.BackupName));
            if (!Check(root, package)) throw new IOException("会员信任迁移校验失败。");
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static void Rollback(string root, string transaction)
    {
        AssertDirectory(transaction);
        var journalPath = Path.Combine(transaction, JournalName);
        if (!File.Exists(journalPath)) return;
        var journal = JsonSerializer.Deserialize<Journal>(ReadProtected(journalPath), JsonOptions) ?? throw new JsonException();
        if (!System.Text.RegularExpressions.Regex.IsMatch(journal.BackupName, "^entitlement-trust\\.backup-[a-f0-9]{32}\\.json$"))
            throw new InvalidOperationException("会员信任备份路径无效。");
        AssertDirectory(root);
        var target = Path.Combine(root, FileName);
        var hash = Hash(ReadProtected(target));
        if (hash == journal.BeforeHash) return;
        if (hash != journal.AfterHash) throw new IOException("会员信任配置已被其他管理员修改，未覆盖其变更。");
        var backup = Path.Combine(root, journal.BackupName);
        if (Hash(ReadProtected(backup)) != journal.BeforeHash) throw new IOException("会员信任备份校验失败。");
        File.Replace(backup, target, null);
    }

    internal static int Run(string[] args)
    {
        try
        {
            var config = MembershipTrust.BundledConfiguration;
            var required = RequiredKey(config);
            if (args is ["validate", var api, var kid, var hash])
            {
                if (config.ApiBaseUrl != api || required.KeyId != kid || MembershipTrust.BundledConfigurationHash != hash)
                    throw new InvalidOperationException("发布产物包含旧的 API 或公钥配置，请重新编译。");
            }
            else
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) throw new UnauthorizedAccessException("请以管理员身份维护会员信任配置。");
                var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FocusTime.ServerTrust");
                using var pins = SafeDataMigrationFileSystem.PinAncestors(root);
                if (args is ["rollback", var rollbackTransaction]) Rollback(root, rollbackTransaction);
                else if (args is ["update", var transaction]) Update(root, transaction, config);
                else if (args is ["check"])
                {
                    if (!Check(root, config))
                    {
                        Console.WriteLine($"FOCUSTIME_MEMBERSHIP_TRUST_CONFLICT: {config.ApiBaseUrl} | {required.KeyId}");
                        return Conflict;
                    }
                }
                else throw new ArgumentException("会员信任维护参数无效。");
            }
            Console.WriteLine("FOCUSTIME_MEMBERSHIP_TRUST_OK");
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException or CryptographicException)
        {
            Console.WriteLine("FOCUSTIME_MEMBERSHIP_TRUST_ERROR: " + error.Message);
            return 42;
        }
    }
}
