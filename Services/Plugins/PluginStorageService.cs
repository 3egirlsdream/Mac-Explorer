using System.Text;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services.Plugins;

public sealed class PluginStorageService
{
    public const long MaxPluginKvBytes = 5L * 1024 * 1024;
    private readonly DatabaseConnectionFactory _database;
    private readonly string _databasePath;
    private readonly object _gate = new();

    public PluginStorageService(string? databasePath = null)
    {
        _databasePath = databasePath ?? RuntimePaths.DatabasePath;
        var dir = Path.GetDirectoryName(_databasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _database = new DatabaseConnectionFactory(_databasePath);
        EnsureSchema();
    }

    private void EnsureSchema()
    {
        using var conn = _database.GetConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS plugin_kv_v1 (
                plugin_id TEXT NOT NULL,
                key TEXT NOT NULL,
                value TEXT NOT NULL,
                updated_at INTEGER NOT NULL,
                PRIMARY KEY (plugin_id, key)
            );
            CREATE TABLE IF NOT EXISTS plugin_state_v1 (
                plugin_id TEXT PRIMARY KEY,
                enabled INTEGER NOT NULL,
                source TEXT NOT NULL,
                sha256 TEXT NOT NULL,
                installed_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS plugin_trials_v1 (
                plugin_id TEXT PRIMARY KEY,
                started_at TEXT NOT NULL,
                expires_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS plugin_authorized_dirs_v1 (
                plugin_id TEXT NOT NULL,
                directory_path TEXT NOT NULL,
                granted_at INTEGER NOT NULL,
                PRIMARY KEY (plugin_id, directory_path)
            );
            CREATE TABLE IF NOT EXISTS app_credentials (
                service TEXT NOT NULL, account TEXT NOT NULL, secret TEXT NOT NULL,
                PRIMARY KEY (service, account)
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public string? GetKv(string pluginId, string key)
    {
        ValidateKey(key);
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM plugin_kv_v1 WHERE plugin_id = $id AND key = $key";
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.Parameters.AddWithValue("$key", key);
            return cmd.ExecuteScalar() as string;
        }
    }

    public void SetKv(string pluginId, string key, string value)
    {
        ValidateKey(key);
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            long existingBytes = 0;
            using (var sizeCmd = conn.CreateCommand())
            {
                sizeCmd.CommandText = "SELECT COALESCE(SUM(LENGTH(CAST(key AS BLOB)) + LENGTH(CAST(value AS BLOB))), 0) FROM plugin_kv_v1 WHERE plugin_id = $id AND key != $key";
                sizeCmd.Parameters.AddWithValue("$id", pluginId);
                sizeCmd.Parameters.AddWithValue("$key", key);
                existingBytes = Convert.ToInt64(sizeCmd.ExecuteScalar() ?? 0L);
            }
            long incomingBytes = Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);
            if (existingBytes + incomingBytes > MaxPluginKvBytes)
                throw new InvalidOperationException("插件存储空间超出 5 MB 配额限制。");

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO plugin_kv_v1(plugin_id, key, value, updated_at)
                VALUES ($id, $key, $value, $now)
                ON CONFLICT(plugin_id, key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$value", value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteKv(string pluginId, string key)
    {
        ValidateKey(key);
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM plugin_kv_v1 WHERE plugin_id = $id AND key = $key";
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.ExecuteNonQuery();
        }
    }

    public string[] ListKvKeys(string pluginId, string? prefix = null)
    {
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            if (string.IsNullOrEmpty(prefix))
            {
                cmd.CommandText = "SELECT key FROM plugin_kv_v1 WHERE plugin_id = $id ORDER BY key";
            }
            else
            {
                cmd.CommandText = "SELECT key FROM plugin_kv_v1 WHERE plugin_id = $id AND key LIKE $prefix ORDER BY key";
                cmd.Parameters.AddWithValue("$prefix", prefix + "%");
            }
            cmd.Parameters.AddWithValue("$id", pluginId);
            var keys = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) keys.Add(reader.GetString(0));
            return keys.ToArray();
        }
    }

    public string? GetSecret(string pluginId, string key)
    {
        ValidateKey(key);
        lock (_gate)
        {
            var store = new DatabaseCredentialStore("plugin:" + pluginId, _databasePath);
            return store.Read(key);
        }
    }

    public void SetSecret(string pluginId, string key, string value)
    {
        ValidateKey(key);
        lock (_gate)
        {
            var store = new DatabaseCredentialStore("plugin:" + pluginId, _databasePath);
            store.Save(key, value);
        }
    }

    public void DeleteSecret(string pluginId, string key)
    {
        ValidateKey(key);
        lock (_gate)
        {
            var store = new DatabaseCredentialStore("plugin:" + pluginId, _databasePath);
            store.Delete(key);
        }
    }

    public void ClearPluginData(string pluginId)
    {
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM plugin_kv_v1 WHERE plugin_id = $id";
                cmd.Parameters.AddWithValue("$id", pluginId);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM plugin_authorized_dirs_v1 WHERE plugin_id = $id";
                cmd.Parameters.AddWithValue("$id", pluginId);
                cmd.ExecuteNonQuery();
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM app_credentials WHERE service = $svc";
                cmd.Parameters.AddWithValue("$svc", "plugin:" + pluginId);
                cmd.ExecuteNonQuery();
            }
        }
    }

