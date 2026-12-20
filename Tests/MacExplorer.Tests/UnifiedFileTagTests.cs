using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "UnifiedFileTag")]
public sealed class UnifiedFileTagTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "fkfinder-unified-tags-" + Guid.NewGuid().ToString("N"));
    private DatabaseConnectionFactory Factory => new(Path.Combine(_directory, "tags.db"));
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task StableReadsDoNotWriteAndExternalChangesInvalidateDefinitions()
    {
        var store = new MemoryStore();
        store.Files["/cached"] = [new("Project", 3), new("Red")];
        using var service = new FileTagService(Factory, store: store);
        await service.GetFileTagsAsync("/cached");
        using var observer = Factory.GetConnection();
        long Version()
        {
            using var cmd = observer.CreateCommand(); cmd.CommandText = "PRAGMA data_version";
            return (long)cmd.ExecuteScalar()!;
        }
        var version = Version();
        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(2, (await service.GetFileTagsAsync("/cached")).Count);
            await service.GetSidebarTagsAsync();
        }
        await service.ReplaceFileTagsAsync("/cached", ["Project", "红色"]);
        Assert.Equal(version, Version());
        Execute(observer, "UPDATE tag_definitions SET display_name_override = 'Priority' WHERE name = '红色'; INSERT INTO file_tags VALUES('/other','Project',0,1)");
        var refreshed = await service.GetSidebarTagsAsync();
        Assert.Equal("Priority", refreshed.Single(t => t.Name == "红色").DisplayName);
        Assert.Equal(2, refreshed.Single(t => t.Name == "Project").ItemCount);
        store.Files["/cached"] = [new("Project", 5)];
        Assert.Equal(5, Assert.Single(await service.GetFileTagsAsync("/cached")).ColorId);
        Assert.Equal(0, (await service.GetSidebarTagsAsync()).Single(t => t.Name == "红色").ItemCount);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task BatchSelectionDeduplicatesPathsAndNotifiesOnceWithCurrentCounts()
    {
        var store = new MemoryStore();
        store.Files["/first"] = [new("Shared"), new("One")];
        store.Files["/second"] = [new("shared")];
        using var service = new FileTagService(Factory, store: store);
        var notifications = 0;
        service.TagsChanged += (_, _) => notifications++;
        var snapshot = await service.GetFileTagSelectionAsync(["/first", "/second", "/first"]);
        Assert.Equal(2, snapshot.Membership["SHARED"]);
        Assert.Equal(1, snapshot.Membership["One"]);
        Assert.Equal(2, snapshot.Tags.Single(t => t.Name == "Shared").ItemCount);
        Assert.Equal(1, notifications);
        await service.GetFileTagSelectionAsync(["/first", "/second"]);
        Assert.Equal(1, notifications);
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.GetFileTagSelectionAsync(["/first"], cancelled.Token));
        Assert.Equal(2, (await service.GetFileTagSelectionAsync(["/first", "/second"])).Membership["shared"]);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task SystemAliasPersistsWithoutChangingIdentityMembershipOrNativeTags()
    {
        var store = new MemoryStore();
        var red = FileTagCatalog.FinderColors[0];
        store.Files["/alias-file"] = [new(red.Name, red.ColorId)];
        using (var service = new FileTagService(Factory, store: store))
        {
            var parent = await service.CreateTagAsync("收藏");
            await service.MoveTagAsync(red, parent.Name, 0);
            await service.SetTagPinnedAsync(red, true);
            await service.GetFileTagsAsync("/alias-file");
            var renamed = 0; var changed = 0;
            service.TagRenamed += (_, _) => renamed++;
            service.TagsChanged += (_, _) => changed++;
            await service.RenameTagAsync(red, "  紧急  ");
            var updated = (await service.GetSidebarTagsAsync()).Single(t => t.Name == red.Name);
            Assert.Equal("紧急", updated.DisplayName);
            Assert.Equal("紧急", updated.DisplayNameOverride);
            Assert.Equal(red.VirtualPath, updated.VirtualPath);
            Assert.Equal(red.ColorId, updated.ColorId);
            Assert.True(updated.IsPinned);
            Assert.Equal(parent.Name, updated.ParentName);
            Assert.Equal(0, renamed); Assert.Equal(1, changed);
            await service.RetryPendingAsync();
            Assert.Equal(new[] { new NativeFileTag(red.Name, red.ColorId) }, store.Files["/alias-file"]);
            Assert.Equal(red.Name, Assert.Single(await service.GetFileTagsAsync("/alias-file")).Name);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateTagAsync("紧急"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RenameTagAsync(parent, "紧急"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RenameTagAsync(red, "收藏"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.RenameTagAsync(red, "\n"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteTagAsync(updated));
        }
        using var reopened = new FileTagService(Factory);
        Assert.Equal("紧急", (await reopened.GetSidebarTagsAsync()).Single(t => t.Name == red.Name).DisplayName);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task MigrationPreservesEmptyCollectionsMergesNamesAndIsNotRepeated()
    {
        using (var connection = Factory.GetConnection())
        {
            SqliteSchema.Initialize(connection);
            Execute(connection, """
                DELETE FROM schema_version WHERE version >= 8;
                INSERT INTO schema_version VALUES (7);
                INSERT INTO collections(id, name, sort_order, created_at) VALUES
                    (1, 'Project', 3, 1), (2, 'project', 4, 1), (3, '空标签', 1, 1), (4, 'Red', 2, 1);
                INSERT INTO collection_items(collection_id, file_path, added_at) VALUES
                    (1, '/offline/a.txt', 1), (2, '/offline/a.txt', 2), (2, '/offline/b.txt', 3),
                    (4, '/offline/red.txt', 1), (1, '__remote:server:path', 1);
                INSERT INTO file_tags(file_path, tag, is_system, created_at) VALUES ('/offline/existing.txt', 'Project', 0, 1);
                """);
            SqliteSchema.Initialize(connection);
        }
        using var service = new FileTagService(Factory);
        var tags = await service.GetSidebarTagsAsync(Ct);
        Assert.Equal(new[] { "空标签", "红色", "Project" }, tags.Where(t => t.IsPinned).Select(t => t.Name));
        var project = Assert.Single(tags, t => t.Name.Equals("Project", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(4, project.ItemCount);
        Assert.Single(tags, t => t.Name == "红色");
        Assert.Contains("__remote:server:path", await service.FindFilePathsAsync(project, Ct));
        Assert.Equal(4, (await service.RetryPendingAsync(Ct)).PendingFiles);
        await service.DeleteTagAsync(project, Ct);
        using (var connection = Factory.GetConnection()) SqliteSchema.Initialize(connection);
        Assert.DoesNotContain(await service.GetSidebarTagsAsync(Ct), t => t.Name == "Project");
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PendingAdditionAndRemovalSurviveRestartAndStaleMetadata()
    {
        var store = new MemoryStore { FailWrites = true };
        store.Files["/a"] = [new("保留", 5), new("移除", 0)];
        var add = new FileTag("新增", "#8E8E93", FileTagKind.Custom);
        using (var service = new FileTagService(Factory, new StoreQuery(store), store: store))
        {
            Assert.Equal(1, (await service.SetTagAsync(["/a"], add, true, Ct)).PendingFiles);
            await service.SetTagAsync(["/a"], new("移除", "#8E8E93", FileTagKind.Custom), false, Ct);
            await service.ReplaceFileTagsAsync("/a", ["保留", "移除"], Ct);
            Assert.Equal(new[] { "保留", "新增" }, (await service.GetFileTagsAsync("/a", Ct)).Select(t => t.Name).Order());
            Assert.Empty(await service.FindFilePathsAsync(new("移除", "#8E8E93", FileTagKind.Custom), Ct));
        }
        store.FailWrites = false;
        using var restarted = new FileTagService(Factory, store: store);
        Assert.Equal(new TagSyncResult(1, 0), await restarted.RetryPendingAsync(Ct));
        Assert.Contains(new NativeFileTag("保留", 5), store.Files["/a"]);
        Assert.Contains(new NativeFileTag("新增", 0), store.Files["/a"]);
        Assert.DoesNotContain(store.Files["/a"], t => t.Name == "移除");
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task RetryingPendingTagsWhileReadingStillNotifiesAboutNativeChanges()
    {
        var store = new MemoryStore { FailWrites = true };
        using var service = new FileTagService(Factory, store: store);
        var tag = await service.CreateTagAsync("A", Ct);
        await service.SetTagAsync(["/file"], tag, true, Ct);
        store.Files["/file"] = [new("C")];
        store.FailWrites = false;
        var changes = 0;
        service.TagsChanged += (_, _) => changes++;
        Assert.Equal(new[] { "A", "C" }, (await service.GetFileTagsAsync("/file", Ct)).Select(t => t.Name).Order());
        Assert.Equal(1, changes);
        Assert.Equal(1, (await service.GetSidebarTagsAsync(Ct)).Single(t => t.Name == "C").ItemCount);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task RemovedTagDoesNotReturnFromStaleFinderResultsAfterRestart()
    {
        var store = new MemoryStore();
        store.Files["/copy"] = [new("A"), new("C")];
        var query = new FixedQuery(["/copy"]);
        var tag = new FileTag("A", "#8E8E93", FileTagKind.Custom);
        using (var service = new FileTagService(Factory, query, store: store))
        {
            Assert.Single(await service.FindFilePathsAsync(tag, Ct));
            await service.SetTagAsync(["/copy"], tag, false, Ct);
            Assert.Empty(await service.FindFilePathsAsync(tag, Ct));
            Assert.Equal(0, (await service.GetSidebarTagsAsync(Ct)).Single(t => t.Name == "A").ItemCount);
        }
        using var restarted = new FileTagService(Factory, query, store: store);
        Assert.Empty(await restarted.FindFilePathsAsync(tag, Ct));
        Assert.Equal(new[] { new NativeFileTag("C") }, store.Files["/copy"]);
        store.Files["/copy"].Add(new("A"));
        Assert.Single(await restarted.FindFilePathsAsync(tag, Ct));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task QueryRepairsStaleIndexButRetainsCacheWhenNativeReadFails()
    {
        var store = new MemoryStore();
        using var service = new FileTagService(Factory, new FixedQuery(["/stale"]), store: store);
        var tag = await service.CreateTagAsync("A", Ct);
        await service.ReplaceFileTagsAsync("/stale", ["A"], Ct);
        store.FailReads = true;
        Assert.Single(await service.FindFilePathsAsync(tag, Ct));
        store.FailReads = false;
        var changes = 0;
        service.TagsChanged += (_, _) => changes++;
        Assert.Empty(await service.FindFilePathsAsync(tag, Ct));
        Assert.Equal(0, (await service.GetSidebarTagsAsync(Ct)).Single(t => t.Name == "A").ItemCount);
        await service.FindFilePathsAsync(tag, Ct);
        Assert.Equal(1, changes);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task TagMovePersistsBothChangesAndPreservesUnrelatedTagsAndChildren()
    {
        var store = new MemoryStore { FailWrites = true };
        store.Files["/folder"] = [new("A"), new("C", 3)];
        store.Files["/folder/child"] = [new("A")];
        var source = new FileTag("A", "#8E8E93", FileTagKind.Custom);
        var target = new FileTag("B", "#8E8E93", FileTagKind.Custom);
        using (var service = new FileTagService(Factory, new FixedQuery(["/folder"]), store: store))
        {
            Assert.Equal(new TagSyncResult(0, 1), await service.MoveTagMembershipAsync(["/folder"], source, target, Ct));
            Assert.Empty(await service.FindFilePathsAsync(source, Ct));
            Assert.Single(await service.FindFilePathsAsync(target, Ct));
        }
        store.FailWrites = false;
        using var restarted = new FileTagService(Factory, store: store);
        Assert.Equal(new TagSyncResult(1, 0), await restarted.RetryPendingAsync(Ct));
        Assert.Equal(new[] { "B", "C" }, store.Files["/folder"].Select(t => t.Name).Order());
        Assert.Contains(new NativeFileTag("C", 3), store.Files["/folder"]);
        Assert.Equal(new[] { new NativeFileTag("A") }, store.Files["/folder/child"]);
        Assert.Equal(new TagSyncResult(0, 0), await restarted.MoveTagMembershipAsync(["/folder"], target, target, Ct));
        Assert.Equal(new[] { "B", "C" }, store.Files["/folder"].Select(t => t.Name).Order());
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task TagMoveRollsBackTargetIfSourceRemovalCannotBeQueued()
    {
        var store = new MemoryStore();
        store.Files["/file"] = [new("A"), new("C")];
        using var service = new FileTagService(Factory, store: store);
        await service.GetFileTagsAsync("/file", Ct);
        using var connection = Factory.GetConnection();
        Execute(connection, "CREATE TRIGGER reject_removal BEFORE INSERT ON pending_tag_changes WHEN NEW.applied = 0 BEGIN SELECT RAISE(ABORT, 'test failure'); END");
        await Assert.ThrowsAsync<SqliteException>(() => service.MoveTagMembershipAsync(["/file"],
            new("A", "#8E8E93", FileTagKind.Custom), new("B", "#8E8E93", FileTagKind.Custom), Ct));
        Assert.Equal(new[] { "A", "C" }, (await service.GetFileTagsAsync("/file", Ct)).Select(t => t.Name).Order());
        Assert.DoesNotContain(await service.GetSidebarTagsAsync(Ct), t => t.Name == "B");
        Assert.Equal(new TagSyncResult(0, 0), await service.RetryPendingAsync(Ct));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task ConcurrentChangesAndCaseOnlyRenamePreserveOtherNativeTags()
    {
        var store = new MemoryStore();
        store.Files["/a"] = [new("Other", 7)];
        using var service = new FileTagService(Factory, new StoreQuery(store), store: store);
        var project = await service.CreateTagAsync("Project", Ct);
        var second = await service.CreateTagAsync("第二个", Ct);
        await Task.WhenAll(service.SetTagAsync(["/a"], project, true, Ct), service.SetTagAsync(["/a"], second, true, Ct));
        Assert.Equal(3, store.Files["/a"].Count);
        await service.RenameTagAsync(project, "PROJECT", Ct);
        Assert.Contains(new NativeFileTag("PROJECT"), store.Files["/a"]);
        Assert.Contains(new NativeFileTag("Other", 7), store.Files["/a"]);
        Assert.DoesNotContain(store.Files["/a"], t => t.Name == "Project");
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task RenameColorAndDeleteIncludeUnindexedFinderMatches()
    {
        var store = new MemoryStore();
        store.Files["/native-only"] = [new("项目"), new("保留", 2)];
        using var service = new FileTagService(Factory, new StoreQuery(store), store: store);
        var tag = await service.CreateTagAsync("项目", Ct);
        await service.RenameTagAsync(tag, "完成", Ct);
        tag = Assert.Single(await service.GetSidebarTagsAsync(Ct), t => t.Name == "完成");
        await service.SetTagColorAsync(tag, 4, Ct);
        Assert.Contains(new NativeFileTag("完成", 4), store.Files["/native-only"]);
        await service.SetTagPinnedAsync(tag, true, Ct);
        Assert.True(Assert.Single(await service.GetSidebarTagsAsync(Ct), t => t.Name == "完成").IsPinned);
        await service.DeleteTagAsync(tag, Ct);
        Assert.Equal(new[] { new NativeFileTag("保留", 2) }, store.Files["/native-only"]);
        Assert.DoesNotContain(await service.GetSidebarTagsAsync(Ct), t => t.Name == "完成");
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Stress")]
    public async Task MoreThanFiveThousandMatchesAreManagedWithoutTruncation()
    {
        var store = new MemoryStore();
        for (var i = 0; i < 6001; i++) store.Files[$"/a/{i}"] = [new("大量")];
        using (var connection = Factory.GetConnection())
        {
            SqliteSchema.Initialize(connection);
            Execute(connection, """
                DELETE FROM schema_version WHERE version >= 8;
                INSERT INTO collections(id, name, sort_order, created_at) VALUES (1, '大量', 0, 1);
                WITH RECURSIVE numbers(n) AS (SELECT 0 UNION ALL SELECT n + 1 FROM numbers WHERE n < 6000)
                INSERT INTO collection_items(collection_id, file_path, added_at) SELECT 1, '/a/' || n, 1 FROM numbers;
                """);
            SqliteSchema.Initialize(connection);
        }
        using var service = new FileTagService(Factory, new StoreQuery(store), store: store);
        var tag = Assert.Single(await service.GetSidebarTagsAsync(Ct), tag => tag.Name == "大量");
        Assert.Equal(6001, tag.ItemCount);
        Assert.Equal(6001, (await service.FindFilePathsAsync(tag, Ct)).Count);
        await service.RenameTagAsync(tag, "全部", Ct);
        Assert.All(store.Files.Values, tags => Assert.Equal(new[] { new NativeFileTag("全部") }, tags));
        Assert.Equal(6001, Assert.Single(await service.GetSidebarTagsAsync(Ct), t => t.Name == "全部").ItemCount);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PendingRenameAndColorSurviveStaleRefreshAndRestart()
    {
        var store = new MemoryStore { FailWrites = true };
        store.Files["/rename"] = [new("旧名称"), new("保留", 2)];
        using (var service = new FileTagService(Factory, new StoreQuery(store), store: store))
        {
            var tag = Assert.Single(await service.GetFileTagsAsync("/rename", Ct), t => t.Name == "旧名称");
            await service.SetTagColorAsync(tag, 4, Ct);
            await service.RenameTagAsync(tag, "新名称", Ct);
            await service.ReplaceFileTagsAsync("/rename", ["旧名称", "保留"], Ct);
            Assert.DoesNotContain(await service.GetSidebarTagsAsync(Ct), t => t.Name == "旧名称");
            var renamed = Assert.Single(await service.GetFileTagsAsync("/rename", Ct), t => t.Name == "新名称");
            Assert.Equal(4, renamed.ColorId);
        }
        store.FailWrites = false;
        using var restarted = new FileTagService(Factory, store: store);
        Assert.Equal(new TagSyncResult(1, 0), await restarted.RetryPendingAsync(Ct));
        Assert.Equal(new[] { new NativeFileTag("保留", 2), new NativeFileTag("新名称", 4) }, store.Files["/rename"].OrderBy(t => t.Name));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PendingChangesFollowDirectoryMovesCopiesAndDeletion()
    {
        var store = new MemoryStore { FailWrites = true };
        using var service = new FileTagService(Factory, store: store);
        var tag = await service.CreateTagAsync("项目", Ct);
        await service.SetTagAsync(["/old/sub/a"], tag, true, Ct);
        await service.UpdatePathAsync("/old", "/moved", Ct);
        await service.CopyPathAsync("/moved", "/copied", Ct);
        await service.DeletePathAsync("/moved", Ct);
        store.FailWrites = false;
        Assert.Equal(new TagSyncResult(1, 0), await service.RetryPendingAsync(Ct));
        Assert.Contains(new NativeFileTag("项目"), store.Files["/copied/sub/a"]);
        Assert.Equal(new[] { "/copied/sub/a" }, await service.FindFilePathsAsync(tag, Ct));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task EmptyTagsPersistAndSystemNamesAreProtected()
    {
        using (var service = new FileTagService(Factory))
        {
            var tag = await service.CreateTagAsync("空标签", Ct);
            await service.SetTagColorAsync(tag, 7, Ct);
            await service.SetTagPinnedAsync(tag, true, Ct);
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateTagAsync(" 空标签 ", Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeleteTagAsync(FileTagCatalog.FinderColors[0], Ct));
        }
        using var restarted = new FileTagService(Factory);
        var saved = Assert.Single(await restarted.GetSidebarTagsAsync(Ct), t => t.Name == "空标签");
        Assert.Equal(0, saved.ItemCount);
        Assert.Equal(7, saved.ColorId);
        Assert.True(saved.IsPinned);
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    public async Task MacNativeTagsRoundTripAndOtherColorsAndFileContentsRemainIntact()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "Requires macOS.");
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "原文件.txt");
        await File.WriteAllTextAsync(path, "unchanged", Ct);
        var store = new MacFileTagStore();
        await store.WriteAsync(path, [new("原标签", 3)], Ct);
        using var service = new FileTagService(Factory, store: store);
        var tag = await service.CreateTagAsync("测试", Ct);
        await service.SetTagColorAsync(tag, 6, Ct);
        await service.SetTagAsync([path], tag, true, Ct);
        Assert.Contains(new NativeFileTag("测试", 6), await store.ReadAsync(path, Ct));
        Assert.Contains(new NativeFileTag("原标签", 3), await store.ReadAsync(path, Ct));
        Assert.Contains("测试", (await new MacMetadataService().GetMetadataAsync(path)).Tags);
        await service.SetTagAsync([path], tag, false, Ct);
        Assert.Equal(new[] { new NativeFileTag("原标签", 3) }, await store.ReadAsync(path, Ct));
        Assert.Equal("unchanged", await File.ReadAllTextAsync(path, Ct));
        await store.WriteAsync(path, [], Ct);
        Assert.Empty(await store.ReadAsync(path, Ct));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task InterruptedSyncLeavesRemainingFilesPending()
    {
        using var cancel = new CancellationTokenSource();
        var store = new MemoryStore { AfterWrite = () => cancel.Cancel() };
        using var service = new FileTagService(Factory, store: store);
        var tag = await service.CreateTagAsync("中断恢复", Ct);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SetTagAsync(["/a", "/b", "/c"], tag, true, cancel.Token));
        store.AfterWrite = null;
        var result = await service.RetryPendingAsync(Ct);
        Assert.Equal(0, result.PendingFiles);
        Assert.All(new[] { "/a", "/b", "/c" }, path => Assert.Contains(new NativeFileTag("中断恢复"), store.Files[path]));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task MigrationNormalizesExistingColorAliasesAndDuplicateMemberships()
    {
        using (var connection = Factory.GetConnection())
        {
            SqliteSchema.Initialize(connection);
            Execute(connection, """
                DELETE FROM schema_version WHERE version >= 8;
                INSERT INTO schema_version VALUES (7);
                INSERT INTO collections(id, name, sort_order, created_at) VALUES (1, '红色', 0, 1);
                INSERT INTO collection_items(collection_id, file_path, added_at) VALUES (1, '/a', 1);
                INSERT INTO file_tags(file_path, tag, is_system, created_at) VALUES ('/a', 'Red', 1, 1);
                """);
            SqliteSchema.Initialize(connection);
        }
        var store = new MemoryStore();
        using var service = new FileTagService(Factory, store: store);
        Assert.Equal(1, Assert.Single(await service.GetSidebarTagsAsync(Ct), t => t.Name == "红色").ItemCount);
        Assert.DoesNotContain(await service.GetSidebarTagsAsync(Ct), t => t.Name == "Red");
        await service.RetryPendingAsync(Ct);
        Assert.Equal(new[] { new NativeFileTag("红色", 6) }, store.Files["/a"]);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void FailedMigrationRollsBackVersionAndPreservesLegacyRows()
    {
        using var connection = Factory.GetConnection();
        SqliteSchema.Initialize(connection);
        Execute(connection, """
            DELETE FROM schema_version WHERE version >= 8;
            INSERT INTO schema_version VALUES (7);
            INSERT INTO collections(id, name, sort_order, created_at) VALUES (1, '保持', 0, 1);
            INSERT INTO collection_items(collection_id, file_path, added_at) VALUES (1, '/a', 1);
            CREATE TRIGGER reject_migration BEFORE INSERT ON pending_tag_changes BEGIN SELECT RAISE(ABORT, 'interrupt'); END;
            """);
        Assert.Throws<SqliteException>(() => SqliteSchema.Initialize(connection));
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(version) FROM schema_version";
        Assert.Equal(7L, command.ExecuteScalar());
        command.CommandText = "SELECT COUNT(*) FROM collection_items";
        Assert.Equal(1L, command.ExecuteScalar());
        Execute(connection, "DROP TRIGGER reject_migration");
        SqliteSchema.Initialize(connection);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task UnsupportedStorePersistsLocallyWithoutFinderSyncTasksAndFlushesLegacyPending()
    {
        var store = new UnsupportedStore();
        var query = new ThrowingQuery();
        var tasks = new BackgroundTaskManager();
        var fileA = Path.Combine(_directory, "a.txt");
        var fileB = Path.Combine(_directory, "b.txt");
        var fileC = Path.Combine(_directory, "c.txt");
        var fileD = Path.Combine(_directory, "d.txt");
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(fileA, "a", Ct);
        await File.WriteAllTextAsync(fileB, "b", Ct);
        await File.WriteAllTextAsync(fileC, "c", Ct);
        await File.WriteAllTextAsync(fileD, "d", Ct);

        using (var connection = Factory.GetConnection())
        {
            SqliteSchema.Initialize(connection);
            using var cmd = connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO file_tags(file_path, tag, is_system, created_at) VALUES (@c, '旧标签', 0, 1);
                INSERT INTO pending_tag_changes(file_path, tag, applied, color_id) VALUES
                    (@c, '旧标签', 0, 0),
                    (@c, '遗留添加', 1, 2),
                    (@d, 'Red', 1, 6);
                """;
            cmd.Parameters.AddWithValue("@c", fileC);
            cmd.Parameters.AddWithValue("@d", fileD);
            cmd.ExecuteNonQuery();
        }

        using var service = new FileTagService(Factory, query, store: store, tasks: tasks);

        var dTags = await service.GetFileTagsAsync(fileD, Ct);
        Assert.Equal("红色", Assert.Single(dTags).Name);
        Assert.Equal(new TagSyncResult(1, 0), await service.RetryPendingAsync(Ct));
        Assert.Equal(new TagSyncResult(0, 0), await service.RetryPendingAsync(Ct));
        var cTags = await service.GetFileTagsAsync(fileC, Ct);
        Assert.Equal("遗留添加", Assert.Single(cTags).Name);
        Assert.Equal(2, cTags[0].ColorId);

        var source = await service.CreateTagAsync("来源", Ct);
        var target = await service.CreateTagAsync("目标", Ct);
        Assert.Equal(new TagSyncResult(1, 0), await service.SetTagAsync([fileA], source, true, Ct));
        Assert.Equal(new TagSyncResult(1, 0), await service.MoveTagMembershipAsync([fileA], source, target, Ct));
        Assert.Equal(new TagSyncResult(1, 0), await service.SetTagAsync([fileB], target, true, Ct));
        Assert.Contains(fileA, await service.FindFilePathsAsync(target, Ct));
        Assert.Contains(fileB, await service.FindFilePathsAsync(target, Ct));
        Assert.Equal("目标", Assert.Single(await service.GetFileTagsAsync(fileA, Ct)).Name);

        await service.SetTagColorAsync(target, 4, Ct);
        Assert.Equal(4, Assert.Single(await service.GetFileTagsAsync(fileA, Ct)).ColorId);

        await service.RenameTagAsync(target, "已重命名", Ct);
        var renamed = Assert.Single(await service.GetSidebarTagsAsync(Ct), t => t.Name == "已重命名");
        Assert.Equal("已重命名", Assert.Single(await service.GetFileTagsAsync(fileA, Ct)).Name);

        Assert.Equal(new TagSyncResult(1, 0), await service.SetTagAsync([fileB], renamed, false, Ct));
        Assert.Empty(await service.GetFileTagsAsync(fileB, Ct));
        await service.DeleteTagAsync(renamed, Ct);
        Assert.Empty(await service.GetFileTagsAsync(fileA, Ct));

        Assert.False(await service.VerifyCachedPathsAsync([fileC, fileD], Ct));
        Assert.False(await service.ReconcileFinderTagsAsync(Ct));
        Assert.Empty(tasks.Tasks);
        Assert.Equal(0, store.Calls);
        Assert.Equal(0, query.Calls);

        using var verifyConn = Factory.GetConnection();
        using var countCmd = verifyConn.CreateCommand();
        countCmd.CommandText = "SELECT COUNT(*) FROM pending_tag_changes";
        Assert.Equal(0L, countCmd.ExecuteScalar());
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql; command.ExecuteNonQuery();
    }

    private sealed class MemoryStore : IFileTagStore
    {
        public Dictionary<string, List<NativeFileTag>> Files { get; } = new(StringComparer.Ordinal);
        public bool FailWrites { get; set; }
        public bool FailReads { get; set; }
        public Action? AfterWrite { get; set; }
        public Task<IReadOnlyList<NativeFileTag>> ReadAsync(string path, CancellationToken cancellationToken = default) =>
            FailReads ? Task.FromException<IReadOnlyList<NativeFileTag>>(new IOException("Read failed"))
                : Task.FromResult<IReadOnlyList<NativeFileTag>>(Files.GetValueOrDefault(path)?.ToArray() ?? []);
        public Task WriteAsync(string path, IReadOnlyList<NativeFileTag> tags, CancellationToken cancellationToken = default)
        {
            if (FailWrites) throw new IOException("Read only");
            Files[path] = tags.ToList();
            AfterWrite?.Invoke();
            return Task.CompletedTask;
        }
    }
    private sealed class StoreQuery(MemoryStore store) : IFinderTagQueryService
    {
        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<string>>(store.Files.Where(file => file.Value.Any(t => string.Equals(t.Name, tag.Name, StringComparison.OrdinalIgnoreCase))).Select(file => file.Key).ToArray());
    }
    private sealed class FixedQuery(IReadOnlyList<string> paths) : IFinderTagQueryService
    {
        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default) => Task.FromResult(paths);
    }
    private sealed class UnsupportedStore : IFileTagStore
    {
        public bool IsSupported => false;
        public int Calls { get; private set; }
        public Task<IReadOnlyList<NativeFileTag>> ReadAsync(string filePath, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Unsupported store should not be read");
        }
        public Task WriteAsync(string filePath, IReadOnlyList<NativeFileTag> tags, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Unsupported store should not be written");
        }
    }
    private sealed class ThrowingQuery : IFinderTagQueryService
    {
        public int Calls { get; private set; }
        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new InvalidOperationException("Finder query should not be called");
        }
    }
    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }

}
