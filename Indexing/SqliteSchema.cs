using MacExplorer.Models;
using MacExplorer.Services.Impl;
using Microsoft.Data.Sqlite;

namespace MacExplorer.Indexing;

public static class SqliteSchema
{
    public const int CurrentVersion = 19;

    /// <summary>
    /// Historical application-owned tables explicitly retired from the schema.
    /// Unknown tables (e.g. extensions) are never touched automatically.
    /// </summary>
    internal static readonly string[] RetiredTables =
    [
        "home_file_observations",
        "home_saved_directories",
        "home_saved_files",
        "home_saved_pending",
        "home_saved_scopes",
        "search_packages",
        "search_type_policy",
        "saved_searches",
        "face_corrections",
        "files_fts",
        "files",
        "directories",
        "icon_cache"
    ];

    /// <summary>
    /// Whether FTS5 is available (set during Initialize).
    /// </summary>
    public static bool IsFts5Available { get; private set; }

    public static void EnsureInitialized(DatabaseConnectionFactory factory)
    {
        using var connection = factory.GetConnection();
        Initialize(connection);
    }

    public static void Initialize(SqliteConnection connection)
    {
        if (TryCheckUpToDate(connection))
            return;

        using var transaction = connection.BeginTransaction();

        // Create schema_version table
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS schema_version (
                version INTEGER PRIMARY KEY
            )
            """, transaction);

        IsFts5Available = DetectFts5Available(connection, transaction);

        // Run migrations based on current stored version
        var storedVersion = GetStoredVersion(connection, transaction);
        var isTrulyEmpty = storedVersion == 0 && !HasTable(connection, "pinned_folders", transaction);
        if (isTrulyEmpty)
        {
            CreateFreshSchema(connection, transaction);
        }
        else
        {
            if (storedVersion < 2)
                MigrateToV2(connection, transaction);
            if (storedVersion < 3)
                MigrateToV3(connection, transaction);
            if (storedVersion < 4)
                MigrateToV4(connection, transaction);
            if (storedVersion < 5)
                MigrateToV5(connection, transaction);
            if (storedVersion < 6)
                MigrateToV6(connection, transaction);
            if (storedVersion < 7)
                MigrateToV7(connection, transaction);

            if (storedVersion < 8)
                FileTagSchema.MigrateCollections(connection, transaction);

            if (storedVersion < 9)
                MigrateToV9(connection, transaction);

            if (storedVersion < 11)
                FileTagSchema.Ensure(connection, transaction);

            FeatureUpgradeSchema.Ensure(connection, transaction);
            if (storedVersion < 14)
                MigrateToV14(connection, transaction);
            if (storedVersion < 15)
                ExecuteNonQuery(connection, "CREATE INDEX IF NOT EXISTS idx_pf_folder_path ON pinned_folders(folder_path)", transaction);
            if (storedVersion < 16)
                DropRetiredTables(connection, transaction);
            if (storedVersion < 17)
                MigrateToV17(connection, transaction);
            if (storedVersion < 18)
                DropRetiredTables(connection, transaction);
            if (storedVersion < 19)
                MigrateToV19(connection, transaction);
        }

        // Record current version
        ExecuteNonQuery(connection, """
            INSERT OR REPLACE INTO schema_version (version) VALUES (@version)
            """, transaction,
            ("@version", CurrentVersion));

        transaction.Commit();
    }

    private static void CreateFreshSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        MigrateToV2(connection, transaction);
        MigrateToV3(connection, transaction);
        MigrateToV4(connection, transaction);

        // Create final v18 pinned_folders & pinned_folder_groups directly without legacy RENAME/ALTER/DROP steps.
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS pinned_folder_groups (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                sort_order INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS pinned_folders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                group_id INTEGER NOT NULL DEFAULT 0,
                folder_path TEXT NOT NULL,
                display_name TEXT NOT NULL,
                sort_order INTEGER NOT NULL DEFAULT 0,
                pinned_at INTEGER NOT NULL,
                UNIQUE(group_id, folder_path)
            );
            CREATE INDEX IF NOT EXISTS idx_pf_sort_order ON pinned_folders(group_id, sort_order);
            CREATE INDEX IF NOT EXISTS idx_pf_folder_path ON pinned_folders(folder_path);
            """, transaction);

