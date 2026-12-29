using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

public sealed partial class FeatureUpgradeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Area", "FileConflicts")]
    public async Task MovingFolderOverFileRechecksChildrenAfterPublication(bool newChild)
    {
        var child = At("source/docs/memo", "A");
        var source = Path.GetDirectoryName(child)!;
        var stamp = File.GetLastWriteTimeUtc(child);
        var target = At("destination/docs", "old");
        var files = Files(new(FileConflictAction.Replace), out var history, out var tasks);
        var changed = false;
        history.HistoryChanged += () =>
        {
            if (changed) return;
            changed = true;
            if (newChild) At("source/docs/new", "late");
            else
            {
                File.WriteAllText(child, "B");
                File.SetLastWriteTimeUtc(child, stamp);
            }
        };
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => files.MoveAsync(source, Path.GetDirectoryName(target)!));
            Assert.True(changed);
            Assert.Equal("A", File.ReadAllText(Path.Combine(target, "memo")));
            Assert.True(await history.UndoLastAsync());
            Assert.Equal("old", File.ReadAllText(target));
            Assert.Equal(newChild ? "A" : "B", File.ReadAllText(child));
            if (newChild) Assert.Equal("late", File.ReadAllText(Path.Combine(source, "new")));
        }
        finally { await tasks.ShutdownAsync(); }
    }

    [Fact]
    [Trait("Area", "FileConflicts")]
    public async Task CleanupRechecksBytesEvenAfterWholeDirectoryVerification()
    {
        var child = At("source/docs/memo", "A");
        var source = Path.GetDirectoryName(child)!;
        var stamp = File.GetLastWriteTimeUtc(child);
        var target = At("destination/docs", "old");
        var files = Files(new(FileConflictAction.Replace), out var history, out var tasks);
        var changed = false;
        var context = new FileTaskContext(new() { Kind = BackgroundTaskKind.Move }, () =>
        {
            if (!changed && history.Records.FirstOrDefault()?.OriginalPath == source)
            {
                changed = true;
                File.WriteAllText(child, "B");
                File.SetLastWriteTimeUtc(child, stamp);
            }
            return Task.CompletedTask;
        });
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => context.ExecuteAsync(async _ =>
            {
                await files.MoveAsync(source, Path.GetDirectoryName(target)!);
                return true;
            }));
            Assert.True(changed);
            Assert.Equal("B", File.ReadAllText(child));
            Assert.Equal("A", File.ReadAllText(Path.Combine(target, "memo")));
        }
        finally { await tasks.ShutdownAsync(); }
    }

    [Fact]
    [Trait("Area", "FileConflicts")]
    public async Task InterruptedSourceCleanupCannotUndoAwayTheOnlyRemainingCopy()
    {
        var child = At("source/docs/memo", "only copy");
        var source = Path.GetDirectoryName(child)!;
        var target = At("destination/docs", "old");
        var files = Files(new(FileConflictAction.Replace), out var history, out var tasks);
        string? added = null;
        var context = new FileTaskContext(new() { Kind = BackgroundTaskKind.Move }, () =>
        {
            if (added == null && !File.Exists(child) && Directory.Exists(source))
                added = At("source/docs/new", "late");
            return Task.CompletedTask;
        });
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => context.ExecuteAsync(async _ =>
            {
                await files.MoveAsync(source, Path.GetDirectoryName(target)!);
                return true;
            }));
            Assert.NotNull(added);
            Assert.False(File.Exists(child));
            Assert.False(await history.UndoLastAsync());
            Assert.Equal("late", File.ReadAllText(added));
            Assert.Equal("only copy", File.ReadAllText(Path.Combine(target, "memo")));
            Assert.Equal("old", File.ReadAllText(Assert.Single(history.Records).BackupPath!));
        }
        finally { await tasks.ShutdownAsync(); }
    }

    [Fact]
    [Trait("Area", "FileConflicts")]
    public async Task StaleFolderListingNeverRegistersExistingDirectoryForUndo()
    {
        var child = At("parent/未命名文件夹/memo", "original");
        var parent = Path.Combine(_root, "parent");
        var files = Files(new(FileConflictAction.Replace), out var history, out var tasks);
        try
        {
            await new FileOpsViewModel(new Clipboard(), files, tasks).CreateNewFolderAsync(parent, []);
            var record = Assert.Single(history.Records);
            Assert.Equal(Path.Combine(parent, "未命名文件夹 2"), record.CurrentPath);
            Assert.Empty(Directory.EnumerateFileSystemEntries(record.CurrentPath));
            Assert.Equal("original", File.ReadAllText(child));
        }
        finally { await tasks.ShutdownAsync(); }
    }

    [Fact]
    [Trait("Area", "FileConflicts")]
    public async Task ConcurrentFolderCreationOwnsDistinctDirectories()
    {
        var service = new MacFileService();
        var paths = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.CreateFolderAsync(_root, "docs")));
        Assert.Equal(8, paths.Distinct().Count());
        Assert.All(paths, path => Assert.True(Directory.Exists(path)));
    }

    [Fact]
    [Trait("Area", "FileConflicts")]
    public async Task UndoCaseOnlyRenameRestoresSpelling()
    {
        var path = At("source/memo.txt");
        var files = Files(new(FileConflictAction.Replace), out var history, out var tasks);
        try
        {
            await files.RenameAsync(path, "MEMO.txt");
            var parent = Path.GetDirectoryName(path)!;
            Assert.Equal("MEMO.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(parent))));
            Assert.True(await history.UndoLastAsync());
            Assert.Equal("memo.txt", Path.GetFileName(Assert.Single(Directory.GetFiles(parent))));
        }
        finally { await tasks.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [Trait("Area", "FileConflicts")]
    public async Task UndoCopyReplacementRestoresOriginalRating(int original)
    {
        var source = At("source/memo", "new");
        var target = At("dest/memo", "old");
        using var ratings = new RatingService(Database());
        await ratings.SetRatingAsync(source, 5);
        await ratings.SetRatingAsync(target, original);
        var tasks = new BackgroundTaskManager();
        FileOperationHistoryService? history = null;
        var files = new CompositeFileService(new MacFileService(), null!, tasks, history: () => history,
            ratings: ratings, conflicts: new Choice(FileConflictAction.Replace));
        history = new FileOperationHistoryService(files, tasks: tasks, ratings: ratings);
        try
        {
            await files.CopyAsync(source, Path.GetDirectoryName(target)!);
            await ratings.BatchLoadRatingsAsync([target]);
            Assert.Equal(5, ratings.GetRatingCached(target));
            Assert.True(await history.UndoLastAsync());
            Assert.Equal("old", File.ReadAllText(target));
            await ratings.BatchLoadRatingsAsync([source, target]);
            Assert.Equal(original, ratings.GetRatingCached(target));
            Assert.Equal(5, ratings.GetRatingCached(source));
        }
        finally { await tasks.ShutdownAsync(); }
    }
}
