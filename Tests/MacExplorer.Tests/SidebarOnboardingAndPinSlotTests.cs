using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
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
using MacExplorer.Views.Dialogs;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "Sidebar")]
public sealed class SidebarOnboardingAndPinSlotTests : FileListViewModelTestBase, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sidebar-v2-").FullName;

    [Fact]
    [Trait("Kind", "Unit")]
    public void OnboardingTriggersOnlyForFreshInstallsAndSkipsUpgrades()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "onboarding.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        // Suppressed inside test-root mode
        Assert.False(SidebarOnboardingService.ShouldShowOnStartup(
            databaseFileExistedBeforeInit: false,
            existingSettingsCount: 0,
            settings,
            isTestEnvironment: true));

        // Fresh install (DB didn't exist, no settings)
        Assert.True(SidebarOnboardingService.ShouldShowOnStartup(
            databaseFileExistedBeforeInit: false,
            existingSettingsCount: 0,
            settings,
            isTestEnvironment: false));

        // Upgrade user (DB existed and had prior settings) -> silently marks completed
        Assert.False(SidebarOnboardingService.ShouldShowOnStartup(
            databaseFileExistedBeforeInit: true,
            existingSettingsCount: 5,
            settings,
            isTestEnvironment: false));
        Assert.True(settings.Get(FileListViewModel.SidebarOnboardingCompletedSettingKey, false));

        // Subsequent startup stays skipped
        Assert.False(SidebarOnboardingService.ShouldShowOnStartup(
            databaseFileExistedBeforeInit: false,
            existingSettingsCount: 0,
            settings,
            isTestEnvironment: false));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void OnboardingPresetsUpdateViewModelVisibilityAndPluginDefault()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "presets.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files, settingsService: settings);

        SidebarOnboardingService.ApplyPreset(SidebarOnboardingPreset.Minimal, settings, vm);
        Assert.False(vm.ShowSidebarGitWorkspace);
        Assert.False(vm.ShowSidebarPluginsSection);
        Assert.False(vm.ShowSidebarNetwork);
        Assert.False(vm.ShowSidebarFolderTreeExpandButton);
        Assert.True(vm.ShowSidebarLocationsSection);

        SidebarOnboardingService.ApplyPreset(SidebarOnboardingPreset.Recommended, settings, vm);
        Assert.True(vm.ShowSidebarGitWorkspace);
        Assert.True(vm.ShowSidebarPluginsSection);
        Assert.True(vm.ShowSidebarNetwork);
        Assert.True(vm.ShowSidebarFolderTreeExpandButton);

        SidebarOnboardingService.ApplyPreset(SidebarOnboardingPreset.Full, settings, vm);
        Assert.True(vm.ShowSidebarGitWorkspace);
        Assert.True(vm.ShowSidebarPluginsSection);
        Assert.True(vm.ShowSidebarFolderTreeExpandButton);
        Assert.Equal(AiViewModel.IsSupportedOnCurrentPlatform, vm.ShowSidebarAiSection);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PinAtAsyncInsertsAtRequestedAnchorAndRepositionsExisting()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "pin-at.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        var dirA = Directory.CreateDirectory(Path.Combine(_root, "A")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "B")).FullName;
        var dirC = Directory.CreateDirectory(Path.Combine(_root, "C")).FullName;
        var dirD = Directory.CreateDirectory(Path.Combine(_root, "D")).FullName;

        using var store = new PinnedFolderService(factory);
        await store.PinAtAsync(dirA, "A", 0, null, afterAnchor: true);
        await store.PinAtAsync(dirC, "C", 0, null, afterAnchor: true);
        var aId = (await store.GetAllAsync()).Single(p => p.DisplayName == "A").Id;
        var cId = (await store.GetAllAsync()).Single(p => p.DisplayName == "C").Id;

        // Insert B between A and C
        await store.PinAtAsync(dirB, "B", 0, aId, afterAnchor: true);
        Assert.Equal(new[] { "A", "B", "C" }, (await store.GetAllAsync()).Select(p => p.DisplayName));

        // Insert D before A
        await store.PinAtAsync(dirD, "D", 0, aId, afterAnchor: false);
        Assert.Equal(new[] { "D", "A", "B", "C" }, (await store.GetAllAsync()).Select(p => p.DisplayName));

        // Re-pin C before D moves C without duplicating
        var dId = (await store.GetAllAsync()).Single(p => p.DisplayName == "D").Id;
        await store.PinAtAsync(dirC, "C", 0, dId, afterAnchor: false);
        Assert.Equal(new[] { "C", "D", "A", "B" }, (await store.GetAllAsync()).Select(p => p.DisplayName));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void HidingAllItemsHidesEntireSectionAndKeepsToggleButtonHostable()
    {
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "hide-all.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files, settingsService: settings);

        // Hide all favorites items
        foreach (var k in new[] { "sidebar_show_username", "sidebar_show_desktop", "sidebar_show_documents",
            "sidebar_show_downloads", "sidebar_show_pictures", "sidebar_show_music" })
            settings.Set(k, false);
        vm.LoadSidebarVisibility();
        Assert.False(vm.ShowSidebarFavoritesSection);

        // Hide all location items (disk + icloud + network + apps + trash)
        settings.Set("sidebar_show_macintosh_hd", false);
        settings.Set(FileListViewModel.SidebarShowICloudSettingKey, false);
        settings.Set(FileListViewModel.SidebarShowNetworkSettingKey, false);
        settings.Set("sidebar_show_applications", false);
        settings.Set("sidebar_show_trash", false);
        vm.LoadSidebarVisibility();
        Assert.False(vm.ShowSidebarLocationsSection);

        // Hide Git with no Wasm plugins -> Plugins section auto hides
        settings.Set("sidebar_show_git_workspace", false);
        vm.LoadSidebarVisibility();
        Assert.False(vm.ShowSidebarPluginsSection);

        // Verify platform-specific LocationsSectionTitle
        var expectedTitle = OperatingSystem.IsWindows() ? "这台电脑" : "这台 Mac";
        Assert.Equal(expectedTitle, vm.LocationsSectionTitle);

        // Recent files defaults to hidden and sits right after Favorites
        Assert.False(vm.ShowSidebarRecentFiles);
        Assert.False(vm.ShowSidebarRecentFilesSection);
        Assert.Equal(1, vm.SidebarSectionOrder.ToList().IndexOf("recent_files"));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task LocalDiskTreeItemExpandsSubdirectoriesAndHonorsHideDotFolders()
    {
        var fakeDisk = Directory.CreateDirectory(Path.Combine(_root, "FakeDisk")).FullName;
        Directory.CreateDirectory(Path.Combine(fakeDisk, "Projects"));
        Directory.CreateDirectory(Path.Combine(fakeDisk, "Media"));
        Directory.CreateDirectory(Path.Combine(fakeDisk, ".hidden"));

        var diskItem = new SidebarDiskTreeItem
        {
            Path = fakeDisk,
            DisplayName = "Fake Disk",
            IsSystemDisk = false
        };

        Assert.True(diskItem.CanExpand);
        Assert.False(diskItem.IsExpanded);

        await diskItem.ToggleExpandAsync(hideDotFolders: true);
        Assert.True(diskItem.IsExpanded);
        Assert.Equal(new[] { "Media", "Projects" }, diskItem.Children.Select(c => c.Name));

        await diskItem.ToggleExpandAsync(hideDotFolders: true);
        Assert.False(diskItem.IsExpanded);

        await diskItem.ToggleExpandAsync(hideDotFolders: false);
        Assert.True(diskItem.IsExpanded);
        Assert.Equal(new[] { ".hidden", "Media", "Projects" }, diskItem.Children.Select(c => c.Name));
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task DraggingFolderOverPinEdgeOpensSlotAndDropsAtExactPosition()
    {
        using var theme = new FastListTestTheme();
        var dirA = Directory.CreateDirectory(Path.Combine(_root, "Alpha")).FullName;
        var dirB = Directory.CreateDirectory(Path.Combine(_root, "Beta")).FullName;
        var dirNew = Directory.CreateDirectory(Path.Combine(_root, "NewFolder")).FullName;

        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "slot-ui.db"));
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
        var window = new Window { Width = 260, Height = 800, Content = sidebar, RequestedThemeVariant = ThemeVariant.Light };
        try
        {
            window.Show();
            RenderIssue11(window);

            // Drag folder over the top 25% edge of Beta -> opens insertion slot above Beta
            var betaRow = sidebar.GetVisualDescendants().OfType<Border>()
                .Single(b => b.Classes.Contains("sidebar-item") && b.DataContext is PinnedFolder p && p.DisplayName == "Beta");
            var edgePoint = betaRow.TranslatePoint(new Point(betaRow.Bounds.Width / 2, 2), sidebar)!.Value;

            using var data = new DataTransfer();
            var folderItem = await window.StorageProvider.TryGetFolderFromPathAsync(new Uri(dirNew));
            data.Add(DataTransferItem.CreateFile(Assert.IsAssignableFrom<IStorageItem>(folderItem)));

            var overArgs = new DragEventArgs(DragDrop.DragOverEvent, data, sidebar, edgePoint, KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy | DragDropEffects.Move
            };
            sidebar.RaiseEvent(overArgs);
            RenderIssue11(window);

            Assert.Equal(DragDropEffects.Copy, overArgs.DragEffects);
            var slot = sidebar.GetVisualDescendants().OfType<Border>().SingleOrDefault(b => b.Classes.Contains("sidebar-pin-slot"));
            Assert.NotNull(slot);
            Assert.Equal(30, slot!.Height);

            // Drop inserts NewFolder right between Alpha and Beta
            var dropArgs = new DragEventArgs(DragDrop.DropEvent, data, sidebar, edgePoint, KeyModifiers.None)
            {
                DragEffects = DragDropEffects.Copy | DragDropEffects.Move
            };
            sidebar.RaiseEvent(dropArgs);
            await WaitForIssue11Async(() => vm.PinnedFolders.Count == 3);
            RenderIssue11(window);

            Assert.Equal(new[] { "Alpha", "NewFolder", "Beta" }, vm.PinnedFolders.Select(p => p.DisplayName));
            Assert.DoesNotContain(sidebar.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("sidebar-pin-slot"));

            // Ensure SidebarToggleButton stays visible even when Favorites section is hidden
            foreach (var k in new[] { "sidebar_show_username", "sidebar_show_desktop", "sidebar_show_documents",
                "sidebar_show_downloads", "sidebar_show_pictures", "sidebar_show_music" })
                settings.Set(k, false);
            await store.UnpinAsync(dirA);
            await store.UnpinAsync(dirB);
            await store.UnpinAsync(dirNew);
            await pinsVm.LoadPinnedFoldersAsync();
            RenderIssue11(window);

            Assert.False(sidebar.FindControl<StackPanel>("FavoritesSection")!.IsVisible);
            var toggleBtn = sidebar.FindControl<Button>("SidebarToggleButton")!;
            Assert.True(toggleBtn.IsEffectivelyVisible);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void OnboardingDialogAndCompactSidebarSettingsRenderAndSyncPreview()
    {
        using var theme = new FastListTestTheme();
        var factory = new DatabaseConnectionFactory(Path.Combine(_root, "settings-v2.db"));
        using (var conn = factory.GetConnection())
            SqliteSchema.Initialize(conn);

        using var settings = new SettingsService(factory);
        using var language = new LocalizationService(settings, () => AppLanguage.ChineseSimplified);
        using var http = new HttpClient();
        var files = new FakeFileService(_root);
        using var vm = CreateViewModel(files, settingsService: settings);

        var onboarding = new SidebarOnboardingDialog(settings, vm);
        onboarding.Show();
        try
        {
            RenderIssue11(onboarding);
            var preview = onboarding.GetVisualDescendants().OfType<SidebarMiniPreviewControl>().Single();
            Assert.NotNull(preview);
            var configureBtn = onboarding.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "OnboardingConfigureButton");
            Assert.NotNull(configureBtn);
        }
        finally
        {
            onboarding.Close();
        }

        var dialog = new SettingsDialog(
            new AppUpdateTests.DefaultAppServiceStub(),
            settings,
            new AppUpdateTests.ThemeServiceStub(),
            new AppUpdateTests.TypographyServiceStub(),
            new AppUpdateTests.OpenWithAppServiceStub(),
            new AppUpdateService(http),
            localizationService: language)
        { DataContext = vm, Width = 960, Height = 640 };

        dialog.Show();
        try
        {
            var tabs = dialog.FindControl<TabControl>("SettingsTabs")!;
            var page = tabs.Items.OfType<LazyTabItem>().Single(t => t.PageKey == "sidebar");
            tabs.SelectedItem = page;
            RenderIssue11(dialog);

            Assert.NotNull(page.FindContentControl<Button>("AddSidebarGroupButton"));
            Assert.NotNull(page.FindContentControl<ToggleSwitch>("ShowSidebarFolderTreeExpandToggle"));
            Assert.NotNull(page.FindContentControl<SidebarMiniPreviewControl>("SidebarSettingsPreview"));
            var host = page.FindContentControl<StackPanel>("SidebarSectionsEditorHost")!;
            Assert.True(host.Children.Count >= 4);

            // Toggling the top tree-expand switch must NOT rebuild the section cards/switches below
            var firstCardBefore = host.Children[0];
            var firstToggleBefore = firstCardBefore.GetVisualDescendants().OfType<ToggleSwitch>().First();
            var treeToggle = page.FindContentControl<ToggleSwitch>("ShowSidebarFolderTreeExpandToggle")!;
            treeToggle.IsChecked = false;
            RenderIssue11(dialog);
            Assert.Same(firstCardBefore, host.Children[0]);
            Assert.Same(firstToggleBefore, host.Children[0].GetVisualDescendants().OfType<ToggleSwitch>().First());

            // "全部隐藏" bulk button must be gone
            Assert.DoesNotContain(
                host.GetVisualDescendants().OfType<TextBlock>(),
                t => t.Text == language.Get("sidebar.settings.hide_all") || t.Text == language.Get("sidebar.settings.show_all"));

            // Narrow width switches to single column without losing preview
            dialog.Width = 560;
            RenderIssue11(dialog);
            var grid = page.FindContentControl<Grid>("SidebarEditorGrid")!;
            Assert.Single(grid.ColumnDefinitions);
        }
        finally
        {
            dialog.Close();
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }
}
