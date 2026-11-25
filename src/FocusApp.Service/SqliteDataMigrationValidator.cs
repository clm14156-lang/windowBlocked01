using Microsoft.Data.Sqlite;

namespace FocusApp.Service;

internal static class SqliteDataMigrationValidator
{
    internal sealed record DatabaseCheck(string Path, long SchemaVersion, Dictionary<string, long> Rows);

    // SQLite may recover WAL/create SHM on open. Only open a disposable private
    // verification copy, never the original or the sealed publication candidate.
    internal static List<DatabaseCheck> Validate(string candidate, string verificationDirectory)
    {
        List<SafeDataMigrationFileSystem.ManifestEntry> manifest;
        using (var source = SafeDataMigrationFileSystem.Capture(candidate, readFiles: true, exclusiveFiles: true))
            manifest = SafeDataMigrationFileSystem.CopySnapshot(source, verificationDirectory);
        var results = new List<DatabaseCheck>();
        var databases = new List<(string Path, string Relative)>();
        var header = new byte[16];
        foreach (var file in manifest.Where(item => !item.Directory))
        {
            var path = System.IO.Path.Combine(verificationDirectory, file.Path);
            var databaseExtension = System.IO.Path.GetExtension(file.Path).Equals(".db", StringComparison.OrdinalIgnoreCase) ||
                System.IO.Path.GetExtension(file.Path).Equals(".sqlite", StringComparison.OrdinalIgnoreCase);
            using (var input = File.OpenRead(path))
            {
                var read = input.Read(header);
                var sqliteHeader = read == 16 && header.AsSpan().SequenceEqual("SQLite format 3\0"u8);
                if (!databaseExtension && !sqliteHeader) continue;
                if (!sqliteHeader) throw new IOException($"数据库为空或格式无效，原件已保留：{file.Path}");
            }
            databases.Add((path, file.Path));
        }
        // Opening a main database can checkpoint/remove this verification copy's
        // WAL/SHM. Finish discovering every file before any SQLite connection opens.
        foreach (var database in databases) results.Add(Check(database.Path, database.Relative));
        // No pooling: the verification process must release every native connection.
        SafeDataMigrationFileSystem.VerifyManifest(candidate, manifest);
        return results;
    }

    private static DatabaseCheck Check(string path, string relative)
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false,
                Cache = SqliteCacheMode.Private, DefaultTimeout = 5
            }.ToString());
            connection.Open();
            using (var settings = connection.CreateCommand())
            {
                settings.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA query_only=ON;";
                settings.ExecuteNonQuery();
            }
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA integrity_check;";
                using var reader = command.ExecuteReader();
                if (!reader.Read() || reader.GetString(0) != "ok" || reader.Read())
                    throw new IOException($"SQLite 完整性检查失败，原件已保留：{relative}");
            }
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA foreign_key_check;";
                using var reader = command.ExecuteReader();
                if (reader.Read()) throw new IOException($"SQLite 外键检查失败，原件已保留：{relative}");
            }
            long schema;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = "PRAGMA user_version;";
                schema = Convert.ToInt64(command.ExecuteScalar());
            }
            var rows = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var table in new[] { "targets", "tasks", "subtasks", "focus_sessions", "focus_sync_remote" })
            {
                using var exists = connection.CreateCommand();
                exists.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name=$name;";
                exists.Parameters.AddWithValue("$name", table);
                if (Convert.ToInt64(exists.ExecuteScalar()) == 0) continue;
                using var count = connection.CreateCommand();
                count.CommandText = $"SELECT count(*) FROM \"{table}\";";
                rows.Add(table, Convert.ToInt64(count.ExecuteScalar()));
            }
            return new DatabaseCheck(relative, schema, rows);
        }
        catch (SqliteException error)
        {
            throw new IOException($"无法验证 SQLite 数据库，原件已保留：{relative}（SQLite {error.SqliteErrorCode}）", error);
        }
    }
}
