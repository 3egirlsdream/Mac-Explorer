using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;
using MacExplorer.Models;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "FileDragStart")]
public sealed class FileDragStartViewModelTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Kind", "UI")]
    public void FileDragKeepsCaptureOutsideItemAndCancelsRenameWhileDataIsPending(bool grid, bool multiple)
    {
        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(new FakeFileService("/tmp/DragStartTests"),
            sortFilter: new SortFilterViewModel { ViewMode = grid ? ViewMode.Grid : ViewMode.List });
        vm.Entries.Add(new FileSystemEntry { FullPath = "/tmp/DragStartTests/a.txt", Name = "a.txt" });
        vm.Entries.Add(new FileSystemEntry { FullPath = "/tmp/DragStartTests/folder", Name = "folder", IsDirectory = true });
        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 900, Height = 600, Content = view };
        var pending = new TaskCompletionSource<IReadOnlyList<IStorageItem>>();
        try
        {
            window.Show();
            vm.SelectEntry(vm.Entries[0]);
            if (multiple) vm.SelectEntry(vm.Entries[1], true);
            Dispatcher.UIThread.RunJobs();
            var fast = view.FindControl<FastFileList>("FastList")!;
            var hit = fast;
            var start = hit.TranslatePoint(fast.NameBounds(0).Center, window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            var press = Assert.IsType<PointerPressedEventArgs>(DragField("_dragPointerEvent").GetValue(view));
            Assert.Same(hit, press.Pointer.Captured);
            Assert.Equal(multiple ? 2 : 1, vm.SelectedEntries.Count);
            if (!multiple) Assert.NotNull(DragField("_renameDelayCts").GetValue(view));
            DragField("_dragStorageItemsTask").SetValue(view, pending.Task);

            // No repeated button flag: macOS capture can report this exact sequence.
            var end = new Point(window.Width + 20, start.Y + 40);
            window.MouseMove(end);
            Assert.Null(DragField("_renameDelayCts").GetValue(view));
            Assert.Same(press, DragField("_dragPointerEvent").GetValue(view));
            Assert.Same(hit, press.Pointer.Captured);
            Assert.Equal(multiple ? 2 : 1, vm.SelectedEntries.Count);

            window.MouseUp(end, MouseButton.Left);
            Assert.Null(press.Pointer.Captured);
            Assert.Null(DragField("_dragPointerEvent").GetValue(view));
            Assert.Equal(multiple ? 2 : 1, vm.SelectedEntries.Count);
        }
        finally
        {
            pending.TrySetResult([]);
            window.Close();
        }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void FileDragCaptureLossCancelsPendingRenameAndDrag()
    {
        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(new FakeFileService("/tmp/DragStartTests"));
        vm.Entries.Add(new FileSystemEntry { FullPath = "/tmp/DragStartTests/a.txt", Name = "a.txt" });
        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 900, Height = 600, Content = view };
        try
        {
            window.Show();
            vm.SelectEntry(vm.Entries[0]);
            Dispatcher.UIThread.RunJobs();
            var fast = view.FindControl<FastFileList>("FastList")!;
            window.MouseDown(fast.TranslatePoint(fast.NameBounds(0).Center, window)!.Value, MouseButton.Left);
            var press = Assert.IsType<PointerPressedEventArgs>(DragField("_dragPointerEvent").GetValue(view));
            press.Pointer.Capture(window);
            Assert.Null(DragField("_dragPointerEvent").GetValue(view));
            Assert.Null(DragField("_renameDelayCts").GetValue(view));
            Assert.Same(window, press.Pointer.Captured);
            press.Pointer.Capture(null);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void FileDragPathsDoNotRequireFileSystemAccessAndExcludeVirtualEntries()
    {
        var path = $"/Volumes/Disconnected-{Guid.NewGuid():N}/file.txt";
        Assert.Equal(new[] { path, "/tmp/folder/" }, FileListView.GetLocalDragPaths([
            new() { FullPath = path }, new() { FullPath = path },
            new() { FullPath = "/tmp/folder", IsDirectory = true },
            new() { FullPath = "/tmp/virtual", IsVirtual = true },
            new() { FullPath = "sftp://server/file" }, new() { FullPath = "relative" }
        ]));
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task FileDragFolderDropMovesItsContentsOnDisk()
    {
        using var theme = new FastListTestTheme();
        var root = Directory.CreateTempSubdirectory("drag-folder-move-").FullName;
        var source = Directory.CreateDirectory(Path.Combine(root, "source")).FullName;
        var target = Directory.CreateDirectory(Path.Combine(root, "target")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "nested.txt"), "folder drag");
        var files = new MacFileService();
        using var vm = CreateViewModel(files, navigation: new NavigationViewModel(files)
            { CurrentPath = target, IsHomePage = false });
        await vm.RefreshAsync();
        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 900, Height = 600, Content = view };
        using var services = new ServiceCollection().AddSingleton<IFileService>(files).BuildServiceProvider();
        var previousServices = App.Services;
        App.Services = services;
        try
        {
            window.Show();
            RenderIssue11(window);
            var surface = view.FindControl<Grid>("InteractionSurface")!;
            using var data = new DataTransfer();
            data.Add(DataTransferItem.CreateFile(Assert.IsAssignableFrom<IStorageItem>(
                await window.StorageProvider.TryGetFolderFromPathAsync(new Uri(source + "/")))));
            var drop = new DragEventArgs(DragDrop.DropEvent, data, surface,
                new Point(40, surface.Bounds.Height - 40), KeyModifiers.None) { DragEffects = DragDropEffects.Copy | DragDropEffects.Move };
            surface.RaiseEvent(drop);
            await WaitForIssue11Async(() => !Directory.Exists(source));
            Assert.Equal("folder drag", await File.ReadAllTextAsync(Path.Combine(target, "source", "nested.txt")));
            Assert.Equal(DragDropEffects.Move, drop.DragEffects);
        }
        finally
        {
            window.Close();
            App.Services = previousServices;
            Directory.Delete(root, true);
        }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Kind", "UI")]
    public void BackgroundFileDragHitTestMatchesOnlyLocalDraggableEntries(bool grid)
    {
        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(new FakeFileService("/tmp/DragStartTests"),
            sortFilter: new SortFilterViewModel { ViewMode = grid ? ViewMode.Grid : ViewMode.List });
        vm.Entries.Add(new FileSystemEntry { FullPath = "/tmp/DragStartTests/a.txt", Name = "a.txt" });
        vm.Entries.Add(new FileSystemEntry { FullPath = "/tmp/DragStartTests/virtual.txt", Name = "virtual.txt", IsVirtual = true });
        vm.Entries.Add(new FileSystemEntry { FullPath = "sftp://server/remote.txt", Name = "remote.txt" });
        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 900, Height = 600, Content = view };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var fast = view.FindControl<FastFileList>("FastList")!;

            Assert.True(view.CanBeginBackgroundFileDragAt(fast, fast.NameBounds(0).Center));
            Assert.False(view.CanBeginBackgroundFileDragAt(fast, fast.NameBounds(1).Center));
            Assert.False(view.CanBeginBackgroundFileDragAt(fast, fast.NameBounds(2).Center));
            Assert.False(view.CanBeginBackgroundFileDragAt(fast, new Point(fast.Bounds.Width - 10, fast.Bounds.Height - 10)));
            Assert.False(view.CanBeginBackgroundFileDragAt(view, fast.NameBounds(0).Center));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void BackgroundFileDragTrackingUntracksOnCloseEvenWhenLiveHandleCleared()
    {
        using var theme = new FastListTestTheme();
        var files = new FakeFileService("/tmp/DragTrackingTests");
        using var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(new StartupSettings())
            .AddSingleton<IBackgroundTaskManager, BackgroundTaskManager>()
            .AddSingleton<IGlobalSearchScopeService, GlobalSearchScopeService>()
            .AddSingleton<IDragDropBridge>(new MacDragDropBridge(files, new DirectoryChangeNotifier()))
            .BuildServiceProvider();
        var previousServices = App.Services;
        App.Services = services;
        var before = MacNativeFileDrag.TrackedBrowserDragCount;
        var window = new MainWindow { Width = 640, Height = 480 };
        var fakeView = new IntPtr(0x12345678);
        try
        {
            MacNativeFileDrag.TrackBrowserWindow(window, fakeView);
            Assert.Equal(before + 1, MacNativeFileDrag.TrackedBrowserDragCount);
            Assert.True(MacNativeFileDrag.TryUntrackBrowserWindow(window, IntPtr.Zero, out var untracked));
            Assert.Equal(fakeView, untracked);
            Assert.Equal(before, MacNativeFileDrag.TrackedBrowserDragCount);
        }
        finally
        {
            MacNativeFileDrag.TryUntrackBrowserWindow(window, fakeView, out _);
            App.Services = previousServices;
        }
    }

    [Fact(Explicit = true)]
    [Trait("Kind", "Integration")]
    [Trait("Serial", "true")]
    public async Task BackgroundFileDragDelaysOrderingOnlyForDraggableFilesAndPreservesClicks()
    {
        Assert.SkipWhen(!OperatingSystem.IsMacOS(), "Requires macOS AppKit.");
        var output = await NativeHarnessRunner.CompileAndRunAsync(
            "Tests/Native/BrowserDragActivationTests.mm",
            ["-fobjc-arc", "-framework", "AppKit", "-framework", "Foundation", "-framework", "QuartzCore"]);
        Assert.Contains("Browser drag activation native checks passed", output);
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void WindowsDragPreviewBitmapRendersHiDpiSingleAndBatchCards()
    {
        using var theme = new FastListTestTheme();
        var folder = new FileSystemEntry { Name = "Visual Studio 18", FullPath = @"C:\Temp\Visual Studio 18", IsDirectory = true };
        var file = new FileSystemEntry { Name = "readme.md", FullPath = @"C:\Temp\readme.md", IsDirectory = false };
        using var single = FileListView.CreateWindowsDragPreviewBitmap(folder, 1, [(folder, null)], renderScaling: 1.5);
        using var batch = FileListView.CreateWindowsDragPreviewBitmap(folder, 5, [(folder, null), (file, null), (folder, null)], renderScaling: 1.5);
        using var largeBatch = FileListView.CreateWindowsDragPreviewBitmap(folder, 120, [(folder, null), (file, null)], renderScaling: 1.0, isDarkTheme: true);

        Assert.Equal(168, single.PixelSize.Width);
        Assert.Equal(168, single.PixelSize.Height);
        Assert.Equal(168, batch.PixelSize.Width);
        Assert.Equal(168, batch.PixelSize.Height);
        Assert.Equal(112, largeBatch.PixelSize.Width);
        Assert.Equal(112, largeBatch.PixelSize.Height);
    }

#if WINDOWS
    [Fact]
    [Trait("Kind", "Unit")]
    public void WindowsNativeDragNormalizesFolderSeparatorsAndDeduplicatesCaseInsensitively()
    {
        var paths = MacExplorer.Platforms.Windows.Native.WindowsNativeFileDrag.NormalizeWindowsPaths([
            @"C:\Users\Demo\Visual Studio 18\",
            @"c:\users\demo\visual studio 18",
            @"C:\",
            @"C:\Users\Demo\file.txt",
            "   "
        ]);

        Assert.Equal(new[]
        {
            @"C:\Users\Demo\Visual Studio 18",
            @"C:\",
            @"C:\Users\Demo\file.txt"
        }, paths);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void FileDropPolicyHandlesWindowsCaseInsensitiveDestinations()
    {
        Assert.True(FileDropPolicy.IsSameDestination(@"C:\Users\Demo\a.txt", @"c:\users\demo"));
        Assert.Equal(DragDropEffects.None, FileDropPolicy.GetEffect([@"C:\Users\Demo\Folder"], @"c:\users\demo\folder\sub"));
        Assert.Equal(DragDropEffects.Move, FileDropPolicy.GetEffect([@"C:\Users\Demo\a.txt"], @"c:\users\demo\target"));
    }
#endif

}

public abstract partial class FileListViewModelTestBase
{
    protected static FieldInfo DragField(string name)
        => typeof(FileListView).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!;

}
