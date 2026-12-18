using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Home")]
public sealed class HomeWorkspaceTests
{
    [Fact]
    public void LayoutKeepsThePreferredSizeWhenTheViewportShrinks()
    {
        var preferred = new HomeFolderLayout(4, 3);
        Assert.Equal(new HomeFolderLayout(2, 3), preferred.Fit(220));
        Assert.Equal(new HomeFolderLayout(1, 3), preferred.Fit(120));
        Assert.Equal(108, preferred.Fit(120).Width);
        Assert.Equal(3, preferred.Fit(120).Capacity);
        Assert.Equal(preferred, preferred.Fit(1000));
        Assert.Equal(new HomeFolderLayout(2, 5), new HomeFolderLayout(-20, 200).Normalize());
        Assert.Equal(new HomeFolderLayout(4, 3), HomeFolderLayout.FromSize(preferred.Width, preferred.Height));
        Assert.Equal(40, new HomeFolderLayout(8, 5).Capacity);
    }

    [Fact]
    public void FrequencyDecaysInsteadOfPermanentlyPinningOldWork()
    {
        var now = DateTime.UtcNow;
        var current = new HomeUsageEntry("/current", false, 3, now);
        var old = new HomeUsageEntry("/old", false, 500, now.AddDays(-180));
        Assert.True(current.Score(now) > old.Score(now));
        Assert.Equal(current.Score(now), current.Score(now.AddDays(-1)));
    }

