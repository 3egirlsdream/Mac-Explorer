using System.Collections.Concurrent;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Icons = MacExplorer.Assets.Icons;

namespace MacExplorer.Views;

public partial class HomeDashboard : UserControl
{
    private const string AllTagKey = "__all__";
    private const int CollectionPageSize = 24;
    private static readonly TimeSpan PeriodicRefreshInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan FinderReconcileCooldown = TimeSpan.FromMinutes(2);
    private static readonly ConcurrentDictionary<string, Geometry> IconGeometries = new(StringComparer.Ordinal);

    private static Geometry GetIconGeometry(string pathData)
        => IconGeometries.GetOrAdd(pathData, static data => Geometry.Parse(data));

    private FileListViewModel? _navigation;
    private IFileTagService? _tags;
    private HomeWorkspaceService? _workspace;
    private ISettingsService? _settings;
    private IDiskInformationService? _diskInfo;
    private IVolumeMonitorService? _volumes;
    private IPinnedFolderService? _pinned;
    private StartupSnapshotService? _snapshot;
    private HomeItemActions? _actions;
    private ILocalizationService? _language;

    private string? _renderedStorageSignature;
    private string? _renderedPresetsSignature;
    private string? _renderedFoldersSignature;
    private string? _renderedInboxSignature;
    private string? _renderedTagPillsSignature;
    private string? _renderedCollectionsSignature;

    private CancellationTokenSource? _disksCancellation;
    private CancellationTokenSource? _workspacesCancellation;
    private CancellationTokenSource? _inboxCancellation;
    private CancellationTokenSource? _collectionsCancellation;
    private CancellationTokenSource? _collectionEntriesCancellation;
    private CancellationTokenSource? _finderReconcileCancellation;
    private long _lastFinderReconcileUtcTicks;

    private HomeSectionPreferences _prefs = new();
    private HomeInboxFilter _inboxFilter = HomeInboxFilter.All;
    private string _activeTagKey = AllTagKey;
    private int _collectionVisibleLimit = CollectionPageSize;
    private bool _attached;
    private bool _connected;
    private bool _windowVisible = true;
    private bool _needsVisibleRefresh;

    private bool _storageDirty = true;
    private bool _workspacesDirty = true;
    private bool _inboxDirty = true;
    private bool _collectionsDirty = true;
    private int _selfCollectionVerifyDepth;
    private DateTime _lastStorageLoadedUtc;
    private DateTime _lastInboxLoadedUtc;

    private IReadOnlyList<DiskInfo> _currentDisks = [];
    private TabGroupPreset[] _currentPresets = [];
    private IReadOnlyList<FileTag> _loadedTags = [];
    private Dictionary<string, IReadOnlyList<string>> _tagPaths = new(StringComparer.Ordinal);
    private Dictionary<string, List<FileTag>> _pathTags = new(StringComparer.Ordinal);
    private string[] _allUniqueCollectionPaths = [];
    private Dictionary<string, FileSystemEntry> _entryCache = new(StringComparer.Ordinal);
    private int _lastStorageColumns = -1;
    private bool _lastStorageCompact;
    private int _lastPresetColumns = -1;
    private bool? _lastBentoTwoColumn;

    public HomeDashboard()
    {
        InitializeComponent();
        SetupCollectionsDrop();
        AttachedToVisualTree += (_, _) => { _attached = true; Connect(); };
        DetachedFromVisualTree += (_, _) => { _attached = false; Disconnect(); };
        DataContextChanged += (_, _) => { if (_attached) Connect(); };
    }

