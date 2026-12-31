using MacExplorer.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using MacExplorer.Models;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Homepage preferences and bounded, application-local usage history. Favorites themselves remain
/// entirely in IFileTagService; this service never moves, copies or deletes a user's files.
/// </summary>
public sealed class HomeWorkspaceService : IDisposable
{
    internal const string LayoutsKey = "home_folder_layouts_v1";
    internal const string CommandsKey = "home_script_commands_v1";
    internal const string SectionsKey = "home_sections_v1";
    private readonly DatabaseConnectionFactory _database;
    private readonly ISettingsService _settings;
    private readonly IFileTagService _tags;
    private readonly ILogger<HomeWorkspaceService>? _logger;
    private readonly SemaphoreSlim _databaseGate = new(1, 1);
    private readonly object _preferencesGate = new();
    private string? _cachedCommandsJson;
    private IReadOnlyDictionary<string, HomeScriptCommand[]> _cachedCommands =
        new Dictionary<string, HomeScriptCommand[]>(StringComparer.Ordinal);
    private bool _initialized;
    public event EventHandler? HistoryChanged;
    public event EventHandler? PreferencesChanged;

    public HomeWorkspaceService(DatabaseConnectionFactory database, ISettingsService settings,
        IFileTagService tags, ILogger<HomeWorkspaceService>? logger = null)
    {
        _database = database;
        _settings = settings;
        _tags = tags;
        _logger = logger;
        _tags.TagRenamed += OnTagRenamed;
    }

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new ArgumentException("只支持本地绝对路径。", nameof(path));
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static string LayoutKey(FileTag tag) => $"{tag.Kind}:{FileTagCatalog.NormalizeName(tag.Name).ToUpperInvariant()}";

    public HomeFolderLayout GetLayout(FileTag tag)
    {
        lock (_preferencesGate)
            return Read(LayoutsKey, AppJsonContext.Default.DictionaryStringHomeFolderLayout).GetValueOrDefault(LayoutKey(tag))?.Normalize() ?? new();
    }

    public void SaveLayout(FileTag tag, HomeFolderLayout layout)
    {
        lock (_preferencesGate)
        {
            var layouts = Read(LayoutsKey, AppJsonContext.Default.DictionaryStringHomeFolderLayout);
            layouts[LayoutKey(tag)] = layout.Normalize();
            _settings.Set(LayoutsKey, JsonSerializer.Serialize(layouts, AppJsonContext.Default.DictionaryStringHomeFolderLayout));
        }
        PreferencesChanged?.Invoke(this, EventArgs.Empty);
    }

    public HomeSectionPreferences GetSectionPreferences()
    {
        lock (_preferencesGate)
        {
            var json = _settings.Get(SectionsKey);
            if (string.IsNullOrEmpty(json)) return new HomeSectionPreferences();
            try { return (JsonSerializer.Deserialize(json, AppJsonContext.Default.HomeSectionPreferences) ?? new HomeSectionPreferences()).Normalize(); }
            catch (JsonException ex)
            {
                _logger?.LogWarning(ex, "Invalid homepage section preferences; using defaults");
                return new HomeSectionPreferences();
            }
        }
    }