    public (bool Enabled, string Source, string Sha256)? GetState(string pluginId)
    {
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT enabled, source, sha256 FROM plugin_state_v1 WHERE plugin_id = $id";
            cmd.Parameters.AddWithValue("$id", pluginId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return (reader.GetInt32(0) != 0, reader.GetString(1), reader.GetString(2));
        }
    }

    public void SaveState(string pluginId, bool enabled, string source, string sha256)
    {
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO plugin_state_v1(plugin_id, enabled, source, sha256, installed_at)
                VALUES ($id, $enabled, $source, $sha256, $now)
                ON CONFLICT(plugin_id) DO UPDATE SET enabled = excluded.enabled, source = excluded.source, sha256 = excluded.sha256;
                """;
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$source", source);
            cmd.Parameters.AddWithValue("$sha256", sha256);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public void DeleteState(string pluginId)
    {
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM plugin_state_v1 WHERE plugin_id = $id";
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.ExecuteNonQuery();
        }
    }

    public PluginTrial GetTrial(string pluginId)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT started_at, expires_at FROM plugin_trials_v1 WHERE plugin_id = $id";
            cmd.Parameters.AddWithValue("$id", pluginId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return new PluginTrial(null, null, now);
            var start = DateTimeOffset.TryParse(reader.GetString(0), out var s) ? s : (DateTimeOffset?)null;
            var end = DateTimeOffset.TryParse(reader.GetString(1), out var e) ? e : (DateTimeOffset?)null;
            return new PluginTrial(start, end, now);
        }
    }

    public PluginTrial StartTrialIfAbsent(string pluginId, int trialDays)
    {
        var existing = GetTrial(pluginId);
        if (existing.StartedAt != null) return existing;
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddDays(Math.Clamp(trialDays, 1, 3650));
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO plugin_trials_v1(plugin_id, started_at, expires_at)
                VALUES ($id, $start, $end);
                """;
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.Parameters.AddWithValue("$start", now.ToString("O"));
            cmd.Parameters.AddWithValue("$end", expires.ToString("O"));
            cmd.ExecuteNonQuery();
        }
        return GetTrial(pluginId);
    }

    public string[] ListAuthorizedDirectories(string pluginId)
    {
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT directory_path FROM plugin_authorized_dirs_v1 WHERE plugin_id = $id ORDER BY granted_at DESC";
            cmd.Parameters.AddWithValue("$id", pluginId);
            var list = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) list.Add(reader.GetString(0));
            return list.ToArray();
        }
    }

    public void AddAuthorizedDirectory(string pluginId, string directoryPath)
    {
        var full = NormalizeDirectory(directoryPath);
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO plugin_authorized_dirs_v1(plugin_id, directory_path, granted_at)
                VALUES ($id, $dir, $now)
                ON CONFLICT(plugin_id, directory_path) DO UPDATE SET granted_at = excluded.granted_at;
                """;
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.Parameters.AddWithValue("$dir", full);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
    }

    public void RemoveAuthorizedDirectory(string pluginId, string directoryPath)
    {
        var full = NormalizeDirectory(directoryPath);
        lock (_gate)
        {
            using var conn = _database.GetConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM plugin_authorized_dirs_v1 WHERE plugin_id = $id AND directory_path = $dir";
            cmd.Parameters.AddWithValue("$id", pluginId);
            cmd.Parameters.AddWithValue("$dir", full);
            cmd.ExecuteNonQuery();
        }
    }

    public bool IsPathWithinAuthorizedDirectories(string pluginId, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath) || !Path.IsPathFullyQualified(candidatePath)) return false;
        var full = NormalizeDirectory(candidatePath);
        var roots = ListAuthorizedDirectories(pluginId);
        foreach (var root in roots)
        {
            if (string.Equals(full, root, StringComparison.Ordinal) ||
                full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string NormalizeDirectory(string path)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static void ValidateKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 256)
            throw new InvalidDataException("存储键名不能为空且不能超过 256 个字符。");
    }
}