    internal void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible)
            return;
        _windowVisible = visible;
        if (!visible)
        {
            CancelLoads();
            return;
        }
        if (_attached && _connected && _navigation?.IsHomePage == true
            && (_needsVisibleRefresh || _storageDirty || _workspacesDirty || _inboxDirty || _collectionsDirty))
        {
            _needsVisibleRefresh = false;
            _ = RefreshAfterWindowVisibleAsync();
        }
    }

    private async Task RefreshAfterWindowVisibleAsync()
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is Window window
                && Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(window)?.Compositor is { } compositor)
                await compositor.RequestCommitAsync();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        catch { }

        if (_attached && _connected && _windowVisible && _navigation?.IsHomePage == true)
            await RefreshDirtyAsync();
    }

    private void Connect()
    {
        var next = DataContext as FileListViewModel;
        var services = App.Services;
        if (next == null || services == null)
        {
            Disconnect();
            return;
        }

        if (_connected)
        {
            if (ReferenceEquals(_navigation, next))
                return;
            if (_navigation != null)
                _navigation.PropertyChanged -= OnNavigationChanged;
            _navigation = next;
            _navigation.PropertyChanged += OnNavigationChanged;
            _actions?.UpdateNavigation(_navigation);
            if (_navigation.IsHomePage)
            {
                if (_windowVisible) _ = RefreshDirtyAsync();
                else _needsVisibleRefresh = true;
            }
            else
                CancelLoads();
            return;
        }

        Disconnect();
        _navigation = next;
        _tags = services.GetService<IFileTagService>();
        _workspace = services.GetService<HomeWorkspaceService>();
        _settings = services.GetService<ISettingsService>();
        _diskInfo = services.GetService<IDiskInformationService>();
        _volumes = services.GetService<IVolumeMonitorService>();
        _pinned = services.GetService<IPinnedFolderService>();
        _snapshot = services.GetService<StartupSnapshotService>();
        var files = services.GetService<IFileService>();
        var runner = services.GetService<HomeScriptRunner>();
        if (_tags == null || _workspace == null || files == null || runner == null)
        {
            StatusMessage.Text = LocalizationText.Get("工作台服务尚未初始化。");
            StatusMessage.IsVisible = true;
            _navigation = null;
            return;
        }
        _connected = true;
        _actions = new(this, _navigation, files, _tags, _workspace, runner, SetStatus);
        _language = LocalizationService.Current;
        if (_language != null) _language.LanguageChanged += OnLanguageChanged;
        _navigation.PropertyChanged += OnNavigationChanged;
        _tags.TagsChanged += OnTagsChanged;
        _workspace.HistoryChanged += OnHistoryChanged;
        _workspace.PreferencesChanged += OnPreferencesChanged;
        if (_settings != null) _settings.SettingChanged += OnSettingChanged;
        if (_volumes != null) _volumes.VolumesChanged += OnVolumesChanged;
        if (_pinned != null) _pinned.Changed += OnPinnedChanged;

        _windowVisible = TopLevel.GetTopLevel(this) is not Window { IsVisible: false };
        MarkAllDirty();
        _prefs = _workspace.GetSectionPreferences();
        ApplySectionPreferences();
        if (_navigation.IsHomePage)
        {
            var renderedSnapshot = RestoreFromStartupSnapshot();
            if (!_windowVisible)
            {
                _needsVisibleRefresh = true;
            }
            else if (renderedSnapshot)
                _ = RefreshAfterInitialFrameAsync();
            else
                _ = RefreshDirtyAsync();
        }
    }

    private void Disconnect()
    {
        _connected = false;
        if (_language != null) _language.LanguageChanged -= OnLanguageChanged;
        _language = null;
        if (_navigation != null) _navigation.PropertyChanged -= OnNavigationChanged;
        if (_tags != null) _tags.TagsChanged -= OnTagsChanged;
        if (_workspace != null)
        {
            _workspace.HistoryChanged -= OnHistoryChanged;
            _workspace.PreferencesChanged -= OnPreferencesChanged;
        }
        if (_settings != null) _settings.SettingChanged -= OnSettingChanged;
        if (_volumes != null) _volumes.VolumesChanged -= OnVolumesChanged;
        if (_pinned != null) _pinned.Changed -= OnPinnedChanged;

        CancelLoads();
        StorageGrid.Children.Clear();
        PresetStrip.Children.Clear();
        FrequentFoldersList.Children.Clear();
        InboxList.Children.Clear();
        TagPillsPanel.Children.Clear();
        CollectionsListPanel.Children.Clear();
        CollectionsGridPanel.Children.Clear();
        CollectionsShowMoreButton.IsVisible = false;
        _currentDisks = [];
        _currentPresets = [];
        _loadedTags = [];
        _tagPaths.Clear();
        _pathTags.Clear();
        _allUniqueCollectionPaths = [];
        _entryCache.Clear();
        ClearRenderedSignatures();
        MarkAllDirty();
        _actions?.Dispose();
        _navigation = null;
        _tags = null;
        _workspace = null;
        _settings = null;
        _diskInfo = null;
        _volumes = null;
        _pinned = null;
        _snapshot = null;
        _actions = null;
    }

    private void MarkAllDirty()
    {
        ClearRenderedSignatures();
        _storageDirty = true;
        _workspacesDirty = true;
        _inboxDirty = true;
        _collectionsDirty = true;
        _lastStorageLoadedUtc = default;
        _lastInboxLoadedUtc = default;
    }

    private void CancelLoads()
    {
        Cancel(ref _disksCancellation);
        Cancel(ref _workspacesCancellation);
        Cancel(ref _inboxCancellation);
        Cancel(ref _collectionsCancellation);
        Cancel(ref _collectionEntriesCancellation);
        Cancel(ref _finderReconcileCancellation);
    }

    private static void Cancel(ref CancellationTokenSource? cts)
    {
        cts?.Cancel();
        cts?.Dispose();
        cts = null;
    }

    private static void ClearIfCurrent(ref CancellationTokenSource? field, CancellationTokenSource current)
    {
        if (ReferenceEquals(field, current))
        {
            field = null;
            current.Dispose();
        }
    }

    private void OnLanguageChanged()
        => Dispatcher.UIThread.Post(() =>
        {
            MarkAllDirty();
            if (_attached && _navigation?.IsHomePage == true)
            {
                if (_windowVisible) _ = RefreshDirtyAsync();
                else _needsVisibleRefresh = true;
            }
        });

    private void OnNavigationChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(FileListViewModel.IsHomePage)) return;
        if (_navigation?.IsHomePage == true)
        {
            if (_windowVisible) _ = RefreshDirtyAsync();
            else _needsVisibleRefresh = true;
        }
        else CancelLoads();
    }

    private void OnTagsChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _selfCollectionVerifyDepth) > 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            _collectionsDirty = true;
            if (_attached && _navigation?.IsHomePage == true)
            {
                if (_windowVisible) _ = RefreshCollectionsAsync();
                else _needsVisibleRefresh = true;
            }
        });
    }

    private void OnHistoryChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            var foldersChanged = e is not HomeHistoryChangedEventArgs typed || typed.FoldersChanged;
            var filesChanged = e is not HomeHistoryChangedEventArgs typedFiles || typedFiles.FilesChanged;
            if (foldersChanged) _workspacesDirty = true;
            if (filesChanged) _inboxDirty = true;
            if (!_attached || _navigation?.IsHomePage != true) return;
            if (!_windowVisible) { _needsVisibleRefresh = true; return; }
            if (foldersChanged) _ = RefreshWorkspacesAsync();
            if (filesChanged) _ = RefreshInboxAsync(debounce: true);
        });

    private void OnPreferencesChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!_attached || _workspace == null) return;
            var previous = _prefs;
            _prefs = _workspace.GetSectionPreferences();
            ApplySectionPreferences();
            if (_navigation?.IsHomePage != true) return;
            if (_prefs.ShowStorage && !previous.ShowStorage && _storageDirty) _ = RefreshStorageAsync();
            if (_prefs.ShowWorkspaces && !previous.ShowWorkspaces && _workspacesDirty) _ = RefreshWorkspacesAsync();
            if (_prefs.ShowInbox && !previous.ShowInbox && _inboxDirty) _ = RefreshInboxAsync();
            if (_prefs.ShowCollections)
            {
                if (!previous.ShowCollections && _collectionsDirty) _ = RefreshCollectionsAsync();
                else if (_prefs.CollectionViewMode != previous.CollectionViewMode) _ = RenderCollectionsBodyAsync();
                else _ = RenderCollectionsBodyAsync(); // Script commands may have changed.
            }
        });

    private void OnSettingChanged(string key)
    {
        if (key != TabGroupPresets.SettingKey) return;
        Dispatcher.UIThread.Post(() =>
        {
            _workspacesDirty = true;
            if (_attached && _navigation?.IsHomePage == true)
            {
                if (_windowVisible) _ = RefreshWorkspacesAsync();
                else _needsVisibleRefresh = true;
            }
        });
    }

    private void OnVolumesChanged()
        => Dispatcher.UIThread.Post(() =>
        {
            _storageDirty = true;
            if (_attached && _navigation?.IsHomePage == true)
            {
                if (_windowVisible) _ = RefreshStorageAsync();
                else _needsVisibleRefresh = true;
            }
        });

    private void OnPinnedChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            _workspacesDirty = true;
            if (_attached && _navigation?.IsHomePage == true)
            {
                if (_windowVisible) _ = RefreshWorkspacesAsync();
                else _needsVisibleRefresh = true;
            }
        });

    private void SetStatus(string text)
    {
        StatusMessage.Text = text;
        StatusMessage.IsVisible = !string.IsNullOrEmpty(text);
    }

    private void ApplySectionPreferences()
    {
        var isGrid = string.Equals(_prefs.CollectionViewMode, HomeCollectionViewModes.Grid, StringComparison.OrdinalIgnoreCase);
        SetActiveClass(CollectionsListButton, !isGrid);
        SetActiveClass(CollectionsGridButton, isGrid);
        CollectionsListPanel.IsVisible = !isGrid;
        CollectionsGridPanel.IsVisible = isGrid;

        StorageSection.IsVisible = _prefs.ShowStorage && _currentDisks.Count > 0;
        var showPresetsStrip = _prefs.ShowWorkspaces && _currentPresets.Length > 0;
        WorkgroupsStripSection.IsVisible = showPresetsStrip;
        WorkgroupsActionButton.IsVisible = !showPresetsStrip;
        WorkspacesSection.IsVisible = _prefs.ShowWorkspaces;
        InboxSection.IsVisible = _prefs.ShowInbox;
        MiddleBentoGrid.IsVisible = _prefs.ShowWorkspaces || _prefs.ShowInbox;
        CollectionsSection.IsVisible = _prefs.ShowCollections;
        AllHiddenHint.IsVisible = !_prefs.ShowStorage && !_prefs.ShowWorkspaces && !_prefs.ShowInbox && !_prefs.ShowCollections;

        UpdateResponsiveLayout(DashboardRoot.Bounds.Width);
    }

    private void OnDashboardSizeChanged(object? sender, SizeChangedEventArgs e)
        => UpdateResponsiveLayout(e.NewSize.Width);

    private void UpdateResponsiveLayout(double width)
    {
        if (width <= 0) width = 900;

        if (_currentDisks.Count > 0)
        {
            var compactSingle = _currentDisks.Count == 1 && width >= 540;
            var targetStorageCols = width >= 640 ? 3 : width >= 430 ? 2 : 1;
            if (targetStorageCols != _lastStorageColumns || compactSingle != _lastStorageCompact)
            {
                _lastStorageColumns = targetStorageCols;
                _lastStorageCompact = compactSingle;
                RenderStorageCardsIfChanged(_currentDisks, targetStorageCols, compactSingle);
            }
        }

        if (_currentPresets.Length > 0)
        {
            var maxCols = width >= 680 ? 3 : width >= 420 ? 2 : 1;
            var targetPresetCols = Math.Min(maxCols, _currentPresets.Length);
            if (targetPresetCols != _lastPresetColumns)
            {
                _lastPresetColumns = targetPresetCols;
                RenderPresetsIfChanged(_currentPresets, targetPresetCols);
            }
        }

        var twoCol = _prefs.ShowWorkspaces && _prefs.ShowInbox && width >= 660;
        if (twoCol != _lastBentoTwoColumn || MiddleBentoGrid.ColumnDefinitions.Count == 0)
        {
            _lastBentoTwoColumn = twoCol;
            MiddleBentoGrid.ColumnDefinitions.Clear();
            MiddleBentoGrid.RowDefinitions.Clear();
            if (twoCol)
            {
                MiddleBentoGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                MiddleBentoGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                MiddleBentoGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetRow(WorkspacesSection, 0);
                Grid.SetColumn(WorkspacesSection, 0);
                Grid.SetRow(InboxSection, 0);
                Grid.SetColumn(InboxSection, 1);
            }
            else
            {
                MiddleBentoGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                MiddleBentoGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                MiddleBentoGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                Grid.SetRow(WorkspacesSection, 0);
                Grid.SetColumn(WorkspacesSection, 0);
                Grid.SetRow(InboxSection, _prefs.ShowWorkspaces ? 1 : 0);
                Grid.SetColumn(InboxSection, 0);
            }
        }
    }

    private void ClearRenderedSignatures()
    {
        _renderedStorageSignature = null;
        _renderedPresetsSignature = null;
        _renderedFoldersSignature = null;
        _renderedInboxSignature = null;
        _renderedTagPillsSignature = null;
        _renderedCollectionsSignature = null;
    }

    private async Task RefreshAfterInitialFrameAsync()
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is MainWindow window)
                await window.WaitForInitialFrameAsync();
            else
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
        catch { }

        if (_attached && _navigation?.IsHomePage == true)
            await RefreshDirtyAsync();
    }

    private bool RestoreFromStartupSnapshot()
    {
        if (_actions == null || _navigation == null || _workspace == null)
            return false;
        if (_snapshot?.GetSnapshot() is not { } snap)
            return false;

        var renderedAny = false;
        var homeDir = _navigation.HomeDirectory;
        var width = DashboardRoot.Bounds.Width > 0 ? DashboardRoot.Bounds.Width : 900;

        if (_prefs.ShowStorage && snap.Disks.Length > 0)
        {
            var count = 0;
            foreach (var d in snap.Disks)
                if (!string.IsNullOrWhiteSpace(d.Path)) count++;
            if (count > 0)
            {
                var limit = Math.Min(count, 6);
                var disks = new DiskInfo[limit];
                var idx = 0;
                foreach (var d in snap.Disks)
                {
                    if (string.IsNullOrWhiteSpace(d.Path)) continue;
                    disks[idx++] = d;
                    if (idx == limit) break;
                }
                _currentDisks = disks;
                StorageSection.IsVisible = true;
                _lastStorageCompact = _currentDisks.Count == 1 && width >= 540;
                _lastStorageColumns = width >= 640 ? 3 : width >= 430 ? 2 : 1;
                RenderStorageCardsIfChanged(_currentDisks, _lastStorageColumns, _lastStorageCompact);
                renderedAny = true;
            }
            StartupProfiler.Mark("home_snap_storage_done", once: true);
        }

        if (_prefs.ShowWorkspaces)
        {
            if (snap.Presets.Length > 0)
            {
                var presetLen = Math.Min(snap.Presets.Length, 6);
                var presets = presetLen == snap.Presets.Length ? snap.Presets : snap.Presets[..presetLen];
                _currentPresets = presets;
                WorkgroupsStripSection.IsVisible = true;
                WorkgroupsActionButton.IsVisible = false;
                var maxCols = width >= 680 ? 3 : width >= 420 ? 2 : 1;
                _lastPresetColumns = Math.Min(maxCols, presets.Length);
                RenderPresetsIfChanged(_currentPresets, _lastPresetColumns);
                renderedAny = true;
            }
            if (snap.FrequentFolders.Length > 0)
            {
                var count = snap.FrequentFolders.Length;
                var entries = new FileSystemEntry[count];
                var times = new Dictionary<string, DateTime>(count, StringComparer.Ordinal);
                Dictionary<string, string>? branches = null;
                for (var i = 0; i < count; i++)
                {
                    var row = snap.FrequentFolders[i];
                    var entry = row.Entry.ToEntry();
                    entries[i] = entry;
                    times[entry.FullPath] = row.LastUsedUtc;
                    if (!string.IsNullOrWhiteSpace(row.GitBranch))
                    {
                        branches ??= new Dictionary<string, string>(count, StringComparer.Ordinal);
                        branches[entry.FullPath] = row.GitBranch!;
                    }
                }
                RenderFrequentFoldersIfChanged(entries, homeDir, times, branches ?? new Dictionary<string, string>(0, StringComparer.Ordinal), _actions);
                renderedAny = true;
            }
            StartupProfiler.Mark("home_snap_workspaces_done", once: true);
        }

        if (_prefs.ShowInbox && _inboxFilter == HomeInboxFilter.All && snap.InboxItems.Length > 0)
        {
            var count = snap.InboxItems.Length;
            var entries = new FileSystemEntry[count];
            var times = new Dictionary<string, DateTime>(count, StringComparer.Ordinal);
            for (var i = 0; i < count; i++)
            {
                var row = snap.InboxItems[i];
                var entry = row.Entry.ToEntry();
                entries[i] = entry;
                times[entry.FullPath] = row.TimestampUtc;
            }
            RenderInboxIfChanged(entries, homeDir, times, _actions);
            renderedAny = true;
            StartupProfiler.Mark("home_snap_inbox_done", once: true);
        }

        if (_prefs.ShowCollections && (snap.CollectionTags.Length > 0 || snap.CollectionMemberships.Length > 0))
        {
            var memberships = new (string TagName, string FilePath)[snap.CollectionMemberships.Length];
            for (var i = 0; i < snap.CollectionMemberships.Length; i++)
                memberships[i] = (snap.CollectionMemberships[i].TagName, snap.CollectionMemberships[i].FilePath);
            var cached = new CachedTagCollectionsSnapshot(snap.CollectionTags, memberships);
            void RenderCollectionsNow()
            {
                if (!_attached || _navigation?.IsHomePage != true) return;
                ApplyCollectionSnapshot(BuildCollectionSnapshot(cached));
                foreach (var snapEntry in snap.CollectionEntries)
                    _entryCache[snapEntry.FullPath] = snapEntry.ToEntry();
                RenderTagPillsIfChanged();
                RenderCollectionsBodyFromCache();
                StartupProfiler.Mark("home_snap_collections_done", once: true);
            }
            if (Environment.GetEnvironmentVariable("MACEXPLORER_DEFER_HOME_COLLECTIONS") == "1")
                Dispatcher.UIThread.Post(RenderCollectionsNow, DispatcherPriority.Loaded);
            else
                RenderCollectionsNow();
            renderedAny = true;
        }

        if (renderedAny)
            StartupProfiler.Mark("home_snapshot_rendered", once: true);
        return renderedAny;
    }

    private async Task RefreshDirtyAsync()
    {
        if (!_attached || _navigation?.IsHomePage != true) return;
        var now = DateTime.UtcNow;
        var needStorage = _prefs.ShowStorage && _disksCancellation == null && (_storageDirty || now - _lastStorageLoadedUtc > PeriodicRefreshInterval);
        var needWorkspaces = _prefs.ShowWorkspaces && _workspacesCancellation == null && _workspacesDirty;
        var needInbox = _prefs.ShowInbox && _inboxCancellation == null && (_inboxDirty || now - _lastInboxLoadedUtc > PeriodicRefreshInterval);
        var needCollections = _prefs.ShowCollections && _collectionsCancellation == null && _collectionsDirty;

        if (!needStorage && !needWorkspaces && !needInbox && !needCollections)
            return;

        SetStatus("");
        try
        {
            var tasks = new List<Task>(4);
            if (needStorage) tasks.Add(RefreshStorageAsync());
            if (needWorkspaces) tasks.Add(RefreshWorkspacesAsync());
            if (needInbox) tasks.Add(RefreshInboxAsync());
            if (needCollections) tasks.Add(RefreshCollectionsAsync());
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) { }
    }

    /* ============================================================
       MODULE 1: Storage & Mounted Volumes
       ============================================================ */
    private async Task RefreshStorageAsync()
    {
        if (!_attached || _navigation?.IsHomePage != true || _diskInfo == null || !_prefs.ShowStorage)
        {
            StorageSection.IsVisible = false;
            return;
        }
        Cancel(ref _disksCancellation);
        var cts = new CancellationTokenSource();
        _disksCancellation = cts;
        var token = cts.Token;
        try
        {
            // Render fast local disks first so sleeping network drives never hold back the storage strip.
            var localDisks = await Task.Run(() => _diskInfo.GetLocalDisksAsync(token), token);
            token.ThrowIfCancellationRequested();
            if (!_attached || _navigation?.IsHomePage != true) return;
            ApplyDisks(localDisks);
            StartupProfiler.Mark("home_storage_ready", once: true);

            if (OperatingSystem.IsWindows())
            {
                var allDisks = await Task.Run(() => _diskInfo.GetMountedDisksAsync(token), token);
                token.ThrowIfCancellationRequested();
                if (!_attached || _navigation?.IsHomePage != true) return;
                ApplyDisks(allDisks);
            }
        }
        catch (OperationCanceledException) { }
        catch { StorageSection.IsVisible = false; }
        finally { ClearIfCurrent(ref _disksCancellation, cts); }
    }

    private void ApplyDisks(IReadOnlyList<DiskInfo> disks)
    {
        var bounded = disks.Where(d => !string.IsNullOrWhiteSpace(d.Path)).Take(6).ToArray();
        _currentDisks = bounded;
        _storageDirty = false;
        _lastStorageLoadedUtc = DateTime.UtcNow;
        StorageSection.IsVisible = _prefs.ShowStorage && _currentDisks.Count > 0;
        if (StorageSection.IsVisible)
        {
            var width = DashboardRoot.Bounds.Width > 0 ? DashboardRoot.Bounds.Width : 900;
            _lastStorageCompact = _currentDisks.Count == 1 && width >= 540;
            _lastStorageColumns = width >= 640 ? 3 : width >= 430 ? 2 : 1;
            RenderStorageCardsIfChanged(_currentDisks, _lastStorageColumns, _lastStorageCompact);
        }
        else
        {
            _renderedStorageSignature = null;
        }
        _snapshot?.Update(current => current with { Disks = bounded });
    }

    private void RenderStorageCardsIfChanged(IReadOnlyList<DiskInfo> disks, int columns, bool compactSingle)
    {
        var sig = string.Concat(
            columns, "|", compactSingle ? "1" : "0", "|",
            string.Join(";", disks.Select(d => $"{d.Path}|{d.Name}|{d.Format}|{d.TotalBytes}|{d.FreeBytes}|{d.AvailableBytes}|{(d.CanEject ? 1 : 0)}|{(d.IsExternal ? 1 : 0)}")));
        if (string.Equals(_renderedStorageSignature, sig, StringComparison.Ordinal))
            return;
        _renderedStorageSignature = sig;
        RenderStorageCards(disks, columns, compactSingle);
    }

    private void RenderStorageCards(IReadOnlyList<DiskInfo> disks, int columns, bool compactSingle)
    {
        StorageGrid.Children.Clear();
        StorageGrid.ColumnDefinitions.Clear();
        StorageGrid.RowDefinitions.Clear();

        if (compactSingle && disks.Count == 1)
        {
            StorageGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            StorageGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            StorageGrid.Children.Add(CreateSingleRowDiskCard(disks[0]));
            return;
        }

        var actualCols = Math.Max(1, Math.Min(columns, disks.Count));
        for (var c = 0; c < actualCols; c++)
            StorageGrid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        var rows = (int)Math.Ceiling(disks.Count / (double)actualCols);
        for (var r = 0; r < rows; r++)
            StorageGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var i = 0; i < disks.Count; i++)
        {
            var card = CreateDiskCard(disks[i]);
            Grid.SetRow(card, i / actualCols);
            Grid.SetColumn(card, i % actualCols);
            StorageGrid.Children.Add(card);
        }
    }

    private Control CreateSingleRowDiskCard(DiskInfo disk)
    {
        var button = new AppButton { Classes = { "ghost", "home-disk-card" } };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = 14 };

        row.Children.Add(CreateDiskIconBox(disk));

        var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, MinWidth = 110 };
        titleStack.Children.Add(AppTypography.BindFontSize(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(disk.Name) ? disk.Path : disk.Name,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        }, AppTypography.Body));
        titleStack.Children.Add(new TextBlock
        {
            Text = FormatDiskSubtitle(disk),
            Classes = { "home-muted" },
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(titleStack, 1);
        row.Children.Add(titleStack);

        if (disk.TotalBytes is > 0)
        {
            var meterStack = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            meterStack.Children.Add(CreateDiskMeter(disk.UsedPercent));
            var freeBytes = disk.AvailableBytes ?? disk.FreeBytes;
            var usedBytes = disk.FreeBytes.HasValue ? Math.Max(0, disk.TotalBytes.Value - disk.FreeBytes.Value) : (long?)null;
            var metaRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            metaRow.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("home.disk.free", DiskManagementViewModel.FormatBytes(freeBytes)),
                Classes = { "home-muted" }
            });
            var usedSummary = new TextBlock
            {
                Text = usedBytes.HasValue
                    ? LocalizationText.Get("home.disk.used_of", DiskManagementViewModel.FormatBytes(usedBytes), DiskManagementViewModel.FormatBytes(disk.TotalBytes))
                    : DiskManagementViewModel.FormatBytes(disk.TotalBytes),
                Classes = { "home-muted" },
                HorizontalAlignment = HorizontalAlignment.Right
            };
            Grid.SetColumn(usedSummary, 1);
            metaRow.Children.Add(usedSummary);
            meterStack.Children.Add(metaRow);
            Grid.SetColumn(meterStack, 2);
            row.Children.Add(meterStack);
        }

        if (disk.CanEject && _volumes != null)
        {
            var ejectBtn = CreateEjectButton(disk);
            Grid.SetColumn(ejectBtn, 3);
            row.Children.Add(ejectBtn);
        }

        button.Content = row;
        ToolTip.SetTip(button, disk.Path);
        AutomationProperties.SetName(button, disk.Name);
        button.Click += async (_, _) =>
        {
            if (_navigation != null && _actions != null)
                await _actions.GuardAsync(() => _navigation.NavigateToAsync(disk.Path));
        };
        return button;
    }

    private Control CreateDiskCard(DiskInfo disk)
    {
        var button = new AppButton { Classes = { "ghost", "home-disk-card" } };
        var body = new StackPanel { Spacing = 8 };

        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 9 };
        top.Children.Add(CreateDiskIconBox(disk));

        var titleStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(AppTypography.BindFontSize(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(disk.Name) ? disk.Path : disk.Name,
            FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        }, AppTypography.Body));
        titleStack.Children.Add(new TextBlock
        {
            Text = FormatDiskSubtitle(disk),
            Classes = { "home-muted" },
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(titleStack, 1);
        top.Children.Add(titleStack);

        if (disk.CanEject && _volumes != null)
        {
            var ejectBtn = CreateEjectButton(disk);
            Grid.SetColumn(ejectBtn, 2);
            top.Children.Add(ejectBtn);
        }
        body.Children.Add(top);

        if (disk.TotalBytes is > 0)
        {
            body.Children.Add(CreateDiskMeter(disk.UsedPercent));
            var freeBytes = disk.AvailableBytes ?? disk.FreeBytes;
            var usedBytes = disk.FreeBytes.HasValue ? Math.Max(0, disk.TotalBytes.Value - disk.FreeBytes.Value) : (long?)null;
            var metaRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            metaRow.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("home.disk.free", DiskManagementViewModel.FormatBytes(freeBytes)),
                Classes = { "home-muted" }
            });
            var usedSummary = new TextBlock
            {
                Text = usedBytes.HasValue
                    ? LocalizationText.Get("home.disk.used_of", DiskManagementViewModel.FormatBytes(usedBytes), DiskManagementViewModel.FormatBytes(disk.TotalBytes))
                    : DiskManagementViewModel.FormatBytes(disk.TotalBytes),
                Classes = { "home-muted" },
                HorizontalAlignment = HorizontalAlignment.Right,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(usedSummary, 1);
            metaRow.Children.Add(usedSummary);
            body.Children.Add(metaRow);
        }

        button.Content = body;
        ToolTip.SetTip(button, disk.Path);
        AutomationProperties.SetName(button, disk.Name);
        button.Click += async (_, _) =>
        {
            if (_navigation != null && _actions != null)
                await _actions.GuardAsync(() => _navigation.NavigateToAsync(disk.Path));
        };
        return button;
    }

    private static Border CreateDiskIconBox(DiskInfo disk) => new()
    {
        Classes = { "home-disk-icon-box" },
        Child = new PathIcon
        {
            Data = GetIconGeometry(IsNetworkDisk(disk) ? Icons.Network : Icons.ExternalDrive),
            Width = 16,
            Height = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    private static Border CreateDiskMeter(double usedPercent)
    {
        var track = new Border { Classes = { "home-disk-meter-track" } };
        var barGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions($"{Math.Max(0.5, usedPercent):F1}*,{Math.Max(0.1, 100 - usedPercent):F1}*")
        };
        var fill = new Border { Classes = { "home-disk-meter-fill" }, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (usedPercent >= 75) fill.Classes.Add("warn");
        barGrid.Children.Add(fill);
        track.Child = barGrid;
        return track;
    }

    private AppButton CreateEjectButton(DiskInfo disk)
    {
        var ejectBtn = new AppButton
        {
            Classes = { "ghost", "home-disk-eject" },
            Content = new PathIcon { Data = GetIconGeometry(Icons.Eject), Width = 12, Height = 12 }
        };
        ToolTip.SetTip(ejectBtn, LocalizationText.Get("home.disk.eject_tooltip", disk.Name));
        AutomationProperties.SetName(ejectBtn, LocalizationText.Get("home.disk.eject_tooltip", disk.Name));
        ejectBtn.Click += async (_, e) =>
        {
            e.Handled = true;
            await EjectDiskAsync(disk);
        };
        return ejectBtn;
    }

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
        if (disk.IsDiskImage) parts.Add(LocalizationText.Get("home.disk.kind_image"));
        else if (disk.IsExternal) parts.Add(LocalizationText.Get("home.disk.kind_external"));
        else parts.Add(LocalizationText.Get("home.disk.kind_internal"));
        if (!string.IsNullOrWhiteSpace(disk.Format)) parts.Add(disk.Format.ToUpperInvariant());
        return string.Join(" · ", parts);
    }

    private async Task EjectDiskAsync(DiskInfo disk)
    {
        if (_volumes == null) return;
        try
        {
            var result = await _volumes.EjectVolumeWithResultAsync(disk.Path);
            if (!result.Success)
                SetStatus(result.ErrorMessage ?? LocalizationText.Get("home.disk.eject_failed", disk.Name));
            else
            {
                _storageDirty = true;
                _ = RefreshStorageAsync();
            }
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    /* ============================================================
       MODULE 2: Workgroup Strip & Frequent Project Folders
       ============================================================ */
    private async Task RefreshWorkspacesAsync()
    {
        if (!_attached || _navigation?.IsHomePage != true || _workspace == null || _actions == null || !_prefs.ShowWorkspaces)
            return;
        Cancel(ref _workspacesCancellation);
        var cts = new CancellationTokenSource();
        _workspacesCancellation = cts;
        var token = cts.Token;
        var actions = _actions;
        var homeDir = _navigation.HomeDirectory;
        try
        {
            var presets = _settings != null ? TabGroupPresets.Read(_settings) : [];
            HashSet<string>? pinnedPaths = null;
            if (_pinned != null)
            {
                var pins = await _pinned.GetAllAsync();
                pinnedPaths = new HashSet<string>(pins.Select(p => p.FolderPath), StringComparer.Ordinal);
            }
            var frequent = await _workspace.GetFrequentFoldersAsync(homeDir, pinnedPaths, count: 5, token);
            var paths = frequent.Select(f => f.Path).ToArray();
            var entriesTask = paths.Length > 0 ? actions.LoadEntriesAsync(paths, token) : Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
            var branchesTask = paths.Length > 0
                ? Task.Run(() => ResolveGitBranches(paths, token), token)
                : Task.FromResult(new Dictionary<string, string>(StringComparer.Ordinal));
            await Task.WhenAll(entriesTask, branchesTask);
            var entries = await entriesTask;
            var branches = await branchesTask;
            token.ThrowIfCancellationRequested();
            if (!_attached || _navigation?.IsHomePage != true) return;

            _workspacesDirty = false;
            _currentPresets = presets.Take(6).ToArray();
            var showStrip = _prefs.ShowWorkspaces && _currentPresets.Length > 0;
            WorkgroupsStripSection.IsVisible = showStrip;
            WorkgroupsActionButton.IsVisible = !showStrip;
            if (showStrip)
            {
                var width = DashboardRoot.Bounds.Width > 0 ? DashboardRoot.Bounds.Width : 900;
                var maxCols = width >= 680 ? 3 : width >= 420 ? 2 : 1;
                _lastPresetColumns = Math.Min(maxCols, _currentPresets.Length);
                RenderPresetsIfChanged(_currentPresets, _lastPresetColumns);
            }
            else
            {
                _renderedPresetsSignature = null;
                PresetStrip.Children.Clear();
            }

            var timestampByPath = frequent.ToDictionary(x => x.Path, x => x.LastUsedUtc, StringComparer.Ordinal);
            RenderFrequentFoldersIfChanged(entries, homeDir, timestampByPath, branches, actions);
            var folderSnapshot = entries.Select(entry =>
            {
                timestampByPath.TryGetValue(entry.FullPath, out var lastUsed);
                branches.TryGetValue(entry.FullPath, out var branch);
                return new SnapshotFolderRow(SnapshotEntry.FromEntry(entry), lastUsed, branch);
            }).ToArray();
            var presetsSnapshot = _currentPresets;
            _snapshot?.Update(current => current with
            {
                Presets = presetsSnapshot,
                FrequentFolders = folderSnapshot
            });
            StartupProfiler.Mark("home_workspaces_ready", once: true);
        }
        catch (OperationCanceledException) { }
        finally { ClearIfCurrent(ref _workspacesCancellation, cts); }
    }

    private void RenderPresetsIfChanged(TabGroupPreset[] presets, int columns)
    {
        var sig = columns + "|" + string.Join(";", presets.Select(p => $"{p.Id}|{p.Name}|{p.Session.Paths.Length}"));
        if (string.Equals(_renderedPresetsSignature, sig, StringComparison.Ordinal))
            return;
        _renderedPresetsSignature = sig;
        RenderPresets(presets, columns);
    }

    private void RenderFrequentFoldersIfChanged(
        IReadOnlyList<FileSystemEntry> entries,
        string homeDir,
        Dictionary<string, DateTime> timestampByPath,
        Dictionary<string, string> branches,
        HomeItemActions actions)
    {
        var sig = string.Join(";", entries.Select(entry =>
        {
            timestampByPath.TryGetValue(entry.FullPath, out var lastUsed);
            branches.TryGetValue(entry.FullPath, out var branch);
            return $"{entry.FullPath}|{entry.DisplayName}|{lastUsed.Ticks}|{branch}|{(entry.IsReadable ? 1 : 0)}";
        }));
        if (string.Equals(_renderedFoldersSignature, sig, StringComparison.Ordinal))
            return;
        _renderedFoldersSignature = sig;
        FrequentFoldersList.Children.Clear();
        foreach (var entry in entries)
        {
            timestampByPath.TryGetValue(entry.FullPath, out var lastUsed);
            branches.TryGetValue(entry.FullPath, out var branch);
            FrequentFoldersList.Children.Add(CreateFolderRow(entry, homeDir, lastUsed, branch, actions));
        }
        FrequentFoldersList.IsVisible = entries.Count > 0;
        WorkspacesEmpty.IsVisible = entries.Count == 0;
    }

    private void RenderPresets(TabGroupPreset[] presets, int columns)
    {
        PresetStrip.Children.Clear();
        PresetStrip.ColumnDefinitions.Clear();
        PresetStrip.RowDefinitions.Clear();
        if (presets.Length == 0) return;

        var cols = Math.Max(1, Math.Min(columns, presets.Length));
        for (var c = 0; c < cols; c++)
            PresetStrip.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        var rows = (int)Math.Ceiling(presets.Length / (double)cols);
        for (var r = 0; r < rows; r++)
            PresetStrip.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var i = 0; i < presets.Length; i++)
        {
            var preset = presets[i];
            var btn = new AppButton { Classes = { "ghost", "home-preset-card" } };
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
            grid.Children.Add(new Border
            {
                Classes = { "home-preset-icon-box" },
                Child = new PathIcon
                {
                    Data = GetIconGeometry(Icons.SquareMultiple),
                    Width = 14,
                    Height = 14,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
            var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
            textStack.Children.Add(AppTypography.BindFontSize(new TextBlock
            {
                Text = preset.Name,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            }, AppTypography.Label));
            textStack.Children.Add(new TextBlock
            {
                Text = LocalizationText.Get("home.preset.tab_count", preset.Session.Paths.Length),
                Classes = { "home-muted" },
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(textStack, 1);
            grid.Children.Add(textStack);
            btn.Content = grid;
            ToolTip.SetTip(btn, string.Join("\n", preset.Session.Paths.Take(6)));
            btn.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(this) is MainWindow window)
                    await window.OpenGroupPresetAsync(preset);
            };
            Grid.SetRow(btn, i / cols);
            Grid.SetColumn(btn, i % cols);
            PresetStrip.Children.Add(btn);
        }
    }

    private Control CreateFolderRow(
        FileSystemEntry entry, string homeDir, DateTime lastUsedUtc, string? gitBranch, HomeItemActions actions)
    {
        var row = new Border { Classes = { "home-row-container" } };
        HomeItemActions.AttachLazyContextMenu(row, () => actions.CreateItemContextMenu(entry));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };

        var hit = new AppButton { Classes = { "ghost", "home-row-hit" } };
        var main = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*"), ColumnSpacing = 10 };
        main.Children.Add(actions.CreateFileIcon(entry, 24));

        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var name = AppTypography.BindFontSize(new FileNameText
        {
            Text = InterfaceLocationNames.Get(entry.FullPath, homeDir) ?? entry.DisplayName,
            FontWeight = FontWeight.Medium,
            VerticalAlignment = VerticalAlignment.Center
        }, AppTypography.Body);
        titleRow.Children.Add(name);

        if (!string.IsNullOrWhiteSpace(gitBranch))
        {
            var gitLabel = AppTypography.BindFontSize(new TextBlock
            {
                Text = gitBranch,
                FontFamily = Application.Current?.TryFindResource("FontFamilyMono", out var mono) == true && mono is FontFamily ff ? ff : FontFamily.Default,
                Classes = { "home-muted" }
            }, AppTypography.Meta);
            titleRow.Children.Add(new Border { Classes = { "home-git-pill" }, Child = gitLabel });
        }
        labels.Children.Add(titleRow);

        labels.Children.Add(new TextBlock
        {
            Text = HomePathFormatting.FormatParentPath(entry.FullPath, homeDir),
            Classes = { "home-row-path" }
        });
        Grid.SetColumn(labels, 1);
        main.Children.Add(labels);
        hit.Content = main;
        ToolTip.SetTip(hit, entry.FullPath);
        AutomationProperties.SetName(hit, entry.DisplayName);
        hit.Click += async (_, _) => await actions.GuardAsync(() => actions.OpenEntryAsync(entry));
        grid.Children.Add(hit);

        var rightOverlay = CreateMetaHoverSlot(
            row,
            lastUsedUtc != default ? HomeItemActions.FormatAddedTime(lastUsedUtc, DateTime.UtcNow) : null,
            () =>
            [
                CreateRowIconAction(Icons.Plus, LocalizationText.Get("home.action.open_in_new_tab"),
                    () => actions.GuardAsync(() => actions.OpenInNewTabAsync(entry.FullPath))),
                CreateRowIconAction(Icons.Location, LocalizationText.Get("home.action.locate"),
                    () => actions.GuardAsync(() => actions.RevealEntryAsync(entry)))
            ]);
        Grid.SetColumn(rightOverlay, 1);
        grid.Children.Add(rightOverlay);
        row.Child = grid;
        return row;
    }

    /// <summary>Zero-subprocess Git branch detection via bounded upward .git/HEAD lookup.</summary>
    private static Dictionary<string, string> ResolveGitBranches(string[] directories, CancellationToken token)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dir in directories)
        {
            token.ThrowIfCancellationRequested();
            if (FindGitBranchName(dir) is { Length: > 0 } branch)
                result[dir] = branch;
        }
        return result;
    }

    private static string? FindGitBranchName(string directoryPath)
    {
        try
        {
            var current = directoryPath;
            for (var depth = 0; depth < 6 && !string.IsNullOrEmpty(current); depth++)
            {
                var dotGit = System.IO.Path.Combine(current, ".git");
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
                        gitDir = System.IO.Path.IsPathRooted(raw) ? raw : System.IO.Path.GetFullPath(System.IO.Path.Combine(current, raw));
                    }
                }
                if (!string.IsNullOrEmpty(gitDir))
                {
                    var headPath = System.IO.Path.Combine(gitDir, "HEAD");
                    if (!File.Exists(headPath)) return null;
                    var head = File.ReadAllText(headPath).Trim();
                    const string refPrefix = "ref: refs/heads/";
                    if (head.StartsWith(refPrefix, StringComparison.Ordinal))
                        return head[refPrefix.Length..];
                    return head.Length >= 7 ? head[..7] : null;
                }
                var parent = System.IO.Path.GetDirectoryName(current);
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

    /* ============================================================
       MODULE 3: Recent / Inbox Files
       ============================================================ */
    private async Task RefreshInboxAsync(bool debounce = false)
    {
        if (!_attached || _navigation?.IsHomePage != true || _workspace == null || _actions == null || !_prefs.ShowInbox)
            return;
        Cancel(ref _inboxCancellation);
        var cts = new CancellationTokenSource();
        _inboxCancellation = cts;
        var token = cts.Token;
        var actions = _actions;
        var homeDir = _navigation.HomeDirectory;
        try
        {
            if (debounce)
                await Task.Delay(60, token);
            var items = await _workspace.GetInboxFilesAsync(homeDir, _inboxFilter, count: 5, token);
            var entries = items.Count > 0
                ? await actions.LoadEntriesAsync(items.Select(i => i.Path).ToArray(), token)
                : [];
            token.ThrowIfCancellationRequested();
            if (!_attached || _navigation?.IsHomePage != true) return;

            _inboxDirty = false;
            _lastInboxLoadedUtc = DateTime.UtcNow;
            var timeByPath = items.ToDictionary(i => i.Path, i => i.TimestampUtc, StringComparer.Ordinal);
            RenderInboxIfChanged(entries, homeDir, timeByPath, actions);
            if (_inboxFilter == HomeInboxFilter.All)
            {
                var metaByPath = items.ToDictionary(i => i.Path, StringComparer.Ordinal);
                var inboxSnapshot = entries.Select(entry =>
                {
                    metaByPath.TryGetValue(entry.FullPath, out var meta);
                    return new SnapshotInboxRow(
                        SnapshotEntry.FromEntry(entry),
                        meta?.TimestampUtc ?? default,
                        meta?.IsFromDownloads ?? false,
                        meta?.IsRecorded ?? false);
                }).ToArray();
                _snapshot?.Update(current => current with { InboxItems = inboxSnapshot });
            }
            StartupProfiler.Mark("home_inbox_ready", once: true);
        }
        catch (OperationCanceledException) { }
        finally { ClearIfCurrent(ref _inboxCancellation, cts); }
    }

    private void RenderInboxIfChanged(
        IReadOnlyList<FileSystemEntry> entries,
        string homeDir,
        Dictionary<string, DateTime> timeByPath,
        HomeItemActions actions)
    {
        var sig = string.Join(";", entries.Select(entry =>
        {
            timeByPath.TryGetValue(entry.FullPath, out var ts);
            return $"{entry.FullPath}|{entry.DisplayName}|{ts.Ticks}|{(entry.IsReadable ? 1 : 0)}";
        }));
        if (string.Equals(_renderedInboxSignature, sig, StringComparison.Ordinal))
            return;
        _renderedInboxSignature = sig;
        InboxList.Children.Clear();
        foreach (var entry in entries)
        {
            timeByPath.TryGetValue(entry.FullPath, out var ts);
            InboxList.Children.Add(CreateInboxRow(entry, homeDir, ts, actions));
        }
        InboxList.IsVisible = entries.Count > 0;
        InboxEmpty.IsVisible = entries.Count == 0;
    }

    private Control CreateInboxRow(FileSystemEntry entry, string homeDir, DateTime timestampUtc, HomeItemActions actions)
    {
        var row = new Border { Classes = { "home-row-container" } };
        HomeItemActions.AttachLazyContextMenu(row, () => actions.CreateItemContextMenu(entry));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };

        var hit = new AppButton { Classes = { "ghost", "home-row-hit" } };
        var main = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*"), ColumnSpacing = 10 };
        main.Children.Add(actions.CreateFileIcon(entry, 24));

        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(AppTypography.BindFontSize(new FileNameText
        {
            Text = entry.DisplayName,
            FontWeight = FontWeight.Medium
        }, AppTypography.Body));
        labels.Children.Add(new TextBlock
        {
            Text = HomePathFormatting.FormatParentPath(entry.FullPath, homeDir),
            Classes = { "home-row-path" }
        });
        Grid.SetColumn(labels, 1);
        main.Children.Add(labels);
        hit.Content = main;
        ToolTip.SetTip(hit, entry.FullPath);
        AutomationProperties.SetName(hit, entry.DisplayName);
        hit.Click += async (_, _) => await actions.GuardAsync(() => actions.OpenEntryAsync(entry));
        grid.Children.Add(hit);

        var rightOverlay = CreateMetaHoverSlot(
            row,
            timestampUtc != default ? HomeItemActions.FormatAddedTime(timestampUtc, DateTime.UtcNow) : null,
            () =>
            [
                CreateRowIconAction(Icons.Eye, LocalizationText.Get("home.action.preview"),
                    () => actions.GuardAsync(() => actions.PreviewEntryAsync(entry))),
                CreateRowIconAction(Icons.Location, LocalizationText.Get("home.action.locate"),
                    () => actions.GuardAsync(() => actions.RevealEntryAsync(entry)))
            ]);
        Grid.SetColumn(rightOverlay, 1);
        grid.Children.Add(rightOverlay);
        row.Child = grid;
        return row;
    }

    /* ============================================================
       MODULE 4: Unified Collections & Tags (Paginated & Lazy-Loaded)
       ============================================================ */
    private async Task RefreshCollectionsAsync()
    {
        if (!_attached || _navigation?.IsHomePage != true || _tags == null || _actions == null || !_prefs.ShowCollections)
            return;
        Cancel(ref _collectionsCancellation);
        var cts = new CancellationTokenSource();
        _collectionsCancellation = cts;
        var token = cts.Token;
        var tagsService = _tags;
        try
        {
            // Render immediately from the local SQLite cache; do not run full mdfind + xattr on startup.
            var (cached, snapshot) = await Task.Run(async () =>
            {
                var c = await tagsService.GetCachedCollectionsSnapshotAsync(token).ConfigureAwait(false);
                return (c, BuildCollectionSnapshot(c));
            }, token);

            token.ThrowIfCancellationRequested();
            if (!_attached || _navigation?.IsHomePage != true) return;

            ApplyCollectionSnapshot(snapshot, preserveCachedEntries: true);
            RenderTagPillsIfChanged();
            await RenderCollectionsBodyAsync();
            SaveCollectionsSnapshot(cached);
            StartupProfiler.Mark("home_collections_ready", once: true);

            var visiblePaths = GetVisibleCollectionPaths();
            if (visiblePaths.Length > 0)
            {
                bool visibleChanged;
                Interlocked.Increment(ref _selfCollectionVerifyDepth);
                try
                {
                    visibleChanged = await Task.Run(() => tagsService.VerifyCachedPathsAsync(visiblePaths, token), token);
                }
                finally
                {
                    Interlocked.Decrement(ref _selfCollectionVerifyDepth);
                }
                token.ThrowIfCancellationRequested();
                if (visibleChanged && _attached && _navigation?.IsHomePage == true)
                {
                    var (refreshedCached, refreshed) = await Task.Run(async () =>
                    {
                        var c = await tagsService.GetCachedCollectionsSnapshotAsync(token).ConfigureAwait(false);
                        return (c, BuildCollectionSnapshot(c));
                    }, token);
                    token.ThrowIfCancellationRequested();
                    if (!_attached || _navigation?.IsHomePage != true) return;

                    ApplyCollectionSnapshot(refreshed, preserveCachedEntries: true);
                    RenderTagPillsIfChanged();
                    var rebuilt = await RenderCollectionsBodyAsync();
                    SaveCollectionsSnapshot(refreshedCached);
                    if (rebuilt)
                        StartupProfiler.Mark("home_collections_rebuilt", once: true);
                }
            }

            ScheduleFinderReconciliation(tagsService);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                SetStatus(LocalizationText.Get("读取收藏夹失败：") + ex.Message);
        }
        finally { ClearIfCurrent(ref _collectionsCancellation, cts); }
    }

    private (IReadOnlyList<FileTag> tags, Dictionary<string, IReadOnlyList<string>> tagPaths, Dictionary<string, List<FileTag>> pathTags, string[] allUnique)
        BuildCollectionSnapshot(CachedTagCollectionsSnapshot cached)
    {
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
                ? set.OrderBy(System.IO.Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(p => p, StringComparer.Ordinal)
                    .ToArray()
                : [];
            tagPaths[TagKey(tag)] = paths;
            foreach (var path in paths)
            {
                if (!pathTags.TryGetValue(path, out var list))
                    pathTags[path] = list = [];
                list.Add(tag);
            }
        }

        var allUnique = pathTags.Keys
            .OrderBy(System.IO.Path.GetFileName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToArray();
        return (cached.Tags, tagPaths, pathTags, allUnique);
    }

    private void ApplyCollectionSnapshot(
        (IReadOnlyList<FileTag> tags, Dictionary<string, IReadOnlyList<string>> tagPaths, Dictionary<string, List<FileTag>> pathTags, string[] allUnique) snapshot,
        bool preserveCachedEntries = false)
    {
        _collectionsDirty = false;
        _loadedTags = snapshot.tags;
        _tagPaths = snapshot.tagPaths;
        _pathTags = snapshot.pathTags;
        _allUniqueCollectionPaths = snapshot.allUnique;
        if (!preserveCachedEntries)
            _entryCache.Clear();

        if (_activeTagKey != AllTagKey && !_tagPaths.ContainsKey(_activeTagKey))
        {
            _activeTagKey = AllTagKey;
            _collectionVisibleLimit = CollectionPageSize;
        }
    }

    private void SaveCollectionsSnapshot(CachedTagCollectionsSnapshot cached)
    {
        if (_snapshot == null) return;
        var tags = cached.Tags as FileTag[] ?? cached.Tags.ToArray();
        var memberships = cached.Memberships.Take(500).Select(m => new SnapshotTagMembership(m.TagName, m.FilePath)).ToArray();
        var entries = _allUniqueCollectionPaths
            .Take(CollectionPageSize)
            .Select(p => _entryCache.TryGetValue(p, out var e) ? SnapshotEntry.FromEntry(e) : null)
            .Where(e => e != null)
            .Cast<SnapshotEntry>()
            .ToArray();
        _snapshot.Update(current => current with
        {
            CollectionTags = tags,
            CollectionMemberships = memberships,
            CollectionEntries = entries
        });
    }

    private string[] GetVisibleCollectionPaths()
    {
        IReadOnlyList<string> fullPaths = _activeTagKey == AllTagKey
            ? _allUniqueCollectionPaths
            : (_tagPaths.TryGetValue(_activeTagKey, out var list) ? list : []);
        return fullPaths.Take(_collectionVisibleLimit).ToArray();
    }

    private void ScheduleFinderReconciliation(IFileTagService tagsService)
    {
        var now = DateTime.UtcNow;
        var lastTicks = Interlocked.Read(ref _lastFinderReconcileUtcTicks);
        if (lastTicks != 0 && now - new DateTime(lastTicks, DateTimeKind.Utc) < FinderReconcileCooldown)
            return;

        Cancel(ref _finderReconcileCancellation);
        _finderReconcileCancellation = new CancellationTokenSource();
        var reconcileToken = _finderReconcileCancellation.Token;
        var delay = RuntimePaths.TestRoot != null ? TimeSpan.FromMilliseconds(350) : TimeSpan.FromSeconds(4);

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, reconcileToken).ConfigureAwait(false);
                reconcileToken.ThrowIfCancellationRequested();
                await tagsService.ReconcileFinderTagsAsync(reconcileToken).ConfigureAwait(false);
                Interlocked.Exchange(ref _lastFinderReconcileUtcTicks, DateTime.UtcNow.Ticks);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[HomeDashboard] Background tag reconcile skipped: {ex.Message}");
            }
        }, reconcileToken);
    }

    private void RenderTagPillsIfChanged()
    {
        var sig = _activeTagKey + "|" + _pathTags.Count + "|" + string.Join(";", _loadedTags.Select(t =>
        {
            var key = TagKey(t);
            var count = _tagPaths.TryGetValue(key, out var list) ? list.Count : 0;
            return $"{key}|{t.DisplayName}|{t.ColorHex}|{count}|{(t.IsCustom ? 1 : 0)}";
        }));
        if (string.Equals(_renderedTagPillsSignature, sig, StringComparison.Ordinal))
            return;
        _renderedTagPillsSignature = sig;
        RenderTagPills();
    }

    private void RenderTagPills()
    {
        TagPillsPanel.Children.Clear();
        if (_actions == null) return;

        TagPillsPanel.Children.Add(CreateTagPill(
            key: AllTagKey,
            label: LocalizationText.Get("home.collections.all"),
            count: _pathTags.Count,
            colorHex: null,
            tag: null));

        foreach (var tag in _loadedTags)
        {
            var key = TagKey(tag);
            var count = _tagPaths.TryGetValue(key, out var list) ? list.Count : 0;
            if (count == 0 && !tag.IsCustom) continue;
            TagPillsPanel.Children.Add(CreateTagPill(key, tag.DisplayName, count, tag.ColorHex, tag));
        }

        var addBtn = new AppButton
        {
            Classes = { "ghost", "home-tag-pill", "add-pill" },
            Margin = new Thickness(0, 0, 6, 6),
            Content = "+ " + LocalizationText.Get("home.tag.new")
        };
        addBtn.Click += async (_, _) =>
        {
            if (_actions != null) await _actions.GuardAsync(_actions.CreateTagAsync);
        };
        TagPillsPanel.Children.Add(addBtn);
    }

    private Control CreateTagPill(string key, string label, int count, string? colorHex, FileTag? tag)
    {
        var btn = new AppButton
        {
            Classes = { "ghost", "home-tag-pill" },
            Margin = new Thickness(0, 0, 6, 6)
        };
        if (key == _activeTagKey) btn.Classes.Add("active");

        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrWhiteSpace(colorHex) && Color.TryParse(colorHex, out var color))
        {
            content.Children.Add(new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = new SolidColorBrush(color),
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        content.Children.Add(new TextBlock
        {
            Text = count.ToString(),
            Classes = { "home-muted" },
            VerticalAlignment = VerticalAlignment.Center
        });
        btn.Content = content;
        btn.Click += (_, _) =>
        {
            _activeTagKey = key;
            _collectionVisibleLimit = CollectionPageSize;
            RenderTagPillsIfChanged();
            _ = RenderCollectionsBodyAsync();
        };

        if (tag != null && _actions != null)
        {
            var capturedActions = _actions;
            HomeItemActions.AttachLazyContextMenu(btn, () => capturedActions.CreateFolderMenu(tag));
            EnableTagDrop(btn, tag);
        }
        return btn;
    }

    private async Task<bool> RenderCollectionsBodyAsync()
    {
        if (!_attached || _actions == null || _navigation == null || _workspace == null) return false;
        Cancel(ref _collectionEntriesCancellation);
        _collectionEntriesCancellation = new CancellationTokenSource();
        var token = _collectionEntriesCancellation.Token;

        var activeTag = _loadedTags.FirstOrDefault(t => TagKey(t) == _activeTagKey);
        IReadOnlyList<string> fullPaths = _activeTagKey == AllTagKey
            ? _allUniqueCollectionPaths
            : (_tagPaths.TryGetValue(_activeTagKey, out var list) ? list : []);

        var visiblePaths = fullPaths.Take(_collectionVisibleLimit).ToArray();
        var missing = visiblePaths.Where(p => !_entryCache.ContainsKey(p)).ToArray();
        if (missing.Length > 0)
        {
            try
            {
                var loaded = await _actions.LoadEntriesAsync(missing, token);
                token.ThrowIfCancellationRequested();
                if (!_attached || _navigation?.IsHomePage != true) return false;
                foreach (var entry in loaded)
                    _entryCache[entry.FullPath] = entry;
            }
            catch (OperationCanceledException) { return false; }
        }

        return RenderCollectionsBodyFromCache();
    }

    private bool RenderCollectionsBodyFromCache()
    {
        if (!_attached || _actions == null || _navigation == null || _workspace == null) return false;
        var activeTag = _loadedTags.FirstOrDefault(t => TagKey(t) == _activeTagKey);
        IReadOnlyList<string> fullPaths = _activeTagKey == AllTagKey
            ? _allUniqueCollectionPaths
            : (_tagPaths.TryGetValue(_activeTagKey, out var list) ? list : []);
        var visiblePaths = fullPaths.Take(_collectionVisibleLimit).ToArray();
        var entries = visiblePaths
            .Select(p => _entryCache.TryGetValue(p, out var entry) ? entry : null)
            .Where(e => e != null)
            .Cast<FileSystemEntry>()
            .ToArray();

        var isGrid = string.Equals(_prefs.CollectionViewMode, HomeCollectionViewModes.Grid, StringComparison.OrdinalIgnoreCase);
        var remaining = Math.Max(0, fullPaths.Count - entries.Length);
        var sig = string.Concat(
            _activeTagKey, "|", isGrid ? "g" : "l", "|", remaining, "|",
            string.Join(";", entries.Select(entry =>
            {
                var tagsKey = _activeTagKey == AllTagKey && _pathTags.TryGetValue(entry.FullPath, out var itemTags)
                    ? string.Join(",", itemTags.Take(2).Select(t => $"{t.DisplayName}:{t.ColorHex}"))
                    : "";
                return $"{entry.FullPath}|{entry.DisplayName}|{entry.Size}|{entry.LastModified.Ticks}|{(entry.IsReadable ? 1 : 0)}|{tagsKey}";
            })));
        if (string.Equals(_renderedCollectionsSignature, sig, StringComparison.Ordinal))
            return false;
        _renderedCollectionsSignature = sig;

        CollectionsListPanel.Children.Clear();
        CollectionsGridPanel.Children.Clear();

        CollectionsListPanel.IsVisible = !isGrid && entries.Length > 0;
        CollectionsGridPanel.IsVisible = isGrid && entries.Length > 0;
        CollectionsEmpty.IsVisible = entries.Length == 0;

        CollectionsShowMoreButton.IsVisible = remaining > 0;
        if (remaining > 0)
            CollectionsShowMoreButton.Content = LocalizationText.Get("home.collections.show_more", remaining);

        if (entries.Length == 0)
        {
            CollectionsEmpty.Text = activeTag != null
                ? LocalizationText.Get("home.empty.tag_folder", activeTag.DisplayName)
                : LocalizationText.Get("home.empty.collections");
            return true;
        }

        var homeDir = _navigation.HomeDirectory;
        if (isGrid)
        {
            foreach (var entry in entries)
                CollectionsGridPanel.Children.Add(CreateCollectionGridTile(entry, activeTag, homeDir, _actions));
        }
        else
        {
            foreach (var entry in entries)
                CollectionsListPanel.Children.Add(CreateCollectionListRow(entry, activeTag, homeDir, _actions, _workspace));
        }
        return true;
    }

    private void OnCollectionsShowMore(object? sender, RoutedEventArgs e)
    {
        _collectionVisibleLimit += CollectionPageSize;
        _ = RenderCollectionsBodyAsync();
    }

    private Control CreateCollectionListRow(
        FileSystemEntry entry, FileTag? activeTag, string homeDir, HomeItemActions actions, HomeWorkspaceService workspace)
    {
        var row = new Border
        {
            Classes = { "home-row-container" },
            Opacity = entry.IsReadable ? 1 : 0.55
        };
        HomeItemActions.AttachLazyContextMenu(row, () => actions.CreateItemContextMenu(entry, activeTag));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto"), ColumnSpacing = 10 };

        var hit = new AppButton { Classes = { "ghost", "home-row-hit" } };
        var main = new Grid { ColumnDefinitions = new ColumnDefinitions("26,*"), ColumnSpacing = 10 };
        main.Children.Add(actions.CreateFileIcon(entry, 24));
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(AppTypography.BindFontSize(new FileNameText
        {
            Text = entry.DisplayName,
            FontWeight = FontWeight.Medium
        }, AppTypography.Body));
        labels.Children.Add(new TextBlock
        {
            Text = HomePathFormatting.FormatParentPath(entry.FullPath, homeDir),
            Classes = { "home-row-path" }
        });
        Grid.SetColumn(labels, 1);
        main.Children.Add(labels);
        hit.Content = main;
        ToolTip.SetTip(hit, entry.FullPath);
        AutomationProperties.SetName(hit, entry.DisplayName);
        hit.Click += async (_, _) => await actions.GuardAsync(() => actions.OpenEntryAsync(entry));
        grid.Children.Add(hit);

        if (_activeTagKey == AllTagKey && _pathTags.TryGetValue(entry.FullPath, out var itemTags) && itemTags.Count > 0)
        {
            var tagChips = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            foreach (var t in itemTags.Take(2))
            {
                var chipContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                if (Color.TryParse(t.ColorHex, out var c))
                    chipContent.Children.Add(new Ellipse { Width = 6, Height = 6, Fill = new SolidColorBrush(c), VerticalAlignment = VerticalAlignment.Center });
                chipContent.Children.Add(AppTypography.BindFontSize(new TextBlock { Text = t.DisplayName, Classes = { "home-muted" } }, AppTypography.Meta));
                tagChips.Children.Add(new Border { Classes = { "home-item-tag-chip" }, Child = chipContent });
            }
            Grid.SetColumn(tagChips, 1);
            grid.Children.Add(tagChips);
        }

        if (!entry.IsDirectory && DistributionChannel.SupportsSystemIntegration && System.IO.Path.IsPathFullyQualified(entry.FullPath))
        {
            var commands = workspace.GetCommands(entry.FullPath);
            if (commands.Count > 0)
            {
                var primary = commands[0];
                var runBtn = new AppButton
                {
                    Classes = { "ghost", "home-script-run" },
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 4,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            new PathIcon { Data = GetIconGeometry(Icons.Play), Width = 10, Height = 10 },
                            new TextBlock { Text = primary.Name, VerticalAlignment = VerticalAlignment.Center }
                        }
                    }
                };
                ToolTip.SetTip(runBtn, primary.Command);
                runBtn.Click += async (_, e) =>
                {
                    e.Handled = true;
                    await actions.GuardAsync(() => actions.RunScriptCommandAsync(entry.FullPath, primary));
                };
                Grid.SetColumn(runBtn, 2);
                grid.Children.Add(runBtn);
            }
            else if (HomeScriptCommand.IsScript(entry.FullPath))
            {
                var setupBtn = new AppButton
                {
                    Classes = { "ghost", "home-script-run", "setup" },
                    VerticalAlignment = VerticalAlignment.Center,
                    Content = LocalizationText.Get("home.script.configure")
                };
                ToolTip.SetTip(setupBtn, LocalizationText.Get("编辑脚本命令…"));
                setupBtn.Click += async (_, e) =>
                {
                    e.Handled = true;
                    await actions.GuardAsync(() => actions.EditCommandsAsync(entry.FullPath));
                };
                Grid.SetColumn(setupBtn, 2);
                grid.Children.Add(setupBtn);
            }
        }

        var metaParts = new List<string>(2);
        if (!entry.IsDirectory && entry.Size > 0) metaParts.Add(entry.FormattedSize);
        if (entry.LastModified != default) metaParts.Add(HomeItemActions.FormatAddedTime(entry.LastModified.ToUniversalTime(), DateTime.UtcNow));
        var rightOverlay = CreateMetaHoverSlot(
            row,
            metaParts.Count > 0 ? string.Join(" · ", metaParts) : null,
            () =>
            [
                CreateRowIconAction(Icons.Eye, LocalizationText.Get("home.action.preview"),
                    () => actions.GuardAsync(() => actions.PreviewEntryAsync(entry))),
                CreateRowIconAction(Icons.Location, LocalizationText.Get("home.action.locate"),
                    () => actions.GuardAsync(() => actions.RevealEntryAsync(entry)))
            ]);
        Grid.SetColumn(rightOverlay, 3);
        grid.Children.Add(rightOverlay);

        row.Child = grid;
        return row;
    }

    private Control CreateCollectionGridTile(FileSystemEntry entry, FileTag? activeTag, string homeDir, HomeItemActions actions)
    {
        var btn = new AppButton
        {
            Classes = { "ghost", "home-grid-tile" },
            Width = 206,
            Margin = new Thickness(0, 0, 8, 8),
            Opacity = entry.IsReadable ? 1 : 0.55
        };
        HomeItemActions.AttachLazyContextMenu(btn, () => actions.CreateItemContextMenu(entry, activeTag));
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("28,*"), ColumnSpacing = 10 };
        grid.Children.Add(actions.CreateFileIcon(entry, 26));
        var labels = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(AppTypography.BindFontSize(new FileNameText
        {
            Text = entry.DisplayName,
            FontWeight = FontWeight.Medium
        }, AppTypography.Label));
        labels.Children.Add(new TextBlock
        {
            Text = HomePathFormatting.FormatParentPath(entry.FullPath, homeDir),
            Classes = { "home-row-path" }
        });
        Grid.SetColumn(labels, 1);
        grid.Children.Add(labels);
        btn.Content = grid;
        ToolTip.SetTip(btn, entry.FullPath);
        AutomationProperties.SetName(btn, entry.DisplayName);
        btn.Click += async (_, _) => await actions.GuardAsync(() => actions.OpenEntryAsync(entry));
        return btn;
    }

    internal static Panel CreateMetaHoverSlot(Control row, string? metaText, Func<Control[]> hoverButtonsFactory)
    {
        var slot = new Panel { VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(metaText))
        {
            slot.Children.Add(new TextBlock
            {
                Text = metaText,
                Classes = { "home-muted", "home-row-meta" },
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 2, 0)
            });
        }

        // Materialize row hover buttons only on first hover/focus to keep initial Home render lightweight.
        var materialized = false;
        void EnsureActions(object? sender, EventArgs e)
        {
            if (materialized) return;
            materialized = true;
            row.PointerEntered -= EnsureActions;
            row.GotFocus -= EnsureActions;
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 2,
                Classes = { "home-row-actions" },
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            foreach (var button in hoverButtonsFactory())
                actions.Children.Add(button);
            slot.Children.Add(actions);
        }

        row.PointerEntered += EnsureActions;
        row.GotFocus += EnsureActions;
        return slot;
    }

    private static AppButton CreateRowIconAction(string iconData, string tooltip, Func<Task> action)
    {
        var btn = new AppButton
        {
            Classes = { "ghost", "icon-action", "small" },
            Content = new PathIcon { Data = GetIconGeometry(iconData), Width = 14, Height = 14 }
        };
        ToolTip.SetTip(btn, tooltip);
        AutomationProperties.SetName(btn, tooltip);
        btn.Click += async (_, e) =>
        {
            e.Handled = true;
            await action();
        };
        return btn;
    }

    /* ============================================================
       Drag & Drop into Collections Card / Tag Pills
       ============================================================ */
    private void SetupCollectionsDrop()
    {
        DragDrop.SetAllowDrop(CollectionsCard, true);
        CollectionsCard.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var targetTag = _loadedTags.FirstOrDefault(t => TagKey(t) == _activeTagKey);
            var canDrop = targetTag != null && LocalDropPaths(e).Length > 0;
            e.DragEffects = canDrop ? DragDropEffects.Link : DragDropEffects.None;
            CollectionsCard.Classes.Set("drop-target", canDrop);
            e.Handled = true;
        });
        CollectionsCard.AddHandler(DragDrop.DragLeaveEvent, (_, _) => CollectionsCard.Classes.Remove("drop-target"));
        CollectionsCard.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            CollectionsCard.Classes.Remove("drop-target");
            var targetTag = _loadedTags.FirstOrDefault(t => TagKey(t) == _activeTagKey);
            var paths = LocalDropPaths(e);
            if (targetTag != null && paths.Length > 0 && _actions != null)
                await _actions.GuardAsync(() => _actions.AddPathsAsync(targetTag, paths));
            e.Handled = true;
        });
    }

    private void EnableTagDrop(AppButton pill, FileTag tag)
    {
        DragDrop.SetAllowDrop(pill, true);
        pill.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            var canDrop = LocalDropPaths(e).Length > 0;
            e.DragEffects = canDrop ? DragDropEffects.Link : DragDropEffects.None;
            pill.Classes.Set("drop-target", canDrop);
            e.Handled = true;
        });
        pill.AddHandler(DragDrop.DragLeaveEvent, (_, _) => pill.Classes.Remove("drop-target"));
        pill.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            pill.Classes.Remove("drop-target");
            var paths = LocalDropPaths(e);
            if (paths.Length > 0 && _actions != null)
                await _actions.GuardAsync(() => _actions.AddPathsAsync(tag, paths));
            e.Handled = true;
        });
    }

    private static string[] LocalDropPaths(DragEventArgs e)
    {
        var items = e.DataTransfer.TryGetFiles();
        if (items == null) return [];
        return items.Where(i => i.Path.IsFile).Select(i => i.Path.LocalPath)
            .Where(System.IO.Path.IsPathFullyQualified).Distinct(StringComparer.Ordinal).ToArray();
    }

    /* ============================================================
       Header & Segmented Event Handlers
       ============================================================ */
    private async void OnOpenDiskManagement(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window)
            await window.OpenDiskManagementAsync();
    }

    private void OnOpenWorkgroupsMenu(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow window && sender is Control anchor)
            window.OpenGroupPresetsMenu(anchor);
    }

    private void OnInboxFilterAll(object? sender, RoutedEventArgs e) => SetInboxFilter(HomeInboxFilter.All);
    private void OnInboxFilterDownloads(object? sender, RoutedEventArgs e) => SetInboxFilter(HomeInboxFilter.Downloads);
    private void OnInboxFilterEdited(object? sender, RoutedEventArgs e) => SetInboxFilter(HomeInboxFilter.Edited);

    private void SetInboxFilter(HomeInboxFilter filter)
    {
        _inboxFilter = filter;
        SetActiveClass(InboxAllButton, filter == HomeInboxFilter.All);
        SetActiveClass(InboxDownloadsButton, filter == HomeInboxFilter.Downloads);
        SetActiveClass(InboxEditedButton, filter == HomeInboxFilter.Edited);
        _inboxDirty = true;
        _ = RefreshInboxAsync();
    }

    private void OnCollectionsListView(object? sender, RoutedEventArgs e) => SetCollectionViewMode(HomeCollectionViewModes.List);
    private void OnCollectionsGridView(object? sender, RoutedEventArgs e) => SetCollectionViewMode(HomeCollectionViewModes.Grid);

    private void SetCollectionViewMode(string mode)
    {
        if (_workspace != null)
            _workspace.SaveSectionPreferences(_prefs with { CollectionViewMode = mode });
        else
        {
            _prefs = _prefs with { CollectionViewMode = mode };
            ApplySectionPreferences();
            _ = RenderCollectionsBodyAsync();
        }
    }

    private static void SetActiveClass(Control control, bool active)
        => control.Classes.Set("active", active);

    private static string TagKey(FileTag tag)
        => $"{tag.Kind}:{FileTagCatalog.NormalizeName(tag.Name).ToUpperInvariant()}";
}
