using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AwDiv = global::AwAUI.UI.Div;
using AwElementNode = global::AwAUI.UI.ElementNode;
using AwInput = global::AwAUI.UI.Input;
using AwKeyboardEvent = global::AwAUI.UI.KeyEvent;
using AwNode = global::AwAUI.UI.Node;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class SidebarKeyboardParityTests
{
    private static readonly FieldInfo[] StopPropagationFields = ProbeEventBoolFields(e => e.StopPropagation());
    private static readonly FieldInfo[] PreventDefaultFields = ProbeEventBoolFields(e => e.PreventDefault());

    [Fact]
    public void Stylesheet_DefinesFocusVisibleRulesForItemsHeadersAndChildControls()
    {
        var css = FinderSidebarView.SidebarStylesCss;

        Assert.Contains(".fsb-root:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-item:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-root.light.rail-mode .fsb-item:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-section-header:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-toggle-btn:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-header-action:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-item-action:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-tree-chevron:focus-visible", css, StringComparison.Ordinal);
        Assert.Contains(".fsb-sub-pill:focus-visible", css, StringComparison.Ordinal);
    }

    [Fact]
    public void TryHandleActivationKey_ActivatesOnceOnEnterAndSpace_IgnoresOtherKeys()
    {
        var count = 0;

        var enter = CreateKeyboardEvent("Enter");
        Assert.True(FinderSidebarView.TryHandleActivationKey(enter, () => count++));
        Assert.Equal(1, count);
        AssertHandled(enter);

        var spaceChar = CreateKeyboardEvent(" ");
        Assert.True(FinderSidebarView.TryHandleActivationKey(spaceChar, () => count++));
        Assert.Equal(2, count);
        AssertHandled(spaceChar);

        var spaceName = CreateKeyboardEvent("Space");
        Assert.True(FinderSidebarView.TryHandleActivationKey(spaceName, () => count++));
        Assert.Equal(3, count);
        AssertHandled(spaceName);

        foreach (var ignored in new[] { "Tab", "Escape", "ArrowDown", "ArrowUp", "a" })
        {
            var ke = CreateKeyboardEvent(ignored);
            Assert.False(FinderSidebarView.TryHandleActivationKey(ke, () => count++));
            Assert.False(IsPropagationStopped(ke));
            Assert.False(IsDefaultPrevented(ke));
        }

        Assert.Equal(3, count);
        Assert.False(FinderSidebarView.TryHandleActivationKey(CreateKeyboardEvent("Enter"), null));
    }

    [Fact]
    public void FullMode_FavoritesAndPinnedFolders_AreFocusableAndActivateOnceOnEnterAndSpace()
    {
        using var h = CreateHarness(isRailMode: false, useCardLayout: false);
        var root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());

        // Root container matches Avalonia Focusable=True, IsTabStop=False.
        Assert.Equal(-1, root.TabIndex);

        // Idle Escape on root does not consume the event.
        var idleEsc = DispatchKeyDown(root, root, "Escape");
        Assert.False(idleEsc.PropagationStopped);

        // System favorite item (Desktop) activates once on Enter and once on Space.
        var desktopItem = FindItemByLabel(root, h.FileList.DesktopName, "桌面", "Desktop");
        Assert.Equal(0, desktopItem.TabIndex);
        Assert.Equal("button", desktopItem.Attributes["role"]);
        Assert.NotNull(desktopItem.OnClick);
        Assert.NotNull(desktopItem.OnPointerDown);

        var enterResult = DispatchKeyDown(root, desktopItem, "Enter");
        Assert.True(enterResult.PropagationStopped);
        Assert.True(enterResult.DefaultPrevented);
        Assert.Single(h.NavigatedPaths);
        Assert.EndsWith("Desktop", h.NavigatedPaths[0], StringComparison.Ordinal);

        var spaceResult = DispatchKeyDown(root, desktopItem, " ");
        Assert.True(spaceResult.PropagationStopped);
        Assert.True(spaceResult.DefaultPrevented);
        Assert.Equal(2, h.NavigatedPaths.Count);

        // Non-activation key does not trigger navigation or stop bubbling.
        var tabResult = DispatchKeyDown(root, desktopItem, "Tab");
        Assert.False(tabResult.PropagationStopped);
        Assert.Equal(2, h.NavigatedPaths.Count);

        // Pinned folder row and its expanded tree child are focusable and navigate once.
        h.NavigatedPaths.Clear();
        var pinnedRow = FindItemByLabel(root, "Work");
        Assert.Equal(0, pinnedRow.TabIndex);
        Assert.NotNull(pinnedRow.OnPointerDown);
        Assert.True(DispatchKeyDown(root, pinnedRow, "Enter").PropagationStopped);
        Assert.Equal(new[] { "/virtual/pinned/work" }, h.NavigatedPaths);

        h.NavigatedPaths.Clear();
        var treeChildRow = FindItemByLabel(root, "Specs");
        Assert.Equal(0, treeChildRow.TabIndex);
        Assert.True(DispatchKeyDown(root, treeChildRow, "Space").PropagationStopped);
        Assert.Equal(new[] { "/virtual/pinned/work/specs" }, h.NavigatedPaths);
    }

    [Fact]
    public void CardLayoutMode_FavoritesItemsRemainFocusableAndActivateOnce()
    {
        using var h = CreateHarness(isRailMode: false, useCardLayout: true);
        h.Sidebar.WorkspaceWidth = 1240;
        var root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());

        var documentsItem = FindItemByLabel(root, h.FileList.DocumentsName, "文稿", "Documents");
        Assert.Equal(0, documentsItem.TabIndex);
        Assert.Contains("fsb-grid-item", documentsItem.Class.ToString() ?? string.Empty, StringComparison.Ordinal);

        Assert.True(DispatchKeyDown(root, documentsItem, "Enter").PropagationStopped);
        Assert.Single(h.NavigatedPaths);
        Assert.EndsWith("Documents", h.NavigatedPaths[0], StringComparison.Ordinal);
    }

    [Fact]
    public void SystemLocations_Plugins_Mounts_Ai_AndFooter_ActivateOnceViaKeyboard()
    {
        using var h = CreateHarness(isRailMode: false, expandAi: true);
        var root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());

        // System locations: system disk, additional disk, Network, Applications, Trash.
        var macHd = FindItemByLabel(root, h.FileList.VolumeName, "Macintosh HD");
        Assert.Equal(0, macHd.TabIndex);
        Assert.True(DispatchKeyDown(root, macHd, "Enter").PropagationStopped);
        Assert.Single(h.NavigatedPaths);

        h.NavigatedPaths.Clear();
        var dataDisk = FindItemByLabel(root, "DataDisk");
        Assert.Equal(0, dataDisk.TabIndex);
        Assert.True(DispatchKeyDown(root, dataDisk, " ").PropagationStopped);
        Assert.Equal(new[] { "/virtual/data-disk" }, h.NavigatedPaths);

        var networkItem = FindItemByLabel(root, "网络", "Network");
        Assert.Equal(0, networkItem.TabIndex);
        Assert.True(DispatchKeyDown(root, networkItem, "Enter").PropagationStopped);
        Assert.Equal(new[] { "Network" }, h.OpenedPages);

        h.NavigatedPaths.Clear();
        var appsItem = FindItemByLabel(root, h.FileList.ApplicationsName, "应用程序", "Applications");
        Assert.Equal(0, appsItem.TabIndex);
        Assert.True(DispatchKeyDown(root, appsItem, "Space").PropagationStopped);
        Assert.Equal(new[] { "/Applications" }, h.NavigatedPaths);

        h.NavigatedPaths.Clear();
        var trashItem = FindItemByLabel(root, h.FileList.TrashName, "废纸篓", "Trash");
        Assert.Equal(0, trashItem.TabIndex);
        Assert.True(DispatchKeyDown(root, trashItem, "Enter").PropagationStopped);
        Assert.Equal(new[] { "/virtual/home/.Trash" }, h.NavigatedPaths);

        // Connections / Mounts: connected network share + external volume.
        h.NavigatedPaths.Clear();
        var nasItem = FindItemByLabel(root, "NAS Share");
        Assert.Equal(0, nasItem.TabIndex);
        Assert.True(DispatchKeyDown(root, nasItem, "Enter").PropagationStopped);
        Assert.Equal(new[] { "/virtual/mounts/nas" }, h.NavigatedPaths);

        h.NavigatedPaths.Clear();
        var usbItem = FindItemByLabel(root, "Backup USB");
        Assert.Equal(0, usbItem.TabIndex);
        Assert.True(DispatchKeyDown(root, usbItem, " ").PropagationStopped);
        Assert.Equal(new[] { "/virtual/mounts/usb" }, h.NavigatedPaths);

        // Plugins: custom plugin surface + built-in Git workspace entry.
        var pluginItem = FindItemByLabel(root, "Demo Plugin");
        Assert.Equal(0, pluginItem.TabIndex);
        Assert.True(DispatchKeyDown(root, pluginItem, "Enter").PropagationStopped);
        Assert.Equal(new[] { ("demo.plugin", "board") }, h.OpenedPluginSurfaces);

        h.OpenedPages.Clear();
        var gitItem = FindItemByLabel(root, "Git 仓库", "Git");
        Assert.Equal(0, gitItem.TabIndex);
        Assert.True(DispatchKeyDown(root, gitItem, " ").PropagationStopped);
        Assert.Equal(new[] { "Git" }, h.OpenedPages);

        // AI item + Footer Settings item.
        var aiPeople = FindItemByLabel(root, "人物", "People");
        Assert.Equal(0, aiPeople.TabIndex);
        Assert.True(DispatchKeyDown(root, aiPeople, "Enter").PropagationStopped);
        Assert.Equal(new[] { AiViewMode.People }, h.OpenedAiModes);

        h.OpenedPages.Clear();
        var settingsItem = FindItemByLabel(root, "设置", "Settings");
        Assert.Equal(0, settingsItem.TabIndex);
        Assert.True(DispatchKeyDown(root, settingsItem, " ").PropagationStopped);
        Assert.Equal(new[] { "Settings" }, h.OpenedPages);
    }

    [Fact]
    public void SectionHeadersAndCustomGroups_ToggleCollapseOnceOnEnterAndSpace()
    {
        using var h = CreateHarness(isRailMode: false);
        var root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());

        // Built-in section headers (Favorites, Locations, Mounts, Plugins, AI) + custom group header ("Projects").
        var headers = FindAllDivs(root, d => HasClass(d, "fsb-section-header"));
        Assert.True(headers.Count >= 6);
        foreach (var header in headers)
        {
            Assert.Equal(0, header.TabIndex);
            Assert.Equal("button", header.Attributes["role"]);
            Assert.True(header.Attributes["aria-expanded"] != null);
            Assert.NotNull(header.OnClick);
        }

        // Toggle Favorites header with Enter (collapse) then Space (expand).
        Assert.False(h.Sidebar.IsSectionCollapsed("favorites"));
        var favHeader = headers[0];
        Assert.Equal("true", favHeader.Attributes["aria-expanded"]);

        Assert.True(DispatchKeyDown(root, favHeader, "Enter").PropagationStopped);
        Assert.True(h.Sidebar.IsSectionCollapsed("favorites"));

        var collapsedRoot = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());
        var collapsedFavHeader = FindAllDivs(collapsedRoot, d => HasClass(d, "fsb-section-header"))[0];
        Assert.Equal("false", collapsedFavHeader.Attributes["aria-expanded"]);

        Assert.True(DispatchKeyDown(collapsedRoot, collapsedFavHeader, " ").PropagationStopped);
        Assert.False(h.Sidebar.IsSectionCollapsed("favorites"));

        // Toggle Custom Group header ("Projects") with Enter then Space.
        var groupHeader = FindHeaderByTitle(root, "Projects");
        Assert.Equal(0, groupHeader.TabIndex);
        Assert.False(h.CustomGroup.IsCollapsed);

        Assert.True(DispatchKeyDown(root, groupHeader, "Enter").PropagationStopped);
        Assert.True(h.CustomGroup.IsCollapsed);

        var groupCollapsedRoot = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());
        var collapsedGroupHeader = FindHeaderByTitle(groupCollapsedRoot, "Projects");
        Assert.Equal("false", collapsedGroupHeader.Attributes["aria-expanded"]);

        Assert.True(DispatchKeyDown(groupCollapsedRoot, collapsedGroupHeader, "Space").PropagationStopped);
        Assert.False(h.CustomGroup.IsCollapsed);
    }

    [Fact]
    public void ChildButtons_DoNotActivateParentRowOrSectionHeader()
    {
        using var h = CreateHarness(isRailMode: false);
        var root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());

        // 1. Rail toggle button inside Favorites header toggles rail mode without collapsing Favorites.
        var favHeader = FindAllDivs(root, d => HasClass(d, "fsb-section-header"))[0];
        var toggleBtn = Assert.Single(FindAllDivs(favHeader, d => HasClass(d, "fsb-toggle-btn")));
        Assert.Equal(0, toggleBtn.TabIndex);
        Assert.False(h.Sidebar.IsRailMode);
        Assert.False(h.Sidebar.IsSectionCollapsed("favorites"));

        Assert.True(DispatchKeyDown(root, toggleBtn, "Enter").PropagationStopped);
        Assert.True(h.Sidebar.IsRailMode);
        Assert.Equal(new[] { true }, h.RailModeChanges);
        Assert.False(h.Sidebar.IsSectionCollapsed("favorites"));

        // Switch back to full mode for remaining child button checks.
        h.Sidebar.IsRailMode = false;
        root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());

        // 2. Disk management gear button inside Mounts header opens Disks without collapsing Mounts.
        var gearBtn = Assert.Single(FindAllDivs(root, d => HasClass(d, "fsb-header-action")));
        Assert.Equal(0, gearBtn.TabIndex);
        Assert.False(h.Sidebar.IsSectionCollapsed("mounts"));

        Assert.True(DispatchKeyDown(root, gearBtn, " ").PropagationStopped);
        Assert.Equal(new[] { "Disks" }, h.OpenedPages);
        Assert.False(h.Sidebar.IsSectionCollapsed("mounts"));

        // 3. Unpin button inside PinnedFolder row unpins without navigating parent row.
        h.NavigatedPaths.Clear();
        var pinnedRow = FindItemByLabel(root, "Work");
        var unpinBtn = Assert.Single(FindAllDivs(pinnedRow, d => HasClass(d, "fsb-item-action")));
        Assert.Equal(0, unpinBtn.TabIndex);

        Assert.True(DispatchKeyDown(root, unpinBtn, "Enter").PropagationStopped);
        Assert.Empty(h.NavigatedPaths);

        // 4. Tree chevron inside PinnedFolder row collapses tree without navigating parent row.
        var treeChevron = Assert.Single(FindAllDivs(pinnedRow, d => HasClass(d, "fsb-tree-chevron")));
        Assert.Equal(0, treeChevron.TabIndex);
        Assert.Equal("true", treeChevron.Attributes["aria-expanded"]);
        Assert.True(h.PinnedWork.IsExpanded);

        Assert.True(DispatchKeyDown(root, treeChevron, " ").PropagationStopped);
        Assert.Empty(h.NavigatedPaths);
        Assert.False(h.PinnedWork.IsExpanded);

        // 5. Eject button inside external volume mount row ejects without opening parent mount row.
        h.NavigatedPaths.Clear();
        var usbRow = FindItemByLabel(root, "Backup USB");
        var ejectBtn = Assert.Single(FindAllDivs(usbRow, d => HasClass(d, "fsb-item-action")));
        Assert.Equal(0, ejectBtn.TabIndex);

        Assert.True(DispatchKeyDown(root, ejectBtn, "Enter").PropagationStopped);
        Assert.Empty(h.NavigatedPaths);
    }

    [Fact]
    public void InlineGroupRename_EnterSpaceEscape_DoNotToggleParentGroupHeader()
    {
        using var h = CreateHarness(isRailMode: false);
        h.Sidebar.BeginInlineRenameGroup(h.CustomGroup.Id, h.CustomGroup.Name);

        var root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());
        var groupHeader = FindHeaderByTitle(root, "Projects");
        var renameInput = Assert.Single(FindAllNodes<AwInput>(groupHeader));

        // While editing, parent header is removed from tab order and ignores activation keys.
        Assert.Equal(-1, groupHeader.TabIndex);
        Assert.False(h.CustomGroup.IsCollapsed);

        // Space inside input stops propagation (no parent toggle) and does not prevent default (allows typing space).
        var spaceResult = DispatchKeyDown(root, renameInput, " ");
        Assert.True(spaceResult.PropagationStopped);
        Assert.False(spaceResult.DefaultPrevented);
        Assert.False(h.CustomGroup.IsCollapsed);

        // Even direct Enter on editing header must not collapse the group.
        var headerEnter = DispatchKeyDown(root, groupHeader, "Enter");
        Assert.False(headerEnter.PropagationStopped);
        Assert.False(h.CustomGroup.IsCollapsed);

        // Escape inside input cancels rename without collapsing the group.
        var escResult = DispatchKeyDown(root, renameInput, "Escape");
        Assert.True(escResult.PropagationStopped);
        Assert.True(escResult.DefaultPrevented);
        Assert.False(h.CustomGroup.IsCollapsed);

        // After cancelling rename, header is focusable again.
        var afterCancelRoot = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());
        Assert.Equal(0, FindHeaderByTitle(afterCancelRoot, "Projects").TabIndex);

        // Enter inside input commits rename without collapsing the group.
        h.Sidebar.BeginInlineRenameGroup(h.CustomGroup.Id, h.CustomGroup.Name);
        var editingRoot = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());
        var editingHeader = FindHeaderByTitle(editingRoot, "Projects");
        var editingInput = Assert.Single(FindAllNodes<AwInput>(editingHeader));

        var enterResult = DispatchKeyDown(editingRoot, editingInput, "Enter");
        Assert.True(enterResult.PropagationStopped);
        Assert.True(enterResult.DefaultPrevented);
        Assert.False(h.CustomGroup.IsCollapsed);
    }

    [Fact]
    public void RailMode_ItemsAndExpandToggleAreFocusableAndActivateOnce()
    {
        using var h = CreateHarness(isRailMode: true);
        var root = Assert.IsType<AwDiv>(h.Sidebar.BuildForTest());

        Assert.Contains("rail-mode", root.Class.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(-1, root.TabIndex);

        // Section headers are hidden in rail mode; top expand button is focusable and exits rail mode.
        Assert.Empty(FindAllDivs(root, d => HasClass(d, "fsb-section-header")));
        var expandBtn = Assert.Single(FindAllDivs(root, d => HasClass(d, "fsb-toggle-btn")));
        Assert.Equal(0, expandBtn.TabIndex);

        // Favorites, Locations, Plugins, and Settings items remain focusable and keyboard-activatable in rail mode.
        var desktopRail = FindItemByLabel(root, h.FileList.DesktopName, "桌面", "Desktop");
        Assert.Equal(0, desktopRail.TabIndex);
        Assert.True(DispatchKeyDown(root, desktopRail, "Enter").PropagationStopped);
        Assert.Single(h.NavigatedPaths);
        Assert.EndsWith("Desktop", h.NavigatedPaths[0], StringComparison.Ordinal);

        var pluginRail = FindItemByLabel(root, "Demo Plugin");
        Assert.Equal(0, pluginRail.TabIndex);
        Assert.True(DispatchKeyDown(root, pluginRail, " ").PropagationStopped);
        Assert.Equal(new[] { ("demo.plugin", "board") }, h.OpenedPluginSurfaces);

        var settingsRail = FindItemByLabel(root, "设置", "Settings");
        Assert.Equal(0, settingsRail.TabIndex);
        Assert.True(DispatchKeyDown(root, settingsRail, "Enter").PropagationStopped);
        Assert.Equal(new[] { "Settings" }, h.OpenedPages);

        // Activate top rail toggle with Space to expand back to full mode.
        Assert.True(DispatchKeyDown(root, expandBtn, " ").PropagationStopped);
        Assert.False(h.Sidebar.IsRailMode);
        Assert.Equal(new[] { false }, h.RailModeChanges);
    }

    // ─── Real DI Harness (zero real filesystem I/O) ───

    private sealed class SidebarTestHarness : IDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly IServiceScope _scope;

        public SidebarTestHarness(
            ServiceProvider provider,
            IServiceScope scope,
            FileListViewModel fileList,
            PinnedFolder pinnedWork,
            PinnedFolderGroup customGroup)
        {
            _provider = provider;
            _scope = scope;
            FileList = fileList;
            PinnedWork = pinnedWork;
            CustomGroup = customGroup;
        }

        public FileListViewModel FileList { get; }
        public FinderSidebarView Sidebar { get; set; } = null!;
        public PinnedFolder PinnedWork { get; }
        public PinnedFolderGroup CustomGroup { get; }
        public List<string> NavigatedPaths { get; } = [];
        public List<string> OpenedPages { get; } = [];
        public List<(string PluginId, string SurfaceId)> OpenedPluginSurfaces { get; } = [];
        public List<AiViewMode> OpenedAiModes { get; } = [];
        public List<bool> RailModeChanges { get; } = [];

        public void Dispose()
        {
            _scope.Dispose();
            _provider.Dispose();
        }
    }

    private static SidebarTestHarness CreateHarness(
        bool isRailMode,
        bool useCardLayout = false,
        bool expandAi = false)
    {
        var settings = new InMemorySettingsService();
        if (useCardLayout)
            settings.Set(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutCards);
        if (expandAi)
            settings.Set("sidebar_ai_collapsed", "false");

        var services = new ServiceCollection();
        services.AddSingleton<ISettingsService>(settings);
        services.AddSingleton<IFileService>(new VirtualFileService("/virtual/home"));
        services.AddScoped<NavigationViewModel>();
        services.AddScoped<FileOpsViewModel>();
        services.AddScoped<SearchViewModel>();
        services.AddScoped<ArchiveViewModel>();
        services.AddScoped<AiViewModel>();
        services.AddScoped<PinnedFoldersViewModel>();
        services.AddScoped<SortFilterViewModel>();
        services.AddScoped<FileListViewModel>(sp => new FileListViewModel(
            sp.GetRequiredService<NavigationViewModel>(),
            sp.GetRequiredService<FileOpsViewModel>(),
            sp.GetRequiredService<SearchViewModel>(),
            sp.GetRequiredService<ArchiveViewModel>(),
            sp.GetRequiredService<AiViewModel>(),
            sp.GetRequiredService<PinnedFoldersViewModel>(),
            sp.GetRequiredService<SortFilterViewModel>(),
            sp.GetRequiredService<IFileService>(),
            settingsService: sp.GetRequiredService<ISettingsService>()));

        var provider = services.BuildServiceProvider();
        var scope = provider.CreateScope();
        var fl = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
        var pinnedVm = scope.ServiceProvider.GetRequiredService<PinnedFoldersViewModel>();

        fl.ShowSidebarUsername = true;
        fl.ShowSidebarDesktop = true;
        fl.ShowSidebarDocuments = true;
        fl.ShowSidebarDownloads = true;
        fl.ShowSidebarPictures = true;
        fl.ShowSidebarMusic = true;
        fl.ShowSidebarMacintoshHd = true;
        fl.ShowSidebarApplications = true;
        fl.ShowSidebarTrash = true;
        fl.ShowSidebarGitWorkspace = true;
        fl.ShowSidebarFolderTreeExpandButton = true;
        fl.ShowSidebarAiPeople = true;
        fl.ShowSidebarAiCategories = true;
        fl.ShowSidebarAiLocations = true;
        fl.ShowSidebarAiDates = true;
        fl.ShowSidebarAiTextSearch = true;

        // Pinned folder with an already-expanded child so tree collapse tests avoid disk enumeration.
        var childNode = CreateModel<SidebarFolderTreeNode>(
            ("Name", "Specs"),
            ("FullPath", "/virtual/pinned/work/specs"),
            ("CanExpand", false),
            ("IsExpanded", false));
        var pinnedWork = new PinnedFolder
        {
            Id = 101,
            GroupId = 0,
            FolderPath = "/virtual/pinned/work",
            DisplayName = "Work",
            SortOrder = 0,
            CanExpand = true
        };
        SetMember(pinnedWork, "IsExpanded", true);
        AddToCollectionMember(pinnedWork, "Children", childNode);
        fl.PinnedFolders.Clear();
        fl.PinnedFolders.Add(pinnedWork);

        // Additional local disk alongside the default system disk.
        fl.AdditionalLocalDiskTreeItems.Clear();
        fl.AdditionalLocalDiskTreeItems.Add(new SidebarDiskTreeItem
        {
            Path = "/virtual/data-disk",
            DisplayName = "DataDisk",
            CanExpand = false,
            IsExpanded = false
        });

        // Mounts: 1 connected network share + 1 external volume.
        var networkVol = CreateModel<VolumeInfo>(
            ("Name", "NAS Share"),
            ("DisplayName", "NAS Share"),
            ("Path", "/virtual/mounts/nas"),
            ("IsNetwork", true));
        var usbVol = CreateModel<VolumeInfo>(
            ("Name", "Backup USB"),
            ("DisplayName", "Backup USB"),
            ("Path", "/virtual/mounts/usb"),
            ("IsNetwork", false));
        fl.ExternalVolumes.Clear();
        fl.ExternalVolumes.Add(networkVol);
        fl.ExternalVolumes.Add(usbVol);

        // Plugin sidebar item.
        var pluginItem = CreateModel<PluginSidebarItemModel>(
            ("PluginId", "demo.plugin"),
            ("SurfaceId", "board"),
            ("VirtualRoute", "virtual://plugin/demo.plugin/board"),
            ("Title", "Demo Plugin"),
            ("IconData", ""),
            ("HasBadge", false),
            ("BadgeCount", 0));
        fl.PluginSidebarItems.Clear();
        fl.PluginSidebarItems.Add(pluginItem);

        // Custom group with one pinned folder.
        var groupPin = new PinnedFolder
        {
            Id = 202,
            GroupId = 7,
            FolderPath = "/virtual/projects/alpha",
            DisplayName = "Alpha",
            SortOrder = 0,
            CanExpand = false
        };
        var customGroup = new PinnedFolderGroup
        {
            Id = 7,
            Name = "Projects",
            SortOrder = 0,
            IsCollapsed = false,
            Folders = [groupPin]
        };
        pinnedVm.CustomGroups = [customGroup];

        var harness = new SidebarTestHarness(provider, scope, fl, pinnedWork, customGroup);

        var sidebar = new FinderSidebarView(
            fileList: fl,
            services: scope.ServiceProvider,
            activePage: "Files",
            onNavigatePath: p => harness.NavigatedPaths.Add(p),
            onOpenPage: p => harness.OpenedPages.Add(p),
            onOpenPluginSurface: (pid, sid) => harness.OpenedPluginSurfaces.Add((pid, sid)),
            hasWallpaper: false,
            isRailMode: isRailMode,
            onRailModeChanged: next => harness.RailModeChanges.Add(next))
        {
            OnOpenAiSection = mode => harness.OpenedAiModes.Add(mode)
        };

        harness.Sidebar = sidebar;
        return harness;
    }

    private static T CreateModel<T>(params (string Name, object? Value)[] values) where T : class
    {
        object? instance = null;
        var map = values.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);

        var defaultCtor = typeof(T).GetConstructor(
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
            null,
            Type.EmptyTypes,
            null);
        if (defaultCtor != null)
        {
            instance = defaultCtor.Invoke(null);
        }
        else
        {
            foreach (var ctor in typeof(T).GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .OrderBy(c => c.GetParameters().Length))
            {
                try
                {
                    var args = ctor.GetParameters().Select(p =>
                    {
                        if (p.Name != null && map.TryGetValue(p.Name, out var v))
                            return v;
                        if (p.HasDefaultValue)
                            return p.DefaultValue;
                        if (p.ParameterType == typeof(string))
                            return string.Empty;
                        return p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null;
                    }).ToArray();
                    instance = ctor.Invoke(args);
                    break;
                }
                catch
                {
                }
            }
        }

        if (instance is not T created)
            throw new InvalidOperationException($"Unable to construct test model {typeof(T).FullName}.");

        foreach (var (name, val) in values)
            SetMember(created, name, val);
        return created;
    }

    private static void SetMember(object target, string name, object? value)
    {
        for (var t = target.GetType(); t != null; t = t.BaseType)
        {
            var prop = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (prop?.SetMethod != null)
            {
                prop.SetMethod.Invoke(target, new[] { value });
                return;
            }
            var backing = t.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                ?? t.GetField($"_{char.ToLowerInvariant(name[0])}{name[1..]}", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                ?? t.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (backing != null)
            {
                backing.SetValue(target, value);
                return;
            }
        }
    }

    private static void AddToCollectionMember(object target, string memberName, object item)
    {
        var prop = target.GetType().GetProperty(memberName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.GetValue(target) is IList list)
        {
            list.Add(item);
            return;
        }
        if (prop != null && prop.PropertyType.IsGenericType)
        {
            var created = Activator.CreateInstance(prop.PropertyType);
            if (created is IList newList)
            {
                newList.Add(item);
                SetMember(target, memberName, newList);
            }
        }
    }

    private static AwKeyboardEvent CreateKeyboardEvent(string key)
    {
        var code = key is " " or "Space" ? "Space" : key;
        var ke = new AwKeyboardEvent("keydown");
        SetMember(ke, "Key", key);
        SetMember(ke, "Code", code);
        return ke;
    }

    private static FieldInfo[] ProbeEventBoolFields(Action<AwKeyboardEvent> mutator)
    {
        var ke = CreateKeyboardEvent("Enter");
        var boolFields = new List<FieldInfo>();
        for (var t = ke.GetType(); t != null; t = t.BaseType)
        {
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.FieldType == typeof(bool) && f.GetValue(ke) is false)
                    boolFields.Add(f);
            }
        }
        mutator(ke);
        return boolFields.Where(f => f.GetValue(ke) is true).ToArray();
    }

    private static bool IsPropagationStopped(AwKeyboardEvent ke)
        => StopPropagationFields.Any(f => f.GetValue(ke) is true);

    private static bool IsDefaultPrevented(AwKeyboardEvent ke)
        => PreventDefaultFields.Any(f => f.GetValue(ke) is true);

    private static void AssertHandled(AwKeyboardEvent ke)
    {
        if (StopPropagationFields.Length > 0)
            Assert.True(IsPropagationStopped(ke));
        if (PreventDefaultFields.Length > 0)
            Assert.True(IsDefaultPrevented(ke));
    }

    private readonly record struct KeyDispatchResult(bool PropagationStopped, bool DefaultPrevented);

    private static KeyDispatchResult DispatchKeyDown(AwNode root, AwNode target, string key)
    {
        var path = FindAncestorPath(root, target);
        Assert.NotEmpty(path);

        var ke = CreateKeyboardEvent(key);
        for (var i = path.Count - 1; i >= 0; i--)
        {
            switch (path[i])
            {
                case AwDiv div:
                    div.OnKeyDown?.Invoke(ke);
                    break;
                case AwInput input:
                    input.OnKeyDown?.Invoke(ke);
                    break;
            }
            if (IsPropagationStopped(ke))
                break;
        }
        return new KeyDispatchResult(IsPropagationStopped(ke), IsDefaultPrevented(ke));
    }

    private static List<AwNode> FindAncestorPath(AwNode root, AwNode target)
    {
        var path = new List<AwNode>();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        FindPathRecursive(root, target, path, visited);
        return path;
    }

    private static bool FindPathRecursive(AwNode current, AwNode target, List<AwNode> path, HashSet<object> visited)
    {
        if (!visited.Add(current)) return false;
        path.Add(current);
        if (ReferenceEquals(current, target))
            return true;
        foreach (var child in EnumerateChildNodes(current))
        {
            if (FindPathRecursive(child, target, path, visited))
                return true;
        }
        path.RemoveAt(path.Count - 1);
        return false;
    }

    private static IEnumerable<AwNode> EnumerateChildNodes(AwNode node)
    {
        if (node is AwElementNode el)
        {
            foreach (var c in el.Children)
                if (c != null) yield return c;
            yield break;
        }

        var yielded = new HashSet<AwNode>(ReferenceEqualityComparer.Instance);
        for (var t = node.GetType(); t != null; t = t.BaseType)
        {
            foreach (var prop in t.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (prop.GetIndexParameters().Length != 0) continue;
                object? val;
                try { val = prop.GetValue(node); } catch { continue; }
                foreach (var child in ExtractNodes(val))
                {
                    if (yielded.Add(child))
                        yield return child;
                }
            }
            foreach (var field in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                object? val;
                try { val = field.GetValue(node); } catch { continue; }
                foreach (var child in ExtractNodes(val))
                {
                    if (yielded.Add(child))
                        yield return child;
                }
            }
        }
    }

    private static IEnumerable<AwNode> ExtractNodes(object? value)
    {
        if (value is AwNode single)
        {
            yield return single;
            yield break;
        }
        if (value is IEnumerable seq and not string)
        {
            foreach (var item in seq)
            {
                if (item is AwNode n)
                    yield return n;
            }
        }
    }

    private static List<T> FindAllNodes<T>(AwNode root) where T : AwNode
    {
        var results = new List<T>();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        void Walk(AwNode node)
        {
            if (!visited.Add(node)) return;
            if (node is T typed)
                results.Add(typed);
            foreach (var child in EnumerateChildNodes(node))
                Walk(child);
        }
        Walk(root);
        return results;
    }

    private static List<AwDiv> FindAllDivs(AwNode root, Func<AwDiv, bool> predicate)
        => FindAllNodes<AwDiv>(root).Where(predicate).ToList();

    private static bool HasClass(AwDiv div, string className)
        => !string.IsNullOrEmpty(div.Class.ToString())
           && (div.Class.ToString() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(className, StringComparer.Ordinal);

    private static AwDiv FindItemByLabel(AwNode root, params string[] acceptedLabels)
    {
        var items = FindAllDivs(root, d => HasClass(d, "fsb-item"));
        var match = items.FirstOrDefault(d =>
            acceptedLabels.Contains(d.Attributes["aria-label"], StringComparer.Ordinal)
            || acceptedLabels.Contains(d.Attributes["title"], StringComparer.Ordinal));
        Assert.NotNull(match);
        return match!;
    }

    private static AwDiv FindHeaderByTitle(AwNode root, string title)
    {
        var headers = FindAllDivs(root, d => HasClass(d, "fsb-section-header"));
        var match = headers.FirstOrDefault(d =>
            string.Equals(d.Attributes["aria-label"], title, StringComparison.Ordinal)
            || string.Equals(d.Attributes["title"], title, StringComparison.Ordinal));
        Assert.NotNull(match);
        return match!;
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);

        public event Action<string>? SettingChanged;

        public string? Get(string key)
            => _values.TryGetValue(key, out var value) ? value : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            if (typeof(T) == typeof(string))
                return (T)(object)raw;
            if (typeof(T) == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var intVal))
                return (T)(object)intVal;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var boolVal))
                return (T)(object)boolVal;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void SetDeferred(string key, string value) => Set(key, value);

        public void Set<T>(string key, T value)
        {
            var raw = value switch
            {
                null => string.Empty,
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            };
            Set(key, raw);
        }

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class VirtualFileService(string homeDirectory) : IFileService
    {
        public string HomeDirectory => homeDirectory;
        public string RootDirectory => "/";
        public string TrashDirectory => Path.Combine(homeDirectory, ".Trash");

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(false);
        public Task<string> CreateFolderAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileAsync(string parentPath, string name) => throw new NotSupportedException();
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => throw new NotSupportedException();
        public Task DeleteAsync(string path, bool moveToTrash = true) => throw new NotSupportedException();
        public Task RenameAsync(string path, string newName) => throw new NotSupportedException();
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => throw new NotSupportedException();
        public Task CopyAsync(string sourcePath, string destinationDirectory) => throw new NotSupportedException();
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? path;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [RootDirectory];
        public Task DeletePermanentlyAsync(string path) => throw new NotSupportedException();
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => throw new NotSupportedException();
    }

    [Fact]
    public void Sidebar_ScrollControllerPersistsAcrossTabSwitchAndIgnoresUnrelatedPropertyChanges()
    {
        using var harness1 = CreateHarness(isRailMode: false);
        var sidebar = harness1.Sidebar;
        var platform = new global::AwAUI.Headless.HeadlessPlatform();
        using var host = global::AwAUI.Desktop.AwAppBuilder.Create().UsePlatform(platform).UseSoftwareRenderer().CreateHost(
            new global::AwAUI.UI.Div { Style = "width:260px;height:200px;display:flex;flex-direction:row;overflow:hidden;", Children = { sidebar } });
        host.RunFrame();
        host.RunFrame();

        var initialScroll = FindAllDivs(sidebar.BuildForTest(), d => string.Equals(d.Key?.ToString(), "fsb-scroll-inner", StringComparison.Ordinal)).Single();
        Assert.Same(sidebar.SidebarScrollForTest, initialScroll.ScrollController);

        sidebar.SidebarScrollForTest.JumpTo(0, 80);
        host.RunFrame();
        var savedOffset = sidebar.SidebarScrollForTest.OffsetY;
        Assert.True(savedOffset > 0, $"Expected sidebar to scroll past 0, got {savedOffset} (vp={sidebar.SidebarScrollForTest.ViewportSize}, content={sidebar.SidebarScrollForTest.ContentSize}, max={sidebar.SidebarScrollForTest.MaxOffset})");

        // Unrelated FileListViewModel property changes must not trigger a sidebar rebuild.
        var filterMethod = typeof(FinderSidebarView).GetMethod("IsSidebarRelevantProperty", BindingFlags.NonPublic | BindingFlags.Static)!;
        Assert.False((bool)filterMethod.Invoke(null, [nameof(FileListViewModel.StatusText)])!);
        Assert.False((bool)filterMethod.Invoke(null, [nameof(FileListViewModel.IsLoading)])!);
        Assert.False((bool)filterMethod.Invoke(null, [nameof(FileListViewModel.SearchQuery)])!);
        Assert.True((bool)filterMethod.Invoke(null, [nameof(FileListViewModel.CurrentPath)])!);
        Assert.True((bool)filterMethod.Invoke(null, [nameof(FileListViewModel.PluginSidebarItems)])!);
        Assert.True((bool)filterMethod.Invoke(null, [nameof(FileListViewModel.RecentOpenedFiles)])!);

        // Switching to a second tab (e.g. PluginSurface / todo-workspace) preserves the persistent ScrollController and offset.
        using var harness2 = CreateHarness(isRailMode: false);
        sidebar.UpdateState(fileList: harness2.FileList, activePage: "PluginSurface");
        host.RunFrame();
        host.RunFrame();

        var afterSwitchScroll = FindAllDivs(sidebar.BuildForTest(), d => string.Equals(d.Key?.ToString(), "fsb-scroll-inner", StringComparison.Ordinal)).Single();
        Assert.Same(sidebar.SidebarScrollForTest, afterSwitchScroll.ScrollController);
        Assert.InRange(sidebar.SidebarScrollForTest.OffsetY, savedOffset - 1, savedOffset + 1);
    }
}
