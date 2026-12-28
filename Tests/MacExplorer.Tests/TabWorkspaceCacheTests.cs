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
        Assert.Same(original, fixture.Workspaces[second]);
        Assert.Single(fixture.Window.PaneSlots);
        Assert.True(original.IsVisible);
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
    public async Task TabCacheRetainsLoadedThumbnailsAcrossPaneReuseAndTrimsWhenIdle()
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
        Assert.Single(fixture.Window.PaneSlots);
        Assert.Equal(bytes, images.CachedBytes);
        fixture.Model.SelectedTab = first;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(bitmap, images.Get(entry));
        Assert.Equal(bytes, images.CachedBytes);
        for (var i = 0; i < 4; i++) fixture.Model.SelectedTab = fixture.AddTab();
        Dispatcher.UIThread.RunJobs();
        Assert.Single(fixture.Window.PaneSlots);
        MemoryCacheMaintenance.TrimNow(DateTime.UtcNow.AddMinutes(2));
        Assert.Equal(0, images.CachedBytes);
        Assert.Equal(0, images.PendingCount);
    }

    [AvaloniaFact(Explicit = true)]
    public void HiddenWorkspaceTrimDropsItsVisibleThumbnailsAfterIdle()
    {
        var images = new FastFileListImages();
        var entry = new FileSystemEntry
        {
            FullPath = "/tmp/tab-cache-tests/hidden-visible.txt",
            Name = "hidden-visible.txt",
            Extension = ".txt"
        };
        images.UpdateVisible([entry], 64);
        images.SeedBitmap(entry, OnePixelBitmap());
        Assert.True(images.CachedBytes > 0);

        images.SetWorkspaceVisible(false);
        images.TrimMemory(DateTime.UtcNow.AddMinutes(2));
        Assert.Equal(0, images.CachedBytes);

        images.SetWorkspaceVisible(true);
        images.UpdateVisible([entry], 64);
        images.SeedBitmap(entry, OnePixelBitmap());
        images.TrimMemory(DateTime.UtcNow.AddMinutes(2));
        Assert.True(images.CachedBytes > 0);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task HiddenTabThumbnailsBecomeIdleTrimEligibleWhileVisibleTabStaysCached()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var firstWorkspace = fixture.Workspaces[first];
        var firstList = firstWorkspace.FileListView.FindControl<FastFileList>("FastList")!;
        var hiddenImages = firstList.Images;
        hiddenImages.Clear();
        firstList.ThumbnailProvider = null;
        var hiddenEntry = firstList.Rows[firstList.VisibleRange.First];
        hiddenImages.UpdateVisible([hiddenEntry], 64);
        hiddenImages.SeedBitmap(hiddenEntry, OnePixelBitmap());
        var hiddenBytes = hiddenImages.CachedBytes;
        Assert.True(hiddenBytes > 0);

        var second = fixture.AddTab();
        fixture.Model.SelectedTab = second;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(firstWorkspace, fixture.Workspaces[second]);
        Assert.Single(fixture.Window.PaneSlots);
        Assert.Equal(hiddenBytes, hiddenImages.CachedBytes);

        var visibleEntry = new FileSystemEntry
        {
            FullPath = "/tmp/tab-cache-tests/visible.txt",
            Name = "visible.txt",
            Extension = ".txt"
        };
        hiddenImages.UpdateVisible([visibleEntry], 64);
        hiddenImages.SeedBitmap(visibleEntry, OnePixelBitmap());
        var visibleBytes = hiddenImages.CachedBytes - hiddenBytes;
        Assert.True(visibleBytes > 0);

        MemoryCacheMaintenance.TrimNow(DateTime.UtcNow.AddMinutes(2));

        Assert.Equal(visibleBytes, hiddenImages.CachedBytes);

        fixture.Model.SelectedTab = first;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(firstWorkspace, fixture.Workspaces[first]);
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
        Assert.Single(fixture.Window.PaneSlots);
        Assert.False(original.IsDisposed);
        var reads = fixture.Files.EnumerateDirectoryCallCount;
        fixture.Model.SelectedTab = first;
        Dispatcher.UIThread.RunJobs();
        var restored = fixture.Workspaces[first];
        Assert.Same(original, restored);
        Assert.Equal(offset, restored.FileListView.FindControl<FastFileList>("FastList")!.Offset.Y);
        Assert.Equal(reads, fixture.Files.EnumerateDirectoryCallCount);
        Assert.Equal(first.FileList.Entries[30].FullPath, Assert.Single(first.FileList.SelectedEntries).FullPath);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheProtectsVisiblePanesAndDisposesSurplusSlotsOnShrink()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var second = fixture.AddTab();
        fixture.Model.SelectedTab = second;
        fixture.Model.SelectedTab = first;
        for (var i = 0; i < 3; i++) fixture.Model.SelectedTab = fixture.AddTab();
        Dispatcher.UIThread.RunJobs();
        Assert.Single(fixture.Window.PaneSlots);
        fixture.Model.CreateGroup(fixture.Model.Tabs.ToArray());
        fixture.Model.SetPaneLayout(PaneLayout.TwoColumns);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, fixture.Window.PaneSlots.Count);
        var pinned = fixture.Model.VisiblePanes.First(tab => tab != fixture.Model.SelectedTab);
        var pinnedView = fixture.Workspaces[pinned];
        for (var i = 0; i < 5; i++) fixture.Model.SelectedTab = fixture.AddTab(pinned.Group);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(2, fixture.Window.PaneSlots.Count);
        Assert.Same(pinnedView, fixture.Workspaces[pinned]);
        Assert.True(pinnedView.IsVisible);
        Assert.Equal(2, fixture.Workspaces.Values.Count(view => view.IsVisible));

        // Shrinking back to single pane immediately disposes the surplus workspace slot.
        fixture.Model.SetPaneLayout(PaneLayout.Single);
        Dispatcher.UIThread.RunJobs();
        Assert.Single(fixture.Window.PaneSlots);
        Assert.True(pinnedView.IsDisposed);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TabCacheRebindsSlotOnSwitchAndDisposesClosedTabWithoutDisposingSharedSlot()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var first = fixture.Model.SelectedTab!;
        var sharedSlot = fixture.Workspaces[first];
        first.FileList.IsPreviewPaneVisible = true;
        first.FileList.IsInfoPanelVisible = true;
        Dispatcher.UIThread.RunJobs();
        Assert.IsType<InfoPanelView>(sharedSlot.FindControl<ContentControl>("InfoPanelHost")!.Content);
        var directoryWork = (CancellationTokenSource)typeof(FileListViewModel)
            .GetField("_directoryWorkCts", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(first.FileList)!;
        var second = fixture.AddTab();
        fixture.Model.SelectedTab = second;
        Dispatcher.UIThread.RunJobs();
        Assert.Same(sharedSlot, fixture.Workspaces[second]);
        Assert.True(sharedSlot.IsVisible);
        var close = (Task)typeof(MainWindow).GetMethod("CloseTabCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Window, [first])!;
        await close;
        Assert.False(fixture.Model.Tabs.Contains(first));
        Assert.True(directoryWork.IsCancellationRequested);
        Assert.Empty(first.FileList.Entries);
        Assert.False(sharedSlot.IsDisposed);
        Assert.Single(fixture.Window.PaneSlots);
    }

    private static Avalonia.Media.Imaging.Bitmap OnePixelBitmap()
        => new(new MemoryStream(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")));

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

    [AvaloniaFact(Explicit = true)]
    public async Task CustomPageAndWindowMinimizeSyncWorkspaceVisibilitySoHiddenCachesTrimAndRecover()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var tab = fixture.Model.SelectedTab!;
        var workspace = fixture.Workspaces[tab];
        var list = workspace.FileListView.FindControl<FastFileList>("FastList")!;
        var images = list.Images;
        var entry = list.Rows[list.VisibleRange.First];
        images.SeedBitmap(entry, OnePixelBitmap());
        Assert.True(images.IsWorkspaceVisible);
        Assert.True(images.CachedBytes > 0);

        // Switching the active tab to Home hides FileListControl -> must sync _workspaceVisible = false.
        tab.FileList.GoHome();
        Dispatcher.UIThread.RunJobs();
        Assert.False(workspace.FileListView.IsVisible);
        Assert.False(images.IsWorkspaceVisible);
        MemoryCacheMaintenance.TrimNow(DateTime.UtcNow.AddMinutes(2));
        Assert.Equal(0, images.CachedBytes);

        // Navigating back to folder restores visibility.
        await tab.FileList.NavigateToAsync(fixture.Files.HomeDirectory);
        Dispatcher.UIThread.RunJobs();
        Assert.True(workspace.FileListView.IsVisible);
        Assert.True(images.IsWorkspaceVisible);

        // Minimizing window also sets _workspaceVisible = false and trims; restoring recovers it.
        images.UpdateVisible([entry], 64);
        images.SeedBitmap(entry, OnePixelBitmap());
        fixture.Window.WindowState = WindowState.Minimized;
        Dispatcher.UIThread.RunJobs();
        Assert.False(images.IsWorkspaceVisible);
        MemoryCacheMaintenance.TrimNow(DateTime.UtcNow.AddMinutes(2));
        Assert.Equal(0, images.CachedBytes);

        fixture.Window.WindowState = WindowState.Normal;
        Dispatcher.UIThread.RunJobs();
        Assert.True(images.IsWorkspaceVisible);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task ClosingParentTabPreservesChildTabVisibleThumbnails()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var parentDir = fixture.Files.HomeDirectory;
        var childDir = $"{parentDir}/child";
        fixture.Files.Seed(new FileSystemEntry
        {
            FullPath = childDir,
            Name = "child",
            IsDirectory = true,
            IconKey = "folder"
        });
        var childFile = new FileSystemEntry
        {
            FullPath = $"{childDir}/photo.png",
            Name = "photo.png",
            Extension = ".png"
        };
        fixture.Files.Seed(childFile);

        var parentTab = fixture.Model.SelectedTab!;
        var childTab = fixture.AddTab();
        await childTab.FileList.NavigateToAsync(childDir);
        fixture.Model.SelectedTab = childTab;
        Dispatcher.UIThread.RunJobs();

        var list = fixture.Workspaces[childTab].FileListView.FindControl<FastFileList>("FastList")!;
        list.Images.UpdateVisible([childFile], 64);
        list.Images.SeedBitmap(childFile, OnePixelBitmap());
        Assert.True(list.Images.CachedBytes > 0);

        var close = (Task)typeof(MainWindow).GetMethod("CloseTabCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(fixture.Window, [parentTab])!;
        await close;

        Assert.True(list.Images.CachedBytes > 0);
        Assert.NotNull(list.Images.Get(childFile));
    }

    [AvaloniaFact(Explicit = true)]
    public async Task SetPaneLayoutAndGroupSwitchTriggerSingleRebuildPaneLayout()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var tabA1 = fixture.Model.SelectedTab!;
        var tabA2 = fixture.AddTab();
        var tabB1 = fixture.AddTab();
        var tabB2 = fixture.AddTab();
        var groupA = fixture.Model.CreateGroup([tabA1, tabA2]);
        var groupB = fixture.Model.CreateGroup([tabB1, tabB2]);

        fixture.Model.SelectedTab = tabA1;
        Dispatcher.UIThread.RunJobs();
        var beforeSplit = fixture.Window.PaneLayoutRebuildCount;
        fixture.Model.SetPaneLayout(PaneLayout.TwoColumns);
        Assert.Equal(beforeSplit + 1, fixture.Window.PaneLayoutRebuildCount);

        var beforeGroupSwitch = fixture.Window.PaneLayoutRebuildCount;
        fixture.Model.ActivateGroup(groupB);
        Assert.Equal(beforeGroupSwitch + 1, fixture.Window.PaneLayoutRebuildCount);

        var beforeShrink = fixture.Window.PaneLayoutRebuildCount;
        fixture.Model.ActivateGroup(groupA);
        Assert.Equal(beforeShrink + 1, fixture.Window.PaneLayoutRebuildCount);

        var beforeSingle = fixture.Window.PaneLayoutRebuildCount;
        fixture.Model.SetPaneLayout(PaneLayout.Single);
        Assert.Equal(beforeSingle + 1, fixture.Window.PaneLayoutRebuildCount);
        Assert.NotNull(groupB);
    }

    [AvaloniaFact(Explicit = true)]
    public async Task SplitViewFocusingInactivePaneSearchBoxKeepsSearchBoxFocused()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var leftTab = fixture.Model.SelectedTab!;
        var rightTab = fixture.AddTab();
        fixture.Model.SelectedTab = leftTab;
        fixture.Model.SetPaneLayout(PaneLayout.TwoColumns);
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();

        var rightWorkspace = fixture.Workspaces[rightTab];
        var rightSearchBox = rightWorkspace.FindControl<TextBox>("SearchBox")!;
        Assert.True(rightSearchBox.Focus(Avalonia.Input.NavigationMethod.Tab));
        Dispatcher.UIThread.RunJobs();

        Assert.Same(rightTab, fixture.Model.SelectedTab);
        Assert.Same(rightSearchBox, fixture.Window.FocusManager?.GetFocusedElement());
    }

    [AvaloniaFact(Explicit = true)]
    public async Task ReleaseUnusedPagesClearsHiddenHostedViewAndAllowsCleanReopen()
    {
        using var theme = new FastListTestTheme();
        await using var fixture = await TabCacheFixture.CreateAsync();
        var tab = fixture.Model.SelectedTab!;
        var workspace = fixture.Workspaces[tab];

        await tab.FileList.NavigateToAsync(VirtualPath.Home);
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();

        var homeHost = workspace.FindControl<ContentControl>("HomeViewHost")!;
        Assert.True(homeHost.IsVisible);
        Assert.True(homeHost.Content is HomeView);

        await tab.FileList.NavigateToAsync(fixture.Files.HomeDirectory);
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
        Assert.False(homeHost.IsVisible);

        var weakHome = ReleaseHiddenHomeView(workspace);
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        if (Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(fixture.Window)?.Compositor is { } compositor)
            await compositor.RequestCommitAsync();
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.Null(homeHost.Content);
        Assert.False(weakHome.TryGetTarget(out _));

        // Re-navigating back to Home must cleanly recreate and render HomeView.
        await tab.FileList.NavigateToAsync(VirtualPath.Home);
        Dispatcher.UIThread.RunJobs();
        fixture.Window.UpdateLayout();
        Assert.True(homeHost.IsVisible);
        Assert.IsType<HomeView>(homeHost.Content);
    }

    [AvaloniaFact(Explicit = true)]
    public void ReleaseAvaloniaEditFocusedElementClearsClosedWindowStaticRoot()
    {
        _ = AvaloniaEdit.ApplicationCommands.Copy;
        var weakWindow = CreateFocusAndCloseWindow();
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }

        Assert.False(weakWindow.TryGetTarget(out _));
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference<Window> CreateFocusAndCloseWindow()
    {
        var input = new TextBox { Text = "focus-target" };
        var window = new Window { Width = 320, Height = 200, Content = input };
        var weak = new WeakReference<Window>(window);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        input.Focus();
        Dispatcher.UIThread.RunJobs();
        window.Close();
        Dispatcher.UIThread.RunJobs();
        App.ReleaseAvaloniaEditFocusedElement(window);
        return weak;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference<HomeView> ReleaseHiddenHomeView(ExplorerWorkspaceView workspace)
    {
        var homeHost = workspace.FindControl<ContentControl>("HomeViewHost")!;
        var weak = new WeakReference<HomeView>((HomeView)homeHost.Content!);
        workspace.ReleaseUnusedPages(
            keepHome: false,
            keepAi: false,
            keepNetwork: false,
            keepDisk: false,
            keepGit: false,
            keepSettings: false,
            keepPluginRoutes: null);
        return weak;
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
            Window.PaneSlots.Where(slot => slot.Tab != null).ToDictionary(slot => slot.Tab!, slot => slot);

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
