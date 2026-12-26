using System.Globalization;
using System.Text;
using System.Text.Json;
using MacExplorer.Models;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Microsoft.Data.Sqlite;

namespace MacExplorer.Indexing;

/// <summary>Independent SQLite connections, bounded concurrency and cancellation of running SQL.</summary>
public sealed partial class SearchCatalog
{
    private const int SearchReadCacheKiB = 16384;
    private readonly DatabaseConnectionFactory _connections;
    private readonly Lazy<Task<bool>> _initialized;
    private readonly SemaphoreSlim _readers = new(2, 2);
    private readonly SemaphoreSlim _writer = new(1, 1);
    private bool _hasAiTags;
    private bool _hasAiTrigramFts;
    private bool _hasDocFts;

    private readonly IServiceProvider? _services;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _reindex = new();
    private int _reindexCount;

    private void QueueReindex(string path)
    {
        if (_services == null) return;
        if (Interlocked.Increment(ref _reindexCount) > 32)
        {
            Interlocked.Decrement(ref _reindexCount);
            return;
        }
        if (!_reindex.TryAdd(path, 0))
        {
            Interlocked.Decrement(ref _reindexCount);
            return;
        }
        try
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (_services.GetService(typeof(DocumentIndexService)) is DocumentIndexService documents)
                        await documents.IndexFileAsync(path).ConfigureAwait(false);
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex.Message); }
                finally
                {
                    if (_reindex.TryRemove(path, out _))
                        Interlocked.Decrement(ref _reindexCount);
                }
            });
        }
        catch
        {
            if (_reindex.TryRemove(path, out _))
                Interlocked.Decrement(ref _reindexCount);
        }
    }

    public SearchCatalog(DatabaseConnectionFactory connections, IServiceProvider? services = null)
    {
        _services = services;
        _connections = connections;
        _initialized = new(() => Task.Run(() =>
        {
            using var connection = _connections.GetConnection();
            var fts = SearchSchema.Initialize(connection);
            using (var transaction = connection.BeginTransaction()) { FeatureUpgradeSchema.Ensure(connection, transaction); transaction.Commit(); }
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE name='ai_tags'";
            _hasAiTags = command.ExecuteScalar() != null;
            if (fts)
            {
                _hasDocFts = EnsureContentTrigramFts(connection, "document_segments", "text", "document_segments_fts");
                if (_hasAiTags)
                    _hasAiTrigramFts = EnsureContentTrigramFts(connection, "ai_tags", "tag_value", "ai_tags_trigram_fts");
            }
            return fts;
        }));
    }

    private static bool EnsureContentTrigramFts(SqliteConnection connection, string sourceTable, string column, string ftsTable)
    {
        using var check = connection.CreateCommand();
        check.CommandText = "SELECT count(*) FROM sqlite_master WHERE name=@name";
        check.Parameters.AddWithValue("@name", ftsTable);
        if (Convert.ToInt64(check.ExecuteScalar()) != 0)
            return true;

        using var tx = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SAVEPOINT content_fts";
        command.ExecuteNonQuery();
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                CREATE VIRTUAL TABLE IF NOT EXISTS {ftsTable} USING fts5(
                    {column}, content='{sourceTable}', content_rowid='rowid',
                    tokenize='trigram case_sensitive 0'
                );
                CREATE TRIGGER IF NOT EXISTS {ftsTable}_ai AFTER INSERT ON {sourceTable} BEGIN
                    INSERT INTO {ftsTable}(rowid, {column}) VALUES(new.rowid, new.{column});
                END;
                CREATE TRIGGER IF NOT EXISTS {ftsTable}_ad AFTER DELETE ON {sourceTable} BEGIN
                    INSERT INTO {ftsTable}({ftsTable}, rowid, {column}) VALUES('delete', old.rowid, old.{column});
                END;
                CREATE TRIGGER IF NOT EXISTS {ftsTable}_au AFTER UPDATE OF {column} ON {sourceTable}
                WHEN old.{column} IS NOT new.{column} BEGIN
                    INSERT INTO {ftsTable}({ftsTable}, rowid, {column}) VALUES('delete', old.rowid, old.{column});
                    INSERT INTO {ftsTable}(rowid, {column}) VALUES(new.rowid, new.{column});
                END;
                INSERT INTO {ftsTable}({ftsTable}) VALUES('rebuild');
                """;
            cmd.ExecuteNonQuery();
            command.CommandText = "RELEASE content_fts";
            command.ExecuteNonQuery();
            tx.Commit();
            return true;
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 &&
            (ex.Message.Contains("tokenizer", StringComparison.OrdinalIgnoreCase) ||
             ex.Message.Contains("no such module", StringComparison.OrdinalIgnoreCase)))
        {
            command.CommandText = "ROLLBACK TO content_fts; RELEASE content_fts";
            command.ExecuteNonQuery();
            tx.Commit();
            return false;
        }
    }

    internal async Task<IDisposable> AcquireExclusiveMaintenanceAsync(CancellationToken ct = default)
    {
        await _initialized.Value.WaitAsync(ct).ConfigureAwait(false);
        await _writer.WaitAsync(ct).ConfigureAwait(false);
        return new MaintenanceLease(_writer);
    }

    private sealed class MaintenanceLease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }

    private async Task<T> RunAsync<T>(bool write, Func<SqliteConnection, bool, T> action, CancellationToken ct,
        bool heavyRead = false)
    {
        ct.ThrowIfCancellationRequested();
        var fts = await _initialized.Value.WaitAsync(ct).ConfigureAwait(false);
        var gate = write ? _writer : _readers;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                using var connection = _connections.GetConnection();
                if (!write && heavyRead)
                    SetConnectionCache(connection, SearchReadCacheKiB);
                // sqlite3_interrupt is connection-scoped. Each operation owns its connection;
                // disposing this registration BEFORE the connection prevents use-after-close.
                using var registration = ct.Register(() => SQLitePCL.raw.sqlite3_interrupt(connection.Handle));
                try
                {
                    ct.ThrowIfCancellationRequested();
                    var result = action(connection, fts);
                    ct.ThrowIfCancellationRequested();
                    return result;
                }
                catch (SqliteException) when (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ct);
                }
                finally
                {
                    if (!write && heavyRead)
                    {
                        try { ResetConnectionCache(connection); }
                        catch { }
                    }
                }
            }, ct).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    private static void SetConnectionCache(SqliteConnection connection, int cacheKiB)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA cache_size=-{cacheKiB};";
        pragma.ExecuteNonQuery();
    }

    private static void ResetConnectionCache(SqliteConnection connection)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA cache_size=-{DatabaseSpaceMaintenance.DefaultConnectionCacheKiB}; PRAGMA shrink_memory;";
        pragma.ExecuteNonQuery();
    }

    private const string Columns = """
        e.path, e.name, e.parent_path, e.extension, e.name_key, e.initials_key, e.parent_key,
        e.size, e.is_directory, e.is_hidden, e.created_ticks, e.modified_ticks, e.is_symbolic_link
        """;

    private const string EntryOnlyColumns = """
        e.path, e.name, e.parent_id, e.extension, e.name_key, e.initials_key,
        e.size, e.is_directory, e.is_hidden, e.created_ticks, e.modified_ticks, e.is_symbolic_link
        """;

    private const string MatchedJoinedColumns = """
        m.path, m.name, d.path AS parent_path, m.extension, m.name_key, m.initials_key, d.parent_key,
        m.size, m.is_directory, m.is_hidden, m.created_ticks, m.modified_ticks, m.is_symbolic_link
        """;

    public Task<bool> HasAnyEntriesAsync(string root, CancellationToken ct = default) => RunAsync(false, (connection, _) =>
    {
        root = SearchPath.Normalize(root);
        using var command = connection.CreateCommand();
        if (root == "/")
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM search_entries LIMIT 1)";
        }
        else
        {
            command.CommandText = $"SELECT EXISTS(SELECT 1 FROM search_entries WHERE {SqlitePathScope.Descendants("path")} LIMIT 1)";
            SqlitePathScope.Bind(command, root);
        }
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }, ct);

    internal static bool IsCaseAndNfcInvariant(string foldedTerm)
    {
        if (foldedTerm.Length == 0)
            return false;
        foreach (var rune in foldedTerm.EnumerateRunes())
        {
            var v = rune.Value;
            if (v < 128)
            {
                if (char.IsAsciiLetter((char)v))
                    return false;
                continue;
            }
            if (v < 0x4E00 || v > 0x9FFF)
                return false;
        }
        return true;
    }

    internal static bool IsSimpleFoldTerm(string foldedTerm)
    {
        if (foldedTerm.Length == 0)
            return false;
        foreach (var rune in foldedTerm.EnumerateRunes())
        {
            var v = rune.Value;
            if (v >= 128 && (v < 0x4E00 || v > 0x9FFF))
                return false;
        }
        return true;
    }

    private static bool HasPotentialCombiningMark(string text)
    {
        foreach (var ch in text)
        {
            if (ch < 0x0300) continue;
            if ((ch <= 0x036F)
                || (ch >= 0x1100 && ch <= 0x11FF)
                || (ch >= 0x1AB0 && ch <= 0x1AFF)
                || (ch >= 0x1DC0 && ch <= 0x1DFF)
                || (ch >= 0x20D0 && ch <= 0x20FF)
                || (ch >= 0xFE20 && ch <= 0xFE2F))
                return true;
        }
        return false;
    }

    internal static bool ContainsFolded(string? text, string foldedTerm)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        if (foldedTerm.Length == 0)
            return true;
        if (IsCaseAndNfcInvariant(foldedTerm))
            return text.AsSpan().Contains(foldedTerm, StringComparison.Ordinal);
        if (IsSimpleFoldTerm(foldedTerm))
        {
            // NFC normalization can combine an ASCII letter with a trailing combining mark,
            // but can never synthesize new ASCII or CJK Unified Ideograph characters.
            if (!text.AsSpan().Contains(foldedTerm, StringComparison.OrdinalIgnoreCase))
                return false;
            if (Ascii.IsValid(text) || !HasPotentialCombiningMark(text))
                return true;
        }
        return SearchQuery.Fold(text).Contains(foldedTerm, StringComparison.Ordinal);
    }

    private static string BuildContentMatchPredicate(string column, string parameter, string foldedTerm)
    {
        if (IsCaseAndNfcInvariant(foldedTerm))
            return $"instr({column}, {parameter}) > 0";
        if (IsSimpleFoldTerm(foldedTerm))
            return $"(instr(upper({column}), {parameter}) > 0 AND search_contains({column}, {parameter}))";
        return $"search_contains({column}, {parameter})";
    }

    private static bool TryGetPrefixUpperBound(string prefix, out string upperBound)
    {
        if (prefix.Length > 0)
        {
            var last = prefix[^1];
            if (!char.IsSurrogate(last) && last < '\uFFFF')
            {
                upperBound = prefix[..^1] + (char)(last + 1);
                return true;
            }
        }
        upperBound = string.Empty;
        return false;
    }

    private static string? TryFormatContentTrigram(string foldedTerm)
    {
        var runeCount = 0;
        foreach (var rune in foldedTerm.EnumerateRunes())
        {
            runeCount++;
            // Restrict to ASCII and CJK Unified Ideographs so NFC/NFD decomposition
            // differences in raw content text can never cause false negatives.
            var v = rune.Value;
            if (v >= 128 && (v < 0x4E00 || v > 0x9FFF))
                return null;
        }
        if (runeCount < 3)
            return null;
        return "\"" + foldedTerm.Replace("\"", "\"\"") + "\"";
    }

    private static bool TableHasRows(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT EXISTS(SELECT 1 FROM {table} LIMIT 1)";
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    public Task<IReadOnlyList<SearchEntry>> SearchAsync(string root, SearchQuery query, SearchOptions options,
        int limit, bool includeAiTags, CancellationToken ct = default) => RunAsync(false, (connection, fts) =>
    {
        if (query.IsEmpty || limit <= 0) return (IReadOnlyList<SearchEntry>)Array.Empty<SearchEntry>();
        root = SearchPath.Normalize(root);
        var isRootAll = root == "/";
        var userLibrary = SearchPath.UserLibrary;
        var excludeUserLibrary = SearchPath.ExcludesUserLibrary(root, userLibrary);
        var userLibraryPrefix = SearchPath.Prefix(userLibrary);
        var userLibraryUpper = SearchPath.UpperBound(userLibrary);
        var isRestricted = Services.DirectoryAccess.Current.IsRestricted;

        connection.CreateFunction<string, string, long, bool>("search_visible",
            (path, name, directory) =>
            {
                ct.ThrowIfCancellationRequested();
                return (!isRestricted || Services.DirectoryAccess.Current.CanAccess(path))
                    && (!excludeUserLibrary || !OperatingSystem.IsWindows()
                        || !SearchPath.IsWithin(path, userLibrary, StringComparison.OrdinalIgnoreCase))
                    && options.IsVisible(path, name, directory != 0, root);
            });
        connection.CreateFunction<string, string, bool>("search_contains",
            (text, foldedTerm) =>
            {
                ct.ThrowIfCancellationRequested();
                return ContainsFolded(text, foldedTerm);
            }, isDeterministic: true);

        var results = new List<SearchEntry>();
        ReadNameMatches();
        if (includeAiTags && query.NameTerms.Count > 0 && results.Count < limit)
        {
            var hasAi = _hasAiTags && TableHasRows(connection, "ai_tags");
            var hasDocs = TableHasRows(connection, "document_index");
            if (hasAi || hasDocs)
                ReadContentMatches(hasAi, hasDocs);
        }
        return (IReadOnlyList<SearchEntry>)results;

        void BindCommonScope(SqliteCommand command)
        {
            if (!isRootAll)
                SqlitePathScope.Bind(command, root);
            if (excludeUserLibrary)
            {
                command.Parameters.AddWithValue("@userLib", userLibrary);
                command.Parameters.AddWithValue("@userLibPrefix", userLibraryPrefix);
                command.Parameters.AddWithValue("@userLibUpper", userLibraryUpper);
            }
        }

        static string ExcludeUserLibraryPredicate(string column) =>
            $"NOT ({column} = @userLib COLLATE BINARY OR ({column} >= @userLibPrefix COLLATE BINARY AND {column} < @userLibUpper COLLATE BINARY))";

        void ReadNameMatches()
        {
            var ftsExpression = fts ? query.GetTrigramExpression(options.UsePinyin) : null;
            var pathFtsExpression = fts ? query.GetTrigramExpression(options.UsePinyin, pathsOnly: true) : null;
            var needsDirectoriesForFilter = query.PathTerms.Count > 0;

            // Fast two-phase prefix path for short (1-2 char) queries with no FTS trigrams
            // (e.g. "M", "Ma", "a b", "报告"). Phase 1 streams Rank 0 (exact) + Rank 1 (prefix
            // on first term) directly from search_entries_name_key in COLLATE BINARY order
            // without scanning hundreds of thousands of non-prefix substring matches.
            if (ftsExpression == null
                && query.NameTerms.Count >= 1
                && !needsDirectoriesForFilter
                && query.Extensions.Count == 0
                && TryGetPrefixUpperBound(query.NameTerms[0], out var prefixUpper))
            {
                var exact = string.Join(" ", query.NameTerms);
                var first = query.NameTerms[0];
                if (query.NameTerms.Count > 1)
                    ReadExactNamePhase(exact);
                if (results.Count < limit)
                    ReadPrefixPhase(first, prefixUpper, query.NameTerms.Count > 1 ? exact : null);
                if (results.Count < limit)
                    ReadNonPrefixSubstringPhase(first, prefixUpper);
                return;
            }

            using var command = connection.CreateCommand();
            command.CommandTimeout = 8;
            BindCommonScope(command);

            var predicates = new List<string>();
            var namePredicates = new List<string>(query.NameTerms.Count);
            for (var i = 0; i < query.NameTerms.Count; i++)
            {
                var parameter = $"@name{i}";
                command.Parameters.AddWithValue(parameter, query.NameTerms[i]);
                namePredicates.Add(options.UsePinyin
                    ? $"(instr(name_key, {parameter}) > 0 OR instr(initials_key, {parameter}) > 0)"
                    : $"instr(name_key, {parameter}) > 0");
            }

            // 1. Index-driving predicates first.
            if (ftsExpression != null)
            {
                predicates.Add("e.id IN (SELECT rowid FROM search_names WHERE search_names MATCH @fts)");
                command.Parameters.AddWithValue("@fts", ftsExpression);
            }
            else if (namePredicates.Count > 0 && query.Extensions.Count == 0 && !needsDirectoriesForFilter)
            {
                predicates.Add($"e.id IN (SELECT id FROM search_entries WHERE {string.Join(" AND ", namePredicates)})");
            }

            if (pathFtsExpression != null)
            {
                predicates.Add("e.parent_id IN (SELECT rowid FROM search_paths WHERE search_paths MATCH @pathFts)");
                command.Parameters.AddWithValue("@pathFts", pathFtsExpression);
            }

            if (query.Extensions.Count > 0)
            {
                var parameters = query.Extensions.Select((extension, i) =>
                {
                    var parameter = $"@ext{i}";
                    command.Parameters.AddWithValue(parameter, extension);
                    return parameter;
                });
                predicates.Add($"e.extension_key IN ({string.Join(",", parameters)})");
            }

            // 2. Scope and pure-SQL exclusion filters.
            if (!isRootAll)
                predicates.Add(ScopePredicate("e.path"));
            if (excludeUserLibrary)
                predicates.Add(ExcludeUserLibraryPredicate("e.path"));

            // 3. Literal name & path predicates (always verified before LIMIT).
            for (var i = 0; i < query.NameTerms.Count; i++)
            {
                var parameter = $"@name{i}";
                predicates.Add(options.UsePinyin
                    ? $"(instr(e.name_key, {parameter}) > 0 OR instr(e.initials_key, {parameter}) > 0)"
                    : $"instr(e.name_key, {parameter}) > 0");
            }
            for (var i = 0; i < query.PathTerms.Count; i++)
            {
                var parameter = $"@parent{i}";
                command.Parameters.AddWithValue(parameter, query.PathTerms[i]);
                predicates.Add($"instr(e.parent_key, {parameter}) > 0");
            }

            // 4. Managed visibility callback LAST so it runs only on matching rows.
            predicates.Add("search_visible(e.path, e.name, e.is_directory)");

            command.Parameters.AddWithValue("@exact", string.Join(" ", query.NameTerms));
            command.Parameters.AddWithValue("@first", query.NameTerms.FirstOrDefault() ?? "");
            command.Parameters.AddWithValue("@limit", limit - results.Count);

            const string orderByEntries = """
                CASE WHEN e.name_key=@exact THEN 0
                     WHEN @first<>'' AND instr(e.name_key,@first)=1 THEN 1 ELSE 2 END,
                e.name_key COLLATE BINARY, e.path COLLATE BINARY
                """;
            const string orderByMatched = """
                CASE WHEN m.name_key=@exact THEN 0
                     WHEN @first<>'' AND instr(m.name_key,@first)=1 THEN 1 ELSE 2 END,
                m.name_key COLLATE BINARY, m.path COLLATE BINARY
                """;

            // Scope, hidden paths, literal %, _, quotes, extension, and ALL terms are
            // evaluated before LIMIT. FTS is never allowed to decide final membership.
            command.CommandText = needsDirectoriesForFilter
                ? $"""
                  SELECT {Columns} FROM search_entry_details e
                  WHERE {string.Join(" AND ", predicates)}
                  ORDER BY {orderByEntries}
                  LIMIT @limit
                  """
                : $"""
                  WITH matched AS (
                      SELECT {EntryOnlyColumns} FROM search_entries e
                      WHERE {string.Join(" AND ", predicates)}
                      ORDER BY {orderByEntries}
                      LIMIT @limit
                  )
                  SELECT {MatchedJoinedColumns}
                  FROM matched m
                  JOIN search_directories d ON d.id = m.parent_id
                  ORDER BY {orderByMatched}
                  """;

            ExecuteAndAppend(command);
        }

        void ReadExactNamePhase(string exact)
        {
            using var command = connection.CreateCommand();
            command.CommandTimeout = 8;
            BindCommonScope(command);
            command.Parameters.AddWithValue("@exact", exact);
            command.Parameters.AddWithValue("@limit", limit - results.Count);

            var predicates = new List<string> { "e.name_key = @exact COLLATE BINARY" };
            if (!isRootAll)
                predicates.Add(ScopePredicate("e.path"));
            if (excludeUserLibrary)
                predicates.Add(ExcludeUserLibraryPredicate("e.path"));
            predicates.Add("search_visible(e.path, e.name, e.is_directory)");

            command.CommandText = $"""
                WITH matched AS (
                    SELECT {EntryOnlyColumns} FROM search_entries e
                    WHERE {string.Join(" AND ", predicates)}
                    ORDER BY e.path COLLATE BINARY
                    LIMIT @limit
                )
                SELECT {MatchedJoinedColumns}
                FROM matched m
                JOIN search_directories d ON d.id = m.parent_id
                ORDER BY m.path COLLATE BINARY
                """;

            ExecuteAndAppend(command);
        }

        void ReadPrefixPhase(string first, string prefixUpper, string? excludeExact)
        {
            using var command = connection.CreateCommand();
            command.CommandTimeout = 8;
            BindCommonScope(command);
            command.Parameters.AddWithValue("@first", first);
            command.Parameters.AddWithValue("@firstUpper", prefixUpper);
            command.Parameters.AddWithValue("@limit", limit - results.Count);

            var predicates = new List<string>
            {
                "e.name_key >= @first COLLATE BINARY",
                "e.name_key < @firstUpper COLLATE BINARY"
            };
            if (excludeExact != null)
            {
                command.Parameters.AddWithValue("@exact", excludeExact);
                predicates.Add("e.name_key <> @exact COLLATE BINARY");
            }
            for (var i = 1; i < query.NameTerms.Count; i++)
            {
                var parameter = $"@name{i}";
                command.Parameters.AddWithValue(parameter, query.NameTerms[i]);
                predicates.Add(options.UsePinyin
                    ? $"(instr(e.name_key, {parameter}) > 0 OR instr(e.initials_key, {parameter}) > 0)"
                    : $"instr(e.name_key, {parameter}) > 0");
            }
            if (!isRootAll)
                predicates.Add(ScopePredicate("e.path"));
            if (excludeUserLibrary)
                predicates.Add(ExcludeUserLibraryPredicate("e.path"));
            predicates.Add("search_visible(e.path, e.name, e.is_directory)");

            command.CommandText = $"""
                WITH matched AS (
                    SELECT {EntryOnlyColumns} FROM search_entries e
                    WHERE {string.Join(" AND ", predicates)}
                    ORDER BY e.name_key COLLATE BINARY, e.path COLLATE BINARY
                    LIMIT @limit
                )
                SELECT {MatchedJoinedColumns}
                FROM matched m
                JOIN search_directories d ON d.id = m.parent_id
                ORDER BY m.name_key COLLATE BINARY, m.path COLLATE BINARY
                """;

            ExecuteAndAppend(command);
        }

        void ReadNonPrefixSubstringPhase(string first, string prefixUpper)
        {
            using var command = connection.CreateCommand();
            command.CommandTimeout = 8;
            BindCommonScope(command);
            command.Parameters.AddWithValue("@first", first);
            command.Parameters.AddWithValue("@firstUpper", prefixUpper);
            command.Parameters.AddWithValue("@limit", limit - results.Count);

            var innerPredicates = new List<string>(query.NameTerms.Count + 1);
            var outerPredicates = new List<string>(query.NameTerms.Count);
            for (var i = 0; i < query.NameTerms.Count; i++)
            {
                var parameter = $"@name{i}";
                command.Parameters.AddWithValue(parameter, query.NameTerms[i]);
                innerPredicates.Add(options.UsePinyin
                    ? $"(instr(name_key, {parameter}) > 0 OR instr(initials_key, {parameter}) > 0)"
                    : $"instr(name_key, {parameter}) > 0");
                outerPredicates.Add(options.UsePinyin
                    ? $"(instr(e.name_key, {parameter}) > 0 OR instr(e.initials_key, {parameter}) > 0)"
                    : $"instr(e.name_key, {parameter}) > 0");
            }
            const string nonPrefixFilter = "NOT (name_key >= @first COLLATE BINARY AND name_key < @firstUpper COLLATE BINARY)";
            innerPredicates.Add(nonPrefixFilter);

            var predicates = new List<string>
            {
                $"e.id IN (SELECT id FROM search_entries WHERE {string.Join(" AND ", innerPredicates)})"
            };
            if (!isRootAll)
                predicates.Add(ScopePredicate("e.path"));
            if (excludeUserLibrary)
                predicates.Add(ExcludeUserLibraryPredicate("e.path"));
            predicates.AddRange(outerPredicates);
            predicates.Add("NOT (e.name_key >= @first COLLATE BINARY AND e.name_key < @firstUpper COLLATE BINARY)");
            predicates.Add("search_visible(e.path, e.name, e.is_directory)");

            command.CommandText = $"""
                WITH matched AS (
                    SELECT {EntryOnlyColumns} FROM search_entries e
                    WHERE {string.Join(" AND ", predicates)}
                    ORDER BY e.name_key COLLATE BINARY, e.path COLLATE BINARY
                    LIMIT @limit
                )
                SELECT {MatchedJoinedColumns}
                FROM matched m
                JOIN search_directories d ON d.id = m.parent_id
                ORDER BY m.name_key COLLATE BINARY, m.path COLLATE BINARY
                """;

            ExecuteAndAppend(command);
        }

        void ExecuteAndAppend(SqliteCommand command)
        {
            ct.ThrowIfCancellationRequested();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                results.Add(ReadEntry(reader));
            }
        }

        void ReadContentMatches(bool hasAi, bool hasDocs)
        {
            using var command = connection.CreateCommand();
            command.CommandTimeout = 8;
            BindCommonScope(command);

            var termParameters = new string[query.NameTerms.Count];
            var contentTrigrams = new string?[query.NameTerms.Count];
            var ftsTermIndices = new List<int>(query.NameTerms.Count);
            var nonFtsTermIndices = new List<int>(query.NameTerms.Count);
            for (var i = 0; i < query.NameTerms.Count; i++)
            {
                var parameter = $"@name{i}";
                termParameters[i] = parameter;
                command.Parameters.AddWithValue(parameter, query.NameTerms[i]);
                var trigram = TryFormatContentTrigram(query.NameTerms[i]);
                contentTrigrams[i] = trigram;
                if (trigram != null)
                {
                    command.Parameters.AddWithValue($"@cfts{i}", trigram);
                    ftsTermIndices.Add(i);
                }
                else
                {
                    nonFtsTermIndices.Add(i);
                }
            }
            if (ftsTermIndices.Count > 0)
                command.Parameters.AddWithValue("@cftsOr", string.Join(" OR ", ftsTermIndices.Select(i => contentTrigrams[i]!)));

            // Build per-group candidate branches so FTS5-eligible terms (e.g. "AGENT") ALWAYS
            // use trigram FTS5 even when paired with short CJK terms (e.g. "开发"), while short
            // CJK/ASCII terms use native SQL instr(...) before any managed callback.
            var taggedBranches = new List<string>(4);
            if (hasAi)
            {
                if (_hasAiTrigramFts && ftsTermIndices.Count > 0)
                {
                    var aiFtsWhere = new List<string>
                    {
                        "a.rowid IN (SELECT rowid FROM ai_tags_trigram_fts WHERE ai_tags_trigram_fts MATCH @cftsOr)"
                    };
                    if (!isRootAll)
                        aiFtsWhere.Add(ScopePredicate("a.file_path"));
                    if (excludeUserLibrary)
                        aiFtsWhere.Add(ExcludeUserLibraryPredicate("a.file_path"));
                    aiFtsWhere.Add($"({string.Join(" OR ", ftsTermIndices.Select(i => BuildContentMatchPredicate("a.tag_value", termParameters[i], query.NameTerms[i])))})");
                    taggedBranches.Add($"SELECT DISTINCT a.file_path FROM ai_tags a WHERE {string.Join(" AND ", aiFtsWhere)}");
                }
                var aiScanIndices = _hasAiTrigramFts ? nonFtsTermIndices : Enumerable.Range(0, query.NameTerms.Count).ToList();
                if (aiScanIndices.Count > 0)
                {
                    var aiScanWhere = new List<string>();
                    if (!isRootAll)
                        aiScanWhere.Add(ScopePredicate("a.file_path"));
                    if (excludeUserLibrary)
                        aiScanWhere.Add(ExcludeUserLibraryPredicate("a.file_path"));
                    aiScanWhere.Add($"({string.Join(" OR ", aiScanIndices.Select(i => BuildContentMatchPredicate("a.tag_value", termParameters[i], query.NameTerms[i])))})");
                    taggedBranches.Add($"SELECT DISTINCT a.file_path FROM ai_tags a WHERE {string.Join(" AND ", aiScanWhere)}");
                }
            }
            if (hasDocs)
            {
                if (_hasDocFts && ftsTermIndices.Count > 0)
                {
                    var docFtsWhere = new List<string>
                    {
                        "ds.rowid IN (SELECT rowid FROM document_segments_fts WHERE document_segments_fts MATCH @cftsOr)",
                        "di.status IN ('Ready','Truncated')"
                    };
                    if (!isRootAll)
                        docFtsWhere.Add(ScopePredicate("di.path"));
                    if (excludeUserLibrary)
                        docFtsWhere.Add(ExcludeUserLibraryPredicate("di.path"));
                    docFtsWhere.Add($"({string.Join(" OR ", ftsTermIndices.Select(i => BuildContentMatchPredicate("ds.text", termParameters[i], query.NameTerms[i])))})");
                    taggedBranches.Add($"SELECT DISTINCT di.path AS file_path FROM document_segments ds JOIN document_index di ON di.path=ds.path WHERE {string.Join(" AND ", docFtsWhere)}");
                }
                var docScanIndices = _hasDocFts ? nonFtsTermIndices : Enumerable.Range(0, query.NameTerms.Count).ToList();
                if (docScanIndices.Count > 0)
                {
                    var docScanWhere = new List<string> { "di.status IN ('Ready','Truncated')" };
                    if (!isRootAll)
                        docScanWhere.Add(ScopePredicate("di.path"));
                    if (excludeUserLibrary)
                        docScanWhere.Add(ExcludeUserLibraryPredicate("di.path"));
                    docScanWhere.Add($"({string.Join(" OR ", docScanIndices.Select(i => BuildContentMatchPredicate("ds.text", termParameters[i], query.NameTerms[i])))})");
                    taggedBranches.Add($"SELECT DISTINCT di.path AS file_path FROM document_segments ds JOIN document_index di ON di.path=ds.path WHERE {string.Join(" AND ", docScanWhere)}");
                }
            }

            var predicates = new List<string>();
            if (!isRootAll)
                predicates.Add(ScopePredicate("e.path"));
            if (excludeUserLibrary)
                predicates.Add(ExcludeUserLibraryPredicate("e.path"));

            if (query.Extensions.Count > 0)
            {
                var parameters = query.Extensions.Select((extension, i) =>
                {
                    var parameter = $"@ext{i}";
                    command.Parameters.AddWithValue(parameter, extension);
                    return parameter;
                });
                predicates.Add($"e.extension_key IN ({string.Join(",", parameters)})");
            }

            for (var i = 0; i < query.PathTerms.Count; i++)
            {
                var parameter = $"@parent{i}";
                command.Parameters.AddWithValue(parameter, query.PathTerms[i]);
                predicates.Add($"instr(e.parent_key, {parameter}) > 0");
            }

            if (results.Count > 0)
            {
                var excluded = results.Select((entry, i) =>
                {
                    var parameter = $"@exclude{i}";
                    command.Parameters.AddWithValue(parameter, entry.Path);
                    return parameter;
                });
                predicates.Add($"e.path NOT IN ({string.Join(",", excluded)})");
            }

            // Evaluate FTS-backed terms FIRST so candidate files failing a fast FTS check
            // never pay for scanning segments on short non-FTS terms.
            foreach (var i in ftsTermIndices.Concat(nonFtsTermIndices))
            {
                var parameter = termParameters[i];
                var term = query.NameTerms[i];
                var hasTermFts = contentTrigrams[i] != null;
                var nameMatch = options.UsePinyin
                    ? $"(instr(e.name_key, {parameter}) > 0 OR instr(e.initials_key, {parameter}) > 0)"
                    : $"instr(e.name_key, {parameter}) > 0";
                var checks = new List<string>(3) { nameMatch };
                if (hasAi)
                {
                    var aiFtsGuard = _hasAiTrigramFts && hasTermFts
                        ? $"a.rowid IN (SELECT rowid FROM ai_tags_trigram_fts WHERE ai_tags_trigram_fts MATCH @cfts{i}) AND "
                        : string.Empty;
                    checks.Add($"EXISTS (SELECT 1 FROM ai_tags a WHERE a.file_path=e.path AND {aiFtsGuard}{BuildContentMatchPredicate("a.tag_value", parameter, term)})");
                }
                if (hasDocs)
                {
                    var docFtsGuard = _hasDocFts && hasTermFts
                        ? $"ds.rowid IN (SELECT rowid FROM document_segments_fts WHERE document_segments_fts MATCH @cfts{i}) AND "
                        : string.Empty;
                    checks.Add($"EXISTS (SELECT 1 FROM document_index di JOIN document_segments ds ON ds.path=di.path WHERE di.path=e.path AND di.modified=e.modified_ticks AND di.size=e.size AND di.status IN ('Ready','Truncated') AND {docFtsGuard}{BuildContentMatchPredicate("ds.text", parameter, term)})");
                }
                predicates.Add($"({string.Join(" OR ", checks)})");
            }

            predicates.Add("search_visible(e.path, e.name, e.is_directory)");

            command.Parameters.AddWithValue("@exact", string.Join(" ", query.NameTerms));
            command.Parameters.AddWithValue("@first", query.NameTerms.FirstOrDefault() ?? "");
            command.Parameters.AddWithValue("@limit", limit - results.Count);

            var taggedSql = string.Join(" UNION ", taggedBranches);
            // Force SQLite to evaluate the small candidate set `tagged` first (MATERIALIZED + CROSS JOIN)
            // instead of reversing the join into a 1.75M-row scan of search_entries_name_key to satisfy ORDER BY.
            command.CommandText = $"""
                WITH tagged AS MATERIALIZED ({taggedSql})
                SELECT {Columns}
                FROM tagged
                CROSS JOIN search_entry_details e ON e.path = tagged.file_path
                WHERE {string.Join(" AND ", predicates)}
                ORDER BY CASE WHEN e.name_key=@exact THEN 0
                              WHEN @first<>'' AND instr(e.name_key,@first)=1 THEN 1 ELSE 2 END,
                         e.name_key COLLATE BINARY, e.path COLLATE BINARY
                LIMIT @limit
                """;

            ct.ThrowIfCancellationRequested();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var entry = ReadEntry(reader);
                if (hasDocs)
                    entry = entry with { ContentMatches = DocumentIndexService.ReadMatches(connection, entry.Path, query.NameTerms.FirstOrDefault() ?? "") };
                results.Add(entry);
            }
        }
    }, ct, heavyRead: true);

    internal readonly record struct SearchRootState(ulong Checkpoint, SearchIndexPhase Phase, bool HasEntries,
        SearchIndexer.DirectoryError[] Failures, bool IncludeHidden = false, long LastFullScanTicks = 0);

    public Task<ulong> GetCheckpointAsync(string root, CancellationToken ct = default) => RunAsync(false, (connection, _) =>
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT checkpoint FROM search_roots WHERE path=@root";
        command.Parameters.AddWithValue("@root", root);
        return ulong.TryParse(command.ExecuteScalar()?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : 0;
    }, ct);

    internal Task<SearchRootState> GetRootStateAsync(string root, CancellationToken ct = default) => RunAsync(false, (connection, _) =>
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@root", root);
        command.CommandText = "SELECT checkpoint, phase, include_hidden, last_full_scan_ticks FROM search_roots WHERE path=@root COLLATE BINARY";
        ulong checkpoint = 0;
        var phase = SearchIndexPhase.Building;
        var includeHidden = false;
        long lastFullScanTicks = 0;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                if (!ulong.TryParse(reader.GetString(0), NumberStyles.None, CultureInfo.InvariantCulture, out checkpoint))
                    checkpoint = 0;
                phase = ParsePhase(reader.GetString(1));
                includeHidden = !reader.IsDBNull(2) && reader.GetInt32(2) != 0;
                lastFullScanTicks = reader.IsDBNull(3) ? 0L : reader.GetInt64(3);
            }
        }
        var failures = new List<SearchIndexer.DirectoryError>();
        if (checkpoint > 0 && phase is (SearchIndexPhase.Ready or SearchIndexPhase.Partial))
        {
            command.CommandText = "SELECT directory, entry, exception_type, hresult, message FROM search_directory_failures WHERE root=@root";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                failures.Add(new(reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1),
                    reader.GetString(2), reader.GetInt32(3), reader.GetString(4)));
        }
        command.Parameters.Clear();
        command.CommandText = $"SELECT EXISTS(SELECT 1 FROM search_entries WHERE {SqlitePathScope.Descendants("path")} LIMIT 1)";
        SqlitePathScope.Bind(command, root);
        var hasEntries = Convert.ToInt64(command.ExecuteScalar()) != 0;
        return new SearchRootState(checkpoint, phase, hasEntries, failures.ToArray(), includeHidden, lastFullScanTicks);
    }, ct);

    private static SearchIndexPhase ParsePhase(string value) => value switch
    {
        nameof(SearchIndexPhase.Ready) => SearchIndexPhase.Ready,
        nameof(SearchIndexPhase.Partial) => SearchIndexPhase.Partial,
        nameof(SearchIndexPhase.Unavailable) => SearchIndexPhase.Unavailable,
        _ => SearchIndexPhase.Building
    };

    public Task SaveCheckpointAsync(string root, ulong checkpoint, SearchIndexPhase phase, CancellationToken ct = default) =>
        SaveRootStateAsync(root, checkpoint, phase, null, ct);

    internal Task SaveRootStateAsync(string root, ulong checkpoint, SearchIndexPhase phase,
        SearchIndexer.DirectoryError[]? failures, CancellationToken ct, bool includeHidden = false,
        long? lastFullScanTicks = null) =>
        RunAsync(true, (connection, _) =>
        {
            using var transaction = failures == null ? null : connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO search_roots(path,checkpoint,phase,updated_ticks,include_hidden,last_full_scan_ticks)
                VALUES(@root,@checkpoint,@phase,@now,@includeHidden,COALESCE(@lastFullScanTicks, 0))
                ON CONFLICT(path) DO UPDATE SET
                    checkpoint=excluded.checkpoint,
                    phase=excluded.phase,
                    updated_ticks=excluded.updated_ticks,
                    include_hidden=excluded.include_hidden,
                    last_full_scan_ticks=COALESCE(@lastFullScanTicks, search_roots.last_full_scan_ticks)
                WHERE search_roots.checkpoint IS NOT excluded.checkpoint
                    OR search_roots.phase IS NOT excluded.phase
                    OR search_roots.include_hidden IS NOT excluded.include_hidden
                    OR (@lastFullScanTicks IS NOT NULL AND search_roots.last_full_scan_ticks IS NOT @lastFullScanTicks)
                """;
            command.Parameters.AddWithValue("@root", root);
            command.Parameters.AddWithValue("@checkpoint", checkpoint.ToString(CultureInfo.InvariantCulture));
            command.Parameters.AddWithValue("@phase", phase.ToString());
            command.Parameters.AddWithValue("@now", DateTime.UtcNow.Ticks);
            command.Parameters.AddWithValue("@includeHidden", includeHidden ? 1 : 0);
            command.Parameters.AddWithValue("@lastFullScanTicks", (object?)lastFullScanTicks ?? DBNull.Value);
            command.ExecuteNonQuery();
            if (failures != null)
            {
                SaveDirectoryFailures(connection, transaction!, root, failures, ct);
                transaction!.Commit();
            }
            return true;
        }, ct);

    private static void SaveDirectoryFailures(SqliteConnection connection, SqliteTransaction transaction, string root,
        SearchIndexer.DirectoryError[] failures, CancellationToken ct)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("@root", root);
        command.CommandText = "DELETE FROM search_directory_failures WHERE root=@root";
        command.ExecuteNonQuery();
        if (failures.Length == 0) return;
        command.CommandText = """
            INSERT INTO search_directory_failures(root,directory,entry,exception_type,hresult,message)
            VALUES(@root,@directory,@entry,@type,@hresult,@message)
            """;
        var directory = command.Parameters.Add("@directory", SqliteType.Text);
        var entry = command.Parameters.Add("@entry", SqliteType.Text);
        var type = command.Parameters.Add("@type", SqliteType.Text);
        var hresult = command.Parameters.Add("@hresult", SqliteType.Integer);
        var message = command.Parameters.Add("@message", SqliteType.Text);
        command.Prepare();
        foreach (var failure in failures)
        {
            ct.ThrowIfCancellationRequested();
            directory.Value = failure.Directory;
            entry.Value = (object?)failure.Entry ?? DBNull.Value;
            type.Value = failure.ExceptionType;
            hresult.Value = failure.HResult;
            message.Value = failure.Message;
            command.ExecuteNonQuery();
        }
    }

    public static string ScopePredicate(string column) => SqlitePathScope.Match(column);

    /// <summary>
    /// Searches ONLY SQLite document content/OCR (document_segments_fts) and AI tags (ai_tags_trigram_fts)
    /// without joining the derived search_entries filename table. Used when the filename layer is served by .mxi.
    /// </summary>
    public Task<IReadOnlyList<SearchEntry>> SearchContentAndAiPathsAsync(
        string root,
        SearchQuery query,
        SearchOptions options,
        int limit,
        bool includeAiTags,
        CancellationToken ct = default, IPinyinInitials? pinyin = null,
        IReadOnlySet<string>? excludedPaths = null) => RunAsync(false, (connection, _) =>
    {
        if (query.IsEmpty || limit <= 0 || query.NameTerms.Count == 0)
            return (IReadOnlyList<SearchEntry>)Array.Empty<SearchEntry>();

        root = SearchPath.Normalize(root);
        var hasAi = includeAiTags && _hasAiTags && TableHasRows(connection, "ai_tags");
        var hasDocs = TableHasRows(connection, "document_index");
        if (!hasAi && !hasDocs)
            return Array.Empty<SearchEntry>();

        var isRootAll = root == "/";
        var userLibrary = SearchPath.UserLibrary;
        var excludeUserLibrary = !string.IsNullOrEmpty(userLibrary)
                                 && !MxiIndexPolicy.IsWithin(root, userLibrary);

        connection.CreateFunction<string, string, bool>("search_contains",
            (text, foldedTerm) =>
            {
                ct.ThrowIfCancellationRequested();
                return ContainsFolded(text, foldedTerm);
            }, isDeterministic: true);

        using var command = connection.CreateCommand();
        command.CommandTimeout = 8;
        if (!isRootAll) SqlitePathScope.Bind(command, root);
        if (excludeUserLibrary)
        {
            command.Parameters.AddWithValue("@userLib", userLibrary);
            command.Parameters.AddWithValue("@userLibPrefix", userLibrary + Path.DirectorySeparatorChar);
            command.Parameters.AddWithValue("@userLibUpper", userLibrary + (char)(Path.DirectorySeparatorChar + 1));
        }

        var termParameters = new string[query.NameTerms.Count];
        var contentTrigrams = new string?[query.NameTerms.Count];
        var ftsTermIndices = new List<int>(query.NameTerms.Count);
        var nonFtsTermIndices = new List<int>(query.NameTerms.Count);
        for (var i = 0; i < query.NameTerms.Count; i++)
        {
            var parameter = $"@name{i}";
            termParameters[i] = parameter;
            command.Parameters.AddWithValue(parameter, query.NameTerms[i]);
            var trigram = TryFormatContentTrigram(query.NameTerms[i]);
            contentTrigrams[i] = trigram;
            if (trigram != null)
            {
                command.Parameters.AddWithValue($"@cfts{i}", trigram);
                ftsTermIndices.Add(i);
            }
            else
            {
                nonFtsTermIndices.Add(i);
            }
        }
        if (ftsTermIndices.Count > 0)
            command.Parameters.AddWithValue("@cftsOr", string.Join(" OR ", ftsTermIndices.Select(i => contentTrigrams[i]!)));

        static string ExcludeLib(string col) =>
            $"NOT ({col} = @userLib COLLATE BINARY OR ({col} >= @userLibPrefix COLLATE BINARY AND {col} < @userLibUpper COLLATE BINARY))";

        var candLimit = Math.Clamp((long)limit * 4L, 200L, 20_000L);
        command.Parameters.AddWithValue("@candLimit", candLimit);

        var branches = new List<string>(4);
        if (hasAi)
        {
            if (_hasAiTrigramFts && ftsTermIndices.Count > 0)
            {
                var where = new List<string> { "a.rowid IN (SELECT rowid FROM ai_tags_trigram_fts WHERE ai_tags_trigram_fts MATCH @cftsOr)" };
                if (!isRootAll) where.Add(ScopePredicate("a.file_path"));
                if (excludeUserLibrary) where.Add(ExcludeLib("a.file_path"));
                where.Add($"({string.Join(" OR ", ftsTermIndices.Select(i => BuildContentMatchPredicate("a.tag_value", termParameters[i], query.NameTerms[i])))})");
                branches.Add($"SELECT file_path FROM (SELECT DISTINCT a.file_path FROM ai_tags a WHERE {string.Join(" AND ", where)} LIMIT @candLimit)");
            }
            var scanIdx = _hasAiTrigramFts ? nonFtsTermIndices : Enumerable.Range(0, query.NameTerms.Count).ToList();
            if (scanIdx.Count > 0)
            {
                var where = new List<string>();
                if (!isRootAll) where.Add(ScopePredicate("a.file_path"));
                if (excludeUserLibrary) where.Add(ExcludeLib("a.file_path"));
                where.Add($"({string.Join(" OR ", scanIdx.Select(i => BuildContentMatchPredicate("a.tag_value", termParameters[i], query.NameTerms[i])))})");
                branches.Add($"SELECT file_path FROM (SELECT DISTINCT a.file_path FROM ai_tags a WHERE {string.Join(" AND ", where)} LIMIT @candLimit)");
            }
        }
        if (hasDocs)
        {
            if (_hasDocFts && ftsTermIndices.Count > 0)
            {
                var where = new List<string>
                {
                    "ds.rowid IN (SELECT rowid FROM document_segments_fts WHERE document_segments_fts MATCH @cftsOr)",
                    "di.status IN ('Ready','Truncated')"
                };
                if (!isRootAll) where.Add(ScopePredicate("di.path"));
                if (excludeUserLibrary) where.Add(ExcludeLib("di.path"));
                where.Add($"({string.Join(" OR ", ftsTermIndices.Select(i => BuildContentMatchPredicate("ds.text", termParameters[i], query.NameTerms[i])))})");
                branches.Add($"SELECT file_path FROM (SELECT DISTINCT di.path AS file_path FROM document_segments ds JOIN document_index di ON di.path=ds.path WHERE {string.Join(" AND ", where)} LIMIT @candLimit)");
            }
            var scanIdx = _hasDocFts ? nonFtsTermIndices : Enumerable.Range(0, query.NameTerms.Count).ToList();
            if (scanIdx.Count > 0)
            {
                var where = new List<string> { "di.status IN ('Ready','Truncated')" };
                if (!isRootAll) where.Add(ScopePredicate("di.path"));
                if (excludeUserLibrary) where.Add(ExcludeLib("di.path"));
                where.Add($"({string.Join(" OR ", scanIdx.Select(i => BuildContentMatchPredicate("ds.text", termParameters[i], query.NameTerms[i])))})");
                branches.Add($"SELECT file_path FROM (SELECT DISTINCT di.path AS file_path FROM document_segments ds JOIN document_index di ON di.path=ds.path WHERE {string.Join(" AND ", where)} LIMIT @candLimit)");
            }
        }

        if (branches.Count == 0)
            return Array.Empty<SearchEntry>();

        // FTS is a candidate generator. Each bit indicates which source matched a
        // particular literal. Only current sources may satisfy a missing name term.
        var columns = new List<string>();
        for (int i = 0; i < termParameters.Length; i++)
        {
            var doc = hasDocs ? $"EXISTS(SELECT 1 FROM document_segments ds WHERE ds.path=c.file_path AND {BuildContentMatchPredicate("ds.text", termParameters[i], query.NameTerms[i])})" : "0";
            var ai = hasAi ? $"EXISTS(SELECT 1 FROM ai_tags a WHERE a.file_path=c.file_path AND {BuildContentMatchPredicate("a.tag_value", termParameters[i], query.NameTerms[i])})" : "0";
            columns.Add($"({doc}) + 2 * ({ai})");
        }
        command.CommandText = $"""
            WITH c AS ({string.Join(" UNION ", branches)})
            SELECT c.file_path, d.size, d.modified, {(hasAi ? "a.file_modified_at, a.file_size" : "NULL, NULL")},
                   {string.Join(",", columns)}
            FROM c LEFT JOIN document_index d ON d.path=c.file_path AND d.status IN ('Ready','Truncated')
            {(hasAi ? "LEFT JOIN ai_analysis_status a ON a.file_path=c.file_path AND a.analysis_version >= 1" : "")}
            LIMIT @candLimit
            """;

        var best = new SortedSet<(SearchEntry Entry, int DocTerm)>(
            Comparer<(SearchEntry Entry, int DocTerm)>.Create((x, y) =>
            {
                var order = string.CompareOrdinal(x.Entry.NameKey, y.Entry.NameKey);
                return order != 0 ? order : string.CompareOrdinal(x.Entry.Path, y.Entry.Path);
            }));
        using (var reader = command.ExecuteReader())
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var path = reader.GetString(0);
            if (excludedPaths?.Contains(path) == true || !DirectoryAccess.Current.CanAccess(path) ||
                MxiIndexPolicy.IsExcludedOrInsidePackage(root, path)) continue;
            var name = Path.GetFileName(path);
            var extension = Path.GetExtension(name);
            if (!options.IsVisible(path, name, false, root) ||
                query.Extensions.Count > 0 && !query.Extensions.Contains(SearchQuery.Fold(extension.TrimStart('.')))) continue;
            var parent = Path.GetDirectoryName(path) ?? root;
            var parentKey = SearchQuery.Fold(parent);
            if (!query.PathTerms.All(t => parentKey.Contains(t, StringComparison.Ordinal))) continue;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;
                var attrs = info.Attributes;
                var size = info.Length;
                var modified = info.LastWriteTimeUtc.Ticks;
                bool docOk = !reader.IsDBNull(1) && reader.GetInt64(1) == size && reader.GetInt64(2) == modified;
                bool aiOk = !reader.IsDBNull(3) && reader.GetInt64(3) == info.LastWriteTime.Ticks &&
                    (reader.IsDBNull(4) || reader.GetInt64(4) == size);
                if (!docOk && !reader.IsDBNull(1) && (attrs & FileAttributes.ReparsePoint) == 0) QueueReindex(path);
                if (!docOk && !aiOk) continue;

                var key = SearchQuery.Fold(name);
                var initials = options.UsePinyin && pinyin != null && !Ascii.IsValid(name)
                    ? SearchQuery.Fold(pinyin.GetInitials(name)) : "";
                int docTerm = -1;
                bool matches = true, content = false;
                for (int i = 0; i < query.NameTerms.Count; i++)
                {
                    var sources = reader.GetInt32(i + 5);
                    var term = query.NameTerms[i];
                    if (docOk && (sources & 1) != 0) { if (docTerm < 0) docTerm = i; content = true; }
                    else if (aiOk && (sources & 2) != 0) content = true;
                    else if (!key.Contains(term, StringComparison.Ordinal) && !initials.Contains(term, StringComparison.Ordinal))
                    { matches = false; break; }
                }
                if (!matches || !content) continue;
                best.Add((new SearchEntry(path, name, parent, extension, key, initials, parentKey, size,
                    false, (attrs & FileAttributes.Hidden) != 0, info.CreationTimeUtc.Ticks, modified,
                    (attrs & FileAttributes.ReparsePoint) != 0) { ContentHit = true }, docTerm));
                if (best.Count > limit) best.Remove(best.Max);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        Dictionary<int, List<string>>? docPathsByTerm = null;
        foreach (var (entry, docTerm) in best)
        {
            if (docTerm < 0) continue;
            docPathsByTerm ??= new Dictionary<int, List<string>>();
            if (!docPathsByTerm.TryGetValue(docTerm, out var list))
                docPathsByTerm[docTerm] = list = new List<string>();
            list.Add(entry.Path);
        }

        Dictionary<string, IReadOnlyList<DocumentMatch>>? matchesByPath = null;
        if (docPathsByTerm != null)
        {
            matchesByPath = new Dictionary<string, IReadOnlyList<DocumentMatch>>(StringComparer.Ordinal);
            foreach (var (docTerm, paths) in docPathsByTerm)
            {
                foreach (var (p, matches) in ReadMatchesBatch(connection, paths, query.NameTerms[docTerm], ct))
                    matchesByPath[p] = matches;
            }
        }

        var results = new List<SearchEntry>(best.Count);
        foreach (var (entry, docTerm) in best)
        {
            ct.ThrowIfCancellationRequested();
            if (docTerm >= 0 && matchesByPath != null && matchesByPath.TryGetValue(entry.Path, out var matches))
                results.Add(entry with { ContentMatches = matches });
            else
                results.Add(entry);
        }
        return results;
    }, ct);

    private static Dictionary<string, IReadOnlyList<DocumentMatch>> ReadMatchesBatch(
        SqliteConnection connection, IReadOnlyList<string> paths, string query, CancellationToken ct)
    {
        var byPath = new Dictionary<string, List<DocumentMatch>>(paths.Count, StringComparer.Ordinal);
        if (paths.Count == 0) return [];
        var foldedQuery = query.Length == 0 ? string.Empty : SearchQuery.Fold(query);
        var invariant = foldedQuery.Length > 0 && IsCaseAndNfcInvariant(foldedQuery);
        var simpleFold = foldedQuery.Length > 0 && !invariant && IsSimpleFoldTerm(foldedQuery);

        const int chunkSize = 200;
        for (var offset = 0; offset < paths.Count; offset += chunkSize)
        {
            ct.ThrowIfCancellationRequested();
            var take = Math.Min(chunkSize, paths.Count - offset);
            using var command = connection.CreateCommand();
            var paramNames = new string[take];
            for (var i = 0; i < take; i++)
            {
                var pName = $"@p{i}";
                paramNames[i] = pName;
                command.Parameters.AddWithValue(pName, paths[offset + i]);
            }
            var inClause = string.Join(",", paramNames);
            if (invariant)
            {
                command.CommandText = $"SELECT path, text, location FROM document_segments WHERE path IN ({inClause}) AND instr(text, @q) > 0 ORDER BY path, ordinal";
                command.Parameters.AddWithValue("@q", foldedQuery);
            }
            else if (simpleFold)
            {
                command.CommandText = $"SELECT path, text, location FROM document_segments WHERE path IN ({inClause}) AND instr(upper(text), @q) > 0 ORDER BY path, ordinal";
                command.Parameters.AddWithValue("@q", foldedQuery);
            }
            else
            {
                command.CommandText = $"SELECT path, text, location FROM document_segments WHERE path IN ({inClause}) ORDER BY path, ordinal";
            }

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                ct.ThrowIfCancellationRequested();
                var path = reader.GetString(0);
                if (byPath.TryGetValue(path, out var list) && list.Count >= 20)
                    continue;
                var text = reader.GetString(1);
                if (foldedQuery.Length > 0 && !invariant && !ContainsFolded(text, foldedQuery))
                    continue;
                if (list == null)
                    byPath[path] = list = new List<DocumentMatch>(4);
                var at = query.Length == 0 ? 0 : text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                var start = Math.Max(0, at - 80);
                var snippet = text.Substring(start, Math.Min(320, text.Length - start));
                if (start > 0) snippet = "…" + snippet;
                if (start + 320 < text.Length) snippet += "…";
                if (JsonSerializer.Deserialize(reader.GetString(2), AppJsonContext.Default.DocumentLocation) is { } location)
                    list.Add(new(snippet, location));
            }
        }

        var result = new Dictionary<string, IReadOnlyList<DocumentMatch>>(byPath.Count, StringComparer.Ordinal);
        foreach (var (k, v) in byPath) result[k] = v;
        return result;
    }

    private static SearchEntry ReadEntry(SqliteDataReader reader) => ReadEntry(reader, reader.GetString(2), reader.GetString(6));

    private static SearchEntry ReadEntry(SqliteDataReader reader, string parent, string parentKey) => new(
        reader.GetString(0), reader.GetString(1), parent, reader.GetString(3),
        reader.GetString(4), reader.GetString(5), parentKey, reader.GetInt64(7),
        reader.GetInt32(8) != 0, reader.GetInt32(9) != 0, reader.GetInt64(10), reader.GetInt64(11), reader.GetInt32(12) != 0);
}
