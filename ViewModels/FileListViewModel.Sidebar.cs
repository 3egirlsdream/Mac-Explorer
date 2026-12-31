using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.Input;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public sealed record SidebarRecentFileItem(string Path, string Name);

public partial class FileListViewModel
{
    internal const string SidebarShowRecentFilesSettingKey = "sidebar_show_recent_files";
    internal const string SidebarRecentFilesCollapsedSettingKey = "sidebar_recent_files_collapsed";
    internal const string SidebarShowNetworkSettingKey = "sidebar_show_network";
    internal const string SidebarShowICloudSettingKey = "sidebar_show_icloud";
    internal const string SidebarShowMountsSectionSettingKey = "sidebar_show_mounts_section";
    internal const string SidebarHiddenVolumesSettingKey = "sidebar_hidden_volumes";
    internal const string SidebarHiddenPluginItemsSettingKey = "sidebar_hidden_plugin_items";
    internal const string SidebarFavoritesItemOrderSettingKey = "sidebar_favorites_item_order";
    internal const string SidebarLocationsItemOrderSettingKey = "sidebar_locations_item_order";
    internal const string SidebarAiItemOrderSettingKey = "sidebar_ai_item_order";
    internal const string SidebarOnboardingCompletedSettingKey = "sidebar_onboarding_completed";
    internal const string SidebarLayoutModeSettingKey = "sidebar_layout_mode";
    internal const string SidebarLayoutList = "list";
    internal const string SidebarLayoutCards = "cards";

    internal static string NormalizeSidebarLayoutMode(string? raw)
        => string.Equals(raw?.Trim(), SidebarLayoutCards, StringComparison.OrdinalIgnoreCase)
            ? SidebarLayoutCards
            : SidebarLayoutList;

    public static readonly string[] DefaultSidebarFavoritesItemOrder =
        ["username", "desktop", "documents", "downloads", "pictures", "music"];

    public static readonly string[] DefaultSidebarLocationsItemOrder =
        ["disks", "icloud", "network", "applications", "trash"];

    public static readonly string[] DefaultSidebarAiItemOrder =
        ["people", "categories", "locations", "dates", "textsearch"];

    private IReadOnlyList<string> _sidebarFavoritesItemOrder = DefaultSidebarFavoritesItemOrder;
    private IReadOnlyList<string> _sidebarLocationsItemOrder = DefaultSidebarLocationsItemOrder;
    private IReadOnlyList<string> _sidebarAiItemOrder = DefaultSidebarAiItemOrder;
    private HashSet<string> _hiddenSidebarVolumes = new(PlatformPath.Comparer);
    private HashSet<string> _hiddenSidebarPluginItems = new(StringComparer.Ordinal);

    private bool _isRecentFilesCollapsed;
    private HomeWorkspaceService? _homeWorkspaceHistory;
    private static readonly ConditionalWeakTable<HomeWorkspaceService, SidebarRecentFileItem[]> RecentFilesSnapshots = new();

    public bool ShowSidebarRecentFiles { get; set; }
    public bool ShowSidebarICloud { get; set; } = !OperatingSystem.IsWindows();
    public bool ShowSidebarICloudItem => !OperatingSystem.IsWindows() && ShowSidebarICloud;
    public bool ShowSidebarNetwork { get; set; } = true;
    public bool ShowSidebarMountsSectionEnabled { get; set; } = true;

    public bool IsRecentFilesSectionCollapsed
    {
        get => _isRecentFilesCollapsed;
        set { if (SetProperty(ref _isRecentFilesCollapsed, value)) _settingsService?.Set(SidebarRecentFilesCollapsedSettingKey, value); }
    }

    [RelayCommand]
    public void ToggleRecentFilesCollapsed()
    {
        IsRecentFilesSectionCollapsed = !IsRecentFilesSectionCollapsed;
    }

    public ObservableCollection<SidebarRecentFileItem> RecentOpenedFiles { get; } = [];
    public bool ShowSidebarRecentFilesSection => ShowSidebarRecentFiles && RecentOpenedFiles.Count > 0;
    public int VisibleSidebarRecentFilesCount => RecentOpenedFiles.Count;

    public string LocationsSectionTitle => OperatingSystem.IsWindows()
        ? LocalizationText.Get("sidebar.locations.this_pc")
        : LocalizationText.Get("sidebar.locations.this_mac");