    [Fact]
    public async Task RecordsFilesAndFoldersButNotMissingOrVirtualPaths()
    {
        using var fixture = new Fixture();
        var file = fixture.File("report.md");
        var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "project")).FullName;
        await fixture.Workspace.RecordUseAsync(file);
        var firstAdded = Assert.Single(await fixture.Workspace.GetUsageAsync(false)).AddedUtc;
        await fixture.Workspace.RecordUseAsync(file);
        await fixture.Workspace.RecordUseAsync(folder, directoriesOnly: true);
        await fixture.Workspace.RecordUseAsync(file, directoriesOnly: true);
        await fixture.Workspace.RecordUseAsync("tag://work");
        await fixture.Workspace.RecordUseAsync(Path.Combine(fixture.Root, "missing"));
        var entries = await fixture.Workspace.GetUsageAsync(false);
        Assert.Equal(2, entries.Count);
        Assert.Equal(firstAdded, Assert.Single(entries, e => e.Path == file).AddedUtc);
        Assert.True(firstAdded > DateTime.UtcNow.AddMinutes(-1));
        Assert.Equal(2, Assert.Single(entries, e => e.Path == file).UseCount);
        Assert.True(Assert.Single(entries, e => e.Path == folder).IsDirectory);
        System.IO.File.Delete(file);
        Assert.Equal(folder, Assert.Single(await fixture.Workspace.GetUsageAsync(false)).Path);
    }

    [Fact]
    public async Task HistoryIsBoundedAndClearingItDoesNotDeleteFiles()
    {
        using var fixture = new Fixture();
        var path = fixture.File("keep.txt");
        await fixture.Workspace.RecordUseAsync(path); // Initialize the history schema.
        using (var connection = fixture.Database.GetConnection())
        {
            using var transaction = connection.BeginTransaction();
            using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO home_usage (path, is_directory, use_count, last_used) VALUES (@path, 0, 1, @time)";
            insert.Parameters.Add("@path", SqliteType.Text);
            insert.Parameters.Add("@time", SqliteType.Integer);
            for (var i = 0; i < 600; i++)
            {
                insert.Parameters["@path"].Value = Path.Combine(fixture.Root, "old-" + i);
                insert.Parameters["@time"].Value = i + 1;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        await fixture.Workspace.RecordUseAsync(path);
        using (var connection = fixture.Database.GetConnection())
        {
            using var count = connection.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM home_usage";
            Assert.Equal(500L, (long)count.ExecuteScalar()!);
        }
        await fixture.Workspace.ClearHistoryAsync();
        Assert.Empty(await fixture.Workspace.GetUsageAsync(true));
        Assert.True(System.IO.File.Exists(path));
    }

    [Fact]
    public async Task ImportsOldFolderHistoryOnceAndDoesNotUndoClearAfterRestart()
    {
        using var fixture = new Fixture();
        using (var connection = fixture.Database.GetConnection())
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = "INSERT INTO frequent_folders VALUES (@path, 'old', 7, @time)";
            insert.Parameters.AddWithValue("@path", fixture.Root);
            insert.Parameters.AddWithValue("@time", DateTime.UtcNow.Ticks);
            insert.ExecuteNonQuery();
        }
        Assert.Equal(7, Assert.Single(await fixture.Workspace.GetUsageAsync(true)).UseCount);
        await fixture.Workspace.ClearHistoryAsync();
        using var restarted = new HomeWorkspaceService(fixture.Database, fixture.Settings, fixture.Tags);
        Assert.Empty(await restarted.GetUsageAsync(false));
    }

    [Fact]
    public async Task TagRenameMigratesTheLayoutAndTagDeletionRemovesIt()
    {
        using var fixture = new Fixture();
        var tag = await fixture.Tags.CreateTagAsync("Work");
        fixture.Workspace.SaveLayout(tag, new HomeFolderLayout(6, 4));
        await fixture.Tags.RenameTagAsync(tag, "Projects");
        var renamed = tag with { Name = "Projects" };
        Assert.Equal(new HomeFolderLayout(), fixture.Workspace.GetLayout(tag));
        Assert.Equal(new HomeFolderLayout(6, 4), fixture.Workspace.GetLayout(renamed));
        await fixture.Tags.DeleteTagAsync(renamed);
        Assert.Equal(new HomeFolderLayout(), fixture.Workspace.GetLayout(renamed));
    }

    [Fact]
    public void CommandsArePerFilePersistedAndValidatedBeforeReplacingThePreviousConfiguration()
    {
        using var fixture = new Fixture();
        var script = fixture.File("a ' special $(echo nope).sh");
        var command = HomeScriptCommand.Create(script) with { Name = "Build", Shell = "/bin/sh" };
        fixture.Workspace.SaveCommands(script, [command]);
        using (var restarted = new HomeWorkspaceService(fixture.Database, fixture.Settings, fixture.Tags))
            Assert.Equal(command, Assert.Single(restarted.GetCommands(script)));
        var duplicate = command with { Id = Guid.NewGuid().ToString("N"), Name = " build " };
        Assert.Throws<ArgumentException>(() => fixture.Workspace.SaveCommands(script, [command, duplicate]));
        Assert.Equal(command, Assert.Single(fixture.Workspace.GetCommands(script)));
        Assert.Throws<ArgumentException>(() => fixture.Workspace.SaveCommands(script,
            [command with { Command = "  " }]));
        Assert.Equal(command, Assert.Single(fixture.Workspace.GetCommands(script)));
        fixture.Workspace.SaveCommands(script, []);
        Assert.Empty(fixture.Workspace.GetCommands(script));
        Assert.True(System.IO.File.Exists(script));
    }

    [Fact]
    public void MalformedPreferencesDoNotPreventHomepageLoading()
    {
        using var fixture = new Fixture();
        fixture.Settings.Set(HomeWorkspaceService.LayoutsKey, "{not valid JSON");
        fixture.Settings.Set(HomeWorkspaceService.CommandsKey, "{not valid JSON");
        Assert.Equal(new HomeFolderLayout(), fixture.Workspace.GetLayout(new FileTag("Work", "#808080", FileTagKind.Custom)));
        Assert.Empty(fixture.Workspace.GetCommands(fixture.File("test.sh")));
    }

    [Theory]
    [InlineData("test.py", "python3 \"$SCRIPT\"")]
    [InlineData("test.js", "node \"$SCRIPT\"")]
    [InlineData("test.sh", "/bin/sh \"$SCRIPT\"")]
    [InlineData("test.scpt", "osascript \"$SCRIPT\"")]
    public void DefaultCommandQuotesTheScriptVariable(string path, string expected)
    {
        Assert.True(HomeScriptCommand.IsScript(path));
        Assert.Equal(expected, HomeScriptCommand.Create(path).Command);
    }

    [Fact]
    public void SectionPreferencesPersistAndRecoverFromMalformedJson()
    {
        using var fixture = new Fixture();
        Assert.Equal(new HomeSectionPreferences(), fixture.Workspace.GetSectionPreferences());
        var custom = new HomeSectionPreferences(ShowStorage: false, ShowWorkspaces: true, ShowInbox: false, ShowCollections: true, CollectionViewMode: "GRID");
        fixture.Workspace.SaveSectionPreferences(custom);
        var loaded = fixture.Workspace.GetSectionPreferences();
        Assert.False(loaded.ShowStorage);
        Assert.True(loaded.ShowWorkspaces);
        Assert.False(loaded.ShowInbox);
        Assert.Equal(HomeCollectionViewModes.Grid, loaded.CollectionViewMode);

        fixture.Settings.Set(HomeWorkspaceService.SectionsKey, "{broken");
        Assert.Equal(new HomeSectionPreferences(), fixture.Workspace.GetSectionPreferences());
    }

    [Fact]
    public void PathFormattingShortensHomePrefixAndFiltersDefaultSidebarLocations()
    {
        var home = "/Users/tester";
        Assert.Equal("~", HomePathFormatting.FormatParentPath("/Users/tester/notes.md", home));
        Assert.Equal("~/Documents/xm", HomePathFormatting.FormatParentPath("/Users/tester/Documents/xm/out", home));
        Assert.Equal("/Volumes/SSD", HomePathFormatting.FormatParentPath("/Volumes/SSD/archive.zip", home));

        Assert.True(HomePathFormatting.IsDefaultSidebarLocation("/Users/tester", home));
        Assert.True(HomePathFormatting.IsDefaultSidebarLocation("/Users/tester/Downloads", home));
        Assert.True(HomePathFormatting.IsDefaultSidebarLocation("/Applications", home));
        Assert.False(HomePathFormatting.IsDefaultSidebarLocation("/Users/tester/Documents/FKFinder", home));

        Assert.True(HomePathFormatting.IsSystemTemporaryPath("/var/folders/sb/abc/T/untitled.md", home));
        Assert.True(HomePathFormatting.IsSystemTemporaryPath("/tmp/scratch.txt", home));
        Assert.False(HomePathFormatting.IsSystemTemporaryPath("/var/folders/sb/testroot/notes.md", "/var/folders/sb/testroot"));
    }

    [Fact]
    public async Task FrequentFoldersExcludeSidebarDefaultsAndPinnedDirectories()
    {
        using var fixture = new Fixture();
        var downloads = Directory.CreateDirectory(Path.Combine(fixture.Root, "Downloads")).FullName;
        var pinned = Directory.CreateDirectory(Path.Combine(fixture.Root, "pinned-project")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(fixture.Root, "active-project")).FullName;
        await fixture.Workspace.RecordUseAsync(downloads, directoriesOnly: true);
        await fixture.Workspace.RecordUseAsync(pinned, directoriesOnly: true);
        await fixture.Workspace.RecordUseAsync(project, directoriesOnly: true);

        var excluded = new HashSet<string>(StringComparer.Ordinal) { pinned };
        var result = await fixture.Workspace.GetFrequentFoldersAsync(fixture.Root, excluded, count: 5);
        Assert.Equal(project, Assert.Single(result).Path);
    }

    [Fact]
    public async Task InboxFilesMergeDownloadsAndSupportCategoryFilters()
    {
        using var fixture = new Fixture();
        var downloadsDir = Directory.CreateDirectory(Path.Combine(fixture.Root, "Downloads")).FullName;
        var downloaded = Path.Combine(downloadsDir, "bundle.zip");
        System.IO.File.WriteAllText(downloaded, "zip");
        var edited = fixture.File("notes.md");
        await fixture.Workspace.RecordUseAsync(edited);

        var all = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(all, item => item.Path == downloaded && item.IsFromDownloads);
        Assert.Contains(all, item => item.Path == edited && !item.IsFromDownloads);

        var onlyDownloads = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.Downloads, count: 10);
        Assert.Equal(downloaded, Assert.Single(onlyDownloads).Path);

        var onlyEdited = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.Edited, count: 10);
        Assert.Equal(edited, Assert.Single(onlyEdited).Path);
    }

    [Fact]
    public async Task InAppFileModificationsUpdateInboxAndFilterTemporaryArtifacts()
    {
        using var fixture = new Fixture();
        var events = new List<HomeHistoryChangedEventArgs>();
        fixture.Workspace.HistoryChanged += (_, args) =>
        {
            if (args is HomeHistoryChangedEventArgs typed) events.Add(typed);
        };

        var downloadsDir = Directory.CreateDirectory(Path.Combine(fixture.Root, "Downloads")).FullName;
        var passiveDownload = Path.Combine(downloadsDir, "passive.zip");
        System.IO.File.WriteAllText(passiveDownload, "zip");
        var editedDownload = Path.Combine(downloadsDir, "edited-in-downloads.md");
        System.IO.File.WriteAllText(editedDownload, "# hello");

        var folder = Directory.CreateDirectory(Path.Combine(fixture.Root, "sub")).FullName;
        var tempArtifact = Path.Combine(fixture.Root, "draft.fkfinder-tmp");
        var appleDouble = Path.Combine(fixture.Root, "._photo.jpg");
        var dsStore = Path.Combine(fixture.Root, ".DS_Store");
        System.IO.File.WriteAllText(tempArtifact, "tmp");
        System.IO.File.WriteAllText(appleDouble, "meta");
        System.IO.File.WriteAllText(dsStore, "meta");

        await fixture.Workspace.RecordFilesModifiedAsync([folder, tempArtifact, appleDouble, dsStore, editedDownload]);

        var changed = Assert.Single(events);
        Assert.False(changed.FoldersChanged);
        Assert.True(changed.FilesChanged);

        var all = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(all, item => item.Path == editedDownload && item.IsFromDownloads && item.IsRecorded);
        Assert.Contains(all, item => item.Path == passiveDownload && item.IsFromDownloads && !item.IsRecorded);
        Assert.DoesNotContain(all, item => item.Path == tempArtifact || item.Path == appleDouble || item.Path == dsStore || item.Path == folder);

        var onlyEdited = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.Edited, count: 10);
        Assert.Equal(editedDownload, Assert.Single(onlyEdited).Path);
    }

    [Fact]
    public async Task MoveRenameAndDeleteKeepInboxAndFolderHistoryInSync()
    {
        using var fixture = new Fixture();
        var original = fixture.File("draft.txt");
        await fixture.Workspace.RecordUseAsync(original);

        var renamed = Path.Combine(fixture.Root, "final.txt");
        System.IO.File.Move(original, renamed);
        await fixture.Workspace.RecordPathMovedAsync(original, renamed);

        var inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Equal(renamed, Assert.Single(inbox).Path);
        Assert.Equal(2, Assert.Single(await fixture.Workspace.GetUsageAsync(false)).UseCount);

        // Cyclic swap (A <-> B) must preserve both records without collision.
        var a = fixture.File("swap-a.txt");
        var b = fixture.File("swap-b.txt");
        await fixture.Workspace.RecordFileModifiedAsync(a);
        await fixture.Workspace.RecordFileModifiedAsync(b);
        await fixture.Workspace.RecordPathsMovedAsync([(a, b), (b, a)]);
        var afterSwap = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(afterSwap, item => item.Path == a);
        Assert.Contains(afterSwap, item => item.Path == b);

        // Directory rename migrates tracked files inside it without flooding untracked siblings.
        var oldDir = Directory.CreateDirectory(Path.Combine(fixture.Root, "old-dir")).FullName;
        var trackedInside = Path.Combine(oldDir, "tracked.md");
        var untrackedInside = Path.Combine(oldDir, "untracked.md");
        System.IO.File.WriteAllText(trackedInside, "tracked");
        System.IO.File.WriteAllText(untrackedInside, "untracked");
        await fixture.Workspace.RecordFileModifiedAsync(trackedInside);

        var newDir = Path.Combine(fixture.Root, "new-dir");
        Directory.Move(oldDir, newDir);
        await fixture.Workspace.RecordPathMovedAsync(oldDir, newDir);

        var afterDirRename = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        var migratedInside = Path.Combine(newDir, "tracked.md");
        Assert.Contains(afterDirRename, item => item.Path == migratedInside);
        Assert.DoesNotContain(afterDirRename, item => item.Path == trackedInside);
        Assert.DoesNotContain(afterDirRename, item => item.Path == Path.Combine(newDir, "untracked.md"));

        // Deleting a directory removes tracked descendants and fires HistoryChanged.
        var deleteNotified = false;
        fixture.Workspace.HistoryChanged += (_, _) => deleteNotified = true;
        Directory.Delete(newDir, recursive: true);
        await fixture.Workspace.RecordPathDeletedAsync(newDir);
        Assert.True(deleteNotified);
        var afterDelete = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.DoesNotContain(afterDelete, item => item.Path == migratedInside);
    }

    [Fact]
    public async Task CompositeFileServiceAndBatchRenameSyncRecentFilesEndToEnd()
    {
        using var fixture = new Fixture();
        var local = new MacFileService();
        using var remote = new SftpFileService(new RemoteConnectionService());
        FileOperationHistoryService? history = null;
        var files = new CompositeFileService(local, remote,
            history: () => history,
            homeWorkspace: fixture.Workspace);
        var batchRename = new BatchRenameService(files, homeWorkspace: fixture.Workspace);
        history = new FileOperationHistoryService(files, batchRename: batchRename, homeWorkspace: fixture.Workspace);

        // 1. Create file
        var created = await files.CreateFileWithContentAsync(fixture.Root, "spec.md", "hello"u8.ToArray());
        var inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(inbox, item => item.Path == created);

        // 2. Rename file
        await files.RenameAsync(created, "spec-v2.md");
        var renamed = Path.Combine(fixture.Root, "spec-v2.md");
        inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(inbox, item => item.Path == renamed);
        Assert.DoesNotContain(inbox, item => item.Path == created);

        // 3. Copy file to subfolder
        var destDir = Directory.CreateDirectory(Path.Combine(fixture.Root, "dest")).FullName;
        var copied = await files.CopyWithProgressAsync(renamed, destDir);
        inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(inbox, item => item.Path == copied);

        // 4. Move file
        var movedDir = Directory.CreateDirectory(Path.Combine(fixture.Root, "moved")).FullName;
        await files.MoveAsync(copied, movedDir);
        var moved = Path.Combine(movedDir, Path.GetFileName(copied));
        inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(inbox, item => item.Path == moved);
        Assert.DoesNotContain(inbox, item => item.Path == copied);

        // 5. Undo move restores previous path
        var undoResult = await history.UndoLastAsync();
        Assert.True(undoResult);
        inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(inbox, item => item.Path == copied);
        Assert.DoesNotContain(inbox, item => item.Path == moved);

        // 6. Batch rename updates paths without leaking temporary rename files
        var entry = await files.GetEntryAsync(copied);
        Assert.NotNull(entry);
        var preview = new BatchRenamePreviewItem
        {
            Entry = entry!,
            OriginalPath = copied,
            OriginalName = Path.GetFileName(copied),
            NewPath = Path.Combine(destDir, "batch-renamed.md"),
            NewName = "batch-renamed.md",
            HasSourceSnapshot = true,
            SourceSize = entry!.Size,
            SourceModified = entry.LastModified,
            SourceCreated = entry.Created,
            SourceIsDirectory = false
        };
        var batchResult = await batchRename.ExecuteAsync([preview]);
        Assert.Equal(1, batchResult.SuccessCount);
        inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.Contains(inbox, item => item.Path == preview.NewPath);
        Assert.DoesNotContain(inbox, item => item.Path == copied);
        Assert.DoesNotContain(inbox, item => Path.GetFileName(item.Path).StartsWith(".macexplorer-", StringComparison.OrdinalIgnoreCase));

        // 7. Permanent delete removes from inbox
        await files.DeletePermanentlyAsync(preview.NewPath);
        inbox = await fixture.Workspace.GetInboxFilesAsync(fixture.Root, HomeInboxFilter.All, count: 10);
        Assert.DoesNotContain(inbox, item => item.Path == preview.NewPath);
    }

    private sealed class Fixture : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("MacExplorer_Home_").FullName;
        public DatabaseConnectionFactory Database { get; }
        public SettingsService Settings { get; }
        public FileTagService Tags { get; }
        public HomeWorkspaceService Workspace { get; }
        public Fixture()
        {
            Database = new DatabaseConnectionFactory(Path.Combine(Root, "test.db"));
            using (var connection = Database.GetConnection())
            {
                using var schema = connection.CreateCommand();
                schema.CommandText = """
                    CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    CREATE TABLE frequent_folders (path TEXT PRIMARY KEY, name TEXT, visit_count INTEGER, last_visited INTEGER);
                    """;
                schema.ExecuteNonQuery();
            }
            Settings = new SettingsService(Database);
            Tags = new FileTagService(Database);
            Workspace = new HomeWorkspaceService(Database, Settings, Tags);
        }
        public string File(string name)
        {
            var path = Path.Combine(Root, name);
            System.IO.File.WriteAllText(path, "test");
            return path;
        }
        public void Dispose()
        {
            Workspace.Dispose(); Tags.Dispose(); Settings.Dispose();
            Directory.Delete(Root, recursive: true);
        }
    }

}
