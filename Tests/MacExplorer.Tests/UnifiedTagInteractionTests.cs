using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using MacExplorer.Controls;
using Avalonia.Headless.XUnit;
using Avalonia;
using Avalonia.Headless;
using Avalonia.VisualTree;
using Avalonia.Themes.Fluent;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "UI")]
[Trait("Area", "UnifiedTagInteraction")]
public sealed class UnifiedTagInteractionViewModelTests : FileListViewModelTestBase
{
    [AvaloniaTheory(Explicit = true)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TagMenuAlignsColoredIconsAndLabelsWithStandardItems(bool isChecked)
    {
        var root = Directory.CreateTempSubdirectory("FKFinder_TagIcons_");
        using var tags = new FileTagService(new DatabaseConnectionFactory(Path.Combine(root.FullName, "tags.db")));
        var path = Path.Combine(root.FullName, "test.txt");
        await File.WriteAllTextAsync(path, "test", TestContext.Current.CancellationToken);
        var tag = FileTagCatalog.FinderColors[0];
        await tags.SetTagAsync([path], tag, isChecked);
        var files = new FakeFileService(root.FullName);
        var entry = new FileSystemEntry { Name = "test.txt", FullPath = path };
        using var vm = CreateViewModel(files, fileTagService: tags);
        vm.Entries.Add(entry);
        vm.SetSelection([entry]);
        var view = new FileListView { DataContext = vm };
        var window = new Window { Width = 900, Height = 600, Content = view };
        window.Styles.Add(new FluentTheme());
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var showMenu = typeof(FileListView).GetMethod("ShowMenuAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            await (Task)showMenu.Invoke(view, [view, entry])!;
            Dispatcher.UIThread.RunJobs();
            var menu = Assert.Single(window.GetVisualDescendants().OfType<ContextMenu>());
            var submenu = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.Header?.ToString() == "标签");
            var parent = await tags.CreateTagAsync("父级");
            var child = await tags.CreateChildTagAsync("子级", parent.Name);
            var grandchild = await tags.CreateChildTagAsync("孙级", child.Name);
            submenu.IsSubMenuOpen = true;
            await TestTime.WaitUntilAsync(() => submenu.Items.OfType<MenuItem>().Any(i => i.Tag is FileTag { Name: "父级" }));
            Dispatcher.UIThread.RunJobs();
            var popup = Assert.Single(submenu.GetTemplateDescendants().OfType<Avalonia.Controls.Primitives.Popup>());
            Assert.Empty(popup.Child!.GetVisualDescendants().OfType<TextBox>());
            Assert.NotNull(popup.Child!.GetVisualDescendants().OfType<Button>().SingleOrDefault(b => b.Name == "ManageCollectionsButton"));
            var redItem = Assert.Single(submenu.Items.OfType<MenuItem>(), item => item.Tag is FileTag { Name: "红色" });
            var icon = Assert.IsType<PathIcon>(redItem.Icon);
            Assert.Equal(14, icon.Width);
            Assert.Equal(Avalonia.Media.Color.Parse(tag.ColorHex), Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(icon.Foreground).Color);
            var headerVisual = Assert.IsAssignableFrom<Control>(redItem.Header);
            await TestTime.WaitUntilAsync(() =>
                headerVisual.GetVisualDescendants().OfType<PathIcon>().Single(t => t.Classes.Contains("tag-tree-check")).IsVisible == isChecked);
            var parentItem = Assert.Single(submenu.Items.OfType<MenuItem>(), item => item.Tag is FileTag { Name: "父级" });
            var childItem = Assert.Single(parentItem.Items.OfType<MenuItem>(), item => item.Tag is FileTag { Name: "子级" });
            var grandchildItem = Assert.Single(childItem.Items.OfType<MenuItem>(), item => item.Tag is FileTag { Name: "孙级" });
            Assert.Equal(grandchild.Name, Assert.IsType<FileTag>(grandchildItem.Tag).Name);
            menu.Close();
        }
        finally { view.DismissContextMenu(); window.Close(); root.Delete(true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TagMenuAppliesToMultipleFilesAndFoldersAndCutPasteOnlyAddsTag()
    {
        var root = Path.Combine(Path.GetTempPath(), "fkfinder-tag-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, "a.txt");
        var folder = Path.Combine(root, "folder");
        await File.WriteAllTextAsync(path, "same");
        Directory.CreateDirectory(folder);
        var files = new FakeFileService(root);
        files.Seed(new FileSystemEntry { FullPath = path, Name = "a.txt" });
        files.Seed(new FileSystemEntry { FullPath = folder, Name = "folder", IsDirectory = true });
        using var tags = new FileTagService(new DatabaseConnectionFactory(Path.Combine(root, "tags.db")));
        var clipboard = new TagTestClipboard();
        using var vm = CreateViewModel(files, fileTagService: tags, clipboardService: clipboard);
        Window? treeWindow = null;
        try
        {
            var tag = await tags.CreateTagAsync("项目");
            await vm.RefreshAsync();
            vm.SetSelection(vm.Entries);
            var actions = await vm.LoadCompleteFileContextMenuAsync(vm.Entries[0]);
            var menu = Assert.Single(actions, a => a.Label == "标签");
            var tree = new TagTreePanel(vm, menu.TagTreePaths);
            treeWindow = new Window { Content = tree };
            treeWindow.Styles.Add(new FluentTheme());
            treeWindow.Show(); Dispatcher.UIThread.RunJobs();
            Border Row() => tree.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is FileTag { Name: "项目" });
            Button Toggle() => Row().GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("tag-tree-name"));
            Assert.False(Row().GetVisualDescendants().OfType<PathIcon>().Single(i => i.Classes.Contains("tag-tree-check")).IsVisible);
            Toggle().RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, (await tags.FindFilePathsAsync(tag)).Count);
            Assert.True(Row().GetVisualDescendants().OfType<PathIcon>().Single(i => i.Classes.Contains("tag-tree-check")).IsVisible);
            Toggle().RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); Dispatcher.UIThread.RunJobs();
            Assert.Empty(await tags.FindFilePathsAsync(tag));
            Assert.True(File.Exists(path));
            Assert.True(Directory.Exists(folder));

            clipboard.CutFiles([path, folder]);
            await vm.NavigateToTagAsync(tag);
            await vm.PasteAsync();
            Assert.Equal([path, folder], vm.SelectedEntries.Select(item => item.FullPath));
            Assert.Equal(0, files.MoveCalls);
            Assert.Equal(0, files.CopyCalls);
            Assert.False(clipboard.HasClipboardFiles);
            Assert.Equal(2, (await tags.FindFilePathsAsync(tag)).Count);
            Assert.Equal("same", await File.ReadAllTextAsync(path));

            var dropped = await tags.CreateTagAsync("拖入");
            var bridge = new MacDragDropBridge(files, new FakeDirectoryChangeNotifier(), fileTagService: tags);
            bridge.Register(vm);
            Assert.True(await bridge.DropFilesAsync([path, folder], dropped.VirtualPath, false, true));
            Assert.Equal(2, (await tags.FindFilePathsAsync(dropped)).Count);
            Assert.Equal(0, files.MoveCalls);
            Assert.Equal(0, files.CopyCalls);
        }
        finally { treeWindow?.Close(); Directory.Delete(root, true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TagViewPasteIgnoresClipboardImage()
    {
        var root = Path.Combine(Path.GetTempPath(), "fkfinder-tag-image-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var files = new FakeFileService(root);
        using var tags = new FileTagService(new DatabaseConnectionFactory(Path.Combine(root, "tags.db")));
        var clipboard = new TagTestClipboard { PasteKindOverride = ClipboardPasteKind.Image };
        using var vm = CreateViewModel(files, fileTagService: tags, clipboardService: clipboard);
        try
        {
            var tag = await tags.CreateTagAsync("项目");
            await vm.NavigateToTagAsync(tag);

            await vm.PasteAsync();

            Assert.Equal(0, files.CopyCalls);
            Assert.Equal(0, files.MoveCalls);
            Assert.Empty(files.CreatedFiles);
            Assert.Empty(await tags.FindFilePathsAsync(tag));
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TreeCreatesEmptyTagWithEnterAndCancelsWithEscape()
    {
        var root = Path.Combine(Path.GetTempPath(), "fkfinder-tag-editor-" + Guid.NewGuid().ToString("N"));
        using var tags = new FileTagService(new DatabaseConnectionFactory(Path.Combine(root, "tags.db")));
        using var vm = CreateViewModel(new FakeFileService(root), fileTagService: tags);
        var sidebar = new TagTreePanel(vm);
        var theme = new FluentTheme();
        Application.Current!.Styles.Insert(0, theme);
        var window = new Window { Content = sidebar, Width = 280, Height = 760 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var input = sidebar.GetVisualDescendants().OfType<TextBox>().Single();
            input.Focus();
            input.Text = "空项目";
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            Assert.Single(await tags.GetSidebarTagsAsync(), t => t.Name == "空项目" && t.ItemCount == 0);
            input.Focus();
            input.Text = "不要创建";
            input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert.DoesNotContain(await tags.GetSidebarTagsAsync(), t => t.Name == "不要创建");
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout(); await sidebar.RefreshAsync();
            var row = sidebar.GetVisualDescendants().OfType<Border>().Single(b => b.Tag is FileTag { Name: "空项目" });
            var path = Path.Combine(root, "drop.txt");
            await File.WriteAllTextAsync(path, "original");
            var tag = Assert.IsType<FileTag>(row.Tag);
            using var transfer = new DataTransfer();
            var storageItem = await window.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
            transfer.Add(DataTransferItem.CreateFile(Assert.IsAssignableFrom<IStorageItem>(storageItem)));
            var sidebarDrop = new DragEventArgs(DragDrop.DropEvent, transfer, row, new Point(30, 10), KeyModifiers.None);
            row.RaiseEvent(sidebarDrop);
            Assert.True(sidebarDrop.Handled);
            Assert.Contains(path, await tags.FindFilePathsAsync(tag));
            await tags.SetTagAsync([path], tag, false);

            await vm.NavigateToTagAsync(tag);
            var list = new FileListView { DataContext = vm };
            window.Content = list;
            window.UpdateLayout();
            var surface = list.FindControl<Grid>("InteractionSurface")!;
            // A folder hovered before crossing onto blank tag space must not remain the drop target.
            typeof(FileListView).GetField("_dragOverTargetEntry", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(list, new FileSystemEntry { Name = "folder", FullPath = root, IsDirectory = true });
            var over = new DragEventArgs(DragDrop.DragOverEvent, transfer, surface, new Point(200, 600), KeyModifiers.None);
            surface.RaiseEvent(over);
            Assert.Equal(DragDropEffects.Copy, over.DragEffects);
            var drop = new DragEventArgs(DragDrop.DropEvent, transfer, surface, new Point(200, 600), KeyModifiers.None);
            surface.RaiseEvent(drop);
            Assert.True(drop.Handled);
            Assert.Contains(path, await tags.FindFilePathsAsync(tag));
            Assert.Equal("original", await File.ReadAllTextAsync(path));
        }
        finally { window.Close(); Application.Current!.Styles.Remove(theme); Directory.Delete(root, true); }
    }

    [AvaloniaFact(Explicit = true)]
    public async Task TagRenameAndDeletionUpdateBothWindowsAndHistory()
    {
        var root = Path.Combine(Path.GetTempPath(), "fkfinder-tag-windows-" + Guid.NewGuid().ToString("N"));
        using var tags = new FileTagService(new DatabaseConnectionFactory(Path.Combine(root, "tags.db")));
        using var first = CreateViewModel(new FakeFileService(root), fileTagService: tags);
        using var second = CreateViewModel(new FakeFileService(root), fileTagService: tags);
        using var secondTab = new ExplorerTabViewModel(second);
        try
        {
            var tag = await tags.CreateTagAsync("项目");
            await first.NavigateToTagAsync(tag);
            await second.NavigateToTagAsync(tag);
            await tags.RenameTagAsync(tag, "归档");
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("归档", first.CurrentTag!.Name);
            Assert.Equal("归档", second.CurrentTag!.Name);
            await first.NavigateToAsync(root);
            await first.NavigateBackAsync();
            Assert.Equal("归档", first.CurrentTag!.Name);
            await first.NavigateForwardAsync();
            await tags.DeleteTagAsync(new("归档", "#8E8E93", FileTagKind.Custom));
            Dispatcher.UIThread.RunJobs();
            await first.NavigateBackAsync();
            Assert.True(first.IsHomePage);
            Assert.True(second.IsHomePage);
            Assert.Equal("工作台", secondTab.Title);
        }
        finally { Directory.Delete(root, true); }
    }

}

public abstract partial class FileListViewModelTestBase
{
    protected sealed class TagTestClipboard : IClipboardService
    {
        private ClipboardEntry? _entry;
        public ClipboardPasteKind PasteKindOverride { get; set; } = ClipboardPasteKind.None;
        public string[] ExternalPaths { get; set; } = [];
        public bool HasClipboardFiles => _entry != null;
        public bool HasPasteableContent => HasClipboardFiles || PasteKindOverride != ClipboardPasteKind.None;
        public ClipboardPasteKind GetPasteKind() => HasClipboardFiles ? ClipboardPasteKind.InAppFiles : PasteKindOverride;
        public bool TryAdoptExternalFiles()
        {
            if (ExternalPaths.Length == 0) return false;
            CopyFiles(ExternalPaths);
            return true;
        }
        public ClipboardImageData? ReadExternalImage() => null;
        public void CopyFiles(string[] paths) => _entry = new ClipboardEntry { SourcePaths = paths.ToList(), Operation = ClipboardOperation.Copy };
        public void CutFiles(string[] paths, FileTag? sourceTag = null) => _entry = new ClipboardEntry { SourcePaths = paths.ToList(), Operation = ClipboardOperation.Cut, SourceTag = sourceTag };
        public Task CopyTextAsync(string text) => Task.CompletedTask;
        public Task PasteFilesAsync(string targetDirectory) => throw new InvalidOperationException("Tag paste must not copy files");
        public ClipboardEntry? GetClipboardEntry() => _entry;
        public void Clear() => _entry = null;
    }

}