    public void SaveSectionPreferences(HomeSectionPreferences preferences)
    {
        var normalized = preferences.Normalize();
        lock (_preferencesGate)
            _settings.Set(SectionsKey, JsonSerializer.Serialize(normalized, AppJsonContext.Default.HomeSectionPreferences));
        PreferencesChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlyList<HomeScriptCommand> GetCommands(string path)
    {
        var key = NormalizePath(path);
        return GetAllCommandsSnapshot().GetValueOrDefault(key) ?? [];
    }

    internal IReadOnlyDictionary<string, HomeScriptCommand[]> GetAllCommandsSnapshot()
    {
        lock (_preferencesGate)
        {
            var json = _settings.Get(CommandsKey);
            if (string.IsNullOrEmpty(json))
            {
                _cachedCommandsJson = null;
                if (_cachedCommands.Count != 0)
                    _cachedCommands = new Dictionary<string, HomeScriptCommand[]>(StringComparer.Ordinal);
                return _cachedCommands;
            }
            if (string.Equals(json, _cachedCommandsJson, StringComparison.Ordinal))
                return _cachedCommands;
            try
            {
                _cachedCommands = JsonSerializer.Deserialize(json, AppJsonContext.Default.DictionaryStringHomeScriptCommandArray)
                    ?? new Dictionary<string, HomeScriptCommand[]>(StringComparer.Ordinal);
            }
            catch (JsonException ex)
            {
                _logger?.LogWarning(ex, "Invalid homepage preference {Key}; using defaults", CommandsKey);
                _cachedCommands = new Dictionary<string, HomeScriptCommand[]>(StringComparer.Ordinal);
            }
            _cachedCommandsJson = json;
            return _cachedCommands;
        }
    }

    public void SaveCommands(string path, IEnumerable<HomeScriptCommand> commands)
    {
        var key = NormalizePath(path);
        var list = commands.Select(c => c.Validate()).ToArray();
        if (list.Length > 32) throw new ArgumentException("一个脚本最多配置 32 条命令。");
        if (list.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Length)
            throw new ArgumentException("同一脚本的命令名称不能重复。");
        if (list.Any(c => string.IsNullOrWhiteSpace(c.Id)) || list.Select(c => c.Id).Distinct().Count() != list.Length)
            throw new ArgumentException("命令标识无效，请删除重复项后重新添加。");
        lock (_preferencesGate)
        {
            var stored = new Dictionary<string, HomeScriptCommand[]>(
                GetAllCommandsSnapshot(),
                StringComparer.Ordinal);
            if (list.Length == 0) stored.Remove(key);
            else stored[key] = list;
            var json = JsonSerializer.Serialize(stored, AppJsonContext.Default.DictionaryStringHomeScriptCommandArray);
            _settings.Set(CommandsKey, json);
            _cachedCommandsJson = json;
            _cachedCommands = stored;
        }
        PreferencesChanged?.Invoke(this, EventArgs.Empty);
    }

    private T Read<T>(string key, JsonTypeInfo<T> typeInfo) where T : new()
    {
        var json = _settings.Get(key);
        if (string.IsNullOrEmpty(json)) return new T();
        try { return JsonSerializer.Deserialize(json, typeInfo) ?? new T(); }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "Invalid homepage preference {Key}; using defaults", key);
            return new T();
        }
    }

    private void OnTagRenamed(object? sender, TagRenamedEventArgs e)
    {
        lock (_preferencesGate)
        {
            var layouts = Read(LayoutsKey, AppJsonContext.Default.DictionaryStringHomeFolderLayout);
            var oldKey = LayoutKey(new FileTag(e.OldName, "", FileTagKind.Custom));
            if (!layouts.Remove(oldKey, out var layout)) return;
            if (e.NewName != null)
                layouts[LayoutKey(new FileTag(e.NewName, "", FileTagKind.Custom))] = layout;
            _settings.Set(LayoutsKey, JsonSerializer.Serialize(layouts, AppJsonContext.Default.DictionaryStringHomeFolderLayout));
        }
        PreferencesChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Safe to fire-and-forget from navigation/launch hooks: failures never break opening a file.</summary>
    public async Task RecordUseAsync(string path, bool directoriesOnly = false)
    {
        try
        {
            if (!TryNormalizeTrackablePath(path, out var normalized)) return;
            var result = await WithDatabaseAsync(connection =>
            {
                var directory = Directory.Exists(normalized);
                if ((!directory && directoriesOnly) || (!directory && !File.Exists(normalized))) return (Recorded: false, IsDirectory: false);
                if (!directory && IsIgnoredRecentFile(normalized)) return (Recorded: false, IsDirectory: false);
                using var transaction = connection.BeginTransaction();
                UpsertUsage(connection, transaction, normalized, directory, DateTime.UtcNow.Ticks);
                TrimUsage(connection, transaction);
                transaction.Commit();
                return (Recorded: true, IsDirectory: directory);
            });
            if (result.Recorded)
                RaiseHistoryChanged(foldersChanged: result.IsDirectory, filesChanged: !result.IsDirectory);
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "Could not record homepage usage for {Path}", path); }
    }

    /// <summary>Records a local file created or modified by an in-app action so it appears in Recent Files immediately.</summary>
    public Task RecordFileModifiedAsync(string? path)
        => string.IsNullOrWhiteSpace(path) ? Task.CompletedTask : RecordFilesModifiedAsync([path]);

    /// <summary>Records a batch of local files created or modified by an in-app action in a single transaction.</summary>
    public async Task RecordFilesModifiedAsync(IEnumerable<string> paths, int maxCount = 20)
    {
        try
        {
            var limit = Math.Clamp(maxCount, 1, 100);
            var normalizedPaths = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var raw in paths)
            {
                if (!TryNormalizeTrackablePath(raw, out var normalized)) continue;
                if (IsIgnoredRecentFile(normalized) || !seen.Add(normalized)) continue;
                normalizedPaths.Add(normalized);
            }
            if (normalizedPaths.Count == 0) return;

            var recorded = await WithDatabaseAsync(connection =>
            {
                var existingFiles = new List<string>(Math.Min(normalizedPaths.Count, limit));
                foreach (var item in normalizedPaths)
                {
                    if (Directory.Exists(item) || !File.Exists(item)) continue;
                    existingFiles.Add(item);
                    if (existingFiles.Count >= limit) break;
                }
                if (existingFiles.Count == 0) return false;

                var now = DateTime.UtcNow.Ticks;
                using var transaction = connection.BeginTransaction();
                foreach (var item in existingFiles)
                    UpsertUsage(connection, transaction, item, isDirectory: false, now);
                TrimUsage(connection, transaction);
                transaction.Commit();
                return true;
            });
            if (recorded)
                RaiseHistoryChanged(foldersChanged: false, filesChanged: true);
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "Could not record modified homepage files"); }
    }

    /// <summary>Updates homepage usage when a file or folder is renamed or moved inside the app.</summary>
    public Task RecordPathMovedAsync(string? oldPath, string? newPath)
        => RecordPathsMovedAsync([(oldPath ?? "", newPath ?? "")]);

    /// <summary>Updates homepage usage for a batch of renames or moves (including cyclic swaps) in one transaction.</summary>
    public async Task RecordPathsMovedAsync(IEnumerable<(string OldPath, string NewPath)> moves, int maxNewFiles = 20)
    {
        try
        {
            var list = moves.ToArray();
            if (list.Length == 0) return;
            var limit = Math.Clamp(maxNewFiles, 1, 100);
            var downloadsDir = GetDownloadsDirectory();

            var (foldersChanged, filesChanged) = await WithDatabaseAsync(connection =>
            {
                var toDelete = new List<string>();
                var toRecordNew = new List<string>();
                var dirMoves = new List<(string OldPath, string NewPath)>();
                var fileMoves = new List<(string OldPath, string NewPath)>();
                var touchedDownloads = false;

                foreach (var (rawOld, rawNew) in list)
                {
                    var oldValid = TryNormalizeLocalPath(rawOld, out var oldNorm);
                    var newValid = TryNormalizeTrackablePath(rawNew, out var newNorm);
                    if (oldValid && HomePathFormatting.IsInsideDirectory(oldNorm, downloadsDir))
                        touchedDownloads = true;
                    if (newValid && HomePathFormatting.IsInsideDirectory(newNorm, downloadsDir))
                        touchedDownloads = true;

                    if (oldValid && (!newValid || (!Directory.Exists(newNorm) && IsIgnoredRecentFile(newNorm))))
                    {
                        toDelete.Add(oldNorm);
                        continue;
                    }
                    if (!oldValid && newValid)
                    {
                        if (!Directory.Exists(newNorm) && File.Exists(newNorm) && !IsIgnoredRecentFile(newNorm))
                            toRecordNew.Add(newNorm);
                        continue;
                    }
                    if (!oldValid || !newValid) continue;

                    if (Directory.Exists(newNorm))
                    {
                        if (!string.Equals(oldNorm, newNorm, StringComparison.Ordinal))
                            dirMoves.Add((oldNorm, newNorm));
                    }
                    else if (File.Exists(newNorm))
                    {
                        if (!IsIgnoredRecentFile(newNorm))
                            fileMoves.Add((oldNorm, newNorm));
                        else
                            toDelete.Add(oldNorm);
                    }
                }

                var anyFolderChanged = false;
                var anyFileChanged = touchedDownloads;
                var now = DateTime.UtcNow.Ticks;
                using var transaction = connection.BeginTransaction();

                if (toDelete.Count > 0)
                {
                    var (delFolders, delFiles) = DeletePathsInTransaction(connection, transaction, toDelete);
                    anyFolderChanged |= delFolders;
                    anyFileChanged |= delFiles;
                }

                if (dirMoves.Count > 0)
                {
                    var (dirFolders, dirFiles) = MigrateDirectoriesInTransaction(connection, transaction, dirMoves);
                    anyFolderChanged |= dirFolders;
                    anyFileChanged |= dirFiles;
                }

                if (fileMoves.Count > 0)
                {
                    // Snapshot existing rows first so cyclic swaps (A <-> B) never collide or lose counts.
                    var existingMeta = new Dictionary<string, (int UseCount, long AddedAt)>(StringComparer.Ordinal);
                    foreach (var (oldPath, _) in fileMoves)
                    {
                        if (existingMeta.ContainsKey(oldPath)) continue;
                        if (TryReadUsageMeta(connection, transaction, oldPath, out var meta))
                            existingMeta[oldPath] = meta;
                    }

                    foreach (var (oldPath, _) in fileMoves)
                        DeleteExactPath(connection, transaction, oldPath);

                    var addedNewCount = 0;
                    foreach (var (oldPath, newPath) in fileMoves)
                    {
                        if (existingMeta.TryGetValue(oldPath, out var meta))
                        {
                            var count = meta.UseCount >= int.MaxValue ? int.MaxValue : meta.UseCount + 1;
                            UpsertUsageWithMeta(connection, transaction, newPath, isDirectory: false, count, now, meta.AddedAt);
                            anyFileChanged = true;
                        }
                        else if (addedNewCount < limit)
                        {
                            UpsertUsage(connection, transaction, newPath, isDirectory: false, now);
                            addedNewCount++;
                            anyFileChanged = true;
                        }
                    }
                }

                if (toRecordNew.Count > 0)
                {
                    var count = 0;
                    foreach (var path in toRecordNew.Distinct(StringComparer.Ordinal))
                    {
                        if (count >= limit) break;
                        UpsertUsage(connection, transaction, path, isDirectory: false, now);
                        count++;
                        anyFileChanged = true;
                    }
                }

                if (anyFolderChanged || anyFileChanged)
                    TrimUsage(connection, transaction);
                transaction.Commit();
                return (anyFolderChanged, anyFileChanged);
            });

            if (foldersChanged || filesChanged)
                RaiseHistoryChanged(foldersChanged, filesChanged);
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "Could not update homepage usage for moved paths"); }
    }

    /// <summary>Removes a deleted or trashed local path (and descendants if a directory) from homepage usage.</summary>
    public Task RecordPathDeletedAsync(string? path)
        => string.IsNullOrWhiteSpace(path) ? Task.CompletedTask : RecordPathsDeletedAsync([path]);

    /// <summary>Removes deleted or trashed local paths from homepage usage in a single transaction.</summary>
    public async Task RecordPathsDeletedAsync(IEnumerable<string> paths)
    {
        try
        {
            var normalized = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var downloadsDir = GetDownloadsDirectory();
            var touchedDownloads = false;
            foreach (var raw in paths)
            {
                if (!TryNormalizeLocalPath(raw, out var item) || !seen.Add(item)) continue;
                if (HomePathFormatting.IsInsideDirectory(item, downloadsDir))
                    touchedDownloads = true;
                normalized.Add(item);
            }
            if (normalized.Count == 0) return;

            var (foldersChanged, filesChanged) = await WithDatabaseAsync(connection =>
            {
                using var transaction = connection.BeginTransaction();
                var result = DeletePathsInTransaction(connection, transaction, normalized);
                transaction.Commit();
                return result;
            });

            if (foldersChanged || filesChanged || touchedDownloads)
                RaiseHistoryChanged(foldersChanged, filesChanged || touchedDownloads);
        }
        catch (Exception ex) { _logger?.LogWarning(ex, "Could not remove deleted paths from homepage usage"); }
    }

    private void RaiseHistoryChanged(bool foldersChanged, bool filesChanged)
    {
        var args = (foldersChanged, filesChanged) switch
        {
            (true, true) => HomeHistoryChangedEventArgs.All,
            (true, false) => HomeHistoryChangedEventArgs.FoldersOnly,
            (false, true) => HomeHistoryChangedEventArgs.FilesOnly,
            _ => null
        };
        if (args != null)
            HistoryChanged?.Invoke(this, args);
    }

    private static string? GetDownloadsDirectory()
        => string.IsNullOrWhiteSpace(RuntimePaths.HomeDirectory)
            ? null
            : Path.Combine(RuntimePaths.HomeDirectory, "Downloads");

    private static bool TryNormalizeLocalPath(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path)
            || VirtualPath.IsRemotePath(path)
            || ArchivePathHelper.IsArchivePath(path)
            || !Path.IsPathFullyQualified(path))
            return false;
        try
        {
            normalized = NormalizePath(path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryNormalizeTrackablePath(string? path, out string normalized)
    {
        if (!TryNormalizeLocalPath(path, out normalized)) return false;
        return !IsTrashPath(normalized);
    }

    private static bool IsTrashPath(string path)
    {
        if (!string.IsNullOrWhiteSpace(RuntimePaths.HomeDirectory))
        {
            var trashDir = Path.Combine(RuntimePaths.HomeDirectory, ".Trash");
            if (string.Equals(path, trashDir, StringComparison.Ordinal)
                || HomePathFormatting.IsInsideDirectory(path, trashDir))
                return true;
        }
        return path.Contains("/.Trash/", StringComparison.Ordinal)
            || path.EndsWith("/.Trash", StringComparison.Ordinal);
    }

    private static bool IsIgnoredRecentFile(string path)
    {
        var name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(name)) return true;
        if (name.Equals(".DS_Store", StringComparison.Ordinal)
            || name.StartsWith("._", StringComparison.Ordinal)
            || name.EndsWith(".fkfinder-tmp", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".macexplorer-", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".mac-explorer-", StringComparison.OrdinalIgnoreCase))
            return true;
        if (path.Contains("/.MacExplorer-replace-", StringComparison.Ordinal)
            || path.Contains(".fkfinder-tmp/", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static void UpsertUsage(SqliteConnection connection, SqliteTransaction transaction, string path, bool isDirectory, long nowTicks)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO home_usage (path, is_directory, use_count, last_used, added_at)
            VALUES (@path, @directory, 1, @now, @now)
            ON CONFLICT(path) DO UPDATE SET is_directory = @directory,
                use_count = MIN(use_count + 1, 2147483647), last_used = @now;
            """;
        command.Parameters.AddWithValue("@path", path);
        command.Parameters.AddWithValue("@directory", isDirectory ? 1 : 0);
        command.Parameters.AddWithValue("@now", nowTicks);
        command.ExecuteNonQuery();
    }

    private static void UpsertUsageWithMeta(SqliteConnection connection, SqliteTransaction transaction,
        string path, bool isDirectory, int useCount, long lastUsedTicks, long addedAtTicks)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO home_usage (path, is_directory, use_count, last_used, added_at)
            VALUES (@path, @directory, @count, @lastUsed, @addedAt)
            ON CONFLICT(path) DO UPDATE SET is_directory = @directory,
                use_count = MAX(use_count, @count),
                last_used = MAX(last_used, @lastUsed),
                added_at = MIN(added_at, @addedAt);
            """;
        command.Parameters.AddWithValue("@path", path);
        command.Parameters.AddWithValue("@directory", isDirectory ? 1 : 0);
        command.Parameters.AddWithValue("@count", Math.Max(1, useCount));
        command.Parameters.AddWithValue("@lastUsed", lastUsedTicks);
        command.Parameters.AddWithValue("@addedAt", addedAtTicks);
        command.ExecuteNonQuery();
    }

    private static bool TryReadUsageMeta(SqliteConnection connection, SqliteTransaction transaction, string path, out (int UseCount, long AddedAt) meta)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT use_count, added_at FROM home_usage WHERE path = @path";
        command.Parameters.AddWithValue("@path", path);
        using var reader = command.ExecuteReader();
        if (reader.Read())
        {
            meta = (reader.GetInt32(0), reader.GetInt64(1));
            return true;
        }
        meta = default;
        return false;
    }

    private static void DeleteExactPath(SqliteConnection connection, SqliteTransaction transaction, string path)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM home_usage WHERE path = @path";
        command.Parameters.AddWithValue("@path", path);
        command.ExecuteNonQuery();
    }

    private static (bool FoldersChanged, bool FilesChanged) DeletePathsInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<string> paths)
    {
        var foldersChanged = false;
        var filesChanged = false;
        foreach (var path in paths)
        {
            var likePattern = EscapeLikePrefix(path) + "/%";
            var hitAny = false;
            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = "SELECT DISTINCT is_directory FROM home_usage WHERE path = @path OR path LIKE @prefix ESCAPE '\\'";
                select.Parameters.AddWithValue("@path", path);
                select.Parameters.AddWithValue("@prefix", likePattern);
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    hitAny = true;
                    if (reader.GetInt32(0) != 0) foldersChanged = true;
                    else filesChanged = true;
                }
            }
            if (!hitAny)
                continue;
            using var delete = connection.CreateCommand();
            delete.Transaction = transaction;
            delete.CommandText = "DELETE FROM home_usage WHERE path = @path OR path LIKE @prefix ESCAPE '\\'";
            delete.Parameters.AddWithValue("@path", path);
            delete.Parameters.AddWithValue("@prefix", likePattern);
            delete.ExecuteNonQuery();
        }
        return (foldersChanged, filesChanged);
    }

    private static (bool FoldersChanged, bool FilesChanged) MigrateDirectoriesInTransaction(
        SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<(string OldPath, string NewPath)> dirMoves)
    {
        var foldersChanged = false;
        var filesChanged = false;
        var matched = new List<(string OldPath, string NewPath, bool IsDirectory, int UseCount, long LastUsed, long AddedAt)>();

        foreach (var (oldDir, newDir) in dirMoves)
        {
            var likePattern = EscapeLikePrefix(oldDir) + "/%";
            using var select = connection.CreateCommand();
            select.Transaction = transaction;
            select.CommandText = "SELECT path, is_directory, use_count, last_used, added_at FROM home_usage WHERE path = @path OR path LIKE @prefix ESCAPE '\\'";
            select.Parameters.AddWithValue("@path", oldDir);
            select.Parameters.AddWithValue("@prefix", likePattern);
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var currentPath = reader.GetString(0);
                var isDirectory = reader.GetInt32(1) != 0;
                var rewritten = string.Equals(currentPath, oldDir, StringComparison.Ordinal)
                    ? newDir
                    : newDir + currentPath[oldDir.Length..];
                matched.Add((currentPath, rewritten, isDirectory, reader.GetInt32(2), reader.GetInt64(3), reader.GetInt64(4)));
                if (isDirectory) foldersChanged = true;
                else filesChanged = true;
            }
        }

        if (matched.Count == 0) return (false, false);

        foreach (var item in matched)
            DeleteExactPath(connection, transaction, item.OldPath);
        foreach (var item in matched)
            UpsertUsageWithMeta(connection, transaction, item.NewPath, item.IsDirectory, item.UseCount, item.LastUsed, item.AddedAt);

        return (foldersChanged, filesChanged);
    }

    private static void TrimUsage(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            DELETE FROM home_usage WHERE path IN
                (SELECT path FROM home_usage ORDER BY last_used DESC, path LIMIT -1 OFFSET 500);
            """;
        command.ExecuteNonQuery();
    }

    private static string EscapeLikePrefix(string value)
        => value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);

    public Task<IReadOnlyList<HomeUsageEntry>> GetUsageAsync(bool frequent, int count = 8,
        CancellationToken cancellationToken = default)
        => WithDatabaseAsync<IReadOnlyList<HomeUsageEntry>>(connection =>
        {
            var entries = new List<HomeUsageEntry>();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, is_directory, use_count, last_used, added_at FROM home_usage";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = DirectoryAccess.Current.ResolvePath(reader.GetString(0));
                if (!DirectoryAccess.Current.CanAccess(path)) continue;
                var directory = reader.GetInt32(1) != 0;
                if (directory ? Directory.Exists(path) : File.Exists(path))
                    entries.Add(new(path, directory, reader.GetInt32(2), new DateTime(reader.GetInt64(3), DateTimeKind.Utc)) { AddedUtc = new DateTime(reader.GetInt64(4), DateTimeKind.Utc) });
            }
            var now = DateTime.UtcNow;
            return (frequent ? entries.OrderByDescending(e => e.Score(now)) : entries.OrderByDescending(e => (double)e.LastUsedUtc.Ticks))
                .ThenByDescending(e => e.LastUsedUtc).ThenBy(e => e.Path, StringComparer.Ordinal)
                .Take(Math.Clamp(count, 1, 100)).ToArray();
        }, cancellationToken);

    public Task<IReadOnlyList<HomeUsageEntry>> GetFrequentFoldersAsync(string? homeDirectory,
        IReadOnlySet<string>? excludedPaths = null, int count = 6, CancellationToken cancellationToken = default)
        => WithDatabaseAsync<IReadOnlyList<HomeUsageEntry>>(connection =>
        {
            var limit = Math.Clamp(count, 1, 50);
            var candidates = new List<HomeUsageEntry>();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, use_count, last_used, added_at FROM home_usage WHERE is_directory = 1";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = DirectoryAccess.Current.ResolvePath(reader.GetString(0));
                if (!DirectoryAccess.Current.CanAccess(path)) continue;
                if (HomePathFormatting.IsDefaultSidebarLocation(path, homeDirectory)) continue;
                if (excludedPaths != null && excludedPaths.Contains(path)) continue;
                candidates.Add(new(path, true, reader.GetInt32(1), new DateTime(reader.GetInt64(2), DateTimeKind.Utc))
                {
                    AddedUtc = new DateTime(reader.GetInt64(3), DateTimeKind.Utc)
                });
            }
            var now = DateTime.UtcNow;
            var results = new List<HomeUsageEntry>(limit);
            foreach (var entry in candidates.OrderByDescending(e => e.Score(now))
                .ThenByDescending(e => e.LastUsedUtc)
                .ThenBy(e => e.Path, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!Directory.Exists(entry.Path)) continue;
                results.Add(entry);
                if (results.Count >= limit) break;
            }
            return results.ToArray();
        }, cancellationToken);

    public async Task<IReadOnlyList<HomeRecentItem>> GetInboxFilesAsync(string? homeDirectory,
        HomeInboxFilter filter = HomeInboxFilter.All, int count = 6, CancellationToken cancellationToken = default)
    {
        var downloadsDir = string.IsNullOrWhiteSpace(homeDirectory)
            ? null
            : Path.Combine(homeDirectory, "Downloads");

        var byPath = new Dictionary<string, HomeRecentItem>(StringComparer.Ordinal);
        var recorded = await WithDatabaseAsync(connection =>
        {
            var list = new List<HomeRecentItem>();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT path, last_used FROM home_usage WHERE is_directory = 0 ORDER BY last_used DESC LIMIT 40";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = DirectoryAccess.Current.ResolvePath(reader.GetString(0));
                if (!DirectoryAccess.Current.CanAccess(path) || !File.Exists(path)) continue;
                if (IsTrashPath(path) || IsIgnoredRecentFile(path)) continue;
                if (HomePathFormatting.IsSystemTemporaryPath(path, homeDirectory)) continue;
                var fromDownloads = HomePathFormatting.IsInsideDirectory(path, downloadsDir);
                list.Add(new HomeRecentItem(path, false, new DateTime(reader.GetInt64(1), DateTimeKind.Utc), fromDownloads, IsRecorded: true));
            }
            return list;
        }, cancellationToken).ConfigureAwait(false);

        foreach (var item in recorded)
            byPath[item.Path] = item;

        if (filter is HomeInboxFilter.All or HomeInboxFilter.Downloads
            && !string.IsNullOrWhiteSpace(downloadsDir)
            && DirectoryAccess.Current.CanAccess(downloadsDir))
        {
            await Task.Run(() =>
            {
                try
                {
                    if (!Directory.Exists(downloadsDir)) return;
                    var scanned = new List<(string Path, DateTime WriteUtc)>();
                    foreach (var file in Directory.EnumerateFiles(downloadsDir))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var name = Path.GetFileName(file);
                        if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                        try
                        {
                            var writeUtc = File.GetLastWriteTimeUtc(file);
                            scanned.Add((NormalizePath(file), writeUtc));
                        }
                        catch (IOException) { }
                        catch (UnauthorizedAccessException) { }
                        if (scanned.Count >= 120) break;
                    }
                    foreach (var (file, writeUtc) in scanned.OrderByDescending(x => x.WriteUtc).Take(12))
                    {
                        if (IsIgnoredRecentFile(file)) continue;
                        if (byPath.TryGetValue(file, out var existing))
                        {
                            var latest = writeUtc > existing.TimestampUtc ? writeUtc : existing.TimestampUtc;
                            byPath[file] = existing with { TimestampUtc = latest, IsFromDownloads = true };
                        }
                        else
                        {
                            byPath[file] = new HomeRecentItem(file, false, writeUtc, true, IsRecorded: false);
                        }
                    }
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }, cancellationToken).ConfigureAwait(false);
        }

        IEnumerable<HomeRecentItem> query = byPath.Values;
        if (filter == HomeInboxFilter.Downloads)
            query = query.Where(item => item.IsFromDownloads);
        else if (filter == HomeInboxFilter.Edited)
            query = query.Where(item => item.IsRecorded);

        return query
            .OrderByDescending(item => item.TimestampUtc)
            .ThenBy(item => item.Path, StringComparer.Ordinal)
            .Take(Math.Clamp(count, 1, 40))
            .ToArray();
    }

    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        await WithDatabaseAsync(connection =>
        {
            using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM home_usage";
            return command.ExecuteNonQuery();
        }, cancellationToken);
        HistoryChanged?.Invoke(this, HomeHistoryChangedEventArgs.All);
    }

    private async Task<T> WithDatabaseAsync<T>(Func<SqliteConnection, T> work, CancellationToken ct = default)
    {
        await _databaseGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Microsoft.Data.Sqlite's async APIs still do synchronous SQLite I/O. Keep it off the UI thread.
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var connection = _database.GetConnection();
                if (!_initialized) Initialize(connection);
                return work(connection);
            }, ct).ConfigureAwait(false);
        }
        finally { _databaseGate.Release(); }
    }

    private void Initialize(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'home_usage'";
        var existed = Convert.ToInt64(command.ExecuteScalar()) != 0;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS home_usage (
                path TEXT PRIMARY KEY COLLATE BINARY,
                is_directory INTEGER NOT NULL,
                use_count INTEGER NOT NULL,
                last_used INTEGER NOT NULL
            );
            """;
        command.ExecuteNonQuery();
        command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('home_usage') WHERE name = 'added_at'";
        if (Convert.ToInt64(command.ExecuteScalar()) == 0)
        {
            command.CommandText = "ALTER TABLE home_usage ADD COLUMN added_at INTEGER NOT NULL DEFAULT 0; UPDATE home_usage SET added_at = last_used;";
            command.ExecuteNonQuery();
        }
        if (!existed)
        {
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'frequent_folders'";
            if (Convert.ToInt64(command.ExecuteScalar()) != 0)
            {
                command.CommandText = """
                    INSERT OR IGNORE INTO home_usage (path, is_directory, use_count, last_used, added_at)
                    SELECT path, 1, MIN(visit_count, 2147483647), last_visited, last_visited FROM frequent_folders
                    ORDER BY last_visited DESC LIMIT 500;
                    """;
                command.ExecuteNonQuery();
            }
        }
        transaction.Commit();
        _initialized = true;
    }

    public void Dispose() => _tags.TagRenamed -= OnTagRenamed;
}
