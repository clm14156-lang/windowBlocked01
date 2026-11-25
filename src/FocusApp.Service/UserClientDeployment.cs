using System.Security.Principal;

namespace FocusApp.Service;

internal static class UserClientDeployment
{
    internal const string Command = "--user-client-deployment";
    private const string ClientDirectory = "FocusTime.Client";
    private const string ManifestName = "FocusTime.InstallManifest.txt";

    internal static int Run(string[] arguments)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.IsSystem || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 50;
        return Deploy(arguments);
    }

    internal static int Deploy(string[] arguments)
    {
        if (arguments is not [var action, var path, var source, var transaction] || !Guid.TryParseExact(transaction, "N", out _)) return 51;

        try
        {
            var root = Path.GetFullPath(path);
            if (Path.GetPathRoot(root) == root) return 51;
            var client = Path.Combine(root, ClientDirectory);
            if (action == "Uninstall" && !Directory.Exists(client)) return 0;
            CheckPath(root);
            var stage = Path.Combine(root, $".FocusTime-stage-{transaction}");
            var backup = Path.Combine(root, $".FocusTime-backup-{transaction}");
            CheckPath(client);
            CheckPath(stage);
            CheckPath(backup);

            switch (action)
            {
                case "Prepare":
                    if (Directory.Exists(client) && !File.Exists(Path.Combine(client, ManifestName))) return 52;
                    Directory.CreateDirectory(root);
                    if (Directory.Exists(stage) || Directory.Exists(backup)) return 52;
                    try
                    {
                        CopyPayload(source, stage);
                        if (Directory.Exists(client)) PreserveOtherFiles(client, stage);
                    }
                    catch { DeleteTransactionDirectory(stage); throw; }
                    break;
                case "Apply":
                    if (!Directory.Exists(stage) || Directory.Exists(backup)) return 52;
                    if (Directory.Exists(client)) Directory.Move(client, backup);
                    try { Directory.Move(stage, client); }
                    catch
                    {
                        if (Directory.Exists(backup)) Directory.Move(backup, client);
                        throw;
                    }
                    break;
                case "Rollback":
                    DeleteTransactionDirectory(client);
                    if (Directory.Exists(backup)) Directory.Move(backup, client);
                    break;
                case "Commit":
                    DeleteTransactionDirectory(backup);
                    break;
                case "Discard":
                    DeleteTransactionDirectory(stage);
                    break;
                case "Uninstall":
                    if (!Directory.Exists(client)) break;
                    foreach (var relative in ReadManifest(source).Append(ManifestName))
                    {
                        var file = Path.Combine(client, relative);
                        CheckPath(file);
                        if (File.Exists(file)) File.Delete(file);
                        RemoveEmptyParents(Path.GetDirectoryName(file)!, client);
                    }
                    break;
                default:
                    return 51;
            }
            return 0;
        }
        catch (UnauthorizedAccessException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 53;
        }
        catch (IOException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return (exception.HResult & 0xffff) is 39 or 112 ? 54 : 55;
        }
    }

    private static IEnumerable<string> ReadManifest(string root)
    {
        foreach (var name in File.ReadLines(Path.Combine(root, ManifestName)))
        {
            if (string.IsNullOrWhiteSpace(name) || Path.IsPathRooted(name) || name.Contains(':') ||
                name.Replace('/', '\\').Split('\\').Any(part => part.Length == 0 || part.EndsWith('.') || part.EndsWith(' ')))
                throw new IOException("The client file manifest contains an invalid path.");
            yield return name;
        }
    }

    private static void CopyPayload(string source, string stage)
    {
        Directory.CreateDirectory(stage);
        foreach (var relative in ReadManifest(source).Append(ManifestName))
        {
            var destination = Path.Combine(stage, relative);
            CheckPath(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(source, relative), destination);
        }
    }

    private static void PreserveOtherFiles(string client, string stage)
    {
        var managed = ReadManifest(client).Append(ManifestName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pending = new Queue<string>();
        pending.Enqueue(client);
        while (pending.TryDequeue(out var directory))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
            {
                CheckPath(entry);
                var relative = Path.GetRelativePath(client, entry);
                var destination = Path.Combine(stage, relative);
                if (Directory.Exists(entry))
                {
                    Directory.CreateDirectory(destination);
                    pending.Enqueue(entry);
                    continue;
                }
                if (managed.Contains(relative)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(entry, destination);
            }
        }
    }

    private static void RemoveEmptyParents(string directory, string root)
    {
        while (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
            if (directory == root) break;
            directory = Path.GetDirectoryName(directory)!;
        }
    }

    private static void DeleteTransactionDirectory(string directory)
    {
        CheckPath(directory);
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    private static void CheckPath(string path)
    {
        if (Path.GetDirectoryName(path) is { } parent) CheckPath(parent);
        try
        {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Client deployment path contains a reparse point: {path}");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
    }
}
