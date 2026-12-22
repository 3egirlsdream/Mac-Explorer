using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Sidebar")]
public sealed class SidebarRedesignFeatureTests : FileListViewModelTestBase, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sidebar-redesign-").FullName;

    [Fact]
    public async Task CustomGroupsReorderAndPersistViaSortOrder()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "groups.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var store = new PinnedFolderService(factory);
        var a = await store.CreateGroupAsync("Alpha");
        var b = await store.CreateGroupAsync("Beta");
        var c = await store.CreateGroupAsync("Gamma");

        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, (await store.GetGroupsAsync()).Select(g => g.Name));

        // Move Gamma before Alpha
        await store.MoveGroupAsync(c, a, afterAnchor: false);
        Assert.Equal(new[] { "Gamma", "Alpha", "Beta" }, (await store.GetGroupsAsync()).Select(g => g.Name));

        // Move Alpha after Beta
        await store.MoveGroupAsync(a, b, afterAnchor: true);
        Assert.Equal(new[] { "Gamma", "Beta", "Alpha" }, (await store.GetGroupsAsync()).Select(g => g.Name));

        // Verify persistence with a fresh service instance
        using var reloaded = new PinnedFolderService(factory);
        Assert.Equal(new[] { "Gamma", "Beta", "Alpha" }, (await reloaded.GetGroupsAsync()).Select(g => g.Name));
    }

    [Fact]
    public void SidebarSectionOrderCollapseStatesAndTreeButtonSettingPersist()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "settings.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files, settingsService: settings);

        // Default: folder tree expand button is shown, Favorites/Locations/Mounts expanded, AI collapsed
        Assert.True(vm.ShowSidebarFolderTreeExpandButton);
        Assert.False(vm.IsFavoritesSectionCollapsed);
        Assert.False(vm.IsLocationsSectionCollapsed);
        Assert.False(vm.IsMountsSectionCollapsed);
        Assert.True(vm.IsAiSectionCollapsed);
        Assert.False(vm.IsPluginsSectionCollapsed);
        Assert.Equal(new[] { "favorites", "recent_files", "locations", "mounts", "plugins", "ai", "custom_groups" }, vm.SidebarSectionOrder);

        // Toggle collapse states and reorder sections
        vm.ToggleFavoritesCollapsedCommand.Execute(null);
        vm.ToggleLocationsCollapsedCommand.Execute(null);
        vm.ToggleMountsCollapsedCommand.Execute(null);
        vm.TogglePluginsCollapsedCommand.Execute(null);
        vm.ToggleAiCollapsedCommand.Execute(null);
        vm.MoveSidebarSection("custom_groups", "favorites", afterAnchor: false);
        settings.Set("sidebar_show_folder_tree_expand_button", false);

        Assert.False(vm.ShowSidebarFolderTreeExpandButton);
        Assert.True(vm.IsFavoritesSectionCollapsed);
        Assert.True(vm.IsLocationsSectionCollapsed);
        Assert.True(vm.IsMountsSectionCollapsed);
        Assert.True(vm.IsPluginsSectionCollapsed);
        Assert.False(vm.IsAiSectionCollapsed);
        Assert.Equal(new[] { "custom_groups", "favorites", "recent_files", "locations", "mounts", "plugins", "ai" }, vm.SidebarSectionOrder);

        // New ViewModel backed by the same SettingsService restores everything
        using var restored = CreateViewModel(files, settingsService: settings);
        Assert.False(restored.ShowSidebarFolderTreeExpandButton);
        Assert.True(restored.IsFavoritesSectionCollapsed);
        Assert.True(restored.IsLocationsSectionCollapsed);
        Assert.True(restored.IsMountsSectionCollapsed);
        Assert.True(restored.IsPluginsSectionCollapsed);
        Assert.False(restored.IsAiSectionCollapsed);
        Assert.Equal(new[] { "custom_groups", "favorites", "recent_files", "locations", "mounts", "plugins", "ai" }, restored.SidebarSectionOrder);
    }

    [AvaloniaFact]
    public async Task PinnedFolderTreeDetectsEmptyFoldersRefreshesOnReExpandAndPreservesState()
    {
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "Workspace")).FullName;
        var emptyFolder = Directory.CreateDirectory(Path.Combine(_root, "EmptyFolder")).FullName;
        var childA = Directory.CreateDirectory(Path.Combine(workspace, "ChildA")).FullName;
        Directory.CreateDirectory(Path.Combine(childA, "GrandChild"));
        Directory.CreateDirectory(Path.Combine(workspace, "ChildB"));
        Directory.CreateDirectory(Path.Combine(workspace, ".hidden"));

        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "tree.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var store = new PinnedFolderService(factory);
        var groupId = await store.CreateGroupAsync("Projects");
        await store.PinAsync(workspace, "Workspace", groupId);
        await store.PinAsync(emptyFolder, "EmptyFolder", groupId);

        using var pinsVm = new PinnedFoldersViewModel(store);
        await pinsVm.LoadPinnedFoldersAsync();

        var folders = pinsVm.CustomGroups.Single().Folders;
        var pinned = folders.Single(f => f.DisplayName == "Workspace");
        var emptyPinned = folders.Single(f => f.DisplayName == "EmptyFolder");
        Assert.False(pinned.IsExpanded);
        Assert.True(pinned.CanExpand);
        Assert.False(emptyPinned.CanExpand);

        // Expand root pinned folder
        await pinned.ToggleExpandAsync();
        Assert.True(pinned.IsExpanded);
        Assert.Equal(new[] { "ChildA", "ChildB" }, pinned.Children.Select(c => c.Name));
        Assert.True(pinned.Children[0].CanExpand);
        Assert.False(pinned.Children[1].CanExpand);

        // Expand nested child folder
        var childNode = pinned.Children[0];
        Assert.Equal(1, childNode.Depth);
        await childNode.ToggleExpandAsync();
        Assert.True(childNode.IsExpanded);
        Assert.Equal("GrandChild", Assert.Single(childNode.Children).Name);

        // Collapse and create a new folder, then re-expand: refreshes and preserves ChildA's expanded state
        await pinned.ToggleExpandAsync();
        Assert.False(pinned.IsExpanded);
        Directory.CreateDirectory(Path.Combine(workspace, "ChildC"));
        await pinned.ToggleExpandAsync();
        Assert.Equal(new[] { "ChildA", "ChildB", "ChildC" }, pinned.Children.Select(c => c.Name));
        Assert.True(pinned.Children[0].IsExpanded);

        // Reloading pinned folders preserves expanded tree state
        await pinsVm.LoadPinnedFoldersAsync();
        var reloaded = pinsVm.CustomGroups.Single().Folders.Single(f => f.DisplayName == "Workspace");
        Assert.True(reloaded.IsExpanded);
        Assert.Equal(new[] { "ChildA", "ChildB", "ChildC" }, reloaded.Children.Select(c => c.Name));
        Assert.True(reloaded.Children[0].IsExpanded);
        Assert.Equal("GrandChild", Assert.Single(reloaded.Children[0].Children).Name);
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task SidebarKeepsOriginalSelectedStyleAndRespectsTreeToggleAndRailMode()
    {
        using var theme = new FastListTestTheme();
        var workspace = Directory.CreateDirectory(Path.Combine(_root, "PinnedTree")).FullName;
        Directory.CreateDirectory(Path.Combine(workspace, "SubA"));

        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "ui.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        using var store = new PinnedFolderService(factory);
        await store.PinAsync(workspace, "PinnedTree");

        var files = new FakeFileService(_root);
        using var pinsVm = new PinnedFoldersViewModel(store, settingsService: settings);
        using var vm = CreateViewModel(files, settingsService: settings, pinnedFolderService: store, pinnedFolders: pinsVm);
        await pinsVm.LoadPinnedFoldersAsync();

        var sidebar = new FinderSidebarView { DataContext = vm };
        sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        sidebar.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        var window = new Window { Width = 260, Height = 700, Content = sidebar, RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            window.Show();
            RenderIssue11(window);

            // Selected style must keep original InteractionSelectedBrush (Transparent in Light) + SidebarSelectedOutline
            var volumeItem = sidebar.FindControl<Border>("VolumeItem")!;
            volumeItem.Classes.Add("active");
            Assert.Equal(Colors.Transparent, Assert.IsAssignableFrom<ISolidColorBrush>(volumeItem.Background).Color);
            Assert.Equal(sidebar.FindResource(ThemeVariant.Light, "SidebarSelectedOutline"), volumeItem.BoxShadow);
            volumeItem.Classes.Remove("active");

            // Right-side action button keeps original Pin icon and transparent background (no glass fill on hover)
            Assert.Equal(0d, sidebar.FindResource(ThemeVariant.Light, "SidebarActionBackdropOpacity"));
            var initialPinnedRow = sidebar.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-item") && b.DataContext is PinnedFolder p && p.FolderPath == workspace);
            var unpinBtn = initialPinnedRow.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Classes.Contains("pinned-unpin"));
            var unpinIcon = unpinBtn.GetVisualDescendants().OfType<PathIcon>().Single();
            Assert.Equal(Geometry.Parse(MacExplorer.Assets.Icons.Pin).ToString(), unpinIcon.Data?.ToString());

            // Expand pinned folder tree via the live bound item, then disable setting -> chevron & child tree both hide
            var pinnedRow = sidebar.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-item") && b.DataContext is PinnedFolder p && p.FolderPath == workspace);
            var pinned = Assert.IsType<PinnedFolder>(pinnedRow.DataContext);
            await pinned.ToggleExpandAsync();
            RenderIssue11(window);

            pinnedRow = sidebar.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-item") && b.DataContext is PinnedFolder p && p.FolderPath == workspace);
            var chevron = pinnedRow.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-tree-chevron"));
            var treeHost = ((StackPanel)pinnedRow.Parent!).Children.OfType<Panel>().Single(p => p.Classes.Contains("sidebar-tree-host"));
            var treeItems = treeHost.Children.OfType<ItemsControl>().Single();
            Assert.True(chevron.IsVisible);
            Assert.True(treeHost.IsVisible);
            Assert.True(treeItems.IsVisible);

            settings.Set("sidebar_show_folder_tree_expand_button", false);
            RenderIssue11(window);
            Assert.False(sidebar.ShowFolderTreeExpandButton);
            Assert.False(chevron.IsVisible);
            Assert.False(treeHost.IsVisible);

            // Collapsed sections stay visible in Rail Mode
            vm.ToggleFavoritesCollapsedCommand.Execute(null);
            RenderIssue11(window);
            var favoritesContent = sidebar.FindControl<StackPanel>("FavoritesContent")!;
            Assert.False(favoritesContent.IsVisible);
            sidebar.SetRailMode(true);
            RenderIssue11(window);
            Assert.True(favoritesContent.IsVisible);
            sidebar.SetRailMode(false);
            RenderIssue11(window);
            Assert.False(favoritesContent.IsVisible);

            // Drag Locations section header above Favorites section -> reorders & persists
            var favoritesHeader = sidebar.FindControl<Grid>("PinnedFoldersHeaderRow")!;
            var locationsHeader = sidebar.FindControl<Grid>("LocationsSectionHeader")!;
            var start = locationsHeader.TranslatePoint(new Point(locationsHeader.Bounds.Width / 2, locationsHeader.Bounds.Height / 2), window)!.Value;
            var target = favoritesHeader.TranslatePoint(new Point(favoritesHeader.Bounds.Width / 2, 2), window)!.Value;
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(target, RawInputModifiers.LeftMouseButton);
            RenderIssue11(window);
            window.MouseUp(target, MouseButton.Left);
            RenderIssue11(window);
            Assert.Equal("locations", vm.SidebarSectionOrder[0]);
            Assert.Contains("sidebar-section-header-first", locationsHeader.Classes);
            Assert.DoesNotContain("sidebar-section-header-first", favoritesHeader.Classes);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task DraggingCustomGroupToTopInWorkspaceDoesNotCrashAndPersists()
    {
        using var theme = new FastListTestTheme();
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "dist")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "assets")).FullName;

        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "drag-top.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        using var store = new PinnedFolderService(factory);
        var g1 = await store.CreateGroupAsync("2312312312");
        var g2 = await store.CreateGroupAsync("你噶");
        await store.PinAsync(dirA, "dist", g1);
        await store.PinAsync(dirB, "assets", g2);

        var files = new FakeFileService(_root);
        using var pinsVm = new PinnedFoldersViewModel(store, settingsService: settings);
        using var vm1 = CreateViewModel(files, settingsService: settings, pinnedFolderService: store, pinnedFolders: pinsVm);
        using var vm2 = CreateViewModel(files, settingsService: settings, pinnedFolderService: store, pinnedFolders: pinsVm);
        await pinsVm.LoadPinnedFoldersAsync();

        vm1.ToggleCustomGroupCollapsed(g1);
        vm1.ToggleLocationsCollapsedCommand.Execute(null);
        vm1.ToggleMountsCollapsedCommand.Execute(null);

        using var tab1 = new ExplorerTabViewModel(vm1) { IsActive = true };
        using var workspace = new ExplorerWorkspaceView(settings) { DataContext = tab1 };
        var window = new Window { Width = 1280, Height = 800, Content = workspace, RequestedThemeVariant = ThemeVariant.Light };
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        try
        {
            window.Show();
            RenderIssue11(window);

            var sidebar = workspace.FindControl<FinderSidebarView>("SidebarControl")!;
            var favoritesHeader = sidebar.FindControl<Grid>("PinnedFoldersHeaderRow")!;
            var group2Header = sidebar.GetVisualDescendants().OfType<Grid>()
                .Single(g => g.Classes.Contains("custom-group-header") && g.DataContext is PinnedFolderGroup pg && pg.Id == g2);

            var start = group2Header.TranslatePoint(new Point(group2Header.Bounds.Width / 2, group2Header.Bounds.Height / 2), window)!.Value;
            var topTarget = favoritesHeader.TranslatePoint(new Point(favoritesHeader.Bounds.Width / 2, 1), window)!.Value;

            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(new Point(topTarget.X, topTarget.Y + 20), RawInputModifiers.LeftMouseButton);
            RenderIssue11(window);
            window.MouseMove(topTarget, RawInputModifiers.LeftMouseButton);
            RenderIssue11(window);
            window.MouseUp(topTarget, MouseButton.Left);
            RenderIssue11(window);

            Assert.Equal("custom_groups", vm1.SidebarSectionOrder[0]);
            Assert.Equal("custom_groups", vm2.SidebarSectionOrder[0]);
            Assert.Equal("custom_groups,favorites,recent_files,locations,mounts,plugins,ai", settings.Get(FileListViewModel.SidebarSectionOrderSettingKey));

            // Verify actual visual Y coordinate moved above Favorites in-place
            var newGroupY = sidebar.GetVisualDescendants().OfType<Grid>()
                .Single(g => g.Classes.Contains("custom-group-header") && g.DataContext is PinnedFolderGroup pg && pg.Id == g2)
                .TranslatePoint(default, window)!.Value.Y;
            var newFavY = sidebar.FindControl<Grid>("PinnedFoldersHeaderRow")!
                .TranslatePoint(default, window)!.Value.Y;
            Assert.True(newGroupY < newFavY, $"Expected custom group Y ({newGroupY}) < Favorites Y ({newFavY})");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void CollapsedSidebarCentersGitIconWithAndWithoutDirtyBadge()
    {
        using var theme = new FastListTestTheme();
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files);
        var sidebar = new FinderSidebarView { DataContext = vm };
        var window = new Window { Width = 48, Height = 600, Content = sidebar, RequestedThemeVariant = ThemeVariant.Dark };
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        try
        {
            window.Show();
            sidebar.SetRailMode(true);
            RenderIssue11(window);

            var networkItem = sidebar.FindControl<Border>("NetworkItem")!;
            var gitItem = sidebar.FindControl<Border>("GitWorkspaceItem")!;
            var appsItem = sidebar.FindControl<Border>("ApplicationsItem")!;

            var networkIcon = networkItem.GetVisualDescendants().OfType<PathIcon>().Single();
            var gitIcon = gitItem.GetVisualDescendants().OfType<PathIcon>().Single();
            var appsIcon = appsItem.GetVisualDescendants().OfType<PathIcon>().Single();
            var gitBadge = gitItem.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("sidebar-badge"));

            double CenterX(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value.X;

            Assert.Contains("rail-dot", gitBadge.Classes);
            Assert.Equal(0, Grid.GetColumn(gitBadge));
            Assert.Equal(CenterX(networkIcon), CenterX(gitIcon), precision: 2);
            if (appsItem.IsVisible)
                Assert.Equal(CenterX(appsIcon), CenterX(gitIcon), precision: 2);
            Assert.Equal(CenterX(gitItem), CenterX(gitIcon), precision: 2);

            // Also verify with dirty-repo badge visible in collapsed rail mode
            gitBadge.IsVisible = true;
            RenderIssue11(window);

            Assert.Equal(CenterX(networkIcon), CenterX(gitIcon), precision: 2);
            Assert.Equal(CenterX(gitItem), CenterX(gitIcon), precision: 2);
            var badgeRight = gitBadge.TranslatePoint(new Point(gitBadge.Bounds.Width, 0), gitItem)!.Value.X;
            Assert.True(badgeRight <= gitItem.Bounds.Width, $"Expected rail dot right ({badgeRight}) <= item width ({gitItem.Bounds.Width})");

            // Restoring expanded mode removes rail-dot and returns badge to column 2
            window.Width = 240;
            sidebar.SetRailMode(false);
            RenderIssue11(window);

            Assert.DoesNotContain("rail-dot", gitBadge.Classes);
            Assert.Equal(2, Grid.GetColumn(gitBadge));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void CollapsedSidebarCollapsesFavoritesHeaderWithoutBlankGap()
    {
        using var theme = new FastListTestTheme();
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files);
        var sidebar = new FinderSidebarView { DataContext = vm };
        var window = new Window { Width = 48, Height = 600, Content = sidebar, RequestedThemeVariant = ThemeVariant.Light };
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        try
        {
            window.Show();
            sidebar.SetRailMode(true);
            RenderIssue11(window);

            var toggleRow = sidebar.FindControl<Grid>("SidebarFallbackToggleRow")!;
            var favoritesHeader = sidebar.FindControl<Grid>("PinnedFoldersHeaderRow")!;
            var usernameItem = sidebar.FindControl<Border>("UsernameItem")!;
            var desktopItem = sidebar.FindControl<Border>("DesktopItem")!;

            var toggleBottom = toggleRow.TranslatePoint(new Point(0, toggleRow.Bounds.Height), window)!.Value.Y;
            var usernameTop = usernameItem.TranslatePoint(default, window)!.Value.Y;
            var usernameBottom = usernameItem.TranslatePoint(new Point(0, usernameItem.Bounds.Height), window)!.Value.Y;
            var desktopTop = desktopItem.TranslatePoint(default, window)!.Value.Y;
            var normalGap = desktopTop - usernameBottom;

            Assert.Equal(0, favoritesHeader.Bounds.Height, precision: 2);
            Assert.True(usernameTop - toggleBottom <= normalGap + 2,
                $"Expected gap between toggle row and first item ({usernameTop - toggleBottom}) <= normal gap + 2 ({normalGap + 2}), header height={favoritesHeader.Bounds.Height}");

            // Restoring expanded mode puts the header height back
            window.Width = 240;
            sidebar.SetRailMode(false);
            RenderIssue11(window);

            Assert.True(favoritesHeader.Bounds.Height >= 24, $"Expected restored header height >= 24, got {favoritesHeader.Bounds.Height}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void CollapsedSidebarStylesAsyncLocalVolumesCorrectly()
    {
        using var theme = new FastListTestTheme();
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files);
        var sidebar = new FinderSidebarView { DataContext = vm };
        var window = new Window { Width = 48, Height = 600, Content = sidebar, RequestedThemeVariant = ThemeVariant.Dark };
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/Styles.axaml")));
        window.Styles.Add((Styles)AvaloniaXamlLoader.Load(new Uri("avares://MacExplorer/Assets/ComponentStyles.axaml")));
        try
        {
            window.Show();
            sidebar.SetRailMode(true);
            RenderIssue11(window);

            // Simulate additional local volume loading asynchronously after rail mode is already active.
            vm.LocalVolumes.Add(new VolumeInfo
            {
                DisplayName = "Data",
                Path = OperatingSystem.IsWindows() ? @"D:\" : "/Volumes/Data",
                IsRemovable = false,
                IsNetwork = false
            });
            vm.RefreshLocalDiskTreeItems();
            RenderIssue11(window);

            var volumeItem = sidebar.FindControl<Border>("VolumeItem")!;
            var volumeIcon = volumeItem.GetVisualDescendants().OfType<PathIcon>().Single(p => p.Classes.Contains("sidebar-icon-volume"));
            var localVolumes = sidebar.FindControl<ItemsControl>("LocalVolumesControl")!;
            var extraDiskBorder = localVolumes.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-item") && b.Tag is SidebarDiskTreeItem);
            var extraDiskIcon = extraDiskBorder.GetVisualDescendants().OfType<PathIcon>().Single(p => p.Classes.Contains("sidebar-icon-volume"));
            var extraDiskText = extraDiskBorder.GetVisualDescendants().OfType<TextBlock>().Single();

            double CenterX(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), window)!.Value.X;

            Assert.Contains("rail-compact-item", extraDiskBorder.Classes);
            Assert.Contains("rail-text-hidden", extraDiskText.Classes);
            Assert.False(extraDiskText.IsVisible);
            Assert.Equal(40, extraDiskBorder.Bounds.Width, precision: 2);
            Assert.Equal(CenterX(volumeIcon), CenterX(extraDiskIcon), precision: 2);

            // Expanding restores the text and full width.
            window.Width = 240;
            sidebar.SetRailMode(false);
            RenderIssue11(window);

            Assert.DoesNotContain("rail-compact-item", extraDiskBorder.Classes);
            Assert.DoesNotContain("rail-text-hidden", extraDiskText.Classes);
            Assert.True(extraDiskText.IsVisible);
            Assert.True(extraDiskBorder.Bounds.Width > 100, $"Expected expanded width > 100, got {extraDiskBorder.Bounds.Width}");
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public async Task ClickingRecentFileNavigatesToParentAndSelectsIt()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "nested")).FullName;
        var path = Path.Combine(folder, "recent.txt");
        await File.WriteAllTextAsync(path, "test", TestContext.Current.CancellationToken);

        var files = new FakeFileService(_root);
        files.Seed(new FileSystemEntry { FullPath = folder, Name = "nested", IsDirectory = true });
        files.Seed(new FileSystemEntry { FullPath = path, Name = "recent.txt", Extension = ".txt" });
        var launcher = new BundleTestLauncher();
        using var vm = CreateViewModel(files, launcherService: launcher);
        var scrolled = false;
        vm.ScrollToSelectionRequested += () => scrolled = true;

        await vm.OpenRecentFileAsync(path);

        Assert.Equal(folder, vm.CurrentPath);
        Assert.Equal(path, Assert.Single(vm.SelectedEntries).FullPath);
        Assert.Empty(launcher.Opened);
        Assert.True(scrolled);
    }

    [AvaloniaFact]
    public async Task ClickingRecentFileSelectsItInAnAlreadyOpenColumn()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "nested")).FullName;
        var path = Path.Combine(folder, "recent.txt");
        await File.WriteAllTextAsync(path, "test", TestContext.Current.CancellationToken);

        var files = new FakeFileService(_root);
        files.Seed(new FileSystemEntry { FullPath = folder, Name = "nested", IsDirectory = true });
        files.Seed(new FileSystemEntry { FullPath = path, Name = "recent.txt", Extension = ".txt" });
        using var vm = CreateViewModel(files);
        await vm.RefreshAsync();
        vm.SetViewMode(ViewMode.Column);
        var nested = vm.MillerColumns[0].Entries.Single(entry => entry.Name == "nested");
        await vm.OpenColumnForFolderAsync(0, nested);
        var focusedColumn = -1;
        var scrolled = false;
        vm.MillerColumnFocusRequested += index => focusedColumn = index;
        vm.ScrollToSelectionRequested += () => scrolled = true;

        await vm.OpenRecentFileAsync(path);

        Assert.Equal(1, vm.ActiveColumnIndex);
        Assert.Equal(folder, vm.MillerColumns[1].DirectoryPath);
        Assert.Equal(path, Assert.Single(vm.SelectedEntries).FullPath);
        Assert.Equal(1, focusedColumn);
        Assert.True(scrolled);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
