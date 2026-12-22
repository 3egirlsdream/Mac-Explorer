using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "MillerColumns")]
public sealed class MillerColumnsTests : FileListViewModelTestBase
{
    [AvaloniaFact]
    public async Task ColumnsExpandRecursivelyReplaceSiblingsAndTruncateOnBreadcrumbClick()
    {
        const string root = "/tmp/FKFinderColumnTree";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "FKFinder", folder: true));
        files.Seed(TreeEntry(root, "Other", folder: true));
        files.Seed(TreeEntry(root + "/FKFinder", "Views", folder: true));
        files.Seed(TreeEntry(root + "/FKFinder", "README.md"));
        files.Seed(TreeEntry(root + "/FKFinder/Views", "MainWindow.axaml"));
        files.Seed(TreeEntry(root + "/Other", "notes.txt"));

        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();
        vm.SetViewMode(ViewMode.Column);

        Assert.Single(vm.MillerColumns);
        Assert.Equal(root, vm.MillerColumns[0].DirectoryPath);
        Assert.Equal(2, vm.MillerColumns[0].Entries.Count);

        var fkFinder = vm.MillerColumns[0].Entries.Single(e => e.Name == "FKFinder");
        await vm.OpenColumnForFolderAsync(0, fkFinder);
        Assert.Equal(2, vm.MillerColumns.Count);
        Assert.Equal(fkFinder.FullPath, vm.MillerColumns[0].ExpandedChildPath);
        Assert.Equal(fkFinder.FullPath, vm.MillerColumns[1].DirectoryPath);
        Assert.Equal(2, vm.MillerColumns[1].Entries.Count);

        var views = vm.MillerColumns[1].Entries.Single(e => e.Name == "Views");
        await vm.OpenColumnForFolderAsync(1, views);
        Assert.Equal(3, vm.MillerColumns.Count);
        Assert.Equal(views.FullPath, vm.MillerColumns[2].DirectoryPath);
        Assert.Equal("MainWindow.axaml", Assert.Single(vm.MillerColumns[2].Entries).Name);

        Assert.Equal(views.FullPath, vm.Breadcrumbs.Last().FullPath);

        // Clicking an ancestor already present in the column stack trims right columns without resetting root.
        await vm.NavigateToAsync(fkFinder.FullPath);
        Assert.Equal(2, vm.MillerColumns.Count);
        Assert.Equal(root, vm.MillerColumns[0].DirectoryPath);
        Assert.Equal(1, vm.ActiveColumnIndex);

        // Clicking a sibling in column 0 replaces column 1.
        var other = vm.MillerColumns[0].Entries.Single(e => e.Name == "Other");
        await vm.OpenColumnForFolderAsync(0, other);
        Assert.Equal(2, vm.MillerColumns.Count);
        Assert.Equal(other.FullPath, vm.MillerColumns[1].DirectoryPath);
        Assert.Equal("notes.txt", Assert.Single(vm.MillerColumns[1].Entries).Name);
    }

    [AvaloniaFact]
    public async Task SelectingFileShowsInlineTiledDetailPaneWithoutOpeningDrawerOverlay()
    {
        const string root = "/tmp/FKFinderColumnInlineInfo";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "FKFinder", folder: true));
        files.Seed(TreeEntry(root + "/FKFinder", "Sub", folder: true));
        files.Seed(TreeEntry(root + "/FKFinder", "XCODE_编译说明.md"));

        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();
        Assert.False(vm.IsInfoPanelVisible);

        var tab = new ExplorerTabViewModel(vm) { IsActive = true };
        var workspace = new ExplorerWorkspaceView { DataContext = tab };
        var window = new Window { Width = 1100, Height = 680, Content = workspace };
        window.Show();
        try
        {
            vm.SetViewMode(ViewMode.Column);
            Dispatcher.UIThread.RunJobs();

            var fkFinder = vm.MillerColumns[0].Entries.Single(e => e.Name == "FKFinder");
            await vm.OpenColumnForFolderAsync(0, fkFinder);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsColumnInlinePreviewVisible);

            // Selecting a leaf file displays the inline tiled InfoPanelView inside MillerColumnsView
            // while keeping the floating InfoDrawer closed.
            var readme = vm.MillerColumns[1].Entries.Single(e => e.Name == "XCODE_编译说明.md");
            vm.SelectSingleColumnEntry(1, readme);
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsColumnInlinePreviewVisible);
            Assert.False(vm.IsInfoPanelVisible);
            Assert.False(workspace.FindControl<SplitView>("InfoDrawer")!.IsPaneOpen);
            var columnsView = workspace.FileListView.ColumnsView!;
            Assert.True(columnsView.IsInlineDetailVisible);
            Assert.NotNull(columnsView.InlineInfoPanel);
            Assert.True(columnsView.InlineInfoPanel!.IsEmbeddedInColumnView);

            // Selecting a folder hides the inline preview to make room for the child column.
            var sub = vm.MillerColumns[1].Entries.Single(e => e.Name == "Sub");
            vm.SelectSingleColumnEntry(1, sub);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsColumnInlinePreviewVisible);
            Assert.False(columnsView.IsInlineDetailVisible);

            // Toggling info manually pins it open inline, even for a folder.
            vm.ToggleInfoPanel();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsColumnInlinePreviewVisible);
            Assert.True(columnsView.IsInlineDetailVisible);
            Assert.False(workspace.FindControl<SplitView>("InfoDrawer")!.IsPaneOpen);

            // Leaving Column View hides inline detail without polluting IsInfoPanelVisible.
            vm.SetViewMode(ViewMode.List);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.IsColumnInlinePreviewVisible);
            Assert.False(vm.IsInfoPanelVisible);
        }
        finally
        {
            window.Close();
            workspace.Dispose();
            tab.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task DefaultColumnAndGalleryViewModesRenderEntriesWithoutBlankState()
    {
        const string root = "/tmp/FKFinderDefaultModes";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "FolderA", folder: true));
        files.Seed(TreeEntry(root, "doc.md"));

        using var theme = new FastListTestTheme();

        // Case 1: Start directly in ViewMode.Column (default saved mode).
        using (var colVm = CreateViewModel(files, sortFilter: new SortFilterViewModel { ViewMode = ViewMode.Column }))
        {
            await colVm.RefreshAsync();
            var view = new FileListView { DataContext = colVm };
            var window = new Window { Width = 960, Height = 640, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(view.IsColumnViewVisible);
                Assert.Single(colVm.MillerColumns);
                Assert.Equal(2, colVm.MillerColumns[0].Entries.Count);
                Assert.NotNull(view.ColumnsView);
                Assert.Equal(1, view.ColumnsView!.ColumnCount);
                Assert.Equal(2, view.ColumnsView.GetColumnList(0)!.Rows.Count);
                Assert.Equal(colVm.PhotoCoverStyle, view.ColumnsView.FolderIconStyle);
            }
            finally { window.Close(); }
        }

        // Case 2: Start directly in ViewMode.Gallery (default saved mode).
        using (var galVm = CreateViewModel(files, sortFilter: new SortFilterViewModel { ViewMode = ViewMode.Gallery }))
        {
            await galVm.RefreshAsync();
            var view = new FileListView { DataContext = galVm };
            var window = new Window { Width = 960, Height = 640, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Assert.True(view.IsGalleryVisible);
                Assert.NotNull(view.GalleryFilmstrip);
                Assert.Equal(2, view.GalleryFilmstrip!.Items.Count);
            }
            finally { window.Close(); }
        }
    }

    [AvaloniaFact]
    public async Task KeyboardLeftRightMultiSelectAndSortReprojectionWorkAcrossColumns()
    {
        const string root = "/tmp/FKFinderColumnNav";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "Alpha", folder: true));
        files.Seed(TreeEntry(root, "Beta", folder: true));
        files.Seed(TreeEntry(root + "/Alpha", "b.txt"));
        files.Seed(TreeEntry(root + "/Alpha", "a.txt"));

        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();
        vm.SetViewMode(ViewMode.Column);

        var alpha = vm.MillerColumns[0].Entries.Single(e => e.Name == "Alpha");
        await vm.OpenColumnForFolderAsync(0, alpha);
        vm.SelectSingleColumnEntry(0, alpha);

        Assert.True(vm.MoveColumnFocusRight());
        Assert.Equal(1, vm.ActiveColumnIndex);
        Assert.Equal("a.txt", Assert.Single(vm.SelectedEntries).Name);

        vm.SetSort(SortField.Name, ascending: false);
        await Task.Delay(50);
        Assert.Equal("b.txt", vm.MillerColumns[1].Entries[0].Name);

        Assert.True(vm.MoveColumnFocusLeft());
        Assert.Equal(0, vm.ActiveColumnIndex);
        Assert.Equal("Alpha", Assert.Single(vm.SelectedEntries).Name);

        var beta = vm.MillerColumns[0].Entries.Single(e => e.Name == "Beta");
        vm.SelectColumnEntries(0, [alpha, beta], beta);
        Assert.Single(vm.MillerColumns);
        Assert.Equal(2, vm.SelectedEntries.Count);
    }

    [AvaloniaFact]
    public async Task ToolbarFiveViewModesSwitchBetweenGridListColumnGalleryAndTree()
    {
        const string root = "/tmp/FKFinderFiveModes";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "FolderA", folder: true));
        files.Seed(TreeEntry(root, "doc.md"));

        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();

        var toolbar = new FinderToolbar { DataContext = vm };
        var fileList = new FileListView { DataContext = vm };
        var rootGrid = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,*") };
        rootGrid.Children.Add(toolbar);
        Grid.SetRow(fileList, 1);
        rootGrid.Children.Add(fileList);

        var window = new Window { Width = 960, Height = 640, Content = rootGrid };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();

            var columnToggle = toolbar.FindControl<ToggleButton>("ColumnViewToggle")!;
            var galleryToggle = toolbar.FindControl<ToggleButton>("GalleryViewToggle")!;
            var treeToggle = toolbar.FindControl<ToggleButton>("TreeViewToggle")!;

            vm.SetViewMode(ViewMode.Column);
            Dispatcher.UIThread.RunJobs();
            Assert.True(columnToggle.IsChecked);
            Assert.True(fileList.IsColumnViewVisible);
            Assert.False(fileList.IsGalleryVisible);
            Assert.False(fileList.FindControl<Border>("ListHeaderPanel")!.IsVisible);

            vm.SetViewMode(ViewMode.Gallery);
            Dispatcher.UIThread.RunJobs();
            Assert.True(galleryToggle.IsChecked);
            Assert.True(fileList.IsGalleryVisible);
            Assert.False(fileList.IsColumnViewVisible);

            vm.SetViewMode(ViewMode.Tree);
            Dispatcher.UIThread.RunJobs();
            Assert.True(treeToggle.IsChecked);
            Assert.False(fileList.IsColumnViewVisible);
            Assert.False(fileList.IsGalleryVisible);
            Assert.True(fileList.FindControl<Border>("ListHeaderPanel")!.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task RightClickOnColumnRowKeepsSelectionAndOpensFileMenu()
    {
        var root = Path.Combine(Path.GetTempPath(), "FKFinderColumnRightClick_" + Guid.NewGuid().ToString("N"));
        var files = new FakeFileService(root);
        files.Seed(new FileSystemEntry { Name = "Sub", FullPath = Path.Combine(root, "Sub"), IsDirectory = true });
        files.Seed(new FileSystemEntry { Name = "report.txt", FullPath = Path.Combine(root, "report.txt"), IsDirectory = false, Extension = ".txt" });

        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();

        var fileList = new FileListView { DataContext = vm };
        var window = new Window { Width = 960, Height = 640, Content = fileList };
        window.Show();
        try
        {
            vm.SetViewMode(ViewMode.Column);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            var list = fileList.ColumnsView!.GetColumnList(0)!;
            var entry = vm.MillerColumns[0].Entries.Single(e => e.Name == "report.txt");
            var rowIndex = list.Rows.ToList().FindIndex(r => r.FullPath == entry.FullPath);
            Assert.True(rowIndex >= 0);

            var rowPoint = new Avalonia.Point(40, rowIndex * Controls.FastColumnList.RowHeight + Controls.FastColumnList.RowHeight / 2.0);
            var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), Avalonia.Input.PointerType.Mouse, true);
            var pressed = new Avalonia.Input.PointerPressedEventArgs(
                list, pointer, window, rowPoint, 0,
                new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.RightMouseButton, Avalonia.Input.PointerUpdateKind.RightButtonPressed),
                Avalonia.Input.KeyModifiers.None);
            list.RaiseEvent(pressed);

            Assert.Equal("report.txt", Assert.Single(vm.SelectedEntries).Name);

            var released = new Avalonia.Input.PointerReleasedEventArgs(
                list, pointer, window, rowPoint, 0,
                new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PointerUpdateKind.RightButtonReleased),
                Avalonia.Input.KeyModifiers.None,
                Avalonia.Input.MouseButton.Right);
            list.RaiseEvent(released);
            Dispatcher.UIThread.RunJobs();

            var actionLabels = vm.ContextMenuActions.Select(a => a.Label).ToArray();
            Assert.Contains(actionLabels, title => title.Contains("重命名", StringComparison.Ordinal) || title.Contains("Rename", StringComparison.Ordinal));
            Assert.Contains(actionLabels, title => title.Contains("拷贝", StringComparison.Ordinal) || title.Contains("复制", StringComparison.Ordinal) || title.Contains("Copy", StringComparison.Ordinal));
            Assert.Contains(actionLabels, title => title.Contains("删除", StringComparison.Ordinal) || title.Contains("Delete", StringComparison.Ordinal));

            // Right-clicking blank space below rows clears selection and builds background menu.
            var blankPoint = new Avalonia.Point(40, Math.Max(list.Bounds.Height - 8, (list.Rows.Count + 2) * Controls.FastColumnList.RowHeight));
            var blankPressed = new Avalonia.Input.PointerPressedEventArgs(
                list, pointer, window, blankPoint, 0,
                new Avalonia.Input.PointerPointProperties(Avalonia.Input.RawInputModifiers.RightMouseButton, Avalonia.Input.PointerUpdateKind.RightButtonPressed),
                Avalonia.Input.KeyModifiers.None);
            list.RaiseEvent(blankPressed);
            Assert.Empty(vm.SelectedEntries);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task StackedColumnsUseOverlapWithoutDividersAndReserveTrailingClearance()
    {
        const string root = "/tmp/FKFinderStackedColumns";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "Alpha", folder: true));
        files.Seed(TreeEntry(root + "/Alpha", "Beta", folder: true));
        files.Seed(TreeEntry(root + "/Alpha", "notes.md"));
        files.Seed(TreeEntry(root + "/Alpha/Beta", "leaf.txt"));

        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();

        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 1000, Height = 640, Content = view };
        window.Show();
        try
        {
            vm.SetViewMode(ViewMode.Column);
            Dispatcher.UIThread.RunJobs();
            var columns = view.ColumnsView!;

            var alpha = vm.MillerColumns[0].Entries.Single(e => e.Name == "Alpha");
            await vm.OpenColumnForFolderAsync(0, alpha);
            Dispatcher.UIThread.RunJobs();

            var col0 = columns.GetColumnSlot(0)!;
            var col1 = columns.GetColumnSlot(1)!;
            Assert.Equal(new Avalonia.Thickness(0), col0.Root.BorderThickness);
            Assert.Equal(new Avalonia.Thickness(0), col1.Root.BorderThickness);
            Assert.Equal(0, col0.Root.ZIndex);
            Assert.Equal(1, col1.Root.ZIndex);
            Assert.False(col0.ShadowLayer.IsVisible);
            Assert.True(col1.ShadowLayer.IsVisible);
            Assert.False(col0.StackGlass.IsVisible);
            Assert.True(col1.StackGlass.IsVisible);
            Assert.Equal(col0.Root.Width - MillerColumnsView.StackOverlap, col1.TargetX);
            Assert.True(col1.Translate.X >= col1.TargetX);
            Assert.True(columns.IsStackAnimating);
            Assert.Equal(MillerColumnsView.StackOverlap, col0.List.TrailingOverlap);
            Assert.Equal(0, col1.List.TrailingOverlap);
            Assert.True(col0.VerticalScroll.Classes.Contains("has-trailing-overlap"));
            Assert.False(col1.VerticalScroll.Classes.Contains("has-trailing-overlap"));
            Assert.False(col0.ResizeHandle.IsVisible);
            Assert.True(col1.LeftResizeHandle.IsVisible);
            Assert.True(col1.ResizeHandle.IsVisible);

            // Selecting a leaf file shows inline detail stacked above the last column.
            var notes = vm.MillerColumns[1].Entries.Single(e => e.Name == "notes.md");
            vm.SelectSingleColumnEntry(1, notes);
            Dispatcher.UIThread.RunJobs();
            Assert.True(columns.IsInlineDetailVisible);
            Assert.Equal(MillerColumnsView.StackOverlap, col1.List.TrailingOverlap);
            Assert.False(col1.ResizeHandle.IsVisible);
            Assert.False(columns.InlineInfoPanel!.FindControl<Border>("InfoPanelShadow")!.IsVisible);
            Assert.Equal(new Avalonia.CornerRadius(0), columns.InlineInfoPanel.FindControl<Border>("InfoPanelRoot")!.CornerRadius);
        }
        finally
        {
            window.Close();
        }
    }

    [Fact]
    public void ComputeStackedLayoutProgressivelyFoldsEarlierColumnsWithoutOverflow()
    {
        // 3 columns fit comfortably inside 900px without folding.
        var (x3, _) = MillerColumnsView.ComputeStackedLayout([240, 240, 240], detailVisible: false, viewportWidth: 900);
        Assert.Equal([0d, 232d, 464d], x3);

        // 5 columns exceed 900px -> earlier columns fold progressively more, rightmost stays full 240px.
        var (x5, _) = MillerColumnsView.ComputeStackedLayout([240, 240, 240, 240, 240], detailVisible: false, viewportWidth: 900);
        Assert.Equal(5, x5.Length);
        Assert.Equal(900d, x5[4] + 240d, precision: 2);
        var v0 = x5[1] - x5[0];
        var v1 = x5[2] - x5[1];
        var v2 = x5[3] - x5[2];
        var v3 = x5[4] - x5[3];
        Assert.True(v0 < v1 && v1 < v2 && v2 < v3, $"Expected progressive folding, got {v0:F1}, {v1:F1}, {v2:F1}, {v3:F1}");
        Assert.True(v0 >= MillerColumnsView.MinFoldedSpineWidth - 0.1);

        // 3 columns + inline detail fit inside 900px with full 320px detail preview.
        var (xd, detailW) = MillerColumnsView.ComputeStackedLayout([240, 240, 240], detailVisible: true, viewportWidth: 900);
        Assert.Equal(4, xd.Length);
        Assert.Equal(MillerColumnsView.MinDetailPaneWidth, detailW, precision: 2);
        Assert.Equal(900d, xd[3] + detailW, precision: 2);
        Assert.True((xd[1] - xd[0]) < (xd[2] - xd[1]));
    }

    [AvaloniaFact]
    public async Task RollBackToColumnTrimsDeeperColumnsAndKeepsAncestorSelected()
    {
        const string root = "/tmp/FKFinderColumnRollback";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "One", folder: true));
        files.Seed(TreeEntry(root + "/One", "Two", folder: true));
        files.Seed(TreeEntry(root + "/One/Two", "Three", folder: true));
        files.Seed(TreeEntry(root + "/One/Two/Three", "file.txt"));

        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();
        vm.SetViewMode(ViewMode.Column);

        var one = vm.MillerColumns[0].Entries.Single(e => e.Name == "One");
        await vm.OpenColumnForFolderAsync(0, one);
        var two = vm.MillerColumns[1].Entries.Single(e => e.Name == "Two");
        await vm.OpenColumnForFolderAsync(1, two);
        var three = vm.MillerColumns[2].Entries.Single(e => e.Name == "Three");
        await vm.OpenColumnForFolderAsync(2, three);
        Assert.Equal(4, vm.MillerColumns.Count);

        vm.RollBackToColumn(1);
        Assert.Equal(2, vm.MillerColumns.Count);
        Assert.Equal(1, vm.ActiveColumnIndex);
        Assert.Equal("Two", Assert.Single(vm.SelectedEntries).Name);
        Assert.Null(vm.MillerColumns[1].ExpandedChildPath);
    }

    [Fact]
    public void ComputeStackedLayoutShiftsDeeperColumnsRightWhenFocusingEarlierColumn()
    {
        // Focusing column 1 out of 5 in 900px keeps column 0 and column 1 fully visible,
        // shifts columns 2..4 rightward, and folds right-side columns right-heavy without losing a clickable spine.
        var (x, _) = MillerColumnsView.ComputeStackedLayout(
            [240, 240, 240, 240, 240],
            detailVisible: false,
            viewportWidth: 900,
            activePaneIndex: 1);
        Assert.Equal(5, x.Length);
        Assert.Equal(0d, x[0], precision: 2);
        Assert.Equal(232d, x[1], precision: 2);
        Assert.Equal(464d, x[2], precision: 2);
        var v2 = x[3] - x[2];
        var v3 = x[4] - x[3];
        var v4 = 900d - x[4];
        Assert.True(v2 > v3 && v3 >= v4, $"Expected right-heavy folding, got {v2:F1}, {v3:F1}, {v4:F1}");
        Assert.True(v4 >= MillerColumnsView.MinFoldedSpineWidth - 0.1, $"Rightmost spine too narrow: {v4:F1}");

        // Focusing column 3 out of 5 in 900px folds left gently and still reserves a clickable spine on column 4.
        var (xLate, _) = MillerColumnsView.ComputeStackedLayout(
            [240, 240, 240, 240, 240],
            detailVisible: false,
            viewportWidth: 900,
            activePaneIndex: 3);
        Assert.Equal(232d, xLate[4] - xLate[3], precision: 2);
        Assert.True(900d - xLate[4] >= MillerColumnsView.MinFoldedSpineWidth - 0.1);
    }

    [AvaloniaFact]
    public async Task FocusAndRevealColumnPreservesDeeperColumnsAndKeepsAncestorSelected()
    {
        const string root = "/tmp/FKFinderColumnReveal";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "One", folder: true));
        files.Seed(TreeEntry(root + "/One", "Two", folder: true));
        files.Seed(TreeEntry(root + "/One/Two", "Three", folder: true));
        files.Seed(TreeEntry(root + "/One/Two/Three", "file.txt"));

        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();
        vm.SetViewMode(ViewMode.Column);

        var one = vm.MillerColumns[0].Entries.Single(e => e.Name == "One");
        await vm.OpenColumnForFolderAsync(0, one);
        var two = vm.MillerColumns[1].Entries.Single(e => e.Name == "Two");
        await vm.OpenColumnForFolderAsync(1, two);
        var three = vm.MillerColumns[2].Entries.Single(e => e.Name == "Three");
        await vm.OpenColumnForFolderAsync(2, three);
        Assert.Equal(4, vm.MillerColumns.Count);

        vm.FocusAndRevealColumn(1);
        Assert.Equal(4, vm.MillerColumns.Count);
        Assert.Equal(1, vm.ActiveColumnIndex);
        Assert.Equal(1, vm.PeekingColumnIndex);
        Assert.Equal("Two", Assert.Single(vm.SelectedEntries).Name);
        Assert.Equal(two.FullPath, vm.MillerColumns[1].ExpandedChildPath);
        Assert.Equal(three.FullPath, vm.MillerColumns[2].ExpandedChildPath);
    }

    [AvaloniaFact]
    public async Task OpeningDeeperFolderShowsNewestColumnInFullEvenWhenActiveColumnIsParent()
    {
        const string root = "/tmp/FKFinderColumnFullRight";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "L1", folder: true));
        files.Seed(TreeEntry(root + "/L1", "L2", folder: true));
        files.Seed(TreeEntry(root + "/L1/L2", "L3", folder: true));
        files.Seed(TreeEntry(root + "/L1/L2/L3", "L4", folder: true));
        files.Seed(TreeEntry(root + "/L1/L2/L3/L4", "leaf.txt"));

        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();

        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 840, Height = 640, Content = view };
        window.Show();
        try
        {
            vm.SetViewMode(ViewMode.Column);
            Dispatcher.UIThread.RunJobs();
            var columns = view.ColumnsView!;

            var l1 = vm.MillerColumns[0].Entries.Single(e => e.Name == "L1");
            vm.SelectSingleColumnEntry(0, l1);
            await Task.Delay(30);
            Dispatcher.UIThread.RunJobs();
            var l2 = vm.MillerColumns[1].Entries.Single(e => e.Name == "L2");
            vm.SelectSingleColumnEntry(1, l2);
            await Task.Delay(30);
            Dispatcher.UIThread.RunJobs();
            var l3 = vm.MillerColumns[2].Entries.Single(e => e.Name == "L3");
            vm.SelectSingleColumnEntry(2, l3);
            await Task.Delay(30);
            Dispatcher.UIThread.RunJobs();
            var l4 = vm.MillerColumns[3].Entries.Single(e => e.Name == "L4");
            vm.SelectSingleColumnEntry(3, l4);
            await Task.Delay(30);
            Dispatcher.UIThread.RunJobs();

            // ActiveColumnIndex remains on parent column 3, yet newly opened column 4 MUST be shown in full width
            // at the right edge while columns 0..3 fold progressively leftward.
            Assert.Equal(5, columns.ColumnCount);
            Assert.Equal(3, vm.ActiveColumnIndex);
            Assert.Equal(-1, vm.PeekingColumnIndex);
            var last = columns.GetColumnSlot(4)!;
            var viewportW = columns.Bounds.Width;
            Assert.Equal(viewportW, last.TargetX + last.Root.Width, precision: 1);
            Assert.True(columns.GetColumnSlot(0)!.FoldClickOverlay.IsVisible);
            Assert.False(last.FoldClickOverlay.IsVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task NoOpDetailSyncAndViewportResizeDoNotLeakExitingColumns()
    {
        const string root = "/tmp/FKFinderColumnNoGhost";
        var files = new FakeFileService(root);
        files.Seed(TreeEntry(root, "A", folder: true));
        files.Seed(TreeEntry(root + "/A", "B", folder: true));
        files.Seed(TreeEntry(root + "/A/B", "C", folder: true));
        files.Seed(TreeEntry(root + "/A/B/C", "leaf.txt"));

        using var theme = new FastListTestTheme();
        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();

        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 960, Height = 640, Content = view };
        window.Show();
        try
        {
            vm.SetViewMode(ViewMode.Column);
            Dispatcher.UIThread.RunJobs();
            var columns = view.ColumnsView!;

            var a = vm.MillerColumns[0].Entries.Single(e => e.Name == "A");
            await vm.OpenColumnForFolderAsync(0, a);
            var b = vm.MillerColumns[1].Entries.Single(e => e.Name == "B");
            await vm.OpenColumnForFolderAsync(1, b);
            var c = vm.MillerColumns[2].Entries.Single(e => e.Name == "C");
            await vm.OpenColumnForFolderAsync(2, c);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(4, columns.ColumnCount);

            // Shrink rapidly back to 1 column while triggering repeated no-op detail syncs and viewport changes.
            vm.RollBackToColumn(0);
            columns.SyncInlineDetail(vm, visible: false);
            window.Width = 760;
            Dispatcher.UIThread.RunJobs();

            // Wait briefly for exit animation / cleanup or verify exiting slots remain actively animating and never orphan.
            Assert.Equal(1, columns.ColumnCount);
            Assert.True(columns.ExitingColumnCount == 0 || columns.IsStackAnimating,
                $"Exiting columns leaked without an active animation loop: exiting={columns.ExitingColumnCount}, animating={columns.IsStackAnimating}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task SwitchingTabsToColumnViewSnapsWithoutAnimationAndReusesSlots()
    {
        const string rootA = "/tmp/FKFinderTabSwitchColA";
        const string rootB = "/tmp/FKFinderTabSwitchColB";
        const string rootList = "/tmp/FKFinderTabSwitchList";
        var filesA = new FakeFileService(rootA);
        filesA.Seed(TreeEntry(rootA, "SubA", folder: true));
        filesA.Seed(TreeEntry(rootA + "/SubA", "DeepA", folder: true));
        filesA.Seed(TreeEntry(rootA + "/SubA", "readme.md"));
        filesA.Seed(TreeEntry(rootA + "/SubA/DeepA", "item.txt"));

        var filesB = new FakeFileService(rootB);
        filesB.Seed(TreeEntry(rootB, "SubB", folder: true));
        filesB.Seed(TreeEntry(rootB + "/SubB", "notes.txt"));

        var filesList = new FakeFileService(rootList);
        filesList.Seed(TreeEntry(rootList, "doc.txt"));

        using var theme = new FastListTestTheme();
        using var vmA = CreateViewModel(filesA);
        using var vmB = CreateViewModel(filesB);
        using var vmList = CreateViewModel(filesList);
        await vmA.RefreshAsync();
        await vmB.RefreshAsync();
        await vmList.RefreshAsync();

        vmA.SetViewMode(ViewMode.Column);
        var subA = vmA.MillerColumns[0].Entries.Single(e => e.Name == "SubA");
        await vmA.OpenColumnForFolderAsync(0, subA);
        var readme = vmA.MillerColumns[1].Entries.Single(e => e.Name == "readme.md");
        vmA.SelectSingleColumnEntry(1, readme);

        vmB.SetViewMode(ViewMode.Column);
        var subB = vmB.MillerColumns[0].Entries.Single(e => e.Name == "SubB");
        await vmB.OpenColumnForFolderAsync(0, subB);

        vmList.IsInfoPanelVisible = true;

        var tabA = new ExplorerTabViewModel(vmA) { IsActive = true };
        var tabB = new ExplorerTabViewModel(vmB) { IsActive = true };
        var tabList = new ExplorerTabViewModel(vmList) { IsActive = true };
        var workspace = new ExplorerWorkspaceView { DataContext = tabA };
        var window = new Window { Width = 1100, Height = 680, Content = workspace };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var columnsView = workspace.FileListView.ColumnsView!;
            var initialSlot0 = columnsView.GetColumnSlot(0)!;
            var initialSlot1 = columnsView.GetColumnSlot(1)!;
            Assert.Equal(2, columnsView.ColumnCount);
            Assert.True(columnsView.IsInlineDetailVisible);
            Assert.False(columnsView.IsStackAnimating);
            Assert.Equal(initialSlot1.TargetX, initialSlot1.Translate.X, precision: 2);

            // Switch Column A (with inline detail) -> Column B (no inline detail): must snap & reuse slots.
            workspace.DataContext = tabB;
            Assert.False(columnsView.IsStackAnimating);
            Assert.False(columnsView.IsInlineDetailVisible);
            Assert.Null(columnsView.InlineInfoPanel?.DataContext);
            Assert.Same(columnsView, workspace.FileListView.ColumnsView);
            Assert.Same(initialSlot0, columnsView.GetColumnSlot(0));
            Assert.Same(initialSlot1, columnsView.GetColumnSlot(1));
            Dispatcher.UIThread.RunJobs();
            Assert.False(columnsView.IsStackAnimating);

            // Switch Column B -> List (InfoDrawer open) -> Column A (inline detail): must snap drawer and columns.
            workspace.DataContext = tabList;
            Dispatcher.UIThread.RunJobs();
            var drawer = workspace.FindControl<SplitView>("InfoDrawer")!;
            Assert.True(drawer.IsPaneOpen);

            workspace.DataContext = tabA;
            Assert.False(drawer.IsPaneOpen);
            Assert.Contains("tab-switching", drawer.Classes);
            Assert.False(columnsView.IsStackAnimating);
            Assert.True(columnsView.IsInlineDetailVisible);
            Assert.Same(columnsView, workspace.FileListView.ColumnsView);
            Assert.Same(initialSlot0, columnsView.GetColumnSlot(0));
            Assert.Same(initialSlot1, columnsView.GetColumnSlot(1));

            window.UpdateLayout();
            Assert.False(columnsView.IsStackAnimating);
            Assert.Equal(initialSlot1.TargetX, initialSlot1.Translate.X, precision: 2);

            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("tab-switching", drawer.Classes);

            // After tab switch settles, normal folder expansion must still animate smoothly.
            var deepA = vmA.MillerColumns[1].Entries.Single(e => e.Name == "DeepA");
            await vmA.OpenColumnForFolderAsync(1, deepA);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(3, columnsView.ColumnCount);
            Assert.True(columnsView.IsStackAnimating);
        }
        finally
        {
            window.Close();
            workspace.Dispose();
            tabA.Dispose();
            tabB.Dispose();
            tabList.Dispose();
        }
    }
}