    public IReadOnlyList<string> SidebarFavoritesItemOrder
    {
        get => _sidebarFavoritesItemOrder;
        private set => SetProperty(ref _sidebarFavoritesItemOrder, value);
    }

    public IReadOnlyList<string> SidebarLocationsItemOrder
    {
        get => _sidebarLocationsItemOrder;
        private set => SetProperty(ref _sidebarLocationsItemOrder, value);
    }

    public IReadOnlyList<string> SidebarAiItemOrder
    {
        get => _sidebarAiItemOrder;
        private set => SetProperty(ref _sidebarAiItemOrder, value);
    }

    /// <summary>All local disk entries (system disk + additional local volumes) with inline tree expansion state.</summary>
    public ObservableCollection<SidebarDiskTreeItem> LocalDiskTreeItems { get; } = [];

    /// <summary>Only local disks currently visible in the sidebar.</summary>
    public ObservableCollection<SidebarDiskTreeItem> VisibleLocalDiskTreeItems { get; } = [];

    /// <summary>The primary system disk item (Windows C:\ or macOS Macintosh HD).</summary>
    public SidebarDiskTreeItem? SystemDiskTreeItem { get; private set; }

    /// <summary>Visible local disks other than the primary system disk (e.g. Windows D:\, E:\).</summary>
    public ObservableCollection<SidebarDiskTreeItem> AdditionalLocalDiskTreeItems { get; } = [];

    public int VisibleLocalDiskCount => VisibleLocalDiskTreeItems.Count;

    public bool ShowSidebarFavoritesSection => VisibleSidebarFavoritesCount > 0;
    public bool ShowSidebarLocationsSection => VisibleSidebarLocationsCount > 0;

    internal void LoadSidebarItemOrdersAndFilters()
    {
        var favorites = NormalizeOrder(_settingsService?.Get(SidebarFavoritesItemOrderSettingKey), DefaultSidebarFavoritesItemOrder);
        if (!_sidebarFavoritesItemOrder.SequenceEqual(favorites, StringComparer.Ordinal))
            SidebarFavoritesItemOrder = favorites;

        var rawLocations = _settingsService?.Get(SidebarLocationsItemOrderSettingKey);
        var locations = NormalizeLocationsOrder(rawLocations);
        if (!_sidebarLocationsItemOrder.SequenceEqual(locations, StringComparer.Ordinal))
            SidebarLocationsItemOrder = locations;

        var ai = NormalizeOrder(_settingsService?.Get(SidebarAiItemOrderSettingKey), DefaultSidebarAiItemOrder);
        if (!_sidebarAiItemOrder.SequenceEqual(ai, StringComparer.Ordinal))
            SidebarAiItemOrder = ai;

        _hiddenSidebarVolumes = ParseHiddenSet(_settingsService?.Get(SidebarHiddenVolumesSettingKey), PlatformPath.Comparer, PlatformPath.Normalize);
        _hiddenSidebarPluginItems = ParseHiddenSet(_settingsService?.Get(SidebarHiddenPluginItemsSettingKey), StringComparer.Ordinal, s => s.Trim());

        RefreshLocalDiskTreeItems();
        SyncPluginSidebarItems();
    }

    internal static string[] NormalizeLocationsOrder(string? raw)
    {
        var hasExplicitICloud = !string.IsNullOrWhiteSpace(raw)
            && raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Contains("icloud", StringComparer.Ordinal);
        var normalized = NormalizeOrder(raw, DefaultSidebarLocationsItemOrder);
        if (hasExplicitICloud || string.IsNullOrWhiteSpace(raw))
            return normalized;

        // Upgrade legacy saved orders by inserting "icloud" directly above "network".
        var list = normalized.ToList();
        list.Remove("icloud");
        var networkIndex = list.IndexOf("network");
        if (networkIndex >= 0) list.Insert(networkIndex, "icloud");
        else
        {
            var disksIndex = list.IndexOf("disks");
            list.Insert(disksIndex >= 0 ? disksIndex + 1 : 0, "icloud");
        }
        return list.ToArray();
    }

