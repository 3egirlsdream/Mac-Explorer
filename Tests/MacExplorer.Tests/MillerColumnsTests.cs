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
}