        MigrateToV6(connection, transaction);

        // Seed final open_with_apps rows directly without two follow-up UPDATE passes.
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS open_with_apps (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                bundle_id TEXT NOT NULL UNIQUE,
                label TEXT NOT NULL,
                is_top_level INTEGER NOT NULL DEFAULT 1,
                sort_order INTEGER NOT NULL DEFAULT 0,
                icon_base64 TEXT,
                created_at TEXT NOT NULL DEFAULT (datetime('now'))
            )
            """, transaction);
        var seededEditors = new[]
        {
            ("com.microsoft.VSCode", "VS Code", 0, 2),
            ("com.todesktop.230313mzl4w4u92", "Cursor", 0, 3),
            ("dev.kiro.desktop", "Kiro", 0, 4),
            ("com.qoder.ide", "Qoder", 0, 5),
        };
        foreach (var (bundleId, label, isTopLevel, sortOrder) in seededEditors)
        {
            ExecuteNonQuery(connection, """
                INSERT OR IGNORE INTO open_with_apps (bundle_id, label, is_top_level, sort_order)
                VALUES (@bundleId, @label, @isTopLevel, @sortOrder)
                """, transaction,
                ("@bundleId", bundleId),
                ("@label", label),
                ("@isTopLevel", isTopLevel),
                ("@sortOrder", sortOrder));
        }
        if (!OperatingSystem.IsWindows())
        {
            ExecuteNonQuery(connection, """
                INSERT OR IGNORE INTO open_with_apps (bundle_id, label, is_top_level, sort_order)
                VALUES (@bundleId, @label, 1, @sortOrder)
                """, transaction,
                ("@bundleId", BuiltInOpenWithActions.RevealInFinderBundleId),
                ("@label", BuiltInOpenWithActions.RevealInFinderLabel),
                ("@sortOrder", 0));
        }
        ExecuteNonQuery(connection, """
            INSERT OR IGNORE INTO open_with_apps (bundle_id, label, is_top_level, sort_order)
            VALUES (@bundleId, @label, 1, @sortOrder)
            """, transaction,
            ("@bundleId", BuiltInOpenWithActions.OpenInTerminalBundleId),
            ("@label", OperatingSystem.IsWindows() ? BuiltInOpenWithActions.WindowsTerminalLabel : BuiltInOpenWithActions.OpenInTerminalLabel),
            ("@sortOrder", 1));

        FileTagSchema.Ensure(connection, transaction);
        FeatureUpgradeSchema.Ensure(connection, transaction);
        MigrateToV19(connection, transaction);
    }

    private static void MigrateToV19(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS folder_sizes (
                path TEXT PRIMARY KEY,
                size_bytes INTEGER NOT NULL,
                file_count INTEGER NOT NULL DEFAULT 0,
                dir_count INTEGER NOT NULL DEFAULT 0,
                is_complete INTEGER NOT NULL DEFAULT 1,
                source INTEGER NOT NULL DEFAULT 0,
                computed_at_utc_ticks INTEGER NOT NULL,
                first_dirty_at_utc_ticks INTEGER,
                last_dirty_at_utc_ticks INTEGER,
                pending_change_count INTEGER NOT NULL DEFAULT 0,
                state INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_folder_sizes_state
                ON folder_sizes(state, first_dirty_at_utc_ticks);
            """, transaction);
    }

    private static void MigrateToV17(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var column = connection.CreateCommand();
        column.Transaction = transaction;
        column.CommandText = "SELECT count(*) FROM pragma_table_info('pinned_folder_groups') WHERE name='sort_order'";
        if (Convert.ToInt32(column.ExecuteScalar()) > 0) return;

        ExecuteNonQuery(connection, """
            ALTER TABLE pinned_folder_groups ADD COLUMN sort_order INTEGER NOT NULL DEFAULT 0;
            UPDATE pinned_folder_groups SET sort_order = id;
            """, transaction);
    }

    private static void DropRetiredTables(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            DROP TRIGGER IF EXISTS files_ai;
            DROP TRIGGER IF EXISTS files_ad;
            DROP TRIGGER IF EXISTS files_au;
            """, transaction);
        foreach (var table in RetiredTables)
            ExecuteNonQuery(connection, $"DROP TABLE IF EXISTS \"{table}\"", transaction);
    }

    private static void MigrateToV14(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS pinned_folder_groups (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL
            );
            """, transaction);
        using var column = connection.CreateCommand();
        column.Transaction = transaction;
        column.CommandText = "SELECT count(*) FROM pragma_table_info('pinned_folders') WHERE name='group_id'";
        if (Convert.ToInt32(column.ExecuteScalar()) > 0) return;
        ExecuteNonQuery(connection, """
            ALTER TABLE pinned_folders RENAME TO pinned_folders_legacy;
            CREATE TABLE pinned_folders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                group_id INTEGER NOT NULL DEFAULT 0,
                folder_path TEXT NOT NULL,
                display_name TEXT NOT NULL,
                sort_order INTEGER NOT NULL DEFAULT 0,
                pinned_at INTEGER NOT NULL,
                UNIQUE(group_id, folder_path)
            );
            INSERT INTO pinned_folders(id, folder_path, display_name, sort_order, pinned_at)
                SELECT id, folder_path, display_name, sort_order, pinned_at FROM pinned_folders_legacy;
            DROP TABLE pinned_folders_legacy;
            CREATE INDEX idx_pf_sort_order ON pinned_folders(group_id, sort_order);
            """, transaction);
    }

    private static int GetStoredVersion(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_version";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static bool HasTable(SqliteConnection connection, string tableName, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name=$name";
        cmd.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    private static void MigrateToV2(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS collections (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                icon TEXT,
                sort_order INTEGER NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL
            )
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS collection_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                collection_id INTEGER NOT NULL,
                file_path TEXT NOT NULL,
                added_at INTEGER NOT NULL,
                UNIQUE(collection_id, file_path)
            )
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_ci_collection_id ON collection_items(collection_id)
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_ci_file_path ON collection_items(file_path)
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS file_ratings (
                file_path TEXT PRIMARY KEY,
                rating INTEGER NOT NULL DEFAULT 0,
                updated_at INTEGER NOT NULL
            )
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_fr_rating ON file_ratings(rating)
            """, transaction);

        System.Diagnostics.Debug.WriteLine("Schema migrated to v2: collections, collection_items, file_ratings");
    }

    private static void MigrateToV3(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS app_settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            )
            """, transaction);

        System.Diagnostics.Debug.WriteLine("Schema migrated to v3: app_settings");
    }

    private static void MigrateToV4(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS frequent_folders (
                path TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                visit_count INTEGER NOT NULL DEFAULT 1,
                last_visited INTEGER NOT NULL
            )
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_ff_visit_count ON frequent_folders(visit_count DESC)
            """, transaction);

        System.Diagnostics.Debug.WriteLine("Schema migrated to v4: frequent_folders");
    }

    private static void MigrateToV5(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS pinned_folders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                folder_path TEXT NOT NULL UNIQUE,
                display_name TEXT NOT NULL,
                sort_order INTEGER NOT NULL DEFAULT 0,
                pinned_at INTEGER NOT NULL
            )
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_pf_sort_order ON pinned_folders(sort_order)
            """, transaction);

        System.Diagnostics.Debug.WriteLine("Schema migrated to v5: pinned_folders");
    }

    private static void MigrateToV6(SqliteConnection connection, SqliteTransaction transaction)
    {
        // AI analysis status — tracks which files have been analyzed (per-file granularity for resume)
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS ai_analysis_status (
                file_path TEXT PRIMARY KEY,
                file_modified_at INTEGER NOT NULL,
                analyzed_at INTEGER NOT NULL,
                analysis_version INTEGER NOT NULL DEFAULT 1
            )
            """, transaction);

        // AI tags — stores all AI-detected tags
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS ai_tags (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                file_path TEXT NOT NULL,
                tag_type TEXT NOT NULL,
                tag_value TEXT NOT NULL,
                confidence REAL NOT NULL DEFAULT 0,
                created_at INTEGER NOT NULL
            )
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_ai_tags_file_path ON ai_tags(file_path)
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_ai_tags_type_value ON ai_tags(tag_type, tag_value)
            """, transaction);

        // AI tags FTS5 for full-text search on tag values
        TryCreateAiTagsFts5(connection, transaction);

        // Face observations — raw face detection data per image
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS face_observations (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                file_path TEXT NOT NULL,
                cluster_id INTEGER,
                bounding_box_x REAL NOT NULL,
                bounding_box_y REAL NOT NULL,
                bounding_box_w REAL NOT NULL,
                bounding_box_h REAL NOT NULL,
                feature_print BLOB,
                created_at INTEGER NOT NULL
            )
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_fo_file_path ON face_observations(file_path)
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE INDEX IF NOT EXISTS idx_fo_cluster_id ON face_observations(cluster_id)
            """, transaction);

        // Face clusters — named face groups
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS face_clusters (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                display_name TEXT,
                representative_face_id INTEGER,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL
            )
            """, transaction);

        System.Diagnostics.Debug.WriteLine("Schema migrated to v6: ai_analysis_status, ai_tags, ai_tags_fts, face_observations, face_clusters");
    }

    private static void MigrateToV7(SqliteConnection connection, SqliteTransaction transaction)
    {
        ExecuteNonQuery(connection, """
            CREATE TABLE IF NOT EXISTS open_with_apps (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                bundle_id TEXT NOT NULL UNIQUE,
                label TEXT NOT NULL,
                is_top_level INTEGER NOT NULL DEFAULT 1,
                sort_order INTEGER NOT NULL DEFAULT 0,
                icon_base64 TEXT,
                created_at TEXT NOT NULL DEFAULT (datetime('now'))
            )
            """, transaction);

        // Insert default editors
        var defaults = new[]
        {
            ("com.microsoft.VSCode", "VS Code", 1, 0),
            ("com.todesktop.230313mzl4w4u92", "Cursor", 1, 1),
            ("dev.kiro.desktop", "Kiro", 1, 2),
            ("com.qoder.ide", "Qoder", 1, 3),
        };

        foreach (var (bundleId, label, isTopLevel, sortOrder) in defaults)
        {
            ExecuteNonQuery(connection, """
                INSERT OR IGNORE INTO open_with_apps (bundle_id, label, is_top_level, sort_order)
                VALUES (@bundleId, @label, @isTopLevel, @sortOrder)
                """, transaction,
                ("@bundleId", bundleId),
                ("@label", label),
                ("@isTopLevel", isTopLevel),
                ("@sortOrder", sortOrder));
        }

        System.Diagnostics.Debug.WriteLine("Schema migrated to v7: open_with_apps");
    }

    private static void MigrateToV9(SqliteConnection connection, SqliteTransaction transaction)
    {
        // "在 Finder 中显示" / "在终端中打开" become configurable menu entries and the
        // seeded editors move into the "打开方式" submenu by default.
        ExecuteNonQuery(connection, """
            UPDATE open_with_apps
            SET is_top_level = 0
            WHERE bundle_id IN ('com.microsoft.VSCode', 'com.todesktop.230313mzl4w4u92', 'dev.kiro.desktop', 'com.qoder.ide')
            """, transaction);

        ExecuteNonQuery(connection, "UPDATE open_with_apps SET sort_order = sort_order + 2", transaction);

        if (!OperatingSystem.IsWindows())
        {
            ExecuteNonQuery(connection, """
                INSERT OR IGNORE INTO open_with_apps (bundle_id, label, is_top_level, sort_order)
                VALUES (@bundleId, @label, 1, @sortOrder)
                """, transaction,
                ("@bundleId", BuiltInOpenWithActions.RevealInFinderBundleId),
                ("@label", BuiltInOpenWithActions.RevealInFinderLabel),
                ("@sortOrder", 0));
        }

        ExecuteNonQuery(connection, """
            INSERT OR IGNORE INTO open_with_apps (bundle_id, label, is_top_level, sort_order)
            VALUES (@bundleId, @label, 1, @sortOrder)
            """, transaction,
            ("@bundleId", BuiltInOpenWithActions.OpenInTerminalBundleId),
            ("@label", OperatingSystem.IsWindows() ? BuiltInOpenWithActions.WindowsTerminalLabel : BuiltInOpenWithActions.OpenInTerminalLabel),
            ("@sortOrder", 1));

        System.Diagnostics.Debug.WriteLine("Schema migrated to v9: built-in open-with actions");
    }

    private static void TryCreateAiTagsFts5(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (!IsFts5Available) return;

        // Check if already exists
        try
        {
            using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT 1 FROM ai_tags_fts LIMIT 0";
            check.ExecuteNonQuery();
            return;
        }
        catch { }

        string[] tokenizers =
        [
            "tokenize='unicode61 categories L* N* Co'",
            "tokenize='unicode61'",
            "tokenize='ascii'"
        ];

        bool created = false;
        foreach (var tokenizer in tokenizers)
        {
            try
            {
                ExecuteNonQuery(connection, $"""
                    CREATE VIRTUAL TABLE IF NOT EXISTS ai_tags_fts USING fts5(
                        tag_value,
                        content='ai_tags',
                        content_rowid='id',
                        {tokenizer}
                    )
                    """, transaction);
                created = true;
                break;
            }
            catch { }
        }

        if (!created)
        {
            try
            {
                ExecuteNonQuery(connection, """
                    CREATE VIRTUAL TABLE IF NOT EXISTS ai_tags_fts USING fts5(
                        tag_value,
                        content='ai_tags',
                        content_rowid='id'
                    )
                    """, transaction);
            }
            catch { return; }
        }

        // Create triggers to keep FTS in sync
        ExecuteNonQuery(connection, """
            CREATE TRIGGER IF NOT EXISTS ai_tags_ai AFTER INSERT ON ai_tags BEGIN
                INSERT INTO ai_tags_fts(rowid, tag_value) VALUES (new.id, new.tag_value);
            END
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE TRIGGER IF NOT EXISTS ai_tags_ad AFTER DELETE ON ai_tags BEGIN
                INSERT INTO ai_tags_fts(ai_tags_fts, rowid, tag_value) VALUES ('delete', old.id, old.tag_value);
            END
            """, transaction);

        ExecuteNonQuery(connection, """
            CREATE TRIGGER IF NOT EXISTS ai_tags_au AFTER UPDATE ON ai_tags BEGIN
                INSERT INTO ai_tags_fts(ai_tags_fts, rowid, tag_value) VALUES ('delete', old.id, old.tag_value);
                INSERT INTO ai_tags_fts(rowid, tag_value) VALUES (new.id, new.tag_value);
            END
            """, transaction);
    }

    private static bool TryCheckUpToDate(SqliteConnection connection)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                SELECT
                    (SELECT COALESCE(MAX(version), 0) FROM schema_version),
                    (SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name IN ('directory_preferences', 'document_index', 'document_segments', 'folder_sizes')),
                    (SELECT COUNT(*) FROM pragma_table_info('document_index') WHERE name='retry_after')
                """;
            using var reader = cmd.ExecuteReader();
            if (!reader.Read() || reader.GetInt32(0) != CurrentVersion || reader.GetInt32(1) != 4 || reader.GetInt32(2) == 0)
                return false;
            IsFts5Available = DetectFts5Available(connection, null);
            return true;
        }
        catch (SqliteException)
        {
            return false;
        }
    }

    private static bool DetectFts5Available(SqliteConnection connection, SqliteTransaction? transaction)
    {
        try
        {
            using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "SELECT sqlite_compileoption_used('ENABLE_FTS5')";
            return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
        }
        catch
        {
            return false;
        }
    }

    private static void ExecuteNonQuery(SqliteConnection connection, string sql, SqliteTransaction transaction, params (string name, object value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }
        command.ExecuteNonQuery();
    }
}
