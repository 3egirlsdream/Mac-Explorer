using MacExplorer.Models;
using MacExplorer.Services.Impl;
using Microsoft.Data.Sqlite;

namespace MacExplorer.Indexing;

public class SqliteFileIndex : IFileIndex, IFileIndexWriter, IDisposable
{
    private readonly SqliteConnection _readConnection;
    private SqliteConnection? _writeConnection;
    private readonly string _databasePath;
    private readonly DatabaseConnectionFactory? _connectionFactory;
    private readonly SemaphoreSlim _readLock = new(1, 1);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _disposed;

    public SqliteFileIndex(string databasePath)
    {
        _databasePath = databasePath;
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        _readConnection = OpenAndInitialize(databasePath);
    }

    public SqliteFileIndex(string databasePath, DatabaseConnectionFactory connectionFactory)
    {
        _databasePath = databasePath;
        _connectionFactory = connectionFactory;
        var directory = Path.GetDirectoryName(databasePath);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            Directory.CreateDirectory(directory);

        _readConnection = OpenAndInitialize(databasePath, connectionFactory);
    }

    private SqliteConnection GetReadConnectionLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _readConnection;
    }

    private SqliteConnection GetWriteConnectionLocked()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_writeConnection != null)
            return _writeConnection;

        _writeConnection = _connectionFactory != null
            ? _connectionFactory.GetConnection()
            : OpenDirectConnection(_databasePath);
        return _writeConnection;
    }

    private static SqliteConnection OpenAndInitialize(string dbPath, DatabaseConnectionFactory connectionFactory)
    {
        var conn = connectionFactory.GetConnection();
        try
        {
            SqliteSchema.Initialize(conn);
            return conn;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SQLite init failed: {ex.Message}");
            conn.Close();
            conn.Dispose();

            // This database also owns settings, favorites and history. Preserve it
            // on every initialization failure; an error is not consent to reset it.
            throw;
        }
    }

    private static SqliteConnection OpenDirectConnection(string dbPath)
    {
        var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate");
        try
        {
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "PRAGMA busy_timeout=5000; PRAGMA journal_mode=WAL";
                cmd.ExecuteNonQuery();
            }

            DatabaseSpaceMaintenance.Configure(conn);
            return conn;
        }
        catch
        {
            conn.Close();
            conn.Dispose();
            throw;
        }
    }

    private static SqliteConnection OpenAndInitialize(string dbPath)
    {
        var conn = OpenDirectConnection(dbPath);
        try
        {
            SqliteSchema.Initialize(conn);
            return conn;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"SQLite init failed: {ex.Message}");
            conn.Close();
            conn.Dispose();

            throw;
        }
    }

    // IFileIndex - Read operations

    public async Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string parentPath)
    {
        await _readLock.WaitAsync();
        try
        {
            var conn = GetReadConnectionLocked();
            var entries = new List<FileSystemEntry>();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT path, name, extension, parent_path, size, is_directory,
                       created_at, modified_at, content_type, is_hidden
                FROM files
                WHERE parent_path = @parentPath
                ORDER BY is_directory DESC, name COLLATE NOCASE ASC
                """;
            cmd.Parameters.AddWithValue("@parentPath", parentPath);

            using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                entries.Add(ReadEntry(reader));
            }

            return entries;
        }
        finally
        {
            _readLock.Release();
        }
    }

    public async Task<FileSystemEntry?> GetEntryAsync(string path)
    {
        await _readLock.WaitAsync();
        try
        {
            using var cmd = GetReadConnectionLocked().CreateCommand();
            cmd.CommandText = """
                SELECT path, name, extension, parent_path, size, is_directory,
                       created_at, modified_at, content_type, is_hidden
                FROM files
                WHERE path = @path
                """;
            cmd.Parameters.AddWithValue("@path", path);

            using var reader = await cmd.ExecuteReaderAsync();
            if (await reader.ReadAsync())
            {
                return ReadEntry(reader);
            }

            return null;
        }
        finally
        {
            _readLock.Release();
        }
    }

    public async Task<IReadOnlyList<FileSystemEntry>> SearchByNameAsync(string pattern, int limit = 100)
    {
        pattern = pattern.Trim();
        await _readLock.WaitAsync();
        try
        {
            var conn = GetReadConnectionLocked();
            // If FTS5 is not available or the query contains FTS syntax
            // characters, go directly to LIKE search. This avoids using
            // SqliteException as the normal path for punctuation-heavy names.
            if (!SqliteSchema.IsFts5Available || !CanUseFtsPrefixSearch(pattern))
                return await SearchByNameLikeAsync(pattern, limit);

            var entries = new List<FileSystemEntry>();

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT f.path, f.name, f.extension, f.parent_path, f.size, f.is_directory,
                       f.created_at, f.modified_at, f.content_type, f.is_hidden
                FROM files_fts ft
                JOIN files f ON f.rowid = ft.rowid
                WHERE files_fts MATCH @pattern
                ORDER BY rank
                LIMIT @limit
                """;
            cmd.Parameters.AddWithValue("@pattern", $"{pattern}*");
            cmd.Parameters.AddWithValue("@limit", limit);

            try
            {
                using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                {
                    entries.Add(ReadEntry(reader));
                }
            }
            catch (SqliteException)
            {
                // FTS5 query syntax error, try simple LIKE search as fallback
                return await SearchByNameLikeAsync(pattern, limit);
            }

            // FTS5 only supports prefix matching; supplement with LIKE for contains matching
            if (entries.Count < limit)
            {
                var existingPaths = new HashSet<string>(entries.Select(e => e.FullPath));
                var likeResults = await SearchByNameLikeAsync(pattern, limit - entries.Count + existingPaths.Count);
                foreach (var entry in likeResults)
                {
                    if (existingPaths.Add(entry.FullPath))
                    {
                        entries.Add(entry);
                        if (entries.Count >= limit) break;
                    }
                }
            }

            return entries;
        }
        finally
        {
            _readLock.Release();
        }
    }

    public async Task<bool> IsDirectoryFreshAsync(string path, TimeSpan freshnessThreshold)
    {
        await _readLock.WaitAsync();
        try
        {
            using var cmd = GetReadConnectionLocked().CreateCommand();
            cmd.CommandText = """
                SELECT last_scanned FROM directories WHERE path = @path
                """;
            cmd.Parameters.AddWithValue("@path", path);

            var result = await cmd.ExecuteScalarAsync();
            if (result == null || result == DBNull.Value)
                return false;

            var lastScanned = new DateTime((long)result, DateTimeKind.Utc);
            return DateTime.UtcNow - lastScanned < freshnessThreshold;
        }
        finally
        {
            _readLock.Release();
        }
    }

    // IFileIndexWriter - Write operations

    public async Task UpdateDirectoryAsync(string directoryPath, IReadOnlyList<FileSystemEntry> entries, CancellationToken cancellationToken = default)
    {
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var writeConn = GetWriteConnectionLocked();
            using var transaction = writeConn.BeginTransaction();
            // /Applications also displays entries from /System/Applications. Read their
            // existing rows too, but only remove absent rows owned by directoryPath.
            var parents = entries.Select(e => Path.GetDirectoryName(e.FullPath) ?? "/")
                .Append(directoryPath).Distinct(StringComparer.Ordinal).ToArray();
            var existing = new Dictionary<string, DirectoryIndexEntry>(StringComparer.Ordinal);
            using (var read = writeConn.CreateCommand())
            {
                read.Transaction = transaction;
                read.CommandText = """
                    SELECT path, name, extension, parent_path, size, is_directory,
                           created_at, modified_at, content_type, is_hidden
                    FROM files WHERE parent_path = @parentPath
                    """;
                read.Parameters.Add("@parentPath", SqliteType.Text);
                read.Prepare();
                foreach (var parent in parents)
                {
                    read.Parameters["@parentPath"].Value = parent;
                    using var reader = read.ExecuteReader();
                    while (reader.Read())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        existing.Add(reader.GetString(0), new DirectoryIndexEntry(
                            reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2),
                            reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5),
                            reader.GetInt64(6), reader.GetInt64(7),
                            reader.IsDBNull(8) ? null : reader.GetString(8), reader.GetInt64(9)));
                    }
                }
            }
            var added = new List<FileSystemEntry>();
            var updated = new List<FileSystemEntry>();
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!existing.Remove(entry.FullPath, out var old)) added.Add(entry);
                else if (old != DirectoryIndexEntry.FromEntry(entry)) updated.Add(entry);
            }
            var deleted = existing.Where(pair => pair.Value.ParentPath == directoryPath)
                .Select(pair => pair.Key).ToArray();
            var indexedAt = DateTime.UtcNow.Ticks;
            using (var insert = writeConn.CreateCommand())
            using (var update = writeConn.CreateCommand())
            using (var delete = writeConn.CreateCommand())
            {
                insert.Transaction = update.Transaction = delete.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO files (path, name, extension, parent_path, size, is_directory,
                                       created_at, modified_at, content_type, is_hidden, indexed_at)
                    VALUES (@path, @name, @extension, @parentPath, @size, @isDirectory,
                            @createdAt, @modifiedAt, @contentType, @isHidden, @indexedAt)
                    """;
                update.CommandText = """
                    UPDATE files SET name=@name, extension=@extension, parent_path=@parentPath,
                        size=@size, is_directory=@isDirectory, created_at=@createdAt,
                        modified_at=@modifiedAt, content_type=@contentType, is_hidden=@isHidden,
                        indexed_at=@indexedAt WHERE path=@path
                    """;
                delete.CommandText = "DELETE FROM files WHERE path=@path";
                AddReusableEntryParameters(insert);
                AddReusableEntryParameters(update);
                delete.Parameters.Add("@path", SqliteType.Text);
                insert.Prepare();
                update.Prepare();
                delete.Prepare();
                foreach (var entry in added)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SetEntryParameterValues(insert, entry, indexedAt);
                    insert.ExecuteNonQuery();
                }
                foreach (var entry in updated)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    SetEntryParameterValues(update, entry, indexedAt);
                    update.ExecuteNonQuery();
                }
                foreach (var path in deleted)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    delete.Parameters["@path"].Value = path;
                    delete.ExecuteNonQuery();
                }
            }
            using (var cmd = writeConn.CreateCommand())
            {
                cmd.Transaction = transaction;
                cmd.CommandText = """
                    INSERT INTO directories (path, file_count, total_size, last_scanned, scan_status)
                    VALUES (@path, @fileCount, @totalSize, @lastScanned, 'complete')
                    ON CONFLICT(path) DO UPDATE SET file_count=excluded.file_count,
                        total_size=excluded.total_size, last_scanned=excluded.last_scanned,
                        scan_status=excluded.scan_status
                    """;
                cmd.Parameters.AddWithValue("@path", directoryPath);
                cmd.Parameters.AddWithValue("@fileCount", entries.Count);
                cmd.Parameters.AddWithValue("@totalSize", entries.Sum(e => e.IsDirectory ? 0 : e.Size));
                cmd.Parameters.AddWithValue("@lastScanned", indexedAt);
                cancellationToken.ThrowIfCancellationRequested();
                cmd.ExecuteNonQuery();
            }
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            // Disposing an uncommitted transaction rolls back every mutation on failure/cancellation.
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private readonly record struct DirectoryIndexEntry(string Name, string? Extension, string ParentPath,
        long Size, long IsDirectory, long Created, long Modified, string? ContentType, long IsHidden)
    {
        public static DirectoryIndexEntry FromEntry(FileSystemEntry entry) => new(entry.Name,
            string.IsNullOrEmpty(entry.Extension) ? null : entry.Extension,
            Path.GetDirectoryName(entry.FullPath) ?? "/", entry.Size, entry.IsDirectory ? 1 : 0,
            entry.Created.ToUniversalTime().Ticks, entry.LastModified.ToUniversalTime().Ticks,
            null, entry.IsHidden ? 1 : 0);
    }

    public async Task InvalidateDirectoriesAsync(IEnumerable<string> directoryPaths)
    {
        var paths = directoryPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(NormalizeDirectoryPath)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (paths.Count == 0) return;

        await _writeLock.WaitAsync();
        try
        {
            var writeConn = GetWriteConnectionLocked();
            using var transaction = writeConn.BeginTransaction();

            try
            {
                foreach (var path in paths)
                {
                    using (var cmd = writeConn.CreateCommand())
                    {
                        cmd.Transaction = transaction;
                        cmd.CommandText = "DELETE FROM files WHERE parent_path = @path";
                        cmd.Parameters.AddWithValue("@path", path);
                        await cmd.ExecuteNonQueryAsync();
                    }

                    using (var cmd = writeConn.CreateCommand())
                    {
                        cmd.Transaction = transaction;
                        cmd.CommandText = "DELETE FROM directories WHERE path = @path";
                        cmd.Parameters.AddWithValue("@path", path);
                        await cmd.ExecuteNonQueryAsync();
                    }
                }

                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RemoveEntryAsync(string path)
    {
        await _writeLock.WaitAsync();
        try
        {
            using var cmd = GetWriteConnectionLocked().CreateCommand();
            cmd.CommandText = "DELETE FROM files WHERE path = @path";
            cmd.Parameters.AddWithValue("@path", path);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task RenameEntryAsync(string oldPath, string newPath, string newName)
    {
        await _writeLock.WaitAsync();
        try
        {
            var writeConn = GetWriteConnectionLocked();
            using var transaction = writeConn.BeginTransaction();
            using var cmd = writeConn.CreateCommand();
            cmd.Transaction = transaction;
            var scope = SqlitePathScope.Match("path");
            cmd.CommandText = $"""
                UPDATE files
                SET path = @newPath || substr(path, length(@root) + 1),
                    parent_path = CASE WHEN path = @root THEN @parent
                        ELSE @newPath || substr(parent_path, length(@root) + 1) END,
                    name = CASE WHEN path = @root THEN @newName ELSE name END,
                    extension = CASE WHEN path = @root AND is_directory = 0 THEN @ext ELSE extension END
                WHERE {scope};
                UPDATE directories
                SET path = @newPath || substr(path, length(@root) + 1)
                WHERE {scope};
                """;
            cmd.Parameters.AddWithValue("@newPath", newPath);
            cmd.Parameters.AddWithValue("@newName", newName);
            cmd.Parameters.AddWithValue("@parent", Path.GetDirectoryName(newPath) ?? "");
            cmd.Parameters.AddWithValue("@ext", string.IsNullOrEmpty(Path.GetExtension(newName)) ? DBNull.Value : Path.GetExtension(newName));
            SqlitePathScope.Bind(cmd, oldPath);
            await cmd.ExecuteNonQueryAsync();
            transaction.Commit();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task AddEntryAsync(FileSystemEntry entry)
    {
        await _writeLock.WaitAsync();
        try
        {
            using var cmd = GetWriteConnectionLocked().CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO files (path, name, extension, parent_path, size, is_directory, created_at, modified_at, content_type, is_hidden, indexed_at)
                VALUES (@path, @name, @extension, @parentPath, @size, @isDirectory, @createdAt, @modifiedAt, @contentType, @isHidden, @indexedAt)
                """;
            AddEntryParameters(cmd, entry);
            await cmd.ExecuteNonQueryAsync();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static FileSystemEntry ReadEntry(SqliteDataReader reader)
    {
        var isDirectory = reader.GetInt32(5) != 0;
        var extension = reader.IsDBNull(2) ? "" : reader.GetString(2);
        return new FileSystemEntry
        {
            FullPath = reader.GetString(0),
            Name = reader.GetString(1),
            Extension = extension,
            Size = reader.GetInt64(4),
            IsDirectory = isDirectory,
            Created = new DateTime(reader.GetInt64(6), DateTimeKind.Utc).ToLocalTime(),
            LastModified = new DateTime(reader.GetInt64(7), DateTimeKind.Utc).ToLocalTime(),
            IsHidden = reader.GetInt32(9) != 0,
            IconKey = isDirectory
                ? ResolveBundleIconKey(extension)
                : ResolveIconKey(extension)
        };
    }

    internal static string ResolveBundleIconKey(string extension) => extension.ToLowerInvariant() switch
    {
        ".app" => "app-bundle",
        ".photoslibrary" or ".photobooth" or ".miximages"
            or ".musiclibrary" or ".tvlibrary" or ".aplibrary"
            or ".fcpbundle" or ".fcpproject"
            or ".garageband" or ".band" or ".logicx"
            or ".bundle" or ".framework" or ".plugin" or ".appex" or ".kext" => "app-bundle",
        ".pvm" or ".vmwarevm" or ".vbox" => "file-vm",
        ".xcodeproj" or ".xcworkspace" or ".playground" => "file-code",
        _ => "folder"
    };

    internal static string ResolveIconKey(string extension)
    {
        return FileIconResolver.ResolveIconKey(extension);
    }

    private static void AddEntryParameters(SqliteCommand cmd, FileSystemEntry entry)
    {
        cmd.Parameters.AddWithValue("@path", entry.FullPath);
        cmd.Parameters.AddWithValue("@name", entry.Name);
        cmd.Parameters.AddWithValue("@extension", string.IsNullOrEmpty(entry.Extension) ? DBNull.Value : entry.Extension);
        cmd.Parameters.AddWithValue("@parentPath", entry.FullPath.StartsWith("/") && entry.FullPath.Count(c => c == '/') == 1 && entry.FullPath == "/"
            ? "/"
            : Path.GetDirectoryName(entry.FullPath) ?? "/");
        cmd.Parameters.AddWithValue("@size", entry.Size);
        cmd.Parameters.AddWithValue("@isDirectory", entry.IsDirectory ? 1 : 0);
        cmd.Parameters.AddWithValue("@createdAt", entry.Created.ToUniversalTime().Ticks);
        cmd.Parameters.AddWithValue("@modifiedAt", entry.LastModified.ToUniversalTime().Ticks);
        cmd.Parameters.AddWithValue("@contentType", DBNull.Value);
        cmd.Parameters.AddWithValue("@isHidden", entry.IsHidden ? 1 : 0);
        cmd.Parameters.AddWithValue("@indexedAt", DateTime.UtcNow.Ticks);
    }

    private static void AddReusableEntryParameters(SqliteCommand cmd)
    {
        cmd.Parameters.Add("@path", SqliteType.Text);
        cmd.Parameters.Add("@name", SqliteType.Text);
        cmd.Parameters.Add("@extension", SqliteType.Text);
        cmd.Parameters.Add("@parentPath", SqliteType.Text);
        cmd.Parameters.Add("@size", SqliteType.Integer);
        cmd.Parameters.Add("@isDirectory", SqliteType.Integer);
        cmd.Parameters.Add("@createdAt", SqliteType.Integer);
        cmd.Parameters.Add("@modifiedAt", SqliteType.Integer);
        cmd.Parameters.Add("@contentType", SqliteType.Text);
        cmd.Parameters.Add("@isHidden", SqliteType.Integer);
        cmd.Parameters.Add("@indexedAt", SqliteType.Integer);
    }

    private static void SetEntryParameterValues(SqliteCommand cmd, FileSystemEntry entry, long indexedAt)
    {
        cmd.Parameters["@path"].Value = entry.FullPath;
        cmd.Parameters["@name"].Value = entry.Name;
        cmd.Parameters["@extension"].Value = string.IsNullOrEmpty(entry.Extension) ? DBNull.Value : entry.Extension;
        cmd.Parameters["@parentPath"].Value = entry.FullPath.StartsWith("/") && entry.FullPath.Count(c => c == '/') == 1 && entry.FullPath == "/"
            ? "/"
            : Path.GetDirectoryName(entry.FullPath) ?? "/";
        cmd.Parameters["@size"].Value = entry.Size;
        cmd.Parameters["@isDirectory"].Value = entry.IsDirectory ? 1 : 0;
        cmd.Parameters["@createdAt"].Value = entry.Created.ToUniversalTime().Ticks;
        cmd.Parameters["@modifiedAt"].Value = entry.LastModified.ToUniversalTime().Ticks;
        cmd.Parameters["@contentType"].Value = DBNull.Value;
        cmd.Parameters["@isHidden"].Value = entry.IsHidden ? 1 : 0;
        cmd.Parameters["@indexedAt"].Value = indexedAt;
    }

    private async Task<IReadOnlyList<FileSystemEntry>> SearchByNameLikeAsync(string pattern, int limit)
    {
        var entries = new List<FileSystemEntry>();

        using var cmd = _readConnection.CreateCommand();
        cmd.CommandText = """
            SELECT path, name, extension, parent_path, size, is_directory,
                   created_at, modified_at, content_type, is_hidden
            FROM files
            WHERE name LIKE @pattern
            ORDER BY name COLLATE NOCASE ASC
            LIMIT @limit
            """;
        cmd.Parameters.AddWithValue("@pattern", $"%{pattern}%");
        cmd.Parameters.AddWithValue("@limit", limit);

        using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            entries.Add(ReadEntry(reader));
        }

        return entries;
    }

    private static bool CanUseFtsPrefixSearch(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return false;

        foreach (var c in pattern)
        {
            if (!char.IsLetterOrDigit(c) && c != '_' && !char.IsWhiteSpace(c))
                return false;
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        var writeAcquired = _writeLock.Wait(TimeSpan.FromSeconds(2));
        try
        {
            var readAcquired = _readLock.Wait(TimeSpan.FromSeconds(2));
            try
            {
                if (_disposed) return;
                _disposed = true;
                if (readAcquired)
                {
                    _readConnection.Close();
                    _readConnection.Dispose();
                }
                if (writeAcquired)
                {
                    _writeConnection?.Close();
                    _writeConnection?.Dispose();
                    _writeConnection = null;
                }
            }
            finally
            {
                if (readAcquired) _readLock.Release();
            }
        }
        finally
        {
            if (writeAcquired) _writeLock.Release();
        }
    }

    // Icon cache operations

    public string? GetCachedIcon(string appPath)
    {
        _readLock.Wait();
        try
        {
            using var cmd = GetReadConnectionLocked().CreateCommand();
            cmd.CommandText = "SELECT icon_base64 FROM icon_cache WHERE app_path = @path";
            cmd.Parameters.AddWithValue("@path", appPath);
            var result = cmd.ExecuteScalar();
            return result as string;
        }
        finally
        {
            _readLock.Release();
        }
    }

    public void SetCachedIcon(string appPath, string iconBase64)
    {
        _writeLock.Wait();
        try
        {
            using var cmd = GetWriteConnectionLocked().CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO icon_cache (app_path, icon_base64, modified_at)
                VALUES (@path, @icon, @modifiedAt)
                """;
            cmd.Parameters.AddWithValue("@path", appPath);
            cmd.Parameters.AddWithValue("@icon", iconBase64);
            cmd.Parameters.AddWithValue("@modifiedAt", DateTime.UtcNow.Ticks);
            cmd.ExecuteNonQuery();
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static string NormalizeDirectoryPath(string path)
    {
        if (path == "/") return path;
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
}

public interface IFileIndex
{
    Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string parentPath);
    Task<FileSystemEntry?> GetEntryAsync(string path);
    Task<IReadOnlyList<FileSystemEntry>> SearchByNameAsync(string pattern, int limit = 100);
    Task<bool> IsDirectoryFreshAsync(string path, TimeSpan freshnessThreshold);
}

public interface IFileIndexWriter
{
    Task UpdateDirectoryAsync(string directoryPath, IReadOnlyList<FileSystemEntry> entries, CancellationToken cancellationToken = default);
    Task InvalidateDirectoriesAsync(IEnumerable<string> directoryPaths);
    Task RenameEntryAsync(string oldPath, string newPath, string newName);
    Task RemoveEntryAsync(string path);
    Task AddEntryAsync(FileSystemEntry entry);
}
