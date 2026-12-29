using System.Runtime.InteropServices;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

public sealed partial class FeatureUpgradeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Area", "FileConflicts")]
    public async Task CutPasteThroughDirectoryAliasLeavesOriginalIntactAfterShutdown(bool directory)
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "Requires macOS directory links.");
        var file = At(directory ? "source/docs/memo.md" : "source/memo.md", "original");
        var source = directory ? Path.GetDirectoryName(file)! : file;
        var alias = Path.Combine(_root, "shortcut");
        Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(source)!);
        var choice = new Choice(FileConflictAction.Replace);
        var files = Files(choice, out var history, out var tasks);
        var clipboard = new Clipboard();
        clipboard.CutFiles([source]);
        try
        {
            await new FileOpsViewModel(clipboard, files, tasks).PasteAsync(alias);
            Assert.Equal(BackgroundTaskState.Completed, Assert.Single(tasks.Tasks).State);
        }
        finally
        {
            await tasks.ShutdownAsync();
            await history.ClearHistoryAsync();
        }
        Assert.Equal("original", File.ReadAllText(file));
        Assert.Equal(0, choice.Count);
        Assert.Empty(Directory.EnumerateDirectories(alias, ".MacExplorer-replace-*"));
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "link", SetLastError = true)]
    private static extern int Link(string existingPath, string newPath);

    [Fact]
    [Trait("Area", "FileConflicts")]
    public async Task HardLinksInSeparateDirectoriesStillRequireAConflictDecision()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "Requires macOS hard links.");
        var source = At("source/memo.md", "original");
        var directory = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var target = Path.Combine(directory, "memo.md");
        Assert.Equal(0, Link(source, target));
        var choice = new Choice(FileConflictAction.KeepBoth);
        var files = Files(choice, out var history, out var tasks);
        try
        {
            await files.MoveAsync(source, directory);
            Assert.Equal(1, choice.Count);
            Assert.False(File.Exists(source));
            Assert.Equal("original", File.ReadAllText(target));
            Assert.Equal("original", File.ReadAllText(Path.Combine(directory, "memo (1).md")));
            Assert.True(await history.UndoLastAsync());
            Assert.Equal("original", File.ReadAllText(source));
        }
        finally { await tasks.ShutdownAsync(); }
    }

    [Theory]
    [InlineData("longer")]
    [InlineData("same-length")]
    [InlineData("replace-file")]
    [Trait("Area", "FileConflicts")]
    public async Task MoveRechecksSourceAfterPublishingBeforeFirstDeletion(string edit)
    {
        var source = At("source/memo.md", "A");
        var target = At("target/memo.md", "old");
        var stamp = File.GetLastWriteTimeUtc(source);
        var files = Files(new(FileConflictAction.Replace), out var history, out var tasks);
        var expected = edit switch { "longer" => "A saved again", "same-length" => "B", _ => "A" };
        var saved = false;
        history.HistoryChanged += () =>
        {
            if (saved) return;
            if (edit == "replace-file") File.Move(At("source/new.md", expected), source, overwrite: true);
            else File.WriteAllText(source, expected);
            File.SetLastWriteTimeUtc(source, stamp);
            saved = true;
        };
        try
        {
            await Assert.ThrowsAnyAsync<IOException>(() => files.MoveAsync(source, Path.GetDirectoryName(target)!));
            Assert.True(saved);
            Assert.Equal(expected, File.ReadAllText(source));
            Assert.Equal("A", File.ReadAllText(target));
            Assert.Equal("", Assert.Single(history.Records).OriginalPath);
            Assert.True(await history.UndoLastAsync());
            Assert.Equal("old", File.ReadAllText(target));
            Assert.Equal(expected, File.ReadAllText(source));
        }
        finally { await tasks.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [Trait("Area", "FileConflicts")]
    public async Task ConsecutiveReplacementsUndoEveryVersionInReverseOrder(bool existing, bool move)
    {
        var sources = new[] { At("one/memo.md", "a"), At("two/memo.md", "b"), At("three/memo.md", "c") };
        var directory = Directory.CreateDirectory(Path.Combine(_root, "target")).FullName;
        var target = Path.Combine(directory, "memo.md");
        if (existing) File.WriteAllText(target, "original");
        var files = Files(new(FileConflictAction.Replace, all: true), out var history, out var tasks);
        var clipboard = new Clipboard();
        if (move) clipboard.CutFiles(sources);
        else clipboard.CopyFiles(sources);
        try
        {
            await new FileOpsViewModel(clipboard, files, tasks).PasteAsync(directory);
            Assert.Equal("c", File.ReadAllText(target));
            var record = Assert.Single(history.Records);
            Assert.Equal(2, record.Children.Count);
            var undo = await history.UndoAsync(record.Id);
            Assert.True(undo.Success, undo.Message);
            Assert.Equal(new[] { "a", "b", "c" }, sources.Select(File.ReadAllText));
            if (existing) Assert.Equal("original", File.ReadAllText(target));
            else Assert.False(File.Exists(target));
            Assert.Empty(Directory.EnumerateDirectories(directory, ".MacExplorer-replace-*"));
        }
        finally { await tasks.ShutdownAsync(); }
    }
}
