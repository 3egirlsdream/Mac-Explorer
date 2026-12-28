using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "Home")]
public sealed class HomeFileImageTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public void FolderStyleChangesRefreshAttachedHomeIconsAndPreserveTheDefaultCache()
    {
        var previous = SvgIconCache.FolderStyle;
        var settings = new ShortcutMemorySettings();
        using var styles = new FolderIconStyleService(settings);
        var entry = new FileSystemEntry { Name = "Album", FullPath = "/tmp/Album", IsDirectory = true };
        var image = new HomeFileImage(entry, 48, (_, _, _) => Task.FromResult<ThumbnailResult?>(null));
        var window = new Window { Content = image };
        try
        {
            window.Show();
            var original = image.Source;
            Assert.NotNull(original);
            settings.Set(FolderPhotoCoverStyles.SettingKey, "frosted");
            Assert.Equal(FolderPhotoCoverStyle.Frosted, SvgIconCache.FolderStyle);
            Assert.NotSame(original, image.Source);
            var frosted = image.Source;
            settings.Set(FolderPhotoCoverStyles.SettingKey, "skeuomorphic");
            Assert.Equal(FolderPhotoCoverStyle.Skeuomorphic, SvgIconCache.FolderStyle);
            Assert.NotSame(original, image.Source);
            Assert.NotSame(frosted, image.Source);
            Assert.Same(SvgIconCache.GetFolderIcon(FileThumbnailSizing.GetPixelSize(image.Width, window.RenderScaling),
                FolderPhotoCoverStyle.Skeuomorphic), image.Source);
            settings.Set(FolderPhotoCoverStyles.SettingKey, "default");
            Assert.Equal(FolderPhotoCoverStyle.Default, SvgIconCache.FolderStyle);
            Assert.Same(SvgIconCache.GetFolderIcon(FileThumbnailSizing.GetPixelSize(image.Width, window.RenderScaling),
                FolderPhotoCoverStyle.Default), image.Source);
            settings.Set(FolderPhotoCoverStyles.SettingKey, FolderPhotoCoverStyles.Value(FolderPhotoCoverStyles.DefaultForPlatform));
            Assert.Same(original, image.Source);
            window.Content = null;
            settings.Set(FolderPhotoCoverStyles.SettingKey, "frosted");
            Assert.Null(image.Source);
        }
        finally { window.Close(); SvgIconCache.SetFolderStyle(previous); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task RemovingImageCancelsRequestAndIgnoresLateResult()
    {
        var requested = new TaskCompletionSource<CancellationToken>();
        var finish = new TaskCompletionSource<ThumbnailResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var image = new HomeFileImage(new FileSystemEntry { Name = "photo.png", FullPath = "/tmp/photo.png" }, 48,
            async (_, _, token) =>
            {
                requested.TrySetResult(token);
                try { return await finish.Task; }
                finally { providerReturned.TrySetResult(); }
            });
        var window = new Window { Width = 400, Height = 300, Content = image };
        window.Show();
        try
        {
            var token = await requested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            window.Content = null;
            Assert.True(token.IsCancellationRequested);
            finish.SetResult(new ThumbnailResult([1, 2, 3], ""));
            await providerReturned.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Dispatcher.UIThread.RunJobs();
            Assert.Null(image.Source);
        }
        finally { window.Close(); finish.TrySetResult(null); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task FolderAndHiddenImageDoNotRequestThumbnails()
    {
        var calls = 0;
        var visibleRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var folder = new HomeFileImage(new FileSystemEntry { Name = "folder", FullPath = "/tmp/folder", IsDirectory = true }, 48,
            (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult<ThumbnailResult?>(null); });
        var hidden = new HomeFileImage(new FileSystemEntry { Name = "photo.png", FullPath = "/tmp/photo.png" }, 48,
            (_, _, _) => { Interlocked.Increment(ref calls); return Task.FromResult<ThumbnailResult?>(null); }) { IsVisible = false };
        var visible = new HomeFileImage(new FileSystemEntry { Name = "visible.png", FullPath = "/tmp/visible.png" }, 48,
            (_, _, _) => { visibleRequested.TrySetResult(); return Task.FromResult<ThumbnailResult?>(null); });
        var window = new Window { Width = 400, Height = 300, Content = new StackPanel { Children = { folder, hidden, visible } } };
        window.Show();
        try
        {
            await visibleRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, Volatile.Read(ref calls));
            Assert.NotNull(folder.Source);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task HomeItemActionsDisposeReleasesNavigationAcrossRootAndChildEvenWhileHomeFileImageLives()
    {
        var rootDir = Directory.CreateTempSubdirectory("MacExplorer_HomeActionsGc_").FullName;
        var db = new DatabaseConnectionFactory(Path.Combine(rootDir, "test.db"));
        using (var conn = db.GetConnection())
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE app_settings (key TEXT PRIMARY KEY, value TEXT NOT NULL);
                CREATE TABLE frequent_folders (path TEXT PRIMARY KEY, name TEXT, visit_count INTEGER, last_visited INTEGER);
                """;
            cmd.ExecuteNonQuery();
        }
        using var settings = new SettingsService(db);
        using var tags = new FileTagService(db);
        using var workspace = new HomeWorkspaceService(db, settings, tags);
        var files = new FakeFileService(rootDir);
        var runner = new HomeScriptRunner();
        var rootOwner = new Border();
        var childOwner = new Border();
        var entry = new FileSystemEntry { Name = "photo.png", FullPath = Path.Combine(rootDir, "photo.png") };

        try
        {
            var (weakVm, rootActions, childActions, rootImage, childImage) =
                CreateAndDisposeActionsGraph(rootOwner, childOwner, files, tags, workspace, runner, entry);

            for (var i = 0; i < 6; i++)
            {
                await Task.Delay(30);
                Dispatcher.UIThread.RunJobs();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            }

            Assert.False(weakVm.TryGetTarget(out _));

            // Invoking actions after Dispose must be a safe no-op rather than throwing.
            await rootActions.OpenEntryAsync(entry);
            await childActions.RevealEntryAsync(entry);
            GC.KeepAlive(rootImage);
            GC.KeepAlive(childImage);
            GC.KeepAlive(rootActions);
            GC.KeepAlive(childActions);
        }
        finally
        {
            try { Directory.Delete(rootDir, recursive: true); } catch { }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference<FileListViewModel> WeakVm, HomeItemActions Root, HomeItemActions Child, Control RootImage, Control ChildImage)
        CreateAndDisposeActionsGraph(
            Control rootOwner,
            Control childOwner,
            FakeFileService files,
            IFileTagService tags,
            HomeWorkspaceService workspace,
            HomeScriptRunner runner,
            FileSystemEntry entry)
    {
        var vm = CreateViewModel(files);
        var root = new HomeItemActions(rootOwner, vm, files, tags, workspace, runner, _ => { });
        var child = root.ForOwner(childOwner, _ => { });
        var rootImage = root.CreateFileIcon(entry, 24);
        var childImage = child.CreateFileIcon(entry, 24);
        var weakVm = new WeakReference<FileListViewModel>(vm);

        root.Dispose();
        child.Dispose();
        vm.Dispose();
        return (weakVm, root, child, rootImage, childImage);
    }

}
