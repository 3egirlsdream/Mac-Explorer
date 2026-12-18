using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Indexing;
using MacExplorer.Services.Impl;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "DirectoryIndexIncremental")]
public sealed class DirectoryIndexIncrementalTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fkfinder-index-" + Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _db;
    private readonly DatabaseConnectionFactory _factory;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public DirectoryIndexIncrementalTests()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, "index.db");
        _factory = new DatabaseConnectionFactory(path);
        SqliteSchema.EnsureInitialized(_factory);
        _db = _factory.GetConnection();
    }

    [Theory]
    [Trait("Kind", "Unit")]
    [InlineData("file_tags", "file_path")]
    [InlineData("pending_tag_changes", "file_path")]
    [InlineData("file_ratings", "file_path")]
    [InlineData("pinned_folders", "folder_path")]
    [InlineData("ai_tags", "file_path")]
    [InlineData("ai_analysis_status", "file_path")]
    [InlineData("face_observations", "file_path")]
    [InlineData("document_index", "path")]
    [InlineData("document_segments", "path")]
    public void SubtreeUpdateSeeksBothTheExactPathAndTheDescendantRange(string table, string column)
    {
        using var command = _db.CreateCommand();
        command.CommandText = $"EXPLAIN QUERY PLAN UPDATE {table} SET {column} = @destination WHERE {SqlitePathScope.Match(column)}";
        command.Parameters.AddWithValue("@destination", "/moved");
        SqlitePathScope.Bind(command, "/data/子%_");
        using var reader = command.ExecuteReader();
        var steps = new List<string>();
        while (reader.Read()) steps.Add(reader.GetString(3));
        Assert.Contains(steps, step => step.StartsWith($"SEARCH {table} ") && step.Contains($"({column}=?)"));
        Assert.Contains(steps, step => step.StartsWith($"SEARCH {table} ") && step.Contains($"({column}>? AND {column}<?)"));
        Assert.DoesNotContain(steps, step => step.StartsWith($"SCAN {table}"));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void V18MigrationDropsLegacyFileCacheTablesAndTriggersIdempotently()
    {
        Execute("""
            CREATE TABLE files (path TEXT PRIMARY KEY, name TEXT NOT NULL, parent_path TEXT NOT NULL);
            CREATE VIRTUAL TABLE files_fts USING fts5(name, path, content='files', content_rowid='rowid');
            CREATE TRIGGER files_ai AFTER INSERT ON files BEGIN
                INSERT INTO files_fts(rowid, name, path) VALUES (new.rowid, new.name, new.path);
            END;
            CREATE TRIGGER files_ad AFTER DELETE ON files BEGIN
                INSERT INTO files_fts(files_fts, rowid, name, path) VALUES ('delete', old.rowid, old.name, old.path);
            END;
            CREATE TRIGGER files_au AFTER UPDATE OF name, path ON files BEGIN
                INSERT INTO files_fts(files_fts, rowid, name, path) VALUES ('delete', old.rowid, old.name, old.path);
                INSERT INTO files_fts(rowid, name, path) VALUES (new.rowid, new.name, new.path);
            END;
            CREATE TABLE directories (path TEXT PRIMARY KEY, file_count INTEGER NOT NULL DEFAULT 0);
            CREATE TABLE icon_cache (app_path TEXT PRIMARY KEY, icon_base64 TEXT NOT NULL);
            INSERT INTO files VALUES('/data/old.txt', 'old.txt', '/data');
            INSERT INTO directories VALUES('/data', 1);
            INSERT INTO icon_cache VALUES('/Applications/Test.app', 'abc');
            INSERT OR REPLACE INTO app_settings VALUES('keep_key', 'keep_value');
            DELETE FROM schema_version; INSERT INTO schema_version VALUES(17);
            """);

        SqliteSchema.Initialize(_db);
        SqliteSchema.Initialize(_db);

        Assert.Equal(SqliteSchema.CurrentVersion, Scalar("SELECT MAX(version) FROM schema_version"));
        Assert.True(SqliteSchema.IsFts5Available);
        foreach (var table in new[] { "files", "files_fts", "directories", "icon_cache" })
            Assert.Equal(0, Scalar($"SELECT count(*) FROM sqlite_master WHERE type='table' AND name='{table}'"));
        foreach (var trigger in new[] { "files_ai", "files_ad", "files_au" })
            Assert.Equal(0, Scalar($"SELECT count(*) FROM sqlite_master WHERE type='trigger' AND name='{trigger}'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM app_settings WHERE key='keep_key' AND value='keep_value'"));
        Assert.Equal(1, Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name='ai_tags_fts'"));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task AiViewModelResolvesCategoryEntriesFromFileServiceAndSkipsMissingFiles()
    {
        using var aiTags = new AiTagService(_factory);
        var present = Path.Combine(_root, "cat.jpg");
        var missing = Path.Combine(_root, "deleted.jpg");
        await File.WriteAllTextAsync(present, "img", Ct);
        await aiTags.SaveAnalysisResultAsync(present, File.GetLastWriteTime(present).Ticks, new()
        {
            Classifications = [new() { TagType = "object", DisplayName = "猫", Confidence = 0.9f }]
        }, Ct);
        await aiTags.SaveAnalysisResultAsync(missing, DateTime.UtcNow.Ticks, new()
        {
            Classifications = [new() { TagType = "object", DisplayName = "猫", Confidence = 0.9f }]
        }, Ct);

        var vm = new ViewModels.AiViewModel(aiTagService: aiTags, fileService: new Platforms.MacCatalyst.Services.MacFileService());
        System.Collections.ObjectModel.ObservableCollection<Models.FileSystemEntry>? loaded = null;
        await vm.LoadAiCategoryEntriesAsync("object", "猫", entries => loaded = entries);

        Assert.NotNull(loaded);
        var item = Assert.Single(loaded!);
        Assert.Equal(present, item.FullPath);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task RecordingVisitReturnsToUiWhileAnotherConnectionHoldsWriteLock()
    {
        using var service = new FrequentFolderService(_factory, "/home");
        using var release = new ManualResetEventSlim();
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = Task.Run(() =>
        {
            using var connection = _factory.GetConnection();
            using var transaction = connection.BeginTransaction();
            ready.SetResult();
            release.Wait(TimeSpan.FromSeconds(10));
            transaction.Commit();
        });
        await ready.Task.WaitAsync(Ct);
        Task record;
        try
        {
            record = service.RecordVisitAsync("/home/projects");
            Assert.False(blocker.IsCompleted);
            Assert.False(release.IsSet);
            await Dispatcher.UIThread.InvokeAsync(() => Assert.True(Dispatcher.UIThread.CheckAccess()));
            Assert.False(blocker.IsCompleted);
        }
        finally { release.Set(); }
        await blocker;
        await record.WaitAsync(Ct);
        Assert.Equal(1, Scalar("SELECT visit_count FROM frequent_folders WHERE path='/home/projects'"));
    }

    private void Execute(string sql) { using var cmd = _db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    private long Scalar(string sql) { using var cmd = _db.CreateCommand(); cmd.CommandText = sql; return Convert.ToInt64(cmd.ExecuteScalar()); }
    public void Dispose() { _db.Dispose(); SqliteConnection.ClearAllPools(); Directory.Delete(_root, true); }
}
