using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.Graphics;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 port of Views/HomeView.axaml + Views/HomeDashboard.axaml + Assets/HomeStyles.axaml:
/// - Single-row header: 38px search box (live OmniboxSuggestion dropdown, clear btn, ⌘K badge) + 38px Customize popover (4 toggles)
/// - Storage &amp; Devices: balanced grid (1 horizontal, 2→2 cols, 3→3 cols, 4→4 cols, 5→3 cols) with 5px blue/amber (≥85%) bar
/// - Workgroups strip: balanced horizontal preset cards (auto-hidden when empty)
/// - Equal-height 50/50 Bento row: 常用目录 (Git pill snug beside name, Open/Pin/Copy hover swap) + 刚刚处理 (全部/下载/编辑)
/// - 收藏与标签: 列表/网格 mini segmented control, colored tag pills toolbar with hairline divider, list rows &amp; Launchpad grid + HomeFolderTransitionView
/// </summary>
public sealed class HomeDashboardView : ReactiveViewComponent
{
    private const string AllTagKey = "__all__";
    private const int CollectionPageSize = 24;
    private const int MaxSuggestions = 12;
    private const int MaxThumbCacheEntries = 256;
    private const int ColdLoadCoalesceMs = 180;
    private const int InitialCollectionMetaLimit = 96;
    private static readonly TimeSpan PeriodicRefreshInterval = TimeSpan.FromSeconds(30);

    private static readonly ConditionalWeakTable<IServiceProvider, HomeSnapshotCache> SnapshotCaches = new();

    private readonly HomeSnapshotCache _snapshotCache;
    private readonly FileListViewModel _fileList;
    private readonly IServiceProvider _services;
    private readonly Action<string> _navigate;
    private readonly Action<string> _openPage;
    private readonly Action? _onOpenScriptEditor;

    private readonly HomeWorkspaceService? _workspace;
    private readonly HomeScriptRunner? _scriptRunner;
    private readonly IFileTagService? _tags;
    private readonly ISettingsService? _settings;
    private readonly IDiskInformationService? _diskInfo;
    private readonly IVolumeMonitorService? _volumes;
    private readonly IPinnedFolderService? _pinned;
    private readonly StartupSnapshotService? _snapshot;
    private readonly IClipboardService? _clipboard;
    private readonly IApplicationLauncherService? _launcher;
    private readonly IThumbnailService? _thumbnails;

    private readonly Action<bool> _themeChanged;
    private readonly Action _folderStyleChanged;
    private readonly Action _languageChanged;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _suggestionCts;
    private readonly ConcurrentDictionary<string, Avalonia.Media.Imaging.Bitmap?> _thumbCache;
    private readonly ConcurrentDictionary<string, byte> _thumbInflight;
    private readonly ConcurrentDictionary<string, byte> _metaInflight = new(StringComparer.Ordinal);
    private int _thumbInvalidateQueued;
    private readonly Ref<Element> _bodyRef = new();
    private float _measuredBodyWidth = 900f;
    private bool _measureQueued;
    private int _collectionVisibleLimit = CollectionPageSize;
    private bool _hasWarmSnapshot;
    private bool _hasDisks;
    private bool _hasFrequentFolders;
    private bool _hasRecent;
    private bool _hasCollections;
    private bool _isInitialLoading;

    // Header search & popovers
    private string _query = "";
    private readonly Ref<Element> _searchInputRef = new();
    private int _searchFocusSeq;
    private bool _showSuggestions;
    private List<OmniboxSuggestion> _suggestions = [];
    private int _selectedSuggestionIndex = -1;
    private bool _showCustomizePopover;
    private bool _showWorkgroupsPopover;
    private readonly Ref<Element> _customizeBtnRef = new();
    private readonly Ref<Element> _workgroupsBtnRef = new();
    private readonly Ref<Element> _suggestionsPopRef = new();
    private readonly Ref<Element> _customizePopRef = new();
    private readonly Ref<Element> _workgroupsPopRef = new();

    public bool HasOpenPopup => _showCustomizePopover || _showWorkgroupsPopover || (_showSuggestions && _suggestions.Count > 0);
    public Action<HomeDashboardView?>? OnBind { get; set; }
    public Action? OnBeforeOpenPopup { get; set; }
    public Func<global::AwAUI.Point, bool>? OnExternalTriggerClick { get; set; }

    public void DismissPopovers()
    {
        if (!HasOpenPopup) return;
        _showCustomizePopover = false;
        _showWorkgroupsPopover = false;
        _showSuggestions = false;
        _selectedSuggestionIndex = -1;
        if (IsMounted) Invalidate();
    }

    public void FocusOmnibox()
    {
        var seq = ++_searchFocusSeq;
        if (TryFocusSearchInput())
            return;
        ScheduleFocusSearchInput(seq, attempt: 0);
    }

    private bool TryFocusSearchInput()
    {
        if (_searchInputRef.Current is not global::AwAUI.UI.InputElement inputEl)
            return false;
        if (!inputEl.IsFocused)
            inputEl.Focus();
        inputEl.SelectAll();
        var hasQuery = !string.IsNullOrEmpty(_query) || !string.IsNullOrEmpty(inputEl.Value);
        return inputEl.IsFocused && (!hasQuery || inputEl.SelectionEnd > inputEl.SelectionStart);
    }

