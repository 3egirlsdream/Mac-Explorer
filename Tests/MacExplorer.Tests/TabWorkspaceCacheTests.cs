using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "TabWorkspaceCache")]
public sealed class TabWorkspaceCacheViewModelTests : FileListViewModelTestBase
{
    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheReusesAttachedListAndScrollWithoutReadingDirectory()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var original = fixture.Workspaces[first];
        var list = original.FileListView.FindControl<FastFileList>("FastList")!;
        Control scroll = original.FileListView.FindControl<ScrollViewer>("FastListHost")!;
        var detached = 0;
        original.DetachedFromVisualTree += (_, _) => detached++;
        first.FileList.SetSelection([first.FileList.Entries[30]]);
        list.ScrollToOffset(420);
        Dispatcher.UIThread.RunJobs();
        var offset = list.Offset.Y;
        Assert.True(offset > 0);
        var reads = fixture.Files.EnumerateDirectoryCallCount;
        var second = fixture.AddTab();
        fixture.Model.SelectedTab = second;
        Dispatcher.UIThread.RunJobs();
        Assert.False(original.IsVisible);
        Assert.False(((ILivePreviewWorkspace)original).CanActivateLivePreview);
        fixture.Model.SelectedTab = first;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(original, fixture.Workspaces[first]);
        Assert.Same(list, original.FileListView.FindControl<FastFileList>("FastList"));
        Assert.Same(scroll, original.FileListView.FindControl<ScrollViewer>("FastListHost"));
        Assert.Equal(0, detached);
        Assert.Equal(reads, fixture.Files.EnumerateDirectoryCallCount);
        Assert.Equal(first.FileList.Entries[30].FullPath, Assert.Single(first.FileList.SelectedEntries).FullPath);
        Assert.Equal(offset, list.Offset.Y);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheRetainsLoadedThumbnailsAndReleasesThemOnEviction()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var list = fixture.Workspaces[first].FileListView.FindControl<FastFileList>("FastList")!;
        var images = list.Images;
        images.Clear();
        list.ThumbnailProvider = null;
        // Seed a decoded bitmap: this test concerns workspace ownership, not the platform decoder.
        var entry = list.Rows[list.VisibleRange.First];
        var bitmap = new Avalonia.Media.Imaging.Bitmap(new MemoryStream(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")));
        images.SeedBitmap(entry, bitmap);
        var bytes = images.CachedBytes;
        Assert.True(bytes > 0);
        var other = fixture.AddTab();
        fixture.Model.SelectedTab = other;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(bytes, images.CachedBytes);
        fixture.Model.SelectedTab = first;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(bitmap, images.Get(entry));
        Assert.Equal(bytes, images.CachedBytes);
        for (var i = 0; i < 4; i++) fixture.Model.SelectedTab = fixture.AddTab();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, images.CachedBytes);
        Assert.Equal(0, images.PendingCount);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheLargeDirectorySwitchKeepsRowsAndDoesNotEnumerate()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync(10000);
        var first = fixture.Model.SelectedTab!;
        var other = fixture.AddTab();
        var original = fixture.Workspaces[first];
        var reads = fixture.Files.EnumerateDirectoryCallCount;
        for (var i = 0; i < 3; i++)
        {
            fixture.Model.SelectedTab = other;
            Dispatcher.UIThread.RunJobs();
            fixture.Model.SelectedTab = first;
            Dispatcher.UIThread.RunJobs();
            Assert.Same(original, fixture.Workspaces[first]);
            Assert.Equal(10000, original.FileListView.FindControl<FastFileList>("FastList")!.Rows.Count);
        }
        Assert.Equal(reads, fixture.Files.EnumerateDirectoryCallCount);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheEvictsLeastRecentAndRestoresItsAnchor()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var original = fixture.Workspaces[first];
        var list = original.FileListView.FindControl<FastFileList>("FastList")!;
        list.ScrollToOffset(420);
        first.FileList.SetSelection([first.FileList.Entries[30]]);
        Dispatcher.UIThread.RunJobs();
        var offset = list.Offset.Y;
        for (var i = 0; i < 4; i++)
        {
            fixture.Model.SelectedTab = fixture.AddTab();
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal(4, fixture.Workspaces.Count);
        Assert.False(fixture.Workspaces.ContainsKey(first));
        Assert.True(original.IsDisposed);
        var reads = fixture.Files.EnumerateDirectoryCallCount;
        fixture.Model.SelectedTab = first;
        Dispatcher.UIThread.RunJobs();
        var restored = fixture.Workspaces[first];
        Assert.NotSame(original, restored);
        Assert.Equal(offset, restored.FileListView.FindControl<FastFileList>("FastList")!.Offset.Y);
        Assert.Equal(reads, fixture.Files.EnumerateDirectoryCallCount);
        Assert.Equal(first.FileList.Entries[30].FullPath, Assert.Single(first.FileList.SelectedEntries).FullPath);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheProtectsVisiblePanesAndHonorsRecentActivation()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var second = fixture.AddTab();
        fixture.Model.SelectedTab = second;
        fixture.Model.SelectedTab = first;
        for (var i = 0; i < 3; i++) fixture.Model.SelectedTab = fixture.AddTab();
        Dispatcher.UIThread.RunJobs();
        Assert.True(fixture.Workspaces.ContainsKey(first));
        Assert.False(fixture.Workspaces.ContainsKey(second));
        fixture.Model.CreateGroup(fixture.Model.Tabs.ToArray());
        fixture.Model.SetPaneLayout(PaneLayout.TwoColumns);
        Dispatcher.UIThread.RunJobs();
        var pinned = fixture.Model.VisiblePanes.First(tab => tab != fixture.Model.SelectedTab);
        var pinnedView = fixture.Workspaces[pinned];
        for (var i = 0; i < 5; i++) fixture.Model.SelectedTab = fixture.AddTab(pinned.Group);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(5, fixture.Workspaces.Count);
        Assert.Same(pinnedView, fixture.Workspaces[pinned]);
        Assert.True(pinnedView.IsVisible);
        Assert.Equal(2, fixture.Workspaces.Values.Count(view => view.IsVisible));
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheShowsTargetBeforeOldPreviewReleaseAndClosesCachedTabs()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var old = fixture.Workspaces[first];
        first.FileList.IsPreviewPaneVisible = true;
        first.FileList.IsInfoPanelVisible = true;
        Dispatcher.UIThread.RunJobs();
        var preview = Assert.IsType<InfoPanelView>(old.FindControl<ContentControl>("InfoPanelHost")!.Content);
        var release = new TaskCompletionSource();
        typeof(InfoPanelView).GetField("_previewLoadTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(preview, release.Task);
        try
        {
            fixture.Model.SelectedTab = fixture.AddTab();
            Dispatcher.UIThread.RunJobs();
            Assert.True(fixture.Workspaces[fixture.Model.SelectedTab!].IsVisible);
            Assert.False(release.Task.IsCompleted);
            Assert.False(old.IsVisible);
            var close = (Task)typeof(MainWindow).GetMethod("CloseTabCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(fixture.Window, [first])!;
            Assert.False(fixture.Model.Tabs.Contains(first));
            Assert.False(close.IsCompleted);
            release.SetResult();
            await close;
            Assert.True(old.IsDisposed);
        }
        finally { release.TrySetResult(); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TwoColumnSidebarStaysOpenUntilItsHeaderButtonIsClicked()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        fixture.AddTab();
        fixture.Model.SetPaneLayout(PaneLayout.TwoColumns);
        Dispatcher.UIThread.RunJobs();

        var workspace = fixture.Workspaces[fixture.Model.VisiblePanes[0]];
        var pane = workspace.FindControl<SplitView>("SidebarSplitView")!;
        var sidebar = workspace.FindControl<FinderSidebarView>("SidebarControl")!;
        var toggle = sidebar.FindControl<Button>("SidebarToggleButton")!;
        var header = sidebar.FindControl<TextBlock>("PinnedFoldersHeader")!;
        var otherTab = fixture.Model.VisiblePanes[1];
        var otherWorkspace = fixture.Workspaces[otherTab];
        Assert.False(pane.IsPaneOpen);

        async Task ClickToggleAsync()
        {
            Point buttonCenter = default;
            await WaitForIssue11Async(() =>
            {
                RenderIssue11(fixture.Window);
                buttonCenter = toggle.TranslatePoint(new Rect(toggle.Bounds.Size).Center, fixture.Window)!.Value;
                return fixture.Window.InputHitTest(buttonCenter) is Visual hit &&
                    hit.GetSelfAndVisualAncestors().Contains(toggle);
            });
            fixture.Window.MouseDown(buttonCenter, MouseButton.Left);
            fixture.Window.MouseUp(buttonCenter, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
        }

        await ClickToggleAsync();
        Assert.True(pane.IsPaneOpen);
        Assert.True(header.IsVisible);
        Assert.Equal(1, Grid.GetColumn(toggle));

        var content = workspace.FindControl<Grid>("PageSurface")!;
        await WaitForIssue11Async(() =>
        {
            RenderIssue11(fixture.Window);
            var origin = content.TranslatePoint(default, workspace);
            return origin?.X >= pane.OpenPaneLength;
        });
        foreach (var target in new[] { workspace, otherWorkspace })
        {
            var fileArea = target.FindControl<Border>("PageContentSurface")!;
            var point = fileArea.TranslatePoint(new Rect(fileArea.Bounds.Size).Center, fixture.Window)!.Value;
            fixture.Window.MouseDown(point, MouseButton.Left);
            fixture.Window.MouseUp(point, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(pane.IsPaneOpen);
        }
        Assert.Same(otherTab, fixture.Model.SelectedTab);
        Assert.False(otherWorkspace.FindControl<SplitView>("SidebarSplitView")!.IsPaneOpen);

        fixture.Model.SelectedTab = fixture.Model.VisiblePanes[0];
        fixture.Model.SetPaneLayout(PaneLayout.Single);
        fixture.Model.SetPaneLayout(PaneLayout.TwoColumns);
        Dispatcher.UIThread.RunJobs();
        Assert.True(pane.IsPaneOpen);

        await ClickToggleAsync();
        Assert.False(pane.IsPaneOpen);
        Assert.True(sidebar.IsRailMode);
        Assert.False(header.IsVisible);
        Assert.Equal(0, Grid.GetColumn(toggle));
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(PaneLayout.TwoColumns, true)]
    [InlineData(PaneLayout.ThreeColumns, true)]
    [InlineData(PaneLayout.FourGrid, true)]
    [InlineData(PaneLayout.FourRows, false)]
    [InlineData(PaneLayout.MainRightTwoRowsLeft, false)]
    public async Task DraggingWorkspaceGapResizesNeighborsAndRestoresGroupProportions(PaneLayout layout, bool columns)
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var window = fixture.Window;
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        var model = fixture.Model;
        var paneCount = MainWindowViewModel.GetPaneCount(layout);
        while (model.Tabs.Count < paneCount) fixture.AddTab();
        model.SetPaneLayout(layout);
        var active = model.SelectedTab!;
        var root = window.FindControl<Grid>("PaneLayoutRoot")!;
        RenderIssue11(window);

        double[] Sizes() => columns
            ? root.ColumnDefinitions.Select(column => column.ActualWidth).ToArray()
            : root.RowDefinitions.Select(row => row.ActualHeight).ToArray();
        var before = Sizes();
        var origin = root.TranslatePoint(default, window)!.Value;
        // Start near the far edge of the visible gap, away from the exact grid boundary.
        var start = origin + (columns ? new Vector(before[0] - 10, root.RowDefinitions[0].ActualHeight / 2)
            : new Vector(root.ColumnDefinitions[0].ActualWidth / 2, before[0] - 10));
        var splitter = Assert.Single(((Visual)window.InputHitTest(start)!).GetSelfAndVisualAncestors().OfType<GridSplitter>());
        Assert.Equal(columns ? GridResizeDirection.Columns : GridResizeDirection.Rows, splitter.ResizeDirection);
        if (layout == PaneLayout.MainRightTwoRowsLeft)
        {
            var insideTallPane = start + new Vector(root.Bounds.Width / 2, 0);
            Assert.Empty(((Visual)window.InputHitTest(insideTallPane)!).GetSelfAndVisualAncestors().OfType<GridSplitter>());
        }
        var end = start + (columns ? new Vector(48, 0) : new Vector(0, 48));
        window.MouseDown(start, MouseButton.Left);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        RenderIssue11(window);
        var resized = Sizes();
        Assert.Equal(before[0] + 48, resized[0], 1);
        Assert.Equal(before[1] - 48, resized[1], 1);
        Assert.Equal(before.Skip(2), resized.Skip(2));
        window.MouseUp(end, MouseButton.Left);
        Assert.Same(active, model.SelectedTab);

        var other = fixture.AddTab();
        model.SelectedTab = other;
        for (var i = 1; i < paneCount; i++) fixture.AddTab();
        model.SetPaneLayout(layout);
        RenderIssue11(window);
        Assert.Equal(before, Sizes());
        model.SelectedTab = active;
        RenderIssue11(window);
        Assert.Equal(resized, Sizes());
        if (columns) window.Width -= 160;
        else window.Height -= 100;
        RenderIssue11(window);
        var smaller = Sizes();
        Assert.True(smaller.Sum() < resized.Sum());
        Assert.InRange(Math.Abs(smaller[0] - resized[0] * smaller.Sum() / resized.Sum()), 0, 1);
        model.SetPaneLayout(PaneLayout.Single);
        Assert.Empty(root.Children.OfType<GridSplitter>());
    }

    [AvaloniaTheory(Explicit = true)]
    [MemberData(nameof(CachedPaneLayouts))]
    public async Task TabCacheReturningToSinglePaneFillsWindowAndRestoresSidebar(PaneLayout layout, int activeIndex)
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        while (fixture.Model.Tabs.Count < MainWindowViewModel.GetPaneCount(layout)) fixture.AddTab();
        var root = fixture.Window.FindControl<Grid>("PaneLayoutRoot")!;
        for (var cycle = 0; cycle < 3; cycle++)
        {
            fixture.Model.SetPaneLayout(layout);
            Dispatcher.UIThread.RunJobs();
            fixture.Model.SelectedTab = fixture.Model.VisiblePanes[activeIndex];
            var tab = fixture.Model.SelectedTab!;
            var workspace = fixture.Workspaces[tab];
            Assert.True(workspace.IsCompact);
            fixture.Model.SetPaneLayout(PaneLayout.Single);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(workspace, fixture.Workspaces[tab]);
            Assert.Single(fixture.Workspaces.Values, view => view.IsVisible);
            Assert.Equal(root.Bounds.Width, workspace.Bounds.Width, 1);
            Assert.Equal(root.Bounds.Height, workspace.Bounds.Height, 1);
            Assert.False(workspace.IsCompact);
            Assert.True(workspace.FindControl<SplitView>("SidebarSplitView")!.IsPaneOpen);
            Assert.False(workspace.FindControl<FinderSidebarView>("SidebarControl")!.IsRailMode);
        }
    }

}

public abstract partial class FileListViewModelTestBase
{
    public static IEnumerable<object[]> CachedPaneLayouts()
    {
        foreach (var layout in new[]
                 {
                     PaneLayout.TwoColumns,
                     PaneLayout.MainLeftTwoRowsRight,
                     PaneLayout.FourGrid
                 })
        {
            yield return [layout, 0];
            yield return [layout, MainWindowViewModel.GetPaneCount(layout) - 1];
        }
    }

    protected sealed class TabCacheFixture : IAsyncDisposable
    {
        private readonly IServiceProvider _previousServices;
        private readonly ServiceProvider _services;
        public FakeFileService Files { get; }
        public MainWindow Window { get; }
        public MainWindowViewModel Model { get; }
        public Dictionary<ExplorerTabViewModel, ExplorerWorkspaceView> Workspaces =>
            (Dictionary<ExplorerTabViewModel, ExplorerWorkspaceView>)typeof(MainWindow)
                .GetField("_workspaceViews", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(Window)!;

        private TabCacheFixture(FakeFileService files, FileListViewModel first,
            Action<IServiceCollection>? configureServices)
        {
            Files = files;
            _previousServices = App.Services;
            var settings = new StartupSettings();
            var services = new ServiceCollection()
                .AddSingleton<ISettingsService>(settings)
                .AddSingleton<IBackgroundTaskManager, BackgroundTaskManager>()
                .AddSingleton<IGlobalSearchScopeService, GlobalSearchScopeService>()
                .AddSingleton<IDragDropBridge>(new MacDragDropBridge(files, new DirectoryChangeNotifier()));
            configureServices?.Invoke(services);
            _services = services.BuildServiceProvider();
            App.Services = _services;
            Model = new MainWindowViewModel(first);
            Window = new MainWindow { Width = 1280, Height = 800, DataContext = Model };
            typeof(MainWindow).GetField("_initialized", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(Window, true);
            Window.Show();
            Dispatcher.UIThread.RunJobs();
        }

        public static async Task<TabCacheFixture> CreateAsync(int entries = 200,
            Action<IServiceCollection>? configureServices = null,
            IApplicationLauncherService? launcherService = null)
        {
            var files = new FakeFileService("/tmp/tab-cache-tests");
            for (var i = 0; i < entries; i++) files.Seed(new FileSystemEntry
                { FullPath = $"{files.HomeDirectory}/{i:D4}.txt", Name = $"{i:D4}.txt" });
            var first = CreateViewModel(files, launcherService: launcherService);
            first.SetViewMode(ViewMode.List);
            await first.RefreshAsync();
            return new TabCacheFixture(files, first, configureServices);
        }

        public ExplorerTabViewModel AddTab(TabGroupViewModel? group = null)
        {
            var vm = CreateViewModel(Files);
            return Model.AddTab(vm, select: false, group: group);
        }

        public async ValueTask DisposeAsync()
        {
            Window.Close();
            while (Window.IsVisible)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Yield();
            }
            foreach (var tab in Model.Tabs) tab.FileList.Dispose();
            App.Services = _previousServices;
            _services.Dispose();
        }
    }

}
