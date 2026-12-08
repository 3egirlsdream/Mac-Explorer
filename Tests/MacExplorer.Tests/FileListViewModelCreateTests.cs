using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Indexing;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "FileList")]
public sealed class FileListViewModelCreateTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData(ViewMode.List, GroupField.None, false)]
    [InlineData(ViewMode.Grid, GroupField.Type, false)]
    [InlineData(ViewMode.List, GroupField.Type, true)]
    [InlineData(ViewMode.Grid, GroupField.None, true)]
    [Trait("Kind", "UI")]
    public void ScrollBarInteractionScrollsWithoutStartingMarqueeOrChangingSelection(
        ViewMode viewMode, GroupField groupField, bool clickTrack)
    {
        var application = Assert.IsAssignableFrom<Application>(Application.Current);
        var fluentTheme = new FluentTheme();
        application.Styles.Insert(0, fluentTheme);
        using var viewModel = CreateViewModel(new FakeFileService("/tmp/FKFinderTests"),
            sortFilter: new SortFilterViewModel { ViewMode = viewMode, GroupField = groupField });
        Window? window = null;

        try
        {
            for (var index = 0; index < 120; index++)
                viewModel.Entries.Add(new FileSystemEntry
                {
                    FullPath = $"/tmp/FKFinderTests/scroll-{index}.txt",
                    Name = $"scroll-{index}.txt",
                    Extension = ".txt",
                    IconKey = "file-text"
                });
            if (groupField != GroupField.None)
                viewModel.Groups.Add(new FileGroup { Name = "Text", Entries = viewModel.Entries.ToList() });

            var view = new FileListView { DataContext = viewModel };
            view.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
            window = new Window { Width = 760, Height = 520, Content = view };
            window.Show();
            viewModel.SelectEntry(viewModel.Entries[0], false, false);
            viewModel.SelectEntry(viewModel.Entries[1], true, false);
            Dispatcher.UIThread.RunJobs();

            var selected = viewModel.SelectedEntries.ToArray();
            var host = view.FindControl<ScrollViewer>("FastListHost")!;
            var scrollBar = host.GetVisualDescendants().OfType<ScrollBar>()
                .Single(bar => bar.IsEffectivelyVisible && bar.Orientation == Orientation.Vertical);
            var scrollViewer = scrollBar.FindAncestorOfType<ScrollViewer>()!;
            var track = scrollBar.GetVisualDescendants().OfType<Track>().Single();
            var thumb = track.Thumb!;
            var start = clickTrack
                ? track.TranslatePoint(new Point(track.Bounds.Width / 2, track.Bounds.Height - 8), window)!.Value
                : thumb.TranslatePoint(new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2), window)!.Value;
            var end = clickTrack ? start : start + new Vector(-2, 100);
            var initialOffset = scrollViewer.Offset.Y;

            window.MouseDown(start, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Dispatcher.UIThread.RunJobs();

            Assert.False(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
            Assert.Equal(selected, viewModel.SelectedEntries);

            window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();
            Assert.False(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
            Assert.Equal(selected, viewModel.SelectedEntries);
            Assert.True(scrollViewer.Offset.Y > initialOffset, "The scroll bar must move the file viewport.");
        }
        finally
        {
            window?.Close();
            application.Styles.Remove(fluentTheme);
        }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void EmptyAreaDragCreatesMarqueeAndSelectsMultipleRows()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.List };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        for (var index = 0; index < 6; index++)
        {
            viewModel.Entries.Add(new FileSystemEntry
            {
                FullPath = $"/tmp/FKFinderTests/file-{index}.txt",
                Name = $"file-{index}.txt",
                Extension = ".txt",
                IconKey = "file-text"
            });
        }

        var view = new FileListView { DataContext = viewModel };
        var window = new Window { Width = 760, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.MouseDown(new Point(720, 480), MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(new Point(20, 55), RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.True(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
        var realized = view.GetVisualDescendants().OfType<Control>()
            .Where(control => control.Classes.Contains("entry-content"))
            .Select(control => $"{control.DataContext?.GetType().Name}:{control.Bounds}")
            .ToArray();
        Assert.True(viewModel.SelectedEntries.Count > 1,
            $"Selected {viewModel.SelectedEntries.Count}; realized: {string.Join(" | ", realized)}");

        window.MouseUp(new Point(20, 55), MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        Assert.False(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
        Assert.True(viewModel.SelectedEntries.Count > 1);
        window.Close();
    }

    [AvaloniaTheory(Explicit = true)]
    [InlineData(ViewMode.List, false)]
    [InlineData(ViewMode.List, true)]
    [InlineData(ViewMode.Tree, false)]
    [Trait("Kind", "UI")]
    public void DragBeginningInBlankPartOfListRowStartsFileDrag(ViewMode mode, bool folder)
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var viewModel = CreateViewModel(fileService,
            sortFilter: new SortFilterViewModel { ViewMode = mode });
        var entry = new FileSystemEntry
        {
            FullPath = folder ? "/tmp/FKFinderTests/folder" : "/tmp/FKFinderTests/file.txt",
            Name = folder ? "folder" : "file.txt",
            IsDirectory = folder
        };
        viewModel.Entries.Add(entry);

        var view = new FileListView { DataContext = viewModel };
        var fastList = view.FindControl<FastFileList>("FastList")!;
        var window = new Window { Width = 900, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var rowOrigin = fastList.TranslatePoint(default, window)!.Value;
        var rowMidY = rowOrigin.Y + fastList.RowBounds(0).Center.Y;
        var start = new Point(rowOrigin.X + fastList.ListRowRight - 4, rowMidY);
        var end = new Point(start.X - 30, rowMidY + 20);

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        var press = Assert.IsType<PointerPressedEventArgs>(DragField("_dragPointerEvent").GetValue(view));
        Assert.Same(fastList, press.Pointer.Captured);
        Assert.Same(entry, Assert.Single(viewModel.SelectedEntries));
        var pending = new TaskCompletionSource<IReadOnlyList<IStorageItem>>();
        DragField("_dragStorageItemsTask").SetValue(view, pending.Task);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.False(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
        Assert.Same(press, DragField("_dragPointerEvent").GetValue(view));
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        pending.TrySetResult([]);
        window.Close();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void ClickingBlankPartOfListRowsSelectsFilesAndFolders()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.List };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        viewModel.Entries.Add(new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/blank-row-file.txt",
            Name = "blank-row-file.txt",
            Extension = ".txt",
            IconKey = "file-text"
        });
        viewModel.Entries.Add(new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/blank-row-folder",
            Name = "blank-row-folder",
            IsDirectory = true,
            IconKey = "folder"
        });

        var view = new FileListView { DataContext = viewModel };
        var fastList = view.FindControl<FastFileList>("FastList")!;
        var window = new Window { Width = 900, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        for (var index = 0; index < viewModel.Entries.Count; index++)
        {
            var local = new Point(fastList.ListRowRight - 4, fastList.RowBounds(index).Center.Y);
            Assert.Null(fastList.EntryAt(local, contentOnly: true));
            var point = fastList.TranslatePoint(local, window)!.Value;

            window.MouseDown(point, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            Dispatcher.UIThread.RunJobs();

            Assert.Single(viewModel.SelectedEntries);
            Assert.Same(viewModel.Entries[index], viewModel.SelectedEntries[0]);
        }

        window.Close();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task DoubleClickingBlankPartOfListRowOpensTheDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fkfinder-row-double-click-{Guid.NewGuid():N}");
        var child = Path.Combine(root, "child");
        Directory.CreateDirectory(child);
        try
        {
            var fileService = new FakeFileService(root);
            using var viewModel = CreateViewModel(fileService);
            var entry = new FileSystemEntry
            {
                FullPath = child,
                Name = "child",
                IsDirectory = true,
                IconKey = "folder"
            };
            viewModel.Entries.Add(entry);

            var view = new FileListView { DataContext = viewModel };
            var fastList = view.FindControl<FastFileList>("FastList")!;
        var window = new Window { Width = 900, Height = 520, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var blankPoint = fastList.TranslatePoint(new Point(fastList.ListRowRight - 4, 14), window)!.Value;
            window.MouseDown(blankPoint, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            window.MouseUp(blankPoint, MouseButton.Left, RawInputModifiers.None);
            window.MouseDown(blankPoint, MouseButton.Left, RawInputModifiers.LeftMouseButton);
            window.MouseUp(blankPoint, MouseButton.Left, RawInputModifiers.None);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (!string.Equals(viewModel.CurrentPath, child, StringComparison.Ordinal)
                   && DateTime.UtcNow < deadline)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }

            Assert.Equal(child, viewModel.CurrentPath);
            window.Close();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void RightHandWhitespaceDoesNotStartFileDrag()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.List };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        viewModel.Entries.Add(new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/list-whitespace.txt",
            Name = "list-whitespace.txt",
            Extension = ".txt",
            IconKey = "file-text"
        });

        var view = new FileListView { DataContext = viewModel };
        var fastList = view.FindControl<FastFileList>("FastList")!;
        var window = new Window { Width = 1100, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var rowBounds = fastList.RowBounds(0).Translate((Vector)fastList.TranslatePoint(default, window)!.Value);
        var x = rowBounds.Right + 4;
        var firstY = rowBounds.Top + 1;
        var lastY = rowBounds.Bottom + 1;

        Assert.Null(fastList.EntryAt(new Point(fastList.ListRowRight + 4, fastList.RowBounds(0).Center.Y)));
        window.MouseDown(new Point(x, firstY), MouseButton.Left, RawInputModifiers.LeftMouseButton);
        Assert.NotNull(DragField("_marqueeStart").GetValue(view));
        var end = new Point(rowBounds.Right - 20, lastY);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.Null(DragField("_dragPointerEvent").GetValue(view));
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        window.Close();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void RightClickingSelectedRowWhitespaceKeepsTheMultiSelection()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.List };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        for (var index = 0; index < 4; index++)
        {
            viewModel.Entries.Add(new FileSystemEntry
            {
                FullPath = $"/tmp/FKFinderTests/context-{index}.txt",
                Name = $"context-{index}.txt",
                Extension = ".txt",
                IconKey = "file-text"
            });
        }

        var view = new FileListView { DataContext = viewModel };
        var fastList = view.FindControl<FastFileList>("FastList")!;
        var window = new Window { Width = 900, Height = 360, Content = view };
        // The headless platform needs the themed window's overlay layer to host the context menu.
        window.Styles.Add(new FluentTheme());
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var origin = fastList.TranslatePoint(default, window)!.Value;
        var blankX = origin.X + fastList.ListRowRight - 4;
        foreach (var entry in viewModel.Entries)
            viewModel.SelectEntry(entry, true);
        Dispatcher.UIThread.RunJobs();

        var selectedBeforeContextMenu = viewModel.SelectedEntries
            .Select(entry => entry.FullPath)
            .ToArray();
        Assert.Equal(4, selectedBeforeContextMenu.Length);

        var targetPoint = new Point(blankX, origin.Y + fastList.RowBounds(1).Center.Y);
        window.MouseDown(targetPoint, MouseButton.Right, RawInputModifiers.RightMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(selectedBeforeContextMenu, viewModel.SelectedEntries.Select(entry => entry.FullPath));

        window.MouseUp(targetPoint, MouseButton.Right, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        var menu = Assert.Single(window.GetVisualDescendants().OfType<ContextMenu>());
        Assert.True(menu.IsOpen);
        Assert.Equal(selectedBeforeContextMenu, viewModel.SelectedEntries.Select(entry => entry.FullPath));
        menu.Close();
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void EmptyAreaDragCreatesMarqueeAndSelectsMultipleGridItems()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.Grid };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        for (var index = 0; index < 12; index++)
        {
            viewModel.Entries.Add(new FileSystemEntry
            {
                FullPath = $"/tmp/FKFinderTests/grid-{index}.txt",
                Name = $"grid-{index}.txt",
                Extension = ".txt",
                IconKey = "file-text"
            });
        }

        var view = new FileListView { DataContext = viewModel };
        var window = new Window { Width = 760, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        window.MouseDown(new Point(730, 490), MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(new Point(10, 10), RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.True(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
        Assert.True(viewModel.SelectedEntries.Count > 1);
        window.MouseUp(new Point(10, 10), MouseButton.Left, RawInputModifiers.None);
        window.Close();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void SwitchingFromListToGridUsesOnlyGridHitRegions()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.List };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        for (var index = 0; index < 12; index++)
        {
            viewModel.Entries.Add(new FileSystemEntry
            {
                FullPath = $"/tmp/FKFinderTests/switch-{index}.txt",
                Name = $"switch-{index}.txt",
                Extension = ".txt",
                IconKey = "file-text"
            });
        }

        var view = new FileListView { DataContext = viewModel };
        var window = new Window { Width = 760, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var list = view.FindControl<FastFileList>("FastList")!;
        Assert.False(list.IsGrid);
        sortFilter.ViewMode = ViewMode.Grid;
        Dispatcher.UIThread.RunJobs();
        Assert.True(list.IsGrid);

        var fileScroll = view.FindControl<Grid>("FileScroll")!;
        var areaOrigin = fileScroll.TranslatePoint(default, window)!.Value;
        var start = new Point(areaOrigin.X + 225, areaOrigin.Y + 1);
        var end = new Point(areaOrigin.X + 455, areaOrigin.Y + 80);
        window.MouseDown(start, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(
            [viewModel.Entries[2].FullPath, viewModel.Entries[3].FullPath],
            viewModel.SelectedEntries.Select(entry => entry.FullPath));

        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        window.Close();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void DragBeginningInGridCellGapStartsMarqueeInsteadOfItemClick()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.Grid };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        for (var index = 0; index < 12; index++)
        {
            viewModel.Entries.Add(new FileSystemEntry
            {
                FullPath = $"/tmp/FKFinderTests/gap-{index}.txt",
                Name = $"gap-{index}.txt",
                Extension = ".txt",
                IconKey = "file-text"
            });
        }

        var view = new FileListView { DataContext = viewModel };
        var window = new Window { Width = 760, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        // Each card is 100 points wide inside a 120-point cell. x=115 is
        // the genuine canvas gap between the first and second cards.
        window.MouseDown(new Point(115, 50), MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(new Point(430, 230), RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.True(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
        Assert.True(viewModel.SelectedEntries.Count > 1);
        window.MouseUp(new Point(430, 230), MouseButton.Left, RawInputModifiers.None);
        window.Close();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public void GridMarqueeAroundOneIconSelectsOnlyThatEntry()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var sortFilter = new SortFilterViewModel { ViewMode = ViewMode.Grid };
        using var viewModel = CreateViewModel(fileService, sortFilter: sortFilter);
        viewModel.Entries.Add(new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/grid-precise.txt",
            Name = "grid-precise.txt",
            Extension = ".txt",
            IconKey = "file-text"
        });

        var view = new FileListView { DataContext = viewModel };
        var fastList = view.FindControl<FastFileList>("FastList")!;
        var window = new Window { Width = 760, Height = 520, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        var targetEntry = viewModel.Entries[0];
        var icon = fastList.GridIconTargetBounds(0);
        var origin = fastList.TranslatePoint(icon.TopLeft, window)!.Value;
        var start = new Point(origin.X - 3, origin.Y - 3);
        var end = new Point(origin.X + icon.Width + 3, origin.Y + icon.Height + 3);

        window.MouseDown(start, MouseButton.Left, RawInputModifiers.LeftMouseButton);
        window.MouseMove(end, RawInputModifiers.LeftMouseButton);
        Dispatcher.UIThread.RunJobs();

        Assert.True(view.FindControl<Border>("SelectionMarquee")!.IsVisible);
        Assert.Equal([targetEntry.FullPath], viewModel.SelectedEntries.Select(entry => entry.FullPath));
        window.MouseUp(end, MouseButton.Left, RawInputModifiers.None);
        window.Close();
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task CreateNewFileAsync_ReloadsDirectoryThenSelectsCreatedEntryAndRequestsRename()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var viewModel = CreateViewModel(fileService);
        var renamedEntries = new List<FileSystemEntry>();
        viewModel.RenameRequested += renamedEntries.Add;
        viewModel.Entries.Add(new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/Existing.txt",
            Name = "Existing.txt",
            Extension = ".txt",
            IsDirectory = false,
            IconKey = "file-text"
        });

        await viewModel.CreateNewFileAsync(".txt");

        var created = Assert.Single(viewModel.Entries, e => e.Name == "未命名.txt");
        Assert.Same(created, Assert.Single(viewModel.SelectedEntries));
        Assert.Same(created, Assert.Single(renamedEntries));
        Assert.Equal(1, fileService.EnumerateDirectoryCallCount);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task PasteAsync_SavesClipboardImageIntoCurrentFolderAndSelectsIt()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var viewModel = CreateViewModel(fileService,
            clipboardService: new ImageClipboardService(new ClipboardImageData([1, 2, 3], ".png")));

        await viewModel.PasteAsync();

        var written = Assert.Single(fileService.CreatedFiles);
        Assert.Equal([1, 2, 3], written.Content);
        Assert.Matches(@"^图片 \d{4}-\d{2}-\d{2} \d{2}\.\d{2}\.\d{2}\.png$", Path.GetFileName(written.Path));
        Assert.Equal(Path.GetFileName(written.Path), Assert.Single(viewModel.Entries).Name);
        Assert.Same(Assert.Single(viewModel.Entries), Assert.Single(viewModel.SelectedEntries));
        Assert.Contains("已粘贴图片", viewModel.StatusText);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task PasteAsync_ReportsStatusWhenClipboardImageCannotBeRead()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var viewModel = CreateViewModel(fileService,
            clipboardService: new ImageClipboardService { KindOverride = ClipboardPasteKind.Image });

        await viewModel.PasteAsync();

        Assert.Empty(fileService.CreatedFiles);
        Assert.Equal("无法读取剪贴板中的图片", viewModel.StatusText);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task PasteAsync_DoesNothingOnHomePage()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var navigation = new NavigationViewModel(fileService) { CurrentPath = "", IsHomePage = true };
        var viewModel = CreateViewModel(fileService,
            navigation: navigation,
            clipboardService: new ImageClipboardService(new ClipboardImageData([1, 2, 3], ".png")));

        await viewModel.PasteAsync();

        Assert.Empty(fileService.CreatedFiles);
        Assert.Empty(viewModel.Entries);
        Assert.False(viewModel.HasStatusMessage);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task ConfirmDeleteSelectedAsync_ReloadsDirectoryAfterDelete()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var viewModel = CreateViewModel(fileService);
        var deleted = new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/DeleteMe.txt",
            Name = "DeleteMe.txt",
            Extension = ".txt",
            IsDirectory = false,
            IconKey = "file-text"
        };
        var survivor = new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/KeepMe.txt",
            Name = "KeepMe.txt",
            Extension = ".txt",
            IsDirectory = false,
            IconKey = "file-text"
        };
        fileService.Seed(deleted);
        fileService.Seed(survivor);
        viewModel.Entries.Add(deleted);
        viewModel.Entries.Add(survivor);
        viewModel.SelectedEntries.Add(deleted);

        viewModel.ShowDeleteConfirmDialog();
        await viewModel.ConfirmDeleteSelectedAsync();

        Assert.DoesNotContain(viewModel.Entries, e => e.FullPath == deleted.FullPath);
        Assert.Equal(survivor.FullPath, Assert.Single(viewModel.Entries).FullPath);
        Assert.Empty(viewModel.SelectedEntries);
        Assert.Equal(1, fileService.EnumerateDirectoryCallCount);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task RenameEntryAsync_ReloadsDirectoryAndReselectsRenamedEntry()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var notifier = new FakeDirectoryChangeNotifier();
        var viewModel = CreateViewModel(fileService, notifier);
        var original = new FileSystemEntry
        {
            FullPath = "/tmp/FKFinderTests/Before.txt",
            Name = "Before.txt",
            Extension = ".txt",
            IsDirectory = false,
            IconKey = "file-text"
        };
        fileService.Seed(original);
        viewModel.Entries.Add(original);
        viewModel.SelectedEntries.Add(original);
        var entries = viewModel.Entries;

        var renamed = await viewModel.RenameEntryAsync(original, "After.txt");

        Assert.True(renamed);
        Assert.NotSame(entries, viewModel.Entries);
        var visible = Assert.Single(viewModel.Entries);
        Assert.Equal("After.txt", visible.Name);
        Assert.Equal("/tmp/FKFinderTests/After.txt", visible.FullPath);
        Assert.Same(visible, Assert.Single(viewModel.SelectedEntries));
        Assert.Equal(1, fileService.EnumerateDirectoryCallCount);
        Assert.Same(viewModel, notifier.ExcludedViewModel);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task NewlyCreatedFolderKeepsRenamedBreadcrumbAfterLocalization()
    {
        const string parent = "/tmp/FKFinderTests";
        var fileService = new FakeFileService(parent);
        var renamedPath = Path.Combine(parent, "新名称");
        var displayNames = new StaleRenamedDisplayNames(renamedPath);
        var navigation = new NavigationViewModel(fileService,
            displayNameService: displayNames)
        {
            CurrentPath = parent,
            IsHomePage = false
        };
        using var viewModel = CreateViewModel(fileService, navigation: navigation);
        var localized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var breadcrumbUpdates = 0;
        navigation.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(NavigationViewModel.Breadcrumbs)
                && navigation.CurrentPath == renamedPath
                && ++breadcrumbUpdates == 2)
                localized.TrySetResult();
        };

        await viewModel.CreateNewFolderAsync();
        var created = Assert.Single(viewModel.Entries);
        Assert.True(await viewModel.RenameEntryAsync(created, "新名称"));
        Assert.Equal((created.FullPath, renamedPath), displayNames.RecordedRename);
        await viewModel.NavigateToAsync(renamedPath);
        await localized.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(renamedPath, navigation.Breadcrumbs[^1].FullPath);
        Assert.Equal("新名称", navigation.Breadcrumbs[^1].DisplayName);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task RefreshAsync_ReplacesCollectionWithFreshEntries()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var viewModel = CreateViewModel(fileService);
        for (var i = 0; i < 300; i++)
        {
            var entry = new FileSystemEntry
            {
                FullPath = $"/tmp/FKFinderTests/file-{i:D3}.txt",
                Name = $"file-{i:D3}.txt",
                Extension = ".txt",
                IsDirectory = false,
                IconKey = "file-text"
            };
            fileService.Seed(entry);
            viewModel.Entries.Add(entry);
        }

        var entries = viewModel.Entries;
        var collectionChanges = 0;
        entries.CollectionChanged += (_, _) => collectionChanges++;

        await viewModel.RefreshAsync();

        Assert.NotSame(entries, viewModel.Entries);
        Assert.Equal(300, viewModel.Entries.Count);
        Assert.Equal(0, collectionChanges);
        Assert.Equal(1, fileService.EnumerateDirectoryCallCount);
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task NavigateToAsync_ShowsDestinationAndPlaceholderBeforeListingCompletes()
    {
        var root = Path.Combine(Path.GetTempPath(), $"fkfinder-navigation-{Guid.NewGuid():N}");
        var sourcePath = Path.Combine(root, "source");
        var targetPath = Path.Combine(root, "target");
        Directory.CreateDirectory(sourcePath);
        Directory.CreateDirectory(targetPath);
        try
        {
            var fileService = new FakeFileService(sourcePath);
            var viewModel = CreateViewModel(fileService);
            var oldEntry = new FileSystemEntry
            {
                FullPath = Path.Combine(sourcePath, "old.txt"),
                Name = "old.txt",
                Extension = ".txt"
            };
            var newEntry = new FileSystemEntry
            {
                FullPath = Path.Combine(targetPath, "new.txt"),
                Name = "new.txt",
                Extension = ".txt"
            };
            viewModel.Entries.Add(oldEntry);
            fileService.Seed(newEntry);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fileService.BeforeEnumerate = async (_, token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            };
            var overlayBecameVisible = false;
            viewModel.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(FileListViewModel.IsLoading) && viewModel.IsLoading)
                    overlayBecameVisible = true;
            };

            var navigation = viewModel.NavigateToAsync(targetPath);
            Assert.Equal(targetPath, viewModel.CurrentPath);
            Assert.True(viewModel.IsDirectoryLoading);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(navigation.IsCompleted);
            Assert.True(viewModel.IsLoading);
            release.TrySetResult();
            await navigation.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(overlayBecameVisible);
            Assert.False(viewModel.IsLoading);
            Assert.False(viewModel.IsDirectoryLoading);
            Assert.Equal(targetPath, viewModel.CurrentPath);
            Assert.Equal(newEntry.FullPath, Assert.Single(viewModel.Entries).FullPath);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void CurrentLocationTitleFollowsDirectoryRootAndHomeNavigation()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var navigation = new NavigationViewModel(fileService)
        {
            CurrentPath = "/tmp/FKFinderTests/Documents",
            IsHomePage = false
        };
        navigation.UpdateBreadcrumbs();
        using var viewModel = CreateViewModel(fileService, navigation: navigation);

        Assert.Equal(MacExplorer.Services.Impl.LocalizationText.Get("文稿"), viewModel.CurrentLocationTitle);

        navigation.CurrentPath = "/";
        navigation.UpdateBreadcrumbs();
        Assert.Equal("/", viewModel.CurrentLocationTitle);

        navigation.GoHome();
        Assert.Equal("工作台", viewModel.CurrentLocationTitle);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void CurrentLocationTitleUsesLastSpecialViewBreadcrumbAndNotifiesBindings()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        var navigation = new NavigationViewModel(fileService);
        using var viewModel = CreateViewModel(fileService, navigation: navigation);
        var titleChanged = false;
        viewModel.PropertyChanged += (_, args) =>
            titleChanged |= args.PropertyName == nameof(FileListViewModel.CurrentLocationTitle);

        navigation.UpdateBreadcrumbsForAi("照片", "ai://photos", "最近项目");

        Assert.Equal("最近项目", viewModel.CurrentLocationTitle);
        Assert.True(titleChanged);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void TabsSwitchIndependentFileListInstancesAndSelectAdjacentTabOnClose()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);

        var firstTab = Assert.Single(window.Tabs);
        var secondTab = window.AddTab(second, select: true);

        Assert.Same(secondTab, window.SelectedTab);
        Assert.Same(second, window.FileList);
        Assert.True(firstTab.CanClose);
        Assert.True(secondTab.CanClose);

        Assert.True(window.RemoveTab(secondTab));
        secondTab.Dispose();

        Assert.Same(firstTab, window.SelectedTab);
        Assert.Same(first, window.FileList);
        Assert.False(firstTab.CanClose);
        Assert.False(window.RemoveTab(firstTab));
        firstTab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void RelativeTabSelectionWrapsInBothDirections()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var firstTab = window.SelectedTab!;
        var secondTab = window.AddTab(second, select: true);

        Assert.Same(firstTab, window.SelectRelativeTab(1));
        Assert.Same(secondTab, window.SelectRelativeTab(-1));

        firstTab.Dispose();
        secondTab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void TwelvePaneLayoutsExposeTheExpectedOneToFourVisiblePanes()
    {
        (PaneLayout Layout, int Count)[] expected =
        [
            (PaneLayout.Single, 1),
            (PaneLayout.TwoColumns, 2), (PaneLayout.TwoRows, 2),
            (PaneLayout.ThreeColumns, 3), (PaneLayout.ThreeRows, 3),
            (PaneLayout.MainLeftTwoRowsRight, 3), (PaneLayout.MainRightTwoRowsLeft, 3),
            (PaneLayout.FourGrid, 4), (PaneLayout.FourColumns, 4), (PaneLayout.FourRows, 4),
            (PaneLayout.MainLeftThreeRowsRight, 4), (PaneLayout.MainRightThreeRowsLeft, 4)
        ];
        Assert.Equal(expected.Select(item => item.Layout), Enum.GetValues<PaneLayout>());
        Assert.All(expected, item => Assert.Equal(item.Count, MainWindowViewModel.GetPaneCount(item.Layout)));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void MultiPaneLayoutKeepsActiveTabVisibleAndRestoresSinglePane()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        using var fourth = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var tabs = new[]
        {
            window.SelectedTab!,
            window.AddTab(second, select: false),
            window.AddTab(third, select: false),
            window.AddTab(fourth, select: false)
        };

        window.SetPaneLayout(PaneLayout.FourGrid);
        Assert.Equal(4, window.VisiblePanes.Count);
        Assert.Equal(tabs, window.VisiblePanes);

        window.SelectedTab = tabs[3];
        Assert.Contains(tabs[3], window.VisiblePanes);
        Assert.True(tabs[3].IsActive);

        window.SetPaneLayout(PaneLayout.Single);
        Assert.Single(window.VisiblePanes);
        Assert.Same(tabs[3], window.VisiblePanes[0]);

        foreach (var tab in tabs)
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void SelectingVisibleTabOnlyChangesActiveSlot()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var firstTab = window.SelectedTab!;
        var secondTab = window.AddTab(second, select: false);
        var thirdTab = window.AddTab(third, select: false);
        window.SetPaneLayout(PaneLayout.ThreeColumns);
        var original = window.VisiblePanes.ToArray();

        window.SelectedTab = secondTab;

        Assert.Equal(original, window.VisiblePanes);
        Assert.Equal(1, window.ActivePaneSlotIndex);
        Assert.Same(secondTab, window.SelectedTab);

        foreach (var tab in new[] { firstTab, secondTab, thirdTab })
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void SelectingHiddenTabReplacesActiveSlotInsteadOfLastSlot()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        using var hidden = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var firstTab = window.SelectedTab!;
        var secondTab = window.AddTab(second, select: false);
        var thirdTab = window.AddTab(third, select: false);
        var hiddenTab = window.AddTab(hidden, select: false);
        window.CreateGroup(window.Tabs.ToArray());
        window.SetPaneLayout(PaneLayout.ThreeColumns);
        window.ActivatePane(secondTab);

        window.SelectedTab = hiddenTab;

        Assert.Equal(new[] { firstTab, hiddenTab, thirdTab }, window.VisiblePanes);
        Assert.Equal(1, window.ActivePaneSlotIndex);
        Assert.Same(hiddenTab, window.SelectedTab);

        foreach (var tab in new[] { firstTab, secondTab, thirdTab, hiddenTab })
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void SamePaneCountLayoutChangePreservesSlotOrderAndActiveSlot()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var tabs = new[]
        {
            window.SelectedTab!,
            window.AddTab(second, select: false),
            window.AddTab(third, select: false)
        };
        window.SetPaneLayout(PaneLayout.ThreeColumns);
        window.ActivatePane(tabs[1]);

        window.SetPaneLayout(PaneLayout.MainRightTwoRowsLeft);

        Assert.Equal(tabs, window.VisiblePanes);
        Assert.Equal(1, window.ActivePaneSlotIndex);
        Assert.Same(tabs[1], window.SelectedTab);

        foreach (var tab in tabs)
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PaneCountShrinkAndExpandPreserveActiveTabAtNormalizedSlot()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        using var fourth = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var tabs = new[]
        {
            window.SelectedTab!,
            window.AddTab(second, select: false),
            window.AddTab(third, select: false),
            window.AddTab(fourth, select: false)
        };
        window.SetPaneLayout(PaneLayout.FourGrid);
        window.ActivatePane(tabs[3]);

        window.SetPaneLayout(PaneLayout.TwoRows);

        Assert.Equal(2, window.VisiblePanes.Count);
        Assert.Same(tabs[3], window.VisiblePanes[1]);
        Assert.Equal(1, window.ActivePaneSlotIndex);

        window.SetPaneLayout(PaneLayout.FourRows);
        Assert.Equal(4, window.VisiblePanes.Count);
        Assert.Equal(4, window.VisiblePanes.Distinct().Count());
        Assert.Same(tabs[3], window.VisiblePanes[1]);
        Assert.Equal(1, window.ActivePaneSlotIndex);

        foreach (var tab in tabs)
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void ClosingActiveVisibleTabRefillsSameSlotAndKeepsItActive()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        using var fourth = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var firstTab = window.SelectedTab!;
        var secondTab = window.AddTab(second, select: false);
        var thirdTab = window.AddTab(third, select: false);
        var fourthTab = window.AddTab(fourth, select: false);
        window.CreateGroup(window.Tabs.ToArray());
        window.SetPaneLayout(PaneLayout.ThreeColumns);
        window.ActivatePane(secondTab);

        Assert.True(window.RemoveTab(secondTab));

        Assert.Equal(new[] { firstTab, fourthTab, thirdTab }, window.VisiblePanes);
        Assert.Equal(1, window.ActivePaneSlotIndex);
        Assert.Same(fourthTab, window.SelectedTab);

        foreach (var tab in new[] { firstTab, secondTab, thirdTab, fourthTab })
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void ClosingHiddenOrNonActiveTabDoesNotMoveActiveSlot()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        using var hidden = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var firstTab = window.SelectedTab!;
        var secondTab = window.AddTab(second, select: false);
        var thirdTab = window.AddTab(third, select: false);
        var hiddenTab = window.AddTab(hidden, select: false);
        window.SetPaneLayout(PaneLayout.ThreeColumns);
        window.ActivatePane(secondTab);
        var visible = window.VisiblePanes.ToArray();

        Assert.True(window.RemoveTab(hiddenTab));

        Assert.Equal(visible, window.VisiblePanes);
        Assert.Equal(1, window.ActivePaneSlotIndex);
        Assert.Same(secondTab, window.SelectedTab);

        Assert.True(window.RemoveTab(firstTab));
        Assert.Equal(1, window.ActivePaneSlotIndex);
        Assert.Same(secondTab, window.SelectedTab);

        foreach (var tab in new[] { firstTab, secondTab, thirdTab, hiddenTab })
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void ClosingBelowPaneCountChoosesCanonicalFallbackLayout()
    {
        var fileService = new FakeFileService("/tmp/FKFinderTests");
        using var first = CreateViewModel(fileService);
        using var second = CreateViewModel(fileService);
        using var third = CreateViewModel(fileService);
        using var fourth = CreateViewModel(fileService);
        var window = new MainWindowViewModel(first);
        var tabs = new[]
        {
            window.SelectedTab!,
            window.AddTab(second, select: false),
            window.AddTab(third, select: false),
            window.AddTab(fourth, select: false)
        };
        window.SetPaneLayout(PaneLayout.FourGrid);

        Assert.True(window.RemoveTab(tabs[3]));

        Assert.Equal(PaneLayout.MainLeftTwoRowsRight, window.PaneLayout);
        Assert.Equal(3, window.VisiblePanes.Count);
        Assert.Equal(3, window.VisiblePanes.Distinct().Count());

        foreach (var tab in tabs)
            tab.Dispose();
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void TwelveLayoutDefinitionsMatchDocumentedStableSlotCoordinates()
    {
        var expected = new Dictionary<PaneLayout, PaneSlotPlacement[]>
        {
            [PaneLayout.Single] = [new(0, 0)],
            [PaneLayout.TwoColumns] = [new(0, 0), new(0, 1)],
            [PaneLayout.TwoRows] = [new(0, 0), new(1, 0)],
            [PaneLayout.ThreeColumns] = [new(0, 0), new(0, 1), new(0, 2)],
            [PaneLayout.ThreeRows] = [new(0, 0), new(1, 0), new(2, 0)],
            [PaneLayout.MainLeftTwoRowsRight] = [new(0, 0, 2), new(0, 1), new(1, 1)],
            [PaneLayout.MainRightTwoRowsLeft] = [new(0, 1, 2), new(0, 0), new(1, 0)],
            [PaneLayout.FourGrid] = [new(0, 0), new(0, 1), new(1, 0), new(1, 1)],
            [PaneLayout.FourColumns] = [new(0, 0), new(0, 1), new(0, 2), new(0, 3)],
            [PaneLayout.FourRows] = [new(0, 0), new(1, 0), new(2, 0), new(3, 0)],
            [PaneLayout.MainLeftThreeRowsRight] = [new(0, 0, 3), new(0, 1), new(1, 1), new(2, 1)],
            [PaneLayout.MainRightThreeRowsLeft] = [new(0, 1, 3), new(0, 0), new(1, 0), new(2, 0)]
        };

        foreach (var (layout, placements) in expected)
            Assert.Equal(placements, MainWindowViewModel.GetPaneLayoutDefinition(layout).Slots);
    }

}

public abstract partial class FileListViewModelTestBase
{
    protected static FileListViewModel CreateViewModel(
        IFileService fileService,
        IDirectoryChangeNotifier? directoryChangeNotifier = null,
        NavigationViewModel? navigation = null,
        SortFilterViewModel? sortFilter = null,
        IThumbnailService? thumbnailService = null,
        ISettingsService? settingsService = null,
        IArchiveService? archiveService = null,
        IFileTagService? fileTagService = null,
        IClipboardService? clipboardService = null,
        MacExplorer.Services.Plugins.PluginManager? pluginManager = null,
        IContextMenuService? contextMenuService = null,
        IApplicationLauncherService? launcherService = null,
        IOpenWithAppService? openWithAppService = null,
        IBackgroundTaskManager? backgroundTaskManager = null,
        bool browseOnly = false, IQuickLookService? quickLookService = null,
        ILocalSendService? localSendService = null, ISearchService? searchService = null,
        IAirDropService? airDropService = null, IGitStatusService? gitStatusService = null,
        IPinnedFolderService? pinnedFolderService = null, PinnedFoldersViewModel? pinnedFolders = null)
    {
        navigation ??= new NavigationViewModel(fileService)
        {
            CurrentPath = fileService.HomeDirectory,
            IsHomePage = false
        };
        var index = new FakeFileIndex();
        var writer = new FakeFileIndexWriter();
        var fileOps = new FileOpsViewModel(
            clipboardService: clipboardService,
            fileService: fileService,
            taskManager: backgroundTaskManager,
            directoryChangeNotifier: directoryChangeNotifier,
            fileTagService: fileTagService, pinnedFolderService: pinnedFolderService);

        return new FileListViewModel(
            navigation,
            fileOps,
            new SearchViewModel(searchService),
            new ArchiveViewModel(archiveService: archiveService, taskManager: backgroundTaskManager, fileService: fileService),
            new AiViewModel(fileIndex: index),
            pinnedFolders ?? new PinnedFoldersViewModel(pinnedFolderService),
            sortFilter ?? new SortFilterViewModel(),
            fileService,
            index,
            writer,
            new IndexConfiguration(),
            settingsService: settingsService,
            archiveService: archiveService,
            launcherService: launcherService,
            contextMenuService: contextMenuService,
            thumbnailService: thumbnailService,
            directoryChangeNotifier: directoryChangeNotifier,
            fileTagService: fileTagService,
            clipboardService: clipboardService,
            openWithAppService: openWithAppService,
            pluginManager: pluginManager,
            conversionTaskManager: backgroundTaskManager, quickLookService: quickLookService,
            localSendService: localSendService, airDropService: airDropService, gitStatusService: gitStatusService) { IsBrowseOnly = browseOnly };
    }

    protected sealed class StaleRenamedDisplayNames(string renamedPath) : IDisplayNameService
    {
        public (string OldPath, string NewPath)? RecordedRename { get; private set; }

        public string GetDisplayName(string path)
            => path == renamedPath ? "未命名文件夹" : Path.GetFileName(path);

        public string GetUserName() => "Test";

        public void RecordRename(string oldPath, string newPath)
            => RecordedRename = (oldPath, newPath);
    }

    protected sealed class FakeFileService(string homeDirectory) : IFileService
    {
        private readonly Dictionary<string, FileSystemEntry> _entries = new(StringComparer.Ordinal);

        public Func<IReadOnlyList<FileSystemEntry>, CancellationToken, Task>? ResolveIcons { get; set; }
        public int EnumerateDirectoryCallCount { get; private set; }
        public Func<string, CancellationToken, Task>? BeforeEnumerate { get; set; }
        public string HomeDirectory { get; } = homeDirectory;
        public string RootDirectory => "/";
        public string TrashDirectory => Path.Combine(HomeDirectory, ".Trash");

        public void Seed(FileSystemEntry entry) => _entries[entry.FullPath] = entry;

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>(_entries.Values.ToList());

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path,
            int batchSize = 256,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            EnumerateDirectoryCallCount++;
            if (BeforeEnumerate != null) await BeforeEnumerate(path, cancellationToken);
            await Task.Yield();
            var entries = _entries.Values
                .Where(entry => string.Equals(Path.GetDirectoryName(entry.FullPath), path, StringComparison.Ordinal))
                .OrderBy(entry => entry.Name, StringComparer.Ordinal)
                .Select(Clone)
                .ToArray();
            for (var i = 0; i < entries.Length; i += batchSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return entries.Skip(i).Take(batchSize).ToArray();
            }
        }

        public Func<string, Task>? BeforeGetEntry { get; set; }
        public async Task<FileSystemEntry?> GetEntryAsync(string path)
        {
            if (BeforeGetEntry != null) await BeforeGetEntry(path);
            return _entries.GetValueOrDefault(path);
        }

        public List<(string Path, byte[] Content)> CreatedFiles { get; } = [];

        public Task<bool> ExistsAsync(string path)
            => Task.FromResult(_entries.ContainsKey(path));

        public Task<string> CreateFolderAsync(string parentPath, string name)
        {
            var fullPath = Path.Combine(parentPath, name);
            _entries[fullPath] = new FileSystemEntry
            {
                FullPath = fullPath,
                Name = name,
                IsDirectory = true,
                IconKey = "folder"
            };
            return Task.FromResult(fullPath);
        }

        public Task<string> CreateFileAsync(string parentPath, string name)
            => CreateFileWithContentAsync(parentPath, name, []);

        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content)
        {
            var fullPath = Path.Combine(parentPath, name);
            CreatedFiles.Add((fullPath, content));
            _entries[fullPath] = new FileSystemEntry
            {
                FullPath = fullPath,
                Name = name,
                Extension = Path.GetExtension(name),
                IsDirectory = false,
                IconKey = "file-generic"
            };
            return Task.FromResult(fullPath);
        }

        public List<(string Path, bool MoveToTrash)> DeleteRequests { get; } = [];
        public Func<Task>? BeforeDelete { get; set; }

        public async Task DeleteAsync(string path, bool moveToTrash = true)
        {
            DeleteRequests.Add((path, moveToTrash));
            if (BeforeDelete != null) await BeforeDelete();
            _entries.Remove(path);
        }
        public Task RenameAsync(string path, string newName)
        {
            if (_entries.Remove(path, out var entry))
            {
                var newPath = Path.Combine(Path.GetDirectoryName(path) ?? "", newName);
                _entries[newPath] = new FileSystemEntry
                {
                    FullPath = newPath,
                    Name = newName,
                    Extension = Path.GetExtension(newName),
                    IsDirectory = entry.IsDirectory,
                    Size = entry.Size,
                    LastModified = entry.LastModified,
                    Created = entry.Created,
                    IconKey = entry.IconKey
                };
            }
            return Task.CompletedTask;
        }
        public int MoveCalls { get; private set; }
        public int CopyCalls { get; private set; }
        public List<(string Source, string Destination)> MoveRequests { get; } = [];
        public List<(string Source, string Destination)> CopyRequests { get; } = [];
        public Task MoveAsync(string sourcePath, string destinationPath, bool overwrite = false)
        {
            MoveCalls++;
            MoveRequests.Add((sourcePath, destinationPath));
            return Task.CompletedTask;
        }
        public Task CopyAsync(string sourcePath, string destinationDirectory)
        {
            CopyCalls++;
            CopyRequests.Add((sourcePath, destinationDirectory));
            return Task.CompletedTask;
        }
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? "";
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default)
            => ResolveIcons?.Invoke(entries.ToArray(), cancellationToken) ?? Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;

        private static FileSystemEntry Clone(FileSystemEntry entry) => new()
        {
            FullPath = entry.FullPath,
            Name = entry.Name,
            IsDirectory = entry.IsDirectory,
            Size = entry.Size,
            LastModified = entry.LastModified,
            Created = entry.Created,
            Extension = entry.Extension,
            IsHidden = entry.IsHidden,
            IsSymbolicLink = entry.IsSymbolicLink,
            IsReadable = entry.IsReadable,
            IsWritable = entry.IsWritable,
            IconKey = entry.IconKey,
            IsVirtual = entry.IsVirtual,
            VirtualFolderType = entry.VirtualFolderType,
            VirtualFolderKey = entry.VirtualFolderKey,
            VirtualItemCount = entry.VirtualItemCount
        };
    }

    protected sealed class FakeFileIndex : IFileIndex
    {
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string parentPath)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public Task<FileSystemEntry?> GetEntryAsync(string path)
            => Task.FromResult<FileSystemEntry?>(null);

        public Task<IReadOnlyList<FileSystemEntry>> SearchByNameAsync(string pattern, int limit = 100)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public Task<bool> IsDirectoryFreshAsync(string path, TimeSpan freshnessThreshold)
            => Task.FromResult(false);
    }

    protected sealed class FakeFileIndexWriter : IFileIndexWriter
    {
        public Task UpdateDirectoryAsync(string directoryPath, IReadOnlyList<FileSystemEntry> entries, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task InvalidateDirectoriesAsync(IEnumerable<string> directoryPaths) => Task.CompletedTask;
        public Task RenameEntryAsync(string oldPath, string newPath, string newName) => Task.CompletedTask;
        public Task RemoveEntryAsync(string path) => Task.CompletedTask;
        public Task AddEntryAsync(FileSystemEntry entry) => Task.CompletedTask;
    }

    protected sealed class FakeDirectoryChangeNotifier : IDirectoryChangeNotifier
    {
        public FileListViewModel? ExcludedViewModel { get; private set; }

        public void NotifyChanged(string[] directoryPaths, FileListViewModel? excludeVm = null)
            => ExcludedViewModel = excludeVm;

        public void SuppressRefresh(string[] directoryPaths, TimeSpan duration)
        {
        }

        public void Subscribe(FileListViewModel vm)
        {
        }

        public void Unsubscribe(FileListViewModel vm)
        {
        }
    }

}