    private void ScheduleFocusSearchInput(int seq, int attempt)
    {
        var priority = attempt == 0 ? DispatcherPriority.Loaded : DispatcherPriority.Background;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _searchFocusSeq != seq) return;
            if (TryFocusSearchInput()) return;
            if (attempt < 5) ScheduleFocusSearchInput(seq, attempt + 1);
        }, priority);
    }

    // Persisted module visibility & view preferences (HomeWorkspaceService)
    private HomeSectionPreferences _prefs = new();

    // Data state
    private IReadOnlyList<DiskInfo> _disks = [];
    private TabGroupPreset[] _presets = [];
    private HashSet<string> _pinnedPaths = new(StringComparer.Ordinal);
    private IReadOnlyList<FrequentFolderDisplay> _frequentFolders = [];
    private HomeInboxFilter _inboxFilter = HomeInboxFilter.All;
    private IReadOnlyList<HomeRecentItem> _recentItems = [];
    private IReadOnlyList<FileTag> _loadedTags = [];
    private Dictionary<string, IReadOnlyList<string>> _tagPaths = new(StringComparer.Ordinal);
    private Dictionary<string, List<FileTag>> _pathTags = new(StringComparer.Ordinal);
    private string[] _allUniqueCollectionPaths = [];
    private Dictionary<string, CollectionItemMeta> _collectionMeta = new(StringComparer.Ordinal);
    private string _activeTagKey = AllTagKey;

    // Hover states
    private string? _hoveredCollectionPath;

    // Launchpad overlay state
    private ExpandedCollectionState? _expandedOverlay;

    // Drag-out / drop-target state & double-open guard
    private readonly FileDragService.DoubleClickTracker _openTracker = new();
    private string? _dragPendingPath;
    private global::AwAUI.Point _dragPendingStart;
    private bool _suppressNextClick;
    private bool _collectionsDropActive;

    // Optional callbacks wired by shell/host to avoid cross-component coupling
    internal Action<TabGroupPreset>? OnApplyPreset { get; set; }
    internal Func<string, bool>? CanRestorePresetFolderOverrideForTests { get; set; }
    public Action? OnManageCollections { get; set; }
    public Action<string, bool>? OnOpenEntry { get; set; }
    public Action<string>? OnOpenInNewTab { get; set; }
    public Action<string>? OnPreviewEntry { get; set; }

    internal Node BuildForTests() => Build();
    internal void ReloadPresetsForTests() => LoadPresets();
    internal void SetWorkgroupsPopoverOpenForTests(bool open) => _showWorkgroupsPopover = open;

    private sealed record FrequentFolderDisplay(string FullPath, string Name, string ParentPath, DateTime LastUsedUtc, string? GitBranch);
    private sealed record ExpandedCollectionState(FileTag? Tag, string Title, string? AccentColor, IReadOnlyList<HomeFolderOverlayItem> Items);
    private sealed record CollectionItemMeta(
        bool IsDirectory,
        string MetaText,
        IReadOnlyList<HomeScriptCommand> ScriptCommands,
        bool IsScript,
        long Size = 0,
        DateTime LastModifiedUtc = default);
    private sealed record CollectionsSnapshot(
        IReadOnlyList<FileTag> Tags,
        Dictionary<string, IReadOnlyList<string>> TagPaths,
        Dictionary<string, List<FileTag>> PathTags,
        string[] AllUniquePaths,
        Dictionary<string, CollectionItemMeta> Meta,
        IReadOnlyList<(string TagName, string FilePath)> Memberships);

    private sealed class HomeSnapshotCache
    {
        private readonly object _gate = new();
        private int _prewarmStarted;
        private int _subscriptionsAttached;
        private bool _diskSnapshotAttempted;
        private IReadOnlyDictionary<string, HomeScriptCommand[]>? _lastCommandsSnapshot;

        public ConcurrentDictionary<string, Avalonia.Media.Imaging.Bitmap?> ThumbCache { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, byte> ThumbInflight { get; } = new(StringComparer.Ordinal);

        public IReadOnlyList<DiskInfo> Disks { get; private set; } = [];
        public bool HasDisks { get; private set; }
        public TabGroupPreset[] Presets { get; private set; } = [];
        public bool HasPresets { get; private set; }
        public HashSet<string> PinnedPaths { get; private set; } = new(StringComparer.Ordinal);
        public IReadOnlyList<FrequentFolderDisplay> FrequentFolders { get; private set; } = [];
        public bool HasFrequentFolders { get; private set; }
        public bool TryGetRecent(HomeInboxFilter filter, out IReadOnlyList<HomeRecentItem> items)
        {
            lock (_gate)
                return _recentByFilter.TryGetValue(filter, out items!);
        }
        private readonly Dictionary<HomeInboxFilter, IReadOnlyList<HomeRecentItem>> _recentByFilter = [];
        public CollectionsSnapshot? Collections { get; private set; }
        public float MeasuredBodyWidth { get; private set; } = 900f;
        public bool HasMeasuredBodyWidth { get; private set; }
        public bool HasWarmSnapshot { get; private set; }
        public bool RestoredFromDiskSnapshot { get; private set; }

        public bool StorageDirty { get; private set; } = true;
        public bool WorkspacesDirty { get; private set; } = true;
        public bool InboxDirty { get; private set; } = true;
        public bool CollectionsDirty { get; private set; } = true;
        public DateTime LastStorageLoadedUtc { get; private set; }
        public DateTime LastInboxLoadedUtc { get; private set; }

        public bool TryBeginPrewarm() => Interlocked.CompareExchange(ref _prewarmStarted, 1, 0) == 0;

        public void EnsureDirtySubscriptions(
            HomeWorkspaceService? workspace,
            IFileTagService? tags,
            IVolumeMonitorService? volumes,
            IPinnedFolderService? pinned,
            ISettingsService? settings)
        {
            if (Interlocked.CompareExchange(ref _subscriptionsAttached, 1, 0) != 0)
                return;
            if (workspace != null)
            {
                _lastCommandsSnapshot = workspace.GetAllCommandsSnapshot();
                workspace.HistoryChanged += (_, e) =>
                {
                    var args = e as HomeHistoryChangedEventArgs;
                    lock (_gate)
                    {
                        if (args == null || args.FoldersChanged) WorkspacesDirty = true;
                        if (args == null || args.FilesChanged)
                        {
                            InboxDirty = true;
                            _recentByFilter.Clear();
                        }
                    }
                };
                workspace.PreferencesChanged += (_, _) =>
                {
                    var latest = workspace.GetAllCommandsSnapshot();
                    lock (_gate)
                    {
                        if (!ReferenceEquals(latest, _lastCommandsSnapshot))
                        {
                            _lastCommandsSnapshot = latest;
                            CollectionsDirty = true;
                        }
                    }
                };
            }
            if (tags != null)
                tags.TagsChanged += (_, _) => { lock (_gate) CollectionsDirty = true; };
            if (volumes != null)
                volumes.VolumesChanged += () => { lock (_gate) StorageDirty = true; };
            if (pinned != null)
                pinned.Changed += (_, _) => { lock (_gate) WorkspacesDirty = true; };
            if (settings != null)
            {
                settings.SettingChanged += key =>
                {
                    if (key == TabGroupPresets.SettingKey)
                        lock (_gate) WorkspacesDirty = true;
                };
            }
        }

        public bool TryRestoreFromStartupSnapshot(
            StartupSnapshotService? snapshotService,
            HomeWorkspaceService? workspace,
            string homeDir)
        {
            if (snapshotService == null) return false;
            lock (_gate)
            {
                if (HasWarmSnapshot || _diskSnapshotAttempted)
                    return RestoredFromDiskSnapshot;
                _diskSnapshotAttempted = true;
            }

            StartupSnapshot? snap;
            try { snap = snapshotService.GetSnapshot(); }
            catch { snap = null; }
            if (snap == null) return false;

            var commandsMap = workspace?.GetAllCommandsSnapshot();
            var restoredAny = false;

            IReadOnlyList<DiskInfo>? disks = null;
            if (snap.Disks.Length > 0)
            {
                disks = snap.Disks.Where(d => !string.IsNullOrWhiteSpace(d.Path)).Take(6).ToArray();
                if (disks.Count > 0) restoredAny = true;
                else disks = null;
            }

            TabGroupPreset[]? presets = null;
            if (snap.Presets.Length > 0)
            {
                presets = snap.Presets.Take(6).ToArray();
                restoredAny = true;
            }

            IReadOnlyList<FrequentFolderDisplay>? frequent = null;
            if (snap.FrequentFolders.Length > 0)
            {
                frequent = snap.FrequentFolders.Take(5).Select(row =>
                {
                    var entry = row.Entry.ToEntry();
                    var name = InterfaceLocationNames.Get(entry.FullPath, homeDir) ?? entry.Name;
                    if (string.IsNullOrEmpty(name)) name = entry.FullPath;
                    var parent = HomePathFormatting.FormatParentPath(entry.FullPath, homeDir);
                    return new FrequentFolderDisplay(entry.FullPath, name, parent, row.LastUsedUtc, row.GitBranch);
                }).ToArray();
                restoredAny = true;
            }

            IReadOnlyList<HomeRecentItem>? inbox = null;
            if (snap.InboxItems.Length > 0)
            {
                inbox = snap.InboxItems.Take(5).Select(row =>
                    new HomeRecentItem(
                        row.Entry.FullPath,
                        row.Entry.IsDirectory,
                        row.TimestampUtc,
                        row.IsFromDownloads,
                        row.IsRecorded)).ToArray();
                restoredAny = true;
            }

            CollectionsSnapshot? collections = null;
            if (snap.CollectionTags.Length > 0 || snap.CollectionMemberships.Length > 0)
            {
                var memberships = snap.CollectionMemberships
                    .Select(m => (m.TagName, m.FilePath))
                    .ToArray();
                var meta = new Dictionary<string, CollectionItemMeta>(snap.CollectionEntries.Length, StringComparer.Ordinal);
                foreach (var entry in snap.CollectionEntries)
                    meta[entry.FullPath] = BuildCollectionItemMetaFromSnapshot(entry, commandsMap);
                collections = BuildCollectionsSnapshot(snap.CollectionTags, memberships, meta);
                restoredAny = true;
            }

            if (!restoredAny) return false;

            lock (_gate)
            {
                if (HasWarmSnapshot) return RestoredFromDiskSnapshot;
                if (disks != null)
                {
                    Disks = disks;
                    HasDisks = true;
                }
                if (presets != null)
                {
                    Presets = presets;
                    HasPresets = true;
                }
                if (frequent != null)
                {
                    FrequentFolders = frequent;
                    HasFrequentFolders = true;
                }
                if (inbox != null)
                {
                    _recentByFilter[HomeInboxFilter.All] = inbox;
                }
                if (collections != null)
                {
                    Collections = collections;
                }
                HasWarmSnapshot = true;
                RestoredFromDiskSnapshot = true;
            }
            return true;
        }

        public void SetDisks(IReadOnlyList<DiskInfo> disks, bool isLive = true)
        {
            lock (_gate)
            {
                Disks = disks;
                HasDisks = true;
                HasWarmSnapshot = true;
                if (isLive)
                {
                    StorageDirty = false;
                    LastStorageLoadedUtc = DateTime.UtcNow;
                }
            }
        }

        public void SetPresets(TabGroupPreset[] presets)
        {
            lock (_gate)
            {
                Presets = presets;
                HasPresets = true;
            }
        }

        public void SetFrequentFolders(HashSet<string> pinnedPaths, IReadOnlyList<FrequentFolderDisplay> rows, bool isLive = true)
        {
            lock (_gate)
            {
                PinnedPaths = pinnedPaths;
                FrequentFolders = rows;
                HasFrequentFolders = true;
                HasWarmSnapshot = true;
                if (isLive)
                    WorkspacesDirty = false;
            }
        }

        public void SetRecent(HomeInboxFilter filter, IReadOnlyList<HomeRecentItem> items, bool isLive = true)
        {
            lock (_gate)
            {
                _recentByFilter[filter] = items;
                HasWarmSnapshot = true;
                if (isLive && filter == HomeInboxFilter.All)
                {
                    InboxDirty = false;
                    LastInboxLoadedUtc = DateTime.UtcNow;
                }
            }
        }

        public void ClearRecentFiltersExcept(HomeInboxFilter keep)
        {
            lock (_gate)
            {
                if (_recentByFilter.Count <= 1) return;
                if (_recentByFilter.TryGetValue(keep, out var kept))
                {
                    _recentByFilter.Clear();
                    _recentByFilter[keep] = kept;
                }
                else
                {
                    _recentByFilter.Clear();
                }
            }
        }

        public void SetCollections(CollectionsSnapshot snapshot, bool isLive = true)
        {
            lock (_gate)
            {
                Collections = snapshot;
                HasWarmSnapshot = true;
                if (isLive)
                    CollectionsDirty = false;
            }
        }

        public void ClearRestoredFromDiskFlag()
        {
            lock (_gate)
                RestoredFromDiskSnapshot = false;
        }

        public void MarkStorageDirty() { lock (_gate) StorageDirty = true; }
        public void MarkWorkspacesDirty() { lock (_gate) WorkspacesDirty = true; }
        public void MarkInboxDirty() { lock (_gate) InboxDirty = true; }
        public void MarkCollectionsDirty() { lock (_gate) CollectionsDirty = true; }

        public void MergeCollectionMeta(IReadOnlyDictionary<string, CollectionItemMeta> updates)
        {
            if (updates.Count == 0) return;
            lock (_gate)
            {
                if (Collections == null) return;
                var merged = new Dictionary<string, CollectionItemMeta>(Collections.Meta, StringComparer.Ordinal);
                foreach (var kv in updates)
                    merged[kv.Key] = kv.Value;
                Collections = Collections with { Meta = merged };
            }
        }

        public void SetMeasuredBodyWidth(float width)
        {
            lock (_gate)
            {
                MeasuredBodyWidth = width;
                HasMeasuredBodyWidth = true;
            }
        }

        public (bool NeedStorage, bool NeedWorkspaces, bool NeedInbox, bool NeedCollections) GetDirtyFlags(
            HomeSectionPreferences prefs,
            HomeInboxFilter inboxFilter,
            bool hasDiskInfo,
            bool hasWorkspaceOrPinned,
            bool hasWorkspace,
            bool hasTags)
        {
            var now = DateTime.UtcNow;
            lock (_gate)
            {
                var needStorage = prefs.ShowStorage && hasDiskInfo
                    && (StorageDirty || now - LastStorageLoadedUtc > PeriodicRefreshInterval);
                var needWorkspaces = prefs.ShowWorkspaces && hasWorkspaceOrPinned
                    && (WorkspacesDirty || !HasFrequentFolders);
                var hasRecentForFilter = _recentByFilter.ContainsKey(inboxFilter);
                var needInbox = prefs.ShowInbox && hasWorkspace
                    && (InboxDirty || !hasRecentForFilter || now - LastInboxLoadedUtc > PeriodicRefreshInterval);
                var needCollections = prefs.ShowCollections && hasTags
                    && (CollectionsDirty || Collections == null);
                return (needStorage, needWorkspaces, needInbox, needCollections);
            }
        }

        public HomeSnapshotCopy Capture(HomeInboxFilter filter)
        {
            lock (_gate)
            {
                _recentByFilter.TryGetValue(filter, out var recent);
                return new HomeSnapshotCopy(
                    HasWarmSnapshot,
                    RestoredFromDiskSnapshot,
                    HasDisks, Disks,
                    HasPresets, Presets,
                    HasFrequentFolders, new HashSet<string>(PinnedPaths, StringComparer.Ordinal), FrequentFolders,
                    recent != null, recent ?? [],
                    Collections,
                    HasMeasuredBodyWidth, MeasuredBodyWidth);
            }
        }
    }

    private sealed record HomeSnapshotCopy(
        bool HasWarmSnapshot,
        bool RestoredFromDiskSnapshot,
        bool HasDisks,
        IReadOnlyList<DiskInfo> Disks,
        bool HasPresets,
        TabGroupPreset[] Presets,
        bool HasFrequentFolders,
        HashSet<string> PinnedPaths,
        IReadOnlyList<FrequentFolderDisplay> FrequentFolders,
        bool HasRecent,
        IReadOnlyList<HomeRecentItem> RecentItems,
        CollectionsSnapshot? Collections,
        bool HasMeasuredBodyWidth,
        float MeasuredBodyWidth);

    private static HomeSnapshotCache GetOrCreateCache(IServiceProvider services)
        => SnapshotCaches.GetValue(services, static _ => new HomeSnapshotCache());

    public static void Prewarm(IServiceProvider services, FileListViewModel? fileList = null)
    {
        if (services == null) return;
        var cache = GetOrCreateCache(services);
        if (!cache.TryBeginPrewarm()) return;

        var workspace = services.GetService<HomeWorkspaceService>();
        var tags = services.GetService<IFileTagService>();
        var settings = services.GetService<ISettingsService>();
        var diskInfo = services.GetService<IDiskInformationService>();
        var volumes = services.GetService<IVolumeMonitorService>();
        var pinned = services.GetService<IPinnedFolderService>();
        var snapshot = services.GetService<StartupSnapshotService>();
        var thumbnails = services.GetService<IThumbnailService>();
        var homeDir = !string.IsNullOrWhiteSpace(fileList?.HomeDirectory) ? fileList.HomeDirectory : RuntimePaths.HomeDirectory;

        cache.EnsureDirtySubscriptions(workspace, tags, volumes, pinned, settings);
        cache.TryRestoreFromStartupSnapshot(snapshot, workspace, homeDir);

        FireAndForget(PrewarmCoreAsync(cache, workspace, tags, settings, diskInfo, pinned, snapshot, thumbnails, homeDir), "HomeDashboard.Prewarm");
    }

    private static async Task PrewarmCoreAsync(
        HomeSnapshotCache cache,
        HomeWorkspaceService? workspace,
        IFileTagService? tags,
        ISettingsService? settings,
        IDiskInformationService? diskInfo,
        IPinnedFolderService? pinned,
        StartupSnapshotService? snapshotService,
        IThumbnailService? thumbnails,
        string homeDir)
    {
        var presets = ReadPresets(settings);
        cache.SetPresets(presets);

        var tasks = new List<Task>(4);
        if (diskInfo != null)
        {
            tasks.Add(Task.Run(async () =>
            {
                var disks = await FetchDisksCoreAsync(diskInfo, CancellationToken.None).ConfigureAwait(false);
                if (disks != null)
                {
                    cache.SetDisks(disks);
                    PersistDisksSnapshot(snapshotService, disks);
                }
            }));
        }
        if (workspace != null || pinned != null)
        {
            tasks.Add(Task.Run(async () =>
            {
                var result = await FetchFrequentFoldersCoreAsync(workspace, pinned, homeDir, CancellationToken.None).ConfigureAwait(false);
                if (result != null)
                {
                    cache.SetFrequentFolders(result.Value.PinnedPaths, result.Value.Rows);
                    PersistWorkspacesSnapshot(snapshotService, presets, result.Value.Rows);
                }
            }));
        }
        if (workspace != null)
        {
            tasks.Add(Task.Run(async () =>
            {
                var recent = await FetchRecentFilesCoreAsync(workspace, homeDir, HomeInboxFilter.All, CancellationToken.None).ConfigureAwait(false);
                if (recent != null)
                {
                    cache.SetRecent(HomeInboxFilter.All, recent);
                    PersistInboxSnapshot(snapshotService, recent);
                    PrewarmThumbnails(cache, thumbnails, recent.Select(r => r.Path));
                }
            }));
        }
        if (tags != null)
        {
            tasks.Add(Task.Run(async () =>
            {
                var snapshot = await FetchCollectionsCoreAsync(tags, workspace, InitialCollectionMetaLimit, CancellationToken.None).ConfigureAwait(false);
                if (snapshot != null)
                {
                    cache.SetCollections(snapshot);
                    PersistCollectionsSnapshot(snapshotService, snapshot);
                    PrewarmThumbnails(cache, thumbnails, snapshot.AllUniquePaths.Take(CollectionPageSize));
                }
            }));
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
        cache.ClearRestoredFromDiskFlag();
    }

    private static void PrewarmThumbnails(HomeSnapshotCache cache, IThumbnailService? thumbnails, IEnumerable<string> paths)
    {
        if (thumbnails == null) return;
        foreach (var path in paths)
        {
            if (cache.ThumbCache.ContainsKey(path)) continue;
            if (!CanRequestHomeThumbnail(thumbnails, path)) continue;
            if (!cache.ThumbInflight.TryAdd(path, 1)) continue;
            FireAndForget(LoadThumbnailIntoCacheAsync(cache, thumbnails, path, onLoaded: null), "HomePrewarmThumb");
        }
    }

    public HomeDashboardView(
        FileListViewModel fileList,
        IServiceProvider services,
        Action<string> navigate,
        Action<string> openPage)
        : this(fileList, services, navigate, openPage, onOpenScriptEditor: null)
    {
    }

    public HomeDashboardView(
        FileListViewModel fileList,
        IServiceProvider services,
        Action<string> navigate,
        Action<string> openPage,
        Action? onOpenScriptEditor = null)
    {
        _fileList = fileList;
        _services = services;
        _navigate = navigate;
        _openPage = openPage;
        _onOpenScriptEditor = onOpenScriptEditor;

        _workspace = services.GetService<HomeWorkspaceService>();
        _scriptRunner = services.GetService<HomeScriptRunner>();
        _tags = services.GetService<IFileTagService>();
        _settings = services.GetService<ISettingsService>();
        _diskInfo = services.GetService<IDiskInformationService>();
        _volumes = services.GetService<IVolumeMonitorService>();
        _pinned = services.GetService<IPinnedFolderService>();
        _snapshot = services.GetService<StartupSnapshotService>();
        _clipboard = services.GetService<IClipboardService>();
        _launcher = services.GetService<IApplicationLauncherService>();
        _thumbnails = services.GetService<IThumbnailService>();

        _snapshotCache = GetOrCreateCache(services);
        _snapshotCache.EnsureDirtySubscriptions(_workspace, _tags, _volumes, _pinned, _settings);
        _snapshotCache.TryRestoreFromStartupSnapshot(_snapshot, _workspace, ResolveHomeDir());
        _thumbCache = _snapshotCache.ThumbCache;
        _thumbInflight = _snapshotCache.ThumbInflight;

        _themeChanged = _ => Invalidate();
        _folderStyleChanged = () => Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
        _languageChanged = () => Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
        ReadPreferences();
        HydrateFromCache();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is HomeDashboardView next && ReferenceEquals(_fileList, next._fileList) && ReferenceEquals(_services, next._services);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is HomeDashboardView next && ReferenceEquals(_fileList, next._fileList) && ReferenceEquals(_services, next._services);

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not HomeDashboardView next) return;
        OnBind = next.OnBind;
        OnBeforeOpenPopup = next.OnBeforeOpenPopup;
        OnExternalTriggerClick = next.OnExternalTriggerClick;
        OnApplyPreset = next.OnApplyPreset;
        OnManageCollections = next.OnManageCollections;
        OnOpenEntry = next.OnOpenEntry;
        OnOpenInNewTab = next.OnOpenInNewTab;
        OnPreviewEntry = next.OnPreviewEntry;
        if (IsMounted) OnBind?.Invoke(this);
    }

    protected override void OnMount()
    {
        base.OnMount();
        OnBind?.Invoke(this);
        ThemeStylesheet.Changed += _themeChanged;
        SvgIconCache.FolderStyleChanged += _folderStyleChanged;
        if (LocalizationService.Current != null)
            LocalizationService.Current.LanguageChanged += _languageChanged;
        if (_workspace != null)
        {
            _workspace.HistoryChanged += OnWorkspaceHistoryChanged;
            _workspace.PreferencesChanged += OnWorkspacePreferencesChanged;
        }
        if (_tags != null) _tags.TagsChanged += OnTagsChanged;
        if (_volumes != null) _volumes.VolumesChanged += OnVolumesChanged;
        if (_pinned != null) _pinned.Changed += OnPinnedChanged;
        if (_settings != null) _settings.SettingChanged += OnSettingChanged;

        ReadPreferences();
        HydrateFromCache();
        if (_snapshotCache.RestoredFromDiskSnapshot)
        {
            // Legacy Avalonia fast-path: paint frame 0 from StartupSnapshot immediately,
            // then reconcile dirty slices after the initial frame settles.
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted) return;
                RefreshDirty();
            }, DispatcherPriority.Background);
        }
        else if (!_hasWarmSnapshot)
        {
            ReloadAll(isColdInitial: true);
        }
        else
        {
            RefreshDirty();
        }
        QueueMeasureBodyWidth();
    }

    protected override void OnUnmount()
    {
        _searchFocusSeq++;
        OnBind?.Invoke(null);
        ThemeStylesheet.Changed -= _themeChanged;
        SvgIconCache.FolderStyleChanged -= _folderStyleChanged;
        if (LocalizationService.Current != null)
            LocalizationService.Current.LanguageChanged -= _languageChanged;
        if (_workspace != null)
        {
            _workspace.HistoryChanged -= OnWorkspaceHistoryChanged;
            _workspace.PreferencesChanged -= OnWorkspacePreferencesChanged;
        }
        if (_tags != null) _tags.TagsChanged -= OnTagsChanged;
        if (_volumes != null) _volumes.VolumesChanged -= OnVolumesChanged;
        if (_pinned != null) _pinned.Changed -= OnPinnedChanged;
        if (_settings != null) _settings.SettingChanged -= OnSettingChanged;

        CancelCts(ref _loadCts);
        CancelCts(ref _suggestionCts);
        base.OnUnmount();
    }

    private void QueueMeasureBodyWidth()
    {
        if (_measureQueued) return;
        _measureQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _measureQueued = false;
            if (!IsMounted) return;
            var rect = _bodyRef.Current?.GetBoundingClientRect();
            if (rect is { Width: > 60f } r)
            {
                var contentW = MathF.Max(200f, r.Width - 48f);
                if (MathF.Abs(contentW - _measuredBodyWidth) > 8f)
                {
                    _measuredBodyWidth = contentW;
                    _snapshotCache.SetMeasuredBodyWidth(contentW);
                    Invalidate();
                }
                else if (!_snapshotCache.HasMeasuredBodyWidth)
                {
                    _snapshotCache.SetMeasuredBodyWidth(contentW);
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    private static string LocFmt(string key, string fallback, params object[] args)
    {
        var text = LocalizationText.Get(key, args);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? string.Format(fallback, args)
            : text;
    }

    private static void CancelCts(ref CancellationTokenSource? cts)
    {
        if (cts == null) return;
        cts.Cancel();
        cts.Dispose();
        cts = null;
    }

    private static void FireAndForget(Task? task, string? context = null)
    {
        if (task == null) return;
        GC.KeepAlive(ObserveAsync(task, context));
    }

    private static async Task ObserveAsync(Task task, string? context)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var tag = string.IsNullOrWhiteSpace(context) ? "HomeDashboard" : context;
            Console.Error.WriteLine($"[{tag}] {ex.Message}");
        }
    }

    private void OnWorkspaceHistoryChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            var args = e as HomeHistoryChangedEventArgs;
            if (args == null || args.FoldersChanged)
            {
                _snapshotCache.MarkWorkspacesDirty();
                FireAndForget(LoadFrequentFoldersAsync(CancellationToken.None));
            }
            if (args == null || args.FilesChanged)
            {
                _snapshotCache.MarkInboxDirty();
                _snapshotCache.ClearRecentFiltersExcept(_inboxFilter);
                FireAndForget(LoadRecentFilesAsync(CancellationToken.None));
            }
        });

    private void OnWorkspacePreferencesChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            ReadPreferences();
            Invalidate();
            var (_, _, _, needCollections) = _snapshotCache.GetDirtyFlags(
                _prefs, _inboxFilter, _diskInfo != null, _workspace != null || _pinned != null, _workspace != null, _tags != null);
            if (needCollections)
                FireAndForget(LoadCollectionsAsync(CancellationToken.None));
        });

    private void OnTagsChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            _snapshotCache.MarkCollectionsDirty();
            if (IsMounted) FireAndForget(LoadCollectionsAsync(CancellationToken.None));
        });

    private void OnVolumesChanged()
        => Dispatcher.UIThread.Post(() =>
        {
            _snapshotCache.MarkStorageDirty();
            if (IsMounted) FireAndForget(LoadDisksAsync(CancellationToken.None));
        });

    private void OnPinnedChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            _snapshotCache.MarkWorkspacesDirty();
            if (IsMounted) FireAndForget(LoadFrequentFoldersAsync(CancellationToken.None));
        });

    private void OnSettingChanged(string key)
    {
        if (key == TabGroupPresets.SettingKey)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _snapshotCache.MarkWorkspacesDirty();
                if (!IsMounted) return;
                if (LoadPresets())
                {
                    PersistWorkspacesSnapshot(_snapshot, _presets, _frequentFolders);
                    Invalidate();
                }
            });
        }
    }

    private void ReadPreferences()
    {
        if (_workspace != null)
            _prefs = _workspace.GetSectionPreferences().Normalize();
    }

    private void SaveSectionPrefs(HomeSectionPreferences next)
    {
        _prefs = next.Normalize();
        _workspace?.SaveSectionPreferences(_prefs);
        _snapshot?.Update(current => current with { HomePreferences = _prefs });
        Invalidate();
    }

    private void HydrateFromCache()
    {
        var snap = _snapshotCache.Capture(_inboxFilter);
        _hasWarmSnapshot = snap.HasWarmSnapshot;
        if (snap.HasMeasuredBodyWidth)
            _measuredBodyWidth = snap.MeasuredBodyWidth;

        if (snap.HasPresets)
            _presets = snap.Presets;
        else
            LoadPresets();

        if (snap.HasDisks)
        {
            _disks = snap.Disks;
            _hasDisks = true;
        }
        if (snap.HasFrequentFolders)
        {
            _pinnedPaths = snap.PinnedPaths;
            _frequentFolders = snap.FrequentFolders;
            _hasFrequentFolders = true;
        }
        if (snap.HasRecent)
        {
            _recentItems = snap.RecentItems;
            _hasRecent = true;
        }
        if (snap.Collections != null)
        {
            _loadedTags = snap.Collections.Tags;
            _tagPaths = snap.Collections.TagPaths;
            _pathTags = snap.Collections.PathTags;
            _allUniqueCollectionPaths = snap.Collections.AllUniquePaths;
            _collectionMeta = snap.Collections.Meta;
            _hasCollections = true;
            if (_activeTagKey != AllTagKey && !_tagPaths.ContainsKey(_activeTagKey))
                _activeTagKey = AllTagKey;
        }
    }

    private void RefreshDirty()
    {
        var (needStorage, needWorkspaces, needInbox, needCollections) = _snapshotCache.GetDirtyFlags(
            _prefs, _inboxFilter, _diskInfo != null, _workspace != null || _pinned != null, _workspace != null, _tags != null);

        _snapshotCache.ClearRestoredFromDiskFlag();

        var presetsChanged = needWorkspaces && LoadPresets();
        if (presetsChanged && IsMounted)
            Invalidate();

        if (!needStorage && !needWorkspaces && !needInbox && !needCollections)
            return;

        CancelCts(ref _loadCts);
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        if (needStorage) FireAndForget(LoadDisksAsync(ct));
        if (needWorkspaces) FireAndForget(LoadFrequentFoldersAsync(ct));
        if (needInbox) FireAndForget(LoadRecentFilesAsync(ct));
        if (needCollections) FireAndForget(LoadCollectionsAsync(ct));
    }

    private void ReloadAll(bool isColdInitial = false)
    {
        CancelCts(ref _loadCts);
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        var presetsChanged = LoadPresets();

        if (isColdInitial && (_diskInfo != null || _workspace != null || _pinned != null || _tags != null))
        {
            _isInitialLoading = true;
            FireAndForget(LoadInitialBatchAsync(ct), "HomeDashboard.InitialLoad");
            return;
        }

        if (presetsChanged && IsMounted)
            Invalidate();
        FireAndForget(LoadDisksAsync(ct));
        FireAndForget(LoadFrequentFoldersAsync(ct));
        FireAndForget(LoadRecentFilesAsync(ct));
        FireAndForget(LoadCollectionsAsync(ct));
    }

    private async Task LoadInitialBatchAsync(CancellationToken ct)
    {
        var homeDir = ResolveHomeDir();
        var inboxFilter = _inboxFilter;
        var disksTask = _diskInfo != null ? FetchDisksCoreAsync(_diskInfo, ct) : Task.FromResult<IReadOnlyList<DiskInfo>?>(null);
        var freqTask = (_workspace != null || _pinned != null)
            ? FetchFrequentFoldersCoreAsync(_workspace, _pinned, homeDir, ct)
            : Task.FromResult<(HashSet<string> PinnedPaths, IReadOnlyList<FrequentFolderDisplay> Rows)?>(null);
        var recentTask = _workspace != null
            ? FetchRecentFilesCoreAsync(_workspace, homeDir, inboxFilter, ct)
            : Task.FromResult<IReadOnlyList<HomeRecentItem>?>(null);
        var collectionsTask = _tags != null
            ? FetchCollectionsCoreAsync(_tags, _workspace, Math.Max(InitialCollectionMetaLimit, _collectionVisibleLimit), ct)
            : Task.FromResult<CollectionsSnapshot?>(null);

        var allTasks = Task.WhenAll(disksTask, freqTask, recentTask, collectionsTask);
        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var completed = await Task.WhenAny(allTasks, Task.Delay(ColdLoadCoalesceMs, deadlineCts.Token)).ConfigureAwait(false);
        deadlineCts.Cancel();
        if (ct.IsCancellationRequested) return;

        IReadOnlyList<DiskInfo>? disks = disksTask.IsCompletedSuccessfully ? disksTask.Result : null;
        (HashSet<string> PinnedPaths, IReadOnlyList<FrequentFolderDisplay> Rows)? freq = freqTask.IsCompletedSuccessfully ? freqTask.Result : null;
        IReadOnlyList<HomeRecentItem>? recent = recentTask.IsCompletedSuccessfully ? recentTask.Result : null;
        CollectionsSnapshot? collections = collectionsTask.IsCompletedSuccessfully ? collectionsTask.Result : null;

        if (disks != null) { _snapshotCache.SetDisks(disks); PersistDisksSnapshot(_snapshot, disks); }
        if (freq != null) { _snapshotCache.SetFrequentFolders(freq.Value.PinnedPaths, freq.Value.Rows); PersistWorkspacesSnapshot(_snapshot, _presets, freq.Value.Rows); }
        if (recent != null)
        {
            _snapshotCache.SetRecent(inboxFilter, recent);
            if (inboxFilter == HomeInboxFilter.All) PersistInboxSnapshot(_snapshot, recent);
        }
        if (collections != null) { _snapshotCache.SetCollections(collections); PersistCollectionsSnapshot(_snapshot, collections); }

        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || ct.IsCancellationRequested) return;
            var changed = false;
            if (disks != null) changed |= ApplyDisks(disks);
            if (freq != null) changed |= ApplyFrequentFolders(freq.Value.PinnedPaths, freq.Value.Rows);
            if (recent != null && inboxFilter == _inboxFilter) changed |= ApplyRecentFiles(recent);
            if (collections != null) changed |= ApplyCollections(collections);
            _hasWarmSnapshot = _hasWarmSnapshot || disks != null || freq != null || recent != null || collections != null;
            if (completed == allTasks)
            {
                _isInitialLoading = false;
                changed = true;
            }
            else if (changed)
            {
                _isInitialLoading = false;
            }
            if (changed) Invalidate();
        });

        if (completed != allTasks)
        {
            if (!disksTask.IsCompleted)
                FireAndForget(CommitLateSliceAsync(disksTask, ct, d => { _snapshotCache.SetDisks(d); return ApplyDisks(d); }), "HomeDashboard.LateDisks");
            if (!freqTask.IsCompleted)
                FireAndForget(CommitLateSliceAsync(freqTask, ct, f => { _snapshotCache.SetFrequentFolders(f!.Value.PinnedPaths, f.Value.Rows); return ApplyFrequentFolders(f.Value.PinnedPaths, f.Value.Rows); }), "HomeDashboard.LateFrequent");
            if (!recentTask.IsCompleted)
                FireAndForget(CommitLateSliceAsync(recentTask, ct, r => { _snapshotCache.SetRecent(inboxFilter, r); return inboxFilter == _inboxFilter && ApplyRecentFiles(r); }), "HomeDashboard.LateRecent");
            if (!collectionsTask.IsCompleted)
                FireAndForget(CommitLateSliceAsync(collectionsTask, ct, c => { _snapshotCache.SetCollections(c); return ApplyCollections(c); }), "HomeDashboard.LateCollections");
            try
            {
                await allTasks.ConfigureAwait(false);
            }
            catch { }
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || ct.IsCancellationRequested) return;
                if (_isInitialLoading)
                {
                    _isInitialLoading = false;
                    Invalidate();
                }
            });
        }
    }

    private async Task CommitLateSliceAsync<T>(Task<T?> task, CancellationToken ct, Func<T, bool> apply)
    {
        T? value;
        try { value = await task.ConfigureAwait(false); }
        catch { return; }
        if (value == null || ct.IsCancellationRequested) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || ct.IsCancellationRequested) return;
            var changed = apply(value);
            _hasWarmSnapshot = true;
            if (changed) Invalidate();
        });
    }

    private static TabGroupPreset[] ReadPresets(ISettingsService? settings)
    {
        try
        {
            return settings != null ? TabGroupPresets.Read(settings).Take(6).ToArray() : [];
        }
        catch
        {
            return [];
        }
    }

    private bool LoadPresets()
    {
        var next = ReadPresets(_settings);
        _snapshotCache.SetPresets(next);
        if (PresetsEqual(_presets, next)) return false;
        _presets = next;
        return true;
    }

    private static bool PresetsEqual(TabGroupPreset[] a, TabGroupPreset[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i].Id != b[i].Id
                || !string.Equals(a[i].Name, b[i].Name, StringComparison.Ordinal)
                || !a[i].Session.Paths.SequenceEqual(b[i].Session.Paths, StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    private static async Task<IReadOnlyList<DiskInfo>?> FetchDisksCoreAsync(IDiskInformationService diskInfo, CancellationToken ct)
    {
        try
        {
            var disks = await Task.Run(() => diskInfo.GetLocalDisksAsync(ct), ct).ConfigureAwait(false);
            return disks.Where(d => !string.IsNullOrWhiteSpace(d.Path)).Take(6).ToArray();
        }
        catch
        {
            return null;
        }
    }

    private bool ApplyDisks(IReadOnlyList<DiskInfo> bounded)
    {
        var wasHas = _hasDisks;
        _hasDisks = true;
        if (wasHas && _disks.SequenceEqual(bounded))
            return false;
        _disks = bounded;
        return true;
    }

    private async Task LoadDisksAsync(CancellationToken ct)
    {
        if (_diskInfo == null) return;
        var bounded = await FetchDisksCoreAsync(_diskInfo, ct).ConfigureAwait(false);
        if (bounded == null || ct.IsCancellationRequested) return;
        _snapshotCache.SetDisks(bounded);
        PersistDisksSnapshot(_snapshot, bounded);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || ct.IsCancellationRequested) return;
            if (ApplyDisks(bounded))
                Invalidate();
        });
    }

    private static async Task<(HashSet<string> PinnedPaths, IReadOnlyList<FrequentFolderDisplay> Rows)?> FetchFrequentFoldersCoreAsync(
        HomeWorkspaceService? workspace,
        IPinnedFolderService? pinned,
        string homeDir,
        CancellationToken ct)
    {
        try
        {
            var pinnedPaths = new HashSet<string>(StringComparer.Ordinal);
            IReadOnlyList<PinnedFolder>? pins = null;
            if (pinned != null)
            {
                pins = await pinned.GetAllAsync().ConfigureAwait(false);
                foreach (var p in pins)
                {
                    if (!string.IsNullOrEmpty(p.FolderPath))
                        pinnedPaths.Add(p.FolderPath);
                }
            }

            IReadOnlyList<FrequentFolderDisplay> rows;
            if (workspace != null)
            {
                var freq = await workspace.GetFrequentFoldersAsync(homeDir, pinnedPaths, count: 5, ct).ConfigureAwait(false);
                rows = freq.Select(f =>
                {
                    var name = InterfaceLocationNames.Get(f.Path, homeDir)
                        ?? Path.GetFileName(f.Path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    if (string.IsNullOrEmpty(name)) name = f.Path;
                    var parent = HomePathFormatting.FormatParentPath(f.Path, homeDir);
                    var branch = FindGitBranchName(f.Path);
                    return new FrequentFolderDisplay(f.Path, name, parent, f.LastUsedUtc, branch);
                }).ToArray();
            }
            else
            {
                rows = [];
            }

            if (rows.Count == 0 && pins is { Count: > 0 })
            {
                rows = pins.Take(5).Select(p =>
                    new FrequentFolderDisplay(
                        p.FolderPath,
                        InterfaceLocationNames.Get(p.FolderPath, homeDir) ?? p.DisplayName,
                        HomePathFormatting.FormatParentPath(p.FolderPath, homeDir),
                        default,
                        FindGitBranchName(p.FolderPath))).ToArray();
            }

            return (pinnedPaths, rows);
        }
        catch
        {
            return null;
        }
    }

    private bool ApplyFrequentFolders(HashSet<string> pinnedPaths, IReadOnlyList<FrequentFolderDisplay> rows)
    {
        var wasHas = _hasFrequentFolders;
        _hasFrequentFolders = true;
        var pinsSame = _pinnedPaths.SetEquals(pinnedPaths);
        var rowsSame = _frequentFolders.SequenceEqual(rows);
        if (wasHas && pinsSame && rowsSame)
            return false;
        _pinnedPaths = pinnedPaths;
        _frequentFolders = rows;
        return true;
    }

    private async Task LoadFrequentFoldersAsync(CancellationToken ct)
    {
        if (_workspace == null && _pinned == null) return;
        var homeDir = ResolveHomeDir();
        var result = await FetchFrequentFoldersCoreAsync(_workspace, _pinned, homeDir, ct).ConfigureAwait(false);
        if (result == null || ct.IsCancellationRequested) return;
        _snapshotCache.SetFrequentFolders(result.Value.PinnedPaths, result.Value.Rows);
        PersistWorkspacesSnapshot(_snapshot, _presets, result.Value.Rows);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || ct.IsCancellationRequested) return;
            if (ApplyFrequentFolders(result.Value.PinnedPaths, result.Value.Rows))
                Invalidate();
        });
    }

    private static async Task<IReadOnlyList<HomeRecentItem>?> FetchRecentFilesCoreAsync(
        HomeWorkspaceService workspace,
        string homeDir,
        HomeInboxFilter filter,
        CancellationToken ct)
    {
        try
        {
            var items = await workspace.GetInboxFilesAsync(homeDir, filter, count: 5, ct).ConfigureAwait(false);
            return items
                .Where(item => !HomePathFormatting.IsSystemTemporaryPath(item.Path, homeDir))
                .ToArray();
        }
        catch
        {
            return null;
        }
    }

    private bool ApplyRecentFiles(IReadOnlyList<HomeRecentItem> filtered)
    {
        var wasHas = _hasRecent;
        _hasRecent = true;
        if (wasHas && _recentItems.SequenceEqual(filtered))
            return false;
        _recentItems = filtered;
        return true;
    }

    private async Task LoadRecentFilesAsync(CancellationToken ct)
    {
        if (_workspace == null) return;
        var homeDir = ResolveHomeDir();
        var filter = _inboxFilter;
        var filtered = await FetchRecentFilesCoreAsync(_workspace, homeDir, filter, ct).ConfigureAwait(false);
        if (filtered == null || ct.IsCancellationRequested) return;
        _snapshotCache.SetRecent(filter, filtered);
        if (filter == HomeInboxFilter.All)
            PersistInboxSnapshot(_snapshot, filtered);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || ct.IsCancellationRequested || filter != _inboxFilter) return;
            if (ApplyRecentFiles(filtered))
                Invalidate();
        });
    }

    private static async Task<CollectionsSnapshot?> FetchCollectionsCoreAsync(
        IFileTagService tags,
        HomeWorkspaceService? workspace,
        int metaLimit,
        CancellationToken ct)
    {
        try
        {
            var cached = await tags.GetCachedCollectionsSnapshotAsync(ct).ConfigureAwait(false);
            var grouped = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var (tagName, filePath) in cached.Memberships)
            {
                if (!grouped.TryGetValue(tagName, out var set))
                    grouped[tagName] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(filePath);
            }

            var tagPaths = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var pathTags = new Dictionary<string, List<FileTag>>(StringComparer.Ordinal);
            foreach (var tag in cached.Tags)
            {
                var paths = grouped.TryGetValue(tag.Name, out var set)
                    ? set.OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                        .ThenBy(p => p, StringComparer.Ordinal)
                        .ToArray()
                    : [];
                tagPaths[TagKey(tag)] = paths;
                foreach (var p in paths)
                {
                    if (!pathTags.TryGetValue(p, out var list))
                        pathTags[p] = list = [];
                    list.Add(tag);
                }
            }

            var allUnique = pathTags.Keys
                .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(p => p, StringComparer.Ordinal)
                .ToArray();

            var meta = await Task.Run(() =>
            {
                var dict = new Dictionary<string, CollectionItemMeta>(StringComparer.Ordinal);
                var commandsMap = workspace?.GetAllCommandsSnapshot();
                var count = Math.Min(allUnique.Length, Math.Max(CollectionPageSize, metaLimit));
                for (var i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var p = allUnique[i];
                    dict[p] = BuildCollectionItemMeta(p, commandsMap);
                }
                return dict;
            }, ct).ConfigureAwait(false);

            return new CollectionsSnapshot(cached.Tags, tagPaths, pathTags, allUnique, meta, cached.Memberships);
        }
        catch
        {
            return null;
        }
    }

    private static CollectionsSnapshot BuildCollectionsSnapshot(
        IReadOnlyList<FileTag> tags,
        IReadOnlyList<(string TagName, string FilePath)> memberships,
        Dictionary<string, CollectionItemMeta> meta)
    {
        var grouped = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (tagName, filePath) in memberships)
        {
            if (!grouped.TryGetValue(tagName, out var set))
                grouped[tagName] = set = new HashSet<string>(StringComparer.Ordinal);
            set.Add(filePath);
        }

        var tagPaths = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var pathTags = new Dictionary<string, List<FileTag>>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            var paths = grouped.TryGetValue(tag.Name, out var set)
                ? set.OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(p => p, StringComparer.Ordinal)
                    .ToArray()
                : [];
            tagPaths[TagKey(tag)] = paths;
            foreach (var p in paths)
            {
                if (!pathTags.TryGetValue(p, out var list))
                    pathTags[p] = list = [];
                list.Add(tag);
            }
        }

        var allUnique = pathTags.Keys
            .OrderBy(Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToArray();

        return new CollectionsSnapshot(tags, tagPaths, pathTags, allUnique, meta, memberships);
    }

    private static CollectionItemMeta BuildCollectionItemMetaFromSnapshot(
        SnapshotEntry entry,
        IReadOnlyDictionary<string, HomeScriptCommand[]>? commandsMap)
    {
        var isDir = entry.IsDirectory;
        var metaText = FormatEntryMeta(isDir, entry.Size, entry.LastModifiedUtc);
        var isScript = !isDir && HomeScriptCommand.IsScript(entry.FullPath);
        IReadOnlyList<HomeScriptCommand> cmds = [];
        if (!isDir && commandsMap != null && Path.IsPathFullyQualified(entry.FullPath))
        {
            try
            {
                var key = HomeWorkspaceService.NormalizePath(entry.FullPath);
                if (commandsMap.TryGetValue(key, out var found) && found.Length > 0)
                    cmds = found;
            }
            catch { }
        }
        return new CollectionItemMeta(isDir, metaText, cmds, isScript, entry.Size, entry.LastModifiedUtc);
    }

    private static CollectionItemMeta BuildCollectionItemMeta(
        string path,
        IReadOnlyDictionary<string, HomeScriptCommand[]>? commandsMap)
    {
        var isDir = false;
        long size = 0;
        var lastWriteUtc = default(DateTime);
        try
        {
            if (Directory.Exists(path))
            {
                isDir = true;
                var di = new DirectoryInfo(path);
                if (di.Exists) lastWriteUtc = di.LastWriteTimeUtc;
            }
            else
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    size = fi.Length;
                    lastWriteUtc = fi.LastWriteTimeUtc;
                }
            }
        }
        catch { }
        var metaText = lastWriteUtc == default ? "" : FormatEntryMeta(isDir, size, lastWriteUtc);
        var isScript = !isDir && HomeScriptCommand.IsScript(path);
        IReadOnlyList<HomeScriptCommand> cmds = [];
        if (!isDir && commandsMap != null && Path.IsPathFullyQualified(path))
        {
            try
            {
                var key = HomeWorkspaceService.NormalizePath(path);
                if (commandsMap.TryGetValue(key, out var found) && found.Length > 0)
                    cmds = found;
            }
            catch { }
        }
        return new CollectionItemMeta(isDir, metaText, cmds, isScript, size, lastWriteUtc);
    }

    private static void PersistDisksSnapshot(StartupSnapshotService? snapshotService, IReadOnlyList<DiskInfo> disks)
    {
        if (snapshotService == null) return;
        var arr = disks as DiskInfo[] ?? disks.ToArray();
        snapshotService.Update(current => current with { Disks = arr });
    }

    private static void PersistWorkspacesSnapshot(
        StartupSnapshotService? snapshotService,
        TabGroupPreset[] presets,
        IReadOnlyList<FrequentFolderDisplay> rows)
    {
        if (snapshotService == null) return;
        var folderSnapshot = rows.Select(r => new SnapshotFolderRow(
            new SnapshotEntry(r.FullPath, r.Name, string.Empty, true, 0, r.LastUsedUtc, r.LastUsedUtc),
            r.LastUsedUtc,
            r.GitBranch)).ToArray();
        snapshotService.Update(current => current with
        {
            Presets = presets,
            FrequentFolders = folderSnapshot
        });
    }

    private static void PersistInboxSnapshot(
        StartupSnapshotService? snapshotService,
        IReadOnlyList<HomeRecentItem> items)
    {
        if (snapshotService == null) return;
        var inboxSnapshot = items.Select(item =>
        {
            var name = Path.GetFileName(item.Path);
            if (string.IsNullOrEmpty(name)) name = item.Path;
            return new SnapshotInboxRow(
                new SnapshotEntry(item.Path, name, item.IsDirectory ? string.Empty : Path.GetExtension(name), item.IsDirectory, 0, item.TimestampUtc, item.TimestampUtc),
                item.TimestampUtc,
                item.IsFromDownloads,
                item.IsRecorded);
        }).ToArray();
        snapshotService.Update(current => current with { InboxItems = inboxSnapshot });
    }

    private static void PersistCollectionsSnapshot(StartupSnapshotService? snapshotService, CollectionsSnapshot snapshot)
    {
        if (snapshotService == null) return;
        var tags = snapshot.Tags as FileTag[] ?? snapshot.Tags.ToArray();
        var memberships = snapshot.Memberships.Take(500).Select(m => new SnapshotTagMembership(m.TagName, m.FilePath)).ToArray();
        var entries = snapshot.AllUniquePaths
            .Take(CollectionPageSize)
            .Select(p =>
            {
                if (!snapshot.Meta.TryGetValue(p, out var m)) return null;
                var name = Path.GetFileName(p);
                if (string.IsNullOrEmpty(name)) name = p;
                return new SnapshotEntry(
                    p,
                    name,
                    m.IsDirectory ? string.Empty : Path.GetExtension(name),
                    m.IsDirectory,
                    m.Size,
                    m.LastModifiedUtc,
                    m.LastModifiedUtc);
            })
            .Where(e => e != null)
            .Cast<SnapshotEntry>()
            .ToArray();
        snapshotService.Update(current => current with
        {
            CollectionTags = tags,
            CollectionMemberships = memberships,
            CollectionEntries = entries
        });
    }

    private bool CollectionsEqual(CollectionsSnapshot next)
    {
        if (!_hasCollections) return false;
        if (!_loadedTags.SequenceEqual(next.Tags)) return false;
        if (!_allUniqueCollectionPaths.SequenceEqual(next.AllUniquePaths, StringComparer.Ordinal)) return false;
        if (_tagPaths.Count != next.TagPaths.Count) return false;
        foreach (var kv in next.TagPaths)
        {
            if (!_tagPaths.TryGetValue(kv.Key, out var existing) || !existing.SequenceEqual(kv.Value, StringComparer.Ordinal))
                return false;
        }
        if (_collectionMeta.Count != next.Meta.Count) return false;
        foreach (var kv in next.Meta)
        {
            if (!_collectionMeta.TryGetValue(kv.Key, out var existing)) return false;
            if (existing.IsDirectory != kv.Value.IsDirectory
                || !string.Equals(existing.MetaText, kv.Value.MetaText, StringComparison.Ordinal)
                || existing.IsScript != kv.Value.IsScript
                || !existing.ScriptCommands.SequenceEqual(kv.Value.ScriptCommands))
                return false;
        }
        return true;
    }

    private bool ApplyCollections(CollectionsSnapshot next)
    {
        var same = CollectionsEqual(next);
        _hasCollections = true;
        if (same) return false;
        _loadedTags = next.Tags;
        _tagPaths = next.TagPaths;
        _pathTags = next.PathTags;
        _allUniqueCollectionPaths = next.AllUniquePaths;
        _collectionMeta = next.Meta;
        if (_activeTagKey != AllTagKey && !_tagPaths.ContainsKey(_activeTagKey))
            _activeTagKey = AllTagKey;
        return true;
    }

    private async Task LoadCollectionsAsync(CancellationToken ct)
    {
        if (_tags == null) return;
        var snapshot = await FetchCollectionsCoreAsync(_tags, _workspace, Math.Max(InitialCollectionMetaLimit, _collectionVisibleLimit), ct).ConfigureAwait(false);
        if (snapshot == null || ct.IsCancellationRequested) return;
        _snapshotCache.SetCollections(snapshot);
        PersistCollectionsSnapshot(_snapshot, snapshot);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || ct.IsCancellationRequested) return;
            if (ApplyCollections(snapshot))
                Invalidate();
        });
    }

    private void QueueEnsureCollectionMeta(List<string> missingPaths)
    {
        if (missingPaths.Count == 0) return;
        var batch = missingPaths.Where(p => _metaInflight.TryAdd(p, 1)).ToArray();
        if (batch.Length == 0) return;
        FireAndForget(EnsureCollectionMetaAsync(batch), "HomeDashboard.CollectionMeta");
    }

    private async Task EnsureCollectionMetaAsync(string[] paths)
    {
        try
        {
            var updates = await Task.Run(() =>
            {
                var commandsMap = _workspace?.GetAllCommandsSnapshot();
                var dict = new Dictionary<string, CollectionItemMeta>(paths.Length, StringComparer.Ordinal);
                foreach (var p in paths)
                    dict[p] = BuildCollectionItemMeta(p, commandsMap);
                return dict;
            }).ConfigureAwait(false);
            _snapshotCache.MergeCollectionMeta(updates);
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted) return;
                foreach (var kv in updates)
                    _collectionMeta[kv.Key] = kv.Value;
                Invalidate();
            });
        }
        finally
        {
            foreach (var p in paths)
                _metaInflight.TryRemove(p, out _);
        }
    }

    private async Task RefreshSuggestionsAsync(string query)
    {
        CancelCts(ref _suggestionCts);
        var cts = new CancellationTokenSource();
        _suggestionCts = cts;
        var token = cts.Token;

        try
        {
            var hasExplicitPath = query.StartsWith('/') || query.StartsWith('~');
            if (!hasExplicitPath && !string.IsNullOrWhiteSpace(query))
                await Task.Delay(70, token).ConfigureAwait(false);

            var items = await OmniboxService.GetSuggestionsAsync(_fileList, query, token).ConfigureAwait(false);
            if (token.IsCancellationRequested) return;

            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || token.IsCancellationRequested || !string.Equals(_query, query, StringComparison.Ordinal))
                    return;
                _suggestions = items.Take(MaxSuggestions).ToList();
                _selectedSuggestionIndex = _suggestions.Count > 0 ? 0 : -1;
                _showSuggestions = _suggestions.Count > 0;
                Invalidate();
            });
        }
        catch (OperationCanceledException) { }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted || token.IsCancellationRequested) return;
                _suggestions = [];
                _selectedSuggestionIndex = -1;
                _showSuggestions = false;
                Invalidate();
            });
        }
    }

    private void CloseSuggestions()
    {
        CancelCts(ref _suggestionCts);
        if (_showSuggestions || _selectedSuggestionIndex != -1)
        {
            _showSuggestions = false;
            _selectedSuggestionIndex = -1;
            Invalidate();
        }
    }

    private void HandleSearchKeyDown(KeyEvent ke)
    {
        if (FileDragService.IsSpaceKey(ke))
        {
            ke.StopPropagation();
            return;
        }

        if (ke.Key == "Escape")
        {
            ke.PreventDefault();
            ke.StopPropagation();
            if (_showSuggestions)
                CloseSuggestions();
            else if (!string.IsNullOrEmpty(_query))
            {
                _query = "";
                _suggestions = [];
                Invalidate();
            }
            return;
        }

        if (ke.Key == "ArrowDown")
        {
            ke.StopPropagation();
            if (_showSuggestions && _suggestions.Count > 0)
            {
                ke.PreventDefault();
                _selectedSuggestionIndex = (_selectedSuggestionIndex + 1) % _suggestions.Count;
                Invalidate();
            }
            return;
        }

        if (ke.Key == "ArrowUp")
        {
            ke.StopPropagation();
            if (_showSuggestions && _suggestions.Count > 0)
            {
                ke.PreventDefault();
                _selectedSuggestionIndex = (_selectedSuggestionIndex - 1 + _suggestions.Count) % _suggestions.Count;
                Invalidate();
            }
            return;
        }

        if (ke.Key == "Enter")
        {
            ke.PreventDefault();
            ke.StopPropagation();
            SubmitSearch();
        }
    }

    private void SubmitSearch()
    {
        if (_showSuggestions && _suggestions.Count > 0 && _selectedSuggestionIndex >= 0)
        {
            var idx = Math.Clamp(_selectedSuggestionIndex, 0, _suggestions.Count - 1);
            ExecuteSuggestion(_suggestions[idx]);
            return;
        }

        var trimmed = _query.Trim();
        if (string.IsNullOrEmpty(trimmed)) return;
        CloseSuggestions();
        if (Directory.Exists(trimmed))
        {
            _navigate(trimmed);
            return;
        }
        var normalized = OmniboxService.NormalizePath(trimmed);
        if (Directory.Exists(normalized))
        {
            _navigate(normalized);
            return;
        }
        FireAndForget(OmniboxService.ExecuteInputAsync(_fileList, trimmed));
    }

    private void ExecuteSuggestion(OmniboxSuggestion item)
    {
        CloseSuggestions();
        if (item.ExecuteAction != null || item.Kind == OmniboxSuggestionKind.Command)
        {
            FireAndForget(OmniboxService.ExecuteAsync(_fileList, item));
            return;
        }
        var target = item.Entry?.FullPath ?? item.Value;
        if (!string.IsNullOrEmpty(target) && Directory.Exists(target))
        {
            _navigate(target);
            return;
        }
        FireAndForget(OmniboxService.ExecuteAsync(_fileList, item));
    }

    private string ResolveHomeDir()
        => !string.IsNullOrWhiteSpace(_fileList.HomeDirectory) ? _fileList.HomeDirectory : RuntimePaths.HomeDirectory;

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var root = new Div
        {
            Style = "position:relative;flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;background:var(--home-canvas);"
        };

        // Exact HomeView.axaml single-row header (ALWAYS index 0 so opening popovers/suggestions never drops input focus!)
        root.Children.Add(BuildHeader(dark));

        // Exact HomeDashboard.axaml scroll body: Margin="24,8,24,28" Spacing="18"
        var scroll = new Div
        {
            Style = "flex:1;min-height:0;overflow-y:auto;overflow-x:hidden;"
        };
        var body = new Div
        {
            Ref = _bodyRef,
            Style = "display:flex;flex-direction:column;padding:8px 24px 28px 24px;gap:18px;min-width:0;"
        };
        var width = _measuredBodyWidth > 0 ? _measuredBodyWidth : 900f;

        // Module 1: Storage & Mounted Volumes
        var disks = ResolveDiskCards();
        if (_prefs.ShowStorage && disks.Count > 0)
            body.Children.Add(BuildStorageSection(disks, width, dark));

        // Dedicated Horizontal Workgroup Presets Strip (auto-hidden when empty)
        var showPresetsStrip = _prefs.ShowWorkspaces && _presets.Length > 0;
        if (showPresetsStrip)
            body.Children.Add(BuildWorkgroupsStrip(width, dark));

        // Module 2 & 3: Equal-Height 50/50 Bento Row (常用目录 + 刚刚处理)
        if (_prefs.ShowWorkspaces || _prefs.ShowInbox)
        {
            var twoCol = _prefs.ShowWorkspaces && _prefs.ShowInbox && width >= 660f;
            var bento = new Div
            {
                Style = twoCol
                    ? "display:grid;grid-template-columns:repeat(2, minmax(0, 1fr));gap:14px;align-items:stretch;min-width:0;"
                    : "display:grid;grid-template-columns:minmax(0, 1fr);gap:14px;align-items:stretch;min-width:0;"
            };
            if (_prefs.ShowWorkspaces)
                bento.Children.Add(BuildFrequentFoldersSection(showPresetsStrip, dark));
            if (_prefs.ShowInbox)
                bento.Children.Add(BuildInboxSection(dark));
            body.Children.Add(bento);
        }

        // Module 4: Unified Collections & Tags
        if (_prefs.ShowCollections)
            body.Children.Add(BuildCollectionsSection(dark));

        // All-hidden hint
        if (!_prefs.ShowStorage && !_prefs.ShowWorkspaces && !_prefs.ShowInbox && !_prefs.ShowCollections)
        {
            body.Children.Add(new Div
            {
                Style = "padding:22px 16px;text-align:center;color:var(--text-muted);font-size:12px;",
                Children = { new Span(Loc("home.empty.all_hidden", "工作台模块已全部隐藏，点击右上角“自定义”可随时开启。")) }
            });
        }

        scroll.Children.Add(body);
        root.Children.Add(AppScrollArea.Wrap(scroll, key: "home-dashboard-scroll"));

        // Non-blocking light-dismiss placed AFTER header & scroll so child indices stay stable mid-typing
        if (_showCustomizePopover || _showWorkgroupsPopover || (_showSuggestions && _suggestions.Count > 0))
        {
            root.Children.Add(new LightDismissWatcher
            {
                Key = "home-popover-dismiss",
                SurfaceGetter = () => _showCustomizePopover
                    ? _customizePopRef.Current
                    : (_showWorkgroupsPopover ? _workgroupsPopRef.Current : _suggestionsPopRef.Current),
                ExcludedElementsGetter = () => [_customizeBtnRef.Current, _workgroupsBtnRef.Current, _searchInputRef.Current],
                IgnoreRightClick = true,
                OnOutsidePointerDown = e => OnExternalTriggerClick?.Invoke(e.Position) == true,
                OnDismiss = DismissPopovers
            });
        }

        // Launchpad-style expanded collection glass overlay
        if (_expandedOverlay != null)
        {
            var activeState = _expandedOverlay;
            root.Children.Add(new HomeFolderTransitionView
            {
                Title = activeState.Title,
                AccentColor = activeState.AccentColor,
                Items = activeState.Items,
                OnOpenItem = item => OpenPath(item.FullPath, item.IsDirectory),
                OnRevealItem = item => RevealPath(item.FullPath),
                OnCopyPath = item => CopyPath(item.FullPath),
                OnRenameTitleAsync = activeState.Tag is { IsCustom: true } customTag && _tags != null
                    ? newName => RenameCollectionTagAsync(customTag, newName)
                    : null,
                OnDismiss = () =>
                {
                    _expandedOverlay = null;
                    Invalidate();
                }
            });
        }

        return root;
    }

    /* ============================================================
       HEADER (Views/HomeView.axaml: Margin="24,18,24,12", gap 10px)
       ============================================================ */
    private Node BuildHeader(bool dark)
    {
        var header = new Div
        {
            Style = "position:relative;z-index:75;display:flex;flex-direction:row;align-items:center;padding:18px 24px 12px 24px;gap:10px;flex-shrink:0;"
        };

        // Search box wrapper (flex:1, holds floating OmniboxSuggestion dropdown)
        var searchWrap = new Div
        {
            Style = "position:relative;flex:1;min-width:0;"
        };

        var searchBox = new Div
        {
            Style = ThemeStylesheet.IsThemedBackdrop
                ? "position:relative;z-index:1;height:38px;border-radius:10px;background:transparent;box-shadow:none;display:flex;flex-direction:row;align-items:center;padding:0;overflow:hidden;"
                : "position:relative;z-index:1;height:38px;border-radius:10px;background:var(--home-card-bg);box-shadow:none;display:flex;flex-direction:row;align-items:center;padding:0;overflow:hidden;"
        };
        var searchIconWrap = new Div
        {
            Style = "display:flex;align-items:center;justify-content:center;margin:0 6px 0 12px;flex-shrink:0;"
        };
        searchIconWrap.Children.Add(FluentIcon.Create(AppIcons.Search, 16, dark ? "#A4AAB5" : "#59606B"));
        searchBox.Children.Add(searchIconWrap);

        searchBox.Children.Add(new global::AwAUI.UI.Input
        {
            Ref = _searchInputRef,
            Class = "search-input",
            Style = "flex:1;min-width:0;height:100%;font-size:13px;border:none;outline:none;background:transparent;color:var(--text-primary);padding:0 4px 0 0;",
            Placeholder = Loc("home.search.placeholder", "搜索文件名、路径、标签，或输入 ~/ 快速跳转…"),
            Value = _query,
            OnInput = e =>
            {
                var next = e.Value ?? "";
                _query = next;
                if (string.IsNullOrWhiteSpace(next))
                {
                    CancelCts(ref _suggestionCts);
                    _suggestions = [];
                    _selectedSuggestionIndex = -1;
                    _showSuggestions = false;
                    Invalidate();
                }
                else
                {
                    FireAndForget(RefreshSuggestionsAsync(next));
                    Invalidate();
                }
            },
            OnSubmit = _ => SubmitSearch(),
            OnKeyDown = HandleSearchKeyDown
        });

        if (!string.IsNullOrEmpty(_query))
        {
            var clearBtn = new Div
            {
                Class = "btn ghost icon-btn",
                Style = "width:16px;height:16px;min-width:16px;min-height:16px;padding:0;margin-right:8px;border-radius:4px;flex-shrink:0;",
                OnClick = _ =>
                {
                    _query = "";
                    _suggestions = [];
                    _selectedSuggestionIndex = -1;
                    _showSuggestions = false;
                    Invalidate();
                }
            };
            clearBtn.Attributes["title"] = Loc("home.search.clear", "清除搜索");
            clearBtn.Children.Add(FluentIcon.Create(AppIcons.Close, 10, dark ? "#A4AAB5" : "#59606B"));
            searchBox.Children.Add(clearBtn);
        }
        else
        {
            var kbdShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
            searchBox.Children.Add(new Span("⌘K")
            {
                Class = "home-kbd-badge",
                Style = $"margin-right:10px;padding:2px 6px;border-radius:5px;background:var(--home-kbd-bg);{kbdShadow}font-family:var(--font-shortcut);font-size:12px;color:var(--text-muted);flex-shrink:0;"
            });
        }

        searchWrap.Children.Add(WrapHomeSurface(searchBox, radius: 10f));

        // Live OmniboxSuggestion dropdown right under search box
        if (_showSuggestions && _suggestions.Count > 0)
            searchWrap.Children.Add(BuildSuggestionsDropdown(dark));

        header.Children.Add(searchWrap);

        // Customize button + 236px floating CustomizePopup
        var customizeWrap = new Div
        {
            Style = "position:relative;flex-shrink:0;"
        };
        var activeBg = _showCustomizePopover
            ? "var(--interaction-selected)"
            : (ThemeStylesheet.IsThemedBackdrop ? "transparent" : "var(--home-card-bg)");
        var activeFg = _showCustomizePopover ? "var(--accent)" : "var(--text-secondary)";
        var customizeBtn = new Div
        {
            Ref = _customizeBtnRef,
            Style = $"position:relative;z-index:1;height:38px;padding:0 12px;border-radius:10px;background:{activeBg};color:{activeFg};box-shadow:none;display:inline-flex;flex-direction:row;align-items:center;gap:6px;font-size:12px;font-weight:500;cursor:pointer;white-space:nowrap;transition:background-color 120ms ease,color 120ms ease;",
            OnClick = e =>
            {
                e.StopPropagation();
                _showSuggestions = false;
                _showWorkgroupsPopover = false;
                if (!_showCustomizePopover) OnBeforeOpenPopup?.Invoke();
                _showCustomizePopover = !_showCustomizePopover;
                Invalidate();
            }
        };
        customizeBtn.Attributes["title"] = Loc("home.customize.tooltip", "自定义工作台显示模块");
        customizeBtn.Children.Add(FluentIcon.Create(
            AppIcons.Settings,
            14,
            _showCustomizePopover ? (dark ? "#8AB4FF" : "#2463D4") : (dark ? "#B8BEC8" : "#4A505A")));
        customizeBtn.Children.Add(new Span(Loc("home.customize", "自定义")));
        customizeWrap.Children.Add(WrapHomeSurface(customizeBtn, radius: 10f));

        if (_showCustomizePopover)
            customizeWrap.Children.Add(BuildCustomizePopup());

        header.Children.Add(customizeWrap);
        return header;
    }

    private Node BuildSuggestionsDropdown(bool dark)
    {
        var listInner = new Div
        {
            Ref = _suggestionsPopRef,
            Style = "max-height:340px;overflow-y:auto;padding:6px;display:flex;flex-direction:column;gap:2px;",
            OnClick = e => e.StopPropagation()
        };

        var visibleCount = Math.Min(_suggestions.Count, MaxSuggestions);
        for (var i = 0; i < visibleCount; i++)
        {
            var idx = i;
            var item = _suggestions[i];
            var selected = idx == _selectedSuggestionIndex;
            var (fallbackIcon, fallbackColor, categoryLabel) = GetSuggestionVisual(item.Kind, dark);

            var row = new Div
            {
                Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 8px;border-radius:7px;background:{(selected ? "var(--interaction-selected)" : "transparent")};cursor:pointer;min-width:0;",
                OnPointerEnter = _ =>
                {
                    if (_selectedSuggestionIndex != idx)
                    {
                        _selectedSuggestionIndex = idx;
                        Invalidate();
                    }
                },
                OnClick = _ => ExecuteSuggestion(item)
            };
            row.Attributes["title"] = item.Value;

            var iconBox = new Div
            {
                Style = "width:28px;height:28px;border-radius:6px;background:var(--interaction-hover);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            iconBox.Children.Add(FluentIcon.Create(
                string.IsNullOrWhiteSpace(item.IconData) ? fallbackIcon : item.IconData,
                16,
                string.IsNullOrWhiteSpace(item.IconColor) ? fallbackColor : item.IconColor));
            row.Children.Add(iconBox);

            var textCol = new Div
            {
                Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;"
            };
            textCol.Children.Add(new Span(item.Title)
            {
                Style = "font-size:13px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            var sub = !string.IsNullOrWhiteSpace(item.DisplayPath) ? item.DisplayPath : item.Subtitle;
            if (!string.IsNullOrWhiteSpace(sub))
            {
                textCol.Children.Add(new Span(sub)
                {
                    Style = "font-size:11px;color:var(--text-secondary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
            }
            row.Children.Add(textCol);

            row.Children.Add(new Span(categoryLabel)
            {
                Style = "padding:1px 6px;border-radius:999px;background:var(--sidebar-badge-bg);color:var(--text-muted);font-size:10px;flex-shrink:0;"
            });
            listInner.Children.Add(row);
        }

        return WrapPopupGlass(listInner, "position:absolute;top:44px;left:0;right:0;z-index:85;", radius: 10f);
    }

    private static (string IconPath, string Color, string Label) GetSuggestionVisual(OmniboxSuggestionKind kind, bool dark) => kind switch
    {
        OmniboxSuggestionKind.Path => (AppIcons.Folder, dark ? "#60A5FA" : "#2463D4", "路径"),
        OmniboxSuggestionKind.RecentDirectory => (AppIcons.History, dark ? "#94A3B8" : "#64748B", "最近"),
        OmniboxSuggestionKind.Command => (AppIcons.Play, dark ? "#818CF8" : "#6366F1", "命令"),
        OmniboxSuggestionKind.Application => (AppIcons.Apps, dark ? "#34D399" : "#15803D", "应用"),
        _ => (AppIcons.File, dark ? "#9CA3AF" : "#6B7280", "文件")
    };

    private Node BuildCustomizePopup()
    {
        var inner = new Div
        {
            Ref = _customizePopRef,
            Style = "display:flex;flex-direction:column;gap:6px;",
            OnClick = e => e.StopPropagation()
        };

        inner.Children.Add(new Span(Loc("home.customize.title", "工作台显示模块"))
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-subtle);margin:2px 4px 4px 4px;"
        });

        // Exact 4 toggles from Views/HomeView.axaml persisted to HomeWorkspaceService
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.storage", "存储与设备"), _prefs.ShowStorage, v => SaveSectionPrefs(_prefs with { ShowStorage = v })));
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.workspaces", "工作组与常用目录"), _prefs.ShowWorkspaces, v => SaveSectionPrefs(_prefs with { ShowWorkspaces = v })));
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.inbox", "刚刚处理"), _prefs.ShowInbox, v => SaveSectionPrefs(_prefs with { ShowInbox = v })));
        inner.Children.Add(BuildCustomizeToggleRow(Loc("home.section.collections", "收藏与标签"), _prefs.ShowCollections, v => SaveSectionPrefs(_prefs with { ShowCollections = v })));

        return WrapPopupGlass(inner, "position:absolute;top:44px;right:0;width:236px;z-index:82;", radius: 10f, contentStyle: "padding:10px 12px;");
    }

    private static Node BuildCustomizeToggleRow(string label, bool isOn, Action<bool> onToggle)
    {
        var row = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;margin:2px 4px;font-size:12px;color:var(--text-primary);"
        };
        row.Children.Add(new Span(label));
        row.Children.Add(GlobalControls.CompactToggleSwitch(isOn, onToggle));
        return row;
    }

    /* ============================================================
       MODULE 1: Storage & Mounted Volumes
       ============================================================ */
    private Node BuildStorageSection(List<DiskInfo> items, float width, bool dark)
    {
        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:24px;min-height:24px;" };
        hdr.Children.Add(new Span(Loc("home.section.storage", "存储与设备")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });
        hdr.Children.Add(BuildSectionLink(Loc("home.action.disk_management", "磁盘管理"), () => _openPage("Disks")));
        section.Children.Add(hdr);

        if (items.Count == 1 && width >= 540f)
        {
            section.Children.Add(BuildSingleRowDiskCard(items[0], dark));
            return section;
        }

        // Exact Views/HomeDashboard.axaml.cs responsive columns: >=640 -> 3, >=430 -> 2, else 1
        var targetCols = width >= 640f ? 3 : width >= 430f ? 2 : 1;
        var cols = Math.Max(1, Math.Min(targetCols, items.Count));

        var grid = new Div
        {
            Style = $"display:grid;grid-template-columns:repeat({cols}, minmax(0, 1fr));gap:10px;min-width:0;"
        };
        foreach (var d in items)
            grid.Children.Add(BuildDiskCard(d, dark));
        section.Children.Add(grid);
        return section;
    }

    private List<DiskInfo> ResolveDiskCards()
    {
        if (_disks.Count > 0) return [.. _disks];
        if (_diskInfo != null) return [];

        var fallback = new List<DiskInfo>();
        foreach (var d in _fileList.VisibleLocalDiskTreeItems)
        {
            try
            {
                var di = new DriveInfo(d.Path);
                if (di.IsReady)
                {
                    fallback.Add(new DiskInfo
                    {
                        Path = d.Path,
                        Name = d.DisplayName,
                        TotalBytes = di.TotalSize,
                        FreeBytes = di.AvailableFreeSpace,
                        AvailableBytes = di.AvailableFreeSpace
                    });
                    continue;
                }
            }
            catch { }
            fallback.Add(new DiskInfo { Path = d.Path, Name = d.DisplayName });
        }

        if (fallback.Count == 0)
        {
            try
            {
                var di = new DriveInfo("/");
                fallback.Add(new DiskInfo
                {
                    Path = "/",
                    Name = "Macintosh HD",
                    TotalBytes = di.IsReady ? di.TotalSize : null,
                    FreeBytes = di.IsReady ? di.AvailableFreeSpace : null,
                    AvailableBytes = di.IsReady ? di.AvailableFreeSpace : null
                });
            }
            catch
            {
                fallback.Add(new DiskInfo { Path = "/", Name = "Macintosh HD" });
            }
        }
        return fallback;
    }

    private Node BuildSingleRowDiskCard(DiskInfo disk, bool dark)
    {
        var free = disk.AvailableBytes ?? disk.FreeBytes;
        var used = disk.TotalBytes.HasValue && disk.FreeBytes.HasValue ? Math.Max(0, disk.TotalBytes.Value - disk.FreeBytes.Value) : (long?)null;
        var pct = disk.UsedPercent;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var card = new Div
        {
            Class = "home-card-surface home-disk-card",
            Style = themed
                ? "position:relative;z-index:1;flex-direction:row;align-items:center;gap:14px;padding:11px 13px;background:transparent;box-shadow:none;cursor:pointer;min-width:0;"
                : "position:relative;z-index:1;flex-direction:row;align-items:center;gap:14px;padding:11px 13px;box-shadow:none;cursor:pointer;min-width:0;",
            OnClick = _ => _navigate(disk.Path)
        };
        card.Attributes["title"] = disk.Path;

        card.Children.Add(BuildDiskIconBox(disk, dark));

        var titleStack = new Div { Style = "display:flex;flex-direction:column;gap:1px;min-width:110px;flex-shrink:0;" };
        titleStack.Children.Add(new Span(string.IsNullOrWhiteSpace(disk.Name) ? disk.Path : disk.Name)
        {
            Style = "font-size:13px;line-height:17px;font-weight:600;color:var(--text-primary);white-space:nowrap;"
        });
        titleStack.Children.Add(new Span(FormatDiskSubtitle(disk))
        {
            Style = "font-size:11px;line-height:14px;color:var(--text-muted);white-space:nowrap;"
        });
        card.Children.Add(titleStack);

        if (disk.TotalBytes is > 0)
        {
            var meter = new Div { Style = "flex:1;min-width:100px;display:flex;flex-direction:column;gap:5px;" };
            meter.Children.Add(BuildDiskMeter(pct, dark));
            var meta = new Div { Style = "display:flex;flex-direction:row;justify-content:space-between;font-size:11px;line-height:14px;color:var(--text-muted);gap:8px;" };
            meta.Children.Add(new Span(LocFmt("home.disk.free", "剩 {0}", DiskManagementViewModel.FormatBytes(free))) { Style = "line-height:14px;white-space:nowrap;" });
            meta.Children.Add(new Span(used.HasValue
                ? LocFmt("home.disk.used_of", "已用 {0} / {1}", DiskManagementViewModel.FormatBytes(used), DiskManagementViewModel.FormatBytes(disk.TotalBytes))
                : DiskManagementViewModel.FormatBytes(disk.TotalBytes))
            {
                Style = "line-height:14px;white-space:nowrap;"
            });
            meter.Children.Add(meta);
            card.Children.Add(meter);
        }

        if (disk.CanEject && _volumes != null)
            card.Children.Add(BuildDiskEjectButton(disk));

        return WrapHomeSurface(card, radius: 10f);
    }

    private Node BuildDiskCard(DiskInfo disk, bool dark)
    {
        var free = disk.AvailableBytes ?? disk.FreeBytes;
        var used = disk.TotalBytes.HasValue && disk.FreeBytes.HasValue ? Math.Max(0, disk.TotalBytes.Value - disk.FreeBytes.Value) : (long?)null;
        var pct = disk.UsedPercent;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var card = new Div
        {
            Class = "home-card-surface home-disk-card",
            Style = themed
                ? "position:relative;z-index:1;padding:11px 13px;gap:8px;background:transparent;box-shadow:none;cursor:pointer;min-width:0;"
                : "position:relative;z-index:1;padding:11px 13px;gap:8px;box-shadow:none;cursor:pointer;min-width:0;",
            OnClick = _ => _navigate(disk.Path)
        };
        card.Attributes["title"] = disk.Path;

        var top = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:9px;min-width:0;" };
        top.Children.Add(BuildDiskIconBox(disk, dark));

        var titleCol = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
        titleCol.Children.Add(new Span(string.IsNullOrWhiteSpace(disk.Name) ? disk.Path : disk.Name)
        {
            Style = "font-size:13px;line-height:17px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        titleCol.Children.Add(new Span(FormatDiskSubtitle(disk))
        {
            Style = "font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });
        top.Children.Add(titleCol);

        if (disk.CanEject && _volumes != null)
            top.Children.Add(BuildDiskEjectButton(disk));

        card.Children.Add(top);

        if (disk.TotalBytes is > 0)
        {
            card.Children.Add(BuildDiskMeter(pct, dark));
            var meta = new Div { Style = "display:flex;flex-direction:row;justify-content:space-between;font-size:11px;line-height:14px;color:var(--text-muted);gap:6px;min-width:0;" };
            meta.Children.Add(new Span(LocFmt("home.disk.free", "剩 {0}", DiskManagementViewModel.FormatBytes(free))) { Style = "line-height:14px;white-space:nowrap;flex-shrink:0;" });
            meta.Children.Add(new Span(used.HasValue
                ? LocFmt("home.disk.used_of", "已用 {0} / {1}", DiskManagementViewModel.FormatBytes(used), DiskManagementViewModel.FormatBytes(disk.TotalBytes))
                : DiskManagementViewModel.FormatBytes(disk.TotalBytes))
            {
                Style = "line-height:14px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;"
            });
            card.Children.Add(meta);
        }

        return WrapHomeSurface(card, hostStyle: "min-width:0;", radius: 10f);
    }

    private static Node BuildDiskIconBox(DiskInfo disk, bool dark)
    {
        var shadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
        var box = new Div
        {
            Style = $"width:30px;height:30px;border-radius:8px;background:var(--home-card-subtle);{shadow}display:flex;align-items:center;justify-content:center;flex-shrink:0;"
        };
        box.Children.Add(FluentIcon.Create(
            IsNetworkDisk(disk) ? AppIcons.Network : AppIcons.ExternalDrive,
            16,
            dark ? "#ECEEF2" : "#1D1D1F"));
        return box;
    }

    private static Node BuildDiskMeter(double usedPercent, bool dark)
    {
        // Exact Views/HomeDashboard.axaml.cs threshold: >= 75% uses WarningBrush
        var warn = usedPercent >= 75;
        var fillColor = warn
            ? (dark ? "var(--warning)" : "#946200")
            : (dark ? "var(--accent)" : "#2463D4");
        var clamped = Math.Clamp(Math.Max(0.5, usedPercent), 0.5, 100);
        var track = new Div
        {
            Class = "home-disk-meter-track",
            Style = "height:5px;border-radius:999px;background:var(--home-meter-track);overflow:hidden;"
        };
        track.Children.Add(new Div
        {
            Style = $"height:5px;width:{clamped:0.#}%;background:{fillColor};border-radius:999px;"
        });
        return track;
    }

    private Node BuildDiskEjectButton(DiskInfo disk)
    {
        var eject = GlobalControls.Button(
            null,
            () => FireAndForget(EjectDiskAsync(disk)),
            "ghost",
            iconPath: AppIcons.Eject,
            iconSize: 12,
            title: LocFmt("home.disk.eject_tooltip", "安全推出 {0}", disk.Name),
            isIconOnly: true);
        eject.Style = "width:24px;height:24px;border-radius:6px;";
        return new Div
        {
            Class = "home-disk-eject",
            Style = "flex-shrink:0;",
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e => e.StopPropagation(),
            Children = { eject }
        };
    }

    /* ============================================================
       WORKGROUPS PRESETS STRIP (auto-hidden when empty)
       ============================================================ */
    private Node BuildWorkgroupsStrip(float width, bool dark)
    {
        var section = new Div
        {
            Style = _showWorkgroupsPopover
                ? "position:relative;z-index:40;display:flex;flex-direction:column;gap:8px;min-width:0;"
                : "display:flex;flex-direction:column;gap:8px;min-width:0;"
        };
        var hdr = new Div
        {
            Style = _showWorkgroupsPopover
                ? "position:relative;z-index:40;display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:24px;min-height:24px;"
                : "display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:24px;min-height:24px;"
        };
        hdr.Children.Add(new Span(Loc("home.section.workgroups", "工作组")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });
        hdr.Children.Add(BuildWorkgroupsLink(Loc("home.action.manage_workgroups", "管理"), dark));
        section.Children.Add(hdr);

        var maxCols = width >= 680f ? 3 : width >= 420f ? 2 : 1;
        var cols = Math.Max(1, Math.Min(maxCols, _presets.Length));
        var strip = new Div
        {
            Style = $"display:grid;grid-template-columns:repeat({cols}, minmax(0, 1fr));gap:10px;min-width:0;"
        };
        var smallShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
        foreach (var preset in _presets)
        {
            var card = new Div
            {
                Class = "home-card-surface home-preset-card",
                Style = ThemeStylesheet.IsThemedBackdrop
                    ? "position:relative;z-index:1;flex-direction:row;align-items:center;gap:10px;padding:10px 12px;background:transparent;box-shadow:none;cursor:pointer;min-width:0;"
                    : "position:relative;z-index:1;flex-direction:row;align-items:center;gap:10px;padding:10px 12px;box-shadow:none;cursor:pointer;min-width:0;",
                OnClick = _ => ApplyPreset(preset)
            };
            card.Attributes["data-home-preset-id"] = preset.Id.ToString("N");
            card.Attributes["title"] = string.Join("\n", preset.Session.Paths.Where(p => !string.IsNullOrEmpty(p)).Take(6));

            var iconBox = new Div
            {
                Style = $"width:28px;height:28px;border-radius:7px;background:var(--home-card-subtle);{smallShadow}display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            iconBox.Children.Add(FluentIcon.Create(AppIcons.SquareMultiple, 14, dark ? "#ECEEF2" : "#1D1D1F"));
            card.Children.Add(iconBox);

            var col = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
            col.Children.Add(new Span(preset.Name)
            {
                Style = "font-size:12px;line-height:16px;font-weight:600;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            col.Children.Add(new Span(LocFmt("home.preset.tab_count", "一键打开 {0} 个页签", preset.Session.Paths.Length))
            {
                Style = "font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            card.Children.Add(col);
            strip.Children.Add(WrapHomeSurface(card, hostStyle: "min-width:0;", radius: 10f));
        }
        section.Children.Add(strip);
        return section;
    }

    private Node BuildWorkgroupsLink(string label, bool dark)
    {
        var wrap = new Div { Style = "position:relative;flex-shrink:0;" };
        var link = (Div)BuildSectionLink(label, () =>
        {
            _showCustomizePopover = false;
            _showSuggestions = false;
            if (!_showWorkgroupsPopover) OnBeforeOpenPopup?.Invoke();
            _showWorkgroupsPopover = !_showWorkgroupsPopover;
            Invalidate();
        }, stopPropagation: true);
        link.Ref = _workgroupsBtnRef;
        wrap.Children.Add(link);

        if (_showWorkgroupsPopover)
        {
            var popover = new Div
            {
                Ref = _workgroupsPopRef,
                Style = "display:flex;flex-direction:column;gap:2px;",
                OnClick = e => e.StopPropagation()
            };
            if (_presets.Length == 0)
            {
                popover.Children.Add(new Span("暂无已保存的工作组")
                {
                    Style = "padding:8px;font-size:12px;color:var(--text-muted);text-align:center;"
                });
            }
            else
            {
                foreach (var preset in _presets)
                {
                    var row = new Div
                    {
                        Class = "sidebar-item",
                        Style = "height:32px;padding:0 8px;gap:8px;",
                        OnClick = _ =>
                        {
                            _showWorkgroupsPopover = false;
                            Invalidate();
                            ApplyPreset(preset);
                        }
                    };
                    row.Attributes["data-home-popover-preset-id"] = preset.Id.ToString("N");
                    row.Children.Add(FluentIcon.Create(AppIcons.SquareMultiple, 14, dark ? "#93C5FD" : "#2463D4"));
                    row.Children.Add(new Span(preset.Name)
                    {
                        Style = "flex:1;min-width:0;font-size:12px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                    row.Children.Add(new Span($"{preset.Session.Paths.Length}")
                    {
                        Style = "font-size:10.5px;color:var(--text-muted);flex-shrink:0;"
                    });
                    popover.Children.Add(row);
                }
            }
            popover.Children.Add(new Div { Style = "height:1px;background:var(--sidebar-divider);margin:4px 2px;" });
            var settingsRow = new Div
            {
                Class = "sidebar-item",
                Style = "height:28px;padding:0 8px;gap:8px;font-size:12px;color:var(--text-secondary);",
                OnClick = _ =>
                {
                    _showWorkgroupsPopover = false;
                    _openPage("Settings");
                }
            };
            settingsRow.Children.Add(FluentIcon.Create(AppIcons.Settings, 13, dark ? "#A4AAB5" : "#59606B"));
            settingsRow.Children.Add(new Span("打开设置…"));
            popover.Children.Add(settingsRow);
            wrap.Children.Add(WrapPopupGlass(popover, "position:absolute;top:28px;right:0;width:236px;z-index:82;", radius: 10f, contentStyle: "padding:8px;"));
        }

        return wrap;
    }

    private void ApplyPreset(TabGroupPreset preset)
    {
        if (OnApplyPreset != null)
        {
            OnApplyPreset(preset);
            return;
        }
        FireAndForget(ApplyPresetFallbackAsync(preset), "HomeDashboard.ApplyPreset");
    }

    private async Task ApplyPresetFallbackAsync(TabGroupPreset preset)
    {
        string? firstValidPath;
        try
        {
            var validator = CanRestorePresetFolderOverrideForTests ?? TabGroupCoordinator.CanRestoreFolder;
            firstValidPath = await Task.Run(() =>
                preset.Session.Paths.FirstOrDefault(p => !string.IsNullOrEmpty(p) && validator(p)))
                .ConfigureAwait(false);
        }
        catch
        {
            firstValidPath = null;
        }

        void Finish()
        {
            if (!string.IsNullOrEmpty(firstValidPath))
                _navigate(firstValidPath);
            else
                ToastManager.Show(Loc("tabs.preset.unavailable", $"工作组「{preset.Name}」暂无可访问目录"), "error", 2200);
        }

        if (Dispatcher.UIThread.CheckAccess())
            Finish();
        else
            Dispatcher.UIThread.Post(Finish);
    }

    /* ============================================================
       MODULE 2 & 3: Equal-Height Bento Row (常用目录 + 刚刚处理)
       ============================================================ */
    private Node BuildFrequentFoldersSection(bool hideWorkgroupsLink, bool dark)
    {
        var section = new Div
        {
            Style = _showWorkgroupsPopover && !hideWorkgroupsLink
                ? "position:relative;z-index:40;display:flex;flex-direction:column;gap:8px;min-width:0;"
                : "display:flex;flex-direction:column;gap:8px;min-width:0;"
        };
        var hdr = new Div
        {
            Style = _showWorkgroupsPopover && !hideWorkgroupsLink
                ? "position:relative;z-index:40;display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:26px;min-height:26px;"
                : "display:flex;flex-direction:row;align-items:center;justify-content:space-between;height:26px;min-height:26px;"
        };
        hdr.Children.Add(new Span(Loc("home.section.frequent_folders", "常用目录")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });
        if (!hideWorkgroupsLink)
            hdr.Children.Add(BuildWorkgroupsLink(Loc("home.action.workgroups", "工作组"), dark));
        section.Children.Add(hdr);

        var card = new Div
        {
            Class = "home-card-surface",
            Style = ThemeStylesheet.IsThemedBackdrop
                ? "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;background:transparent;box-shadow:none;"
                : "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;box-shadow:none;"
        };
        var rows = _frequentFolders;

        if (rows.Count == 0)
        {
            if (_hasFrequentFolders || (_workspace == null && _pinned == null))
                card.Children.Add(BuildEmptyHint(Loc("home.empty.workspaces", "访问常用目录或保存工作组后，会显示在这里。")));
        }
        else
        {
            foreach (var item in rows)
            {
                var row = new Div
                {
                    Class = "home-row-container",
                    Style = "justify-content:space-between;gap:12px;padding:6px 8px;border-radius:7px;cursor:pointer;min-width:0;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(item.FullPath, isDirectory: true);
                    }
                };
                WireDragOut(row, item.FullPath, isDir: true);
                row.Attributes["title"] = item.FullPath;

                var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
                left.Children.Add(BuildEntryIcon(item.FullPath, isDir: true, size: 24, dark: dark));

                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                var titleRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
                // Use flex-shrink:1 (not flex:1) so Git branch pill sits right beside the name like Avalonia StackPanel
                titleRow.Children.Add(new Span(item.Name)
                {
                    Style = "flex-shrink:1;min-width:0;font-size:13px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                if (!string.IsNullOrEmpty(item.GitBranch))
                {
                    var gitShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
                    titleRow.Children.Add(new Span(item.GitBranch)
                    {
                        Class = "home-git-pill",
                        Style = $"display:inline-flex;align-items:center;flex-shrink:0;max-width:96px;padding:1px 5px;border-radius:4px;background:var(--home-card-subtle);{gitShadow}font-family:var(--font-mono);font-size:10px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                    });
                }
                labels.Children.Add(titleRow);
                labels.Children.Add(new Span(item.ParentPath)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                left.Children.Add(labels);
                row.Children.Add(left);

                // Hover swap matching Avalonia HomeDashboard.axaml.cs: timestamp → Open in New Tab / Locate
                row.Children.Add(BuildRightHoverSlot(
                    item.LastUsedUtc != default ? FormatRelativeTime(item.LastUsedUtc) : "",
                    [
                        (AppIcons.Plus, Loc("home.action.open_in_new_tab", "在新页签中打开"), () => OpenInNewTab(item.FullPath)),
                        (AppIcons.Location, Loc("home.action.locate", "在文件夹中定位"), () => RevealPath(item.FullPath))
                    ]));

                card.Children.Add(row);
            }
        }

        section.Children.Add(WrapHomeSurface(card, hostStyle: "flex:1;min-width:0;", radius: 10f));
        return section;
    }

    private Node BuildInboxSection(bool dark)
    {
        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;height:26px;min-height:26px;" };
        hdr.Children.Add(new Span(Loc("home.section.inbox", "刚刚处理")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });

        hdr.Children.Add(BuildMiniSegmented(
            [
                (HomeInboxFilter.All, Loc("home.inbox.all", "全部")),
                (HomeInboxFilter.Downloads, Loc("home.inbox.downloads", "下载")),
                (HomeInboxFilter.Edited, Loc("home.inbox.edited", "最近使用"))
            ],
            _inboxFilter,
            next =>
            {
                _inboxFilter = next;
                if (_snapshotCache.TryGetRecent(next, out var cached))
                {
                    _recentItems = cached;
                    _hasRecent = true;
                }
                FireAndForget(LoadRecentFilesAsync(CancellationToken.None));
                Invalidate();
            }));
        section.Children.Add(hdr);

        var card = new Div
        {
            Class = "home-card-surface",
            Style = ThemeStylesheet.IsThemedBackdrop
                ? "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;background:transparent;box-shadow:none;"
                : "position:relative;z-index:1;flex:1;min-height:180px;padding:6px;gap:1px;min-width:0;box-shadow:none;"
        };
        var homeDir = ResolveHomeDir();

        if (_recentItems.Count == 0)
        {
            if (_hasRecent || _workspace == null)
                card.Children.Add(BuildEmptyHint(Loc("home.empty.inbox", "暂时没有近期文件。")));
        }
        else
        {
            foreach (var item in _recentItems)
            {
                var name = Path.GetFileName(item.Path);
                if (string.IsNullOrEmpty(name)) name = item.Path;
                var parent = HomePathFormatting.FormatParentPath(item.Path, homeDir);

                var row = new Div
                {
                    Class = "home-row-container",
                    Style = "justify-content:space-between;gap:12px;padding:6px 8px;border-radius:7px;cursor:pointer;min-width:0;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(item.Path, item.IsDirectory);
                    }
                };
                WireDragOut(row, item.Path, item.IsDirectory);
                row.Attributes["title"] = item.Path;

                var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
                left.Children.Add(BuildEntryIcon(item.Path, item.IsDirectory, size: 24, dark: dark));

                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                labels.Children.Add(new Span(name)
                {
                    Style = "min-width:0;font-size:13px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                labels.Children.Add(new Span(parent)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                left.Children.Add(labels);
                row.Children.Add(left);

                // Hover swap matching Avalonia HomeDashboard.axaml.cs: timestamp → Quick Preview / Locate
                row.Children.Add(BuildRightHoverSlot(
                    item.TimestampUtc != default ? FormatRelativeTime(item.TimestampUtc) : "",
                    [
                        (AppIcons.Eye, Loc("home.action.preview", "快速预览"), () => PreviewPath(item.Path, item.IsDirectory)),
                        (AppIcons.Location, Loc("home.action.locate", "在文件夹中定位"), () => RevealPath(item.Path))
                    ]));

                card.Children.Add(row);
            }
        }

        section.Children.Add(WrapHomeSurface(card, hostStyle: "flex:1;min-width:0;", radius: 10f));
        return section;
    }

    /* ============================================================
       MODULE 4: Unified Collections & Tags
       ============================================================ */
    private Node BuildCollectionsSection(bool dark)
    {
        var isGrid = string.Equals(_prefs.CollectionViewMode, HomeCollectionViewModes.Grid, StringComparison.OrdinalIgnoreCase);

        var section = new Div { Style = "display:flex;flex-direction:column;gap:8px;min-width:0;" };
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;height:26px;min-height:26px;" };
        hdr.Children.Add(new Span(Loc("home.section.collections", "收藏与标签")) { Style = "font-size:13px;line-height:18px;font-weight:600;color:var(--text-primary);" });

        hdr.Children.Add(BuildMiniSegmented(
            [
                (HomeCollectionViewModes.List, Loc("home.collections.view_list", "列表")),
                (HomeCollectionViewModes.Grid, Loc("home.collections.view_grid", "网格"))
            ],
            isGrid ? HomeCollectionViewModes.Grid : HomeCollectionViewModes.List,
            mode => SaveSectionPrefs(_prefs with { CollectionViewMode = mode })));

        section.Children.Add(hdr);

        var activePaths = GetActiveCollectionPaths();
        var activeTag = GetActiveTag();
        var dropStyle = _collectionsDropActive
            ? "box-shadow:0 0 0 1.5px var(--accent);background:var(--accent-medium);"
            : (ThemeStylesheet.IsThemedBackdrop ? "background:transparent;box-shadow:none;" : "box-shadow:none;");
        var card = new Div
        {
            Class = _collectionsDropActive ? "home-card-surface drop-target" : "home-card-surface",
            Style = $"position:relative;z-index:1;padding:0;gap:0;overflow:hidden;min-width:0;{dropStyle}",
            OnDragEnter = HandleCollectionsDragOver,
            OnDragOver = HandleCollectionsDragOver,
            OnDragLeave = _ =>
            {
                if (_collectionsDropActive)
                {
                    _collectionsDropActive = false;
                    Invalidate();
                }
            },
            OnDrop = HandleCollectionsDrop
        };

        // Top toolbar: colored tag pills + "+ 新建标签" + subtle hairline bottom divider
        var toolbar = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;padding:10px 12px 4px 12px;border-bottom:1px solid var(--home-card-divider);"
        };
        toolbar.Children.Add(BuildTagPill(AllTagKey, Loc("home.collections.all", "全部"), _pathTags.Count, null));
        foreach (var tag in _loadedTags)
        {
            var key = TagKey(tag);
            var count = _tagPaths.TryGetValue(key, out var list) ? list.Count : 0;
            if (count == 0 && !tag.IsCustom) continue;
            toolbar.Children.Add(BuildTagPill(key, tag.DisplayName, count, tag.ColorHex));
        }
        toolbar.Children.Add(BuildAddTagPill());
        card.Children.Add(toolbar);

        var visiblePaths = activePaths.Take(_collectionVisibleLimit).ToArray();
        var remaining = Math.Max(0, activePaths.Length - visiblePaths.Length);
        List<string>? missingMeta = null;

        if (visiblePaths.Length == 0)
        {
            if (_hasCollections || _tags == null)
            {
                var emptyText = activeTag != null
                    ? LocFmt("home.empty.tag_folder", "“{0}”下还没有文件，可将文件直接拖到这里收藏。", activeTag.DisplayName)
                    : Loc("home.empty.collections", "还没有收藏项目。新建标签，或将文件拖到上方标签胶囊中即可收藏。");
                card.Children.Add(BuildEmptyHint(emptyText));
            }
        }
        else if (isGrid)
        {
            // Exact Views/HomeDashboard.axaml.cs CreateCollectionGridTile: 206px horizontal tiles in WrapPanel
            var grid = new Div
            {
                Style = "display:flex;flex-direction:row;flex-wrap:wrap;padding:10px 4px 4px 12px;"
            };
            var homeDir = ResolveHomeDir();
            var tileShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-settings);";
            foreach (var p in visiblePaths)
            {
                var hasMeta = _collectionMeta.TryGetValue(p, out var meta);
                if (!hasMeta) (missingMeta ??= []).Add(p);
                var isDir = meta?.IsDirectory ?? false;
                var name = Path.GetFileName(p);
                if (string.IsNullOrEmpty(name)) name = p;
                var parent = HomePathFormatting.FormatParentPath(p, homeDir);
                var tile = new Div
                {
                    Class = "home-grid-tile",
                    Style = $"width:206px;min-height:54px;margin:0 8px 8px 0;padding:8px 10px;border-radius:10px;background:var(--home-card-subtle);{tileShadow}display:flex;flex-direction:row;align-items:center;gap:10px;cursor:pointer;box-sizing:border-box;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(p, isDir);
                    }
                };
                WireDragOut(tile, p, isDir);
                tile.Attributes["title"] = p;
                tile.Children.Add(BuildEntryIcon(p, isDir, size: 26, dark: dark));
                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                labels.Children.Add(new Span(name)
                {
                    Style = "min-width:0;font-size:12px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                labels.Children.Add(new Span(parent)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                tile.Children.Add(labels);
                grid.Children.Add(tile);
            }
            card.Children.Add(grid);
        }
        else
        {
            var listWrap = new Div { Style = "display:flex;flex-direction:column;gap:1px;padding:6px;min-width:0;" };
            var homeDir = ResolveHomeDir();
            foreach (var p in visiblePaths)
            {
                var hasMeta = _collectionMeta.TryGetValue(p, out var meta);
                if (!hasMeta) (missingMeta ??= []).Add(p);
                var isDir = meta?.IsDirectory ?? false;
                var name = Path.GetFileName(p);
                if (string.IsNullOrEmpty(name)) name = p;
                var parent = HomePathFormatting.FormatParentPath(p, homeDir);

                var row = new Div
                {
                    Class = "home-row-container",
                    Style = "justify-content:space-between;gap:10px;padding:6px 8px;border-radius:7px;cursor:pointer;min-width:0;",
                    OnClick = _ =>
                    {
                        if (ConsumeSuppressedClick()) return;
                        OpenPath(p, isDir);
                    },
                    OnPointerEnter = _ => _hoveredCollectionPath = p,
                    OnPointerLeave = _ => { if (string.Equals(_hoveredCollectionPath, p, StringComparison.Ordinal)) _hoveredCollectionPath = null; }
                };
                WireDragOut(row, p, isDir);
                row.Attributes["title"] = p;

                var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
                left.Children.Add(BuildEntryIcon(p, isDir, size: 24, dark: dark));

                var labels = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
                var titleLine = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
                titleLine.Children.Add(new Span(name)
                {
                    Style = "flex-shrink:1;min-width:0;font-size:13px;line-height:16px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                labels.Children.Add(titleLine);
                labels.Children.Add(new Span(parent)
                {
                    Style = "min-width:0;font-size:11px;line-height:14px;color:var(--text-muted);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                left.Children.Add(labels);
                row.Children.Add(left);

                // Inline tag chips when viewing "全部"
                if (_activeTagKey == AllTagKey && _pathTags.TryGetValue(p, out var itemTags) && itemTags.Count > 0)
                {
                    var chipRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;" };
                    var chipShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
                    foreach (var t in itemTags.Take(2))
                    {
                        var chip = new Div
                        {
                            Style = $"display:inline-flex;flex-direction:row;align-items:center;gap:4px;padding:1px 6px;border-radius:999px;background:var(--home-card-subtle);{chipShadow}"
                        };
                        if (!string.IsNullOrEmpty(t.ColorHex))
                        {
                            chip.Children.Add(new Div
                            {
                                Style = $"width:6px;height:6px;border-radius:999px;background:{t.ColorHex};flex-shrink:0;"
                            });
                        }
                        chip.Children.Add(new Span(t.DisplayName)
                        {
                            Style = "font-size:10px;line-height:14px;color:var(--text-muted);white-space:nowrap;"
                        });
                        chipRow.Children.Add(chip);
                    }
                    row.Children.Add(chipRow);
                }

                // Inline script run pill (or setup pill for unconfigured scripts) matching Avalonia HomeDashboard
                if (!isDir && DistributionChannel.SupportsSystemIntegration && _workspace != null && _scriptRunner != null && Path.IsPathFullyQualified(p))
                {
                    var cmds = meta?.ScriptCommands ?? [];
                    if (cmds.Count > 0)
                    {
                        var primary = cmds[0];
                        var isStop = primary.MenuIcon == HomeScriptMenuIcon.Stop;
                        var runPill = new Div
                        {
                            Class = "home-script-run",
                            Style = "flex-shrink:0;",
                            OnPointerDown = e => e.StopPropagation(),
                            OnClick = e =>
                            {
                                e.StopPropagation();
                                FireAndForget(RunScriptAsync(p, primary));
                            }
                        };
                        runPill.Attributes["title"] = primary.Command;
                        runPill.Children.Add(FluentIcon.Create(
                            isStop ? AppIcons.Stop : AppIcons.Play,
                            10,
                            isStop ? (dark ? "#F87171" : "#E52636") : (dark ? "#6FD196" : "#23784D")));
                        runPill.Children.Add(new Span(primary.Name));
                        row.Children.Add(runPill);
                    }
                    else if (meta?.IsScript ?? HomeScriptCommand.IsScript(p))
                    {
                        var setupPill = new Div
                        {
                            Class = "home-script-run",
                            Style = "flex-shrink:0;background:var(--home-script-setup-bg);color:var(--home-script-setup-fg);",
                            OnPointerDown = e => e.StopPropagation(),
                            OnClick = e =>
                            {
                                e.StopPropagation();
                                OpenScriptCommandsDialog(p);
                            }
                        };
                        setupPill.Attributes["title"] = Loc("编辑脚本命令…", "编辑脚本命令…");
                        setupPill.Children.Add(new Span(Loc("home.script.configure", "配置命令")));
                        row.Children.Add(setupPill);
                    }
                }

                row.Children.Add(BuildRightHoverSlot(
                    meta?.MetaText ?? "",
                    [
                        (AppIcons.Eye, Loc("home.action.preview", "快速预览"), () => PreviewPath(p, isDir)),
                        (AppIcons.Location, Loc("home.action.locate", "在文件夹中定位"), () => RevealPath(p))
                    ]));

                listWrap.Children.Add(row);
            }

            card.Children.Add(listWrap);
        }

        if (missingMeta != null)
            QueueEnsureCollectionMeta(missingMeta);

        if (remaining > 0)
        {
            var moreWrap = new Div { Style = "display:flex;justify-content:center;padding:2px 0 10px 0;" };
            moreWrap.Children.Add(BuildSectionLink(
                LocFmt("home.collections.show_more", "显示更多（还有 {0} 项）", remaining),
                () =>
                {
                    _collectionVisibleLimit += CollectionPageSize;
                    Invalidate();
                }));
            card.Children.Add(moreWrap);
        }

        section.Children.Add(WrapHomeSurface(card, hostStyle: "min-width:0;", radius: 10f));
        return section;
    }

    private Node BuildAddTagPill()
    {
        var pill = new Div
        {
            Style = "height:26px;padding:0 10px;margin:0 6px 6px 0;border-radius:999px;background:transparent;border:1px solid var(--home-card-border);display:inline-flex;flex-direction:row;align-items:center;cursor:pointer;transition:background-color 110ms ease,border-color 110ms ease,color 110ms ease;",
            OnClick = _ => OpenCreateTagDialog()
        };
        pill.Children.Add(new Span("+ " + Loc("home.tag.new", "新建标签"))
        {
            Style = "font-size:12px;font-weight:500;color:var(--text-muted);white-space:nowrap;"
        });
        return pill;
    }

    private void OpenCreateTagDialog()
    {
        if (_tags == null)
        {
            OnManageCollections?.Invoke();
            return;
        }
        var draft = "";
        long modalId = 0;
        void Submit()
        {
            var trimmed = draft.Trim();
            if (string.IsNullOrEmpty(trimmed)) return;
            AwModalHost.Close(modalId);
            FireAndForget(CreateTagAsync(trimmed), "HomeCreateTag");
        }
        modalId = AwModalHost.Show(
            Loc("home.tag.create_title", "新建标签"),
            _ =>
            {
                var root = new Div { Style = "display:flex;flex-direction:column;padding:16px;gap:12px;" };
                root.Children.Add(new global::AwAUI.UI.Input
                {
                    Style = "height:32px;padding:0 10px;border-radius:7px;background:var(--dialog-group-bg);box-shadow:var(--shadow-control);border:none;outline:none;font-size:13px;color:var(--text-primary);",
                    Placeholder = Loc("home.tag.create_title", "新建标签"),
                    Value = draft,
                    OnInput = e => draft = e.Value ?? "",
                    OnSubmit = _ => Submit()
                });
                var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:4px;" };
                footer.Children.Add(GlobalControls.Button(Loc("取消", "取消"), () => AwModalHost.Close(modalId), "secondary", compact: true));
                footer.Children.Add(GlobalControls.Button(Loc("确定", "确定"), Submit, "primary", compact: true));
                root.Children.Add(footer);
                return root;
            },
            width: 340,
            onEnterConfirm: Submit);
    }

    private async Task CreateTagAsync(string name)
    {
        if (_tags == null) return;
        try
        {
            await _tags.CreateTagAsync(name).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => FireAndForget(LoadCollectionsAsync(CancellationToken.None), "ReloadTags"));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show(ex.Message, "error"));
        }
    }

    private Node BuildTagPill(string key, string label, int count, string? colorHex)
    {
        var active = string.Equals(_activeTagKey, key, StringComparison.Ordinal);
        var bg = active ? "var(--interaction-selected)" : "var(--home-card-subtle)";
        var fg = active ? "var(--accent)" : "var(--text-secondary)";
        var pillShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";

        var pill = new Div
        {
            Style = $"height:26px;padding:0 10px;margin:0 6px 6px 0;border-radius:999px;background:{bg};{pillShadow}display:inline-flex;flex-direction:row;align-items:center;gap:6px;cursor:pointer;transition:background-color 110ms ease;",
            OnClick = _ =>
            {
                _activeTagKey = key;
                _collectionVisibleLimit = CollectionPageSize;
                Invalidate();
            }
        };
        if (!string.IsNullOrEmpty(colorHex))
        {
            pill.Children.Add(new Div
            {
                Style = $"width:7px;height:7px;border-radius:999px;background:{colorHex};flex-shrink:0;"
            });
        }
        pill.Children.Add(new Span(label)
        {
            Style = $"font-size:12px;font-weight:500;color:{fg};white-space:nowrap;"
        });
        pill.Children.Add(new Span(count.ToString())
        {
            Style = $"font-size:11px;color:{(active ? "var(--accent)" : "var(--text-muted)")};"
        });
        return pill;
    }

    /* ============================================================
       Shared compact HomeDashboard controls
       ============================================================ */
    private Node BuildEntryIcon(string path, bool isDir, int size, bool dark)
    {
        var slotW = size + 2;
        var slot = new Div
        {
            Style = $"width:{slotW}px;height:{size}px;display:flex;align-items:center;justify-content:center;flex-shrink:0;"
        };

        if (isDir)
        {
            try
            {
                var bmp = SvgIconCache.GetFolderIcon(size * 2);
                if (bmp.NativeBitmap is { } awBmp)
                {
                    slot.Children.Add(new Image
                    {
                        Source = ImageSource.FromBitmap(awBmp),
                        Width = size,
                        Height = size,
                        Style = $"width:{size}px;height:{size}px;object-fit:contain;flex-shrink:0;"
                    });
                    return slot;
                }
            }
            catch { }

            slot.Children.Add(FluentIcon.Create(AppIcons.FolderSolid, size, dark ? "#59DBFE" : "#29C5F6"));
            return slot;
        }

        // Photo / previewable file thumbnail (matches Controls/HomeFileImage.cs)
        if (_thumbCache.TryGetValue(path, out var thumbBmp) && thumbBmp?.NativeBitmap is { } awThumb)
        {
            slot.Children.Add(new Image
            {
                Source = ImageSource.FromBitmap(awThumb),
                Width = size,
                Height = size,
                Style = $"width:{size}px;height:{size}px;object-fit:contain;border-radius:3px;box-shadow:var(--shadow-thumbnail);flex-shrink:0;"
            });
            return slot;
        }

        if (_thumbnails != null && CanRequestHomeThumbnail(_thumbnails, path) && _thumbInflight.TryAdd(path, 1))
            FireAndForget(LoadThumbnailIntoCacheAsync(_snapshotCache, _thumbnails, path, QueueThumbInvalidate), "HomeThumb");

        // File type badge icon via SvgIconCache + FileIconResolver (matches FileEntryToIconConverter)
        try
        {
            var name = Path.GetFileName(path);
            var ext = Path.GetExtension(name);
            var iconKey = FileIconResolver.ResolveIconKey(ext, name);
            var fileBmp = SvgIconCache.GetFileIcon(iconKey, ext, size * 2);
            if (fileBmp.NativeBitmap is { } awFile)
            {
                slot.Children.Add(new Image
                {
                    Source = ImageSource.FromBitmap(awFile),
                    Width = size,
                    Height = size,
                    Style = $"width:{size}px;height:{size}px;object-fit:contain;flex-shrink:0;"
                });
                return slot;
            }
        }
        catch { }

        slot.Children.Add(FluentIcon.Create(
            HomeFolderTransitionView.ResolveIconPath(path, false),
            size - 2,
            HomeFolderTransitionView.ResolveIconColor(path, dark)));
        return slot;
    }

    private static bool CanRequestHomeThumbnail(IThumbnailService thumbnails, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathRooted(path))
            return false;
        var ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return false;
        return MacThumbnailService.SupportsThumbnailExtension(ext) || thumbnails.IsImageFile(ext);
    }

    private void QueueThumbInvalidate()
    {
        if (Interlocked.Exchange(ref _thumbInvalidateQueued, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Volatile.Write(ref _thumbInvalidateQueued, 0);
            if (IsMounted) Invalidate();
        });
    }

    private static async Task LoadThumbnailIntoCacheAsync(
        HomeSnapshotCache cache,
        IThumbnailService thumbnails,
        string path,
        Action? onLoaded)
    {
        try
        {
            var bmp = await thumbnails.GetThumbnailBitmapAsync(path, 64, CancellationToken.None).ConfigureAwait(false);
            if (cache.ThumbCache.Count >= MaxThumbCacheEntries && !cache.ThumbCache.ContainsKey(path))
                cache.ThumbCache.Clear();
            cache.ThumbCache[path] = bmp;
            if (bmp != null)
                onLoaded?.Invoke();
        }
        catch
        {
            if (cache.ThumbCache.Count < MaxThumbCacheEntries)
                cache.ThumbCache[path] = null;
        }
        finally
        {
            cache.ThumbInflight.TryRemove(path, out _);
        }
    }

    private static Node BuildSectionLink(string label, Action onClick, bool stopPropagation = false)
    {
        var link = new Div
        {
            Class = "btn ghost",
            Style = "height:24px;min-height:24px;padding:0 8px;border-radius:7px;font-size:12px;color:var(--text-muted);font-weight:400;",
            OnClick = e =>
            {
                if (stopPropagation) e.StopPropagation();
                onClick();
            }
        };
        link.Children.Add(new Span(label));
        return link;
    }

    private static Node BuildMiniSegmented<T>(IReadOnlyList<(T Value, string Label)> items, T activeValue, Action<T> onSelect)
    {
        var trackShadow = ThemeStylesheet.IsThemedBackdrop ? "border:0.5px solid var(--home-card-divider);" : "box-shadow:var(--shadow-sm);";
        var track = new Div
        {
            Style = $"background:var(--home-mini-seg-bg);border-radius:7px;padding:2px;{trackShadow}display:inline-flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;"
        };
        foreach (var (value, label) in items)
        {
            var active = EqualityComparer<T>.Default.Equals(value, activeValue);
            var seg = new Div
            {
                Style = $"height:22px;padding:0 8px;border-radius:5px;display:inline-flex;align-items:center;justify-content:center;font-size:11px;font-weight:500;white-space:nowrap;cursor:pointer;background:{(active ? "var(--home-card-subtle)" : "transparent")};color:{(active ? "var(--text-primary)" : "var(--text-secondary)")};transition:background-color 110ms ease,color 110ms ease;",
                OnClick = _ => onSelect(value)
            };
            seg.Children.Add(new Span(label));
            track.Children.Add(seg);
        }
        return track;
    }

    private static Node WrapHomeSurface(Div body, string? hostStyle = null, float radius = 10f)
    {
        if (ThemeStylesheet.IsThemedBackdrop)
        {
            return new Div
            {
                Style = $"position:relative;overflow:visible;border-radius:{radius:0.#}px;display:flex;flex-direction:column;{hostStyle}",
                Children =
                {
                    new AwBackdropGlassSurface
                    {
                        CornerRadius = radius,
                        OuterShadow = ShadowPreset.SettingsSurface,
                        RimThickness = 0.5f,
                        InlineStyle = "flex:1;min-height:0;width:100%;",
                        Child = body
                    }
                }
            };
        }

        return GlobalControls.OuterShadowCard(ShadowPreset.SettingsSurface, radius, body, hostStyle);
    }

    private static Node WrapPopupGlass(Node inner, string hostStyle, float radius = 10f, string? contentStyle = null) => new Div
    {
        Style = $"{hostStyle}overflow:visible;",
        OnClick = e => e.StopPropagation(),
        Children =
        {
            new AwBackdropGlassSurface
            {
                CornerRadius = radius,
                IsPopupGlass = true,
                ForceLiveBlur = true,
                OuterShadow = ShadowPreset.PopupGlass,
                RimThickness = 0.5f,
                ContentStyle = contentStyle,
                Child = inner
            }
        }
    };

    private static Node BuildRightHoverSlot(
        string timestampText,
        IReadOnlyList<(string IconPath, string Tooltip, Action OnClick)> actions)
    {
        var slot = new Div
        {
            Style = "position:relative;min-width:60px;height:26px;display:flex;align-items:center;justify-content:flex-end;flex-shrink:0;"
        };

        slot.Children.Add(new Span(timestampText)
        {
            Class = "home-row-meta",
            Style = "font-size:11px;line-height:14px;color:var(--text-muted);white-space:nowrap;pointer-events:none;"
        });

        var actionBar = new Div
        {
            Class = "home-row-actions",
            Style = "position:absolute;right:0;top:0;bottom:0;display:flex;flex-direction:row;align-items:center;gap:2px;",
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e => e.StopPropagation()
        };
        foreach (var (iconPath, tooltip, handler) in actions)
        {
            actionBar.Children.Add(GlobalControls.Button(null, handler, "ghost", iconPath: iconPath, iconSize: 13, title: tooltip, isIconOnly: true));
        }
        slot.Children.Add(actionBar);
        return slot;
    }

    private static Node BuildEmptyHint(string text) => new Div
    {
        Style = "flex:1;display:flex;align-items:center;justify-content:center;padding:22px 16px;text-align:center;color:var(--text-muted);font-size:12px;",
        Children = { new Span(text) }
    };

    /* ============================================================
       Actions & Helpers
       ============================================================ */
    private string[] GetActiveCollectionPaths()
    {
        if (_activeTagKey == AllTagKey)
            return _allUniqueCollectionPaths;
        return _tagPaths.TryGetValue(_activeTagKey, out var list) ? [.. list] : [];
    }

    private void OpenCollectionOverlay(string[] paths)
    {
        FileTag? activeTag = _activeTagKey == AllTagKey
            ? null
            : _loadedTags.FirstOrDefault(t => string.Equals(TagKey(t), _activeTagKey, StringComparison.Ordinal));
        var title = activeTag?.DisplayName ?? "全部收藏";
        var accent = activeTag?.ColorHex;
        var homeDir = ResolveHomeDir();

        var items = paths.Select(p =>
        {
            var isDir = Directory.Exists(p);
            var name = Path.GetFileName(p);
            if (string.IsNullOrEmpty(name)) name = p;
            return new HomeFolderOverlayItem(
                p,
                name,
                isDir,
                KindText: isDir ? "文件夹" : Path.GetExtension(p).TrimStart('.').ToUpperInvariant(),
                Subtitle: HomePathFormatting.FormatParentPath(p, homeDir));
        }).ToArray();

        _expandedOverlay = new ExpandedCollectionState(activeTag, title, accent, items);
        Invalidate();
    }

    private async Task TogglePinAsync(string path, string displayName, bool currentlyPinned)
    {
        if (_pinned == null)
        {
            ToastManager.Show("固定服务未初始化", "error");
            return;
        }
        try
        {
            if (currentlyPinned)
            {
                await _pinned.UnpinAsync(path).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => ToastManager.Show($"已取消固定「{displayName}」", "info", 1600));
            }
            else
            {
                await _pinned.PinAsync(path, displayName).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() => ToastManager.Show($"已固定「{displayName}」到侧栏", "success", 1600));
            }
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show(ex.Message, "error"));
        }
    }

    private async Task<bool> RenameCollectionTagAsync(FileTag tag, string newName)
    {
        if (_tags == null) return false;
        try
        {
            await _tags.RenameTagAsync(tag, newName).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => ToastManager.Show($"已重命名为「{newName}」", "success"));
            return true;
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"重命名失败：{ex.Message}", "error"));
            return false;
        }
    }

    private async Task EjectDiskAsync(DiskInfo disk)
    {
        if (_volumes == null) return;
        try
        {
            var result = await _volumes.EjectVolumeWithResultAsync(disk.Path).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (result.Success)
                {
                    ToastManager.Show($"已推出 {disk.Name}", "success");
                    FireAndForget(LoadDisksAsync(CancellationToken.None));
                }
                else
                {
                    ToastManager.Show(result.ErrorMessage ?? $"无法推出 {disk.Name}", "error");
                }
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show(ex.Message, "error"));
        }
    }

    private string? ResolvePreferredScriptPath(string[] activePaths)
    {
        if (!string.IsNullOrEmpty(_hoveredCollectionPath) &&
            !Directory.Exists(_hoveredCollectionPath) &&
            HomeScriptCommand.IsScript(_hoveredCollectionPath))
            return _hoveredCollectionPath;

        return activePaths.FirstOrDefault(p => !Directory.Exists(p) && HomeScriptCommand.IsScript(p))
            ?? _allUniqueCollectionPaths.FirstOrDefault(p => !Directory.Exists(p) && HomeScriptCommand.IsScript(p))
            ?? _recentItems.Select(r => r.Path).FirstOrDefault(p => !Directory.Exists(p) && HomeScriptCommand.IsScript(p));
    }

    private void OpenScriptCommandsDialog(string scriptPath)
    {
        if (_workspace == null)
        {
            _onOpenScriptEditor?.Invoke();
            return;
        }
        var current = _workspace.GetCommands(scriptPath)
            .Select(c => (
                c.Name,
                c.Command,
                c.MenuIcon switch
                {
                    HomeScriptMenuIcon.Start => "play",
                    HomeScriptMenuIcon.Stop => "stop",
                    _ => "none"
                }))
            .ToList();

        if (current.Count == 0 && HomeScriptCommand.IsScript(scriptPath))
        {
            var def = HomeScriptCommand.Create(scriptPath);
            current.Add((def.Name, def.Command, "play"));
        }

        AwCoreDialogs.ShowHomeScriptCommandsDialog(current, saved =>
        {
            var commands = saved
                .Where(s => !string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.Command))
                .Select(s =>
                {
                    var menuIcon = s.Icon.Trim().ToLowerInvariant() switch
                    {
                        "play" or "start" => HomeScriptMenuIcon.Start,
                        "stop" or "interrupt" => HomeScriptMenuIcon.Stop,
                        _ => HomeScriptMenuIcon.None
                    };
                    return new HomeScriptCommand(
                        Guid.NewGuid().ToString("N"),
                        s.Name.Trim(),
                        s.Command,
                        HomeScriptCommand.DefaultShell)
                    {
                        MenuIcon = menuIcon
                    };
                })
                .ToList();
            try
            {
                _workspace.SaveCommands(scriptPath, commands);
                ToastManager.Show($"已保存 {commands.Count} 条脚本命令", "success", 1600);
                Invalidate();
            }
            catch (Exception ex)
            {
                ToastManager.Show($"保存脚本命令失败：{ex.Message}", "error");
            }
        });
    }

    private async Task RunScriptAsync(string scriptPath, HomeScriptCommand command)
    {
        if (_scriptRunner == null)
        {
            ToastManager.Show("脚本运行器未初始化", "error");
            return;
        }
        try
        {
            await _scriptRunner.RunAsync(scriptPath, command).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() => ToastManager.Show($"已启动「{command.Name}」", "success"));
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"运行失败：{ex.Message}", "error"));
        }
    }

    private void WireDragOut(Div element, string path, bool isDir)
    {
        element.OnPointerDown = e =>
        {
            if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
            _dragPendingPath = path;
            _dragPendingStart = e.Position;
            _suppressNextClick = false;
        };
        element.OnPointerMove = e =>
        {
            if (!string.Equals(_dragPendingPath, path, StringComparison.Ordinal)) return;
            if ((e.Buttons & global::AwAUI.Platform.PointerButtons.Left) == 0)
            {
                _dragPendingPath = null;
                return;
            }
            var dx = Math.Abs(e.Position.X - _dragPendingStart.X);
            var dy = Math.Abs(e.Position.Y - _dragPendingStart.Y);
            if (dx < FileDragService.DragStartThresholdPx && dy < FileDragService.DragStartThresholdPx)
                return;
            _dragPendingPath = null;
            if (e.CurrentTarget is { } sourceEl)
            {
                _suppressNextClick = true;
                var copyOnly = e.Modifiers.HasFlag(global::AwAUI.Platform.KeyModifiers.Alt);
                FileDragService.BeginFileDrag(sourceEl, [path], copyOnly: copyOnly, primaryIsDirectory: isDir);
            }
        };
        element.OnPointerUp = _ => _dragPendingPath = null;
        element.OnPointerCancel = _ => _dragPendingPath = null;
    }

    private bool ConsumeSuppressedClick()
    {
        if (!_suppressNextClick) return false;
        _suppressNextClick = false;
        return true;
    }

    private FileTag? GetActiveTag()
        => _activeTagKey == AllTagKey
            ? null
            : _loadedTags.FirstOrDefault(t => string.Equals(TagKey(t), _activeTagKey, StringComparison.Ordinal));

    private void HandleCollectionsDragOver(DragEvent e)
    {
        var activeTag = GetActiveTag();
        var paths = FileDragService.ExtractPaths(e.Data);
        var canDrop = _tags != null && activeTag != null && paths.Count > 0;
        e.Effect = canDrop
            ? global::AwAUI.Platform.DragDropEffects.Copy
            : global::AwAUI.Platform.DragDropEffects.None;
        if (_collectionsDropActive != canDrop)
        {
            _collectionsDropActive = canDrop;
            Invalidate();
        }
    }

    private void HandleCollectionsDrop(DragEvent e)
    {
        var wasActive = _collectionsDropActive;
        _collectionsDropActive = false;
        var activeTag = GetActiveTag();
        var paths = FileDragService.ExtractPaths(e.Data)
            .Where(p => !string.IsNullOrWhiteSpace(p) && (File.Exists(p) || Directory.Exists(p)))
            .ToArray();

        if (_tags != null && activeTag != null && paths.Length > 0)
        {
            e.Effect = global::AwAUI.Platform.DragDropEffects.Copy;
            FireAndForget(ApplyTagDropAsync(paths, activeTag), "HomeCollectionsDrop");
        }
        else if (_activeTagKey == AllTagKey && paths.Length > 0)
        {
            ToastManager.Show("请先选择一个标签分类，再拖入文件添加标签", "warning", 2200);
        }

        if (wasActive) Invalidate();
    }

    private async Task ApplyTagDropAsync(IReadOnlyList<string> paths, FileTag tag)
    {
        if (_tags == null) return;
        try
        {
            await _tags.SetTagAsync(paths, tag, applied: true).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                ToastManager.Show($"已将 {paths.Count} 项添加到「{tag.DisplayName}」", "success", 1800);
                FireAndForget(LoadCollectionsAsync(CancellationToken.None), "ReloadCollections");
            });
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"添加标签失败：{ex.Message}", "error"));
        }
    }

    private void OpenPath(string path, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!_openTracker.TryClaimOpen(path)) return;

        var dir = isDirectory || Directory.Exists(path);
        var isArchive = !dir && ArchiveFormats.IsArchive(path);
        if (OnOpenEntry != null)
        {
            OnOpenEntry(isArchive ? ArchivePathHelper.Build(path, string.Empty) : path, dir || isArchive);
            if (!dir && !isArchive)
                FireAndForget(_workspace?.RecordUseAsync(path), "RecordUse");
            return;
        }
        if (dir)
        {
            _navigate(path);
            return;
        }
        if (isArchive)
        {
            _navigate(ArchivePathHelper.Build(path, string.Empty));
            return;
        }
        FireAndForget(_launcher?.OpenFileAsync(path), "OpenFile");
        FireAndForget(_workspace?.RecordUseAsync(path), "RecordUse");
    }

    private void OpenInNewTab(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (OnOpenInNewTab != null)
            OnOpenInNewTab(path);
        else
            _navigate(path);
    }

    private void PreviewPath(string path, bool isDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (OnPreviewEntry != null)
            OnPreviewEntry(path);
        else
            OpenPath(path, isDir);
    }

    private void RevealPath(string path)
        => FireAndForget(_launcher?.RevealInFinderAsync(path));

    private void CopyPath(string path)
    {
        if (_clipboard is not { } clipboard) return;
        FireAndForget(CopyPathCoreAsync(clipboard, path), "HomeCopyPath");
    }

    private static async Task CopyPathCoreAsync(IClipboardService clipboard, string path)
    {
        try
        {
            await clipboard.CopyTextAsync(path).ConfigureAwait(false);
            ToastManager.Show("已复制路径", "success", 1800);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"复制失败：{ex.Message}", "error");
        }
    }

    private static string FormatEntryMeta(bool isDir, long size, DateTime lastWriteUtc)
    {
        if (lastWriteUtc == default) return "";
        if (isDir) return FormatRelativeTime(lastWriteUtc);
        var parts = new List<string>(2);
        if (size > 0) parts.Add(DiskManagementViewModel.FormatBytes(size));
        parts.Add(FormatRelativeTime(lastWriteUtc));
        return string.Join(" · ", parts);
    }

    private static string FormatFileMeta(string path, bool isDir)
    {
        try
        {
            if (isDir)
            {
                var di = new DirectoryInfo(path);
                return di.Exists ? FormatRelativeTime(di.LastWriteTimeUtc) : "";
            }
            var fi = new FileInfo(path);
            if (!fi.Exists) return "";
            return FormatEntryMeta(false, fi.Length, fi.LastWriteTimeUtc);
        }
        catch
        {
            return "";
        }
    }

    private static string TagKey(FileTag tag)
        => $"{tag.Kind}:{FileTagCatalog.NormalizeName(tag.Name).ToUpperInvariant()}";

    private static bool IsNetworkDisk(DiskInfo disk)
    {
        var fmt = disk.Format?.ToLowerInvariant() ?? "";
        var conn = disk.Connection?.ToLowerInvariant() ?? "";
        return fmt.Contains("smb") || fmt.Contains("webdav") || fmt.Contains("nfs") || fmt.Contains("afp") || fmt.Contains("cifs")
            || conn.Contains("network") || conn.Contains("smb") || conn.Contains("webdav");
    }

    private static string FormatDiskSubtitle(DiskInfo disk)
    {
        var parts = new List<string>(2);
        if (disk.IsDiskImage) parts.Add(Loc("home.disk.kind_image", "磁盘映像"));
        else if (disk.IsExternal) parts.Add(Loc("home.disk.kind_external", "外接磁盘"));
        else parts.Add(Loc("home.disk.kind_internal", "内置卷"));
        if (!string.IsNullOrWhiteSpace(disk.Format)) parts.Add(disk.Format.ToUpperInvariant());
        return string.Join(" · ", parts);
    }

    private static string FormatRelativeTime(DateTime utc)
    {
        var elapsed = DateTime.UtcNow - utc;
        if (elapsed.TotalMinutes < 1) return Loc("最近添加", "最近添加");
        if (elapsed.TotalHours < 1) return LocFmt("{0} 分钟前", "{0} 分钟前", (int)elapsed.TotalMinutes);
        if (elapsed.TotalDays < 1) return LocFmt("{0} 小时前", "{0} 小时前", (int)elapsed.TotalHours);
        if (elapsed.TotalDays < 7) return LocFmt("{0} 天前", "{0} 天前", (int)elapsed.TotalDays);
        return utc.ToLocalTime().ToString("yyyy-MM-dd");
    }

    private static string? FindGitBranchName(string directoryPath)
    {
        try
        {
            var current = directoryPath;
            for (var depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
            {
                var dotGit = Path.Combine(current, ".git");
                string? gitDir = null;
                if (Directory.Exists(dotGit))
                    gitDir = dotGit;
                else if (File.Exists(dotGit))
                {
                    var pointer = File.ReadAllText(dotGit).Trim();
                    const string prefix = "gitdir:";
                    if (pointer.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        var raw = pointer[prefix.Length..].Trim();
                        gitDir = Path.IsPathRooted(raw) ? raw : Path.GetFullPath(Path.Combine(current, raw));
                    }
                }
                if (!string.IsNullOrEmpty(gitDir))
                {
                    var headPath = Path.Combine(gitDir, "HEAD");
                    if (!File.Exists(headPath)) return null;
                    var head = File.ReadAllText(headPath).Trim();
                    const string refPrefix = "ref: refs/heads/";
                    if (head.StartsWith(refPrefix, StringComparison.Ordinal))
                        return head[refPrefix.Length..];
                    return head.Length >= 7 ? head[..7] : null;
                }
                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal)) break;
                current = parent;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
