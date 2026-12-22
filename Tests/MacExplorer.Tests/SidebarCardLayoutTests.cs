using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Sidebar")]
public sealed class SidebarCardLayoutTests : FileListViewModelTestBase, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sidebar-card-layout-").FullName;

    [Fact]
    public void LayoutModeDefaultsPersistsNormalizesAndResets()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "layout.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files, settingsService: settings);

        Assert.Equal(FileListViewModel.SidebarLayoutList, vm.SidebarLayoutMode);
        Assert.False(vm.UseSidebarCardLayout);

        settings.Set(FileListViewModel.SidebarLayoutModeSettingKey, "CARDS");
        Assert.Equal(FileListViewModel.SidebarLayoutCards, vm.SidebarLayoutMode);
        Assert.True(vm.UseSidebarCardLayout);

        using var reloaded = CreateViewModel(files, settingsService: settings);
        Assert.Equal(FileListViewModel.SidebarLayoutCards, reloaded.SidebarLayoutMode);
        Assert.True(reloaded.UseSidebarCardLayout);

        settings.Set(FileListViewModel.SidebarLayoutModeSettingKey, "unexpected-value");
        Assert.Equal(FileListViewModel.SidebarLayoutList, reloaded.SidebarLayoutMode);
        Assert.False(reloaded.UseSidebarCardLayout);

        settings.Set(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutCards);
        Assert.True(reloaded.UseSidebarCardLayout);
        reloaded.ResetSidebarDefaults();
        Assert.Equal(FileListViewModel.SidebarLayoutList, reloaded.SidebarLayoutMode);
        Assert.False(reloaded.UseSidebarCardLayout);
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void SidebarSchemeACompactGridKeepsTransparentSurfaceAndListSelectionStyle()
    {
        using var theme = new FastListTestTheme();
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "ui.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files, settingsService: settings);

        var sidebar = new FinderSidebarView { DataContext = vm };
        sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        var window = new Window { Width = 240, Height = 720, Content = sidebar, RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            window.Show();
            RenderIssue11(window);

            var favHost = sidebar.FindControl<Grid>("FavoritesSystemItemsHost")!;
            var locHost = sidebar.FindControl<StackPanel>("LocationsItemsHost")!;
            var disksHost = sidebar.FindControl<StackPanel>("LocationsDisksHost")!;
            var desktopItem = sidebar.FindControl<Border>("DesktopItem")!;
            var volumeItem = sidebar.FindControl<Border>("VolumeItem")!;
            var icloudItem = sidebar.FindControl<Border>("ICloudDriveItem")!;
            var networkItem = sidebar.FindControl<Border>("NetworkItem")!;
            var trashItem = sidebar.FindControl<Border>("TrashItem")!;
            var aiPanel = sidebar.FindControl<Grid>("AiPanel")!;
            var aiSearchItem = sidebar.FindControl<Border>("AiTextSearchItem")!;

            // Default list mode.
            Assert.DoesNotContain("card-mode", sidebar.Classes);
            Assert.Single(favHost.ColumnDefinitions);
            Assert.Same(locHost, icloudItem.Parent);
            Assert.Same(locHost, networkItem.Parent);
            Assert.True(locHost.Children.IndexOf(icloudItem) < locHost.Children.IndexOf(networkItem));
            Assert.Equal(VirtualPath.Network, networkItem.Tag);

            // Switch to Scheme A compact grid mode: Favorites and AI become cards, Locations stays list.
            settings.Set(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutCards);
            Dispatcher.UIThread.RunJobs();
            RenderIssue11(window);

            Assert.Contains("card-mode", sidebar.Classes);
            Assert.Equal(2, favHost.ColumnDefinitions.Count);
            Assert.Equal(3, favHost.RowDefinitions.Count);
            Assert.Same(locHost, disksHost.Parent);
            Assert.Same(locHost, icloudItem.Parent);
            Assert.Same(locHost, networkItem.Parent);
            Assert.Same(locHost, trashItem.Parent);
            Assert.True(locHost.Children.IndexOf(icloudItem) < locHost.Children.IndexOf(networkItem));
            Assert.Equal(VirtualPath.Network, networkItem.Tag);
            Assert.Equal(2, aiPanel.ColumnDefinitions.Count);
            Assert.Equal(3, aiPanel.RowDefinitions.Count);
            Assert.Equal(2, Grid.GetColumnSpan(aiSearchItem));

            // Transparent resting surface and exact list-row selected style.
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(desktopItem.Background).Color);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(networkItem.Background).Color);
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(aiSearchItem.Background).Color);

            desktopItem.Classes.Add("active");
            volumeItem.Classes.Add("active");
            networkItem.Classes.Add("active");
            RenderIssue11(window);
            Assert.Equal(
                Assert.IsAssignableFrom<ISolidColorBrush>(volumeItem.Background).Color,
                Assert.IsAssignableFrom<ISolidColorBrush>(desktopItem.Background).Color);
            Assert.Equal(volumeItem.BoxShadow, desktopItem.BoxShadow);
            Assert.Equal(volumeItem.BoxShadow, networkItem.BoxShadow);
            desktopItem.Classes.Remove("active");
            volumeItem.Classes.Remove("active");
            networkItem.Classes.Remove("active");

            // Hiding 1 favorite (5 left) spans the trailing item across 2 columns.
            settings.Set("sidebar_show_music", false);
            vm.NotifySidebarVisibilityChanged();
            Dispatcher.UIThread.RunJobs();
            RenderIssue11(window);
            var visibleFive = favHost.Children.Where(c => c.IsVisible).ToArray();
            Assert.Equal(5, visibleFive.Length);
            Assert.Equal(2, favHost.ColumnDefinitions.Count);
            Assert.Equal(2, Grid.GetColumnSpan(visibleFive[^1]));

            // Narrow width (< 212px) keeps favorites 2 columns and Locations as single-column list.
            settings.Set("sidebar_show_music", true);
            vm.NotifySidebarVisibilityChanged();
            window.Width = 196;
            Dispatcher.UIThread.RunJobs();
            RenderIssue11(window);
            Assert.Contains("card-mode", sidebar.Classes);
            Assert.Equal(2, favHost.ColumnDefinitions.Count);
            Assert.Same(locHost, networkItem.Parent);

            // Very narrow width (< 185px) falls back to standard single-column list layout.
            window.Width = 170;
            Dispatcher.UIThread.RunJobs();
            RenderIssue11(window);
            Assert.DoesNotContain("card-mode", sidebar.Classes);
            Assert.Single(favHost.ColumnDefinitions);
            Assert.Same(locHost, networkItem.Parent);

            // Entering rail mode keeps single-column list hosts; expanding restores Favorites/AI grid while keeping Locations as list.
            window.Width = 240;
            sidebar.SetRailMode(true);
            RenderIssue11(window);
            Assert.DoesNotContain("card-mode", sidebar.Classes);
            Assert.Same(locHost, networkItem.Parent);

            sidebar.SetRailMode(false);
            RenderIssue11(window);
            Assert.Contains("card-mode", sidebar.Classes);
            Assert.Same(locHost, networkItem.Parent);

            // Switching back to list restores single-column layout and original hosts.
            settings.Set(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutList);
            Dispatcher.UIThread.RunJobs();
            RenderIssue11(window);
            Assert.DoesNotContain("card-mode", sidebar.Classes);
            Assert.Single(favHost.ColumnDefinitions);
            Assert.Same(locHost, networkItem.Parent);
            Assert.Equal(VirtualPath.Network, networkItem.Tag);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void SidebarMiniPreviewRendersSchemeAGridWithoutCardBackgrounds()
    {
        using var theme = new FastListTestTheme();
        var preview = new SidebarMiniPreviewControl();
        var snapshot = new SidebarPreviewSnapshot(
            [
                new SidebarPreviewSection("favorites", "常用位置",
                [
                    new("桌面", Assets.Icons.Desktop, "", "#0EA5E9", IsCardTile: true),
                    new("文稿", Assets.Icons.FileText, "", "#6366F1", IsCardTile: true),
                    new("下载", Assets.Icons.Download, "", "#10B981", IsCardTile: true),
                    new("图片", Assets.Icons.Image, "", "#F59E0B", IsCardTile: true),
                    new("docs", Assets.Icons.FolderSolid, "SidebarBrandFolderBrush", CanExpandTree: true)
                ]),
                new SidebarPreviewSection("locations", "这台 Mac",
                [
                    new("Macintosh HD", Assets.Icons.ExternalDrive, "SidebarIconVolumeBrush", CanExpandTree: true),
                    new("iCloud 云盘", Assets.Icons.Cloud, "", "#0EA5E9"),
                    new("网络", Assets.Icons.Network, "", "#0EA5E9"),
                    new("应用程序", Assets.Icons.Apps, "", "#8B5CF6"),
                    new("废纸篓", Assets.Icons.Trash, "", "#94A3B8")
                ]),
                new SidebarPreviewSection("ai", "AI 智能",
                [
                    new("人物", Assets.Icons.People, "SidebarIconAiBrush", IsCardTile: true),
                    new("分类", Assets.Icons.Grid, "SidebarIconAiBrush", IsCardTile: true),
                    new("文字搜索", Assets.Icons.Search, "SidebarIconAiBrush", IsCardTile: true, IsFullRowInGrid: true)
                ])
            ],
            ShowTreeExpandButton: true,
            UseCardLayout: true);

        preview.Update(snapshot);
        var grids = preview.GetVisualDescendants().OfType<Grid>().ToArray();
        // Favorites 2x2 horizontal grid, Locations stays list rows (no 3-col grid), AI 2-col row + full-width search row.
        Assert.Contains(grids, g => g.ColumnDefinitions.Count == 2 && g.RowDefinitions.Count == 2);
        Assert.DoesNotContain(grids, g => g.ColumnDefinitions.Count == 3 && g.ColumnDefinitions.All(c => c.Width.IsStar));
        Assert.Contains(grids, g => g.ColumnDefinitions.Count == 2 && g.RowDefinitions.Count == 2
            && g.Children.Count == 3 && Grid.GetColumnSpan((Control)g.Children[2]) == 2);
        // No opaque tile background borders inside preview items.
        Assert.All(preview.GetVisualDescendants().OfType<Border>().Where(b => b != preview && !b.Classes.Contains("sidebar-divider")),
            b => Assert.Null(b.Background));
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task ExternalPinSlotUsesOverlayWithoutShiftingRowsAndDebouncesDragLeave()
    {
        using var theme = new FastListTestTheme();
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "Alpha")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "Beta")).FullName;
        var dirNew = Directory.CreateDirectory(Path.Combine(_root, "NewFolder")).FullName;

        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "pin-overlay.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        using var store = new PinnedFolderService(factory);
        await store.PinAsync(dirA, "Alpha");
        await store.PinAsync(dirB, "Beta");

        var files = new FakeFileService(_root);
        using var pinsVm = new PinnedFoldersViewModel(store, settingsService: settings);
        using var vm = CreateViewModel(files, settingsService: settings, pinnedFolderService: store, pinnedFolders: pinsVm);
        await pinsVm.LoadPinnedFoldersAsync();

        var sidebar = new FinderSidebarView { DataContext = vm };
        sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        var window = new Window { Width = 240, Height = 720, Content = sidebar, RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            window.Show();
            RenderIssue11(window);

            var overlay = sidebar.FindControl<Canvas>("PinDropOverlay")!;
            var alphaRow = sidebar.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-item") && b.DataContext is PinnedFolder p && p.DisplayName == "Alpha");
            var betaRow = sidebar.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-item") && b.DataContext is PinnedFolder p && p.DisplayName == "Beta");
            var betaTopBefore = betaRow.TranslatePoint(default, sidebar)!.Value.Y;

            using var data = new DataTransfer();
            var folderItem = await window.StorageProvider.TryGetFolderFromPathAsync(new Uri(dirNew));
            data.Add(DataTransferItem.CreateFile(Assert.IsAssignableFrom<IStorageItem>(folderItem)));

            void Raise(RoutedEvent<DragEventArgs> evt, Point pos) =>
                sidebar.RaiseEvent(new DragEventArgs(evt, data, sidebar, pos, KeyModifiers.None)
                {
                    DragEffects = DragDropEffects.Copy | DragDropEffects.Move
                });

            // Hover Beta top edge -> slot appears on PinDropOverlay without shifting Beta.
            var betaTopEdge = betaRow.TranslatePoint(new Point(betaRow.Bounds.Width / 2, 2), sidebar)!.Value;
            Raise(DragDrop.DragOverEvent, betaTopEdge);
            RenderIssue11(window);

            var slot = overlay.Children.OfType<Border>().Single(b => b.Classes.Contains("sidebar-pin-slot"));
            Assert.Equal(30, slot.Height);
            Assert.False(slot.IsHitTestVisible);
            Assert.Equal(betaTopBefore, betaRow.TranslatePoint(default, sidebar)!.Value.Y, precision: 2);
            var slotTop = Canvas.GetTop(slot);

            // Crossing seam to Alpha bottom edge represents the exact same logical insertion slot.
            var alphaBottomEdge = alphaRow.TranslatePoint(new Point(alphaRow.Bounds.Width / 2, alphaRow.Bounds.Height - 2), sidebar)!.Value;
            Raise(DragDrop.DragOverEvent, alphaBottomEdge);
            RenderIssue11(window);
            Assert.Same(slot, overlay.Children.OfType<Border>().Single(b => b.Classes.Contains("sidebar-pin-slot")));
            Assert.Equal(slotTop, Canvas.GetTop(slot), precision: 2);

            // Transient DragLeave keeps slot alive (debounced) so AppKit boundary flicker never blinks the slot.
            Raise(DragDrop.DragLeaveEvent, alphaBottomEdge);
            Assert.Single(overlay.Children.OfType<Border>(), b => b.Classes.Contains("sidebar-pin-slot"));

            // Moving well inside Beta center closes the slot immediately and highlights Beta as folder drop target.
            var betaCenter = betaRow.TranslatePoint(new Point(betaRow.Bounds.Width / 2, betaRow.Bounds.Height / 2), sidebar)!.Value;
            Raise(DragDrop.DragOverEvent, betaCenter);
            RenderIssue11(window);
            Assert.Empty(overlay.Children.OfType<Border>().Where(b => b.Classes.Contains("sidebar-pin-slot")));
            Assert.Contains("folder-drop-target", betaRow.Classes);

            // Drop on Alpha bottom seam inserts between Alpha and Beta and immediately clears the overlay slot.
            Raise(DragDrop.DragOverEvent, alphaBottomEdge);
            Raise(DragDrop.DropEvent, alphaBottomEdge);
            await WaitForIssue11Async(() => vm.PinnedFolders.Count == 3);
            RenderIssue11(window);

            Assert.Equal(new[] { "Alpha", "NewFolder", "Beta" }, vm.PinnedFolders.Select(p => p.DisplayName));
            Assert.Empty(overlay.Children.OfType<Border>().Where(b => b.Classes.Contains("sidebar-pin-slot")));
        }
        finally
        {
            window.Close();
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