    internal static string[] NormalizeOrder(string? raw, string[] defaults)
    {
        var result = new List<string>(defaults.Length);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (defaults.Contains(token, StringComparer.Ordinal) && !result.Contains(token, StringComparer.Ordinal))
                    result.Add(token);
            }
        }
        foreach (var key in defaults)
        {
            if (!result.Contains(key, StringComparer.Ordinal))
                result.Add(key);
        }
        return result.ToArray();
    }

    private static HashSet<string> ParseHiddenSet(string? raw, StringComparer comparer, Func<string, string> normalize)
    {
        var set = new HashSet<string>(comparer);
        if (string.IsNullOrWhiteSpace(raw)) return set;
        foreach (var token in raw.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var value = normalize(token);
            if (!string.IsNullOrWhiteSpace(value))
                set.Add(value);
        }
        return set;
    }

    private static string SerializeHiddenSet(IEnumerable<string> items)
        => string.Join("|", items.Where(s => !string.IsNullOrWhiteSpace(s)).OrderBy(s => s, StringComparer.Ordinal));

    internal void RefreshLocalDiskTreeItems()
    {
        var previous = new Dictionary<string, SidebarDiskTreeItem>(PlatformPath.Comparer);
        foreach (var item in LocalDiskTreeItems)
            previous.TryAdd(PlatformPath.Normalize(item.Path), item);
        var next = new List<SidebarDiskTreeItem>();

        var systemRoot = PlatformPath.Normalize(
            OperatingSystem.IsWindows() ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\") : "/");
        var systemDisplay = !string.IsNullOrWhiteSpace(VolumeName)
            ? VolumeName
            : (OperatingSystem.IsWindows() ? PlatformPath.FormatWindowsDriveName(systemRoot) : "Macintosh HD");

        var systemItem = CreateOrReuseDiskItem(previous, systemRoot, systemDisplay, isSystemDisk: true);
        systemItem.IsVisibleInSidebar = ShowSidebarMacintoshHd;
        if (!ReferenceEquals(SystemDiskTreeItem, systemItem))
        {
            SystemDiskTreeItem = systemItem;
            OnPropertyChanged(nameof(SystemDiskTreeItem));
        }
        next.Add(systemItem);
        var nextPaths = new HashSet<string>(PlatformPath.Comparer) { systemRoot };

        foreach (var vol in LocalVolumes)
        {
            var norm = PlatformPath.Normalize(vol.Path);
            if (!nextPaths.Add(norm)) continue;
            var item = CreateOrReuseDiskItem(previous, norm, vol.DisplayName, isSystemDisk: false);
            item.IsVisibleInSidebar = IsVolumeVisibleInSidebar(norm);
            next.Add(item);
        }

        if (LocalDiskTreeItems.Count != next.Count || next.Where((item, i) => !ReferenceEquals(LocalDiskTreeItems[i], item)).Any())
        {
            LocalDiskTreeItems.Clear();
            foreach (var item in next)
                LocalDiskTreeItems.Add(item);
        }

        var visible = next.Where(item => item.IsVisibleInSidebar).ToList();
        if (VisibleLocalDiskTreeItems.Count != visible.Count || visible.Where((item, i) => !ReferenceEquals(VisibleLocalDiskTreeItems[i], item)).Any())
        {
            VisibleLocalDiskTreeItems.Clear();
            foreach (var item in visible)
                VisibleLocalDiskTreeItems.Add(item);
        }

        var additionalVisible = visible.Where(item => !item.IsSystemDisk).ToList();
        if (AdditionalLocalDiskTreeItems.Count != additionalVisible.Count
            || additionalVisible.Where((item, i) => !ReferenceEquals(AdditionalLocalDiskTreeItems[i], item)).Any())
        {
            AdditionalLocalDiskTreeItems.Clear();
            foreach (var item in additionalVisible)
                AdditionalLocalDiskTreeItems.Add(item);
        }

        OnPropertyChanged(nameof(VisibleLocalDiskCount));
        OnPropertyChanged(nameof(VisibleSidebarLocationsCount));
        OnPropertyChanged(nameof(ShowSidebarLocationsSection));
        OnPropertyChanged(nameof(ShowAdditionalLocalVolumes));
    }

    private static SidebarDiskTreeItem CreateOrReuseDiskItem(
        Dictionary<string, SidebarDiskTreeItem> previous,
        string normalizedPath,
        string displayName,
        bool isSystemDisk)
    {
        if (previous.TryGetValue(normalizedPath, out var existing))
        {
            existing.DisplayName = displayName;
            return existing;
        }
        return new SidebarDiskTreeItem
        {
            Path = normalizedPath,
            DisplayName = displayName,
            IsSystemDisk = isSystemDisk,
            CanExpand = true
        };
    }

    public bool IsVolumeVisibleInSidebar(string path)
    {
        var systemRoot = PlatformPath.Normalize(
            OperatingSystem.IsWindows() ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\") : "/");
        var normalized = PlatformPath.Normalize(path);
        if (PlatformPath.PathsEqual(normalized, systemRoot))
            return ShowSidebarMacintoshHd;
        return !_hiddenSidebarVolumes.Contains(normalized);
    }

    public void SetVolumeVisibleInSidebar(string path, bool visible)
    {
        var systemRoot = PlatformPath.Normalize(
            OperatingSystem.IsWindows() ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\") : "/");
        var normalized = PlatformPath.Normalize(path);
        if (PlatformPath.PathsEqual(normalized, systemRoot))
        {
            _settingsService?.Set("sidebar_show_macintosh_hd", visible);
            LoadSidebarVisibility();
            NotifySidebarVisibilityChanged();
            return;
        }

        var changed = visible ? _hiddenSidebarVolumes.Remove(normalized) : _hiddenSidebarVolumes.Add(normalized);
        if (!changed) return;
        _settingsService?.Set(SidebarHiddenVolumesSettingKey, SerializeHiddenSet(_hiddenSidebarVolumes));
        RefreshLocalDiskTreeItems();
        NotifySidebarVisibilityChanged();
    }

    public bool IsPluginItemVisibleInSidebar(string virtualRoute)
    {
        if (string.Equals(virtualRoute, VirtualPath.Git, StringComparison.Ordinal))
            return ShowSidebarGitWorkspace;
        return !_hiddenSidebarPluginItems.Contains(virtualRoute);
    }

    public void SetPluginItemVisibleInSidebar(string virtualRoute, bool visible)
    {
        if (string.Equals(virtualRoute, VirtualPath.Git, StringComparison.Ordinal))
        {
            _settingsService?.Set("sidebar_show_git_workspace", visible);
            LoadSidebarVisibility();
            NotifySidebarVisibilityChanged();
            return;
        }

        var changed = visible ? _hiddenSidebarPluginItems.Remove(virtualRoute) : _hiddenSidebarPluginItems.Add(virtualRoute);
        if (!changed) return;
        _settingsService?.Set(SidebarHiddenPluginItemsSettingKey, SerializeHiddenSet(_hiddenSidebarPluginItems));
        SyncPluginSidebarItems();
        NotifySidebarVisibilityChanged();
    }

    public void MoveSidebarSectionStep(string sectionKey, int delta)
    {
        var list = SidebarSectionOrder.ToList();
        var index = list.IndexOf(sectionKey);
        if (index < 0) return;
        var target = index + delta;
        if (target < 0 || target >= list.Count) return;
        var anchor = list[target];
        MoveSidebarSection(sectionKey, anchor, afterAnchor: delta > 0);
    }

    public void MoveSidebarItem(string sectionKey, string sourceItemKey, string anchorItemKey, bool afterAnchor)
    {
        if (string.Equals(sourceItemKey, anchorItemKey, StringComparison.Ordinal)) return;

        switch (sectionKey)
        {
            case "favorites":
                var fav = ReorderKeyList(SidebarFavoritesItemOrder, sourceItemKey, anchorItemKey, afterAnchor);
                if (fav != null)
                {
                    _settingsService?.Set(SidebarFavoritesItemOrderSettingKey, string.Join(",", fav));
                    SidebarFavoritesItemOrder = fav;
                }
                break;
            case "locations":
                var loc = ReorderKeyList(SidebarLocationsItemOrder, sourceItemKey, anchorItemKey, afterAnchor);
                if (loc != null)
                {
                    _settingsService?.Set(SidebarLocationsItemOrderSettingKey, string.Join(",", loc));
                    SidebarLocationsItemOrder = loc;
                }
                break;
            case "ai":
                var ai = ReorderKeyList(SidebarAiItemOrder, sourceItemKey, anchorItemKey, afterAnchor);
                if (ai != null)
                {
                    _settingsService?.Set(SidebarAiItemOrderSettingKey, string.Join(",", ai));
                    SidebarAiItemOrder = ai;
                }
                break;
            case "plugins":
                MovePluginSidebarItem(sourceItemKey, anchorItemKey, afterAnchor);
                break;
        }
    }

    public void MoveSidebarItemStep(string sectionKey, string itemKey, int delta)
    {
        IReadOnlyList<string> list = sectionKey switch
        {
            "favorites" => SidebarFavoritesItemOrder,
            "locations" => SidebarLocationsItemOrder,
            "ai" => SidebarAiItemOrder,
            "plugins" => GetAllPluginSidebarOrderKeys(),
            _ => []
        };
        var index = -1;
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], itemKey, StringComparison.Ordinal)) { index = i; break; }
        }
        if (index < 0) return;
        var target = index + delta;
        if (target < 0 || target >= list.Count) return;
        MoveSidebarItem(sectionKey, itemKey, list[target], afterAnchor: delta > 0);
    }

    private static string[]? ReorderKeyList(IReadOnlyList<string> current, string sourceKey, string anchorKey, bool afterAnchor)
    {
        var list = current.ToList();
        if (!list.Remove(sourceKey)) return null;
        var anchorIndex = list.IndexOf(anchorKey);
        if (anchorIndex < 0) return null;
        var insertIndex = afterAnchor ? anchorIndex + 1 : anchorIndex;
        list.Insert(insertIndex, sourceKey);
        return list.SequenceEqual(current, StringComparer.Ordinal) ? null : list.ToArray();
    }

    public Task PinFolderAtAsync(string path, string displayName, int groupId, int? anchorId, bool afterAnchor)
        => IsBrowseOnly ? Task.CompletedTask : _pinnedFolders.PinFolderAtAsync(path, displayName, groupId, anchorId, afterAnchor);

    public void ResetSidebarDefaults()
    {
        if (_settingsService == null) return;
        _settingsService.Set("sidebar_show_username", true);
        _settingsService.Set("sidebar_show_desktop", true);
        _settingsService.Set("sidebar_show_documents", true);
        _settingsService.Set("sidebar_show_downloads", true);
        _settingsService.Set("sidebar_show_pictures", true);
        _settingsService.Set("sidebar_show_music", true);
        _settingsService.Set(SidebarShowRecentFilesSettingKey, false);
        _settingsService.Set("sidebar_show_macintosh_hd", true);
        _settingsService.Set(SidebarShowICloudSettingKey, !OperatingSystem.IsWindows());
        _settingsService.Set(SidebarShowNetworkSettingKey, true);
        _settingsService.Set("sidebar_show_applications", true);
        _settingsService.Set("sidebar_show_trash", true);
        _settingsService.Set("sidebar_show_git_workspace", true);
        _settingsService.Set(SidebarShowMountsSectionSettingKey, true);
        _settingsService.Set("sidebar_show_ai_people", true);
        _settingsService.Set("sidebar_show_ai_categories", true);
        _settingsService.Set("sidebar_show_ai_locations", true);
        _settingsService.Set("sidebar_show_ai_dates", true);
        _settingsService.Set("sidebar_show_ai_text_search", true);
        _settingsService.Set("sidebar_show_folder_tree_expand_button", true);
        _settingsService.Set(SidebarLayoutModeSettingKey, SidebarLayoutList);
        _settingsService.Set(SidebarHiddenVolumesSettingKey, "");
        _settingsService.Set(SidebarHiddenPluginItemsSettingKey, "");
        _settingsService.Set(SidebarSectionOrderSettingKey, string.Join(",", DefaultSidebarSectionOrder));
        _settingsService.Set(SidebarFavoritesItemOrderSettingKey, string.Join(",", DefaultSidebarFavoritesItemOrder));
        _settingsService.Set(SidebarLocationsItemOrderSettingKey, string.Join(",", DefaultSidebarLocationsItemOrder));
        _settingsService.Set(SidebarAiItemOrderSettingKey, string.Join(",", DefaultSidebarAiItemOrder));
        _settingsService.Set(SidebarPluginItemOrderSettingKey, "");

        LoadSidebarSectionOrder();
        LoadSidebarItemOrdersAndFilters();
        LoadSidebarVisibility();
        NotifySidebarVisibilityChanged();
    }

    internal void SubscribeRecentFilesHistory()
    {
        if (_homeWorkspaceHistory != null || App.Services == null) return;
        _homeWorkspaceHistory = App.Services.GetService(typeof(HomeWorkspaceService)) as HomeWorkspaceService;
        if (_homeWorkspaceHistory == null) return;
        _homeWorkspaceHistory.HistoryChanged += OnHomeUsageHistoryChanged;
        if (ShowSidebarRecentFiles)
        {
            SeedRecentOpenedFilesFromSnapshot(_homeWorkspaceHistory);
            _ = RefreshRecentOpenedFilesAsync();
        }
    }

    private void SeedRecentOpenedFilesFromSnapshot(HomeWorkspaceService service)
    {
        if (RecentOpenedFiles.Count > 0 || !RecentFilesSnapshots.TryGetValue(service, out var cached) || cached.Length == 0)
            return;
        foreach (var item in cached)
            RecentOpenedFiles.Add(item);
        OnPropertyChanged(nameof(VisibleSidebarRecentFilesCount));
        OnPropertyChanged(nameof(ShowSidebarRecentFilesSection));
    }

    internal void UnsubscribeRecentFilesHistory()
    {
        if (_homeWorkspaceHistory == null) return;
        _homeWorkspaceHistory.HistoryChanged -= OnHomeUsageHistoryChanged;
        _homeWorkspaceHistory = null;
    }

    private void OnHomeUsageHistoryChanged(object? sender, EventArgs e)
    {
        if (_disposed || !ShowSidebarRecentFiles) return;
        if (e is HomeHistoryChangedEventArgs { FilesChanged: false }) return;
        _ = RefreshRecentOpenedFilesAsync();
    }

    public async Task RefreshRecentOpenedFilesAsync()
    {
        if (_disposed) return;
        var service = _homeWorkspaceHistory ?? App.Services?.GetService(typeof(HomeWorkspaceService)) as HomeWorkspaceService;
        if (service == null) return;
        try
        {
            var entries = await service.GetUsageAsync(frequent: false, count: 24);
            var files = entries
                .Where(e => !e.IsDirectory && File.Exists(e.Path))
                .Take(8)
                .Select(e => new SidebarRecentFileItem(e.Path, Path.GetFileName(e.Path)))
                .Where(item => !string.IsNullOrWhiteSpace(item.Name))
                .ToArray();

            RecentFilesSnapshots.AddOrUpdate(service, files);

            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed) return;
                var same = RecentOpenedFiles.Count == files.Length
                    && !files.Where((f, i) => !string.Equals(RecentOpenedFiles[i].Path, f.Path, StringComparison.Ordinal)).Any();
                if (!same)
                {
                    RecentOpenedFiles.Clear();
                    foreach (var f in files) RecentOpenedFiles.Add(f);
                }
                OnPropertyChanged(nameof(VisibleSidebarRecentFilesCount));
                OnPropertyChanged(nameof(ShowSidebarRecentFilesSection));
            });
        }
        catch { }
    }

    public async Task OpenRecentFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
        var entry = await _fileService.GetEntryAsync(path);
        if (entry != null)
            await RevealFileAsync(entry);
    }

    internal void RefreshSidebarComputedVisibilityProperties()
    {
        OnPropertyChanged(nameof(LocationsSectionTitle));
        OnPropertyChanged(nameof(VisibleSidebarFavoritesCount));
        OnPropertyChanged(nameof(ShowSidebarFavoritesSection));
        OnPropertyChanged(nameof(ShowSidebarRecentFiles));
        OnPropertyChanged(nameof(VisibleSidebarRecentFilesCount));
        OnPropertyChanged(nameof(ShowSidebarRecentFilesSection));
        OnPropertyChanged(nameof(VisibleLocalDiskCount));
        OnPropertyChanged(nameof(VisibleSidebarLocationsCount));
        OnPropertyChanged(nameof(ShowSidebarLocationsSection));
        OnPropertyChanged(nameof(VisibleSidebarPluginsCount));
        OnPropertyChanged(nameof(ShowSidebarPluginsSection));
        OnPropertyChanged(nameof(VisibleSidebarAiCount));
        OnPropertyChanged(nameof(ShowSidebarAiSection));
        OnPropertyChanged(nameof(ShowSidebarMountsSectionEnabled));
        OnPropertyChanged(nameof(ShowSidebarICloud));
        OnPropertyChanged(nameof(ShowSidebarICloudItem));
        OnPropertyChanged(nameof(ShowSidebarNetwork));
    }
}
