using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
#if !WINDOWS
using MacExplorer.AwAUI.Platform.MacOS;
#endif
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Full AwAUI desktop shell bound directly to the reused MainWindowViewModel / FileListViewModel.
/// Zero bypasses: navigation, sorting, grouping, filtering, tabs, sidebar pins/disks/plugins,
/// thumbnails, and settings all flow through the original C# business layer.
/// </summary>
public sealed partial class MainShellView : ReactiveViewComponent
{
    private readonly MainWindowViewModel _vm;
    private readonly IServiceProvider _services;
    private readonly string? _captureDir;
    private readonly bool _verifyInteractions;
    private readonly string? _realTestIpcDir;
    private readonly IThumbnailService? _thumbnails;
    private readonly FileOperationsCoordinator _fileOps;
    private readonly ShortcutDispatcher _shortcutDispatcher;
    private readonly List<FileSystemEntry> _selectedEntries = [];
    private string? _pendingRenamePath;
    private bool _showFileDelivery;
    private bool _showSubscription;
    private PremiumFeature _requestedSubscriptionFeature;
    private FileDeliveryView? _deliveryView;
    private string? _availableUpdateVersion;
    private AppUpdateMonitor? _updateMonitor;

    private void OnAvailableUpdateChanged(VersionInfo? version)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            _availableUpdateVersion = version?.Version;
            Invalidate();
        });

    private void OnNewUpdateDiscovered(VersionInfo version)
        => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            ToastManager.Show(LocalizationText.Get("发现新版本 {0}", version.Version) + "\n" +
                LocalizationText.Get("updates.available_tip"), "info", 15000, () => OpenSettingsTab("about"));
        });
    private sealed class TabPageState
    {
        public string Page { get; set; } = "Files"; // Files | Home | Settings | Disks | Network | Ai | PluginSurface | Git
        public bool HasReachedVirtualPath { get; set; }
        public string? SettingsSection { get; set; }
        public string? SettingsFolderSizeDirectory { get; set; }
        public string? SettingsPluginSubTab { get; set; }
        public string? SettingsMarketKeyword { get; set; }
        public int SettingsRequestSeq { get; set; }
        public GitWorkspaceView? GitView { get; set; }
        public string AiInitialMode { get; set; } = "text";
        public string? PluginId { get; set; }
        public string? SurfaceId { get; set; }
        public string? PluginTitle { get; set; }
        public string? PluginIcon { get; set; }
        public AwPluginSurfaceView? PluginSurface { get; set; }
        public bool PluginSurfaceLoading { get; set; }
        public string? PluginSurfaceError { get; set; }
        public int PluginLoadSeq { get; set; }
        public CancellationTokenSource? PluginLoadCts { get; set; }
        public FastFileListView? MountedFileListView { get; set; }
        public FastFileListView.TabViewSnapshot? FileListSnapshot { get; set; }
        public int TabSwitchToken { get; set; }
        public FastFileListView.ScrollRestoreRequest? PendingScrollRestore { get; set; }
        public FileSystemEntry? PendingFastListFocusEntry { get; set; }
        public HashSet<string> SelectedPathsCache { get; set; } = new(StringComparer.Ordinal);
        public HashSet<string> CutPathsCache { get; set; } = new(StringComparer.Ordinal);
        public MillerColumnsView? MountedMillerView { get; set; }
        public FileGalleryView? MountedGalleryView { get; set; }
        public FinderToolbarView? MountedToolbarView { get; set; }
        public BreadcrumbBarView? MountedBreadcrumbView { get; set; }
        public FileListHeaderView? MountedHeaderView { get; set; }
        public WorkspaceStatusBarView? MountedStatusBarView { get; set; }
        public HomeDashboardView? MountedHomeView { get; set; }
        public AiTextSearchChromeView? MountedAiTextSearchChrome { get; set; }
        public InfoPanelView? MountedInfoPanelView { get; set; }
        public string? InfoPanelKey { get; set; }
        public HashSet<string> HiddenColumns { get; } = new(FileListHeaderView.DefaultHiddenColumns, StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, double> ColumnWidths { get; } = FileListHeaderView.CreateDefaultWidthMap();
        public string[] ColumnOrder { get; set; } = FileListHeaderView.OrderedColumnKeys.ToArray();
        public bool ColumnLayoutSynced { get; set; }
        public System.Collections.Specialized.INotifyCollectionChanged? TrackedEntriesNotify { get; set; }
        public System.Collections.Specialized.NotifyCollectionChangedEventHandler? TrackedEntriesHandler { get; set; }
        public int EntriesCollectionVersion { get; set; }
        public IReadOnlyList<FileSystemEntry>? CachedFilterSource { get; set; }
        public int CachedFilterSourceCount { get; set; } = -1;
        public int CachedFilterEntriesVersion { get; set; } = -1;
        public string? CachedBenchmarkFilter { get; set; }
        public IReadOnlyList<FileSystemEntry>? CachedVisibleEntries { get; set; }
    }

    private static void DisposeTabEntriesTracking(TabPageState state)
    {
        if (state.TrackedEntriesNotify != null && state.TrackedEntriesHandler != null)
            state.TrackedEntriesNotify.CollectionChanged -= state.TrackedEntriesHandler;
        state.TrackedEntriesNotify = null;
        state.TrackedEntriesHandler = null;
        state.CachedVisibleEntries = null;
    }

    private readonly Dictionary<ExplorerTabViewModel, TabPageState> _tabStates = [];
    private readonly TabPageState _fallbackTabState = new();
    private int _tabSwitchSeq;

    private TabPageState GetOrCreateTabState(ExplorerTabViewModel tab)
    {
        if (!_tabStates.TryGetValue(tab, out var state))
        {
            state = InferInitialTabState(tab.FileList);
            _tabStates[tab] = state;
        }
        return state;
    }

    private static TabPageState InferInitialTabState(FileListViewModel fl)
    {
        if (fl.IsSettingsPage) return new TabPageState { Page = "Settings", HasReachedVirtualPath = true };
        if (fl.IsDiskManagementPage) return new TabPageState { Page = "Disks", HasReachedVirtualPath = true };
        if (fl.IsNetworkPage) return new TabPageState { Page = "Network", HasReachedVirtualPath = true };
        if (fl.IsGitWorkspacePage) return new TabPageState { Page = "Git", HasReachedVirtualPath = true };
        if (fl.IsAiTextSearchPage)
            return new TabPageState { Page = "Ai", AiInitialMode = "text", HasReachedVirtualPath = true };
        if (fl.IsAiView)
        {
            var mode = AiPathHelper.IsAiPath(fl.CurrentPath)
                ? AiPathHelper.Parse(fl.CurrentPath).Mode
                : fl.AiViewMode;
            return new TabPageState { Page = "Files", AiInitialMode = AiSearchView.FromAiViewMode(mode) };
        }
        if (fl.IsPluginPage && VirtualPath.TryParsePluginPath(fl.CurrentPath, out var pluginId, out var surfaceId))
            return new TabPageState { Page = "PluginSurface", PluginId = pluginId, SurfaceId = surfaceId, HasReachedVirtualPath = true };
        if (fl.IsHomePage) return new TabPageState { Page = "Home" };
        return new TabPageState { Page = "Files" };
    }

    private TabPageState ActiveTabState
    {
        get
        {
            var tab = _vm.SelectedTab ?? _vm.Tabs.FirstOrDefault();
            return tab != null ? GetOrCreateTabState(tab) : _fallbackTabState;
        }
    }

    private string ActivePage => ActiveTabState.Page;

    private bool _showPaneLayoutPopup;
    private bool _showGroupPresetsPopup;
    private readonly Ref<Element> _presetsBtnRef = new();
    private readonly Ref<Element> _paneLayoutBtnRef = new();
    private float _presetsPopupTop = 42f;
    private float _presetsPopupRight = 48f;
    private float _paneLayoutPopupTop = 46f;
    private float _paneLayoutPopupRight = 12f;
    private bool _showSidebar = true;
    private bool _sidebarRailMode;
    private double _workspaceWidth;

    private void SetRailMode(bool rail)
    {
        if (_vm.IsMultiPane && _vm.SelectedTab is { } tab)
            tab.IsSplitSidebarOpen = !rail;
        else
            _sidebarRailMode = rail;
        Invalidate();
    }
    private bool _useVerticalTabs;
    private string _lastKeyInfo = "";
    private bool _trafficLightsHovered;
    private int _pressedTrafficLight = -1;
    private FastFileListView? _mountedFileListView;
    private MillerColumnsView? _mountedMillerView;
    private FileGalleryView? _mountedGalleryView;
    private FinderSidebarView? _mountedSidebarView;
    private ChromiumTabStripSurface? _mountedTabStrip;
    private FinderToolbarView? _mountedToolbarView;
    private BreadcrumbBarView? _mountedBreadcrumbView;
    private FileListHeaderView? _mountedHeaderView;
    private WorkspaceStatusBarView? _mountedStatusBarView;
    private HomeDashboardView? _mountedHomeView;

    private static ImageSource? _tlCloseSvg;
    private static ImageSource? _tlMinSvg;
    private static ImageSource? _tlEnterFsSvg;
    private static ImageSource? _tlExitFsSvg;

    private static ImageSource TlCloseSvg => _tlCloseSvg ??= ImageSource.FromSvg(global::AwAUI.Svg.SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"12\" height=\"12\" viewBox=\"0 0 12 12\">" +
        "<path d=\"M3.75,3.75 L8.25,8.25 M8.25,3.75 L3.75,8.25\" stroke=\"#760E08\" stroke-width=\"1.25\" stroke-linecap=\"round\" fill=\"none\"/></svg>"));
    private static ImageSource TlMinSvg => _tlMinSvg ??= ImageSource.FromSvg(global::AwAUI.Svg.SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"12\" height=\"12\" viewBox=\"0 0 12 12\">" +
        "<path d=\"M3,6 H9\" stroke=\"#805400\" stroke-width=\"1.25\" stroke-linecap=\"round\" fill=\"none\"/></svg>"));
    private static ImageSource TlEnterFsSvg => _tlEnterFsSvg ??= ImageSource.FromSvg(global::AwAUI.Svg.SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"12\" height=\"12\" viewBox=\"0 0 12 12\">" +
        "<path d=\"M3,3 H7 L3,7 Z M9,9 H5 L9,5 Z\" fill=\"#075D13\"/></svg>"));
    private static ImageSource TlExitFsSvg => _tlExitFsSvg ??= ImageSource.FromSvg(global::AwAUI.Svg.SvgDocument.Parse(
        "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"12\" height=\"12\" viewBox=\"0 0 12 12\">" +
        "<path d=\"M5.25,5.25 H2.75 L5.25,2.75 Z M6.75,6.75 H9.25 L6.75,9.25 Z\" fill=\"#075D13\"/></svg>"));
    private PaneLayoutMode _paneLayout = PaneLayoutMode.Single;
    private int _activePaneIndex;
    private readonly HashSet<string> _hiddenColumns = new(FileListHeaderView.DefaultHiddenColumns, StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _columnWidths = FileListHeaderView.CreateDefaultWidthMap();
    private string[] _columnOrder = FileListHeaderView.OrderedColumnKeys.ToArray();
    private FileListColumnLayoutService? _trackedColumnLayout;
    private bool _updatingColumnLayout;
    private System.Collections.Specialized.INotifyCollectionChanged? _trackedEntriesNotify;
    private System.Collections.Specialized.INotifyCollectionChanged? _trackedSelectedEntriesNotify;
    private bool _syncingSelectionToFileList;
    private bool _suppressScrollResetForNextDirChange;
    private int _scrollRestoreVersion;
    private string? _keyboardFocusPath;
    private int _entriesCollectionVersion;
    private IReadOnlyList<FileSystemEntry>? _cachedFilterSource;
    private int _cachedFilterSourceCount = -1;
    private int _cachedFilterEntriesVersion = -1;
    private IReadOnlyList<FileSystemEntry>? _cachedVisibleEntries;
    private int? _forcedHoverIndex;
    private bool _forceExpandHoveredFolder;
    private string? _forceOpenToolbarDropdown;
    private bool _showCopilot;
    private CopilotPanelView? _copilotPanelView;
    private FeatureAccessService? _subscribedFeatureAccess;
    private readonly ISettingsService? _shellSettings;
    private bool CopilotEnabled => _shellSettings?.Get(Copilot.CopilotSettings.EnabledKey, false) == true;
    internal Action? CopilotFocusRestoreOverrideForTests { get; set; }

    private void ToggleCopilot()
    {
        if (_showCopilot)
        {
            SetCopilotOpen(false);
            return;
        }
        if (!TryUseFeature(PremiumFeature.Copilot) || !CopilotEnabled) return;
        SetCopilotOpen(true);
    }

    private CopilotPanelView EnsureCopilotPanel()
    {
        if (_copilotPanelView != null) return _copilotPanelView;
        var panel = new CopilotPanelView(
            () => SetCopilotOpen(false),
            _services,
            () =>
            {
                SetCopilotOpen(false, restoreFocus: false);
                OpenSettingsTab("copilot");
            })
        {
            ActivePane = () => ActiveList,
            Key = "copilot-panel"
        };
        _copilotPanelView = panel;
        return panel;
    }

    private void SetCopilotOpen(bool open, bool restoreFocus = true, bool requireEnabled = true)
    {
        if (open && requireEnabled && !CopilotEnabled) open = false;
        if (open) EnsureCopilotPanel().SetOpen(true);
        else _copilotPanelView?.SetOpen(false);
        if (_showCopilot == open) return;
        _showCopilot = open;
        if (!open && restoreFocus)
            RestoreFocusAfterCopilotClosed();
        Invalidate();
    }

    private void RestoreFocusAfterCopilotClosed()
    {
        if (CopilotFocusRestoreOverrideForTests is { } overrideFocus)
        {
            overrideFocus();
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _showCopilot || _showSubscription || AwModalHost.HasOpenModal || App.IsShuttingDown)
                return;
            if (ActivePage == "Files"
                && ActiveList.ViewMode is not (ViewMode.Column or ViewMode.Gallery)
                && _mountedFileListView is { IsMounted: true } list)
            {
                list.FocusSurface();
                if (Root?.FocusManager.FocusedElement is { } focused
                    && string.Equals(focused.Tag, "canvas", StringComparison.Ordinal))
                    return;
            }
            foreach (var rootEl in GetRootElements())
            {
                if (FindFocusableCanvas(rootEl) is { } canvas)
                {
                    canvas.Focus();
                    return;
                }
            }
            foreach (var rootEl in GetRootElements())
            {
                if (rootEl.IsFocusable)
                {
                    rootEl.Focus();
                    return;
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private void AttachFeatureAccessChanged()
    {
        var access = _services.GetService<FeatureAccessService>() ?? FeatureAccess.Current;
        if (ReferenceEquals(_subscribedFeatureAccess, access)) return;
        DetachFeatureAccessChanged();
        if (access == null) return;
        _subscribedFeatureAccess = access;
        access.Changed += OnFeatureAccessChanged;
    }

    private void DetachFeatureAccessChanged()
    {
        if (_subscribedFeatureAccess == null) return;
        _subscribedFeatureAccess.Changed -= OnFeatureAccessChanged;
        _subscribedFeatureAccess = null;
    }

    private void OnFeatureAccessChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) ApplyFeatureAccessChanged();
        else Dispatcher.UIThread.Post(ApplyFeatureAccessChanged);
    }

    private void ApplyFeatureAccessChanged()
    {
        if (App.IsShuttingDown || FeatureAccess.CanUse(PremiumFeature.Copilot)) return;
        if (_showCopilot) SetCopilotOpen(false);
        _copilotPanelView?.StopIfRunning();
    }

    private void SetVerticalTabs(bool enabled)
    {
        _useVerticalTabs = enabled;
        if (_shellSettings != null) VerticalTabBarPreferences.SetEnabled(_shellSettings, enabled);
        Invalidate();
    }

    private void OnShellSettingChanged(string key)
    {
        if (key == TabGroupPresets.SettingKey)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsMounted && _showGroupPresetsPopup)
                    Invalidate();
            });
            return;
        }
        if (key != Copilot.CopilotSettings.EnabledKey && !VerticalTabBarPreferences.IsRelatedSetting(key)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _shellSettings == null) return;
            if (!CopilotEnabled)
            {
                SetCopilotOpen(false, restoreFocus: false);
                _copilotPanelView?.StopIfRunning();
            }
            _useVerticalTabs = VerticalTabBarPreferences.IsEnabled(_shellSettings);
            Invalidate();
        });
    }
    private bool _showSuperPreview;
    private bool _showGlobalSearch;
    private string _globalSearchInitialQuery = "";
    private bool _showTaskOverlay;
    internal interface INativeContextMenuHostForTests
    {
        bool IsOpen { get; }
        bool RequiresPreviewOcclusion => false;
        void Show(
            IReadOnlyList<ContextMenuEntry> items,
            global::AwAUI.Point pos,
            Action? onDismiss,
            Action<global::AwAUI.Point>? onRightClickElsewhere);
        void UpdateItems(IReadOnlyList<ContextMenuEntry> items);
        void Hide();
        bool HandleKeyDown(KeyEvent ke) => false;
    }

    private enum ContextMenuTargetKind
    {
        Generic,
        Entry,
        Sidebar
    }

    private sealed record ActiveContextMenuSession(
        long Generation,
        AwContextMenuView? InWindowMenu,
        bool IsNative,
        ContextMenuTargetKind Kind,
        FileListViewModel? OwnerFileList,
        string? OwnerPath,
        string? OwnerOperationDirectory,
        string? TargetPath,
        string? SidebarKind,
        string? SidebarPathOrId);

    private AwContextMenuView? _contextMenu;
    private long _contextMenuGeneration;
    private ActiveContextMenuSession? _activeContextMenuSession;
    internal INativeContextMenuHostForTests? NativeContextMenuHostForTests { get; set; }
    internal Func<ShortcutCallbacks, ShortcutCallbacks>? GlobalShortcutCallbacksTransformForTests { get; set; }
    internal Action<Action>? ContextMenuUiPostOverrideForTests { get; set; }
    internal AwContextMenuView? ContextMenuForTests => _contextMenu;
    internal long ContextMenuGenerationForTests => Volatile.Read(ref _contextMenuGeneration);
#if !WINDOWS
    private MacNativeContextMenuHost? _nativeContextMenu;
#endif
    private bool IsNativeContextMenuOpen =>
        NativeContextMenuHostForTests != null
            ? NativeContextMenuHostForTests.IsOpen
            :
#if WINDOWS
            false;
#else
            _nativeContextMenu?.IsOpen == true;
#endif
    private bool _useInWindowContextMenuForCapture;
    private long _lastContextMenuOpenTickMs;
    private global::AwAUI.Point _lastContextMenuOpenPos;
    private FileSystemEntry? _selectedEntry;
    private FileListViewModel? _trackedFileList;
    private PluginManager? _trackedPluginManager;
    private Action? _pluginsChangedHandler;
    private bool _captureTriggered;
    private Action? _bgChangedHandler;
    private Action? _folderStyleChangedHandler;
    private readonly Dictionary<ExplorerTabViewModel, IServiceScope> _tabScopes = [];
    private global::AwAUI.UI.UIRoot? _attachedRoot;
    private int _pathEditRequestSeq;
    private int _breadcrumbKeySeq;
    private BackgroundThemeComposition? _wallpaperFrame;
    private WallpaperRenderKey? _wallpaperFrameKey;
    private WallpaperRenderKey? _wallpaperPendingKey;
    private CancellationTokenSource? _wallpaperRenderCts;
    private int _wallpaperOptionsRevision;
    private int _wallpaperRevision;
    private bool _usingStartupWallpaper;
    private readonly List<(BackgroundThemeComposition Frame, int RetireAtFrame)> _retiredWallpaperFrames = [];
    private global::AwAUI.UI.UIHost? _wallpaperHost;
    private int _wallpaperCompletedFrames;
    private static readonly SemaphoreSlim WallpaperRenderSlots = new(2, 2);
    private static int _wallpaperGlassVersion;

    private readonly record struct WallpaperRenderKey(
        double Width,
        double Height,
        double Scale,
        bool Dark,
        int Revision);
    private bool? _lastSyncedFullScreen;
    private global::AwAUI.Platform.WindowState _stateBeforeFullScreen;
    private bool? _lastSyncedWindowActive;
    private Avalonia.Controls.Window? _ownerWindow;
    private readonly HashSet<string> _autoPromptedDeniedPaths = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, (ExplorerTabViewModel Tab, string Path)> _restoringFolderTabs = new();
    private readonly SemaphoreSlim _folderRestoreSlots = new(2);
    private readonly CancellationTokenSource _sessionRestoreCts = new();
    private int _shellLifetimeStopped;
    private FolderWindowSession? _pendingRestoredSiblingWindows;
    private Task _restoredFolderTabsTask = Task.CompletedTask;

    internal bool IsClosingForSession { get; private set; }
    internal bool IsHiddenForTrayResident { get; private set; }
    internal int TabScopeCountForTests => _tabScopes.Count;
    internal void UnmountForTests() => OnUnmount();

    private CancellationToken ShellLifetimeToken => _sessionRestoreCts.Token;

    private bool IsShellLifetimeActive(CancellationToken lifetimeToken = default)
        => Volatile.Read(ref _shellLifetimeStopped) == 0
           && !IsClosingForSession
           && !App.IsShuttingDown
           && !lifetimeToken.IsCancellationRequested
           && !_sessionRestoreCts.IsCancellationRequested;

    private void MarkShellLifetimeStopped()
        => Volatile.Write(ref _shellLifetimeStopped, 1);
    internal bool IsWindowActiveForSession => BrowserWindow?.IsActive ?? false;
    internal bool IsSingleSidebarOpenForSession => _showSidebar && !_sidebarRailMode;
    internal PaneLayout CurrentPaneLayout => _vm.PaneLayout;
    internal PaneLayoutMode CurrentPaneLayoutMode => _paneLayout;
    internal int ActivePaneIndexForSession => _activePaneIndex;
    internal MainWindowViewModel ViewModelForSession => _vm;
    internal Task RestoredFolderTabsTask => _restoredFolderTabsTask;
    internal FolderWindowSession? PendingRestoredSiblingWindows => _pendingRestoredSiblingWindows;
    internal bool IsSubscriptionOpenForTests => _showSubscription;
    internal PremiumFeature RequestedSubscriptionFeatureForTests => _requestedSubscriptionFeature;
    internal int SubscriptionRequestCountForTests { get; private set; }
    internal bool IsGlobalSearchOpenForTests => _showGlobalSearch;
    internal FileSystemEntry? SelectedEntryForTests => _selectedEntry;
    internal string? KeyboardFocusPathForTests => _keyboardFocusPath;

    internal Node BuildForTests() => Build();
    internal string ActivePageForTests => ActivePage;
    internal int PathEditRequestSeqForTests => _pathEditRequestSeq;
    internal AiTextSearchChromeView? MountedAiTextSearchChromeForTests => ActiveTabState.MountedAiTextSearchChrome ?? _mountedAiTextSearchChrome;
    internal bool HandleGlobalKeyDownForTests(
        string key,
        global::AwAUI.Platform.KeyModifiers modifiers,
        bool isTextInput = false,
        global::AwAUI.Platform.PhysicalKey physicalKey = default)
        => _shortcutDispatcher.HandleKeyDown(
            key,
            modifiers,
            isTextInput,
            CreateGlobalShortcutCallbacks(ActiveList, isTextInput, key, physicalKey, modifiers));

    internal void RequestSubscription(PremiumFeature feature = PremiumFeature.None)
    {
        if (IsClosingForSession || App.IsShuttingDown)
            return;
        if (feature != PremiumFeature.None && FeatureAccess.Current?.Snapshot.State == FeatureAccessState.Initializing)
            return;
        _requestedSubscriptionFeature = feature;
        _showSubscription = true;
        SubscriptionRequestCountForTests++;
        SyncAllInfoPanelStates();
        Invalidate();
    }

    internal void CloseSubscription()
    {
        if (!_showSubscription && _requestedSubscriptionFeature == PremiumFeature.None)
            return;
        _showSubscription = false;
        _requestedSubscriptionFeature = PremiumFeature.None;
        SyncAllInfoPanelStates();
        Invalidate();
    }

    private bool TryUseFeature(PremiumFeature feature)
        => App.TryUseFeatureForShell(this, feature);

    internal bool ToggleGlobalSearch()
    {
        if (_showGlobalSearch)
        {
            _showGlobalSearch = false;
            _globalSearchInitialQuery = "";
            SyncAllInfoPanelStates();
            Invalidate();
            return false;
        }
        if (!TryUseFeature(PremiumFeature.GlobalSearch))
            return false;
        _showGlobalSearch = true;
        SyncAllInfoPanelStates();
        Invalidate();
        return true;
    }

    internal FolderTabSession CaptureFolderTabs()
        => TabGroupCoordinator.CaptureTabSession(_vm, sidebarOpen: IsSingleSidebarOpenForSession);

    internal static PaneLayoutMode ToPaneLayoutMode(PaneLayout layout)
        => WorkspacePaneGrid.ToLegacyMode(layout);

    private void SyncPaneLayoutFromViewModel()
    {
        _paneLayout = ToPaneLayoutMode(_vm.PaneLayout);
        _activePaneIndex = Math.Max(0, _vm.ActivePaneSlotIndex);
    }

    private void SyncMountedActiveViews(TabPageState state)
    {
        _mountedFileListView = state.MountedFileListView;
        _mountedMillerView = state.MountedMillerView;
        _mountedGalleryView = state.MountedGalleryView;
        _mountedToolbarView = state.MountedToolbarView;
        _mountedBreadcrumbView = state.MountedBreadcrumbView;
        _mountedHeaderView = state.MountedHeaderView;
        _mountedStatusBarView = state.MountedStatusBarView;
        _mountedHomeView = state.MountedHomeView;
        _mountedAiTextSearchChrome = state.MountedAiTextSearchChrome;
    }

    private static bool IsFileContentSurfaceActive(TabPageState state, FileListViewModel fl)
        => state.Page == "Files"
           || (state.Page == "Ai" && AiTextSearchChromeView.ShouldShowResults(fl));

    internal bool ActivatePaneTab(ExplorerTabViewModel? tab)
    {
        if (tab == null) return false;
        var wasSame = ReferenceEquals(_vm.SelectedTab, tab);
        if (_vm.VisiblePanes.Contains(tab))
        {
            if (!_vm.ActivatePane(tab) && !wasSame)
                return false;
        }
        else if (_vm.Tabs.Contains(tab))
        {
            _vm.SelectedTab = tab;
        }
        else
        {
            return false;
        }

        SyncPaneLayoutFromViewModel();
        BindActiveFileList(tab.FileList);
        SyncTabPageFromFileList(tab);
        SyncMountedActiveViews(GetOrCreateTabState(tab));
        SyncPluginSurfaceActivity();
        if (!wasSame)
        {
            DismissContextMenu();
            _faceInlineRename = null;
            _pendingRenamePath = null;
        }
        Invalidate();
        return true;
    }

    internal bool ApplyPaneLayout(PaneLayout layout)
    {
        var required = MainWindowViewModel.GetPaneCount(layout);
        if (required > 1 && !TryUseFeature(PremiumFeature.SplitView))
            return false;

        var selected = _vm.SelectedTab ?? _vm.Tabs.FirstOrDefault();
        if (selected == null) return false;

        var candidates = _vm.GetSplitCandidates(required).ToList();
        var created = new List<ExplorerTabViewModel>();
        var sourcePath = selected.FileList.CurrentPath;
        var openSourceDirectory = !string.IsNullOrWhiteSpace(sourcePath)
            && !VirtualPath.IsHomePath(sourcePath)
            && !string.Equals(sourcePath, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(sourcePath, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(sourcePath, VirtualPath.Network, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(sourcePath, VirtualPath.Git, StringComparison.OrdinalIgnoreCase)
            && !VirtualPath.IsPluginPath(sourcePath)
            && !AiPathHelper.IsAiPath(sourcePath)
            && Path.IsPathFullyQualified(sourcePath)
            && Directory.Exists(sourcePath);

        try
        {
            while (candidates.Count < required)
            {
                var insertIndex = _vm.Tabs.IndexOf(candidates[^1]) + 1;
                var added = CreateAndAddTab(
                    path: openSourceDirectory ? sourcePath : VirtualPath.Home,
                    select: false,
                    openHome: !openSourceDirectory,
                    bindAndInvalidate: false,
                    insertIndex: insertIndex,
                    group: selected.Group,
                    inheritGroup: false);
                created.Add(added);
                candidates.Add(added);
            }
        }
        catch
        {
            foreach (var extra in created)
                CloseTabCore(extra);
            return false;
        }

        var enteringSplit = layout != PaneLayout.Single && _vm.PaneLayout == PaneLayout.Single;
        _vm.SetPaneLayout(layout);
        if (layout != PaneLayout.Single)
        {
            foreach (var extra in created)
                ClosePreviewPanelForSplit(extra.FileList);
            if (enteringSplit)
            {
                foreach (var paneTab in _vm.VisiblePanes)
                    ClosePreviewPanelForSplit(paneTab.FileList);
            }
        }
        SyncPaneLayoutFromViewModel();
        if (_vm.SelectedTab is { } active)
        {
            BindActiveFileList(active.FileList);
            SyncTabPageFromFileList(active);
            SyncMountedActiveViews(GetOrCreateTabState(active));
        }
        else
        {
            SyncVisiblePaneTracking();
        }
        SyncPluginSurfaceActivity();
        Invalidate();
        return _vm.PaneLayout == layout;
    }

    private static void ClosePreviewPanelForSplit(FileListViewModel fl)
    {
        if (fl.IsInfoPanelVisible)
            fl.IsInfoPanelVisible = false;
        if (fl.IsColumnInlinePreviewVisible)
            fl.ToggleColumnInlinePreview();
    }

    internal async Task RestoreFolderTabSessionAsync(FolderTabSession session)
    {
        var ordered = PrepareRestoredFolderTabs(session);
        _restoredFolderTabsTask = LoadRestoredFolderTabsAsync(ordered);
        await _restoredFolderTabsTask;
    }

    internal void FlushPendingRestoredSiblingWindows()
    {
        var siblings = _pendingRestoredSiblingWindows;
        if (siblings == null)
            return;
        _pendingRestoredSiblingWindows = null;
        App.ShowRestoredFolderWindows(siblings, this);
    }

    internal void ReactivateAfterSiblingRestore()
    {
        try { _ownerWindow?.Activate(); } catch { }
        App.RecordActiveShellWindow(this);
        ActivateWindowRoutes();
    }

    private System.Collections.Concurrent.ConcurrentQueue<Guid> PrepareRestoredFolderTabs(FolderTabSession session, bool append = false)
    {
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        if (!IsShellLifetimeActive() || session == null || session.Paths.Length == 0 || (!append && _vm.SelectedTab is not { }))
            return queue;

        if (!append && session.SidebarOpen is { } savedSidebarOpen)
        {
            _sidebarRailMode = !savedSidebarOpen;
            if (savedSidebarOpen)
                _showSidebar = true;
        }

        var initialTab = append ? null : _vm.SelectedTab;
        var tabs = new List<ExplorerTabViewModel>(session.Paths.Length);
        var restored = new Dictionary<int, ExplorerTabViewModel>(session.Paths.Length);
        ExplorerTabViewModel? selected = null;

        for (var i = 0; i < session.Paths.Length; i++)
        {
            var path = session.Paths[i];
            if (string.IsNullOrWhiteSpace(path))
                continue;

            ExplorerTabViewModel? tab;
            if (!append && tabs.Count == 0 && initialTab != null)
            {
                tab = initialTab;
                var initialState = GetOrCreateTabState(tab);
                initialState.Page = "Files";
                initialState.HasReachedVirtualPath = false;
                _ = tab.FileList.PrepareRestoredDirectoryViewAsync(path);
            }
            else
            {
                tab = CreateRestoredFolderTab(path);
            }

            if (tab == null)
                continue;

            tab.IsSplitSidebarOpen = session.SplitSidebarOpen?.GetValueOrDefault(i, false) == true;
            tab.FileList.PrepareTabViewState(
                path,
                session.ViewStates.GetValueOrDefault(i),
                session.Preferences.GetValueOrDefault(i));

            _restoringFolderTabs[tab.Id] = (tab, path);
            tabs.Add(tab);
            restored[i] = tab;
            if (i == session.SelectedIndex)
                selected = tab;
        }

        if (tabs.Count == 0)
            return queue;

        selected ??= tabs[0];
        _vm.RestoreGroups(session.Groups, restored);
        _vm.SelectedTab = selected;
        _vm.RefreshSplitAccess();
        SyncPaneLayoutFromViewModel();
        BindActiveFileList(selected.FileList);
        SyncTabPageFromFileList(selected);
        SyncMountedActiveViews(GetOrCreateTabState(selected));
        SyncPluginSurfaceActivity();
        if (append)
            Invalidate();

        var restoredIds = tabs.Select(t => t.Id).ToHashSet();
        foreach (var id in new[] { selected.Id }
                     .Concat(_vm.VisiblePanes.Select(t => t.Id).Where(restoredIds.Contains))
                     .Concat(tabs.Select(t => t.Id))
                     .Distinct())
        {
            queue.Enqueue(id);
        }

        return queue;
    }

    private ExplorerTabViewModel? CreateRestoredFolderTab(string path)
    {
        if (!IsShellLifetimeActive())
            return null;
        var scope = _services.CreateScope();
        ExplorerTabViewModel? tab = null;
        try
        {
            var nextList = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
            if (_ownerWindow != null)
                nextList.SetOwnerWindow(_ownerWindow);
            _ = nextList.PrepareRestoredDirectoryViewAsync(path);
            tab = _vm.AddTab(nextList, select: false, insertIndex: null, group: null, inheritGroup: false);
            _tabScopes[tab] = scope;
            var state = GetOrCreateTabState(tab);
            state.Page = "Files";
            state.HasReachedVirtualPath = false;
            return tab;
        }
        catch
        {
            if (tab != null)
            {
                _vm.RemoveTab(tab);
                _tabScopes.Remove(tab);
                _tabStates.Remove(tab);
                tab.Dispose();
            }
            scope.Dispose();
            return null;
        }
    }

    private readonly record struct FolderTabRestoreLoadResult(
        int LoadedCount,
        int FailedCount,
        int CanceledCount,
        bool StoppedByOwner);

    private async Task<FolderTabRestoreLoadResult> LoadRestoredFolderTabsAsync(System.Collections.Concurrent.ConcurrentQueue<Guid> ordered)
    {
        var ct = ShellLifetimeToken;
        var loadedCount = 0;
        var failedCount = 0;
        var canceledCount = 0;

        async Task LoadNextAsync()
        {
            while (IsShellLifetimeActive(ct) && ordered.TryDequeue(out var id))
            {
                if (!_restoringFolderTabs.TryGetValue(id, out var pending))
                {
                    if (IsShellLifetimeActive(ct))
                        Interlocked.Increment(ref canceledCount);
                    continue;
                }

                try
                {
                    await _folderRestoreSlots.WaitAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                try
                {
                    if (!IsShellLifetimeActive(ct))
                        break;

                    var fileList = pending.Tab.FileList;
                    var loadState = 0; // 0 = owner stopped, 1 = user navigated/closed before load, 2 = started
                    var threwNonCancel = false;
                    try
                    {
                        await Dispatcher.UIThread.InvokeAsync(new Func<Task>(async () =>
                        {
                            if (!IsShellLifetimeActive(ct))
                                return;

                            if (!_restoringFolderTabs.ContainsKey(id)
                                || !_vm.Tabs.Contains(pending.Tab)
                                || !string.Equals(fileList.CurrentPath, pending.Path, StringComparison.Ordinal)
                                || fileList.IsSearchMode)
                            {
                                loadState = 1;
                                return;
                            }

                            loadState = 2;
                            await fileList.NavigateToAsync(pending.Path);
                        }));
                    }
                    catch (OperationCanceledException)
                    {
                        if (IsShellLifetimeActive(ct))
                            Interlocked.Increment(ref canceledCount);
                        continue;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Folder tab restore failed: {ex}");
                        threwNonCancel = true;
                    }

                    if (loadState == 1)
                    {
                        Interlocked.Increment(ref canceledCount);
                        continue;
                    }
                    if (loadState == 0)
                        break;

                    var outcome = await Dispatcher.UIThread.InvokeAsync<int>(() =>
                    {
                        if (!IsShellLifetimeActive(ct))
                            return 0;

                        var stillPendingTarget = _vm.Tabs.Contains(pending.Tab)
                            && string.Equals(fileList.CurrentPath, pending.Path, StringComparison.Ordinal)
                            && !fileList.IsSearchMode;
                        if (!stillPendingTarget)
                            return 1;

                        if (threwNonCancel || !string.IsNullOrWhiteSpace(fileList.ReadErrorMessage))
                            return 2;

                        if (ReferenceEquals(_vm.SelectedTab, pending.Tab))
                        {
                            StartupProfiler.Mark("initial_dir_loaded", once: true);
                            if (IsMounted)
                            {
                                SyncColumnsFromService(fileList.ColumnLayoutService);
                                Invalidate();
                            }
                        }
                        return 3;
                    });

                    if (outcome == 1)
                        Interlocked.Increment(ref canceledCount);
                    else if (outcome == 2)
                        Interlocked.Increment(ref failedCount);
                    else if (outcome == 3)
                        Interlocked.Increment(ref loadedCount);
                }
                finally
                {
                    _restoringFolderTabs.TryRemove(id, out _);
                    _folderRestoreSlots.Release();
                }
            }
        }

        await Task.WhenAll(LoadNextAsync(), LoadNextAsync()).ConfigureAwait(false);
        return new FolderTabRestoreLoadResult(
            LoadedCount: Volatile.Read(ref loadedCount),
            FailedCount: Volatile.Read(ref failedCount),
            CanceledCount: Volatile.Read(ref canceledCount),
            StoppedByOwner: !IsShellLifetimeActive(ct));
    }

    private void StopRestoringFolderTabs()
    {
        MarkShellLifetimeStopped();
        try { _sessionRestoreCts.Cancel(); } catch { }
        foreach (var pair in _restoringFolderTabs.ToArray())
        {
            if (_restoringFolderTabs.TryRemove(pair.Key, out var pending))
                pending.Tab.FileList.StopDirectoryWork();
        }
    }

    internal void HandleWindowClosingForSession(bool cancelled, bool hiddenForTray, ISettingsService? settingsOverride = null)
    {
        if (cancelled)
        {
            if (hiddenForTray)
            {
                IsHiddenForTrayResident = true;
                CancelPendingCompressForShellHide();
                SyncAllInfoPanelStates();
                App.SaveLastWindowFolderTabs(this, settingsOverride);
            }
            return;
        }

        IsClosingForSession = true;
        MarkShellLifetimeStopped();
        StopPendingCompressPipeline(markStopped: true);
        SyncAllInfoPanelStates();
        App.SaveLastWindowFolderTabs(this, settingsOverride);
        StopRestoringFolderTabs();
    }

    internal void DisposeSessionForTests()
    {
        MarkShellLifetimeStopped();
        UnbindOwnerBatchAndTaskRequests();
        _vm.PaneLayoutUpdateCompleted -= OnCompressPaneLayoutUpdated;
        StopPendingCompressPipeline(markStopped: true);
        StopRestoringFolderTabs();
        App.UnregisterShellWindow(this);
        foreach (var scope in _tabScopes.Values.ToArray())
            scope.Dispose();
        _tabScopes.Clear();
        foreach (var state in _tabStates.Values)
            DisposeTabEntriesTracking(state);
        _tabStates.Clear();
    }

    private global::AwAUI.UI.Window? BrowserWindow => Root?.Host?.TopLevel ?? _ownerWindow?.AwWindow ?? AwHostBridge.MainWindow;

    internal void AttachOwnerWindow(Avalonia.Controls.Window owner)
    {
        _ownerWindow = owner;
        if (owner.DataContext == null)
            owner.DataContext = _vm;
        foreach (var tab in _vm.Tabs)
            tab.FileList.SetOwnerWindow(owner);
        _trackedFileList?.SetOwnerWindow(owner);
    }

    private void HandleDirectoryAccessDenied(string? deniedPath, Exception? exception, Func<Task> retryAction, string? reason = null)
    {
        var path = string.IsNullOrWhiteSpace(deniedPath) ? ActiveList.CurrentPath : deniedPath;
        if (string.IsNullOrWhiteSpace(path)) return;
        Dispatcher.UIThread.Post(() =>
        {
            _ = DirectoryPermissionCoordinator.RequestAccessAndRetryAsync(path, async () =>
            {
                _autoPromptedDeniedPaths.Remove(path);
                await retryAction();
                Dispatcher.UIThread.Post(Invalidate);
            }, reason);
        });
    }

    public MainShellView(MainWindowViewModel vm, IServiceProvider services, string? captureDir = null, bool verifyInteractions = false, string? realTestIpcDir = null, string? initialPath = null, bool initialReveal = false)
        : this(vm, services, captureDir, verifyInteractions, realTestIpcDir, initialPath, initialReveal, allowSessionRestore: null, explicitSession: null)
    {
    }

    internal MainShellView(
        MainWindowViewModel vm,
        IServiceProvider services,
        string? captureDir,
        bool verifyInteractions,
        string? realTestIpcDir,
        string? initialPath,
        bool initialReveal,
        bool? allowSessionRestore,
        FolderTabSession? explicitSession)
    {
        _vm = vm;
        _services = services;
        _shellSettings = services.GetService<ISettingsService>();
        _useVerticalTabs = _shellSettings != null && VerticalTabBarPreferences.IsEnabled(_shellSettings);
        _sidebarRailMode = !WorkspaceSidebarPreferences.IsOpen(_shellSettings);
        _captureDir = captureDir;
        _verifyInteractions = verifyInteractions;
        _realTestIpcDir = realTestIpcDir;
        _thumbnails = services.GetService<IThumbnailService>();
        _fileOps = new FileOperationsCoordinator(
            services,
            () => ActiveList,
            path =>
            {
                var found = ActiveList.Entries.FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.Ordinal));
                if (found == null && ActiveList.ViewMode == ViewMode.Column)
                {
                    for (var c = 0; c < ActiveList.MillerColumns.Count; c++)
                    {
                        var col = ActiveList.MillerColumns[c];
                        found = col.Entries.FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.Ordinal));
                        if (found != null)
                        {
                            ActiveList.SelectSingleColumnEntry(c, found);
                            break;
                        }
                    }
                }
                if (found != null)
                {
                    _selectedEntry = found;
                    _selectedEntries.Clear();
                    _selectedEntries.Add(found);
                }
            },
            path => { _pendingRenamePath = path; Dispatcher.UIThread.Post(Invalidate); },
            () => Dispatcher.UIThread.Post(Invalidate),
            dir => Dispatcher.UIThread.Post(() => _mountedFileListView?.InvalidateTreeCache(dir)));
        _shortcutDispatcher = new ShortcutDispatcher(services.GetService<IShortcutService>());

        Track(_vm);
        TrackCollection(_vm.TabStripItems);
        TrackCollection(_vm.VisiblePanes);
        _vm.PaneLayoutUpdateCompleted += OnCompressPaneLayoutUpdated;
        SyncPaneLayoutFromViewModel();
        BindActiveFileList(_vm.FileList);
        App.RegisterShellWindow(this);

        var isAutomatedMode = !string.IsNullOrEmpty(captureDir) || verifyInteractions || !string.IsNullOrEmpty(realTestIpcDir);
        var sessionPlan = App.ResolveInitialSessionForShell(
            _shellSettings,
            initialPath,
            isAutomatedMode,
            allowSessionRestoreOverride: allowSessionRestore,
            explicitSession: explicitSession,
            fallbackDirectoryProvider: () => _vm.FileList.GetRestorableDirectoryPath());

        if (sessionPlan.PrimaryTabs is { Paths.Length: > 0 } restoredTabs)
        {
            _pendingRestoredSiblingWindows = sessionPlan.SiblingWindows;
            var ordered = PrepareRestoredFolderTabs(restoredTabs);
            _restoredFolderTabsTask = LoadRestoredFolderTabsAsync(ordered);
            return;
        }

        var defaultStartPath = isAutomatedMode && !OperatingSystem.IsWindows()
            ? RuntimePaths.HomeDirectory
            : VirtualPath.Home;
        var startTarget = !string.IsNullOrWhiteSpace(initialPath)
            ? initialPath
            : (!string.IsNullOrWhiteSpace(sessionPlan.FallbackDirectoryPath) ? sessionPlan.FallbackDirectoryPath : defaultStartPath);
        var startPath = startTarget;
        string? revealFilePath = null;
        if (initialReveal && !VirtualPath.IsHomePath(startTarget))
        {
            var parent = Path.GetDirectoryName(startTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                startPath = parent;
                revealFilePath = startTarget;
            }
        }
        if (VirtualPath.IsHomePath(startPath))
            ActiveTabState.Page = "Home";
        var navTask = _vm.FileList.NavigateToAsync(startPath);
        _restoredFolderTabsTask = navTask;
        if (revealFilePath != null || StartupProfiler.IsEnabled)
        {
            _ = navTask.ContinueWith(_ =>
            {
                StartupProfiler.Mark("initial_dir_loaded", once: true);
                if (revealFilePath != null)
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        var found = ActiveList.Entries.FirstOrDefault(e => string.Equals(e.FullPath, revealFilePath, StringComparison.OrdinalIgnoreCase));
                        if (found != null)
                        {
                            SetSingleSelection(ActiveList, found);
                            Invalidate();
                        }
                    });
                }
            }, System.Threading.Tasks.TaskScheduler.Default);
        }
    }

    internal void HandleExternalLaunchTarget(string path, bool revealInParent)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (VirtualPath.IsHomePath(path))
        {
            if (ActivePage != "Home" || _vm.Tabs.Count > 1)
                CreateAndAddTab(path: VirtualPath.Home, select: true, openHome: true);
            else
                Invalidate();
            return;
        }

        var targetDir = path;
        string? selectPath = null;
        if (revealInParent || File.Exists(path))
        {
            var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            {
                targetDir = parent;
                selectPath = path;
            }
        }
        if (!Directory.Exists(targetDir)) return;

        var reuseCleanHome = _vm.Tabs.Count == 1 && ActivePage == "Home";
        FileListViewModel targetList;
        if (reuseCleanHome)
        {
            ActiveTabState.Page = "Files";
            targetList = ActiveList;
        }
        else
        {
            var tab = CreateAndAddTab(path: targetDir, select: true, openHome: false, bindAndInvalidate: true);
            targetList = tab.FileList;
        }

        var navTask = targetList.NavigateToAsync(targetDir);
        _ = navTask.ContinueWith(_ =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (selectPath != null && ReferenceEquals(ActiveList, targetList))
                {
                    var found = targetList.Entries.FirstOrDefault(e => string.Equals(e.FullPath, selectPath, StringComparison.OrdinalIgnoreCase));
                    if (found != null)
                        SetSingleSelection(targetList, found);
                }
                Invalidate();
            });
        }, System.Threading.Tasks.TaskScheduler.Default);
    }

    private void OnTrackedEntriesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        _entriesCollectionVersion++;
        _cachedVisibleEntries = null;
    }

    private int SyncEntriesCollectionTracking(TabPageState tabState, FileListViewModel fl)
    {
        var entries = fl.Entries;
        if (!ReferenceEquals(tabState.TrackedEntriesNotify, entries))
        {
            DisposeTabEntriesTracking(tabState);
            if (entries is System.Collections.Specialized.INotifyCollectionChanged notify)
            {
                var capturedState = tabState;
                var capturedFl = fl;
                System.Collections.Specialized.NotifyCollectionChangedEventHandler handler = (_, _) =>
                {
                    capturedState.EntriesCollectionVersion++;
                    capturedState.CachedVisibleEntries = null;
                    if (ReferenceEquals(capturedFl, _trackedFileList))
                    {
                        _entriesCollectionVersion = capturedState.EntriesCollectionVersion;
                        _cachedVisibleEntries = null;
                    }
                };
                tabState.TrackedEntriesNotify = notify;
                tabState.TrackedEntriesHandler = handler;
                notify.CollectionChanged += handler;
            }
            tabState.EntriesCollectionVersion++;
            tabState.CachedVisibleEntries = null;
            if (ReferenceEquals(fl, _trackedFileList))
            {
                _entriesCollectionVersion = tabState.EntriesCollectionVersion;
                _cachedVisibleEntries = null;
            }
        }
        return tabState.EntriesCollectionVersion;
    }

    private IReadOnlyList<FileSystemEntry> GetVisibleEntries(FileListViewModel fl, TabPageState? tabState = null)
    {
        var entries = fl.Entries;
        if (tabState == null)
        {
            var ownerTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, fl));
            tabState = ownerTab != null ? GetOrCreateTabState(ownerTab) : _fallbackTabState;
        }

        SyncEntriesCollectionTracking(tabState, fl);

        if (tabState.CachedVisibleEntries != null
            && ReferenceEquals(tabState.CachedFilterSource, entries)
            && tabState.CachedFilterSourceCount == entries.Count
            && tabState.CachedFilterEntriesVersion == tabState.EntriesCollectionVersion
            && string.Equals(tabState.CachedBenchmarkFilter, _benchmarkFilter, StringComparison.Ordinal))
            return tabState.CachedVisibleEntries;

        // The view model supplies the search results, including matches from subdirectories.
        IReadOnlyList<FileSystemEntry> visible = entries;
        if (!string.IsNullOrWhiteSpace(_benchmarkFilter))
            visible = visible.Where(e => e.Name.Contains(_benchmarkFilter, StringComparison.OrdinalIgnoreCase)).ToList();

        tabState.CachedFilterSource = entries;
        tabState.CachedFilterSourceCount = entries.Count;
        tabState.CachedFilterEntriesVersion = tabState.EntriesCollectionVersion;
        tabState.CachedBenchmarkFilter = _benchmarkFilter;
        tabState.CachedVisibleEntries = visible;
        if (ReferenceEquals(fl, _trackedFileList))
            _cachedVisibleEntries = visible;
        return visible;
    }

    private void SyncVisiblePaneTracking()
    {
        var active = _trackedFileList ?? _vm.FileList;
        UntrackAll();
        Track(_vm);
        TrackCollection(_vm.TabStripItems);
        TrackCollection(_vm.VisiblePanes);
        if (active != null)
        {
            Track(active);
            // Entries collection changes are tracked via SyncEntriesCollectionTracking and pushed
            // directly to FastFileListView without triggering a full MainShellView.Build().
            TrackCollection(active.Breadcrumbs);
            TrackCollection(active.PinnedFolders);
            TrackCollection(active.VisibleLocalDiskTreeItems);
            TrackCollection(active.PluginSidebarItems);
        }
        for (var i = 0; i < _vm.VisiblePanes.Count; i++)
        {
            var paneFl = _vm.VisiblePanes[i].FileList;
            if (ReferenceEquals(paneFl, active)) continue;
            Track(paneFl);
            TrackCollection(paneFl.Breadcrumbs);
            _services.GetService<IDragDropBridge>()?.Register(paneFl);
        }
        SyncPendingCompressForVisiblePanes();
    }

    private void BindActiveFileList(FileListViewModel fileList)
    {
        if (ReferenceEquals(_trackedFileList, fileList))
        {
            SyncVisiblePaneTracking();
            return;
        }
        if (_trackedFileList != null)
        {
            DismissContextMenu();
            _trackedFileList.SettingsTargetRequested -= OnSettingsTargetRequested;
            _trackedFileList.MillerColumnsChanged -= OnMillerColumnsChanged;
            _trackedFileList.MillerColumnFocusRequested -= OnMillerColumnFocusRequested;
            _trackedFileList.RenameRequested -= OnFileListRenameRequested;
            _trackedFileList.ScrollToSelectionRequested -= OnScrollToSelectionRequested;
            _trackedFileList.CaptureNavigationAnchorRequested -= OnCaptureNavigationAnchorRequested;
            _trackedFileList.CloudVisualStateChanged -= OnCloudVisualStateChanged;
            _trackedFileList.RequestRemoteConnection -= OnRequestRemoteConnection;
            _trackedFileList.PluginSurfaceLaunchRequested -= OnPluginSurfaceLaunchRequested;
        }
        if (_trackedColumnLayout != null)
        {
            _trackedColumnLayout.LayoutChanged -= OnColumnLayoutChanged;
            _trackedColumnLayout = null;
        }
        if (_trackedEntriesNotify != null)
        {
            _trackedEntriesNotify.CollectionChanged -= OnTrackedEntriesChanged;
            _trackedEntriesNotify = null;
        }
        if (_trackedSelectedEntriesNotify != null)
        {
            _trackedSelectedEntriesNotify.CollectionChanged -= OnFileListSelectedEntriesChanged;
            _trackedSelectedEntriesNotify = null;
        }
        _scrollRestoreVersion++;
        _entriesCollectionVersion++;
        _cachedVisibleEntries = null;
        _trackedFileList = fileList;
        BindOwnerBatchAndTaskRequests(fileList);
        var topWindow = _ownerWindow ?? App.DesktopLifetime.MainWindow ?? (_fallbackTopLevelWindow ??= new MacExplorer.Views.MainWindow());
        if (topWindow.DataContext == null)
            topWindow.DataContext = _vm;
        _trackedFileList.SetOwnerWindow(topWindow);
        _trackedFileList.SettingsTargetRequested += OnSettingsTargetRequested;
        _trackedFileList.MillerColumnsChanged += OnMillerColumnsChanged;
        _trackedFileList.MillerColumnFocusRequested += OnMillerColumnFocusRequested;
        _trackedFileList.RenameRequested += OnFileListRenameRequested;
        _trackedFileList.ScrollToSelectionRequested += OnScrollToSelectionRequested;
        _trackedFileList.CaptureNavigationAnchorRequested += OnCaptureNavigationAnchorRequested;
        _trackedFileList.CloudVisualStateChanged += OnCloudVisualStateChanged;
        _trackedFileList.RequestRemoteConnection += OnRequestRemoteConnection;
        _trackedFileList.PluginSurfaceLaunchRequested += OnPluginSurfaceLaunchRequested;
        _trackedColumnLayout = fileList.ColumnLayoutService;
        if (_trackedColumnLayout != null)
        {
            _trackedColumnLayout.LayoutChanged += OnColumnLayoutChanged;
            SyncColumnsFromService(_trackedColumnLayout);
        }
        if (fileList.Entries is System.Collections.Specialized.INotifyCollectionChanged entriesNotify)
        {
            _trackedEntriesNotify = entriesNotify;
            entriesNotify.CollectionChanged += OnTrackedEntriesChanged;
        }
        if (fileList.SelectedEntries is System.Collections.Specialized.INotifyCollectionChanged selectedNotify)
        {
            _trackedSelectedEntriesNotify = selectedNotify;
            selectedNotify.CollectionChanged += OnFileListSelectedEntriesChanged;
        }
        SyncSelectionFromFileList(fileList);
        _keyboardFocusPath = fileList.SelectionAnchorPath ?? _selectedEntry?.FullPath;
        SyncVisiblePaneTracking();
        _services.GetService<IDragDropBridge>()?.Register(fileList);
    }

    private MacExplorer.Views.MainWindow? _fallbackTopLevelWindow;

    private void OnCloudVisualStateChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            _mountedFileListView?.OnCloudVisualStateChanged();
            _mountedMillerView?.OnCloudVisualStateChanged();
            _mountedGalleryView?.OnCloudVisualStateChanged();
            Invalidate();
        });
    }

    // These shared VM events have no sender. Capture the owning VM in each
    // subscription and consume its immutable request before crossing the UI queue.
    private FileListViewModel? _batchAndTaskRequestOwner;
    private Action? _ownerBatchRenameRequested;
    private Action? _ownerTaskPanelRequested;
    private long _ownedBatchRenameModalId;
    internal Func<FileListViewModel, BatchRenameRequest, long>? OpenBatchRenameOverrideForTests { get; set; }
    internal Action<Action>? BatchAndTaskDispatchOverrideForTests { get; set; }
    internal bool IsOwnerTaskPanelOpenForTests => _showTaskOverlay;

    private void BindOwnerBatchAndTaskRequests(FileListViewModel owner)
    {
        if (ReferenceEquals(_batchAndTaskRequestOwner, owner)) return;
        UnbindOwnerBatchAndTaskRequests();
        _batchAndTaskRequestOwner = owner;
        _ownerBatchRenameRequested = () => OnOwnerBatchRenameRequested(owner);
        _ownerTaskPanelRequested = () => OnOwnerTaskPanelRequested(owner);
        owner.RequestBatchRename += _ownerBatchRenameRequested;
        owner.RequestShowTaskPanel += _ownerTaskPanelRequested;
    }

    private void UnbindOwnerBatchAndTaskRequests()
    {
        if (_batchAndTaskRequestOwner is { } owner)
        {
            if (_ownerBatchRenameRequested != null) owner.RequestBatchRename -= _ownerBatchRenameRequested;
            if (_ownerTaskPanelRequested != null) owner.RequestShowTaskPanel -= _ownerTaskPanelRequested;
        }
        _batchAndTaskRequestOwner = null;
        _ownerBatchRenameRequested = null;
        _ownerTaskPanelRequested = null;
    }

    private void DispatchOwnerBatchOrTaskRequest(Action action)
    {
        if (BatchAndTaskDispatchOverrideForTests is { } dispatch)
            dispatch(action);
        else
            Dispatcher.UIThread.Post(action);
    }

    private bool IsCurrentBatchOrTaskOwner(FileListViewModel owner)
        => IsShellLifetimeActive() && !owner.IsDisposed
           && ReferenceEquals(_trackedFileList, owner)
           && ReferenceEquals(_vm.FileList, owner);

    private void OnOwnerBatchRenameRequested(FileListViewModel owner)
    {
        var request = owner.TakeBatchRenameRequest();
        if (request == null) return;
        var path = owner.CurrentPath;
        DispatchOwnerBatchOrTaskRequest(() =>
        {
            if (!IsCurrentBatchOrTaskOwner(owner) || !string.Equals(owner.CurrentPath, path, StringComparison.Ordinal))
                return;
            OpenBatchRenameForOwner(owner, request);
        });
    }

    private void OnOwnerTaskPanelRequested(FileListViewModel owner)
    {
        DispatchOwnerBatchOrTaskRequest(() =>
        {
            if (!IsCurrentBatchOrTaskOwner(owner) || _showTaskOverlay
                || _services.GetService<IBackgroundTaskManager>() == null)
                return;
            CloseAllLightPopovers(except: "task");
            _showTaskOverlay = true;
            Invalidate();
        });
    }

    internal bool OpenSelectedBatchRenameForOwner(FileListViewModel owner)
    {
        if (!IsCurrentBatchOrTaskOwner(owner) || !owner.CanBatchRename)
            return false;
        // No unselected fallback: exactly the VM's ordered selection snapshot.
        return OpenBatchRenameForOwner(owner, owner.CreateBatchRenameRequest());
    }

    private bool OpenBatchRenameForOwner(FileListViewModel owner, BatchRenameRequest request)
    {
        if (!IsCurrentBatchOrTaskOwner(owner)
            || !(ActivePage == "Files" || (ActivePage == "Ai" && owner.IsAiTextSearchPage))
            || !AwBatchRenameDialog.CanBatchRename(owner, request.Entries)
            || !FeatureAccess.TryUse(PremiumFeature.BatchRename))
            return false;

        // The explicit Copilot snapshot may intentionally differ from today's selection.
        // Preserve its rules, ordering, options, exclusions and manual names.
        var snapshot = request.Snapshot();
        if (OpenBatchRenameOverrideForTests is { } open)
            return open(owner, snapshot) != 0;

        if (_ownedBatchRenameModalId != 0
            && AwModalHost.Snapshot().Any(entry => entry.Id == _ownedBatchRenameModalId))
            return false;

        _ownedBatchRenameModalId = AwBatchRenameDialog.Show(
            _services.GetService<IBatchRenameService>(),
            snapshot.Entries,
            onCompleted: () =>
            {
                if (!owner.IsDisposed && (ReferenceEquals(_vm.FileList, owner)
                    || _vm.Tabs.Any(tab => ReferenceEquals(tab.FileList, owner))))
                    RunTask(owner.RefreshAsync());
            },
            operationService: _services.GetService<BatchRenameOperationService>(),
            historyService: _services.GetService<IFileOperationHistoryService>(),
            settingsService: _services.GetService<ISettingsService>(),
            fileList: owner,
            initialRequest: snapshot);
        return _ownedBatchRenameModalId != 0;
    }

    private void OnRequestRemoteConnection()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            AwCoreDialogs.ShowRemoteConnectionDialog(
                _services.GetService<IRemoteConnectionService>(),
                initialServer: null,
                coordinator: _services.GetService<IServerConnectionCoordinator>(),
                onConnected: (server, navPath) =>
                {
                    if (!string.IsNullOrWhiteSpace(navPath))
                        NavigateTo(navPath);
                    else
                        RunTask(ActiveList.ConnectToServerAsync(server));
                });
        });
    }

    private void OnSettingsTargetRequested()
    {
        var req = _trackedFileList?.ConsumeSettingsRequest();
        if (req == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            var targetSection = !string.IsNullOrWhiteSpace(req.PageKey)
                ? req.PageKey
                : (req.AvailableVersion != null ? "about" : "general");
            OpenSettingsTab(targetSection, req.PluginSubTab, req.MarketKeyword);
        });
    }

    public void OpenPluginMarketSearch(string keyword)
    {
        if (DistributionChannel.IsAppStore) return;
        OpenSettingsTab("plugins", "discover", keyword);
    }

    private static string GroupIdOf(TabGroupViewModel group) => group.Id.ToString("D");

    private static string GroupColorHex(TabGroupViewModel group)
        => ChromiumTabStripSurface.GroupPalette[Math.Clamp(group.ColorIndex, 0, ChromiumTabStripSurface.GroupPalette.Length - 1)];

    private TabGroupViewModel? FindVmGroup(string? groupId)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return null;
        for (var i = 0; i < _vm.Groups.Count; i++)
        {
            if (string.Equals(GroupIdOf(_vm.Groups[i]), groupId, StringComparison.OrdinalIgnoreCase))
                return _vm.Groups[i];
        }
        return null;
    }

    private IReadOnlyList<TabGroupInfo> BuildVmGroupInfos()
    {
        if (_vm.Groups.Count == 0) return [];
        var result = new TabGroupInfo[_vm.Groups.Count];
        for (var i = 0; i < _vm.Groups.Count; i++)
        {
            var g = _vm.Groups[i];
            result[i] = new TabGroupInfo(GroupIdOf(g), g.Name, GroupColorHex(g), g.IsCollapsed);
        }
        return result;
    }

    private void HandleTabStripMove(TabStripMoveRequest req)
    {
        object? item = req.DraggedIsGroup
            ? FindVmGroup(req.DraggedGroupId)
            : (req.DraggedTabIndex >= 0 && req.DraggedTabIndex < _vm.Tabs.Count ? _vm.Tabs[req.DraggedTabIndex] : null);
        if (item == null) return;

        object? anchor = req.AnchorIsGroup
            ? FindVmGroup(req.AnchorGroupId)
            : (req.AnchorTabIndex >= 0 && req.AnchorTabIndex < _vm.Tabs.Count ? _vm.Tabs[req.AnchorTabIndex] : null);

        _vm.MoveStripItem(item, anchor, req.After, req.Ungroup);
        Invalidate();
    }

    private ExplorerTabViewModel? FindExistingTab(Func<ExplorerTabViewModel, TabPageState, bool> predicate, bool preferSameGroup = true)
    {
        if (preferSameGroup && _vm.SelectedTab != null)
        {
            var activeGroup = _vm.SelectedTab.Group;
            var sameGroupMatch = _vm.Tabs.FirstOrDefault(tab =>
                ReferenceEquals(tab.Group, activeGroup)
                && predicate(tab, GetOrCreateTabState(tab)));
            if (sameGroupMatch != null) return sameGroupMatch;
        }
        return _vm.Tabs.FirstOrDefault(tab => predicate(tab, GetOrCreateTabState(tab)));
    }

    private void SelectTabModel(ExplorerTabViewModel tab)
    {
        if (tab.Group is { IsCollapsed: true } collapsedGroup)
            _vm.ToggleGroup(collapsedGroup);
        _vm.SelectedTab = tab;
        SyncPaneLayoutFromViewModel();
        BindActiveFileList(tab.FileList);
        SyncTabPageFromFileList(tab);
        SyncMountedActiveViews(GetOrCreateTabState(tab));
        SyncPluginSurfaceActivity();
        Invalidate();
    }

    private void OpenSettingsTab(string? section = null, string? pluginSubTab = null, string? marketKeyword = null)
    {
        var previousLocalDirectory = AwSettingsView.NormalizeMaintenanceDirectory(ActiveList?.CurrentPath);
        var hasExplicitTarget = !string.IsNullOrWhiteSpace(section)
            || !string.IsNullOrWhiteSpace(pluginSubTab)
            || !string.IsNullOrWhiteSpace(marketKeyword);
        var normalizedSection = section?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedSection)
            && (!string.IsNullOrWhiteSpace(pluginSubTab) || !string.IsNullOrWhiteSpace(marketKeyword)))
        {
            normalizedSection = "plugins";
        }
        else if (string.Equals(normalizedSection, "Plugins", StringComparison.OrdinalIgnoreCase))
        {
            normalizedSection = "plugins";
        }

        var existing = FindExistingTab((tab, st) =>
            string.Equals(st.Page, "Settings", StringComparison.Ordinal) || tab.FileList.IsSettingsPage);
        if (existing != null)
        {
            var state = GetOrCreateTabState(existing);
            state.Page = "Settings";
            if (previousLocalDirectory != null) state.SettingsFolderSizeDirectory = previousLocalDirectory;
            if (hasExplicitTarget)
            {
                if (!string.IsNullOrWhiteSpace(normalizedSection))
                    state.SettingsSection = normalizedSection;
                state.SettingsPluginSubTab = pluginSubTab;
                state.SettingsMarketKeyword = marketKeyword;
                state.SettingsRequestSeq++;
            }
            SelectTabModel(existing);
            return;
        }

        var tab = CreateAndAddTab(path: VirtualPath.Settings, select: true, openHome: false, bindAndInvalidate: false);
        var newState = GetOrCreateTabState(tab);
        newState.Page = "Settings";
        newState.SettingsFolderSizeDirectory = previousLocalDirectory;
        newState.HasReachedVirtualPath = tab.FileList.IsSettingsPage;
        newState.SettingsSection = string.IsNullOrWhiteSpace(normalizedSection) ? null : normalizedSection;
        newState.SettingsPluginSubTab = pluginSubTab;
        newState.SettingsMarketKeyword = marketKeyword;
        newState.SettingsRequestSeq = hasExplicitTarget ? 1 : 0;
        BindActiveFileList(tab.FileList);
        Invalidate();
    }

    private void OpenDisksTab()
    {
        var activeGroup = _vm.SelectedTab?.Group;
        var existing = _vm.Tabs.FirstOrDefault(tab =>
            ReferenceEquals(tab.Group, activeGroup)
            && (string.Equals(GetOrCreateTabState(tab).Page, "Disks", StringComparison.Ordinal) || tab.FileList.IsDiskManagementPage));
        if (existing != null)
        {
            var state = GetOrCreateTabState(existing);
            state.Page = "Disks";
            SelectTabModel(existing);
            return;
        }

        var tab = CreateAndAddTab(path: VirtualPath.Disks, select: true, openHome: false, bindAndInvalidate: false);
        var newState = GetOrCreateTabState(tab);
        newState.Page = "Disks";
        newState.HasReachedVirtualPath = tab.FileList.IsDiskManagementPage;
        BindActiveFileList(tab.FileList);
        Invalidate();
    }

    private FileListViewModel ActiveList
    {
        get
        {
            var fl = _vm.FileList;
            if (!ReferenceEquals(_trackedFileList, fl))
                BindActiveFileList(fl);
            return fl;
        }
    }

    private ExplorerTabViewModel CreateAndAddTab(
        string? path = null,
        bool select = true,
        bool openHome = false,
        FolderTabViewState? preparedState = null,
        bool bindAndInvalidate = true,
        int? insertIndex = null,
        TabGroupViewModel? group = null,
        bool inheritGroup = false)
    {
        var scope = _services.CreateScope();
        ExplorerTabViewModel? tab = null;
        try
        {
            var nextList = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
            if (_ownerWindow != null)
                nextList.SetOwnerWindow(_ownerWindow);
            if (preparedState != null && !string.IsNullOrEmpty(path))
                nextList.PrepareTabViewState(path, preparedState);
            tab = _vm.AddTab(nextList, select: select, insertIndex: insertIndex, group: group, inheritGroup: inheritGroup);
            _tabScopes[tab] = scope;
            var state = GetOrCreateTabState(tab);

            var isSettings = string.Equals(path, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase);
            var isDisks = string.Equals(path, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase);
            var isNetwork = string.Equals(path, VirtualPath.Network, StringComparison.OrdinalIgnoreCase);
            var isGit = string.Equals(path, VirtualPath.Git, StringComparison.OrdinalIgnoreCase);
            string? parsedPluginId = null;
            string? parsedSurfaceId = null;
            var isPlugin = !string.IsNullOrEmpty(path) && VirtualPath.TryParsePluginPath(path, out parsedPluginId, out parsedSurfaceId);
            var isHome = openHome || string.IsNullOrEmpty(path) || VirtualPath.IsHomePath(path);

            if (isSettings) state.Page = "Settings";
            else if (isDisks) state.Page = "Disks";
            else if (isNetwork) state.Page = "Network";
            else if (isGit) state.Page = "Git";
            else if (isPlugin)
            {
                state.Page = "PluginSurface";
                state.PluginId = parsedPluginId;
                state.SurfaceId = parsedSurfaceId;
            }
            else if (isHome) state.Page = "Home";
            else state.Page = "Files";

            if (select && bindAndInvalidate)
            {
                BindActiveFileList(nextList);
                if (state.Page == "Files")
                    _selectedEntry = null;
                SyncPluginSurfaceActivity();
            }

            if (openHome)
            {
                RunTask(nextList.NavigateToAsync(VirtualPath.Home));
            }
            else if (!string.IsNullOrEmpty(path))
            {
                if (!(isNetwork && !FeatureAccess.CanUse(PremiumFeature.Network)))
                    RunTask(nextList.NavigateToAsync(path));
                state.HasReachedVirtualPath =
                    (isSettings && nextList.IsSettingsPage)
                    || (isDisks && nextList.IsDiskManagementPage)
                    || (isNetwork && nextList.IsNetworkPage)
                    || (isGit && nextList.IsGitWorkspacePage)
                    || (isPlugin && nextList.IsPluginPage);
            }
            else if (select && bindAndInvalidate)
            {
                RunTask(nextList.NavigateToAsync(VirtualPath.Home));
            }

            if (select && bindAndInvalidate)
                Invalidate();
            return tab;
        }
        catch
        {
            if (tab != null)
            {
                _vm.RemoveTab(tab);
                _tabScopes.Remove(tab);
                _tabStates.Remove(tab);
                tab.Dispose();
            }
            scope.Dispose();
            throw;
        }
    }

    private bool _awaitingEditorClose;
    private ShortcutHintController? _shortcutHints;

    private void OnWindowClosing(WindowClosingEventArgs args)
    {
        if (!CanCloseEditorOverlayImmediately)
        {
            if (args.Cancel) return;
            args.Cancel = true;
            if (_awaitingEditorClose) return;
            _awaitingEditorClose = true;
            RunTask(CloseAfterEditorAsync());
            return;
        }

        HandleWindowClosingForSession(
            cancelled: args.Cancel,
            hiddenForTray: args.Cancel && BrowserWindow?.IsVisible == false);
    }

    private async Task CloseAfterEditorAsync()
    {
        var accepted = false;
        try { accepted = await TryCloseEditorOverlayAsync().ConfigureAwait(false); }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                _awaitingEditorClose = false;
                if (accepted && IsMounted && CanCloseEditorOverlayImmediately)
                    BrowserWindow?.Close();
                else if (!accepted)
                    App.IsExplicitExitRequested = false;
            });
        }
    }

    private void RequestCloseTabs(ExplorerTabViewModel[] targets)
    {
        if (HasEditorOverlay) return;
        foreach (var tab in targets) CloseTabCore(tab);
        Invalidate();
    }

    private void CloseTabCore(ExplorerTabViewModel tab)
    {
        if (_vm.Tabs.Count <= 1 || !_vm.Tabs.Contains(tab)) return;
        _restoringFolderTabs.TryRemove(tab.Id, out _);
        tab.FileList.StopDirectoryWork();
        if (_vm.RemoveTab(tab) != true) return;
        if (_activeContextMenuSession is { } closingMenuSession
            && ReferenceEquals(closingMenuSession.OwnerFileList, tab.FileList))
        {
            DismissContextMenu();
        }
        CancelPendingCompressForOwner(tab.FileList);
        _services.GetService<IDragDropBridge>()?.Unregister(tab.FileList);
        if (_tabStates.Remove(tab, out var removedState))
        {
            DisposeTabEntriesTracking(removedState);
            DisposeTabPluginSurface(removedState);
        }
        SyncPaneLayoutFromViewModel();
        if (_vm.SelectedTab is { } selected)
        {
            BindActiveFileList(selected.FileList);
            SyncTabPageFromFileList(selected);
            SyncMountedActiveViews(GetOrCreateTabState(selected));
        }
        SyncPluginSurfaceActivity();
        tab.Dispose();
        tab.FileList.Dispose();
        if (_tabScopes.Remove(tab, out var scope))
            scope.Dispose();
        MemoryPressureRelief.Current.NotifyTabClosed();
    }

    private void SyncTabPageFromFileList(ExplorerTabViewModel tab)
    {
        var state = GetOrCreateTabState(tab);
        var fl = tab.FileList;
        if (fl.IsSettingsPage)
        {
            state.Page = "Settings";
            state.HasReachedVirtualPath = true;
            return;
        }
        if (fl.IsDiskManagementPage)
        {
            state.Page = "Disks";
            state.HasReachedVirtualPath = true;
            return;
        }
        if (fl.IsNetworkPage)
        {
            state.Page = "Network";
            state.HasReachedVirtualPath = true;
            return;
        }
        if (fl.IsGitWorkspacePage)
        {
            state.Page = "Git";
            state.HasReachedVirtualPath = true;
            return;
        }
        if (fl.IsPluginPage && VirtualPath.TryParsePluginPath(fl.CurrentPath, out var pid, out var sid))
        {
            state.Page = "PluginSurface";
            state.PluginId = pid;
            state.SurfaceId = sid;
            state.HasReachedVirtualPath = true;
            return;
        }
        if (fl.IsAiTextSearchPage)
        {
            state.Page = "Ai";
            state.AiInitialMode = "text";
            state.HasReachedVirtualPath = true;
            return;
        }
        if (fl.IsAiView && !fl.IsHomePage)
        {
            if (state.Page == "Ai" && !state.HasReachedVirtualPath)
                return;
            state.Page = "Files";
            state.HasReachedVirtualPath = false;
            var mode = AiPathHelper.IsAiPath(fl.CurrentPath)
                ? AiPathHelper.Parse(fl.CurrentPath).Mode
                : fl.AiViewMode;
            state.AiInitialMode = AiSearchView.FromAiViewMode(mode);
            return;
        }
        if (state.Page is "Settings" or "Disks" or "Network" or "Git" or "PluginSurface" or "Ai")
        {
            var switchedAwayFromNetwork = state.Page == "Network"
                && !string.IsNullOrEmpty(fl.CurrentPath)
                && !fl.IsNetworkPage;
            if ((state.HasReachedVirtualPath || switchedAwayFromNetwork)
                && (fl.IsHomePage || !string.IsNullOrEmpty(fl.CurrentPath)))
            {
                var wasPluginSurface = state.Page == "PluginSurface";
                state.Page = fl.IsHomePage ? "Home" : "Files";
                state.HasReachedVirtualPath = false;
                if (wasPluginSurface)
                    DisposeTabPluginSurface(state);
            }
            return;
        }
        if (fl.IsHomePage && state.Page == "Files")
            state.Page = "Home";
        else if (!fl.IsHomePage && state.Page == "Home" && !string.IsNullOrEmpty(fl.CurrentPath))
            state.Page = "Files";
    }

    protected override void OnSourcePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (ReferenceEquals(sender, _vm)
            && e.PropertyName is nameof(MainWindowViewModel.PaneLayout)
                or nameof(MainWindowViewModel.ActivePaneSlotIndex)
                or nameof(MainWindowViewModel.SelectedTab)
                or nameof(MainWindowViewModel.VisiblePanes))
        {
            SyncPaneLayoutFromViewModel();
            if (_vm.SelectedTab is { } sel)
            {
                if (!ReferenceEquals(_trackedFileList, sel.FileList))
                {
                    if (_trackedFileList != null)
                    {
                        var prevTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, _trackedFileList));
                        if (prevTab != null)
                        {
                            var prevState = GetOrCreateTabState(prevTab);
                            prevState.FileListSnapshot = _mountedFileListView is { IsMounted: true } prevFlView
                                ? prevFlView.CaptureTabSnapshot()
                                : null;
                        }
                    }
                    _faceInlineRename = null;
                    _pendingRenamePath = null;
                    BindActiveFileList(sel.FileList);
                    SyncTabPageFromFileList(sel);
                    var nextState = GetOrCreateTabState(sel);
                    nextState.TabSwitchToken = ++_tabSwitchSeq;
                    SyncMountedActiveViews(nextState);
                }
                else
                {
                    SyncVisiblePaneTracking();
                    SyncTabPageFromFileList(sel);
                    SyncMountedActiveViews(GetOrCreateTabState(sel));
                }
            }
            else
            {
                SyncVisiblePaneTracking();
            }
        }
        if (sender is FileListViewModel changedFl)
        {
            var ownerTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, changedFl));
            if (ownerTab != null
                && e.PropertyName is nameof(FileListViewModel.IsHomePage)
                    or nameof(FileListViewModel.CurrentPath)
                    or nameof(FileListViewModel.IsAiView)
                    or nameof(FileListViewModel.AiViewMode)
                    or nameof(FileListViewModel.IsAiTextSearchPage))
            {
                SyncTabPageFromFileList(ownerTab);
            }
            if (ownerTab != null && e.PropertyName == nameof(FileListViewModel.Entries))
            {
                var ownerState = GetOrCreateTabState(ownerTab);
                SyncEntriesCollectionTracking(ownerState, changedFl);
            }
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName == nameof(FileListViewModel.CurrentPath))
            {
                OnCompressOwnerPathChanged(changedFl);
                if (_activeContextMenuSession is { } pathMenuSession
                    && ReferenceEquals(pathMenuSession.OwnerFileList, changedFl)
                    && !string.Equals(pathMenuSession.OwnerPath, changedFl.CurrentPath, StringComparison.Ordinal))
                {
                    DismissContextMenu();
                }
                if (_faceInlineRename is { } attempt && ReferenceEquals(attempt.Owner, changedFl)
                    && !string.Equals(attempt.Path, changedFl.CurrentPath, StringComparison.Ordinal))
                {
                    _faceInlineRename = null;
                    _pendingRenamePath = null;
                }
            }
            if (e.PropertyName == nameof(FileListViewModel.ActiveOperationDirectory)
                && _activeContextMenuSession is { Kind: ContextMenuTargetKind.Entry } opDirMenuSession
                && ReferenceEquals(opDirMenuSession.OwnerFileList, changedFl)
                && !string.Equals(opDirMenuSession.OwnerOperationDirectory, changedFl.ActiveOperationDirectory, StringComparison.Ordinal))
            {
                DismissContextMenu();
            }
            if (string.IsNullOrEmpty(e.PropertyName)
                || e.PropertyName is nameof(FileListViewModel.IsCompressDialogVisible)
                    or nameof(FileListViewModel.PendingCompressOptions))
            {
                OnPendingCompressPropertyChanged(changedFl);
            }
        }
        if (ReferenceEquals(sender, _trackedFileList) && _trackedFileList is { } tracked)
        {
            if (e.PropertyName == nameof(FileListViewModel.Entries))
            {
                var scrollMode = tracked.ScrollBehaviorAfterLoad;
                var preservedOffset = _mountedFileListView?.ScrollOffsetY ?? 0f;
                var trackedTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, tracked));
                var trackedState = trackedTab != null ? GetOrCreateTabState(trackedTab) : _fallbackTabState;
                if (!ReferenceEquals(_trackedEntriesNotify, tracked.Entries))
                {
                    if (_trackedEntriesNotify != null)
                        _trackedEntriesNotify.CollectionChanged -= OnTrackedEntriesChanged;
                    _trackedEntriesNotify = tracked.Entries as System.Collections.Specialized.INotifyCollectionChanged;
                    if (_trackedEntriesNotify != null)
                        _trackedEntriesNotify.CollectionChanged += OnTrackedEntriesChanged;
                }
                var expectedDir = tracked.CurrentPath;
                var expectedVersion = SyncEntriesCollectionTracking(trackedState, tracked);
                _entriesCollectionVersion = expectedVersion;
                _cachedVisibleEntries = null;
                _suppressScrollResetForNextDirChange = scrollMode != FileListViewModel.ScrollMode.ResetToTop;
                ApplyScrollBehaviorAfterLoad(tracked, scrollMode, preservedOffset, expectedDir, expectedVersion);

                // Direct data push (legacy ExplorerWorkspaceView / FileListView.FastList parity):
                // skip full MainShellView.Build() when the active Files slot is already mounted.
                if (trackedState.Page == "Files"
                    && tracked.ViewMode is ViewMode.List or ViewMode.Grid or ViewMode.Tree
                    && _mountedFileListView is { IsMounted: true } mountedList
                    && !_isSwitchingTabsForDirectPush(trackedTab))
                {
                    var visible = GetVisibleEntries(tracked, trackedState);
                    var selSet = SyncSelectedPathsSet(trackedState, GetEffectiveSelectionFor(tracked, isActive: true));
                    var primary = _selectedEntry ?? tracked.SelectedEntries.LastOrDefault();
                    mountedList.ApplyDataSnapshot(
                        tracked.CurrentPath,
                        visible,
                        expectedVersion,
                        primary?.FullPath,
                        selSet,
                        tracked.SelectionAnchorPath,
                        _keyboardFocusPath,
                        _suppressScrollResetForNextDirChange,
                        trackedState.PendingScrollRestore);
                    if (trackedState.MountedStatusBarView is { IsMounted: true } sb)
                        sb.Refresh();
                    return;
                }
            }
            if (e.PropertyName is nameof(FileListViewModel.ReadErrorMessage) or nameof(FileListViewModel.StatusText))
            {
                var errorText = tracked.ReadErrorMessage;
                if (!string.IsNullOrWhiteSpace(errorText)
                    && !string.IsNullOrWhiteSpace(tracked.CurrentPath)
                    && DirectoryPermissionCoordinator.IsAccessDenied(null, errorText)
                    && _autoPromptedDeniedPaths.Add(tracked.CurrentPath))
                {
                    var targetPath = DirectoryPermissionCoordinator.ExtractDeniedPath(null, errorText) ?? tracked.CurrentPath;
                    HandleDirectoryAccessDenied(targetPath, null, () => tracked.RefreshAsync());
                }
                else if (e.PropertyName == nameof(FileListViewModel.StatusText)
                         && string.IsNullOrWhiteSpace(errorText)
                         && _mountedFileListView is { IsMounted: true }
                         && ActiveTabState.MountedStatusBarView is { IsMounted: true } statusBar)
                {
                    statusBar.Refresh();
                    return;
                }
            }
        }
        base.OnSourcePropertyChanged(sender, e);
    }

    private void ToggleWindowFullScreen(global::AwAUI.UI.Window window)
    {
        if (window.WindowState == global::AwAUI.Platform.WindowState.FullScreen)
            window.WindowState = _stateBeforeFullScreen;
        else
        {
            _stateBeforeFullScreen = window.WindowState == global::AwAUI.Platform.WindowState.Maximized
                ? global::AwAUI.Platform.WindowState.Maximized : global::AwAUI.Platform.WindowState.Normal;
            window.WindowState = global::AwAUI.Platform.WindowState.FullScreen;
        }
    }

    private void OnRootPreviewKeyDown(KeyEvent ke)
    {
        if (!string.IsNullOrEmpty(_realTestIpcDir))
            _lastKeyInfo = $"key='{ke.Key}' phys={ke.PhysicalKey} mod={ke.Modifiers} target={ke.Target?.Tag ?? "null"} focused={Root?.FocusManager.FocusedElement?.Tag ?? "null"} dp={ke.DefaultPrevented} sp={ke.IsPropagationStopped}";
        if (ke.DefaultPrevented || ke.IsPropagationStopped) return;
        if (_showSuperPreview || _showGlobalSearch || _showSubscription || AwModalHost.HasOpenModal)
            _shortcutHints?.Reset();
        else
            _shortcutHints?.HandleKeyDown(ke);
        if (AwModalHost.TryHandlePreviewKeyDown(ke)) return;
        if (TryHandleNativeContextMenuKey(ke)) return;
        var shortcutKey = string.IsNullOrEmpty(ke.Key) ? ke.PhysicalKey.ToString() : ke.Key;
        if (!ke.IsComposing && _shortcutDispatcher.CaptureRecording(shortcutKey, ke.Modifiers, Root?.Host?.TopLevel))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            return;
        }
        if (TryHandleNativeContextMenuScopedKey(ke, shortcutKey)) return;
        if (!_showSubscription && !IsNativeContextMenuOpen && !ke.IsComposing && Root?.Host?.TopLevel is { } window
            && _shortcutDispatcher.MatchesFullScreen(shortcutKey, ke.Modifiers, ShortcutDispatcher.IsTextInputElement(ke.Target)))
        {
            ToggleWindowFullScreen(window);
            ke.PreventDefault();
            ke.StopPropagation();
            return;
        }
        if (!HasEditorOverlay && ActiveTabState is { Page: "Git", GitView: { } git }
            && !_showSuperPreview && !_showGlobalSearch && !_showSubscription && _contextMenu == null
            && !IsNativeContextMenuOpen
            && git.HandleWindowKeyDown(ke)) return;
        if (HandleEditorOverlayKeyDown(ke)) return;
        if (_contextMenu != null
            && ke.Modifiers == global::AwAUI.Platform.KeyModifiers.None
            && (string.Equals(shortcutKey, "Escape", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shortcutKey, "Esc", StringComparison.OrdinalIgnoreCase)))
            return;
        // Let focused text inputs (e.g. BreadcrumbBarView, Search, Inline Rename) handle their own keys
        // when no higher modal/overlay layer is open.
        if (ShortcutDispatcher.IsTextInputElement(ke.Target))
        {
            if (string.Equals(ke.Key, "Escape", StringComparison.OrdinalIgnoreCase))
            {
                if (DismissContextMenu()) { ke.PreventDefault(); ke.StopPropagation(); return; }
                if (_showSubscription) { CloseSubscription(); ke.PreventDefault(); ke.StopPropagation(); return; }
                if (_showSuperPreview) { _showSuperPreview = false; ke.PreventDefault(); ke.StopPropagation(); Invalidate(); return; }
                if (_showGlobalSearch) { _showGlobalSearch = false; ke.PreventDefault(); ke.StopPropagation(); Invalidate(); return; }
            }
            return;
        }
        HandleGlobalKeyDown(ke, ActiveList);
    }

    private void OnRootPreviewPointerDown(PointerEvent e)
    {
        _shortcutHints?.HandlePointerDown();
        HandleRootPreviewPointerDown(e);
    }

    internal bool HandleRootPreviewPointerDown(PointerEvent e)
    {
        if (e.DefaultPrevented || e.IsPropagationStopped) return false;
        var isBack = e.Button == global::AwAUI.Platform.PointerButtons.X1
            || (e.Button == global::AwAUI.Platform.PointerButtons.None
                && e.Buttons.HasFlag(global::AwAUI.Platform.PointerButtons.X1));
        var isForward = !isBack && (e.Button == global::AwAUI.Platform.PointerButtons.X2
            || (e.Button == global::AwAUI.Platform.PointerButtons.None
                && e.Buttons.HasFlag(global::AwAUI.Platform.PointerButtons.X2)));
        if (!isBack && !isForward) return false;

        if ((IsMounted && AwModalHost.HasOpenModal)
            || _showSubscription
            || _showSuperPreview
            || _showGlobalSearch
            || HasEditorOverlay || ActivePage is "Settings" or "Disks")
        {
            return false;
        }

        e.PreventDefault();
        e.StopPropagation();
        DismissContextMenu();
        CloseAllLightPopovers();
        if (_mountedFileListView?.IsRenaming == true) _mountedFileListView.CancelInlineRename();
        if (_mountedMillerView?.IsRenaming == true) _mountedMillerView.CancelInlineRename();
        foreach (var st in _tabStates.Values)
        {
            if (st.MountedFileListView?.IsRenaming == true) st.MountedFileListView.CancelInlineRename();
            if (st.MountedMillerView?.IsRenaming == true) st.MountedMillerView.CancelInlineRename();
        }
        _faceInlineRename = null;
        _pendingRenamePath = null;

        if (_showFileDelivery && _deliveryView != null
            && _deliveryView.TryHandleSideButtonAtWindowPoint(e.Position, isBack))
        {
            return true;
        }

        var fl = ActiveList;
        if (isBack)
        {
            if (fl.CanGoBack) RunTask(fl.NavigateBackAsync());
        }
        else if (fl.CanGoForward)
        {
            RunTask(fl.NavigateForwardAsync());
        }
        return true;
    }

    private long _lastPreviewToggleMs;

    private void SetSuperPreviewOpen(bool open)
    {
        var now = Environment.TickCount64;
        if (open == _showSuperPreview) return;
        if (now - _lastPreviewToggleMs < 90) return;
        _lastPreviewToggleMs = now;
        _showSuperPreview = open;
        Invalidate();
    }

    private void ToggleSuperPreview()
    {
        if (_selectedEntry == null) return;
        if (!_showSuperPreview && TryInterceptCloudPreview(_selectedEntry))
            return;
        var now = Environment.TickCount64;
        if (now - _lastPreviewToggleMs < 90) return;
        _lastPreviewToggleMs = now;
        _showSuperPreview = !_showSuperPreview;
        Invalidate();
    }

    private bool TryInterceptCloudPreview(FileSystemEntry entry)
    {
        var cloud = ActiveList.CloudDrive;
        if (!cloud.IsSupported || entry.IsDirectory) return false;
        if (!entry.IsCloudOnly && !entry.IsCloudDownloading && !cloud.IsCloudOnly(entry.FullPath))
            return false;

        if (entry.IsCloudDownloading || cloud.IsDownloading(entry.FullPath))
            return true;

        var targetPath = entry.FullPath;
        _ = cloud.EnsureDownloadedAsync(targetPath, onReady: () =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted) return;
                _selectedEntry = entry;
                SetSuperPreviewOpen(true);
            });
            return Task.CompletedTask;
        });
        return true;
    }

    private async Task<bool> ExecuteDroppedFilesAsync(IReadOnlyList<string> sources, string targetDir, bool forceCopy)
    {
        if (sources.Count == 0 || string.IsNullOrWhiteSpace(targetDir)) return false;
        if (!Dispatcher.UIThread.CheckAccess())
            return await Dispatcher.UIThread.InvokeAsync<bool>(() => ExecuteDroppedFilesAsync(sources, targetDir, forceCopy));

        var list = ActiveList;
        if (list.IsBrowseOnly || list.IsHomePage || list.IsRemoteLocationDisconnected) return false;
        var clean = sources.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToArray();
        if (clean.Length == 0) return false;

        try
        {
            if (ArchivePathHelper.IsArchivePath(targetDir))
            {
                var folder = new FileSystemEntry { FullPath = targetDir, Name = targetDir, IsDirectory = true };
                if (!clean.All(Path.IsPathFullyQualified) || !list.TryGetZipDestination(folder, out var zip, out var directory))
                    return false;
                return await list.AddFilesToZipAsync(zip, directory, clean);
            }
            if (TagPathHelper.TryParse(targetDir, out var tag))
            {
                if (!clean.All(FileTagService.IsSupportedPath)) return false;
                await list.SetFileTagAsync(clean, tag, true);
                return true;
            }
            if (list.IsDirectoryLoading || (!VirtualPath.IsRemotePath(targetDir) && !Directory.Exists(targetDir)))
                return false;

            var effect = FileDropPolicy.GetEffect(clean, targetDir,
                modifiers: forceCopy ? global::AwAUI.Platform.KeyModifiers.Alt : global::AwAUI.Platform.KeyModifiers.None,
                forceCopyCrossVolume: clean.Any(s => !FileDropPolicy.AreSameVolume(s, targetDir)));
            if (effect == global::AwAUI.Platform.DragDropEffects.None) return false;
            if (effect == global::AwAUI.Platform.DragDropEffects.Copy)
            {
                var drag = _services.GetRequiredService<IDragDropService>();
                return await drag.DropFilesAsync(clean, targetDir, forceCopy: true, forceMove: false);
            }

            // The active pane owns the operation queue, cloud checks, conflict handling and undo history.
            var files = _services.GetRequiredService<IFileService>();
            var paths = clean.Where(path => !FileDropPolicy.IsSameDestination(path, targetDir));
            var entries = (await Task.WhenAll(paths.Select(files.GetEntryAsync))).OfType<FileSystemEntry>().ToArray();
            if (entries.Length == 0) return false;
            var destination = await files.GetEntryAsync(targetDir);
            if (destination is not { IsDirectory: true, IsWritable: true } || !ReferenceEquals(list, _vm.FileList))
                return false;
            var previous = list.FileOps.LastOperationResult;
            await list.MoveEntriesAsync(entries, destination);
            var result = list.FileOps.LastOperationResult;
            return result is { CompletedPaths.Count: > 0 } && !ReferenceEquals(result, previous);
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception ex)
        {
            if (DirectoryPermissionCoordinator.IsAccessDenied(ex))
            {
                var deniedPath = DirectoryPermissionCoordinator.ExtractDeniedPath(ex, ex.Message) ?? targetDir;
                var friendly = DirectoryPermissionCoordinator.FormatAccessError(ex, deniedPath);
                Dispatcher.UIThread.Post(() =>
                {
                    ToastManager.Show(friendly, "error");
                    _ = DirectoryPermissionCoordinator.RequestAccessAndRetryAsync(
                        deniedPath,
                        () => ExecuteDroppedFilesAsync(clean, targetDir, forceCopy),
                        "拖放文件需要目标文件夹访问权限。");
                });
                return false;
            }
            Dispatcher.UIThread.Post(() => ToastManager.Show($"拖放失败：{DirectoryPermissionCoordinator.SanitizeStatusText(ex.Message, targetDir)}", "error"));
            return false;
        }
    }

    private bool _isSwitchingTabsForDirectPush(ExplorerTabViewModel? tab)
        => tab != null && !ReferenceEquals(tab, _vm.SelectedTab);

    private static HashSet<string> SyncSelectedPathsSet(TabPageState tabState, IReadOnlyList<FileSystemEntry> selection)
    {
        var current = tabState.SelectedPathsCache;
        var same = current.Count == selection.Count;
        if (same)
        {
            for (var i = 0; i < selection.Count; i++)
            {
                if (!current.Contains(selection[i].FullPath))
                {
                    same = false;
                    break;
                }
            }
        }
        if (same) return current;

        // Copy-on-write snapshot so PropsEqual ReferenceEquals fast-path stays accurate.
        var next = new HashSet<string>(selection.Count, StringComparer.Ordinal);
        for (var i = 0; i < selection.Count; i++)
            next.Add(selection[i].FullPath);
        tabState.SelectedPathsCache = next;
        return next;
    }

    private HashSet<string> BuildCutPathsSet(FileListViewModel fl, TabPageState? tabState = null)
    {
        var hasClipboardCut = _fileOps.IsCutOperation && _fileOps.ClipboardPaths.Count > 0;
        var hasEntryCut = fl.CutPaths != null && fl.CutPaths.Count > 0;
        if (!hasClipboardCut && !hasEntryCut)
        {
            if (tabState == null)
                return new HashSet<string>(StringComparer.Ordinal);
            if (tabState.CutPathsCache.Count == 0)
                return tabState.CutPathsCache;
            tabState.CutPathsCache = new HashSet<string>(StringComparer.Ordinal);
            return tabState.CutPathsCache;
        }

        var next = new HashSet<string>(StringComparer.Ordinal);
        if (hasClipboardCut)
        {
            for (var i = 0; i < _fileOps.ClipboardPaths.Count; i++)
                next.Add(_fileOps.ClipboardPaths[i]);
        }
        if (hasEntryCut)
        {
            foreach (var p in fl.CutPaths!)
                if (!string.IsNullOrEmpty(p)) next.Add(p);
        }

        if (tabState == null) return next;
        var current = tabState.CutPathsCache;
        if (current.Count == next.Count && current.SetEquals(next))
            return current;
        tabState.CutPathsCache = next;
        return next;
    }

    private void OpenPathOrArchive(string path, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (isDirectory || Directory.Exists(path))
        {
            NavigateTo(path);
            return;
        }
        if (ArchiveFormats.IsArchive(path))
        {
            NavigateTo(ArchivePathHelper.Build(path, string.Empty));
            return;
        }
        RunTask(_services.GetService<IApplicationLauncherService>()?.OpenFileAsync(path));
    }

    private void OnWindowActiveChanged(global::AwAUI.UI.Window window, bool active)
    {
        _shortcutHints?.SetWindowActive(active);
        if (active)
        {
            IsHiddenForTrayResident = false;
            App.RecordActiveShellWindow(this);
            ActivateWindowRoutes();
        }
        SyncAllInfoPanelStates();
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        ResumePendingCompressPipelineAndSync();
        App.RegisterShellWindow(this);
        if (_shellSettings != null) _shellSettings.SettingChanged += OnShellSettingChanged;
        AttachFeatureAccessChanged();
        _updateMonitor = _services.GetService<AppUpdateMonitor>();
        if (_updateMonitor != null)
        {
            _updateMonitor.AvailableUpdateChanged += OnAvailableUpdateChanged;
            _updateMonitor.NewUpdateDiscovered += OnNewUpdateDiscovered;
            _availableUpdateVersion = _updateMonitor.AvailableUpdate?.Version;
        }
        if (Root != null)
        {
            _attachedRoot = Root;
            if (_services.GetService<IShortcutService>() is { } shortcuts)
            {
                _shortcutHints = new ShortcutHintController(shortcuts, Invalidate)
                {
                    ActiveScopeProvider = () => ShortcutHintController.ResolvePageScope(
                        HasEditorOverlay ? "Editor" : ActivePage, _showFileDelivery,
                        AwModalHost.HasOpenModal, ShortcutDispatcher.IsTextInputElement(Root?.FocusManager.FocusedElement)),
                    ViewportSizeProvider = () => (Root?.ViewportSize.Width ?? 0, Root?.ViewportSize.Height ?? 0)
                };
            }
            _attachedRoot.Input.PreviewKeyDown += OnRootPreviewKeyDown;
            if (_attachedRoot.Host?.TopLevel is { } window)
            {
                window.ClosingRequested += OnWindowClosing;
                window.IsActiveChanged += OnWindowActiveChanged;
            }
            _attachedRoot.Input.PreviewPointerDown += OnRootPreviewPointerDown;
        }
        ActivateWindowRoutes();

        var bgService = _services.GetService<BackgroundThemeService>();
        if (bgService != null)
        {
            bgService.RegisterConsumer(this);
            TryHydrateStartupWallpaper(bgService);
            _bgChangedHandler = () => Dispatcher.UIThread.Post(() =>
            {
                _wallpaperOptionsRevision++;
                var active = bgService.IsActive;
                if (active)
                {
                    // Switch to transparent/frosted CSS only after _wallpaperFrame is ready,
                    // preventing a premature flash over the unpainted window background.
                    if (_wallpaperFrame != null && !ThemeStylesheet.IsThemedBackdrop)
                        ThemeStylesheet.Apply(ThemeStylesheet.IsDark, themedBackdrop: true);
                    ScheduleWallpaperRenderFromRoot();
                }
                else
                {
                    if (ThemeStylesheet.IsThemedBackdrop)
                        ThemeStylesheet.Apply(ThemeStylesheet.IsDark, themedBackdrop: false);
                    ClearWallpaperFrame();
                }
                Invalidate();
            });
            bgService.Changed += _bgChangedHandler;
            _ = bgService.InitializeForDisplayAsync();
            if (bgService.IsActive && _wallpaperFrame != null && !ThemeStylesheet.IsThemedBackdrop)
                ThemeStylesheet.Apply(ThemeStylesheet.IsDark, themedBackdrop: true);
            if (bgService.IsActive)
                ScheduleWallpaperRenderFromRoot();
        }

        _folderStyleChangedHandler = () => Dispatcher.UIThread.Post(Invalidate);
        SvgIconCache.FolderStyleChanged += _folderStyleChangedHandler;

        _trackedPluginManager = _services.GetService<PluginManager>();
        if (_trackedPluginManager != null)
        {
            _pluginsChangedHandler = () => Dispatcher.UIThread.Post(DisposePluginSurfacesExceptEnabled);
            _trackedPluginManager.Changed += _pluginsChangedHandler;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted && !App.IsShuttingDown)
                FlushPendingRestoredSiblingWindows();
#if !WINDOWS
            if (Root?.Host?.Window is global::AwAUI.MacOS.MacWindow mac)
            {
                MacWindowChromeBridge.PrepareWindow(mac);
                MacWindowChromeBridge.UpdateShadow(mac, 14, true);
                Invalidate();
            }
#endif
        });

        Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted && !App.IsShuttingDown && ActivePage != "Home")
                HomeDashboardView.Prewarm(_services, _vm.FileList);
        }, DispatcherPriority.Background);

        if (_verifyInteractions && !_captureTriggered)
        {
            _captureTriggered = true;
            var task = RunInteractionVerifyAsync();
            GC.KeepAlive(task);
        }
        else if (!string.IsNullOrEmpty(_captureDir) && !_captureTriggered)
        {
            _captureTriggered = true;
            var task = RunSmokeCaptureAsync(_captureDir);
            GC.KeepAlive(task);
        }
        if (!string.IsNullOrEmpty(_realTestIpcDir))
        {
            var ipcTask = RunRealTestIpcLoopAsync(_realTestIpcDir);
            GC.KeepAlive(ipcTask);
        }
        var benchIpcDir = Environment.GetEnvironmentVariable("MACEXPLORER_BENCH_IPC_DIR");
        if (!string.IsNullOrEmpty(benchIpcDir))
        {
            var benchTask = RunBenchIpcLoopAsync(benchIpcDir);
            GC.KeepAlive(benchTask);
        }
    }

    // Compatibility callers have a single callback slot. Rebind it whenever a browser window gains focus.
    internal void ActivateWindowRoutes()
    {
        App.RecordActiveShellWindow(this);
        FileDragService.ExecuteFileDropAsync = ExecuteDroppedFilesAsync;
        MacExplorer.Views.MainWindow.OnOpenNewTab = path => Dispatcher.UIThread.Post(() =>
        {
            if (string.IsNullOrEmpty(path)) OpenNewHomeTab();
            else OpenPathInNewTab(path);
        });
        MacExplorer.Views.MainWindow.OnOpenPluginSurfaceTab = (pluginId, surfaceId, launch) =>
            Dispatcher.UIThread.Post(() => OpenPluginSurface(pluginId, surfaceId, launch as PendingPluginSurfaceLaunch));
        MacExplorer.Views.MainWindow.OnSetPaneLayout = layout => Dispatcher.UIThread.Post(() =>
        {
            if (layout is PaneLayout full)
                ApplyPaneLayout(full);
            else if (layout is PaneLayoutMode mode)
                ApplyPaneLayout(WorkspacePaneGrid.ResolveLayout(null, mode));
            else if (Enum.TryParse<PaneLayout>(layout?.ToString(), true, out var parsedFull))
                ApplyPaneLayout(parsedFull);
            else if (Enum.TryParse<PaneLayoutMode>(layout?.ToString(), true, out var parsedMode))
                ApplyPaneLayout(WorkspacePaneGrid.ResolveLayout(null, parsedMode));
        });
        MacExplorer.Views.MainWindow.OnOpenSettings = section => Dispatcher.UIThread.Post(() =>
            OpenSettingsTab(section));
        MacExplorer.Views.MainWindow.OnOpenSettingsRequest = (pageKey, pluginSubTab, marketKeyword) =>
            Dispatcher.UIThread.Post(() =>
                OpenSettingsTab(pageKey, pluginSubTab, marketKeyword));

        App.OnRevealPathInMainWindow = path =>
        {
            Dispatcher.UIThread.Post(() => HandleExternalLaunchTarget(path, revealInParent: true));
            return Task.FromResult(true);
        };
    }

    protected override void OnUnmount()
    {
        _faceInlineRename = null;
        _pendingRenamePath = null;
        MarkShellLifetimeStopped();
        UnbindOwnerBatchAndTaskRequests();
        _vm.PaneLayoutUpdateCompleted -= OnCompressPaneLayoutUpdated;
        StopPendingCompressPipeline(markStopped: true);
        StopRestoringFolderTabs();
        App.UnregisterShellWindow(this);
        DisposeEditorOverlay();
        _shortcutHints?.Dispose();
        _shortcutHints = null;
        if (_shellSettings != null) _shellSettings.SettingChanged -= OnShellSettingChanged;
        DetachFeatureAccessChanged();
        if (_updateMonitor != null)
        {
            _updateMonitor.AvailableUpdateChanged -= OnAvailableUpdateChanged;
            _updateMonitor.NewUpdateDiscovered -= OnNewUpdateDiscovered;
            _updateMonitor = null;
        }
        if (_trackedEntriesNotify != null)
        {
            _trackedEntriesNotify.CollectionChanged -= OnTrackedEntriesChanged;
            _trackedEntriesNotify = null;
        }
        if (_trackedSelectedEntriesNotify != null)
        {
            _trackedSelectedEntriesNotify.CollectionChanged -= OnFileListSelectedEntriesChanged;
            _trackedSelectedEntriesNotify = null;
        }
        _scrollRestoreVersion++;
        var bgService = _services.GetService<BackgroundThemeService>();
        if (bgService != null)
        {
            bgService.UnregisterConsumer(this);
            if (_bgChangedHandler != null)
                bgService.Changed -= _bgChangedHandler;
        }
        _bgChangedHandler = null;
        CancelWallpaperRender();
        if (_wallpaperHost != null)
        {
            _wallpaperHost.FrameCompleted -= OnWallpaperHostFrameCompleted;
            _wallpaperHost = null;
        }
        var oldWallpaperFrame = _wallpaperFrame;
        _wallpaperFrame = null;
        _wallpaperFrameKey = null;
        oldWallpaperFrame?.Dispose();
        foreach (var retired in _retiredWallpaperFrames)
            retired.Frame.Dispose();
        _retiredWallpaperFrames.Clear();
        if (_folderStyleChangedHandler != null)
            SvgIconCache.FolderStyleChanged -= _folderStyleChangedHandler;
        _folderStyleChangedHandler = null;
        if (_trackedPluginManager != null && _pluginsChangedHandler != null)
            _trackedPluginManager.Changed -= _pluginsChangedHandler;
        _pluginsChangedHandler = null;
        _trackedPluginManager = null;
        if (_trackedFileList != null)
        {
            DismissContextMenu();
            _trackedFileList.SettingsTargetRequested -= OnSettingsTargetRequested;
            _trackedFileList.MillerColumnsChanged -= OnMillerColumnsChanged;
            _trackedFileList.MillerColumnFocusRequested -= OnMillerColumnFocusRequested;
            _trackedFileList.RenameRequested -= OnFileListRenameRequested;
            _trackedFileList.ScrollToSelectionRequested -= OnScrollToSelectionRequested;
            _trackedFileList.CaptureNavigationAnchorRequested -= OnCaptureNavigationAnchorRequested;
            _trackedFileList.CloudVisualStateChanged -= OnCloudVisualStateChanged;
            _trackedFileList.RequestRemoteConnection -= OnRequestRemoteConnection;
            _trackedFileList.PluginSurfaceLaunchRequested -= OnPluginSurfaceLaunchRequested;
        }
        if (_trackedColumnLayout != null)
        {
            _trackedColumnLayout.LayoutChanged -= OnColumnLayoutChanged;
            _trackedColumnLayout = null;
        }
        if (_attachedRoot != null)
        {
            _attachedRoot.Input.PreviewKeyDown -= OnRootPreviewKeyDown;
            if (_attachedRoot.Host?.TopLevel is { } window)
            {
                window.ClosingRequested -= OnWindowClosing;
                window.IsActiveChanged -= OnWindowActiveChanged;
            }
            _attachedRoot.Input.PreviewPointerDown -= OnRootPreviewPointerDown;
            _attachedRoot = null;
        }
        if (FileDragService.ExecuteFileDropAsync == ExecuteDroppedFilesAsync)
        {
            FileDragService.ExecuteFileDropAsync = null;
            App.OnRevealPathInMainWindow = null;
            MacExplorer.Views.MainWindow.OnOpenNewTab = null;
            MacExplorer.Views.MainWindow.OnOpenPluginSurfaceTab = null;
            MacExplorer.Views.MainWindow.OnSetPaneLayout = null;
            MacExplorer.Views.MainWindow.OnOpenSettings = null;
            MacExplorer.Views.MainWindow.OnOpenSettingsRequest = null;
        }
        foreach (var state in _tabStates.Values)
        {
            DisposeTabEntriesTracking(state);
            DisposeTabPluginSurface(state);
        }
        foreach (var scope in _tabScopes.Values.ToArray())
            scope.Dispose();
        _tabScopes.Clear();
        _tabStates.Clear();
        Interlocked.Increment(ref _contextMenuGeneration);
        _activeContextMenuSession = null;
        _contextMenu = null;
        NativeContextMenuHostForTests?.Hide();
#if !WINDOWS
        _nativeContextMenu?.Dispose();
        _nativeContextMenu = null;
#endif
        base.OnUnmount();
    }

    private void ScheduleWallpaperRenderFromRoot()
    {
        var root = Root;
        if (root == null) return;
        var host = root.Host;
        var size = root.ViewportSize;
        if (size.Width <= 1f || size.Height <= 1f)
            size = host?.TopLevel?.ClientSize ?? default;
        if (size.Width <= 1f || size.Height <= 1f) return;
        var scale = host?.Window?.RenderScale ?? host?.EffectiveRenderScale ?? 1.0;
        ScheduleWallpaperRender(size.Width, size.Height, scale);
    }

    private void ScheduleWallpaperRender(double width, double height, double scale)
    {
        if (!IsMounted || App.IsShuttingDown) return;
        var bgService = _services.GetService<BackgroundThemeService>();
        if (bgService == null || !bgService.IsActive)
        {
            ClearWallpaperFrame(invalidate: false);
            return;
        }
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 1 || height <= 1) return;
        if (!double.IsFinite(scale) || scale <= 0.01) scale = 1.0;
        var key = new WallpaperRenderKey(width, height, scale, ThemeStylesheet.IsDark, _wallpaperOptionsRevision);
        if (Nullable.Equals(_wallpaperFrameKey, key) || Nullable.Equals(_wallpaperPendingKey, key)) return;
        CancelWallpaperRender();
        var cts = new CancellationTokenSource();
        _wallpaperRenderCts = cts;
        _wallpaperPendingKey = key;
        _ = RenderWallpaperAsync(key, cts);
    }

    private void CancelWallpaperRender()
    {
        var cts = Interlocked.Exchange(ref _wallpaperRenderCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _wallpaperPendingKey = null;
    }

    private void TryHydrateStartupWallpaper(BackgroundThemeService bgService)
    {
        if (_wallpaperFrame != null) return;
        var dark = ThemeStylesheet.IsDark;
        using var cached = bgService.TryLoadStartupCacheBitmap(dark);
        if (cached == null) return;
        try
        {
            var titleColors = BackgroundThemeComposition.CreateTitleColors(
                cached, bgService.Options, dark, CancellationToken.None);
            var frame = new BackgroundThemeComposition(BackgroundThemeArtwork.ToBitmap(cached), titleColors);
            var glass = AwBackdropGlassSurface.PrepareClampedWallpaper(
                cached, dark, 1f, cached.Width, cached.Height);
            _wallpaperFrame = frame;
            _wallpaperRevision++;
            _usingStartupWallpaper = true;
            AwBackdropGlassSurface.ApplyPreparedWallpaper(
                glass, Interlocked.Increment(ref _wallpaperGlassVersion));
            if (!ThemeStylesheet.IsThemedBackdrop)
                ThemeStylesheet.Apply(dark, themedBackdrop: true);
        }
        catch { }
    }

    private void ClearWallpaperFrame(bool invalidate = true)
    {
        CancelWallpaperRender();
        _wallpaperFrameKey = null;
        _usingStartupWallpaper = false;
        var previous = _wallpaperFrame;
        _wallpaperFrame = null;
        _wallpaperRevision++;
        AwBackdropGlassSurface.ClearClampedWallpaper();
        if (previous != null)
        {
            if (invalidate)
                Invalidate();
            RetireWallpaperFrame(previous);
        }
    }

    private void RetireWallpaperFrame(BackgroundThemeComposition frame)
    {
        var host = Root?.Host;
        if (host == null)
        {
            Dispatcher.UIThread.Post(frame.Dispose, DispatcherPriority.Background);
            return;
        }
        if (!ReferenceEquals(host, _wallpaperHost))
        {
            if (_wallpaperHost != null)
                _wallpaperHost.FrameCompleted -= OnWallpaperHostFrameCompleted;
            _wallpaperHost = host;
            host.FrameCompleted += OnWallpaperHostFrameCompleted;
        }
        _retiredWallpaperFrames.Add((frame, _wallpaperCompletedFrames + 2));
        if (_retiredWallpaperFrames.Count > 6)
        {
            _retiredWallpaperFrames[0].Frame.Dispose();
            _retiredWallpaperFrames.RemoveAt(0);
        }
    }

    private void OnWallpaperHostFrameCompleted(global::AwAUI.UI.UIHost host)
    {
        _wallpaperCompletedFrames++;
        for (var i = _retiredWallpaperFrames.Count - 1; i >= 0; i--)
        {
            if (_retiredWallpaperFrames[i].RetireAtFrame > _wallpaperCompletedFrames)
                continue;
            _retiredWallpaperFrames[i].Frame.Dispose();
            _retiredWallpaperFrames.RemoveAt(i);
        }
    }

    private async Task RenderWallpaperAsync(WallpaperRenderKey key, CancellationTokenSource cts)
    {
        var token = cts.Token;
        BackgroundThemeComposition? composed = null;
        AwBackdropGlassSurface.PreparedWallpaperCache? preparedGlass = null;
        try
        {
            if (_wallpaperFrame != null)
                await Task.Delay(60, token);
            var bgService = _services.GetService<BackgroundThemeService>();
            if (bgService == null || !bgService.IsActive) return;
            using var artwork = await bgService.AcquireFullArtworkAsync(token);
            if (artwork == null || artwork.IsPreviewOnly) return;
            var result = await Task.Run(async () =>
            {
                await WallpaperRenderSlots.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    var (frame, skComposed) = BackgroundThemeComposition.CreateWithComposedBitmap(
                        artwork.Texture, bgService.Options,
                        new global::Avalonia.Size(key.Width, key.Height), key.Dark, key.Scale, token);
                    using (skComposed)
                    {
                        try
                        {
                            bgService.SaveStartupCache(skComposed, key.Dark, bgService.Options);
                        }
                        catch { }
                        AwBackdropGlassSurface.PreparedWallpaperCache? glass = null;
                        try
                        {
                            glass = AwBackdropGlassSurface.PrepareClampedWallpaper(
                                skComposed, key.Dark, 1f, (float)key.Width, (float)key.Height);
                        }
                        catch { }
                        return (Frame: frame, Glass: glass);
                    }
                }
                finally { WallpaperRenderSlots.Release(); }
            }, token);
            composed = result.Frame;
            preparedGlass = result.Glass;
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_wallpaperRenderCts, cts) || !IsMounted || App.IsShuttingDown)
                return;
            var previous = _wallpaperFrame;
            _wallpaperFrame = composed;
            composed = null;
            _usingStartupWallpaper = false;
            _wallpaperFrameKey = key;
            _wallpaperPendingKey = null;
            _wallpaperRevision++;
            AwBackdropGlassSurface.ApplyPreparedWallpaper(
                preparedGlass, Interlocked.Increment(ref _wallpaperGlassVersion));
            preparedGlass = null;
            if (bgService.IsActive && !ThemeStylesheet.IsThemedBackdrop)
                ThemeStylesheet.Apply(ThemeStylesheet.IsDark, themedBackdrop: true);
            Invalidate();
            if (previous != null)
                RetireWallpaperFrame(previous);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            System.Diagnostics.Debug.WriteLine($"Wallpaper composition failed: {ex.Message}");
        }
        finally
        {
            composed?.Dispose();
            preparedGlass?.Dispose();
            if (ReferenceEquals(_wallpaperRenderCts, cts))
            {
                _wallpaperRenderCts = null;
                _wallpaperPendingKey = null;
            }
            cts.Dispose();
        }
    }

    internal static BackgroundThemeComposition ComposeWallpaperFrame(BackgroundThemeArtwork artwork, BackgroundThemeOptions options,
        double width, double height, bool dark, double scale, CancellationToken token)
        => BackgroundThemeComposition.Create(artwork.Texture, options,
            new global::Avalonia.Size(width, height), dark, scale, token);

    private void OnPluginSurfaceLaunchRequested()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _trackedFileList == null) return;
            var pending = _trackedFileList.ConsumePendingPluginSurface();
            if (pending != null)
                OpenPluginSurface(pending.PluginId, pending.SurfaceId, pending);
        });
    }

    private PluginSdk.PluginFile[] GetSelectedPluginFiles()
    {
        if (_selectedEntries.Count > 0)
        {
            return _selectedEntries
                .Where(e => !string.IsNullOrWhiteSpace(e.FullPath) && !e.IsVirtual && !VirtualPath.IsRemotePath(e.FullPath))
                .Select(e => new PluginSdk.PluginFile(e.FullPath, "local", e.IsDirectory))
                .ToArray();
        }
        if (_selectedEntry != null && !string.IsNullOrWhiteSpace(_selectedEntry.FullPath)
            && !_selectedEntry.IsVirtual && !VirtualPath.IsRemotePath(_selectedEntry.FullPath))
        {
            return [new PluginSdk.PluginFile(_selectedEntry.FullPath, "local", _selectedEntry.IsDirectory)];
        }
        return [];
    }

    private static void DisposeTabPluginSurface(TabPageState state)
    {
        state.PluginLoadSeq++;
        if (state.PluginLoadCts != null)
        {
            try { state.PluginLoadCts.Cancel(); } catch { }
            state.PluginLoadCts.Dispose();
            state.PluginLoadCts = null;
        }
        if (state.PluginSurface != null)
        {
            var old = state.PluginSurface;
            state.PluginSurface = null;
            old.Dispose();
        }
        state.PluginSurfaceLoading = false;
    }

    private void DisposePluginSurfacesExceptEnabled()
    {
        if (!IsMounted || _trackedPluginManager == null) return;
        var enabledIds = _trackedPluginManager.Plugins
            .Where(p => p.Enabled)
            .Select(p => p.Manifest.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var changed = false;
        foreach (var state in _tabStates.Values)
        {
            if (state.PluginSurface == null && !state.PluginSurfaceLoading) continue;
            if (string.IsNullOrWhiteSpace(state.PluginId) || enabledIds.Contains(state.PluginId)) continue;
            DisposeTabPluginSurface(state);
            state.PluginSurfaceError = "插件已禁用或卸载";
            changed = true;
        }
        if (changed) Invalidate();
    }

    private void SyncPluginSurfaceActivity()
    {
        var selectedTab = _vm.SelectedTab;
        foreach (var (tab, state) in _tabStates)
        {
            if (state.PluginSurface == null) continue;
            var isActive = ReferenceEquals(tab, selectedTab)
                && string.Equals(state.Page, "PluginSurface", StringComparison.Ordinal);
            state.PluginSurface.UpdateActivity(isActive);
        }
    }

    private bool IsShellWindowVisibleForPreview()
        => !IsClosingForSession
           && !IsHiddenForTrayResident
           && BrowserWindow is not { IsVisible: false }
           && BrowserWindow?.WindowState != global::AwAUI.Platform.WindowState.Minimized;

    private bool HasOpenWorkspacePopupForInfoPanel()
    {
        if (_forceOpenToolbarDropdown != null
            || _mountedToolbarView?.HasOpenDropdown == true
            || _mountedBreadcrumbView?.HasOpenPopup == true
            || _mountedHeaderView?.HasOpenPopup == true
            || _mountedStatusBarView?.HasOpenPopup == true)
            return true;

        for (var i = 0; i < _vm.VisiblePanes.Count; i++)
        {
            var st = GetOrCreateTabState(_vm.VisiblePanes[i]);
            if (st.MountedToolbarView?.HasOpenDropdown == true
                || st.MountedBreadcrumbView?.HasOpenPopup == true
                || st.MountedHeaderView?.HasOpenPopup == true
                || st.MountedStatusBarView?.HasOpenPopup == true)
                return true;
        }
        return false;
    }

    private bool NativeMenuRequiresPreviewOcclusion =>
        NativeContextMenuHostForTests != null
            ? NativeContextMenuHostForTests.RequiresPreviewOcclusion
            :
#if WINDOWS
            false;
#else
            _nativeContextMenu?.RequiresPreviewOcclusion == true;
#endif

    private bool ComputeInfoPanelOccluded()
        => (IsMounted && AwModalHost.HasOpenModal)
           || _showSubscription
           || _showSuperPreview
           || _showGlobalSearch
           || _showTaskOverlay
           || _showPaneLayoutPopup
           || _showGroupPresetsPopup
           || _showFileDelivery
           || _contextMenu != null
           || NativeMenuRequiresPreviewOcclusion
           || HasEditorOverlay
           || HasOpenWorkspacePopupForInfoPanel()
           || !IsShellWindowVisibleForPreview();

    private bool ComputeInfoPanelLivePreviewEnabled(FileListViewModel fl, bool isPaneActive)
        => isPaneActive
           && fl.ViewMode != ViewMode.Gallery
           && !HasEditorOverlay
           && IsShellWindowVisibleForPreview();

    private void SyncAllInfoPanelStates()
    {
        var activeTab = _vm.SelectedTab ?? _vm.Tabs.FirstOrDefault();
        var occluded = ComputeInfoPanelOccluded();
        foreach (var (tab, state) in _tabStates)
        {
            var isPaneActive = ReferenceEquals(tab, activeTab)
                && (!_vm.IsMultiPane || _vm.VisiblePanes.Contains(tab));
            var live = ComputeInfoPanelLivePreviewEnabled(tab.FileList, isPaneActive);
            state.MountedInfoPanelView?.SetLivePreviewEnabled(live);
            state.MountedInfoPanelView?.SetOccluded(occluded);
            state.MountedMillerView?.SetInlinePreviewVisibility(live && tab.FileList.ViewMode == ViewMode.Column, occluded);
        }
    }

    private void ConfigurePluginSurfaceView(ExplorerTabViewModel tab, TabPageState state, AwPluginSurfaceView view)
    {
        view.DisposeOnUnmount = false;
        view.HeaderChanged += (title, subtitle) => Dispatcher.UIThread.Post(() =>
        {
            if (!_tabStates.TryGetValue(tab, out var current) || !ReferenceEquals(current, state) || !ReferenceEquals(state.PluginSurface, view))
                return;
            if (!string.IsNullOrWhiteSpace(title))
                state.PluginTitle = title;
            if (!string.IsNullOrWhiteSpace(view.CurrentIcon))
                state.PluginIcon = view.CurrentIcon;
            if (tab.FileList.IsPluginPage)
                tab.FileList.UpdatePluginPageHeader(view.CurrentTitle, subtitle, view.CurrentIcon);
            Invalidate();
        });
        view.OpenDirectoryRequested += path => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || string.IsNullOrWhiteSpace(path)) return;
            OpenPathInNewTab(path);
        });
        view.NavigateSurfaceRequested += (targetPluginId, targetSurfaceId, payload) => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            OpenPluginSurface(targetPluginId, targetSurfaceId, new PendingPluginSurfaceLaunch(targetPluginId, targetSurfaceId, Payload: payload));
        });
        view.DirectoryChangedRequested += root => Dispatcher.UIThread.Post(() =>
        {
            var contributions = tab.FileList.PluginContributions;
            contributions?.InvalidateDecorations(root);
            if (contributions != null)
                _ = contributions.RefreshSidebarBadgesAsync();
        });
        view.Completed += result => Dispatcher.UIThread.Post(() =>
        {
            if (!string.IsNullOrWhiteSpace(result?.Notification))
                ToastManager.Show(result.Notification, "success");
            var contributions = tab.FileList.PluginContributions;
            contributions?.InvalidateDecorations(null);
            if (contributions != null)
                _ = contributions.RefreshSidebarBadgesAsync();
            _ = tab.FileList.RefreshAsync();
        });
    }

    private void MountPreparedPluginSurface(
        ExplorerTabViewModel tab,
        TabPageState state,
        string pluginId,
        string surfaceId,
        PluginSession session,
        PluginSdk.PluginInvocation invocation,
        PluginSdk.PluginSurfaceV2Schema schema)
    {
        DisposeTabPluginSurface(state);
        state.Page = "PluginSurface";
        state.PluginId = pluginId;
        state.SurfaceId = surfaceId;
        state.PluginSurfaceError = null;
        state.PluginSurfaceLoading = false;
        state.HasReachedVirtualPath = tab.FileList.IsPluginPage;
        var view = new AwPluginSurfaceView(session, invocation, schema, ownsSession: true, showHeader: !schema.HideHeader)
        {
            Key = $"plugin-surface:{tab.Id}:{pluginId}:{surfaceId}"
        };
        ConfigurePluginSurfaceView(tab, state, view);
        state.PluginSurface = view;
        if (!string.IsNullOrWhiteSpace(view.CurrentTitle))
            state.PluginTitle = view.CurrentTitle;
        if (!string.IsNullOrWhiteSpace(view.CurrentIcon))
            state.PluginIcon = view.CurrentIcon;
        if (tab.FileList.IsPluginPage)
            tab.FileList.UpdatePluginPageHeader(view.CurrentTitle, schema.Subtitle, view.CurrentIcon);
        SyncPluginSurfaceActivity();
        Invalidate();
    }

    private void OpenPluginSurface(string pluginId, string surfaceId, PendingPluginSurfaceLaunch? launch = null)
    {
        if (launch == null && _trackedFileList?.ConsumePendingPluginSurface() is { } staged)
        {
            if (string.Equals(staged.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(staged.SurfaceId, surfaceId, StringComparison.OrdinalIgnoreCase))
            {
                launch = staged;
            }
            else if (staged.ExistingSession != null)
            {
                _ = staged.ExistingSession.DisposeAsync();
            }
        }

        var route = VirtualPath.BuildPluginPath(pluginId, surfaceId);
        var existing = FindExistingTab((tab, st) =>
            (string.Equals(st.Page, "PluginSurface", StringComparison.Ordinal)
                && string.Equals(st.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(st.SurfaceId, surfaceId, StringComparison.OrdinalIgnoreCase))
            || string.Equals(tab.FileList.CurrentPath, route, StringComparison.Ordinal));

        var hasPreparedSession = launch?.ExistingSession != null
            && launch.ExistingInvocation != null
            && (launch.InitialSchemaV2 != null || launch.InitialSchema != null);

        if (existing != null)
        {
            var existingState = GetOrCreateTabState(existing);
            existingState.Page = "PluginSurface";
            existingState.PluginId = pluginId;
            existingState.SurfaceId = surfaceId;
            SelectTabModel(existing);

            if (hasPreparedSession)
            {
                var session = launch!.ExistingSession!;
                var transferred = false;
                try
                {
                    var schemaV2 = launch.InitialSchemaV2 ?? PluginSdk.SurfaceV1ToV2Adapter.ConvertSchema(launch.InitialSchema!);
                    MountPreparedPluginSurface(existing, existingState, pluginId, surfaceId, session, launch.ExistingInvocation!, schemaV2);
                    transferred = true;
                }
                finally
                {
                    if (!transferred) _ = session.DisposeAsync();
                }
                return;
            }
            if (launch?.ExistingSession != null)
                _ = launch.ExistingSession.DisposeAsync();

            if (launch?.Payload != null && existingState.PluginSurface is { HasLiveSession: true } liveView)
            {
                SyncPluginSurfaceActivity();
                _ = liveView.DispatchExternalEventAsync("select_target", launch.Payload);
                return;
            }

            if (launch?.Payload != null || (!existingState.PluginSurfaceLoading && existingState.PluginSurface == null))
            {
                var retryFiles = GetSelectedPluginFiles();
                StartLoadPluginSurface(existing, existingState, pluginId, surfaceId, retryFiles, launch?.Payload);
            }
            return;
        }

        var matchedItem = ActiveList.PluginSidebarItems.FirstOrDefault(p =>
            string.Equals(p.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(p.SurfaceId, surfaceId, StringComparison.OrdinalIgnoreCase));
        var selectedFiles = GetSelectedPluginFiles();

        var tab = CreateAndAddTab(path: route, select: true, openHome: false, bindAndInvalidate: false);
        var state = GetOrCreateTabState(tab);
        state.Page = "PluginSurface";
        state.PluginId = pluginId;
        state.SurfaceId = surfaceId;
        state.PluginTitle = matchedItem?.Title ?? surfaceId;
        state.PluginIcon = !string.IsNullOrEmpty(matchedItem?.IconData) ? matchedItem.IconData : AppIcons.PuzzlePiece;
        state.HasReachedVirtualPath = tab.FileList.IsPluginPage;
        BindActiveFileList(tab.FileList);

        if (hasPreparedSession)
        {
            var session = launch!.ExistingSession!;
            var transferred = false;
            try
            {
                var schemaV2 = launch.InitialSchemaV2 ?? PluginSdk.SurfaceV1ToV2Adapter.ConvertSchema(launch.InitialSchema!);
                MountPreparedPluginSurface(tab, state, pluginId, surfaceId, session, launch.ExistingInvocation!, schemaV2);
                transferred = true;
            }
            finally
            {
                if (!transferred) _ = session.DisposeAsync();
            }
            return;
        }
        if (launch?.ExistingSession != null)
            _ = launch.ExistingSession.DisposeAsync();

        StartLoadPluginSurface(tab, state, pluginId, surfaceId, selectedFiles, launch?.Payload);
    }

    private void StartLoadPluginSurface(
        ExplorerTabViewModel tab,
        TabPageState state,
        string pluginId,
        string surfaceId,
        PluginSdk.PluginFile[] initialFiles,
        Dictionary<string, System.Text.Json.JsonElement>? initialPayload)
    {
        DisposeTabPluginSurface(state);
        var cts = new CancellationTokenSource();
        state.PluginLoadCts = cts;
        var loadSeq = ++state.PluginLoadSeq;

        var pm = _services.GetService<PluginManager>();
        var language = LocalizationService.Current?.Culture.Name ?? "zh-CN";

        // Stale-while-revalidate instant first paint from bounded snapshot cache when no payload override is passed.
        if (initialPayload == null &&
            pm != null &&
            pm.TryGetEnabledPluginSha256(pluginId, out var pluginSha256) &&
            pm.SurfaceSnapshots.TryGetV2(pluginId, surfaceId, language, pluginSha256, out var snapshot) &&
            snapshot != null)
        {
            var hydratingView = AwPluginSurfaceView.CreateHydrating(
                pluginId,
                state.PluginTitle ?? surfaceId,
                state.PluginIcon,
                snapshot,
                showHeader: !snapshot.HideHeader,
                CancellationToken.None);
            hydratingView.Key = $"plugin-surface:{tab.Id}:{pluginId}:{surfaceId}";
            ConfigurePluginSurfaceView(tab, state, hydratingView);
            state.PluginSurface = hydratingView;
            state.PluginSurfaceLoading = false;
            state.PluginSurfaceError = null;
            if (!string.IsNullOrWhiteSpace(hydratingView.CurrentTitle))
                state.PluginTitle = hydratingView.CurrentTitle;
            if (!string.IsNullOrWhiteSpace(hydratingView.CurrentIcon))
                state.PluginIcon = hydratingView.CurrentIcon;
            if (tab.FileList.IsPluginPage)
                tab.FileList.UpdatePluginPageHeader(hydratingView.CurrentTitle, snapshot.Subtitle, hydratingView.CurrentIcon);
        }
        else
        {
            state.PluginSurfaceLoading = true;
            state.PluginSurfaceError = null;
        }

        SyncPluginSurfaceActivity();
        Invalidate();
        _ = OpenPluginSurfaceAsync(tab, state, pluginId, surfaceId, loadSeq, cts, initialFiles, initialPayload, language);
    }

    private async Task OpenPluginSurfaceAsync(
        ExplorerTabViewModel tab,
        TabPageState state,
        string pluginId,
        string surfaceId,
        int loadSeq,
        CancellationTokenSource cts,
        PluginSdk.PluginFile[] initialFiles,
        Dictionary<string, System.Text.Json.JsonElement>? initialPayload,
        string language)
    {
        PluginSession? session = null;
        var transferred = false;
        try
        {
            var pm = _services.GetRequiredService<PluginManager>();
            session = await pm.OpenSurfaceSessionAsync(pluginId, initialFiles, cts.Token).ConfigureAwait(false);
            var inv = new PluginSdk.PluginInvocation(Guid.NewGuid().ToString("N"), surfaceId, initialFiles, session.WorkDirectory)
            {
                Culture = language
            };
            var schema = await session.OpenSurfaceV2Async(
                surfaceId, inv, initialPayload, transientAuthorizedRoots: null, TimeSpan.FromSeconds(30), cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || tab.FileList.IsDisposed)
                return;

            if (initialPayload == null && pm.TryGetEnabledPluginSha256(pluginId, out var liveSha))
                pm.SurfaceSnapshots.SaveV2(pluginId, surfaceId, language, liveSha, schema);

            transferred = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsMounted
                    || cts.IsCancellationRequested
                    || tab.FileList.IsDisposed
                    || !_tabStates.TryGetValue(tab, out var current)
                    || !ReferenceEquals(current, state)
                    || state.PluginLoadSeq != loadSeq)
                {
                    return false;
                }

                if (state.PluginSurface is { IsHydrating: true } hydrating)
                {
                    hydrating.AttachLiveSession(session, inv, schema, ownsSession: true);
                    if (!string.IsNullOrWhiteSpace(hydrating.CurrentTitle))
                        state.PluginTitle = hydrating.CurrentTitle;
                    if (!string.IsNullOrWhiteSpace(hydrating.CurrentIcon))
                        state.PluginIcon = hydrating.CurrentIcon;
                    if (tab.FileList.IsPluginPage)
                        tab.FileList.UpdatePluginPageHeader(hydrating.CurrentTitle, schema.Subtitle, hydrating.CurrentIcon);
                }
                else
                {
                    if (state.PluginSurface != null)
                    {
                        var old = state.PluginSurface;
                        state.PluginSurface = null;
                        old.Dispose();
                    }
                    var liveView = new AwPluginSurfaceView(session, inv, schema, ownsSession: true, showHeader: !schema.HideHeader)
                    {
                        Key = $"plugin-surface:{tab.Id}:{pluginId}:{surfaceId}"
                    };
                    ConfigurePluginSurfaceView(tab, state, liveView);
                    state.PluginSurface = liveView;
                    if (!string.IsNullOrWhiteSpace(liveView.CurrentTitle))
                        state.PluginTitle = liveView.CurrentTitle;
                    if (!string.IsNullOrWhiteSpace(liveView.CurrentIcon))
                        state.PluginIcon = liveView.CurrentIcon;
                    if (tab.FileList.IsPluginPage)
                        tab.FileList.UpdatePluginPageHeader(liveView.CurrentTitle, schema.Subtitle, liveView.CurrentIcon);
                }

                state.PluginSurfaceLoading = false;
                state.PluginSurfaceError = null;
                SyncPluginSurfaceActivity();
                Invalidate();
                return true;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted
                    || cts.IsCancellationRequested
                    || !_tabStates.TryGetValue(tab, out var current)
                    || !ReferenceEquals(current, state)
                    || state.PluginLoadSeq != loadSeq)
                {
                    return;
                }

                if (state.PluginSurface is { IsHydrating: true } hydrating)
                {
                    hydrating.ShowHydrationError(ex.Message);
                    return;
                }

                state.PluginSurfaceError = ex.Message;
                state.PluginSurfaceLoading = false;
                Invalidate();
            });
        }
        finally
        {
            if (session != null && !transferred)
                await session.DisposeAsync().ConfigureAwait(false);
            if (_tabStates.TryGetValue(tab, out var current) && ReferenceEquals(current.PluginLoadCts, cts))
                current.PluginLoadCts = null;
            cts.Dispose();
        }
    }

    private void OpenPageFromShell(string page)
    {
        if (string.Equals(page, "Settings", StringComparison.OrdinalIgnoreCase))
        {
            OpenSettingsTab();
            return;
        }
        if (string.Equals(page, "Plugins", StringComparison.OrdinalIgnoreCase))
        {
            OpenSettingsTab("plugins");
            return;
        }
        if (string.Equals(page, "Disks", StringComparison.OrdinalIgnoreCase))
        {
            OpenDisksTab();
            return;
        }
        if (string.Equals(page, "Home", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(VirtualPath.Home);
            return;
        }
        if (string.Equals(page, "Network", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(VirtualPath.Network);
            return;
        }
        if (string.Equals(page, "Git", StringComparison.OrdinalIgnoreCase))
        {
            NavigateTo(VirtualPath.Git);
            return;
        }
        if (page.StartsWith("plugin:", StringComparison.Ordinal))
        {
            var parts = page.Split(':', 3);
            if (parts.Length == 3) OpenPluginSurface(parts[1], parts[2]);
            return;
        }
        if (page.StartsWith("ai:", StringComparison.Ordinal))
        {
            OpenAiInActiveOrNewTab(page[3..]);
            return;
        }
        if (string.Equals(page, "Ai", StringComparison.OrdinalIgnoreCase))
        {
            OpenAiInActiveOrNewTab(null);
            return;
        }
        if (ActiveTabState.Page == "Settings")
        {
            var tab = CreateAndAddTab(select: true, openHome: false, bindAndInvalidate: false);
            var newState = GetOrCreateTabState(tab);
            newState.Page = page;
            BindActiveFileList(tab.FileList);
            Invalidate();
            return;
        }
        ActiveTabState.Page = page;
        Invalidate();
    }

    private void OpenAiSection(AiViewMode mode)
        => NavigateToAiPath(AiPathHelper.GetTopLevelPath(mode));

    private void OpenAiInActiveOrNewTab(string? mode)
    {
        var targetMode = AiSearchView.ToAiViewMode(string.IsNullOrWhiteSpace(mode) ? ActiveTabState.AiInitialMode : mode);
        NavigateToAiPath(AiPathHelper.GetTopLevelPath(targetMode));
    }

    private void NavigateToAiPath(string path, bool forceNewTab = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !AiViewModel.IsSupportedOnCurrentPlatform)
            return;
        if (!TryUseFeature(FeatureAccess.ForPath(path)))
            return;

        var info = AiPathHelper.Parse(path);
        var isTextSearch = string.Equals(path, VirtualPath.AiTextSearch, StringComparison.Ordinal);
        var normalizedMode = AiSearchView.FromAiViewMode(info.Mode);

        ExplorerTabViewModel? targetTab;
        TabPageState targetState;
        FileListViewModel targetList;

        if (forceNewTab || ActiveTabState.Page == "Settings")
        {
            targetTab = CreateAndAddTab(select: true, openHome: false, bindAndInvalidate: false);
            targetState = GetOrCreateTabState(targetTab);
            targetList = targetTab.FileList;
        }
        else
        {
            targetTab = _vm.SelectedTab ?? _vm.Tabs.FirstOrDefault();
            targetState = targetTab != null ? GetOrCreateTabState(targetTab) : _fallbackTabState;
            targetList = targetTab?.FileList ?? ActiveList;
            if (targetState.Page == "PluginSurface")
                DisposeTabPluginSurface(targetState);
        }

        targetState.Page = isTextSearch ? "Ai" : "Files";
        targetState.AiInitialMode = normalizedMode;
        targetState.HasReachedVirtualPath = isTextSearch && targetList.IsAiTextSearchPage;
        if (!isTextSearch)
            _selectedEntry = null;

        if (targetTab != null)
        {
            BindActiveFileList(targetList);
            SyncMountedActiveViews(targetState);
            SyncPluginSurfaceActivity();
        }

        RunTask(targetList.NavigateToAsync(path));
        if (targetTab != null)
            SyncTabPageFromFileList(targetTab);
        Invalidate();
    }

    private void NavigateToForTab(ExplorerTabViewModel? tab, string path)
    {
        if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
            ActivatePaneTab(tab);
        NavigateTo(path);
    }

    private void OpenPageFromShellForTab(ExplorerTabViewModel? tab, string page)
    {
        if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
            ActivatePaneTab(tab);
        OpenPageFromShell(page);
    }

    private void OpenEntryForTab(ExplorerTabViewModel? tab, FileSystemEntry entry)
    {
        if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
            ActivatePaneTab(tab);
        OpenEntry(entry);
    }

    private void OpenPathOrArchiveForTab(ExplorerTabViewModel? tab, string path, bool isDirectory)
    {
        if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
            ActivatePaneTab(tab);
        OpenPathOrArchive(path, isDirectory);
    }

    private void NavigateTo(string path)
    {
        if (string.Equals(path, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase))
        {
            OpenSettingsTab();
            return;
        }
        if (string.Equals(path, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase))
        {
            OpenDisksTab();
            return;
        }
        if (VirtualPath.TryParsePluginPath(path, out var pluginId, out var surfaceId))
        {
            OpenPluginSurface(pluginId, surfaceId);
            return;
        }
        if (AiPathHelper.IsAiPath(path))
        {
            NavigateToAiPath(path);
            return;
        }
        if (ActiveTabState.Page == "Settings")
        {
            OpenPathInNewTab(path);
            return;
        }

        var state = ActiveTabState;
        if (state.Page == "PluginSurface")
            DisposeTabPluginSurface(state);
        if (string.Equals(path, VirtualPath.Home, StringComparison.OrdinalIgnoreCase))
        {
            state.Page = "Home";
            state.HasReachedVirtualPath = false;
            RunTask(ActiveList.NavigateToAsync(VirtualPath.Home));
            ScheduleInvalidate();
            return;
        }
        if (string.Equals(path, VirtualPath.Network, StringComparison.OrdinalIgnoreCase))
        {
            state.Page = "Network";
            state.HasReachedVirtualPath = false;
            if (FeatureAccess.CanUse(PremiumFeature.Network))
                RunTask(ActiveList.NavigateToAsync(VirtualPath.Network));
            ScheduleInvalidate();
            return;
        }
        if (string.Equals(path, VirtualPath.Git, StringComparison.OrdinalIgnoreCase))
        {
            state.Page = "Git";
            state.HasReachedVirtualPath = false;
            RunTask(ActiveList.NavigateToAsync(VirtualPath.Git));
            ScheduleInvalidate();
            return;
        }
        state.Page = "Files";
        state.HasReachedVirtualPath = false;
        _selectedEntry = null;
        if (!string.Equals(ActiveList.CurrentPath, path, StringComparison.Ordinal))
            _autoPromptedDeniedPaths.Remove(path);
        _ = ActiveList.NavigateToAsync(path);
        Invalidate();
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var activeTab = _vm.SelectedTab ?? _vm.Tabs.FirstOrDefault();
        var fl = ActiveList;
        var activeState = activeTab != null ? GetOrCreateTabState(activeTab) : _fallbackTabState;
        var activePage = activeState.Page;
        var bgService = _services.GetService<BackgroundThemeService>();
        if (bgService?.IsActive == true)
            ScheduleWallpaperRenderFromRoot();
        var hasWallpaper = _wallpaperFrame != null
            && (bgService?.IsActive == true || (_usingStartupWallpaper && bgService?.Options.Enabled == true));
        var isMac = OperatingSystem.IsMacOS();
        var isFullScreen = false;
#if !WINDOWS
        isFullScreen = isMac && Root?.Host?.Window is global::AwAUI.MacOS.MacWindow mw && MacWindowChromeBridge.IsFullScreen(mw);
        if (isMac && Root?.Host?.Window is global::AwAUI.MacOS.MacWindow syncMac)
        {
            var isWinActive = BrowserWindow?.IsActive ?? true;
            if (_lastSyncedFullScreen != isFullScreen || _lastSyncedWindowActive != isWinActive)
            {
                _lastSyncedFullScreen = isFullScreen;
                _lastSyncedWindowActive = isWinActive;
                MacWindowChromeBridge.SyncWindowChromeState(syncMac, isFullScreen, isWinActive);
            }
        }
#endif
        var windowRadius = isMac && !isFullScreen ? "border-radius:14px;overflow:hidden;" : "";
        var root = new Div
        {
            Key = "app-shell-root",
            Class = "app-shell",
            OnKeyUpCapture = e => _shortcutHints?.HandleKeyUp(e),
            Style = hasWallpaper
                ? $"position:relative;z-index:1;background:transparent;outline:none;{windowRadius}"
                : $"position:relative;z-index:1;outline:none;{windowRadius}",
            OnPointerDown = e =>
            {
#if !WINDOWS
                if (_nativeContextMenu?.IsOpen == true)
                {
                    var isRight = e.Button == global::AwAUI.Platform.PointerButtons.Right;
                    var sameClick = isRight
                        && Environment.TickCount64 - _lastContextMenuOpenTickMs < 80
                        && MathF.Abs(e.Position.X - _lastContextMenuOpenPos.X) < 4f
                        && MathF.Abs(e.Position.Y - _lastContextMenuOpenPos.Y) < 4f;
                    if (!sameClick)
                        _nativeContextMenu.HandleParentWindowPointerDown(e.Position, isRight);
                }
#endif
            }
        };
        root.Attributes["tabindex"] = "0";

        if (!_useVerticalTabs)
            root.Children.Add(BuildTitleBar(fl, dark, hasWallpaper));

        var bodyColumn = new Div
        {
            Style = hasWallpaper
                ? "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:visible;position:relative;background:transparent;"
                : "flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:visible;position:relative;background:var(--workspace-content-bg);"
        };
        if (!_useVerticalTabs)
            bodyColumn.Children.Add(ChromiumTabStripSurface.CreateTabContentJoin(hasWallpaper));

        var activeLayout = _vm.PaneLayout;
        var layoutDef = MainWindowViewModel.GetPaneLayoutDefinition(activeLayout);
        var isMultiPane = _vm.IsMultiPane && _vm.VisiblePanes.Count > 1;
        var hostPad = isMultiPane ? "0 8px 8px 8px" : "0 8px 0 8px";
        var host = new Div
        {
            Class = "workspace-host",
            Style = hasWallpaper
                ? $"background:transparent;padding:{hostPad};gap:0;overflow:visible;"
                : $"background:var(--workspace-content-bg);padding:{hostPad};gap:0;overflow:visible;"
        };
        host.Children.Add(new DrawingSurface
        {
            Style = "position:absolute;left:8px;right:8px;top:0;height:1px;pointer-events:none;",
            PaintVersion = 1,
            OnContentBoxChanged = (box, _) =>
            {
                if (box.Width <= 0 || Math.Abs(box.Width - _workspaceWidth) < 0.5) return;
                _workspaceWidth = box.Width;
                if (_mountedSidebarView is { IsMounted: true } sidebar)
                    sidebar.WorkspaceWidth = _workspaceWidth;
                ScheduleInvalidate();
            },
            Draw = static _ => { }
        });
        if (_useVerticalTabs)
            host.Children.Add(BuildVerticalTabBar(dark, hasWallpaper));
        if (_showSidebar && activePage != "Settings")
        {
            host.Children.Add(new FinderSidebarView(
                fl,
                _services,
                activePage,
                NavigateTo,
                OpenPageFromShell,
                (pid, sid) => OpenPluginSurface(pid, sid),
                hasWallpaper: hasWallpaper,
                isRailMode: !isMultiPane ? _sidebarRailMode : _vm.SelectedTab?.IsSplitSidebarOpen != true,
                onRailModeChanged: SetRailMode)
            {
                Key = "sidebar-main",
                WorkspaceWidth = _workspaceWidth > 0 ? _workspaceWidth : Root?.ViewportSize.Width ?? 0,
                IsMultiPane = isMultiPane,
                ActiveAiMode = activePage == "Ai" || fl.IsAiView ? activeState.AiInitialMode : null,
                OnOpenAiSection = OpenAiSection,
                OnBind = v => _mountedSidebarView = v,
                OnItemContextMenu = OpenSidebarContextMenu,
                OnOpenSubscription = () => RequestSubscription(PremiumFeature.None)
            });
        }

        if (isMultiPane)
        {
            var paneTabs = _vm.VisiblePanes
                .Take(Math.Min(_vm.PaneCount, layoutDef.Slots.Count))
                .ToArray();
            if (paneTabs.Length > 1)
            {
                var activePaneSlot = activeTab != null ? Array.IndexOf(paneTabs, activeTab) : -1;
                if (activePaneSlot < 0)
                    activePaneSlot = Math.Clamp(_vm.ActivePaneSlotIndex, 0, paneTabs.Length - 1);

                var paneNodes = new Node[paneTabs.Length];
                var paneKeys = new string[paneTabs.Length];
                for (var i = 0; i < paneTabs.Length; i++)
                {
                    var paneTab = paneTabs[i];
                    var paneFl = paneTab.FileList;
                    var paneState = GetOrCreateTabState(paneTab);
                    SyncTabPageFromFileList(paneTab);
                    var isPaneActive = i == activePaneSlot;
                    paneKeys[i] = paneTab.Id.ToString("N");
                    paneNodes[i] = BuildWorkspaceContent(
                        paneTab,
                        paneFl,
                        paneState,
                        dark,
                        hasWallpaper,
                        isMultiPane: true,
                        isPaneActive: isPaneActive,
                        paneIndex: i,
                        layoutColumns: layoutDef.Columns);
                }

                host.Children.Add(new WorkspacePaneGrid
                {
                    Key = "workspace-pane-grid",
                    Layout = _paneLayout,
                    FullLayout = activeLayout,
                    Group = activeTab?.Group,
                    Panes = paneNodes,
                    PaneKeys = paneKeys,
                    ActiveIndex = activePaneSlot,
                    OnActivate = idx =>
                    {
                        if (idx >= 0 && idx < paneTabs.Length)
                            ActivatePaneTab(paneTabs[idx]);
                    }
                });
            }
            else
            {
                host.Children.Add(BuildWorkspaceContent(activeTab, fl, activeState, dark, hasWallpaper, isMultiPane: false, isPaneActive: true, paneIndex: 0, layoutColumns: 1));
            }
        }
        else
        {
            host.Children.Add(BuildWorkspaceContent(activeTab, fl, activeState, dark, hasWallpaper, isMultiPane: false, isPaneActive: true, paneIndex: 0, layoutColumns: 1));
        }

        if (_showCopilot && _copilotPanelView == null)
            EnsureCopilotPanel();
        if (_copilotPanelView != null)
        {
            if (_copilotPanelView.IsOpen != _showCopilot)
                _copilotPanelView.SetOpen(_showCopilot);
            host.Children.Add(_copilotPanelView);
        }

        bodyColumn.Children.Add(host);
        root.Children.Add(bodyColumn);

        if (_showGroupPresetsPopup)
        {
            var settingsSvc = _shellSettings ?? _services.GetService<ISettingsService>();
            var activeGroup = _vm.SelectedTab?.Group;
            var canSave = activeGroup != null && !IsClosingForSession && !App.IsShuttingDown;
            root.Children.Add(new GroupPresetsPopupView
            {
                Key = "group-presets-popup",
                Settings = settingsSvc,
                Presets = null,
                DefaultNewPresetName = activeGroup?.Name,
                CanSaveCurrent = canSave,
                IsBusy = _openingGroupPreset || IsClosingForSession || App.IsShuttingDown,
                Top = _presetsPopupTop,
                Right = _presetsPopupRight,
                OnRequestSaveCurrent = activeGroup != null
                    ? () =>
                    {
                        _showGroupPresetsPopup = false;
                        Invalidate();
                        RunSaveGroupPreset(activeGroup);
                    }
                    : null,
                OnRenamePresetChecked = (preset, newName) => RenameGroupPreset(preset, newName),
                OnDeletePreset = preset => DeleteGroupPreset(preset),
                OnApplyPreset = preset =>
                {
                    _showGroupPresetsPopup = false;
                    Invalidate();
                    RunOpenGroupPreset(preset);
                },
                OnTrySwitchTrigger = pos => TrySwitchLightPopoverAt(pos),
                OnDismiss = () => { _showGroupPresetsPopup = false; Invalidate(); }
            });
        }

        if (_showPaneLayoutPopup)
            root.Children.Add(new PaneLayoutPopupView
            {
                ActiveLayout = _paneLayout,
                ActiveFullLayout = _vm.PaneLayout,
                Top = _paneLayoutPopupTop,
                Right = _paneLayoutPopupRight,
                OnSelectFullLayout = layout =>
                {
                    _showPaneLayoutPopup = false;
                    ApplyPaneLayout(layout);
                },
                OnSelectLayout = mode =>
                {
                    _showPaneLayoutPopup = false;
                    ApplyPaneLayout(WorkspacePaneGrid.ResolveLayout(null, mode));
                },
                OnTrySwitchTrigger = pos => TrySwitchLightPopoverAt(pos),
                OnDismiss = () => { _showPaneLayoutPopup = false; Invalidate(); }
            });

        if (BuildEditorOverlay() is { } editorOverlay)
            root.Children.Add(editorOverlay);

        if (_showSuperPreview && _selectedEntry != null)
        {
            var previewEntry = _selectedEntry;
            var previewEntries = SuperPreviewView.GetStandalonePreviewOrder(fl.GetSelectableEntries(), _services.GetService<IArchiveService>());
            var previewIdx = -1;
            for (var pi = 0; pi < previewEntries.Count; pi++)
            {
                if (string.Equals(previewEntries[pi].FullPath, previewEntry.FullPath, StringComparison.Ordinal))
                {
                    previewIdx = pi;
                    break;
                }
            }
            bool OwnsPreview() => !fl.IsDisposed && ReferenceEquals(fl, ActiveList)
                && string.Equals(_selectedEntry?.FullPath, previewEntry.FullPath, StringComparison.Ordinal);
            root.Children.Add(new SuperPreviewView(previewEntry, () =>
            {
                if (OwnsPreview()) { _showSuperPreview = false; Invalidate(); }
            }, step =>
            {
                if (!OwnsPreview() || !_showSuperPreview) return;
                var list = SuperPreviewView.GetStandalonePreviewOrder(fl.GetSelectableEntries(), _services.GetService<IArchiveService>());
                var idx = list.ToList().FindIndex(e => e.FullPath == previewEntry.FullPath);
                if (idx >= 0)
                {
                    var next = Math.Clamp(idx + step, 0, list.Count - 1);
                    _selectedEntry = list[next];
                    Invalidate();
                }
            }, onFindPreviewPlugin: OpenPluginMarketSearch)
            {
                CanStepPrev = previewIdx > 0,
                CanStepNext = previewIdx >= 0 && previewIdx + 1 < previewEntries.Count,
                StandaloneCounterText = previewEntries.Count > 1 && previewIdx >= 0 ? $"{previewIdx + 1} / {previewEntries.Count}" : null,
                OnOpenEntry = (path, isDir) => { if (OwnsPreview()) { _showSuperPreview = false; OpenPathOrArchive(path, isDir); } },
                PasswordPrompt = () => OwnsPreview() && _showSuperPreview ? fl.RequestArchivePasswordAsync() : Task.FromResult<string?>(null),
                ExtractToNamedFolder = (entry, completed) =>
                {
                    if (OwnsPreview() && _showSuperPreview) fl.ExtractToNamedFolder(entry, completed);
                },
                OnDeleteEntry = entry =>
                {
                    if (!OwnsPreview() || !string.Equals(entry.FullPath, previewEntry.FullPath, StringComparison.Ordinal)) return;
                    SetSingleSelection(fl, entry);
                    fl.ShowDeleteConfirmDialog();
                }
            });
        }

        if (_showGlobalSearch)
            root.Children.Add(new GlobalSearchOverlayView(
                fl,
                NavigateTo,
                () => { _showGlobalSearch = false; _globalSearchInitialQuery = ""; Invalidate(); },
                initialQuery: _globalSearchInitialQuery,
                onOpenFullPreview: entry => { SetSingleSelection(fl, entry); SetSuperPreviewOpen(true); },
                onFindPreviewPlugin: OpenPluginMarketSearch));

        if (_showTaskOverlay && _services.GetService<IBackgroundTaskManager>() is { } taskMgr)
            root.Children.Add(new TaskOverlayPanelView(taskMgr, () => { _showTaskOverlay = false; Invalidate(); })
            {
                OnTrySwitchTrigger = pos => TrySwitchLightPopoverAt(pos),
                OnRightClickOutside = pos =>
                {
                    _showTaskOverlay = false;
                    HandleContextMenuRightClickElsewhere(pos);
                }
            });

        if (_showFileDelivery)
        {
            _deliveryView ??= new FileDeliveryView(
                _services.GetService<FileDeliveryService>(),
                _services.GetService<IApplicationLauncherService>(),
                NavigateTo,
                () => { _showFileDelivery = false; Invalidate(); })
            {
                OnOpenItem = OpenPathOrArchive
            };
            var drawer = new Div
            {
                Style = "position:fixed;right:16px;bottom:38px;width:540px;height:382px;border-radius:12px;overflow:hidden;box-shadow:var(--shadow-window);background:var(--dialog-content-bg);z-index:160;display:flex;flex-direction:column;",
                Children = { _deliveryView }
            };
            root.Children.Add(drawer);
        }

        if (_showSubscription)
        {
            var featureAccess = _services.GetService<FeatureAccessService>() ?? FeatureAccess.Current;
            var subHost = new Div
            {
                Style = "position:fixed;inset:0;z-index:260;display:flex;align-items:center;justify-content:center;background:rgba(0,0,0,0.28);backdrop-filter:blur(6px);",
                OnClick = _ => CloseSubscription(),
                Children =
                {
                    new Div
                    {
                        Style = "width:680px;max-width:92%;max-height:88%;border-radius:12px;overflow:hidden;box-shadow:var(--shadow-window);background:var(--dialog-content-bg);",
                        OnClick = e => e.StopPropagation(),
                        Children =
                        {
                            new SubscriptionView(
                                featureAccess,
                                CloseSubscription,
                                requestedFeature: _requestedSubscriptionFeature,
                                subscription: _services.GetService<SubscriptionService>())
                            {
                                Key = $"subscription:{(int)_requestedSubscriptionFeature}"
                            }
                        }
                    }
                }
            };
            root.Children.Add(subHost);
        }

        if (_contextMenu != null)
            root.Children.Add(_contextMenu);

        // Global real modal dialog overlay & animated toast banner
        root.Children.Add(new AwAUI.Views.Dialogs.AwModalOverlay());
        root.Children.Add(new ToastOverlay());
        if (_shortcutHints?.Build() is { } hintOverlay) root.Children.Add(hintOverlay);

        var outlineNode = isMac && !isFullScreen
            ? new DrawingSurface
            {
                Style = "position:fixed;inset:0;width:100%;height:100%;pointer-events:none;z-index:9999;",
                ClipToBounds = false,
                PaintVersion = dark ? 1 : 0,
                Draw = ctx =>
                {
                    var box = ctx.ContentBox;
                    if (box.Width <= 2f || box.Height <= 2f) return;
                    // True 0.5pt hairline matching AppWindow.axaml Border#WindowOutline.
                    // On 1x displays (<1.5 scale), use ~43% alpha coverage so AwAUI GPU stroke
                    // matches Avalonia's subpixel 0.5pt blend instead of a thick 1pt solid bar.
                    var alpha = ctx.Scale < 1.5f ? (byte)110 : (byte)255;
                    var strokeColor = dark
                        ? global::AwAUI.Color.FromRgba(0x3A, 0x3D, 0x42, alpha)
                        : global::AwAUI.Color.FromRgba(0xE8, 0xE8, 0xE8, alpha);
                    const float strokeThickness = 0.5f;
                    var inset = strokeThickness * 0.5f;
                    var rect = new global::AwAUI.Rect(
                        inset,
                        inset,
                        MathF.Max(0f, box.Width - strokeThickness),
                        MathF.Max(0f, box.Height - strokeThickness));
                    var shape = new global::AwAUI.RoundRect(rect, MathF.Max(0f, 14f - inset));
                    ctx.DrawingContext.StrokeRoundRect(in shape, strokeColor, new global::AwAUI.Graphics.Stroke(strokeThickness));
                }
            }
            : null;

        // Keep shellWrap -> [wallpaper-frame, app-shell-root] stable across wallpaper transitions
        // so enabling or clearing the background never unmounts and remounts the entire UI tree.
        var shellWrap = new Div
        {
            Key = "shell-wrap",
            Style = $"position:relative;width:100%;height:100%;overflow:hidden;{windowRadius}"
        };
        shellWrap.Children.Add(new DrawingSurface
        {
            Key = "wallpaper-frame",
            Style = "position:fixed;inset:0;z-index:0;pointer-events:none;",
            PaintVersion = hasWallpaper ? _wallpaperRevision : 0,
            OnContentBoxChanged = (box, scale) =>
            {
                if (box.Width > 1f && box.Height > 1f)
                    ScheduleWallpaperRender(box.Width, box.Height, scale > 0.01f ? scale : 1.0);
            },
            Draw = ctx =>
            {
                var bmp = _wallpaperFrame?.Image.NativeBitmap;
                if (bmp == null) return;
                var box = ctx.ContentBox;
                if (box.Width <= 0.5f || box.Height <= 0.5f) return;
                ctx.DrawingContext.DrawImage(
                    bmp,
                    new global::AwAUI.Rect(0f, 0f, box.Width, box.Height),
                    global::AwAUI.Graphics.ImageSampling.Linear,
                    1f);
            }
        });
        shellWrap.Children.Add(root);
        if (hasWallpaper)
            shellWrap.Children.Add(CreateWallpaperAlphaBase(
                () => _wallpaperFrame?.Image.NativeBitmap, _wallpaperRevision));
        if (outlineNode != null) shellWrap.Children.Add(outlineNode);
        return shellWrap;
    }

    private List<ChromiumTabItem> BuildTabItems()
    {
        var list = new List<ChromiumTabItem>();
        for (var i = 0; i < _vm.Tabs.Count; i++)
        {
            var tabVm = _vm.Tabs[i];
            var tabState = GetOrCreateTabState(tabVm);
            var tabId = tabVm.GetHashCode().ToString();
            var group = tabVm.Group;
            var groupHex = group != null ? GroupColorHex(group) : null;
            var groupIdStr = group != null ? GroupIdOf(group) : null;
            var isActive = ReferenceEquals(tabVm, _vm.SelectedTab);
            var tabIcon = tabState.Page switch
            {
                "Home" => AppIcons.Workbench,
                "Settings" => AppIcons.Settings,
                "Plugins" => AppIcons.PuzzlePiece,
                "Disks" => AppIcons.ExternalDrive,
                "Network" => AppIcons.Network,
                "Ai" => AppIcons.Search,
                "PluginSurface" => !string.IsNullOrEmpty(tabState.PluginIcon)
                    ? tabState.PluginIcon
                    : (!string.IsNullOrEmpty(tabVm.FileList.CurrentLocationIcon) ? tabVm.FileList.CurrentLocationIcon : AppIcons.PuzzlePiece),
                "Git" => AppIcons.GitBranch,
                _ => !string.IsNullOrEmpty(tabVm.FileList.CurrentLocationIcon) ? tabVm.FileList.CurrentLocationIcon : AppIcons.Folder
            };
            var title = tabState.Page switch
            {
                "Files" => string.IsNullOrEmpty(tabVm.Title) ? tabVm.FileList.CurrentLocationTitle : tabVm.Title,
                "PluginSurface" => !string.IsNullOrEmpty(tabState.PluginTitle)
                    ? tabState.PluginTitle
                    : (string.IsNullOrEmpty(tabVm.Title) ? tabVm.FileList.CurrentLocationTitle : tabVm.Title),
                _ => PageTitle(tabState.Page)
            };
            var tooltip = tabState.Page switch
            {
                "Files" => string.IsNullOrEmpty(tabVm.FileList.CurrentPath) ? title : tabVm.FileList.CurrentPath,
                "PluginSurface" => !string.IsNullOrEmpty(tabState.PluginId) ? $"{title} ({tabState.PluginId})" : title,
                _ => title
            };
            var prevGroup = i > 0 ? _vm.Tabs[i - 1].Group : null;
            var nextGroup = i + 1 < _vm.Tabs.Count ? _vm.Tabs[i + 1].Group : null;
            var isGroupStart = group != null && !ReferenceEquals(prevGroup, group);
            var isGroupEnd = group != null && !ReferenceEquals(nextGroup, group);
            list.Add(new ChromiumTabItem(
                tabId,
                title,
                tabIcon,
                isActive,
                tabVm.CanClose,
                GroupColor: groupHex,
                Tooltip: tooltip,
                GroupId: groupIdStr,
                GroupName: group?.Name,
                GroupCollapsed: group?.IsCollapsed ?? false,
                GroupLineColorHex: groupHex,
                IsGroupStart: isGroupStart,
                IsGroupEnd: isGroupEnd));
        }
        return list;
    }

    private void SelectTabAt(int index)
    {
        if (index < 0 || index >= _vm.Tabs.Count) return;
        SelectTabModel(_vm.Tabs[index]);
    }

    private void CloseTabAt(int index)
    {
        if (index < 0 || index >= _vm.Tabs.Count || _vm.Tabs.Count <= 1) return;
        RequestCloseTabs([_vm.Tabs[index]]);
        Invalidate();
    }

    private void OpenNewHomeTab()
    {
        CreateAndAddTab(select: true, openHome: true);
    }

    private Node BuildVerticalTabBar(bool dark, bool hasWallpaper = false) => new VerticalTabBar
    {
        Tabs = BuildTabItems(),
        Groups = BuildVmGroupInfos(),
        HasWallpaper = hasWallpaper,
        UpdateVersion = _availableUpdateVersion,
        OnSelect = SelectTabAt,
        OnClose = CloseTabAt,
        OnNewTab = OpenNewHomeTab,
        OnGroupToggleCollapse = gid => { if (FindVmGroup(gid) is { } g) { _vm.ToggleGroup(g); Invalidate(); } },
        OnGroupContextMenu = (gid, pos) => OpenTabGroupContextMenu(gid, pos),
        IsPinned = _shellSettings == null || VerticalTabBarPreferences.IsPinned(_shellSettings),
        RailWidth = (float)VerticalTabBarPreferences.ClampWidth(
            _shellSettings == null ? VerticalTabBarPreferences.DefaultExpandedWidth : VerticalTabBarPreferences.GetWidth(_shellSettings),
            Root?.ViewportSize.Width ?? float.PositiveInfinity),
        OnTogglePinned = () =>
        {
            if (_shellSettings != null)
                VerticalTabBarPreferences.SetPinned(_shellSettings, !VerticalTabBarPreferences.IsPinned(_shellSettings));
        },
        OnWidthChanged = width =>
        {
            if (_shellSettings != null) VerticalTabBarPreferences.SetWidth(_shellSettings, width);
        },
        OnToggleCopilot = CopilotEnabled ? ToggleCopilot : null,
        WindowControls = _ => BuildRailWindowControls(dark),
        OnDragWindow = () => BrowserWindow?.BeginDragMove(),
        OnDoubleClickTitleBar = () => BrowserWindow?.ToggleMaximize(),
        OnToggleHorizontal = () => SetVerticalTabs(false),
        OnOpenUpdate = () => OpenSettingsTab("about")
    };

    private Node BuildRailWindowControls(bool dark)
    {
        if (OperatingSystem.IsMacOS()) return BuildTrafficLights(dark, vertical: true);
        var row = new Div { Style = "display:flex;flex-direction:row;gap:4px;align-items:center;", OnPointerDown = e => e.StopPropagation() };
        void Add(string icon, string label, Action action)
        {
            var button = GlobalControls.Button(null, action, "ghost", iconPath: icon, iconSize: 13, title: label, isIconOnly: true);
            button.Style = "width:22px;min-width:22px;height:24px;min-height:24px;padding:0;";
            row.Children.Add(button);
        }
        Add(AppIcons.Subtract, "最小化窗口", () => BrowserWindow?.Minimize());
        Add(AppIcons.Close, "关闭窗口", () => BrowserWindow?.Close());
        return row;
    }

    private Div BuildTrafficLights(bool dark, bool vertical)
    {
        var isFullScreen = false;
#if !WINDOWS
        var macWindow = Root?.Host?.Window as global::AwAUI.MacOS.MacWindow;
        isFullScreen = macWindow != null && MacWindowChromeBridge.IsFullScreen(macWindow);
#endif
        var isWindowActive = BrowserWindow?.IsActive ?? true;

        var outlineColor = dark ? "rgba(0,0,0,0.188)" : "rgba(0,0,0,0.141)";
        var inactiveFill = dark ? "#555555" : "#C8C8C8";
        var showActive = isWindowActive || _trafficLightsHovered;

        var lights = new Div
        {
            Style = (vertical ? "height:40px;" : "height:44px;padding:0 12px 0 14px;")
                + "display:flex;flex-direction:row;align-items:center;gap:0;flex-shrink:0;position:relative;z-index:2;",
            OnPointerEnter = _ => { if (!_trafficLightsHovered) { _trafficLightsHovered = true; Invalidate(); } },
            OnPointerLeave = _ => { if (_trafficLightsHovered || _pressedTrafficLight != -1) { _trafficLightsHovered = false; _pressedTrafficLight = -1; Invalidate(); } },
            OnPointerDown = e => e.StopPropagation()
        };

        Div MakeLight(int idx, string activeFill, string pressedFill, ImageSource glyph, string title, Action action)
        {
            var fill = !showActive ? inactiveFill : (_pressedTrafficLight == idx ? pressedFill : activeFill);
            var slot = new Div
            {
                Style = (vertical ? "width:18px;min-width:18px;" : "width:24px;min-width:24px;")
                    + "height:24px;min-height:24px;display:flex;align-items:center;justify-content:center;cursor:default;flex-shrink:0;",
                OnPointerDown = e => { e.StopPropagation(); _pressedTrafficLight = idx; Invalidate(); },
                OnPointerUp = _ => { if (_pressedTrafficLight == idx) { _pressedTrafficLight = -1; Invalidate(); } },
                OnClick = e => { e.StopPropagation(); action(); }
            };
            slot.Attributes["aria-label"] = slot.Attributes["title"] = title;
            var dot = new Div
            {
                Style = $"width:12px;height:12px;min-width:12px;min-height:12px;border-radius:999px;background:{fill};border:0.5px solid {outlineColor};box-sizing:border-box;display:flex;align-items:center;justify-content:center;pointer-events:none;"
            };
            if (_trafficLightsHovered)
            {
                dot.Children.Add(new Image
                {
                    Source = glyph,
                    Width = 12,
                    Height = 12,
                    Style = "width:12px;height:12px;pointer-events:none;"
                });
            }
            slot.Children.Add(dot);
            return slot;
        }

        lights.Children.Add(MakeLight(0, "#FF5F57", "#E04A43", TlCloseSvg, "关闭", () => BrowserWindow?.Close()));
        lights.Children.Add(MakeLight(1, "#FEBC2E", "#DEA123", TlMinSvg, "最小化", () => BrowserWindow?.Minimize()));
        lights.Children.Add(MakeLight(2, "#28C840", "#20AD35", isFullScreen ? TlExitFsSvg : TlEnterFsSvg, isFullScreen ? "退出全屏" : "进入全屏", () => { if (BrowserWindow is { } window) ToggleWindowFullScreen(window); }));
        return lights;
    }

    internal Action<bool>? TitleBarBlankActionOverrideForTests { get; set; }
    internal bool IsGroupPresetsPopupOpenForTests => _showGroupPresetsPopup;
    internal bool IsPaneLayoutPopupOpenForTests => _showPaneLayoutPopup;
    internal Ref<Element> PresetsButtonRefForTests => _presetsBtnRef;
    internal Ref<Element> PaneLayoutButtonRefForTests => _paneLayoutBtnRef;

    internal Node BuildTitleBarForTests(bool isWindows, bool dark = false, bool hasWallpaper = false)
        => BuildTitleBar(ActiveList, dark, hasWallpaper, isWindows, isMac: !isWindows);

    internal void SetWallpaperFrameForTests(BackgroundThemeComposition? frame, int revision)
    {
        _wallpaperFrame = frame;
        _wallpaperRevision = revision;
    }

    internal BackgroundThemeComposition? WallpaperFrameForTests => _wallpaperFrame;

    internal static DrawingSurface CreateWallpaperAlphaBase(
        Func<global::AwAUI.Graphics.Bitmap?> resolveBitmap,
        int revision)
        => new()
        {
            Key = "wallpaper-alpha-base",
            Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;z-index:2;",
            PaintVersion = revision,
            Draw = ctx =>
            {
                var bmp = resolveBitmap();
                if (bmp == null) return;
                var box = ctx.ContentBox;
                if (box.Width <= 0.5f || box.Height <= 0.5f) return;
                var dc = ctx.DrawingContext;
                dc.PushLayer(new global::AwAUI.Graphics.LayerOptions(
                    1f, global::AwAUI.Graphics.BlendMode.DstOver, null));
                dc.DrawImage(
                    bmp,
                    new global::AwAUI.Rect(0f, 0f, box.Width, box.Height),
                    global::AwAUI.Graphics.ImageSampling.Linear,
                    1f);
                dc.PopLayer();
            }
        };

    internal static string FormatTitleBarBackground(global::Avalonia.Media.Color[]? titleColors)
    {
        if (titleColors is not { Length: >= 3 })
            return "background:var(--titlebar-bg);";
        static string Hex(global::Avalonia.Media.Color color)
            => $"#{color.R:X2}{color.G:X2}{color.B:X2}";
        return $"background:linear-gradient(90deg, {Hex(titleColors[0])} 0%, {Hex(titleColors[1])} 50%, {Hex(titleColors[2])} 100%);";
    }

    private void DrawTitleBarWallpaperBand(global::AwAUI.UI.DrawingSurfacePaintContext ctx)
    {
        var bmp = _wallpaperFrame?.Image.NativeBitmap;
        if (bmp == null) return;
        var box = ctx.ContentBox;
        var viewport = Root?.ViewportSize ?? default;
        if (box.Width <= 0.5f || box.Height <= 0.5f || viewport.Width <= 1f || viewport.Height <= 1f) return;
        var sourceTop = bmp.Height * MathF.Max(0f, ChromiumTabStripSurface.StripHeight - box.Height) / viewport.Height;
        var sourceHeight = bmp.Height * box.Height / viewport.Height;
        if (sourceHeight <= 0.01f) return;
        ctx.DrawingContext.DrawImage(
            bmp,
            new global::AwAUI.Rect(0f, sourceTop, bmp.Width, sourceHeight),
            new global::AwAUI.Rect(0f, 0f, box.Width, box.Height),
            global::AwAUI.Graphics.ImageSampling.Linear,
            1f);
    }

    private Node BuildTitleBar(FileListViewModel fl, bool dark, bool hasWallpaper = false)
        => BuildTitleBar(fl, dark, hasWallpaper, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS());

    private Node BuildTitleBar(FileListViewModel fl, bool dark, bool hasWallpaper, bool isWindows, bool isMac)
    {
        var barLayoutStyle = isMac
            ? "padding-left:0;padding-right:12px;"
            : (isWindows ? "padding-left:8px;gap:0;" : "padding-left:8px;padding-right:12px;");
        var bgStyle = hasWallpaper && _wallpaperFrame is { } wallpaperFrame
            ? FormatTitleBarBackground(wallpaperFrame.TitleColors)
            : "background:var(--titlebar-bg);";
        var bar = new Div
        {
            Class = "titlebar",
            Style = $"position:relative;{barLayoutStyle}{bgStyle}",
            OnPointerDown = e =>
            {
                if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
                if (TitleBarBlankActionOverrideForTests is { } testBlankAction)
                {
                    testBlankAction(e.ClickCount >= 2);
                    return;
                }
                var win = BrowserWindow;
                if (win == null) return;
#if WINDOWS
                var isDouble = e.ClickCount >= 2;
#else
                var isDouble = MacWindowChromeBridge.TryIsCurrentMouseDoubleClick() ?? (e.ClickCount >= 2);
#endif
                if (isDouble)
                    win.ToggleMaximize();
                else
                    win.BeginDragMove();
            }
        };

        // Seamless full-width 2px bottom content join band spanning edge-to-edge under both tabs
        // and the title action buttons (zero protruding notch).
        if (hasWallpaper && _wallpaperFrame != null)
        {
            bar.Children.Add(new DrawingSurface
            {
                Key = "titlebar-wallpaper-band",
                Style = $"position:absolute;left:0;right:0;bottom:0;height:{ChromiumTabStripSurface.ContentBandHeight:0.#}px;pointer-events:none;z-index:1;",
                PaintVersion = _wallpaperRevision,
                Draw = DrawTitleBarWallpaperBand
            });
        }
        else
        {
            bar.Children.Add(new Div
            {
                Style = $"position:absolute;left:0;right:0;bottom:0;height:{ChromiumTabStripSurface.ContentBandHeight:0.#}px;background:var(--workspace-content-bg);pointer-events:none;z-index:1;"
            });
        }

        // Create GroupPresets & PaneLayout buttons once with single stable refs (never duplicated).
        var layoutActionIconSize = isWindows ? 14f : 15f;
        var layoutActionExtraClass = isWindows ? "win-caption-action" : null;
        var presetsBtn = GlobalControls.Button(
            null,
            ToggleGroupPresetsPopup,
            _showGroupPresetsPopup ? "secondary" : "ghost",
            iconPath: AppIcons.SquareMultiple,
            iconSize: layoutActionIconSize,
            title: "工作组预设",
            isIconOnly: true,
            extraClass: layoutActionExtraClass);
        presetsBtn.Ref = _presetsBtnRef;
        presetsBtn.OnPointerDown = e => e.StopPropagation();

        var paneLayoutBtn = GlobalControls.Button(
            null,
            TogglePaneLayoutPopup,
            _vm.IsMultiPane || _showPaneLayoutPopup ? "secondary" : "ghost",
            iconPath: AppIcons.SplitVertical,
            iconSize: layoutActionIconSize,
            title: "分屏布局",
            isIconOnly: true,
            extraClass: layoutActionExtraClass);
        paneLayoutBtn.Ref = _paneLayoutBtnRef;
        paneLayoutBtn.OnPointerDown = e => e.StopPropagation();

        if (isWindows)
        {
            const string winActionStyle =
                "width:32px;min-width:32px;height:32px;min-height:32px;margin:0 2px;padding:0;border-radius:5px;cursor:default;";
            presetsBtn.Style = winActionStyle;
            paneLayoutBtn.Style = winActionStyle;

            var leftActions = new Div
            {
                Class = "title-actions title-window-layout-actions",
                Style = "display:flex;flex-direction:row;align-items:center;gap:0;flex-shrink:0;position:relative;z-index:2;",
                OnPointerDown = e => e.StopPropagation()
            };
            leftActions.Attributes["name"] = "WindowLayoutActions";
            leftActions.Children.Add(presetsBtn);
            leftActions.Children.Add(paneLayoutBtn);

            var divider = new Div
            {
                Class = "title-window-layout-divider",
                Style = "width:1px;min-width:1px;height:16px;margin:0 10px 0 6px;background:var(--workspace-divider);flex-shrink:0;pointer-events:none;"
            };
            divider.Attributes["name"] = "WindowLayoutDivider";
            leftActions.Children.Add(divider);
            bar.Children.Add(leftActions);
        }
        else if (isMac)
        {
            bar.Children.Add(BuildTrafficLights(dark, vertical: false));
        }

        var tabItems = BuildTabItems();
        bar.Children.Add(new ChromiumTabStripSurface
        {
            Key = "tabs-main",
            Tabs = tabItems,
            Groups = BuildVmGroupInfos(),
            HasWallpaper = hasWallpaper,
            WallpaperRevision = _wallpaperRevision,
            WallpaperBitmap = hasWallpaper ? _wallpaperFrame?.Image.NativeBitmap : null,
            OnBind = v => _mountedTabStrip = v,
            OnSelect = SelectTabAt,
            OnClose = CloseTabAt,
            OnNewTab = OpenNewHomeTab,
            OnGroupToggleCollapse = gid => { if (FindVmGroup(gid) is { } g) { _vm.ToggleGroup(g); Invalidate(); } },
            OnGroupContextMenu = (gid, pos) => OpenTabGroupContextMenu(gid, pos),
            OnMoveStripItem = HandleTabStripMove,
            OnReorder = (from, to) =>
            {
                if (from >= 0 && from < _vm.Tabs.Count && to >= 0 && to < _vm.Tabs.Count && from != to)
                {
                    _vm.MoveTab(_vm.Tabs[from], to);
                    Invalidate();
                }
            },
            OnTabContextMenu = (tabIdx, pos) =>
            {
                if (tabIdx < 0 || tabIdx >= _vm.Tabs.Count) return;
                var tab = _vm.Tabs[tabIdx];
                var moveTargets = _vm.Groups
                    .Where(g => !ReferenceEquals(g, tab.Group))
                    .Select(g => (g.Name, (Action)(() => { _vm.MoveTabToGroup(tab, g); Invalidate(); })))
                    .ToList();
                var shortcuts = _services.GetService<IShortcutService>();
                var items = AwContextMenuBuilder.BuildTabMenu(
                    tabIdx,
                    _vm.Tabs.Count,
                    onNewTab: () => OpenTabToRight(tab),
                    onDuplicateTab: () => DuplicateTabAt(tabIdx),
                    onCloseTab: () => CloseTabAt(tabIdx),
                    onCloseOtherTabs: () => CloseOtherTabs(tabIdx),
                    onCloseTabsToRight: () => CloseTabsAround(tab, left: false),
                    onMoveToGroup: () => { _vm.CreateGroup([tab]); Invalidate(); },
                    onCloseTabsToLeft: () => CloseTabsAround(tab, left: true),
                    moveToGroupTargets: moveTargets,
                    onRemoveFromGroup: tab.Group != null ? () => { _vm.MoveTabToGroup(tab, null); Invalidate(); } : null,
                    onToggleVerticalTabs: () => SetVerticalTabs(!_useVerticalTabs),
                    verticalTabsEnabled: _useVerticalTabs,
                    shortcutDisplayResolver: shortcuts != null ? shortcuts.GetDisplay : null);
                ShowContextMenu(items, pos);
            }
        });

        // Match Views/MainWindow.axaml right cluster:
        // Windows keeps Update / Copilot / WindowsCaptionButtons on the right (GroupPresets & PaneLayout live on the left).
        // macOS preserves existing right order: Update, GroupPresets, PaneLayout, Copilot.
        var actions = new Div
        {
            Class = "title-actions",
            Style = isWindows
                ? "position:relative;z-index:2;"
                : $"position:relative;z-index:2;padding-bottom:{ChromiumTabStripSurface.ContentBandHeight:0.#}px;",
            OnPointerDown = e => e.StopPropagation()
        };
        if (!string.IsNullOrWhiteSpace(_availableUpdateVersion))
        {
            actions.Children.Add(GlobalControls.Button(
                LocalizationText.Get("updates.badge_button"),
                () => OpenSettingsTab("about"),
                "title-update-button",
                compact: true,
                iconPath: AppIcons.Download,
                iconSize: 13,
                title: LocalizationText.Get("updates.badge_tooltip", _availableUpdateVersion)));
        }
        if (!isWindows)
        {
            actions.Children.Add(presetsBtn);
            actions.Children.Add(paneLayoutBtn);
        }

        var copilotEnabled = CopilotEnabled;
        if (copilotEnabled)
        {
            actions.Children.Add(GlobalControls.Button(null, ToggleCopilot, _showCopilot ? "secondary" : "ghost", iconPath: AppIcons.Copilot, iconSize: 15, title: "Copilot", isIconOnly: true));
        }
        if (!isWindows || actions.Children.Count > 0)
            bar.Children.Add(actions);
        if (isWindows)
            bar.Children.Add(WindowsCaptionButtons.Build(BrowserWindow, dark));
        return bar;
    }

    private static string PageTitle(string page) => page switch
    {
        "Home" => LocalizationText.Get("工作台"),
        "Settings" => "设置",
        "Plugins" => "插件",
        "Disks" => "磁盘管理",
        "Network" => "网络",
        "Ai" => LocalizationText.Get("ui.196"),
        "Git" => "Git 仓库",
        _ => "文件"
    };

    private Node BuildSidebar(FileListViewModel fl, bool dark, bool hasWallpaper = false)
    {
        var sb = new Div
        {
            Class = "sidebar-surface",
            Style = hasWallpaper ? "background:var(--themed-card-glass-bg);backdrop-filter:blur(var(--themed-card-glass-blur));" : null
        };

        void Section(string title, Action? action = null)
        {
            var hdr = new Div { Class = "sidebar-section-header" };
            hdr.Children.Add(new Span(title));
            if (action != null)
                hdr.Children.Add(GlobalControls.Button(null, action, "ghost", iconPath: AppIcons.Settings, iconSize: 12, title: "磁盘管理", isIconOnly: true));
            sb.Children.Add(hdr);
        }

        void Item(string label, string icon, string? page = null, string? path = null, string? color = null, string? badge = null, Action? customClick = null)
        {
            var curPage = ActivePage;
            var active = (page != null && curPage == page)
                || (page == null && curPage == "Files" && path != null && string.Equals(fl.CurrentPath, path, StringComparison.Ordinal));
            var row = new Div
            {
                Class = active ? "sidebar-item active" : "sidebar-item",
                OnClick = _ =>
                {
                    if (customClick != null) customClick();
                    else if (page != null) OpenPageFromShell(page);
                    else if (path != null) NavigateTo(path);
                }
            };
            var iconColor = color ?? (active ? (dark ? "#60A5FA" : "#2463D4") : (dark ? "#9CA3AF" : "#64748B"));
            row.Children.Add(FluentIcon.Create(icon, 16, iconColor));
            row.Children.Add(new Span(label) { Style = "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
            if (!string.IsNullOrEmpty(badge))
                row.Children.Add(new Span(badge) { Class = "sidebar-badge" });
            sb.Children.Add(row);
        }

        Item(LocalizationText.Get("工作台"), AppIcons.Workbench, page: "Home", color: "#29C5F6");
        Item("智能搜索", AppIcons.Brain, page: "Ai", color: "#6366F1");
        Item("插件", AppIcons.PuzzlePiece, color: "#F97316",
            badge: fl.PluginSidebarItems.Count > 0 ? fl.PluginSidebarItems.Count.ToString() : null,
            customClick: () => OpenSettingsTab("plugins"));

        Section("常用");
        var home = RuntimePaths.HomeDirectory;
        Item("个人主目录", AppIcons.Home, path: home);
        Item("桌面", AppIcons.Desktop, path: Path.Combine(home, "Desktop"));
        Item("文稿", AppIcons.File, path: Path.Combine(home, "Documents"));
        Item("下载", AppIcons.Download, path: Path.Combine(home, "Downloads"));
        Item("应用程序", AppIcons.Apps, path: "/Applications");

        if (fl.PinnedFolders.Count > 0)
        {
            Section("已固定");
            foreach (var pin in fl.PinnedFolders.Take(12))
                Item(pin.DisplayName, AppIcons.Pin, path: pin.FolderPath);
        }

        if (fl.PluginSidebarItems.Count > 0)
        {
            Section("插件工作区");
            foreach (var pi in fl.PluginSidebarItems)
                Item(pi.Title, !string.IsNullOrEmpty(pi.IconData) ? pi.IconData : AppIcons.PuzzlePiece, color: "#F97316",
                    badge: pi.BadgeCount > 0 ? pi.BadgeCount.ToString() : null, customClick: () =>
                {
                    OpenPluginSurface(pi.PluginId, pi.SurfaceId);
                });
        }

        Section("位置", OpenDisksTab);
        if (fl.VisibleLocalDiskTreeItems.Count > 0)
        {
            foreach (var disk in fl.VisibleLocalDiskTreeItems)
                Item(disk.DisplayName, AppIcons.ExternalDrive, path: disk.Path);
        }
        else
        {
            Item("Macintosh HD", AppIcons.ExternalDrive, path: "/");
        }
        Item("网络", AppIcons.Network, page: "Network");

        return sb;
    }

    private Node BuildWorkspaceContent(
        ExplorerTabViewModel? tab,
        FileListViewModel fl,
        TabPageState tabState,
        bool dark,
        bool hasWallpaper = false,
        bool isMultiPane = false,
        bool isPaneActive = true,
        int paneIndex = 0,
        int layoutColumns = 1)
    {
        // Stable slot key mirrors legacy MainWindow._paneSlots: switching tabs reuses the
        // mounted chrome & FastFileListView instance and swaps only inner data/snapshots.
        var paneKey = $"slot-{paneIndex}";
        var tabIdAttr = tab != null ? tab.Id.ToString("N") : $"pane-{paneIndex}";
        void EnsurePaneActive()
        {
            if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
                ActivatePaneTab(tab);
        }

        // Single-pane workspace-surface has zero outer shadow, zero border, and border-radius:0
        // (matching Views/MainWindow.axaml & Assets/ComponentStyles.axaml).
        var pane = new Div
        {
            Key = $"workspace-pane:{paneKey}",
            Class = "workspace-surface",
            Style = "border-radius:0;box-shadow:none;border:none;background:transparent;overflow:visible;"
        };
        var activePage = tabState.Page;
        pane.Attributes["data-pane-tab-id"] = tabIdAttr;
        pane.Attributes["data-pane-path"] = fl.CurrentPath ?? string.Empty;
        pane.Attributes["data-pane-page"] = activePage;
        pane.Attributes["data-pane-active"] = isPaneActive ? "true" : "false";

        if (activePage != "Files")
        {
            tabState.MountedInfoPanelView = null;
            tabState.InfoPanelKey = null;
        }

        if (activePage == "Home")
        {
            pane.Children.Add(BuildHomeDashboardNode(fl, tab, paneKey));
            return pane;
        }
        if (activePage == "Settings")
        {
            pane.Children.Add(BuildSettingsViewNode(tab, tabState));
            return pane;
        }
        if (activePage == "Plugins")
        {
            pane.Children.Add(BuildSettingsViewNode(tab, tabState, "plugins"));
            return pane;
        }
        if (activePage == "Disks")
        {
            pane.Children.Add(new DiskManagementView(fl, p => NavigateToForTab(tab, p)) { Key = $"disks:{paneKey}" });
            return pane;
        }
        if (activePage == "PluginSurface")
        {
            pane.OnDrop = e =>
            {
                if (e.DefaultPrevented || e.IsPropagationStopped || tabState.PluginSurface == null)
                    return;
                EnsurePaneActive();
                var dropped = FileDragService.ExtractPaths(e.Data);
                if (dropped.Count > 0)
                    tabState.PluginSurface.AddTransientAuthorizedRoots(dropped.ToArray());
            };
            if (tabState.PluginSurface != null)
                pane.Children.Add(tabState.PluginSurface);
            else if (tabState.PluginSurfaceLoading)
                pane.Children.Add(BuildPlaceholderPage("正在启动插件工作区…", "Wasm 沙箱初始化与 A2UI v2 界面加载中", AppIcons.PuzzlePiece));
            else if (tabState.PluginSurfaceError != null)
                pane.Children.Add(BuildPlaceholderPage("插件启动失败", tabState.PluginSurfaceError, AppIcons.Warning));
            return pane;
        }
        if (activePage == "Network")
        {
            pane.Children.Add(new NetworkView(_services, p => NavigateToForTab(tab, p), fl) { Key = $"network:{paneKey}" });
            return pane;
        }
        if (activePage == "Ai")
        {
            var showAiResults = AiTextSearchChromeView.ShouldShowResults(fl);
            pane.Children.Add(new AiTextSearchChromeView(
                fl,
                onBeforeInteract: EnsurePaneActive,
                onStateChanged: PostInvalidateIfMounted)
            {
                Key = $"ai:{paneKey}",
                OnBind = view =>
                {
                    tabState.MountedAiTextSearchChrome = view;
                    if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                        _mountedAiTextSearchChrome = view;
                }
            });
            if (showAiResults)
            {
                pane.Children.Add(BuildFileContentRow(
                    tab,
                    fl,
                    tabState,
                    paneKey,
                    dark,
                    hasWallpaper,
                    isMultiPane,
                    isPaneActive,
                    allowInfoPanel: false,
                    EnsurePaneActive));
            }
            else
            {
                tabState.MountedInfoPanelView = null;
                tabState.InfoPanelKey = null;
            }
            pane.Children.Add(BuildWorkspaceStatusBar(tab, fl, tabState, paneKey, EnsurePaneActive));
            return pane;
        }
        if (activePage == "Git")
        {
            pane.Children.Add(new GitWorkspaceView(_services, fl.CurrentPath)
            {
                Key = $"git:{paneKey}",
                OnBind = view => tabState.GitView = view
            });
            return pane;
        }

        if (!tabState.ColumnLayoutSynced && fl.ColumnLayoutService is { } initialColSvc)
            SyncColumnsFromService(tabState, initialColSvc, syncShellFields: isPaneActive);

        var nav = new Div { Class = "nav-row", Style = "margin-top:4px;height:40px;min-height:40px;padding:0 12px;gap:8px;display:flex;flex-direction:row;align-items:center;" };
        var navCluster = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;" };
        navCluster.Children.Add(BuildNavButton(AppIcons.Back, "后退", fl.CanGoBack, dark, () =>
        {
            EnsurePaneActive();
            RunTask(fl.NavigateBackAsync());
        }));
        navCluster.Children.Add(BuildNavButton(AppIcons.Forward, "前进", fl.CanGoForward, dark, () =>
        {
            EnsurePaneActive();
            RunTask(fl.NavigateForwardAsync());
        }));
        navCluster.Children.Add(BuildNavButton(AppIcons.Up, "上级目录", true, dark, () =>
        {
            EnsurePaneActive();
            RunTask(fl.NavigateUpAsync());
        }));
        navCluster.Children.Add(BuildNavButton(AppIcons.Refresh, "刷新", true, dark, () =>
        {
            EnsurePaneActive();
            tabState.MountedFileListView?.InvalidateTreeCache();
            RunTask(fl.RefreshAsync());
        }));
        nav.Children.Add(navCluster);

        // Responsive breakpoint matching Controls/ResponsiveWorkspaceLayout.cs (CompactBreakpoint = 1180)
        const float navCompactBreakpoint = 1180f;
        var vpWidth = Root?.ViewportSize.Width ?? 0f;
        if (vpWidth <= 0f) vpWidth = 1280f;
        var effectivePaneWidth = isMultiPane && layoutColumns > 1
            ? vpWidth / layoutColumns
            : vpWidth;
        var isNavCompact = effectivePaneWidth < navCompactBreakpoint;
        var searchExpanded = isNavCompact && IsPageSearchExpanded(fl);

        if (!searchExpanded)
        {
            nav.Children.Add(new Div
            {
                Style = $"display:flex;flex-direction:row;align-items:center;flex:1 1 0%;min-width:{(isNavCompact ? 80 : 280)}px;margin:0 -4px;overflow:visible;",
                Children =
                {
                    new BreadcrumbBarView(fl, p => NavigateToForTab(tab, p))
                    {
                        Key = $"breadcrumb:{paneKey}:{_breadcrumbKeySeq}",
                        PathEditRequestSeq = isPaneActive ? _pathEditRequestSeq : 0,
                        OnBind = v =>
                        {
                            tabState.MountedBreadcrumbView = v;
                            if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                                _mountedBreadcrumbView = v;
                        },
                        OnBeforeOpenPopup = () =>
                        {
                            EnsurePaneActive();
                            CloseAllLightPopovers(except: "breadcrumb");
                            if (IsMounted) Dispatcher.UIThread.Post(SyncAllInfoPanelStates);
                        },
                        OnExternalTriggerClick = pos => TrySwitchLightPopoverAt(pos, exclude: "breadcrumb")
                    }
                }
            });
        }

        AddPageSearch(nav, fl, isNavCompact, dark);
        pane.Children.Add(nav);

        // 2. Full 1:1 FinderToolbarView (New, Cut/Copy/Paste/Delete/Home, Tags, 5-mode slider, Sort 2-col popover, Info icon, More Bento popover)
        var toolbar = new FinderToolbarView(fl)
        {
            Key = $"toolbar:{paneKey}",
            IsInfoPanelOpen = fl.ViewMode == ViewMode.Column ? fl.IsColumnInlinePreviewVisible : fl.IsInfoPanelVisible,
            IsRemoteEditVisible = fl.IsRemoteView,
            ForceOpenDropdown = isPaneActive ? _forceOpenToolbarDropdown : null,
            OnBind = v =>
            {
                tabState.MountedToolbarView = v;
                if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                    _mountedToolbarView = v;
            },
            OnBeforeOpenDropdown = () =>
            {
                EnsurePaneActive();
                CloseAllLightPopovers(except: "toolbar");
                if (IsMounted) Dispatcher.UIThread.Post(SyncAllInfoPanelStates);
            },
            OnExternalTriggerClick = pos => TrySwitchLightPopoverAt(pos, exclude: "toolbar"),
            OnToggleInfoPanel = () =>
            {
                EnsurePaneActive();
                fl.ToggleInfoPanel();
                Invalidate();
            },
            OnRemoteEditClick = () =>
            {
                EnsurePaneActive();
                var edits = _services.GetService<IRemoteFileEditService>();
                if (edits != null) AwRemoteEditDialog.Show(edits);
                else AwRemoteEditDialog.Show([]);
            },
            OnNavigateHome = () => NavigateToForTab(tab, VirtualPath.Home),
            OnNewFolder = () =>
            {
                EnsurePaneActive();
                RunTask(_fileOps.CreateFolderAsync(fl.ActiveOperationDirectory));
            },
            OnNewFile = ext =>
            {
                EnsurePaneActive();
                RunTask(_fileOps.CreateFileAsync(fl.ActiveOperationDirectory, ext));
            },
            OnCut = () =>
            {
                EnsurePaneActive();
                RunTask(_fileOps.CutSelectedAsync(GetEffectiveSelectionFor(fl, isActive: true)));
            },
            OnCopy = () =>
            {
                EnsurePaneActive();
                RunTask(_fileOps.CopySelectedAsync(GetEffectiveSelectionFor(fl, isActive: true)));
            },
            OnPaste = () =>
            {
                EnsurePaneActive();
                RunTask(_fileOps.PasteAsync(fl.ActiveOperationDirectory));
            },
            OnDelete = () =>
            {
                EnsurePaneActive();
                RunTask(_fileOps.DeleteSelectedAsync(GetEffectiveSelectionFor(fl, isActive: true)));
            },
            OnViewModeChanged = mode =>
            {
                EnsurePaneActive();
                fl.SetViewMode(mode);
                Invalidate();
            },
            OnBatchRename = () =>
            {
                EnsurePaneActive();
                OpenSelectedBatchRenameForOwner(fl);
            },
            OnManageCollections = () =>
            {
                EnsurePaneActive();
                CollectionManagerDialog.Show(_services.GetService<IFileTagService>(), () => Invalidate());
            },
            OnConnectServer = () => NavigateToForTab(tab, VirtualPath.Network),
            OnColumnToggled = (colName, visible) =>
            {
                EnsurePaneActive();
                if (fl.ColumnLayoutService is { } svc)
                {
                    SyncColumnsFromService(tabState, svc, syncShellFields: true);
                }
                else
                {
                    if (visible) tabState.HiddenColumns.Remove(colName);
                    else tabState.HiddenColumns.Add(colName);
                    if (ReferenceEquals(fl, _trackedFileList))
                    {
                        if (visible) _hiddenColumns.Remove(colName);
                        else _hiddenColumns.Add(colName);
                    }
                }
                Invalidate();
            }
        };
        pane.Children.Add(toolbar);

        if (fl.IsSearchMode) pane.Children.Add(BuildSearchSummary(fl));
        pane.Children.Add(BuildFileContentRow(
            tab,
            fl,
            tabState,
            paneKey,
            dark,
            hasWallpaper,
            isMultiPane,
            isPaneActive,
            allowInfoPanel: !fl.IsAiView,
            EnsurePaneActive));
        pane.Children.Add(BuildWorkspaceStatusBar(tab, fl, tabState, paneKey, EnsurePaneActive));
        return pane;
    }

    private Node BuildFileContentRow(
        ExplorerTabViewModel? tab,
        FileListViewModel fl,
        TabPageState tabState,
        string paneKey,
        bool dark,
        bool hasWallpaper,
        bool isMultiPane,
        bool isPaneActive,
        bool allowInfoPanel,
        Action ensurePaneActive)
    {
        void EnsurePaneActive() => ensurePaneActive();
        if (!tabState.ColumnLayoutSynced && fl.ColumnLayoutService is { } initialColSvc)
            SyncColumnsFromService(tabState, initialColSvc, syncShellFields: isPaneActive);

        var visible = GetVisibleEntries(fl, tabState);
        var paneEntriesVersion = tabState.EntriesCollectionVersion;
        var paneSelection = GetEffectiveSelectionFor(fl, isPaneActive);
        var paneSelectedPrimary = isPaneActive ? _selectedEntry : paneSelection.LastOrDefault();
        var paneSelectedPaths = SyncSelectedPathsSet(tabState, paneSelection);

        // 1:1 parity with Views/FileListView.axaml.cs:221-238:
        // File list sits inside a rounded floating card with WorkspacePanelCardShadow in BOTH
        // single-pane and multi-pane modes (except Gallery, whose own GalleryStage draws the card).
        var isGallery = fl.ViewMode == ViewMode.Gallery;
        var useCardFrame = !isGallery;
        var sidebarOpen = _showSidebar;
        var infoOpen = allowInfoPanel && fl.IsInfoPanelVisible && fl.ViewMode != ViewMode.Column;
        var cardLeft = sidebarOpen ? 4 : 8;
        var cardRight = infoOpen ? 6 : 4;
        var cardShadowHost = new Div
        {
            Style = useCardFrame
                ? $"flex:1;min-width:0;min-height:0;display:flex;flex-direction:column;position:relative;margin:4px {cardRight}px 0px {cardLeft}px;border-radius:10px;background:transparent;border:none;box-shadow:none;overflow:visible;"
                : "flex:1;min-width:0;min-height:0;display:flex;flex-direction:column;position:relative;margin:0;border-radius:0;background:transparent;border:none;box-shadow:none;overflow:visible;"
        };
        var cardRim = useCardFrame && dark ? "border:0.5px solid rgba(255,255,255,0.078);box-sizing:border-box;" : "border:none;";
        var cardRadius = useCardFrame ? "border-radius:10px;" : "border-radius:0;";
        var cardBg = hasWallpaper || isGallery ? "background:transparent;" : "background:var(--workspace-content-bg);";
        var cardOverflow = useCardFrame ? "overflow:hidden;" : "overflow:visible;";
        var card = new Div
        {
            Style = $"flex:1;min-height:0;display:flex;flex-direction:column;position:relative;z-index:1;{cardRadius}{cardBg}{cardRim}{cardOverflow}"
        };
        cardShadowHost.Children.Add(card);
        if (useCardFrame)
            cardShadowHost.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.WorkspacePanelCard, 10f, isDarkOverride: dark, zIndex: 2));

        var isListOrTree = fl.ViewMode is ViewMode.List or ViewMode.Tree;
        if (isListOrTree)
        {
            var header = new FileListHeaderView(fl)
            {
                Key = $"header:{paneKey}",
                Entries = visible,
                SortField = fl.SortField,
                SortAscending = fl.SortAscending,
                ColumnWidths = tabState.ColumnWidths,
                HiddenColumns = tabState.HiddenColumns,
                ColumnOrder = tabState.ColumnOrder,
                FloatingOverlay = true,
                OnBind = v =>
                {
                    tabState.MountedHeaderView = v;
                    if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                        _mountedHeaderView = v;
                },
                OnBeforeOpenPopup = () =>
                {
                    EnsurePaneActive();
                    CloseAllLightPopovers(except: "header");
                    if (IsMounted) Dispatcher.UIThread.Post(SyncAllInfoPanelStates);
                },
                OnExternalTriggerClick = pos => TrySwitchLightPopoverAt(pos, exclude: "header"),
                OnSortChanged = (field, asc) =>
                {
                    EnsurePaneActive();
                    fl.SetSort(field, asc);
                    Invalidate();
                },
                OnColumnWidthsChanged = widths =>
                {
                    EnsurePaneActive();
                    foreach (var kv in widths)
                    {
                        tabState.ColumnWidths[kv.Key] = kv.Value;
                        if (ReferenceEquals(fl, _trackedFileList))
                            _columnWidths[kv.Key] = kv.Value;
                    }
                    if (fl.ColumnLayoutService is { } svc)
                    {
                        _updatingColumnLayout = true;
                        try
                        {
                            foreach (var kv in widths)
                            {
                                if (Enum.TryParse<FileListColumn>(kv.Key, ignoreCase: true, out var col))
                                    svc.Preview(col, kv.Value);
                            }
                        }
                        finally { _updatingColumnLayout = false; }
                    }
                    Invalidate();
                },
                OnColumnWidthCommitted = colKey =>
                {
                    EnsurePaneActive();
                    if (fl.ColumnLayoutService is { } svc
                        && Enum.TryParse<FileListColumn>(colKey, ignoreCase: true, out var col))
                    {
                        svc.Commit(col);
                    }
                },
                OnColumnMoveRequested = (sourceKey, insertIndex) =>
                {
                    EnsurePaneActive();
                    if (fl.ColumnLayoutService is { } svc
                        && Enum.TryParse<FileListColumn>(sourceKey, ignoreCase: true, out var col))
                    {
                        svc.MoveColumn(col, insertIndex);
                        SyncColumnsFromService(tabState, svc, syncShellFields: true);
                    }
                    Invalidate();
                },
                OnColumnOrderChanged = nextOrder =>
                {
                    EnsurePaneActive();
                    var normalized = FileListHeaderView.NormalizeColumnOrder(nextOrder);
                    tabState.ColumnOrder = normalized;
                    if (ReferenceEquals(fl, _trackedFileList))
                        _columnOrder = normalized;
                    if (fl.ColumnLayoutService is { } svc)
                        svc.SetOrder(FileListHeaderView.ToServiceOrder(normalized));
                    Invalidate();
                },
                OnAutoFitColumn = key =>
                {
                    EnsurePaneActive();
                    AutoFitFileListColumns(fl, tabState, key);
                },
                OnHeaderContextMenu = pos =>
                {
                    EnsurePaneActive();
                    var columnKey = tabState.MountedHeaderView?.GetColumnAtPoint(pos);
                    ShowContextMenu(BuildColumnHeaderContextMenu(fl, tabState, columnKey), pos);
                }
            };
            card.Children.Add(header);
        }

        var host = new Div { Class = "file-list-container", Style = isGallery ? "flex:1;min-height:0;position:relative;overflow:visible;" : "flex:1;min-height:0;position:relative;overflow:hidden;" };
        var cutPaths = BuildCutPathsSet(fl, tabState);
        var isPaneFocused = !isMultiPane || isPaneActive;
        if (fl.ViewMode == ViewMode.Column)
        {
            fl.EnsureRootColumnInitialized();
            var colSelectedPaths = new HashSet<string>(fl.SelectedEntries.Select(e => e.FullPath), StringComparer.Ordinal);
            var colSelectedPrimary = fl.SelectedEntries.LastOrDefault() ?? paneSelectedPrimary;
            host.Children.Add(new MillerColumnsView
            {
                Key = $"miller:{paneKey}",
                Columns = fl.MillerColumns,
                ActiveColumnIndex = fl.ActiveColumnIndex,
                PeekingColumnIndex = fl.PeekingColumnIndex,
                SelectedEntry = colSelectedPrimary,
                SelectedPaths = colSelectedPaths,
                IsInlineDetailVisible = fl.IsColumnInlinePreviewVisible,
                IsPaneFocused = isPaneFocused,
                InlinePreviewLiveEnabled = ComputeInfoPanelLivePreviewEnabled(fl, isPaneActive),
                InlinePreviewOccluded = ComputeInfoPanelOccluded(),
                CanExpandEntry = entry => fl.CanExpandColumnEntry(entry),
                CutPaths = cutPaths,
                ThumbnailService = _thumbnails,
                Settings = _services.GetService<ISettingsService>(),
                TagService = _services.GetService<IFileTagService>(),
                MetadataService = _services.GetService<IMetadataService>(),
                OnFindPreviewPlugin = OpenPluginMarketSearch,
                OnSelectEntry = (colIndex, entry) =>
                {
                    EnsurePaneActive();
                    fl.SelectSingleColumnEntry(colIndex, entry);
                    SyncSelectionFromFileList(fl);
                    Invalidate();
                },
                OnOpenEntry = (_, entry) =>
                {
                    EnsurePaneActive();
                    if (fl.CanExpandColumnEntry(entry))
                        RunTask(fl.PromoteColumnFolderAsRootAsync(entry));
                    else
                        OpenEntryForTab(tab, entry);
                },
                OnBlankClick = colIndex =>
                {
                    EnsurePaneActive();
                    fl.FocusColumn(colIndex, trimRight: true, clearSelection: true);
                    SyncSelectionFromFileList(fl);
                    Invalidate();
                },
                OnContextMenu = (colIndex, entry, pos) =>
                {
                    EnsurePaneActive();
                    OpenColumnContextMenu(fl, colIndex, entry, pos);
                },
                OnRetryColumn = colIndex =>
                {
                    EnsurePaneActive();
                    RunTask(fl.RetryColumnDirectoryAsync(colIndex));
                },
                OnFoldedColumnClick = colIndex =>
                {
                    EnsurePaneActive();
                    fl.FocusAndRevealColumn(colIndex);
                    SyncSelectionFromFileList(fl);
                    Invalidate();
                },
                OnSpringLoad = (colIndex, folder) =>
                {
                    EnsurePaneActive();
                    if (fl.CanExpandColumnEntry(folder))
                        RunTask(fl.OpenColumnForFolderAsync(colIndex, folder));
                },
                OnDropFiles = (srcs, target, copy) =>
                {
                    EnsurePaneActive();
                    FileDragService.DispatchFileDrop(srcs, target, copy);
                },
                OnMoveFocusLeft = () =>
                {
                    EnsurePaneActive();
                    if (fl.MoveColumnFocusLeft())
                    {
                        SyncSelectionFromFileList(fl);
                        Invalidate();
                    }
                },
                OnMoveFocusRight = () =>
                {
                    EnsurePaneActive();
                    if (fl.MoveColumnFocusRight())
                    {
                        SyncSelectionFromFileList(fl);
                        Invalidate();
                    }
                },
                OnSelectRowIndex = (colIndex, rowIndex, extend) =>
                {
                    EnsurePaneActive();
                    HandleColumnVerticalSelect(fl, colIndex, rowIndex, extend);
                },
                OnPreview = entry =>
                {
                    if (entry != null)
                    {
                        EnsurePaneActive();
                        SetSingleSelection(fl, entry);
                        SetSuperPreviewOpen(true);
                    }
                },
                PendingRenamePath = isPaneActive ? _pendingRenamePath : null,
                IsReadOnly = fl.IsBrowseOnly,
                IsArchiveView = fl.IsArchiveView,
                OnRename = entry =>
                {
                    EnsurePaneActive();
                    BeginRenameForEntry(fl, entry);
                },
                OnRenameCancelled = () => CancelPaneInlineRename(fl),
                OnRenameCommitted = (entry, newName) => CommitPaneInlineRename(fl, entry, newName),
                OnAccessDenied = (deniedPath, ex) => HandleDirectoryAccessDenied(deniedPath, ex, () => fl.RefreshAsync()),
                OnBind = v =>
                {
                    tabState.MountedMillerView = v;
                    if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                        _mountedMillerView = v;
                }
            });
        }
        else if (fl.ViewMode == ViewMode.Gallery)
        {
            var gallerySelectedEntries = fl.SelectedEntries.Count == 0
                ? Array.Empty<FileSystemEntry>()
                : fl.SelectedEntries.ToArray();
            var galleryAnchorPath = fl.SelectionAnchorPath;
            var gallerySelectedEntry = gallerySelectedEntries.FirstOrDefault(e =>
                    string.Equals(e.FullPath, galleryAnchorPath, StringComparison.Ordinal))
                ?? gallerySelectedEntries.LastOrDefault();
            host.Children.Add(new FileGalleryView
            {
                Key = $"gallery:{paneKey}",
                Settings = _shellSettings,
                Typography = _services.GetService<ITypographyService>(),
                Entries = visible,
                EntriesVersion = paneEntriesVersion,
                CurrentDirectoryPath = fl.CurrentPath,
                IsDirectoryLoading = fl.IsDirectoryLoading,
                SelectedEntry = gallerySelectedEntry,
                SelectedEntries = gallerySelectedEntries,
                SelectionAnchorPath = galleryAnchorPath,
                CutPaths = cutPaths,
                ThumbnailService = _thumbnails,
                IsSidebarOpen = sidebarOpen,
                IsInfoPanelOpen = infoOpen,
                OnSelect = entry =>
                {
                    EnsurePaneActive();
                    SetSingleSelection(fl, entry);
                    Invalidate();
                },
                OnSyncSelection = entry =>
                {
                    if (entry == null || fl.ViewMode != ViewMode.Gallery || fl.IsDirectoryLoading)
                        return;
                    var currentVisible = GetVisibleEntries(fl, tabState);
                    var resolved = currentVisible.FirstOrDefault(e =>
                        string.Equals(e.FullPath, entry.FullPath, StringComparison.Ordinal));
                    if (resolved == null)
                        return;

                    var isTracked = ReferenceEquals(fl, _trackedFileList);
                    var currentSelection = fl.SelectedEntries;
                    if (currentSelection.Count == 1
                        && string.Equals(currentSelection[0].FullPath, resolved.FullPath, StringComparison.Ordinal))
                    {
                        if (isTracked && !string.Equals(_selectedEntry?.FullPath, resolved.FullPath, StringComparison.Ordinal))
                        {
                            SyncSelectionFromFileList(fl);
                            _keyboardFocusPath = fl.SelectionAnchorPath ?? resolved.FullPath;
                            if (IsMounted) Invalidate();
                        }
                        return;
                    }
                    if (currentSelection.Count > 1)
                    {
                        var preferred = currentSelection.FirstOrDefault(e =>
                                string.Equals(e.FullPath, fl.SelectionAnchorPath, StringComparison.Ordinal))
                            ?? currentSelection[^1];
                        if (preferred != null
                            && currentVisible.Any(e => string.Equals(e.FullPath, preferred.FullPath, StringComparison.Ordinal))
                            && currentSelection.Count(e => currentVisible.Any(v => string.Equals(v.FullPath, e.FullPath, StringComparison.Ordinal))) > 1)
                            return;
                    }

                    if (isTracked)
                        _syncingSelectionToFileList = true;
                    try
                    {
                        fl.SelectEntry(resolved);
                        if (isTracked)
                        {
                            SyncSelectionFromFileList(fl);
                            _keyboardFocusPath = fl.SelectionAnchorPath ?? resolved.FullPath;
                        }
                    }
                    finally
                    {
                        if (isTracked)
                            _syncingSelectionToFileList = false;
                    }
                    if (IsMounted)
                        Invalidate();
                },
                OnOpen = entry =>
                {
                    EnsurePaneActive();
                    RunTask(fl.OpenEntryAsync(entry));
                },
                OnToggleInfoPanel = () =>
                {
                    EnsurePaneActive();
                    fl.ToggleInfoPanel();
                    Invalidate();
                },
                OnDelete = entry =>
                {
                    EnsurePaneActive();
                    RunTask(_fileOps.DeleteSelectedAsync([entry]));
                },
                OnCopyPath = entry =>
                {
                    EnsurePaneActive();
                    RunTask(CopyPathsWithFeedbackAsync(fl, [entry]));
                },
                OnExtract = entry =>
                {
                    EnsurePaneActive();
                    fl.ExtractToNamedFolder(entry);
                },
                OnPreview = entry =>
                {
                    if (entry != null)
                    {
                        EnsurePaneActive();
                        SetSingleSelection(fl, entry);
                        SetSuperPreviewOpen(true);
                    }
                },
                OnDropFiles = (srcs, target, copy) =>
                {
                    EnsurePaneActive();
                    FileDragService.DispatchFileDrop(srcs, target, copy);
                },
                OnRequestExit = () =>
                {
                    EnsurePaneActive();
                    fl.SetViewMode(ViewMode.Grid);
                    Invalidate();
                },
                OnBind = v =>
                {
                    tabState.MountedGalleryView = v;
                    if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                        _mountedGalleryView = v;
                }
            });
        }
        else
        {
            var pendingRestore = tabState.PendingScrollRestore;
            if (pendingRestore is { RestoreSavedViewport: false, TargetEntryPath: null }
                && paneSelectedPrimary != null)
            {
                pendingRestore = pendingRestore with
                {
                    TargetEntryPath = paneSelectedPrimary.FullPath,
                    TargetEntryName = paneSelectedPrimary.Name
                };
            }
            host.Children.Add(new FastFileListView
            {
                Key = $"fl:{paneKey}",
                Entries = visible,
                EntriesVersion = paneEntriesVersion,
                Mode = fl.ViewMode,
                CurrentDirectoryPath = fl.CurrentPath,
                SuppressScrollResetOnDirChange = (isPaneActive && _suppressScrollResetForNextDirChange)
                    || fl.ScrollBehaviorAfterLoad is FileListViewModel.ScrollMode.RestoreNavigation or FileListViewModel.ScrollMode.ScrollToSelected,
                PendingScrollRestore = pendingRestore,
                PendingTabSnapshot = tabState.FileListSnapshot,
                TabSwitchToken = tabState.TabSwitchToken,
                OnTabSnapshotApplied = token =>
                {
                    if (tabState.TabSwitchToken == token)
                        tabState.FileListSnapshot = null;
                },
                IsPaneFocused = isPaneFocused,
                CutPaths = cutPaths,
                HiddenColumns = tabState.HiddenColumns,
                ColumnWidths = tabState.ColumnWidths,
                ColumnOrder = tabState.ColumnOrder,
                IsArchiveView = fl.IsArchiveView,
                TopInset = isListOrTree ? FileListHeaderView.ListTopInset : 0f,
                GridLayoutStyle = fl.GridLayoutStyle,
                GridDensity = fl.GridDensity,
                ThumbnailZoomSize = fl.GridThumbnailSize,
                GroupField = fl.GroupField,
                SortPriority = fl.SortPriority,
                HideDotFiles = fl.HideDotFiles,
                HideDotFolders = fl.HideDotFolders,
                HideSystemFiles = fl.HideSystemFiles,
                SelectedPath = paneSelectedPrimary?.FullPath,
                SelectedPaths = paneSelectedPaths,
                SelectionAnchorPath = fl.SelectionAnchorPath,
                KeyboardFocusPath = isPaneActive ? _keyboardFocusPath : (fl.SelectionAnchorPath ?? paneSelectedPrimary?.FullPath),
                PendingRenamePath = isPaneActive ? _pendingRenamePath : null,
                ThumbnailService = _thumbnails,
                ForcedHoverIndex = isPaneActive ? _forcedHoverIndex : null,
                ForceExpandHoveredFolder = isPaneActive && _forceExpandHoveredFolder,
                OnSelect = (entry, multi) =>
                {
                    EnsurePaneActive();
                    if (!multi)
                    {
                        tabState.PendingFastListFocusEntry = null;
                        SetSingleSelection(fl, entry);
                    }
                    else
                    {
                        tabState.PendingFastListFocusEntry = entry;
                        if (ReferenceEquals(fl, _trackedFileList))
                        {
                            _keyboardFocusPath = entry.FullPath;
                            if (fl.IsEntrySelected(entry))
                                _selectedEntry = entry;
                        }
                    }
                    Invalidate();
                },
                OnSelectionChangedWithAnchor = (entries, anchorPath) =>
                {
                    EnsurePaneActive();
                    ApplyFastListSelectionChanged(fl, tabState, entries, anchorPath, hasExplicitAnchor: true);
                },
                OnSelectionChanged = entries =>
                {
                    EnsurePaneActive();
                    ApplyFastListSelectionChanged(fl, tabState, entries, explicitAnchorPath: null, hasExplicitAnchor: false);
                },
                OnPreview = entry =>
                {
                    if (entry != null)
                    {
                        EnsurePaneActive();
                        SetSingleSelection(fl, entry);
                        SetSuperPreviewOpen(true);
                    }
                },
                OnRename = entry =>
                {
                    EnsurePaneActive();
                    BeginRenameForEntry(fl, entry);
                },
                OnRenameCancelled = () => CancelPaneInlineRename(fl),
                OnRenameCommitted = (entry, newName) => CommitPaneInlineRename(fl, entry, newName),
                OnOpen = entry => OpenEntryForTab(tab, entry),
                OnDropFiles = (srcs, target, copy) =>
                {
                    EnsurePaneActive();
                    FileDragService.DispatchFileDrop(srcs, target, copy);
                },
                OnContextMenu = (entry, pos) =>
                {
                    EnsurePaneActive();
                    OpenEntryContextMenu(fl, entry, pos);
                },
                OnAccessDenied = (deniedPath, ex) => HandleDirectoryAccessDenied(deniedPath, ex, () => fl.RefreshAsync()),
                OnBind = v =>
                {
                    if (v != null) tabState.MountedFileListView = v;
                    else if (tabState.MountedFileListView is { IsMounted: false }) tabState.MountedFileListView = null;
                    if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                    {
                        if (v != null) _mountedFileListView = v;
                        else if (_mountedFileListView is { IsMounted: false }) _mountedFileListView = null;
                    }
                }
            });
        }
        var isCurrentDirAccessDenied = visible.Count == 0
            && !string.IsNullOrWhiteSpace(fl.ReadErrorMessage)
            && DirectoryPermissionCoordinator.IsAccessDenied(null, fl.ReadErrorMessage);
        if (isCurrentDirAccessDenied)
        {
            var deniedPath = DirectoryPermissionCoordinator.ExtractDeniedPath(null, fl.ReadErrorMessage) ?? fl.CurrentPath;
            var bannerOverlay = new Div
            {
                Key = $"permission-banner-overlay:{paneKey}",
                Style = "position:absolute;inset:0;display:flex;align-items:center;justify-content:center;padding:24px;z-index:12;background:var(--workspace-content-bg);",
                Children =
                {
                    DirectoryPermissionCoordinator.CreateInlinePermissionBanner(
                        deniedPath,
                        fl.ReadErrorMessage,
                        onRetry: () =>
                        {
                            EnsurePaneActive();
                            _autoPromptedDeniedPaths.Remove(deniedPath);
                            RunTask(fl.RefreshAsync());
                        },
                        onPickFolder: () =>
                        {
                            EnsurePaneActive();
                            _autoPromptedDeniedPaths.Remove(deniedPath);
                            HandleDirectoryAccessDenied(deniedPath, null, () => fl.RefreshAsync());
                        })
                }
            };
            host.Children.Add(bannerOverlay);
        }
        else if (visible.Count == 0 && !fl.IsLoading && !fl.IsHibernated && !fl.IsWakingFromHibernation)
        {
            var readFailed = !string.IsNullOrWhiteSpace(fl.ReadErrorMessage) && !fl.IsSearchMode;
            var searchFailed = fl.IsSearchMode && fl.StatusText.StartsWith(LocalizationText.Get("搜索失败:"), StringComparison.Ordinal);
            var disconnected = fl.IsRemoteView && fl.StatusText == LocalizationText.Get("服务器未连接");
            if (readFailed || searchFailed || disconnected || fl.HasFileListFilters || fl.IsSearchMode || fl.IsTagView)
            {
                var label = readFailed ? "无法读取此位置" : searchFailed ? "无法完成搜索" : disconnected ? "未连接" : fl.HasFileListFilters || fl.IsSearchMode ? "未找到匹配的文件" : "此标签下暂无文件";
                var hint = readFailed ? fl.ReadErrorMessage : searchFailed ? fl.StatusText : disconnected ? LocalizationText.Get("请从侧栏或“连接远程服务器”入口连接")
                    : fl.HasFileListFilters ? LocalizationText.Get("试试减少筛选条件，或清除筛选查看全部文件。")
                    : fl.IsSearchMode ? $"“{fl.SearchQuery}”\n{fl.SearchScopeSummary}" : !fl.IsBrowseOnly ? LocalizationText.Get("拖入或粘贴文件以添加标签，原文件位置保持不变。") : string.Empty;
                var empty = new Div { Key = $"file-empty-state:{paneKey}", Style = "position:absolute;inset:0;display:flex;flex-direction:column;align-items:center;justify-content:center;padding:24px;gap:10px;z-index:10;background:var(--workspace-content-bg);text-align:center;" };
                empty.Children.Add(new Span(LocalizationText.Get(label)) { Style = "font-size:14px;font-weight:500;color:var(--text-secondary);" });
                if (!string.IsNullOrWhiteSpace(hint)) empty.Children.Add(new Span(hint) { Style = "font-size:12px;color:var(--text-muted);white-space:pre-wrap;" });
                if (fl.HasFileListFilters && !readFailed && !searchFailed && !disconnected)
                    empty.Children.Add(GlobalControls.Button(LocalizationText.Get("ui.088"), () => { EnsurePaneActive(); fl.ClearFileListFilters(); Invalidate(); }, "secondary", compact: true));
                if (fl.IsSearchMode) empty.Children.Add(GlobalControls.Button(LocalizationText.Get("清除搜索"), () => { EnsurePaneActive(); RunTask(fl.ExitSearchAsync()); }, "secondary", compact: true));
                if (readFailed) empty.Children.Add(GlobalControls.Button(LocalizationText.Get("重试"), () => { EnsurePaneActive(); RunTask(fl.RefreshAsync()); }, "secondary", compact: true));
                host.Children.Add(empty);
            }
        }
        card.Children.Add(host);
        // Horizontal content row keeps InfoPanel strictly BELOW NavigationRow and FinderToolbarView.
        var contentRow = new Div
        {
            Style = "flex:1;min-width:0;min-height:0;display:flex;flex-direction:row;overflow:visible;"
        };
        contentRow.Children.Add(cardShadowHost);
        if (infoOpen)
        {
            var infoEntry = paneSelection.Count == 1 ? paneSelectedPrimary : null;
            var infoKey = $"info:{paneKey}:{hasWallpaper}:{dark}";
            var livePreviewEnabled = ComputeInfoPanelLivePreviewEnabled(fl, isPaneActive);
            var infoOccluded = ComputeInfoPanelOccluded();
            var infoNode = new InfoPanelView(
                infoEntry,
                _services.GetService<IFileTagService>(),
                _services.GetService<IMetadataService>(),
                () =>
                {
                    EnsurePaneActive();
                    fl.IsInfoPanelVisible = false;
                    Invalidate();
                },
                onFindPreviewPlugin: OpenPluginMarketSearch)
            {
                Key = infoKey
            };
            infoNode.SetLivePreviewEnabled(livePreviewEnabled);
            infoNode.SetOccluded(infoOccluded);

            if (tabState.MountedInfoPanelView is { IsMounted: true } mountedInfo
                && string.Equals(tabState.InfoPanelKey, infoKey, StringComparison.Ordinal))
            {
                mountedInfo.SetLivePreviewEnabled(livePreviewEnabled);
                mountedInfo.SetOccluded(infoOccluded);
            }
            else
            {
                tabState.MountedInfoPanelView = infoNode;
                tabState.InfoPanelKey = infoKey;
            }
            contentRow.Children.Add(infoNode);
        }
        else
        {
            tabState.MountedInfoPanelView = null;
            tabState.InfoPanelKey = null;
        }
        return contentRow;
    }

    private Node BuildWorkspaceStatusBar(
        ExplorerTabViewModel? tab,
        FileListViewModel fl,
        TabPageState tabState,
        string paneKey,
        Action ensurePaneActive)
    {
        void EnsurePaneActive() => ensurePaneActive();

        // 4. Borderless 1:1 WorkspaceStatusBarView (NO engine watermark!)
        return new WorkspaceStatusBarView(fl, _services.GetService<IBackgroundTaskManager>(), () =>
        {
            EnsurePaneActive();
            if (_showTaskOverlay)
            {
                _showTaskOverlay = false;
            }
            else
            {
                CloseAllLightPopovers(except: "task");
                _showTaskOverlay = true;
            }
            Invalidate();
        })
        {
            Key = $"statusbar:{paneKey}",
            OnBind = v =>
            {
                tabState.MountedStatusBarView = v;
                if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                    _mountedStatusBarView = v;
            },
            OnBeforeOpenPopup = () =>
            {
                EnsurePaneActive();
                CloseAllLightPopovers(except: "statusbar");
                if (IsMounted) Dispatcher.UIThread.Post(SyncAllInfoPanelStates);
            },
            OnExternalTriggerClick = pos => TrySwitchLightPopoverAt(pos, exclude: "statusbar"),
            GridLayoutStyle = fl.GridLayoutStyle,
            GridDensity = fl.GridDensity,
            ThumbnailZoomSize = fl.GridThumbnailSize,
            OnGridLayoutChanged = style =>
            {
                EnsurePaneActive();
                fl.SetGridLayoutStyle(style);
                Invalidate();
            },
            OnGridDensityChanged = density =>
            {
                EnsurePaneActive();
                fl.SetGridDensity(density);
                Invalidate();
            },
            OnThumbnailZoomPreview = zoom =>
            {
                EnsurePaneActive();
                fl.PreviewGridThumbnailSize(zoom);
                Invalidate();
            },
            OnThumbnailZoomChanged = zoom =>
            {
                EnsurePaneActive();
                fl.CommitGridThumbnailSize(zoom);
                Invalidate();
            }
        };
    }

    private List<ContextMenuEntry> BuildTabContextMenu(int tabIdx)
    {
        var items = new List<ContextMenuEntry>
        {
            new("新建页签", AppIcons.Plus, OpenNewHomeTab, Shortcut: "⌘T"),
            new("复制页签", null, () => DuplicateTabAt(tabIdx)),
            ContextMenuEntry.Separator(),
            new("关闭页签", AppIcons.Close, () => CloseTabAt(tabIdx), IsDisabled: _vm.Tabs.Count <= 1, Shortcut: "⌘W"),
            new("关闭其他页签", null, () => CloseOtherTabs(tabIdx), IsDisabled: _vm.Tabs.Count <= 1)
        };
        return items;
    }

    private List<ContextMenuEntry> BuildSidebarContextMenu(string kind, string pathOrId)
    {
        var items = new List<ContextMenuEntry>();
        if (kind is "pin" or "folder" or "mount")
        {
            items.Add(new("在新页签中打开", AppIcons.Plus, () =>
            {
                if (string.IsNullOrEmpty(pathOrId)) OpenNewHomeTab();
                else OpenPathInNewTab(pathOrId);
            }));
            items.Add(new("在终端中打开", AppIcons.Terminal, () =>
            {
                var t = _services.GetService<IApplicationLauncherService>()?.OpenInTerminalAsync(pathOrId);
                if (t != null) GC.KeepAlive(t);
            }));
            if (kind == "pin")
            {
                items.Add(ContextMenuEntry.Separator());
                items.Add(new("取消固定", AppIcons.Pin, () =>
                {
                    var pinSvc = _services.GetService<IPinnedFolderService>();
                    if (pinSvc != null)
                    {
                        var t = pinSvc.UnpinAsync(pathOrId);
                        GC.KeepAlive(t);
                    }
                }, IsDanger: true));
            }
        }
        return items;
    }

    private sealed record FaceInlineRenameAttempt(FileListViewModel Owner, string Path, FileSystemEntry Entry);
    private FaceInlineRenameAttempt? _faceInlineRename;

    private void BeginRenameForEntry(FileListViewModel owner, FileSystemEntry entry)
    {
        if (owner.IsDisposed || owner.IsBrowseOnly || owner.IsArchiveView || !ReferenceEquals(ActiveList, owner)) return;
        if (entry.IsVirtual)
        {
            if (!AwAiFaceRenameDialog.TryValidateFaceClusterEntry(entry, out _, out var path)) return;
            if (_faceInlineRename is { } current && ReferenceEquals(current.Owner, owner)
                && string.Equals(current.Entry.FullPath, path, StringComparison.Ordinal)
                && string.Equals(current.Path, owner.CurrentPath, StringComparison.Ordinal)) return;
            var snapshot = owner.Entries.FirstOrDefault(e => ReferenceEquals(e, entry))
                ?? owner.Entries.FirstOrDefault(e => string.Equals(e.FullPath, path, StringComparison.Ordinal)
                    && AwAiFaceRenameDialog.TryValidateFaceClusterEntry(e, out _, out _));
            if (snapshot == null || !TryUseFeature(PremiumFeature.AiClassification)) return;
            _faceInlineRename = new(owner, owner.CurrentPath, snapshot);
            if (owner.ViewMode == ViewMode.Gallery) owner.SetViewMode(ViewMode.Grid);
        }
        else
        {
            _faceInlineRename = null;
        }
        _pendingRenamePath = entry.FullPath;
        Invalidate();
    }

    private void CancelPaneInlineRename(FileListViewModel owner)
    {
        if (_faceInlineRename is { } attempt && ReferenceEquals(attempt.Owner, owner))
            _faceInlineRename = null;
        if (!ReferenceEquals(ActiveList, owner)) return;
        _pendingRenamePath = null;
        Invalidate();
    }

    private void CommitPaneInlineRename(FileListViewModel owner, FileSystemEntry entry, string newName)
    {
        if (entry.IsVirtual)
        {
            var attempt = _faceInlineRename;
            if (attempt == null || !ReferenceEquals(attempt.Owner, owner)
                || !ReferenceEquals(ActiveList, owner)
                || !ReferenceEquals(attempt.Entry, entry)
                || !string.Equals(owner.CurrentPath, attempt.Path, StringComparison.Ordinal)) return;
            _faceInlineRename = null;
            _pendingRenamePath = null;
            Invalidate();
            RunTask(AwAiFaceRenameDialog.CommitInlineAsync(owner, attempt.Path, attempt.Entry, newName));
            return;
        }
        if (!ReferenceEquals(ActiveList, owner)) return;
        _pendingRenamePath = null;
        RunTask(_fileOps.RenameEntryAsync(entry, newName));
    }

    private void OnFileListRenameRequested(FileSystemEntry entry)
    {
        var owner = _trackedFileList;
        if (owner == null) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(ActiveList, owner)) BeginRenameForEntry(owner, entry);
        });
    }

    private void OnColumnLayoutChanged(object? sender, EventArgs e)
    {
        if (_updatingColumnLayout || sender is not FileListColumnLayoutService svc) return;
        SyncColumnsFromService(svc);
        Dispatcher.UIThread.Post(Invalidate);
    }

    private void SyncColumnsFromService(FileListColumnLayoutService? svc)
    {
        if (svc == null) return;
        var activeTab = _vm.SelectedTab;
        if (activeTab != null && ReferenceEquals(activeTab.FileList.ColumnLayoutService, svc))
        {
            SyncColumnsFromService(GetOrCreateTabState(activeTab), svc, syncShellFields: true);
            return;
        }
        _columnOrder = FileListHeaderView.FromServiceOrder(svc.ColumnOrder);
        _columnWidths["Name"] = svc.PreferredWidths.Name;
        _columnWidths["Modified"] = svc.PreferredWidths.Modified;
        _columnWidths["Size"] = svc.PreferredWidths.Size;
        _columnWidths["Type"] = svc.PreferredWidths.Type;
        _columnWidths["Created"] = svc.PreferredWidths.Created;
        _columnWidths["Extension"] = svc.PreferredWidths.Extension;
        _hiddenColumns.Clear();
        foreach (var col in FileListColumnLayoutService.Columns)
        {
            if (col != FileListColumn.Name && !svc.IsVisible(col))
                _hiddenColumns.Add(col.ToString());
        }
    }

    private void SyncColumnsFromService(TabPageState tabState, FileListColumnLayoutService? svc, bool syncShellFields)
    {
        if (svc == null) return;
        tabState.ColumnOrder = FileListHeaderView.FromServiceOrder(svc.ColumnOrder);
        tabState.ColumnWidths["Name"] = svc.PreferredWidths.Name;
        tabState.ColumnWidths["Modified"] = svc.PreferredWidths.Modified;
        tabState.ColumnWidths["Size"] = svc.PreferredWidths.Size;
        tabState.ColumnWidths["Type"] = svc.PreferredWidths.Type;
        tabState.ColumnWidths["Created"] = svc.PreferredWidths.Created;
        tabState.ColumnWidths["Extension"] = svc.PreferredWidths.Extension;
        tabState.HiddenColumns.Clear();
        foreach (var col in FileListColumnLayoutService.Columns)
        {
            if (col != FileListColumn.Name && !svc.IsVisible(col))
                tabState.HiddenColumns.Add(col.ToString());
        }
        tabState.ColumnLayoutSynced = true;

        if (!syncShellFields) return;
        _columnOrder = tabState.ColumnOrder;
        foreach (var kv in tabState.ColumnWidths) _columnWidths[kv.Key] = kv.Value;
        _hiddenColumns.Clear();
        foreach (var hidden in tabState.HiddenColumns) _hiddenColumns.Add(hidden);
    }

    private void AutoFitFileListColumns(FileListViewModel fl, TabPageState state, string? key)
    {
        if (state.MountedFileListView is not { } list || fl.ColumnLayoutService is not { } service) return;
        foreach (var column in FileListColumnLayoutService.Columns)
        {
            if (!service.IsVisible(column) || (key != null && !string.Equals(key, column.ToString(), StringComparison.OrdinalIgnoreCase))) continue;
            service.SetWidth(column, list.MeasureAutoFitColumnWidth(column, list.MeasureHeaderMinWidth(column)));
        }
        SyncColumnsFromService(state, service, syncShellFields: ReferenceEquals(fl, _trackedFileList));
        Invalidate();
    }

    private List<ContextMenuEntry> BuildColumnHeaderContextMenu(FileListViewModel fl, TabPageState? tabState = null, string? targetColumn = null)
    {
        var cols = new (FileListColumn Col, string Key, string Label)[]
        {
            (FileListColumn.Modified, "Modified", "修改日期"),
            (FileListColumn.Size, "Size", "大小"),
            (FileListColumn.Type, "Type", "种类"),
            (FileListColumn.Created, "Created", "创建时间"),
            (FileListColumn.Extension, "Extension", "扩展名")
        };
        var state = tabState ?? ActiveTabState;
        var svc = fl.ColumnLayoutService;
        var items = new List<ContextMenuEntry>();
        foreach (var (col, key, label) in cols)
        {
            var isVisible = svc != null
                ? svc.IsVisible(col)
                : !FileListHeaderView.IsColumnHidden(key, state.HiddenColumns);
            items.Add(new(label, null, () =>
            {
                if (svc != null)
                {
                    svc.SetVisible(col, !isVisible);
                    SyncColumnsFromService(state, svc, syncShellFields: ReferenceEquals(fl, _trackedFileList));
                }
                else
                {
                    if (isVisible) state.HiddenColumns.Add(key);
                    else state.HiddenColumns.Remove(key);
                    if (ReferenceEquals(fl, _trackedFileList))
                    {
                        if (isVisible) _hiddenColumns.Add(key);
                        else _hiddenColumns.Remove(key);
                    }
                }
                Invalidate();
            }, IsChecked: isVisible));
        }
        items.Add(ContextMenuEntry.Separator());
        if (targetColumn != null)
            items.Add(new(LocalizationText.Get("自动调整此列宽度"), null, () => AutoFitFileListColumns(fl, state, targetColumn), IsDisabled: svc == null));
        items.Add(new(LocalizationText.Get("自动调整所有列宽度"), null, () => AutoFitFileListColumns(fl, state, null), IsDisabled: svc == null));
        items.Add(new("恢复默认列布局", null, () =>
        {
            if (svc != null)
            {
                svc.ResetAllLayout();
                SyncColumnsFromService(state, svc, syncShellFields: ReferenceEquals(fl, _trackedFileList));
            }
            else
            {
                state.ColumnOrder = FileListHeaderView.OrderedColumnKeys.ToArray();
                state.HiddenColumns.Clear();
                foreach (var k in FileListHeaderView.DefaultHiddenColumns) state.HiddenColumns.Add(k);
                state.ColumnWidths.Clear();
                foreach (var kv in FileListHeaderView.DefaultColumnWidths) state.ColumnWidths[kv.Key] = kv.Value;
                if (ReferenceEquals(fl, _trackedFileList))
                {
                    _columnOrder = state.ColumnOrder;
                    _hiddenColumns.Clear();
                    foreach (var k in FileListHeaderView.DefaultHiddenColumns) _hiddenColumns.Add(k);
                    _columnWidths.Clear();
                    foreach (var kv in FileListHeaderView.DefaultColumnWidths) _columnWidths[kv.Key] = kv.Value;
                }
            }
            Invalidate();
        }));
        return items;
    }

    private Node BuildHomePage(FileListViewModel fl)
    {
        var page = new Div { Class = "home-grid" };
        page.Children.Add(new Span("首页") { Style = "font-size:20px;font-weight:600;color:var(--text-primary);" });

        var quick = new Div { Class = "home-card-surface" };
        quick.Children.Add(new Span("常用目录") { Style = "font-size:13px;font-weight:600;color:var(--text-secondary);" });
        var row = new Div { Style = "display:flex;flex-direction:row;gap:10px;flex-wrap:wrap;" };
        var home = RuntimePaths.HomeDirectory;
        foreach (var (name, p) in new[] { ("桌面", Path.Combine(home, "Desktop")), ("文稿", Path.Combine(home, "Documents")), ("下载", Path.Combine(home, "Downloads")), ("应用程序", "/Applications") })
            row.Children.Add(GlobalControls.Button(name, () => NavigateTo(p), "secondary", iconPath: AppIcons.Folder));
        quick.Children.Add(row);
        page.Children.Add(quick);

        var statusCard = new Div { Class = "home-card-surface" };
        statusCard.Children.Add(new Span("运行状态") { Style = "font-size:13px;font-weight:600;color:var(--text-secondary);" });
        statusCard.Children.Add(GlobalControls.InfoFieldRow("UI 引擎", "AwAUI 0.3.32 (Metal GPU)"));
        statusCard.Children.Add(GlobalControls.InfoFieldRow("底层 C# 复用", "Models / ViewModels / Indexing / Services / Plugins"));
        statusCard.Children.Add(GlobalControls.InfoFieldRow("插件兼容性", "API v4 / A2UI v2 / Wasm"));
        page.Children.Add(statusCard);
        return page;
    }

    private Node BuildSettingsPage(FileListViewModel fl, bool dark)
    {
        var page = new Div { Class = "home-grid", Style = "max-width:780px;" };
        page.Children.Add(new Span("设置") { Style = "font-size:20px;font-weight:600;color:var(--text-primary);" });
        page.Children.Add(GlobalControls.SettingsGroup(
            GlobalControls.SettingsRow("深色模式", GlobalControls.CompactToggleSwitch(dark, on =>
                _services.GetRequiredService<IThemeService>().SetThemeMode(on ? "dark" : "light")),
                "切换浅色 / 深色视觉主题"),
            GlobalControls.SettingsRow("默认视图", GlobalControls.SegmentedBar(
                [(ViewMode.List, "列表", null, null), (ViewMode.Grid, "网格", null, null), (ViewMode.Column, "分栏", null, null)],
                fl.ViewMode, m => { fl.SetViewMode(m); Invalidate(); })),
            GlobalControls.SettingsRow("返回文件浏览器", GlobalControls.Button("返回", () => CloseOrExitSettingsTab(_vm.SelectedTab, ActiveTabState), "secondary", compact: true))
        ));
        return page;
    }

    private void CloseOrExitSettingsTab(ExplorerTabViewModel? tab, TabPageState tabState)
    {
        if (tab != null && _vm.Tabs.Count > 1 && tabState.Page == "Settings")
        {
            var idx = _vm.Tabs.IndexOf(tab);
            if (idx >= 0) { CloseTabAt(idx); return; }
        }
        tabState.Page = tab?.FileList.IsHomePage == true ? "Home" : "Files";
        Invalidate();
    }

    private Node BuildSettingsViewNode(ExplorerTabViewModel? tab, TabPageState tabState, string? sectionOverride = null, bool persistSection = true)
    {
        var fl = tab?.FileList ?? ActiveList;
        var tabKey = tab != null ? tab.Id.ToString() : "default";
        return new AwSettingsView(
            fl,
            _services,
            () => CloseOrExitSettingsTab(tab, tabState),
            (pid, sid) => OpenPluginSurface(pid, sid),
            initialSection: sectionOverride ?? tabState.SettingsSection,
            onToggleVerticalTabs: SetVerticalTabs,
            onSectionChanged: persistSection ? s => tabState.SettingsSection = s : null,
            initialPluginSubTab: persistSection ? tabState.SettingsPluginSubTab : null,
            initialMarketKeyword: persistSection ? tabState.SettingsMarketKeyword : null,
            settingsRequestSeq: persistSection ? tabState.SettingsRequestSeq : 0)
        {
            Key = persistSection ? $"settings:{tabKey}" : $"settings-pane:{tabKey}",
            OnManageCollections = () => CollectionManagerDialog.Show(_services.GetService<IFileTagService>(), () => Invalidate()),
            OnOpenLocalSendReceive = () => AwLocalSendListeningDialog.Show(_services.GetService<ILocalSendService>()),
            OnOpenPrivacyPolicy = () => AwConsentDialogs.ShowPrivacyPolicyDialog(),
            OnOpenDatabaseOptimization = () => AwConsentDialogs.ShowDatabaseOptimizationDialog(_services),
            FolderSizeDirectoryProvider = () => tabState.SettingsFolderSizeDirectory,
            OnUpdateAvailable = ver => { _availableUpdateVersion = ver; Invalidate(); }
        };
    }

    private Node BuildHomeDashboardNode(FileListViewModel fl, ExplorerTabViewModel? tab = null, string? paneKey = null)
    {
        return new HomeDashboardView(
            fl,
            _services,
            p => NavigateToForTab(tab, p),
            page => OpenPageFromShellForTab(tab, page))
        {
            Key = paneKey != null ? $"home:{paneKey}" : null,
            OnBind = v =>
            {
                if (tab != null)
                    GetOrCreateTabState(tab).MountedHomeView = v;
                if (tab == null || ReferenceEquals(tab, _vm.SelectedTab))
                    _mountedHomeView = v;
            },
            OnBeforeOpenPopup = () =>
            {
                if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
                    ActivatePaneTab(tab);
                CloseAllLightPopovers(except: "home");
            },
            OnExternalTriggerClick = pos => TrySwitchLightPopoverAt(pos, exclude: "home"),
            OnApplyPreset = preset => RunOpenGroupPreset(preset),
            OnManageCollections = () =>
            {
                if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
                    ActivatePaneTab(tab);
                CollectionManagerDialog.Show(_services.GetService<IFileTagService>(), () => Invalidate());
            },
            OnOpenEntry = (path, isDir) => OpenPathOrArchiveForTab(tab, path, isDir),
            OnOpenInNewTab = path => CreateAndAddTab(path: path, select: true, openHome: false, bindAndInvalidate: true),
            OnPreviewEntry = path =>
            {
                if (tab != null && !ReferenceEquals(tab, _vm.SelectedTab))
                    ActivatePaneTab(tab);
                OpenSuperPreviewForHomePath(path);
            }
        };
    }

    private void OpenSuperPreviewForHomePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var isDir = Directory.Exists(path);
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = path;
        long size = 0;
        DateTime lastMod = default;
        if (!isDir)
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists)
                {
                    size = fi.Length;
                    lastMod = fi.LastWriteTime;
                }
            }
            catch { }
        }
        var entry = new FileSystemEntry
        {
            Name = name,
            FullPath = path,
            IsDirectory = isDir,
            Size = size,
            LastModified = lastMod,
            Extension = isDir ? string.Empty : Path.GetExtension(name),
            IconKey = isDir ? "folder" : FileIconResolver.ResolveIconKey(Path.GetExtension(name), name)
        };
        if (TryInterceptCloudPreview(entry)) return;
        _selectedEntry = entry;
        _selectedEntries.Clear();
        _selectedEntries.Add(entry);
        _showSuperPreview = true;
        Invalidate();
    }

    private void RunTask(Task? task)
    {
        if (task == null) return;
        _ = ObserveTaskAsync(task);
    }

    private static async Task CopyPathsWithFeedbackAsync(
        FileListViewModel fl, IReadOnlyCollection<FileSystemEntry> entries)
    {
        try
        {
            if (!await fl.CopyPathAsync(entries).ConfigureAwait(false))
                return;
            ToastManager.Show(entries.Count > 1 ? $"已复制 {entries.Count} 条路径" : "已复制完整路径", "success");
        }
        catch (Exception ex)
        {
            ToastManager.Show($"复制失败：{ex.Message}", "error");
        }
    }

    private static async Task ObserveTaskAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Dispatcher.UIThread.Post(() => ToastManager.Show(ex.Message, "error")); }
    }

    private IReadOnlyList<FileSystemEntry> GetEffectiveSelection()
        => _selectedEntries.Count > 0 ? _selectedEntries : (_selectedEntry != null ? [_selectedEntry] : []);

    private IReadOnlyList<FileSystemEntry> GetEffectiveSelectionFor(FileListViewModel fl, bool isActive)
    {
        if (isActive && ReferenceEquals(fl, _trackedFileList))
            return GetEffectiveSelection();
        return fl.SelectedEntries;
    }

    private void OnMillerColumnsChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            SyncSelectionFromFileList(ActiveList);
            Invalidate();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                SyncSelectionFromFileList(ActiveList);
                Invalidate();
            });
        }
    }

    private void SyncSelectionFromFileList(FileListViewModel fl)
    {
        _selectedEntries.Clear();
        foreach (var e in fl.SelectedEntries)
            _selectedEntries.Add(e);
        _selectedEntry = fl.SelectedEntries.LastOrDefault();
    }

    private void HandleColumnVerticalSelect(FileListViewModel fl, int colIndex, int rowIndex, bool extend)
    {
        var entries = fl.GetEntriesForColumn(colIndex);
        if (rowIndex < 0 || rowIndex >= entries.Count) return;
        var entry = entries[rowIndex];
        if (extend && fl.ActiveColumnIndex == colIndex && fl.SelectedEntries.Count > 0)
        {
            var anchor = fl.SelectedEntries[0];
            var anchorIdx = -1;
            for (var i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].FullPath, anchor.FullPath, StringComparison.Ordinal))
                {
                    anchorIdx = i;
                    break;
                }
            }
            if (anchorIdx >= 0)
            {
                var start = Math.Min(anchorIdx, rowIndex);
                var end = Math.Max(anchorIdx, rowIndex);
                var sel = new List<FileSystemEntry>(end - start + 1);
                for (var i = start; i <= end; i++) sel.Add(entries[i]);
                fl.SelectColumnEntries(colIndex, sel, entry, debounceFolderExpand: false);
                SyncSelectionFromFileList(fl);
                Invalidate();
                return;
            }
        }
        fl.SelectSingleColumnEntry(colIndex, entry, debounceFolderExpand: true);
        SyncSelectionFromFileList(fl);
        Invalidate();
    }

    private void OpenColumnContextMenu(FileListViewModel fl, int colIndex, FileSystemEntry? entry, global::AwAUI.Point pos)
    {
        if (colIndex < 0 || colIndex >= fl.MillerColumns.Count)
            return;
        if (entry != null)
        {
            if (fl.ActiveColumnIndex != colIndex || !fl.IsEntrySelected(entry))
            {
                fl.SelectSingleColumnEntry(colIndex, entry);
                SyncSelectionFromFileList(fl);
            }
        }
        else
        {
            fl.FocusColumn(colIndex, trimRight: false, clearSelection: true);
            SyncSelectionFromFileList(fl);
        }
        OpenEntryContextMenu(fl, entry, pos);
    }

    private void OnMillerColumnFocusRequested(int columnIndex)
    {
        _ = columnIndex;
        void Sync()
        {
            if (!IsMounted || _trackedFileList is not { } fl) return;
            SyncSelectionFromFileList(fl);
            Invalidate();
        }
        if (Dispatcher.UIThread.CheckAccess()) Sync();
        else Dispatcher.UIThread.Post(Sync);
    }

    private void OnFileListSelectedEntriesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_syncingSelectionToFileList) return;
        void Sync()
        {
            if (_syncingSelectionToFileList || !IsMounted || _trackedFileList is not { } fl) return;
            SyncSelectionFromFileList(fl);
            _keyboardFocusPath = fl.SelectionAnchorPath ?? _selectedEntry?.FullPath;
            Invalidate();
        }
        if (Dispatcher.UIThread.CheckAccess()) Sync();
        else Dispatcher.UIThread.Post(Sync);
    }

    private void OnCaptureNavigationAnchorRequested()
    {
        var fl = _trackedFileList;
        if (fl == null || _mountedFileListView is not { IsMounted: true } listView)
            return;
        if (fl.ViewMode is ViewMode.Column or ViewMode.Gallery)
            return;

        var scrollOffsetY = (double)listView.ScrollOffsetY;
        var selected = fl.SelectedEntries.FirstOrDefault() ?? _selectedEntry;
        double? viewportY = selected != null && listView.TryGetEntryViewportY(selected.FullPath, out var vy)
            ? vy + 4d
            : null;
        fl.SaveCurrentNavigationAnchor(viewportY, scrollOffsetY);
    }

    private void OnScrollToSelectionRequested()
    {
        var owner = _trackedFileList;
        if (owner == null) return;
        void Run()
        {
            if (!ReferenceEquals(owner, _trackedFileList) || !IsMounted) return;
            var ownerTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, owner));
            if (ownerTab != null)
            {
                SyncTabPageFromFileList(ownerTab);
                if (!owner.IsHomePage && !owner.IsSettingsPage && !owner.IsDiskManagementPage
                    && !owner.IsNetworkPage && !owner.IsGitWorkspacePage && !owner.IsAiView
                    && !owner.IsPluginPage && !string.IsNullOrEmpty(owner.CurrentPath))
                {
                    var state = GetOrCreateTabState(ownerTab);
                    if (state.Page != "Files")
                    {
                        state.Page = "Files";
                        state.HasReachedVirtualPath = false;
                    }
                }
            }

            SyncSelectionFromFileList(owner);
            var first = owner.SelectedEntries.FirstOrDefault();
            if (first == null)
            {
                Invalidate();
                return;
            }

            _keyboardFocusPath = first.FullPath;
            Invalidate();
            if (owner.ViewMode is ViewMode.Column or ViewMode.Gallery)
                return;

            var restoreSavedViewport = owner.ScrollBehaviorAfterLoad == FileListViewModel.ScrollMode.RestoreNavigation;
            QueueScrollRestore(owner, restoreSavedViewport, owner.CurrentPath, _entriesCollectionVersion);
        }

        if (Dispatcher.UIThread.CheckAccess()) Run();
        else Dispatcher.UIThread.Post(Run);
    }

    private void ApplyScrollBehaviorAfterLoad(
        FileListViewModel owner,
        FileListViewModel.ScrollMode mode,
        float preservedOffset,
        string? expectedDir,
        int expectedEntriesVersion)
    {
        switch (mode)
        {
            case FileListViewModel.ScrollMode.RestoreNavigation:
            case FileListViewModel.ScrollMode.ScrollToSelected:
                QueueScrollRestore(owner, mode == FileListViewModel.ScrollMode.RestoreNavigation, expectedDir, expectedEntriesVersion);
                break;
            case FileListViewModel.ScrollMode.PreservePosition:
                ClearPendingScrollRestore(owner);
                QueuePreserveScrollOffset(owner, preservedOffset, expectedDir, expectedEntriesVersion);
                break;
            default:
            {
                ClearPendingScrollRestore(owner);
                var version = ++_scrollRestoreVersion;
                Dispatcher.UIThread.Post(() =>
                {
                    if (version != _scrollRestoreVersion || !ReferenceEquals(owner, _trackedFileList) || !IsMounted) return;
                    _mountedFileListView?.ScrollToOffset(0f);
                }, DispatcherPriority.Loaded);
                break;
            }
        }
    }

    private void ClearPendingScrollRestore(FileListViewModel owner, int? expectedToken = null)
    {
        var ownerTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, owner));
        var ownerState = ownerTab != null ? GetOrCreateTabState(ownerTab) : _fallbackTabState;
        if (expectedToken == null || ownerState.PendingScrollRestore?.Token == expectedToken.Value)
            ownerState.PendingScrollRestore = null;
    }

    private enum ScrollRestoreResult
    {
        Pending,
        Aligned,
        NoAnchor,
        Cancelled
    }

    private void QueueScrollRestore(
        FileListViewModel owner,
        bool restoreSavedViewport,
        string? expectedDir,
        int expectedEntriesVersion)
    {
        var version = ++_scrollRestoreVersion;
        var ownerTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, owner));
        var ownerState = ownerTab != null ? GetOrCreateTabState(ownerTab) : _fallbackTabState;
        var selected = owner.SelectedEntries.FirstOrDefault();
        if (!restoreSavedViewport && owner.SelectedEntries.Count > 1)
        {
            selected = owner.SelectedEntries.FirstOrDefault(entry =>
                string.Equals(entry.FullPath, owner.SelectionAnchorPath, StringComparison.Ordinal)) ?? selected;
        }
        var targetPath = restoreSavedViewport
            ? owner.RestoredNavigationAnchorPath ?? selected?.FullPath
            : selected?.FullPath;
        var targetName = restoreSavedViewport
            ? owner.RestoredNavigationAnchorName ?? selected?.Name
            : selected?.Name;
        var preferredViewportY = restoreSavedViewport && owner.RestoredNavigationAnchorViewportY is { } vy
            ? (float)(vy - 4d)
            : (float?)null;
        var savedOffsetY = restoreSavedViewport && owner.RestoredNavigationScrollOffsetY is { } savedOffset
            ? (float)savedOffset
            : (float?)null;
        ownerState.PendingScrollRestore = new FastFileListView.ScrollRestoreRequest(
            version,
            expectedDir,
            expectedEntriesVersion,
            restoreSavedViewport,
            savedOffsetY,
            targetPath,
            targetName,
            preferredViewportY);
        _ = RestoreSelectedEntryPositionAsync(owner, version, restoreSavedViewport, expectedDir, expectedEntriesVersion);
    }

    private async Task RestoreSelectedEntryPositionAsync(
        FileListViewModel owner,
        int version,
        bool restoreSavedViewport,
        string? expectedDir,
        int expectedEntriesVersion)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var result = await Dispatcher.UIThread.InvokeAsync(
                () => TryRestoreSelectedEntryPosition(owner, version, restoreSavedViewport, expectedDir, expectedEntriesVersion),
                DispatcherPriority.Background);

            if (result == ScrollRestoreResult.Cancelled)
                return;

            if (result is ScrollRestoreResult.NoAnchor or ScrollRestoreResult.Aligned)
            {
                await Dispatcher.UIThread.InvokeAsync(
                    () => CompleteScrollRestore(owner, version),
                    DispatcherPriority.Background);
                return;
            }

            await Task.Delay(16).ConfigureAwait(false);
        }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            TryRestoreSelectedEntryPosition(owner, version, restoreSavedViewport, expectedDir, expectedEntriesVersion, requireAdoptedVersion: false);
            CompleteScrollRestore(owner, version);
        }, DispatcherPriority.Background);
    }

    private ScrollRestoreResult TryRestoreSelectedEntryPosition(
        FileListViewModel owner,
        int version,
        bool restoreSavedViewport,
        string? expectedDir,
        int expectedEntriesVersion,
        bool requireAdoptedVersion = true)
    {
        if (version != _scrollRestoreVersion || !ReferenceEquals(owner, _trackedFileList) || !IsMounted)
            return ScrollRestoreResult.Cancelled;
        if (owner.ViewMode is ViewMode.Column or ViewMode.Gallery)
            return ScrollRestoreResult.NoAnchor;
        if (_mountedFileListView is not { IsMounted: true } listView || listView.ViewportHeight <= 1f)
            return ScrollRestoreResult.Pending;
        if (requireAdoptedVersion && !listView.HasAdoptedDirectory(expectedDir, expectedEntriesVersion))
            return ScrollRestoreResult.Pending;

        SyncSelectionFromFileList(owner);
        if (listView.HasAppliedScrollRestore(version))
        {
            var restoredSelected = owner.SelectedEntries.FirstOrDefault();
            if (restoredSelected != null)
            {
                _keyboardFocusPath = restoredSelected.FullPath;
                listView.KeyboardFocusPath = restoredSelected.FullPath;
            }
            return ScrollRestoreResult.Aligned;
        }
        if (restoreSavedViewport && owner.RestoredNavigationScrollOffsetY is { } savedOffset)
            listView.ScrollToOffset((float)savedOffset);

        var selected = owner.SelectedEntries.FirstOrDefault();
        if (selected == null)
        {
            listView.MarkScrollRestoreApplied(version);
            return ScrollRestoreResult.NoAnchor;
        }
        if (!restoreSavedViewport && owner.SelectedEntries.Count > 1)
        {
            selected = owner.SelectedEntries.FirstOrDefault(entry =>
                string.Equals(entry.FullPath, owner.SelectionAnchorPath, StringComparison.Ordinal)) ?? selected;
        }

        _keyboardFocusPath = selected.FullPath;
        listView.KeyboardFocusPath = selected.FullPath;
        var y = restoreSavedViewport ? owner.RestoredNavigationAnchorViewportY : null;
        var aligned = listView.ScrollToEntry(selected.FullPath, y.HasValue ? (float)(y.Value - 4d) : null);
        if (aligned)
            listView.MarkScrollRestoreApplied(version);
        return aligned ? ScrollRestoreResult.Aligned : ScrollRestoreResult.NoAnchor;
    }

    private void CompleteScrollRestore(FileListViewModel owner, int version)
    {
        if (version != _scrollRestoreVersion || !ReferenceEquals(owner, _trackedFileList))
            return;
        owner.ScrollBehaviorAfterLoad = FileListViewModel.ScrollMode.PreservePosition;
        ClearPendingScrollRestore(owner, version);
    }

    private void QueuePreserveScrollOffset(
        FileListViewModel owner,
        float preservedOffset,
        string? expectedDir,
        int expectedEntriesVersion)
    {
        var version = ++_scrollRestoreVersion;
        _ = PreserveScrollOffsetAsync(owner, version, preservedOffset, expectedDir, expectedEntriesVersion);
    }

    private async Task PreserveScrollOffsetAsync(
        FileListViewModel owner,
        int version,
        float preservedOffset,
        string? expectedDir,
        int expectedEntriesVersion)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var done = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (version != _scrollRestoreVersion || !ReferenceEquals(owner, _trackedFileList) || !IsMounted)
                    return true;
                if (owner.ViewMode is ViewMode.Column or ViewMode.Gallery)
                    return true;
                if (_mountedFileListView is not { IsMounted: true } listView || listView.ViewportHeight <= 1f)
                    return false;
                if (!listView.HasAdoptedDirectory(expectedDir, expectedEntriesVersion))
                    return false;
                listView.ScrollToOffset(preservedOffset);
                return true;
            }, DispatcherPriority.Background);
            if (done) return;
            await Task.Delay(16).ConfigureAwait(false);
        }
    }

    private static FileSystemEntry? ResolveValidFastListEntryByPath(
        IReadOnlyList<FileSystemEntry> selectedEntries,
        IReadOnlyList<FileSystemEntry> currentVisible,
        FileListViewModel fl,
        TabPageState tabState,
        string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        for (var i = 0; i < selectedEntries.Count; i++)
        {
            if (string.Equals(selectedEntries[i].FullPath, path, StringComparison.Ordinal))
                return selectedEntries[i];
        }
        for (var i = 0; i < currentVisible.Count; i++)
        {
            if (string.Equals(currentVisible[i].FullPath, path, StringComparison.Ordinal))
                return currentVisible[i];
        }
        if (fl.ViewMode == ViewMode.Tree)
        {
            var selectable = fl.GetSelectableEntries();
            for (var i = 0; i < selectable.Count; i++)
            {
                if (string.Equals(selectable[i].FullPath, path, StringComparison.Ordinal))
                    return selectable[i];
            }
            if (tabState.MountedFileListView?.FindValidEntryByPath(path) is { } mountedTreeEntry)
                return mountedTreeEntry;
        }
        return null;
    }

    private void ApplyFastListSelectionChanged(
        FileListViewModel fl,
        TabPageState tabState,
        IReadOnlyList<FileSystemEntry> entries,
        string? explicitAnchorPath,
        bool hasExplicitAnchor)
    {
        var clickedFocus = tabState.PendingFastListFocusEntry;
        tabState.PendingFastListFocusEntry = null;

        var currentVisible = GetVisibleEntries(fl, tabState);
        var isTracked = ReferenceEquals(fl, _trackedFileList);

        FileSystemEntry? resolvedAnchor = null;
        if (entries.Count > 0)
        {
            if (hasExplicitAnchor)
            {
                resolvedAnchor = ResolveValidFastListEntryByPath(entries, currentVisible, fl, tabState, explicitAnchorPath);
                if (resolvedAnchor == null && !string.IsNullOrEmpty(fl.SelectionAnchorPath))
                    resolvedAnchor = ResolveValidFastListEntryByPath(entries, currentVisible, fl, tabState, fl.SelectionAnchorPath);
                resolvedAnchor ??= entries[0];
            }
            else
            {
                if (clickedFocus != null)
                    resolvedAnchor = ResolveValidFastListEntryByPath(entries, currentVisible, fl, tabState, clickedFocus.FullPath);
                if (entries.Count > 1)
                {
                    if (resolvedAnchor == null && !string.IsNullOrEmpty(fl.SelectionAnchorPath))
                        resolvedAnchor = ResolveValidFastListEntryByPath(entries, currentVisible, fl, tabState, fl.SelectionAnchorPath);
                    if (resolvedAnchor == null && isTracked && _selectedEntry != null)
                        resolvedAnchor = entries.FirstOrDefault(e =>
                            string.Equals(e.FullPath, _selectedEntry.FullPath, StringComparison.Ordinal));
                }
                resolvedAnchor ??= entries[0];
            }
        }

        if (isTracked)
            _syncingSelectionToFileList = true;
        try
        {
            if (entries.Count == 0)
            {
                fl.SetSelection([], null);
            }
            else if (entries.Count == 1
                && (resolvedAnchor == null
                    || string.Equals(resolvedAnchor.FullPath, entries[0].FullPath, StringComparison.Ordinal)))
            {
                fl.SelectEntry(entries[0]);
            }
            else
            {
                fl.SetSelection(entries, resolvedAnchor);
            }

            if (isTracked)
            {
                SyncSelectionFromFileList(fl);
                if (entries.Count == 0)
                {
                    _selectedEntry = null;
                    _keyboardFocusPath = null;
                }
                else
                {
                    var validFocus = clickedFocus != null
                        ? ResolveValidFastListEntryByPath(entries, currentVisible, fl, tabState, clickedFocus.FullPath)
                        : null;
                    var selectedFocus = validFocus != null
                        ? entries.FirstOrDefault(e => string.Equals(e.FullPath, validFocus.FullPath, StringComparison.Ordinal))
                        : null;
                    var selectedAnchor = resolvedAnchor != null
                        ? entries.FirstOrDefault(e => string.Equals(e.FullPath, resolvedAnchor.FullPath, StringComparison.Ordinal))
                        : null;

                    _selectedEntry = selectedFocus ?? selectedAnchor ?? _selectedEntry;
                    _keyboardFocusPath = validFocus?.FullPath ?? fl.SelectionAnchorPath ?? _selectedEntry?.FullPath;
                }
            }
        }
        finally
        {
            if (isTracked)
                _syncingSelectionToFileList = false;
        }
        Invalidate();
    }

    internal void SetSingleSelection(FileListViewModel fl, FileSystemEntry? entry)
    {
        var ownerTab = _vm.Tabs.FirstOrDefault(t => ReferenceEquals(t.FileList, fl));
        if (ownerTab != null && _tabStates.TryGetValue(ownerTab, out var ownerState))
            ownerState.PendingFastListFocusEntry = null;
        else if (ReferenceEquals(fl, _trackedFileList))
            _fallbackTabState.PendingFastListFocusEntry = null;

        var isTracked = ReferenceEquals(fl, _trackedFileList);
        if (isTracked)
            _syncingSelectionToFileList = true;
        try
        {
            if (entry != null)
                fl.SelectEntry(entry);
            else
                fl.SetSelection([], null);

            if (isTracked)
            {
                SyncSelectionFromFileList(fl);
                _keyboardFocusPath = fl.SelectionAnchorPath ?? entry?.FullPath;
            }
        }
        finally
        {
            if (isTracked)
                _syncingSelectionToFileList = false;
        }
    }

    // Keep the gesture-specific archive preference separate from the menu and keyboard commands.
    private void OpenEntry(FileSystemEntry entry)
    {
        var list = ActiveList;
        if (list.SelectedEntries.Count > 1 && list.IsEntrySelected(entry))
        {
            RunTask(list.OpenEntriesAsync(list.SelectedEntries.ToList()));
            return;
        }

        if (list.TryExtractOnArchiveDoubleClick(entry)) return;
        if (entry.IsDirectory) SetSingleSelection(list, entry);
        if (entry.IsFolder) NavigateTo(entry.FullPath);
        else RunTask(list.OpenEntryAsync(entry));
    }

    private void OpenPathInNewTab(string path)
    {
        if (string.Equals(path, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase))
        {
            OpenSettingsTab();
            return;
        }
        if (string.Equals(path, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase))
        {
            OpenDisksTab();
            return;
        }
        if (VirtualPath.TryParsePluginPath(path, out var pluginId, out var surfaceId))
        {
            OpenPluginSurface(pluginId, surfaceId);
            return;
        }
        if (AiPathHelper.IsAiPath(path))
        {
            NavigateToAiPath(path, forceNewTab: true);
            return;
        }
        CreateAndAddTab(path: path, select: true, openHome: string.IsNullOrEmpty(path) || VirtualPath.IsHomePath(path));
    }

    private void DuplicateTabAt(int tabIdx)
    {
        if (tabIdx < 0 || tabIdx >= _vm.Tabs.Count) return;
        var sourceTab = _vm.Tabs[tabIdx];
        var sourceState = GetOrCreateTabState(sourceTab);
        switch (sourceState.Page)
        {
            case "Settings":
                OpenSettingsTab();
                return;
            case "Disks":
                OpenDisksTab();
                return;
            case "PluginSurface" when !string.IsNullOrEmpty(sourceState.PluginId) && !string.IsNullOrEmpty(sourceState.SurfaceId):
                OpenPluginSurface(sourceState.PluginId, sourceState.SurfaceId);
                return;
            case "Network":
                OpenPathInNewTab(VirtualPath.Network);
                return;
            case "Git":
                OpenPathInNewTab(VirtualPath.Git);
                return;
            case "Ai":
            {
                var sourcePath = sourceTab.FileList.CurrentPath;
                var aiPath = !string.IsNullOrEmpty(sourcePath) && AiPathHelper.IsAiPath(sourcePath)
                    ? sourcePath
                    : AiPathHelper.GetTopLevelPath(AiSearchView.ToAiViewMode(sourceState.AiInitialMode));
                NavigateToAiPath(aiPath, forceNewTab: true);
                return;
            }
            case "Home":
                OpenNewHomeTab();
                return;
            default:
                OpenPathInNewTab(sourceTab.FileList.CurrentPath);
                return;
        }
    }

    private void CloseOtherTabs(int tabIdx)
    {
        if (tabIdx < 0 || tabIdx >= _vm.Tabs.Count || _vm.Tabs.Count <= 1) return;
        var keep = _vm.Tabs[tabIdx];
        _vm.SelectedTab = keep;
        RequestCloseTabs(_vm.Tabs.Where(t => !ReferenceEquals(t, keep)).ToArray());
        BindActiveFileList(keep.FileList);
        SyncTabPageFromFileList(keep);
        Invalidate();
    }

    private void OpenTabToRight(ExplorerTabViewModel anchor)
    {
        if (!_vm.Tabs.Contains(anchor)) return;
        var path = anchor.FileList.CurrentPath;
        var isDir = Path.IsPathFullyQualified(path) && Directory.Exists(path);
        var tab = CreateAndAddTab(
            path: isDir ? path : VirtualPath.Home,
            select: true,
            openHome: !isDir,
            insertIndex: _vm.Tabs.IndexOf(anchor) + 1,
            group: anchor.Group,
            inheritGroup: false);
        if (isDir) _ = tab.FileList.NavigateToAsync(path);
    }

    private void CloseTabsAround(ExplorerTabViewModel anchor, bool left)
    {
        if (!_vm.Tabs.Contains(anchor)) return;
        var idx = _vm.Tabs.IndexOf(anchor);
        var targets = _vm.Tabs.Where((_, i) => left ? i < idx : i > idx).ToArray();
        if (targets.Length == 0) return;
        if (_vm.SelectedTab is { } selected && targets.Contains(selected))
            _vm.SelectedTab = anchor;
        RequestCloseTabs(targets);
        if (_vm.SelectedTab is { } cur)
        {
            BindActiveFileList(cur.FileList);
            SyncTabPageFromFileList(cur);
        }
        Invalidate();
    }

    private void ApplyGroupPresetFull(TabGroupPreset preset)
        => RunOpenGroupPreset(preset);

    internal IReadOnlyList<ContextMenuEntry> BuildTabGroupContextMenuEntriesForTests(TabGroupViewModel group)
        => BuildTabGroupContextMenuEntries(GroupIdOf(group), group);

    internal void SetGroupPresetsPopupOpenForTests(bool open)
        => _showGroupPresetsPopup = open;

    private List<ContextMenuEntry> BuildTabGroupContextMenuEntries(string groupId, TabGroupViewModel group)
        => AwContextMenuBuilder.BuildTabGroupMenu(
            group.Name,
            group.IsCollapsed,
            onRename: () => RunTask(PromptRenameTabGroupAsync(groupId, group.Name)),
            onToggleCollapse: () => { _vm.ToggleGroup(group); Invalidate(); },
            onNewTabInGroup: () =>
            {
                if (group.IsCollapsed) _vm.ToggleGroup(group);
                var src = group.LastSelectedTab ?? _vm.Members(group).FirstOrDefault();
                var path = src?.FileList.CurrentPath;
                var isDir = !string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && Directory.Exists(path);
                var tabVm = CreateAndAddTab(path: isDir ? path : VirtualPath.Home, select: true, openHome: !isDir, group: group, inheritGroup: false);
                if (isDir) _ = tabVm.FileList.NavigateToAsync(path!);
            },
            onUngroup: () => { _vm.Ungroup(group); Invalidate(); },
            onCloseGroup: () =>
            {
                var members = _vm.Members(group).ToArray();
                if (members.Length == _vm.Tabs.Count)
                    CreateAndAddTab(path: VirtualPath.Home, select: false, openHome: true, bindAndInvalidate: false, inheritGroup: false);
                RequestCloseTabs(members);
                if (_vm.SelectedTab is { } selected)
                    SelectTabModel(selected);
                else
                    Invalidate();
            },
            onSavePreset: () => RunSaveGroupPreset(group));

    private void OpenTabGroupContextMenu(string groupId, global::AwAUI.Point pos)
    {
        var group = FindVmGroup(groupId);
        if (group == null) return;
        ShowContextMenu(BuildTabGroupContextMenuEntries(groupId, group), pos);
    }

    private async Task PromptCreateTabGroupAsync(int tabIdx)
    {
        if (tabIdx < 0 || tabIdx >= _vm.Tabs.Count) return;
        _vm.CreateGroup([_vm.Tabs[tabIdx]]);
        Invalidate();
        await Task.CompletedTask;
    }

    private async Task PromptRenameTabGroupAsync(string groupId, string currentName)
    {
        var group = FindVmGroup(groupId);
        if (group == null) return;
        var name = await AwModalHost.ShowAsync<string>("重命名工作组", close =>
        {
            var draft = currentName;
            return new Div
            {
                Style = "display:flex;flex-direction:column;gap:10px;padding:4px 0;",
                Children =
                {
                    new Input { Value = draft, Placeholder = "输入新名称", OnInput = e => draft = e.Value ?? "", OnKeyDown = ke => { if (ke.Key == "Enter") close(draft); else if (ke.Key == "Escape") close(null); } },
                    new Div { Style = "display:flex;justify-content:flex-end;gap:8px;", Children = { GlobalControls.Button("取消", () => close(null), "secondary", compact: true), GlobalControls.Button("保存", () => close(draft), "primary", compact: true) } }
                }
            };
        });
        if (!string.IsNullOrWhiteSpace(name) && _vm.Groups.Contains(group))
        {
            group.Name = name.Trim();
            Invalidate();
        }
    }

    private async Task PromptCreateSidebarGroupAsync()
    {
        var svc = _services.GetService<IPinnedFolderService>();
        if (svc == null) return;
        var name = await AwModalHost.ShowAsync<string>("新建侧栏分组", close =>
        {
            var draft = "";
            return new Div
            {
                Style = "display:flex;flex-direction:column;gap:10px;padding:4px 0;",
                Children =
                {
                    new Input { Placeholder = "输入分组名称", OnInput = e => draft = e.Value ?? "", OnKeyDown = ke => { if (ke.Key == "Enter") close(draft); else if (ke.Key == "Escape") close(null); } },
                    new Div { Style = "display:flex;justify-content:flex-end;gap:8px;", Children = { GlobalControls.Button("取消", () => close(null), "secondary", compact: true), GlobalControls.Button("创建", () => close(draft), "primary", compact: true) } }
                }
            };
        });
        if (!string.IsNullOrWhiteSpace(name))
        {
            await svc.CreateGroupAsync(name.Trim());
            Invalidate();
        }
    }

    private async Task PromptRenameSidebarGroupAsync(string groupId)
    {
        var svc = _services.GetService<IPinnedFolderService>();
        if (svc == null) return;
        var currentName = "";
        if (int.TryParse(groupId, out var parsedGid))
        {
            try
            {
                var groups = await svc.GetGroupsAsync();
                currentName = groups.FirstOrDefault(g => g.Id == parsedGid)?.Name ?? "";
            }
            catch { }
        }
        var name = await AwModalHost.ShowAsync<string>("重命名分组", close =>
        {
            var draft = currentName;
            var suppressNextEnter = false;
            return new Div
            {
                Style = "display:flex;flex-direction:column;gap:10px;padding:4px 0;",
                Children =
                {
                    new Input
                    {
                        Value = draft,
                        Placeholder = "输入新名称",
                        OnInput = e => draft = e.Value ?? "",
                        OnSubmit = _ => { if (suppressNextEnter) { suppressNextEnter = false; return; } close(draft); },
                        OnKeyDown = ke => { if (ke.Key == "Enter") { suppressNextEnter = true; close(draft); } else if (ke.Key == "Escape") close(null); }
                    },
                    new Div { Style = "display:flex;justify-content:flex-end;gap:8px;", Children = { GlobalControls.Button("取消", () => close(null), "secondary", compact: true), GlobalControls.Button("保存", () => close(draft), "primary", compact: true) } }
                }
            };
        });
        if (!string.IsNullOrWhiteSpace(name) && int.TryParse(groupId, out var gid))
        {
            await svc.RenameGroupAsync(gid, name.Trim());
            Invalidate();
        }
    }

    private async Task PromptDeleteSidebarGroupAsync(string groupId)
    {
        var svc = _services.GetService<IPinnedFolderService>();
        if (svc == null) return;
        var ok = await AwCoreDialogs.ConfirmAsync("删除分组", "删除分组不会删除磁盘上的原始文件夹。", "删除", "取消", isDanger: true);
        if (ok && int.TryParse(groupId, out var gid))
        {
            await svc.DeleteGroupAsync(gid);
            Invalidate();
        }
    }

    private async Task UnpinSidebarPathAsync(string path)
    {
        var pinSvc = _services.GetService<IPinnedFolderService>();
        if (pinSvc != null)
        {
            await pinSvc.UnpinAsync(path);
            Invalidate();
        }
    }

    private ContextMenuContext BuildMenuContext(FileListViewModel fl, FileSystemEntry? entry) => new()
    {
        FileList = fl,
        Services = _services,
        SelectedEntries = GetEffectiveSelectionFor(fl, isActive: ReferenceEquals(fl, _trackedFileList)).ToArray(),
        TargetEntry = entry,
        HasClipboardItems = _fileOps.HasClipboardItems(_services.GetService<IClipboardService>()),
        CanUndo = _fileOps.CanUndo,
        CurrentSortField = fl.SortField,
        CurrentSortAscending = fl.SortAscending,
        OnNavigate = NavigateTo,
        OnOpenInNewTab = OpenPathInNewTab,
        OnOpenFile = e => RunTask(fl.OpenEntryAsync(e)),
        OnOpenEditor = path => OpenEditorOverlay(path),
        OnOpenArchiveEditor = OpenEditorOverlay,
        OnPreview = e =>
        {
            SetSingleSelection(fl, e);
            if (!TryInterceptCloudPreview(e))
            {
                _showSuperPreview = true;
                Invalidate();
            }
        },
        OnRename = e => BeginRenameForEntry(fl, e),
        OnCut = list => RunTask(_fileOps.CutSelectedAsync(list.Count > 0 ? list : GetEffectiveSelection())),
        OnCopy = list => RunTask(_fileOps.CopySelectedAsync(list.Count > 0 ? list : GetEffectiveSelection())),
        OnCopyPath = list =>
        {
            var entries = list.Count > 0 ? list : GetEffectiveSelection();
            RunTask(CopyPathsWithFeedbackAsync(fl, entries));
        },
        OnPaste = () => RunTask(_fileOps.PasteAsync(fl.ActiveOperationDirectory)),
        OnDuplicate = list => RunTask(_fileOps.DuplicateSelectedAsync(list.Count > 0 ? list : GetEffectiveSelection())),
        OnDelete = list => RunTask(_fileOps.DeleteSelectedAsync(list.Count > 0 ? list : GetEffectiveSelection())),
        OnUndo = () => RunTask(_fileOps.UndoLastAsync()),
        OnNewFolder = () => RunTask(_fileOps.CreateFolderAsync(fl.ActiveOperationDirectory)),
        OnNewFile = ext => RunTask(_fileOps.CreateFileAsync(fl.ActiveOperationDirectory, ext)),
        OnShowInfo = e =>
        {
            if (fl.ViewMode == ViewMode.Column)
            {
                if (!fl.IsColumnInlinePreviewVisible) fl.ToggleColumnInlinePreview();
            }
            else
            {
                SetSingleSelection(fl, e);
                RunTask(fl.ShowMetadataAsync(e));
            }
            Invalidate();
        },
        OnOpenGitWorkspace = () => NavigateTo(VirtualPath.Git),
        OnOpenDeliveryShelf = OpenDeliveryShelf,
        OnAddToDelivery = paths =>
        {
            var deliverySvc = _services.GetService<FileDeliveryService>();
            if (deliverySvc != null && (OperatingSystem.IsMacOS() || UseWindowsDeliveryHost))
            {
                if (!TryUseFeature(PremiumFeature.FileDelivery)) return;
                deliverySvc.StagePaths(paths);
                OpenDeliveryShelf();
                return;
            }
            _deliveryView ??= new FileDeliveryView(
                deliverySvc,
                _services.GetService<IApplicationLauncherService>(),
                NavigateTo,
                () => { _showFileDelivery = false; Invalidate(); });
            _deliveryView.AddFilesToStaging(paths);
            _showFileDelivery = true;
            Invalidate();
        },
        OnManageCollections = () => CollectionManagerDialog.Show(_services.GetService<IFileTagService>(), () => Invalidate()),
        OnRefresh = () =>
        {
            _mountedFileListView?.InvalidateTreeCache();
            RunTask(fl.RefreshAsync());
        },
        OnSortChanged = (field, asc) => { fl.SetSort(field, asc); Invalidate(); },
        OnShowConversion = paths => AwCoreDialogs.ShowConversionOptionsDialog(paths, () => _ = fl.RefreshAsync()),
        OnOpenPluginSurface = (pid, sid) => OpenPluginSurface(pid, sid),
        OnPinToGroup = (path, groupId) =>
        {
            var pinSvc = _services.GetService<IPinnedFolderService>();
            var gid = int.TryParse(groupId, out var parsed) ? parsed : 0;
            if (pinSvc != null) RunTask(pinSvc.PinAsync(path, Path.GetFileName(path.TrimEnd('/')), gid));
        }
    };

    private bool ShouldUseNativeContextMenu()
    {
        if (NativeContextMenuHostForTests != null)
            return true;
#if !WINDOWS
        return OperatingSystem.IsMacOS()
            && !_useInWindowContextMenuForCapture
            && Root?.Host?.Window is global::AwAUI.MacOS.MacWindow;
#else
        return false;
#endif
    }

    private void ShowNativeContextMenu(
        IReadOnlyList<ContextMenuEntry> items,
        global::AwAUI.Point pos,
        Action? onDismiss,
        Action<global::AwAUI.Point>? onRightClickElsewhere)
    {
        if (NativeContextMenuHostForTests is { } testHost)
        {
            testHost.Show(items, pos, onDismiss, onRightClickElsewhere);
            return;
        }
#if !WINDOWS
        if (OperatingSystem.IsMacOS()
            && !_useInWindowContextMenuForCapture
            && Root?.Host?.Window is global::AwAUI.MacOS.MacWindow mainMac)
        {
            _nativeContextMenu ??= new MacNativeContextMenuHost();
            _nativeContextMenu.Show(mainMac, items, pos, onDismiss, onRightClickElsewhere, SyncAllInfoPanelStates);
        }
#endif
    }

    private void UpdateNativeContextMenu(IReadOnlyList<ContextMenuEntry> items)
    {
        if (NativeContextMenuHostForTests is { } testHost)
        {
            if (testHost.IsOpen)
                testHost.UpdateItems(items);
            return;
        }
#if !WINDOWS
        if (_nativeContextMenu?.IsOpen == true)
            _nativeContextMenu.UpdateItems(items);
#endif
    }

    private void HideNativeContextMenu()
    {
        if (NativeContextMenuHostForTests is { } testHost)
        {
            if (testHost.IsOpen)
                testHost.Hide();
            return;
        }
#if !WINDOWS
        _nativeContextMenu?.Hide();
#endif
    }

    private bool TryHandleNativeContextMenuKey(KeyEvent ke)
    {
        if (NativeContextMenuHostForTests is { IsOpen: true } testHost)
            return testHost.HandleKeyDown(ke);
#if !WINDOWS
        return _nativeContextMenu?.IsOpen == true && _nativeContextMenu.HandleKeyDown(ke);
#else
        return false;
#endif
    }

    private bool TryHandleNativeContextMenuScopedKey(KeyEvent ke, string shortcutKey)
    {
        if (!IsNativeContextMenuOpen || ke.IsComposing) return false;

        if (ke.Modifiers == global::AwAUI.Platform.KeyModifiers.None
            && (string.Equals(shortcutKey, "Escape", StringComparison.OrdinalIgnoreCase)
                || string.Equals(shortcutKey, "Esc", StringComparison.OrdinalIgnoreCase)))
        {
            DismissContextMenu();
            ke.PreventDefault();
            ke.StopPropagation();
            return true;
        }

        if (IsNativeMenuNavigationKey(ke, shortcutKey))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            return true;
        }

        var fl = ActiveList;
        var isTextInput = ShortcutDispatcher.IsTextInputElement(ke.Target);
        var isFileListMenu = _activeContextMenuSession is { IsNative: true, Kind: ContextMenuTargetKind.Entry };
        if (isFileListMenu
            && IsFileKeyboardShortcutContext(fl, isTextInput)
            && TryMatchNativeContextMenuFileShortcut(fl, ke, shortcutKey, out var definition))
        {
            if (FileShortcutPolicy.CanExecute(fl, definition.Id))
            {
                DismissContextMenu();
                HandleGlobalKeyDown(ke, fl);
            }
            ke.PreventDefault();
            ke.StopPropagation();
            return true;
        }

        // Non-activating native menus leave the main window key. Keep menu/IME/recording routes
        // above, but never let mapped keys fall through to background file surfaces or shell shortcuts.
        if (!ShortcutDispatcher.TryMapKey(shortcutKey, out _)) return false;
        ke.PreventDefault();
        ke.StopPropagation();
        return true;
    }

    private static bool IsNativeMenuNavigationKey(KeyEvent ke, string shortcutKey)
    {
        if (ke.Modifiers != global::AwAUI.Platform.KeyModifiers.None) return false;
        return shortcutKey is "ArrowUp" or "ArrowDown" or "ArrowLeft" or "ArrowRight"
            or "Up" or "Down" or "Left" or "Right"
            or "Home" or "End" or "PageUp" or "PageDown"
            or "Enter" or "Return" or "NumpadEnter"
            or "Space" or " " or "Spacebar";
    }

    private bool IsFileKeyboardShortcutContext(FileListViewModel fl, bool isTextInput)
    {
        if (isTextInput) return false;
        if (ActivePage == "Files") return true;
        if (ActivePage != "Ai" || !AiTextSearchChromeView.ShouldShowResults(fl)) return false;
        var aiInputFocused = ActiveTabState.MountedAiTextSearchChrome?.IsInputFocused == true;
        return !aiInputFocused;
    }

    private bool TryMatchNativeContextMenuFileShortcut(
        FileListViewModel fl,
        KeyEvent ke,
        string shortcutKey,
        out ShortcutDefinition definition)
    {
        definition = null!;
        var shortcuts = _services.GetService<IShortcutService>();
        if (shortcuts == null) return false;
        if (!ShortcutDispatcher.TryMapKey(shortcutKey, out var mappedKey)) return false;
        var args = new global::Avalonia.Input.KeyEventArgs
        {
            Key = mappedKey,
            KeyModifiers = ShortcutDispatcher.MapModifiers(ke.Modifiers)
        };
        var requiredScope = fl.IsBrowseOnly ? ShortcutScope.Delivery : ShortcutScope.Browser;
        foreach (var candidate in shortcuts.Definitions)
        {
            if (!candidate.IsEditable) continue;
            if (IsNativeContextMenuGlobalShortcut(candidate.Id)) continue;
            if ((candidate.Scope & requiredScope) == 0) continue;
            if (!shortcuts.Matches(candidate.Id, args)) continue;
            definition = candidate;
            return true;
        }
        return false;
    }

    private static bool IsNativeContextMenuGlobalShortcut(string id)
        => id is ShortcutIds.FullScreen
            or ShortcutIds.NextTab
            or ShortcutIds.PreviousTab
            or ShortcutIds.PageSearch
            or ShortcutIds.GlobalSearch
            or ShortcutIds.GitWorkspace
            or ShortcutIds.NewTab
            or ShortcutIds.CloseTab
            or ShortcutIds.PathInput
            or ShortcutIds.Undo;

    private void PostContextMenuUiAction(Action action)
    {
        if (ContextMenuUiPostOverrideForTests is { } postOverride)
        {
            postOverride(action);
            return;
        }
        Dispatcher.UIThread.Post(action);
    }

    private void OnContextMenuDismissed(long expectedGeneration, AwContextMenuView? expectedMenu)
    {
        if (Volatile.Read(ref _contextMenuGeneration) != expectedGeneration)
            return;

        var current = _activeContextMenuSession;
        if (current == null || current.Generation != expectedGeneration)
            return;

        if (expectedMenu != null)
        {
            if (current.IsNative
                || !ReferenceEquals(current.InWindowMenu, expectedMenu)
                || !ReferenceEquals(_contextMenu, expectedMenu))
                return;
            Interlocked.Increment(ref _contextMenuGeneration);
            _activeContextMenuSession = null;
            _contextMenu = null;
        }
        else
        {
            if (!current.IsNative || current.InWindowMenu != null)
                return;
            Interlocked.Increment(ref _contextMenuGeneration);
            _activeContextMenuSession = null;
        }

        SyncAllInfoPanelStates();
        Invalidate();
    }

    private bool DismissContextMenu()
    {
        var hadSession = _activeContextMenuSession != null;
        Interlocked.Increment(ref _contextMenuGeneration);
        _activeContextMenuSession = null;

        var closed = false;
        if (IsNativeContextMenuOpen)
        {
            HideNativeContextMenu();
            closed = true;
        }
        if (_contextMenu != null)
        {
            _contextMenu = null;
            closed = true;
        }
        if (closed || hadSession)
        {
            SyncAllInfoPanelStates();
            Invalidate();
        }
        return closed;
    }

    private AwContextMenuView? ShowContextMenu(
        IReadOnlyList<ContextMenuEntry> items,
        global::AwAUI.Point pos)
        => ShowContextMenuWithSession(items, pos, ContextMenuTargetKind.Generic, ActiveList)?.InWindowMenu;

    private ActiveContextMenuSession? ShowContextMenuWithSession(
        IReadOnlyList<ContextMenuEntry> items,
        global::AwAUI.Point pos,
        ContextMenuTargetKind kind,
        FileListViewModel? ownerFileList,
        string? targetPath = null,
        string? sidebarKind = null,
        string? sidebarPathOrId = null)
    {
        if (items.Count == 0) return null;
        var generation = Interlocked.Increment(ref _contextMenuGeneration);
        var ownerPath = ownerFileList?.CurrentPath;
        var ownerOpDir = ownerFileList?.ActiveOperationDirectory;
        _lastContextMenuOpenTickMs = Environment.TickCount64;
        _lastContextMenuOpenPos = pos;

        // Single unified macOS context menu host: native child windows let both primary menus
        // and cascading submenus extend freely outside the main window while rendering 1:1
        // Avalonia frosted glass over overlapping app content + behind-window vibrancy outside.
        if (ShouldUseNativeContextMenu())
        {
            _contextMenu = null;
            var nativeSession = new ActiveContextMenuSession(
                Generation: generation,
                InWindowMenu: null,
                IsNative: true,
                Kind: kind,
                OwnerFileList: ownerFileList,
                OwnerPath: ownerPath,
                OwnerOperationDirectory: ownerOpDir,
                TargetPath: targetPath,
                SidebarKind: sidebarKind,
                SidebarPathOrId: sidebarPathOrId);
            _activeContextMenuSession = nativeSession;
            SyncAllInfoPanelStates();
            ShowNativeContextMenu(
                items,
                pos,
                onDismiss: () => OnContextMenuDismissed(generation, expectedMenu: null),
                onRightClickElsewhere: HandleContextMenuRightClickElsewhere);
            if (IsNativeContextMenuOpen)
            {
                _lastContextMenuOpenTickMs = Environment.TickCount64;
                _lastContextMenuOpenPos = pos;
                SyncAllInfoPanelStates();
                Invalidate();
                return nativeSession;
            }
            if (!ReferenceEquals(_activeContextMenuSession, nativeSession))
                return null;
            // Focus transfer or input shielding failed. Fall back to the occluding menu.
            _activeContextMenuSession = null;
        }

        HideNativeContextMenu();
        AwContextMenuView? menu = null;
        menu = new AwContextMenuView
        {
            Key = $"context-menu:{generation}",
            Items = items,
            X = pos.X,
            Y = pos.Y,
            OnDismiss = () => OnContextMenuDismissed(generation, menu),
            OnRightClickElsewhere = HandleContextMenuRightClickElsewhere
        };
        var inWindowSession = new ActiveContextMenuSession(
            Generation: generation,
            InWindowMenu: menu,
            IsNative: false,
            Kind: kind,
            OwnerFileList: ownerFileList,
            OwnerPath: ownerPath,
            OwnerOperationDirectory: ownerOpDir,
            TargetPath: targetPath,
            SidebarKind: sidebarKind,
            SidebarPathOrId: sidebarPathOrId);
        _contextMenu = menu;
        _activeContextMenuSession = inWindowSession;
        SyncAllInfoPanelStates();
        Invalidate();
        return inWindowSession;
    }

    private void HandleContextMenuRightClickElsewhere(global::AwAUI.Point pos)
    {
        DismissContextMenu();
        var fl = ActiveList;
        if (IsFileContentSurfaceActive(ActiveTabState, fl))
        {
            if (fl.ViewMode == ViewMode.Column
                && _mountedMillerView is { } miller
                && miller.HitTestEntryAtWindowPoint(pos, out var millerCol, out var millerEntry)
                && millerCol >= 0
                && millerCol < fl.MillerColumns.Count)
            {
                OpenColumnContextMenu(fl, millerCol, millerEntry, pos);
                return;
            }
            if (fl.ViewMode != ViewMode.Column
                && fl.ViewMode != ViewMode.Gallery
                && _mountedFileListView is { } fileListView
                && fileListView.HitTestEntryAtWindowPoint(pos, out var hitEntry))
            {
                if (hitEntry != null && !_selectedEntries.Any(e => string.Equals(e.FullPath, hitEntry.FullPath, StringComparison.Ordinal)))
                    SetSingleSelection(fl, hitEntry);
                OpenEntryContextMenu(fl, hitEntry, pos);
                return;
            }
        }
        if (_vm.IsMultiPane && _vm.VisiblePanes.Count > 1)
        {
            for (var i = 0; i < _vm.VisiblePanes.Count; i++)
            {
                var paneTab = _vm.VisiblePanes[i];
                if (ReferenceEquals(paneTab, _vm.SelectedTab)) continue;
                var paneState = GetOrCreateTabState(paneTab);
                if (!IsFileContentSurfaceActive(paneState, paneTab.FileList)) continue;
                var paneFl = paneTab.FileList;
                if (paneFl.ViewMode == ViewMode.Column
                    && paneState.MountedMillerView is { } paneMiller
                    && paneMiller.HitTestEntryAtWindowPoint(pos, out var paneCol, out var paneMillerEntry)
                    && paneCol >= 0
                    && paneCol < paneFl.MillerColumns.Count)
                {
                    ActivatePaneTab(paneTab);
                    OpenColumnContextMenu(paneFl, paneCol, paneMillerEntry, pos);
                    return;
                }
                if (paneFl.ViewMode != ViewMode.Column
                    && paneFl.ViewMode != ViewMode.Gallery
                    && paneState.MountedFileListView is { } paneListView
                    && paneListView.HitTestEntryAtWindowPoint(pos, out var paneHitEntry))
                {
                    ActivatePaneTab(paneTab);
                    if (paneHitEntry != null && !_selectedEntries.Any(e => string.Equals(e.FullPath, paneHitEntry.FullPath, StringComparison.Ordinal)))
                        SetSingleSelection(paneFl, paneHitEntry);
                    OpenEntryContextMenu(paneFl, paneHitEntry, pos);
                    return;
                }
            }
        }
        Invalidate();
    }

    private void OpenEntryContextMenu(FileListViewModel fl, FileSystemEntry? entry, global::AwAUI.Point pos)
    {
        var ctx = BuildMenuContext(fl, entry);
        var items = entry != null ? AwContextMenuBuilder.BuildFileMenu(ctx) : AwContextMenuBuilder.BuildBlankMenu(ctx);
        if (items.Count == 0) return;
        var session = ShowContextMenuWithSession(
            items,
            pos,
            ContextMenuTargetKind.Entry,
            ownerFileList: fl,
            targetPath: entry?.FullPath);
        if (session != null)
            RunTask(HydrateContextMenuAsync(session, ctx));
    }

    private void OpenSidebarContextMenu(string kind, string pathOrId, global::AwAUI.Point pos)
    {
        var items = AwContextMenuBuilder.BuildSidebarMenu(
            kind,
            pathOrId,
            onOpenInNewTab: p => OpenPathInNewTab(p),
            onOpenInTerminal: p => RunTask(_services.GetService<IApplicationLauncherService>()?.OpenInTerminalAsync(p)),
            onRevealInFinder: p => RunTask(_services.GetService<IApplicationLauncherService>()?.RevealInFinderAsync(p)),
            onUnpin: p => RunTask(UnpinSidebarPathAsync(p)),
            onCreateCustomGroup: () => RunTask(PromptCreateSidebarGroupAsync()),
            onRenameCustomGroup: gid => RunTask(PromptRenameSidebarGroupAsync(gid)),
            onDeleteCustomGroup: gid => RunTask(PromptDeleteSidebarGroupAsync(gid)));
        if (items.Count == 0) return;
        var session = ShowContextMenuWithSession(
            items,
            pos,
            ContextMenuTargetKind.Sidebar,
            ownerFileList: ActiveList,
            sidebarKind: kind,
            sidebarPathOrId: pathOrId);
        if (session != null && kind is "pin" or "folder" or "mount")
            RunTask(HydrateSidebarContextMenuAsync(session, kind, pathOrId));
    }

    private bool TryApplyHydratedContextMenu(
        ActiveContextMenuSession expected,
        IReadOnlyList<ContextMenuEntry> refreshed)
    {
        if (refreshed.Count == 0 || !IsShellLifetimeActive())
            return false;
        if (Volatile.Read(ref _contextMenuGeneration) != expected.Generation)
            return false;

        var current = _activeContextMenuSession;
        if (!ReferenceEquals(current, expected)
            || current.Generation != expected.Generation
            || current.Kind != expected.Kind
            || current.IsNative != expected.IsNative)
            return false;

        if (expected.IsNative)
        {
            if (expected.InWindowMenu != null || _contextMenu != null || !IsNativeContextMenuOpen)
                return false;
        }
        else
        {
            if (expected.InWindowMenu == null || !ReferenceEquals(_contextMenu, expected.InWindowMenu) || IsNativeContextMenuOpen)
                return false;
        }

        if (expected.OwnerFileList is { } owner)
        {
            if (owner.IsDisposed || !ReferenceEquals(ActiveList, owner))
                return false;
            if (!string.Equals(owner.CurrentPath, expected.OwnerPath, StringComparison.Ordinal))
                return false;
            if (expected.Kind == ContextMenuTargetKind.Entry
                && !string.Equals(owner.ActiveOperationDirectory, expected.OwnerOperationDirectory, StringComparison.Ordinal))
                return false;
        }

        if (expected.Kind == ContextMenuTargetKind.Entry
            && !string.Equals(current.TargetPath, expected.TargetPath, StringComparison.Ordinal))
            return false;

        if (expected.Kind == ContextMenuTargetKind.Sidebar
            && (!string.Equals(current.SidebarKind, expected.SidebarKind, StringComparison.Ordinal)
                || !string.Equals(current.SidebarPathOrId, expected.SidebarPathOrId, StringComparison.Ordinal)))
            return false;

        if (expected.IsNative)
        {
            UpdateNativeContextMenu(refreshed);
        }
        else
        {
            expected.InWindowMenu!.ReplaceItems(refreshed, resetSubmenu: false);
            Invalidate();
        }
        return true;
    }

    private async Task HydrateSidebarContextMenuAsync(ActiveContextMenuSession session, string kind, string pathOrId)
    {
        var openWith = _services.GetService<IOpenWithAppService>();
        if (openWith == null) return;
        string? finderIcon = null;
        string? terminalIcon = null;
        try
        {
            if (!OperatingSystem.IsWindows())
                finderIcon = await openWith.GetAppIconBase64Async(BuiltInOpenWithActions.RevealInFinderBundleId).ConfigureAwait(false);
            terminalIcon = await openWith.GetAppIconBase64Async(BuiltInOpenWithActions.OpenInTerminalBundleId).ConfigureAwait(false);
        }
        catch
        {
            return;
        }
        if (Volatile.Read(ref _contextMenuGeneration) != session.Generation) return;
        if (string.IsNullOrWhiteSpace(finderIcon) && string.IsNullOrWhiteSpace(terminalIcon)) return;
        var refreshed = AwContextMenuBuilder.BuildSidebarMenu(
            kind,
            pathOrId,
            onOpenInNewTab: p => OpenPathInNewTab(p),
            onOpenInTerminal: p => RunTask(_services.GetService<IApplicationLauncherService>()?.OpenInTerminalAsync(p)),
            onRevealInFinder: p => RunTask(_services.GetService<IApplicationLauncherService>()?.RevealInFinderAsync(p)),
            onUnpin: p => RunTask(UnpinSidebarPathAsync(p)),
            onCreateCustomGroup: () => RunTask(PromptCreateSidebarGroupAsync()),
            onRenameCustomGroup: gid => RunTask(PromptRenameSidebarGroupAsync(gid)),
            onDeleteCustomGroup: gid => RunTask(PromptDeleteSidebarGroupAsync(gid)),
            finderIconBase64: finderIcon,
            terminalIconBase64: terminalIcon);
        if (refreshed.Count == 0) return;
        PostContextMenuUiAction(() => TryApplyHydratedContextMenu(session, refreshed));
    }

    private async Task HydrateContextMenuAsync(ActiveContextMenuSession session, ContextMenuContext ctx)
    {
        await AwContextMenuBuilder.HydrateContextAsync(ctx).ConfigureAwait(false);
        if (Volatile.Read(ref _contextMenuGeneration) != session.Generation) return;
        var refreshed = ctx.TargetEntry != null ? AwContextMenuBuilder.BuildFileMenu(ctx) : AwContextMenuBuilder.BuildBlankMenu(ctx);
        if (refreshed.Count == 0) return;
        PostContextMenuUiAction(() => TryApplyHydratedContextMenu(session, refreshed));
    }

    internal AwContextMenuView? ShowContextMenuForTests(
        IReadOnlyList<ContextMenuEntry> items,
        global::AwAUI.Point pos,
        bool entryMenu = false)
        => ShowContextMenuWithSession(
            items,
            pos,
            entryMenu ? ContextMenuTargetKind.Entry : ContextMenuTargetKind.Generic,
            ActiveList)?.InWindowMenu;

    internal bool DismissContextMenuForTests() => DismissContextMenu();

    internal void HandleContextMenuRightClickElsewhereForTests(global::AwAUI.Point pos)
        => HandleContextMenuRightClickElsewhere(pos);

    internal void OpenEntryContextMenuForTests(FileListViewModel fl, FileSystemEntry? entry, global::AwAUI.Point pos)
        => OpenEntryContextMenu(fl, entry, pos);

    internal void OpenSidebarContextMenuForTests(string kind, string pathOrId, global::AwAUI.Point pos)
        => OpenSidebarContextMenu(kind, pathOrId, pos);

    internal void SetMountedMillerViewForTests(ExplorerTabViewModel tab, MillerColumnsView? miller)
    {
        var state = GetOrCreateTabState(tab);
        state.MountedMillerView = miller;
        if (ReferenceEquals(tab, _vm.SelectedTab))
            _mountedMillerView = miller;
    }

    internal void SetMountedFileListViewForTests(ExplorerTabViewModel tab, FastFileListView? listView)
    {
        var state = GetOrCreateTabState(tab);
        state.MountedFileListView = listView;
        if (ReferenceEquals(tab, _vm.SelectedTab))
            _mountedFileListView = listView;
    }

    internal static float ComputeTitleActionPopupRight(
        bool isWindows,
        bool useVerticalTabs,
        float anchorX,
        float anchorWidth,
        float viewportWidth,
        float popupWidth)
    {
        if (isWindows && !useVerticalTabs)
        {
            var maxLeft = MathF.Max(8f, viewportWidth - popupWidth - 8f);
            var left = Math.Clamp(anchorX, 8f, maxLeft);
            return MathF.Max(8f, viewportWidth - left - popupWidth);
        }

        return MathF.Max(8f, viewportWidth - (anchorX + anchorWidth));
    }

    private void ToggleGroupPresetsPopup()
    {
        if (_showGroupPresetsPopup)
        {
            _showGroupPresetsPopup = false;
        }
        else
        {
            CloseAllLightPopovers(except: "presets");
            _showGroupPresetsPopup = true;
            if (_presetsBtnRef.Current is { } el)
            {
                var r = el.GetBoundingClientRect();
                var vpW = Root?.ViewportSize.Width ?? 1280f;
                if (r.Width > 0 && vpW > 0)
                {
                    _presetsPopupTop = r.Y + r.Height + 6f;
                    _presetsPopupRight = ComputeTitleActionPopupRight(
                        OperatingSystem.IsWindows(),
                        _useVerticalTabs,
                        r.X,
                        r.Width,
                        vpW,
                        GroupPresetsPopupView.PopupWidth);
                }
            }
        }
        Invalidate();
    }

    private void TogglePaneLayoutPopup()
    {
        if (_showPaneLayoutPopup)
        {
            _showPaneLayoutPopup = false;
        }
        else
        {
            CloseAllLightPopovers(except: "paneLayout");
            _showPaneLayoutPopup = true;
            if (_paneLayoutBtnRef.Current is { } el)
            {
                var r = el.GetBoundingClientRect();
                var vpW = Root?.ViewportSize.Width ?? 1280f;
                if (r.Width > 0 && vpW > 0)
                {
                    _paneLayoutPopupTop = r.Y + r.Height + 6f;
                    _paneLayoutPopupRight = ComputeTitleActionPopupRight(
                        OperatingSystem.IsWindows(),
                        _useVerticalTabs,
                        r.X,
                        r.Width,
                        vpW,
                        PaneLayoutPopupView.PopupWidth);
                }
            }
        }
        Invalidate();
    }

    private void CloseAllLightPopovers(string? except = null)
    {
        if (except != "presets") _showGroupPresetsPopup = false;
        if (except != "paneLayout") _showPaneLayoutPopup = false;
        if (except != "task") _showTaskOverlay = false;
        if (except != "toolbar")
        {
            _forceOpenToolbarDropdown = null;
            _mountedToolbarView?.CloseDropdowns();
            foreach (var st in _tabStates.Values) st.MountedToolbarView?.CloseDropdowns();
        }
        if (except != "breadcrumb")
        {
            _mountedBreadcrumbView?.CloseTransientUi();
            foreach (var st in _tabStates.Values) st.MountedBreadcrumbView?.CloseTransientUi();
        }
        if (except != "header")
        {
            _mountedHeaderView?.DismissPopup();
            foreach (var st in _tabStates.Values) st.MountedHeaderView?.DismissPopup();
        }
        if (except != "statusbar")
        {
            _mountedStatusBarView?.DismissPopup();
            foreach (var st in _tabStates.Values) st.MountedStatusBarView?.DismissPopup();
        }
        if (except != "home")
        {
            _mountedHomeView?.DismissPopovers();
            foreach (var st in _tabStates.Values) st.MountedHomeView?.DismissPopovers();
        }
    }

    private bool TrySwitchLightPopoverAt(global::AwAUI.Point windowPos, string? exclude = null)
    {
        // Return true without toggling so the button's own OnClick performs the single toggle/switch
        // instead of double-toggling across PreviewPointerDown + Click.
        if (GlobalControls.IsPointInElement(_presetsBtnRef.Current, windowPos))
            return true;
        if (GlobalControls.IsPointInElement(_paneLayoutBtnRef.Current, windowPos))
            return true;
        if (exclude != "toolbar" && _mountedToolbarView?.TryHandleTriggerClick(windowPos) == true)
            return true;
        if (exclude != "breadcrumb" && _mountedBreadcrumbView?.TryHandleTriggerClick(windowPos) == true)
            return true;
        if (exclude != "header" && _mountedHeaderView?.TryHandleTriggerClick(windowPos) == true)
            return true;
        if (exclude != "statusbar" && _mountedStatusBarView?.TryHandleTriggerClick(windowPos) == true)
            return true;
        if (exclude != "task" && _mountedStatusBarView?.HitTestTaskButton(windowPos) == true)
        {
            if (_showTaskOverlay) _showTaskOverlay = false;
            else { CloseAllLightPopovers(except: "task"); _showTaskOverlay = true; }
            Invalidate();
            return true;
        }
        foreach (var tab in _vm.VisiblePanes)
        {
            if (ReferenceEquals(tab, _vm.SelectedTab)) continue;
            var st = GetOrCreateTabState(tab);
            if (exclude != "toolbar" && st.MountedToolbarView?.TryHandleTriggerClick(windowPos) == true)
            {
                ActivatePaneTab(tab);
                return true;
            }
            if (exclude != "breadcrumb" && st.MountedBreadcrumbView?.TryHandleTriggerClick(windowPos) == true)
            {
                ActivatePaneTab(tab);
                return true;
            }
            if (exclude != "header" && st.MountedHeaderView?.TryHandleTriggerClick(windowPos) == true)
            {
                ActivatePaneTab(tab);
                return true;
            }
            if (exclude != "statusbar" && st.MountedStatusBarView?.TryHandleTriggerClick(windowPos) == true)
            {
                ActivatePaneTab(tab);
                return true;
            }
        }
        return false;
    }

    private void HandleGlobalKeyDown(KeyEvent ke, FileListViewModel fl)
    {
        var callbacks = CreateGlobalShortcutCallbacks(
            fl,
            ShortcutDispatcher.IsTextInputElement(ke.Target),
            ke.Key,
            ke.PhysicalKey,
            ke.Modifiers);
        _shortcutDispatcher.HandleKeyDown(ke, callbacks);
    }

    private ShortcutCallbacks CreateGlobalShortcutCallbacks(
        FileListViewModel fl,
        bool isTargetTextInput,
        string? key,
        global::AwAUI.Platform.PhysicalKey physicalKey,
        global::AwAUI.Platform.KeyModifiers modifiers)
    {
        var isAiTextPage = ActivePage == "Ai" || fl.IsAiTextSearchPage;
        var aiInputFocused = isAiTextPage && ActiveTabState.MountedAiTextSearchChrome?.IsInputFocused == true;
        var isFileKeyboardContext = ActivePage == "Files"
            || (ActivePage == "Ai"
                && AiTextSearchChromeView.ShouldShowResults(fl)
                && !aiInputFocused
                && !isTargetTextInput);

        var callbacks = new ShortcutCallbacks
        {
            IsFilePage = isFileKeyboardContext,
            IsOverlayOpen = _showSubscription || _showSuperPreview || _showGlobalSearch || _contextMenu != null
                || IsNativeContextMenuOpen || AwModalHost.HasOpenModal,
            CanExecuteFileShortcut = id => ShortcutDispatcher.CanExecuteFileCommand(fl, id),
            DismissContextMenu = DismissContextMenu,
            DismissModal = () =>
            {
                if (AwModalHost.HasOpenModal) { AwModalHost.DismissTop(); return true; }
                if (_showSubscription) { CloseSubscription(); return true; }
                return false;
            },
            DismissSuperPreview = () => { if (!_showSuperPreview) return false; SetSuperPreviewOpen(false); return true; },
            DismissGlobalSearch = () => { if (!_showGlobalSearch) return false; _showGlobalSearch = false; Invalidate(); return true; },
            DismissToolbarPopovers = () =>
            {
                if (_mountedTabStrip?.CancelActiveDrag() == true) { Invalidate(); return true; }
                if (_mountedSidebarView?.CancelActiveReorder() == true) { Invalidate(); return true; }
                if (_mountedHeaderView?.CancelActiveReorder() == true) { Invalidate(); return true; }
                if (FileDragService.IsInternalDragActive) { FileDragService.CancelActiveDrag(); Invalidate(); return true; }
                var hadAny = _showPaneLayoutPopup
                    || _showGroupPresetsPopup
                    || _showTaskOverlay
                    || _forceOpenToolbarDropdown != null
                    || _mountedToolbarView?.HasOpenDropdown == true
                    || _mountedBreadcrumbView?.HasOpenPopup == true
                    || _mountedHeaderView?.HasOpenPopup == true
                    || _mountedStatusBarView?.HasOpenPopup == true
                    || _mountedHomeView?.HasOpenPopup == true;
                if (!hadAny) return false;
                CloseAllLightPopovers();
                Invalidate();
                return true;
            },
            CancelInlineRename = () =>
            {
                var cancelled = _pendingRenamePath != null;
                _faceInlineRename = null;
                _pendingRenamePath = null;
                if (_mountedFileListView?.IsRenaming == true)
                {
                    _mountedFileListView.CancelInlineRename();
                    cancelled = true;
                }
                if (_mountedMillerView?.IsRenaming == true)
                {
                    _mountedMillerView.CancelInlineRename();
                    cancelled = true;
                }
                foreach (var st in _tabStates.Values)
                {
                    if (st.MountedFileListView?.IsRenaming == true)
                    {
                        st.MountedFileListView.CancelInlineRename();
                        cancelled = true;
                    }
                    if (st.MountedMillerView?.IsRenaming == true)
                    {
                        st.MountedMillerView.CancelInlineRename();
                        cancelled = true;
                    }
                }
                if (!cancelled) return false;
                Invalidate();
                return true;
            },
            ClearSearch = ClearPageSearch,
            TryEscape = () =>
            {
                if (isFileKeyboardContext && fl.ViewMode == ViewMode.Gallery)
                {
                    if (_mountedGalleryView != null)
                        return _mountedGalleryView.DispatchKey("Escape");
                    fl.SetViewMode(ViewMode.Grid);
                    Invalidate();
                    return true;
                }
                return false;
            },
            GlobalSearch = () => _ = ToggleGlobalSearch(),
            PageSearch = TogglePageSearch,
            GitWorkspace = () => NavigateTo(VirtualPath.Git),
            NewTab = OpenNewHomeTab,
            CloseTab = () => { var idx = _vm.SelectedTab != null ? _vm.Tabs.IndexOf(_vm.SelectedTab) : -1; if (idx >= 0) CloseTabAt(idx); },
            NextTab = () => { if (_vm.Tabs.Count <= 1 || _vm.SelectedTab == null) return; var idx = (_vm.Tabs.IndexOf(_vm.SelectedTab) + 1) % _vm.Tabs.Count; SelectTabAt(idx); },
            PreviousTab = () => { if (_vm.Tabs.Count <= 1 || _vm.SelectedTab == null) return; var idx = (_vm.Tabs.IndexOf(_vm.SelectedTab) - 1 + _vm.Tabs.Count) % _vm.Tabs.Count; SelectTabAt(idx); },
            SelectTabByNumber = n => SelectTabAt(n - 1),
            PathInput = () =>
            {
                if (ActivePage == "Settings") return;
                if (ActivePage == "Ai" || fl.IsAiTextSearchPage)
                {
                    _ = FocusOwningAiTextSearchChrome();
                    return;
                }
                if (ActivePage != "Files") ActiveTabState.Page = "Files";
                _pathEditRequestSeq++;
                Invalidate();
            },
            Home = () => NavigateTo(VirtualPath.Home),
            Up = () => RunTask(fl.NavigateUpAsync()),
            Back = () => RunTask(fl.NavigateBackAsync()),
            Forward = () => RunTask(fl.NavigateForwardAsync()),
            Refresh = () =>
            {
                _mountedFileListView?.InvalidateTreeCache();
                RunTask(fl.RefreshAsync());
            },
            Copy = () => RunTask(_fileOps.CopySelectedAsync(GetEffectiveSelection())),
            Cut = () => RunTask(_fileOps.CutSelectedAsync(GetEffectiveSelection())),
            Paste = () => RunTask(_fileOps.PasteAsync(fl.ActiveOperationDirectory)),
            Duplicate = () => RunTask(_fileOps.DuplicateSelectedAsync(GetEffectiveSelection())),
            Rename = () =>
            {
                if (!isFileKeyboardContext || fl.IsBrowseOnly) return;
                if (fl.IsArchiveView)
                {
                    if (modifiers == global::AwAUI.Platform.KeyModifiers.None
                        && (key is "Enter" or "Return" or "NumpadEnter" || physicalKey == global::AwAUI.Platform.PhysicalKey.Enter))
                        RunTask(fl.OpenEntriesAsync(GetEffectiveSelection().ToList()));
                    return;
                }
                var sel = GetEffectiveSelection();
                if (sel.Count > 1 && fl.CanBatchRename)
                {
                    OpenSelectedBatchRenameForOwner(fl);
                    return;
                }
                if (sel.Count == 1 && sel[0] is { } entry)
                {
                    BeginRenameForEntry(fl, entry);
                }
            },
            Delete = () => RunTask(_fileOps.DeleteSelectedAsync(GetEffectiveSelection())),
            Undo = () => RunTask(_fileOps.UndoLastAsync()),
            Open = () => RunTask(fl.OpenEntriesAsync(GetEffectiveSelection().ToList())),
            NewFolder = () => RunTask(_fileOps.CreateFolderAsync(fl.ActiveOperationDirectory)),
            NewFile = () => RunTask(_fileOps.CreateFileAsync(fl.ActiveOperationDirectory)),
            CopyPath = () => RunTask(fl.CopyPathAsync()),
            BatchRename = () => OpenSelectedBatchRenameForOwner(fl),
            QuickPreview = ToggleSuperPreview,
            ToggleInfoPanel = () =>
            {
                if (fl.IsAiView) return;
                if (fl.SelectedEntries.Count == 1) RunTask(fl.ShowMetadataAsync(fl.SelectedEntries[0]));
            },
            TogglePreviewPane = fl.TogglePreviewPane,
            SelectAll = () => { fl.SelectAll(); SyncSelectionFromFileList(fl); Invalidate(); },
            OpenSettings = () => OpenSettingsTab(),
            SetViewMode = m => { fl.SetViewMode(m); Invalidate(); },
            ToggleSidebar = () => { _showSidebar = !_showSidebar; Invalidate(); },
            ToggleCopilot = ToggleCopilot,
            ToggleFileDelivery = ToggleDeliveryShelf
        };
        return GlobalShortcutCallbacksTransformForTests is { } transform
            ? transform(callbacks)
            : callbacks;
    }

    private static Div BuildNavButton(string iconPath, string title, bool enabled, bool dark, Action onClick)
    {
        var btn = new Div
        {
            Class = enabled ? "workspace-nav-button" : "workspace-nav-button disabled",
            OnClick = enabled ? _ => onClick() : null
        };
        btn.Attributes["title"] = title;
        if (!enabled)
            btn.Attributes["aria-disabled"] = "true";
        var iconColor = dark ? "#B8BEC8" : "#4A505A";
        btn.Children.Add(FluentIcon.CreatePathIcon(iconPath, 12, iconColor));
        return btn;
    }

    private bool UseWindowsDeliveryHost =>
        OperatingSystem.IsWindows() && RuntimePaths.TestRoot == null && _realTestIpcDir == null
        && !_verifyInteractions && _captureDir == null;

    private void OpenDeliveryShelf()
    {
#if WINDOWS
        if (UseWindowsDeliveryHost && _services.GetService<FileDeliveryController>() is { } controller)
#else
        if (OperatingSystem.IsMacOS() && AwFileDeliveryController.Current is { } controller)
#endif
        {
            controller.ShowPopover();
            return;
        }
        _showFileDelivery = true;
        Invalidate();
    }

    private void ToggleDeliveryShelf()
    {
#if WINDOWS
        if (UseWindowsDeliveryHost && _services.GetService<FileDeliveryController>() is { } controller)
#else
        if (OperatingSystem.IsMacOS() && AwFileDeliveryController.Current is { } controller)
#endif
        {
            controller.TogglePopover();
            return;
        }
        _showFileDelivery = !_showFileDelivery;
        Invalidate();
    }

    private Node BuildDisksPage(FileListViewModel fl)
    {
        var page = new Div { Class = "home-grid" };
        page.Children.Add(new Span("磁盘管理") { Style = "font-size:20px;font-weight:600;color:var(--text-primary);" });
        var rows = fl.VisibleLocalDiskTreeItems
            .Select(d => GlobalControls.SettingsRow(d.DisplayName, GlobalControls.Button("打开", () => NavigateTo(d.Path), "secondary", compact: true), d.Path))
            .ToArray();
        page.Children.Add(GlobalControls.SettingsGroup(rows.Length > 0 ? rows : [GlobalControls.SettingsRow("Macintosh HD", GlobalControls.Button("打开", () => NavigateTo("/"), "secondary", compact: true), "/")]));
        return page;
    }

    private static Node BuildPlaceholderPage(string title, string subtitle, string icon)
    {
        var page = new Div { Class = "home-grid", Style = "align-items:center;justify-content:center;" };
        page.Children.Add(FluentIcon.Create(icon, 40, ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4"));
        page.Children.Add(new Span(title) { Style = "font-size:18px;font-weight:600;color:var(--text-primary);" });
        page.Children.Add(new Span(subtitle) { Style = "font-size:13px;color:var(--text-muted);" });
        return page;
    }

    private async Task RunSmokeCaptureAsync(string outDir)
    {
        Directory.CreateDirectory(outDir);
        async Task Capture(string fileName)
        {
            await Task.Delay(500);
#if !WINDOWS
            if (Root?.Host?.Window is global::AwAUI.MacOS.MacWindow mac)
            {
                using var bmp = mac.CaptureContent();
                if (bmp != null)
                {
                    using var compat = new Avalonia.Media.Imaging.Bitmap(bmp);
                    compat.Save(Path.Combine(outDir, fileName));
                    Console.WriteLine($"[SMOKE] saved {fileName} ({bmp.Width}x{bmp.Height})");
                }
            }
#else
            await Task.CompletedTask;
#endif
        }

        try
        {
            await Task.Delay(800);
            Dispatcher.UIThread.Post(() => { ThemeStylesheet.Apply(dark: false); ActiveList.SetViewMode(ViewMode.List); ActiveList.IsInfoPanelVisible = false; _forceOpenToolbarDropdown = null; Invalidate(); });
            await Task.Delay(200);
            await Capture("01_files_list_light.png");

            Dispatcher.UIThread.Post(() => { ActiveList.IsInfoPanelVisible = true; Invalidate(); });
            await Task.Delay(200);
            await Capture("01b_files_list_info_light.png");

            Dispatcher.UIThread.Post(() => { ActiveList.IsInfoPanelVisible = false; _forceOpenToolbarDropdown = "sort"; Invalidate(); });
            await Task.Delay(200);
            await Capture("08_toolbar_sort_popover.png");

            Dispatcher.UIThread.Post(() => { _forceOpenToolbarDropdown = "more"; Invalidate(); });
            await Task.Delay(200);
            await Capture("09_toolbar_more_popover.png");

            Dispatcher.UIThread.Post(() => { _forceOpenToolbarDropdown = null; ActiveList.SetViewMode(ViewMode.Grid); Invalidate(); });
            await Capture("02_files_grid_light.png");

            Dispatcher.UIThread.Post(() => { ActiveList.SetViewMode(ViewMode.Column); Invalidate(); });
            await Task.Delay(300);
            await Capture("03_files_columns_light.png");

            Dispatcher.UIThread.Post(() => { ActiveList.SetViewMode(ViewMode.Gallery); Invalidate(); });
            await Task.Delay(300);
            await Capture("04_files_gallery_light.png");

            Dispatcher.UIThread.Post(() => { SelectTabAt(0); ActiveTabState.Page = "Home"; Invalidate(); });
            await Task.Delay(250);
            await Capture("05_home_light.png");

            Dispatcher.UIThread.Post(() => OpenSettingsTab("appearance"));
            await Task.Delay(350);
            await Capture("06_settings_appearance.png");

            Dispatcher.UIThread.Post(() => OpenSettingsTab("display"));
            await Task.Delay(350);
            await Capture("06b_settings_display.png");

            Dispatcher.UIThread.Post(() => OpenSettingsTab("about"));
            await Task.Delay(350);
            await Capture("06c_settings_about.png");

            Dispatcher.UIThread.Post(() => OpenSettingsTab("plugins", "discover", null));
            await Task.Delay(1800);
            await Capture("06d_settings_plugins_discover.png");

            Dispatcher.UIThread.Post(() => OpenSettingsTab("plugins", "installed", null));
            await Task.Delay(400);
            await Capture("06e_settings_plugins_installed.png");

            Dispatcher.UIThread.Post(OpenDisksTab);
            await Task.Delay(300);
            await Capture("07_disks_light.png");

            Dispatcher.UIThread.Post(() => { SelectTabAt(0); ActiveTabState.Page = "Network"; Invalidate(); });
            await Task.Delay(250);
            await Capture("10_network.png");

            Dispatcher.UIThread.Post(() => { SelectTabAt(0); ActiveTabState.Page = "Git"; Invalidate(); });
            await Task.Delay(350);
            await Capture("11_git_workspace.png");

            Dispatcher.UIThread.Post(() =>
            {
                SelectTabAt(0);
                ActiveTabState.Page = "Files";
                ActiveList.SetViewMode(ViewMode.List);
                SetCopilotOpen(true, restoreFocus: false, requireEnabled: false);
                ThemeStylesheet.Apply(dark: false);
                Invalidate();
            });
            await Task.Delay(300);
            await Capture("12_copilot_drawer.png");

            Dispatcher.UIThread.Post(() =>
            {
                SetCopilotOpen(false, restoreFocus: false);
                ActiveList.IsInfoPanelVisible = true;
                ThemeStylesheet.Apply(dark: true);
                Invalidate();
            });
            await Task.Delay(300);
            await Capture("13_dark_files_list.png");

            Dispatcher.UIThread.Post(() =>
            {
                ActiveList.IsInfoPanelVisible = false;
                OpenSettingsTab("plugins", "discover", null);
                ThemeStylesheet.Apply(dark: true);
                Invalidate();
            });
            await Task.Delay(600);
            await Capture("13b_dark_settings_plugins.png");

            Dispatcher.UIThread.Post(() =>
            {
                ActiveList.IsInfoPanelVisible = false;
                ThemeStylesheet.Apply(dark: false);
                SelectTabAt(0);
                ActiveTabState.Page = "Files";
                Invalidate();
            });

            var firstPlugin = ActiveList.PluginSidebarItems.FirstOrDefault();
            if (firstPlugin != null)
            {
                Dispatcher.UIThread.Post(() => OpenPluginSurface(firstPlugin.PluginId, firstPlugin.SurfaceId));
                for (var w = 0; w < 20 && (ActiveTabState.PluginSurfaceLoading || ActiveTabState.PluginSurface == null) && ActiveTabState.PluginSurfaceError == null; w++)
                    await Task.Delay(250);
                await Capture("15_plugin_svn.png");
            }

            var secondPlugin = ActiveList.PluginSidebarItems.Skip(1).FirstOrDefault();
            if (secondPlugin != null)
            {
                Dispatcher.UIThread.Post(() => OpenPluginSurface(secondPlugin.PluginId, secondPlugin.SurfaceId));
                for (var w = 0; w < 40 && (ActiveTabState.PluginSurfaceLoading || ActiveTabState.PluginSurface == null) && ActiveTabState.PluginSurfaceError == null; w++)
                    await Task.Delay(250);
                await Capture("16_plugin_dev_launcher.png");
            }

            var thirdPlugin = ActiveList.PluginSidebarItems.Skip(2).FirstOrDefault();
            if (thirdPlugin != null)
            {
                Dispatcher.UIThread.Post(() => OpenPluginSurface(thirdPlugin.PluginId, thirdPlugin.SurfaceId));
                for (var w = 0; w < 25 && (ActiveTabState.PluginSurfaceLoading || ActiveTabState.PluginSurface == null) && ActiveTabState.PluginSurfaceError == null; w++)
                    await Task.Delay(250);
                await Capture("17_plugin_todo.png");
            }

            var bgSvc = _services.GetService<BackgroundThemeService>();
            if (bgSvc != null)
            {
                var prevOptions = bgSvc.Options;
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        SelectTabAt(0);
                        ActiveTabState.Page = "Files";
                        ActiveList.IsInfoPanelVisible = true;
                        ActiveList.SetViewMode(ViewMode.List);
                        await bgSvc.SelectPresetAsync("nature-marigold");
                        ThemeStylesheet.Apply(dark: false, themedBackdrop: true);
                        Invalidate();
                    });
                    await Task.Delay(500);
                    await Capture("14_themed_wallpaper_glass.png");
                }
                finally
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (!prevOptions.Enabled)
                            bgSvc.Reset();
                        else if (!string.IsNullOrEmpty(prevOptions.PresetId))
                            await bgSvc.SelectPresetAsync(prevOptions.PresetId);
                        ThemeStylesheet.Apply(dark: false, themedBackdrop: bgSvc.IsActive);
                        Invalidate();
                    });
                }
            }

            Dispatcher.UIThread.Post(() =>
            {
                SelectTabAt(0);
                ActiveTabState.Page = "Files";
                ActiveList.IsInfoPanelVisible = false;
                ApplyPaneLayout(PaneLayout.Single);
                ThemeStylesheet.Apply(dark: false);
                Invalidate();
            });

            // ── Dedicated verification captures for all 4 user-reported parity issues ──
            Dispatcher.UIThread.Post(() =>
            {
                SelectTabAt(0);
                ActiveTabState.Page = "Files";
                ActiveList.SetViewMode(ViewMode.List);
                ActiveList.IsInfoPanelVisible = true;
                _forcedHoverIndex = 2; // 3rd row hover alignment
                _forceExpandHoveredFolder = false;
                Invalidate();
            });
            await Task.Delay(250);
            await Capture("verify_01_list_hover_alignment.png");

            Dispatcher.UIThread.Post(() =>
            {
                ActiveList.IsInfoPanelVisible = false;
                ActiveList.SetViewMode(ViewMode.Grid);
                // Hover a folder in row 0 / row 1 (index 2) and expand its 3D frosted PP folder fan-out!
                _forcedHoverIndex = 5;
                _forceExpandHoveredFolder = true;
                Invalidate();
            });
            await Task.Delay(500);
            await Capture("verify_02_grid_folder_expanded.png");

            Dispatcher.UIThread.Post(() =>
            {
                _forcedHoverIndex = 0;
                _forceExpandHoveredFolder = true;
                Invalidate();
            });
            await Task.Delay(500);
            await Capture("verify_02b_grid_row0_expanded.png");

            Dispatcher.UIThread.Post(() =>
            {
                _useInWindowContextMenuForCapture = true;
                _forcedHoverIndex = 2;
                _forceExpandHoveredFolder = false;
                ActiveList.SetViewMode(ViewMode.List);
                var sample = ActiveList.Entries.Skip(2).FirstOrDefault();
                if (sample != null) SetSingleSelection(ActiveList, sample);
                OpenEntryContextMenu(ActiveList, sample, new global::AwAUI.Point(460, 230));
            });
            await Task.Delay(350);
            await Capture("verify_03_context_menu.png");

            Dispatcher.UIThread.Post(() =>
            {
                DismissContextMenu();
                ThemeStylesheet.Apply(dark: true);
                ActiveList.SetViewMode(ViewMode.List);
                var sample = ActiveList.Entries.Skip(2).FirstOrDefault();
                if (sample != null) SetSingleSelection(ActiveList, sample);
                OpenEntryContextMenu(ActiveList, sample, new global::AwAUI.Point(460, 230));
            });
            await Task.Delay(350);
            await Capture("verify_dark_context_menu.png");

            // Real macOS cross-window floating context menu extending beyond bottom-right window edge!
            Dispatcher.UIThread.Post(() =>
            {
                DismissContextMenu();
                _useInWindowContextMenuForCapture = false;
                ThemeStylesheet.Apply(dark: true);
                ActiveList.SetViewMode(ViewMode.List);
                var sample = ActiveList.Entries.Skip(2).FirstOrDefault();
                if (sample != null) SetSingleSelection(ActiveList, sample);
                var vp = Root?.ViewportSize ?? new global::AwAUI.Size(1280, 800);
                OpenEntryContextMenu(ActiveList, sample, new global::AwAUI.Point(vp.Width - 80f, vp.Height - 120f));
            });
            await Task.Delay(500);
            try
            {
#if !WINDOWS
                if (OperatingSystem.IsMacOS() && Root?.Host?.Window is global::AwAUI.MacOS.MacWindow mainMacCap)
                {
                    var winCg = MacWindowChromeBridge.GetWindowFrameScreenCg(mainMacCap);
                    var rx = Math.Max(0, (int)MathF.Floor(winCg.Right - 220f));
                    var ry = Math.Max(0, (int)MathF.Floor(winCg.Bottom - 260f));
                    var rw = 440;
                    var rh = 520;
                    var outPath = Path.Combine(outDir, "verify_cross_window_context_menu.png");
                    using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "/usr/sbin/screencapture",
                        Arguments = $"-x -R{rx},{ry},{rw},{rh} \"{outPath}\"",
                        UseShellExecute = false
                    });
                    proc?.WaitForExit(4000);
                }
#endif
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[CROSS-WIN-CAP] {ex.Message}");
            }

            Dispatcher.UIThread.Post(() =>
            {
                DismissContextMenu();
                _useInWindowContextMenuForCapture = false;
                ThemeStylesheet.Apply(dark: false);
                _forcedHoverIndex = null;
                _forceOpenToolbarDropdown = "sort";
                Invalidate();
            });
            await Task.Delay(250);
            await Capture("verify_04_sort_popover.png");

            Dispatcher.UIThread.Post(() =>
            {
                _forceOpenToolbarDropdown = "tags-overflow";
                Invalidate();
            });
            await Task.Delay(250);
            await Capture("verify_tags_overflow_popover.png");

            Dispatcher.UIThread.Post(() =>
            {
                _forceOpenToolbarDropdown = "more";
                Invalidate();
            });
            await Task.Delay(250);
            await Capture("verify_05_more_popover.png");

            Dispatcher.UIThread.Post(() =>
            {
                _forceOpenToolbarDropdown = null;
                OpenSettingsTab("sidebar");
            });
            await Task.Delay(350);
            await Capture("verify_settings_sidebar_preview.png");

            Dispatcher.UIThread.Post(() =>
            {
                SelectTabAt(0);
                ActiveTabState.Page = "Files";
                ActiveList.SetViewMode(ViewMode.List);
                Invalidate();
            });
            await Task.Delay(250);
            Dispatcher.UIThread.Post(() =>
            {
                _pathEditRequestSeq++;
                Invalidate();
            });
            await Task.Delay(350);
            await Capture("verify_breadcrumb_editing.png");

            Dispatcher.UIThread.Post(() =>
            {
                _breadcrumbKeySeq++;
                AwAUI.Views.Dialogs.AwCoreDialogs.ShowRemoteConnectionDialog(_services.GetService<IRemoteConnectionService>());
                Invalidate();
            });
            await Task.Delay(300);
            await Capture("verify_06_modal_dialog.png");

            Dispatcher.UIThread.Post(() =>
            {
                AwAUI.Views.Dialogs.AwModalHost.DismissTop();
                CreateAndAddTab(path: Path.Combine(RuntimePaths.HomeDirectory, "Downloads"), select: false, bindAndInvalidate: false);
                Invalidate();
            });
            if (bgSvc != null)
            {
                var prevOpts2 = bgSvc.Options;
                try
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        ActiveTabState.Page = "Files";
                        ActiveList.IsInfoPanelVisible = true;
                        await bgSvc.SelectPresetAsync("nature-marigold");
                        ThemeStylesheet.Apply(dark: false, themedBackdrop: true);
                        Invalidate();
                    });
                    await Task.Delay(500);
                    await Capture("verify_07_multi_tabs_and_wallpaper.png");
                }
                finally
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (!prevOpts2.Enabled) bgSvc.Reset();
                        else if (!string.IsNullOrEmpty(prevOpts2.PresetId)) await bgSvc.SelectPresetAsync(prevOpts2.PresetId);
                        ThemeStylesheet.Apply(dark: false, themedBackdrop: bgSvc.IsActive);
                        Invalidate();
                    });
                }
            }

            // ── New 1:1 parity feature captures (verify_08..13) ──
            Dispatcher.UIThread.Post(() =>
            {
                ActiveTabState.Page = "Files";
                ActiveList.IsInfoPanelVisible = false;
                _showGroupPresetsPopup = false;
                _showGlobalSearch = false;
                _showSuperPreview = false;
                _showFileDelivery = false;
                ThemeStylesheet.Apply(dark: false);
                ActiveList.SetViewMode(ViewMode.Tree);
                Invalidate();
            });
            await Task.Delay(300);
            await Capture("verify_08_tree_view_expanded.png");

            Dispatcher.UIThread.Post(() =>
            {
                ActiveList.SetViewMode(ViewMode.List);
                if (_vm.Tabs.Count >= 2 && _vm.Groups.Count == 0)
                    _vm.CreateGroup([_vm.Tabs[0], _vm.Tabs[1]], "开发工作组");
                _showGroupPresetsPopup = true;
                Invalidate();
            });
            await Task.Delay(300);
            await Capture("verify_09_tab_groups_and_presets.png");

            Dispatcher.UIThread.Post(() =>
            {
                _showGroupPresetsPopup = false;
                CollectionManagerDialog.Show(_services.GetService<IFileTagService>(), () => Invalidate());
                Invalidate();
            });
            await Task.Delay(300);
            await Capture("verify_10_collection_manager.png");

            Dispatcher.UIThread.Post(() =>
            {
                AwModalHost.DismissTop();
                _globalSearchInitialQuery = "Desktop";
                _showGlobalSearch = true;
                Invalidate();
            });
            await Task.Delay(500);
            await Capture("verify_11_global_search_preview.png");

            Dispatcher.UIThread.Post(() =>
            {
                _showGlobalSearch = false;
                _globalSearchInitialQuery = "";
                _selectedEntry = ActiveList.Entries.FirstOrDefault(e => !e.IsDirectory) ?? ActiveList.Entries.FirstOrDefault();
                _showSuperPreview = _selectedEntry != null;
                Invalidate();
            });
            await Task.Delay(350);
            await Capture("verify_12_super_preview_header_bar.png");

            Dispatcher.UIThread.Post(() =>
            {
                _showSuperPreview = false;
                _showFileDelivery = true;
                Invalidate();
            });
            await Task.Delay(300);
            await Capture("verify_13_file_delivery_and_ops.png");

            Dispatcher.UIThread.Post(() =>
            {
                _showFileDelivery = false;
                Invalidate();
            });

            Console.WriteLine("[SMOKE] ALL DONE");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SMOKE ERROR] {ex}");
        }
    }

    private async Task RunInteractionVerifyAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"MacExplorer.AwAUI.LiveVerify.{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempRoot, "FolderA");
        var destDir = Path.Combine(tempRoot, "DestB");
        var fileA = Path.Combine(tempRoot, "sample.txt");
        var fileB = Path.Combine(tempRoot, "copyme.txt");
        var zipPath = Path.Combine(tempRoot, "arc.zip");
        var failures = new List<string>();
        void Check(bool ok, string label)
        {
            Console.WriteLine($"[VERIFY] {(ok ? "PASS" : "FAIL")}: {label}");
            if (!ok) failures.Add(label);
        }

        try
        {
            Directory.CreateDirectory(subDir);
            Directory.CreateDirectory(destDir);
            File.WriteAllText(fileA, "hello world");
            File.WriteAllText(fileB, "copy content");
            using (var z = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = z.CreateEntry("inside.txt");
                using var sw = new StreamWriter(entry.Open());
                sw.Write("from zip");
            }

            await Task.Delay(700);
            var root = Root;
#if !WINDOWS
            var isMacWindow = root?.Host?.Window is global::AwAUI.MacOS.MacWindow;
            Check(isMacWindow, $"Live MacWindow attached ({root?.Host?.Window?.GetType().Name})");
#else
            Check(root?.Host?.Window != null, $"Live Windows host attached ({root?.Host?.Window?.GetType().Name})");
#endif
            async Task OnUi(Action action) => await Dispatcher.UIThread.InvokeAsync(action);
            async Task<T> OnUiFunc<T>(Func<T> func) => await Dispatcher.UIThread.InvokeAsync(func);

            // 1. Navigate to temp folder in List view
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                ActiveTabState.Page = "Files";
                ActiveList.IsInfoPanelVisible = false;
                ActiveList.SetViewMode(ViewMode.List);
                await ActiveList.NavigateToAsync(tempRoot);
                Invalidate();
            });
            await Task.Delay(350);
            await OnUi(() => root?.RunFrame());

            // 2. Verify single-component DrawingSurface kept across ViewMode switch + Slot Morph!
            var surfaceBefore = _mountedFileListView?.SurfaceInstanceId ?? -1;
            var modeBefore = _mountedFileListView?.Mode;
            await OnUi(() =>
            {
                MotionHelpers.ForceReducedMotionForTesting = false;
                ActiveList.SetViewMode(ViewMode.Grid);
                Invalidate();
            });
            await Task.Delay(80);
            await OnUi(() => root?.RunFrame());
            var surfaceAfter = _mountedFileListView?.SurfaceInstanceId ?? -2;
            var morphActive = _mountedFileListView?.IsMorphActive ?? false;
            var morphProgress = _mountedFileListView?.MorphProgress ?? -1f;
            Check(surfaceBefore > 0 && surfaceBefore == surfaceAfter,
                $"DrawingSurface zero-rebuild across List->Grid (id={surfaceBefore}->{surfaceAfter}, prevMode={modeBefore})");
            Check(morphActive && morphProgress > 0f && morphProgress < 1f,
                $"Slot Morph active mid-transition after List->Grid (progress={morphProgress:0.###})");

            await Task.Delay(320);
            await OnUi(() => root?.RunFrame());
            Check(!(_mountedFileListView?.IsMorphActive ?? true), "Slot Morph settled cleanly after 320ms");

            // 3. Switch back to List view and verify REAL InputManager double-click on directory & ZIP!
            await OnUi(() =>
            {
                ActiveList.SetViewMode(ViewMode.List);
                Invalidate();
            });
            await Task.Delay(350);
            await OnUi(() => root?.RunFrame());

            static global::AwAUI.UI.Element? FindCanvas(global::AwAUI.UI.Element? el)
            {
                if (el == null) return null;
                if (el.Tag == "canvas" && el.IsFocusable && el.GetBoundingClientRect().Width > 200) return el;
                foreach (var ch in el.Children)
                    if (FindCanvas(ch) is { } found) return found;
                return null;
            }
            static void SendMouse(global::AwAUI.UI.UIRoot r0, global::AwAUI.Platform.RawPointerEventType type, global::AwAUI.Point pt, global::AwAUI.Platform.PointerButtons btns, TimeSpan ts)
            {
                r0.Input.DispatchPointer(new global::AwAUI.Platform.RawPointerEvent(
                    type, global::AwAUI.Platform.PointerType.Mouse, 1L, pt,
                    global::AwAUI.Platform.PointerButtons.Left, btns,
                    global::AwAUI.Platform.KeyModifiers.None, ts, 0f, 0f, 0f, false));
            }
            static global::AwAUI.UI.Element? FindInput(global::AwAUI.UI.Element? el)
            {
                if (el == null) return null;
                if (el is global::AwAUI.UI.InputElement || string.Equals(el.Tag, "input", StringComparison.OrdinalIgnoreCase)) return el;
                foreach (var ch in el.Children)
                    if (FindInput(ch) is { } found) return found;
                return null;
            }

            var canvasEl = await OnUiFunc(() => FindCanvas(root?.RootElement));
            Check(canvasEl != null, "Live FastFileListView DrawingSurface located in UIRoot");

            if (root != null && canvasEl != null)
            {
                var r = await OnUiFunc(() => canvasEl.GetBoundingClientRect());
                var targetEntry = ActiveList.Entries.FirstOrDefault(e => e.Name == "sample.txt");
                var sampleIdx = targetEntry != null ? ActiveList.Entries.ToList().FindIndex(e => e.FullPath == targetEntry.FullPath) : 0;
                var clickPt = new global::AwAUI.Point(r.X + 120f, r.Y + FileListHeaderView.ListTopInset + sampleIdx * FastFileListView.RowHeight + 15f);

                // Click once via real UIRoot.Input.DispatchPointer
                var t0 = TimeSpan.FromMilliseconds(Environment.TickCount64);
                await OnUi(() =>
                {
                    SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Down, clickPt, global::AwAUI.Platform.PointerButtons.Left, t0);
                    SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Up, clickPt, global::AwAUI.Platform.PointerButtons.None, t0 + TimeSpan.FromMilliseconds(15));
                });
                await Task.Delay(80);
                var focusedTag = await OnUiFunc(() =>
                {
                    root.RunFrame();
                    return root.FocusManager.FocusedElement?.Tag;
                });

                Check(_selectedEntry?.FullPath == targetEntry?.FullPath, $"Single click selected '{_selectedEntry?.Name}'");
                Check(focusedTag == "canvas", $"Focus retained on DrawingSurface after click ({focusedTag})");

                // 4. Press REAL Space key via UIRoot.Input.DispatchKey (Key.Space, logical=" ")
                var tKey = t0 + TimeSpan.FromMilliseconds(200);
                await OnUi(() =>
                {
                    root.Input.DispatchKey(new global::AwAUI.Platform.RawKeyEvent(
                        global::AwAUI.Platform.RawKeyEventType.Down, global::AwAUI.Platform.PhysicalKey.Space,
                        global::AwAUI.Platform.KeyModifiers.None, false, 49, tKey, " "));
                });
                await Task.Delay(120);
                await OnUi(() => root.RunFrame());
                Check(_showSuperPreview, "Space key opened SuperPreviewView via live UIRoot.Input.DispatchKey");

                // Press Space again to close SuperPreviewView
                await OnUi(() =>
                {
                    root.Input.DispatchKey(new global::AwAUI.Platform.RawKeyEvent(
                        global::AwAUI.Platform.RawKeyEventType.Down, global::AwAUI.Platform.PhysicalKey.Space,
                        global::AwAUI.Platform.KeyModifiers.None, false, 49, tKey + TimeSpan.FromMilliseconds(200), " "));
                });
                await Task.Delay(120);
                await OnUi(() => root.RunFrame());
                Check(!_showSuperPreview, "Space key closed SuperPreviewView via live UIRoot.Input.DispatchKey");

                // 4b. Focus search Input and press Space — MUST NOT open SuperPreviewView!
                await OnUi(() =>
                {
                    var searchEl = FindInput(root.RootElement);
                    if (searchEl != null)
                    {
                        searchEl.Focus();
                        root.Input.DispatchKey(new global::AwAUI.Platform.RawKeyEvent(
                            global::AwAUI.Platform.RawKeyEventType.Down, global::AwAUI.Platform.PhysicalKey.Space,
                            global::AwAUI.Platform.KeyModifiers.None, false, 49, tKey + TimeSpan.FromMilliseconds(350), " "));
                    }
                });
                await Task.Delay(100);
                await OnUi(() => root.RunFrame());
                Check(!_showSuperPreview, "Space inside search Input did NOT trigger SuperPreviewView");

                // 5. Real double-click on FolderA enters directory!
                var folderIdx = ActiveList.Entries.ToList().FindIndex(e => e.Name == "FolderA");
                if (folderIdx >= 0)
                {
                    var folderPt = new global::AwAUI.Point(r.X + 120f, r.Y + FileListHeaderView.ListTopInset + folderIdx * FastFileListView.RowHeight + 15f);
                    var td = tKey + TimeSpan.FromMilliseconds(500);
                    await OnUi(() =>
                    {
                        canvasEl.Focus();
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Down, folderPt, global::AwAUI.Platform.PointerButtons.Left, td);
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Up, folderPt, global::AwAUI.Platform.PointerButtons.None, td + TimeSpan.FromMilliseconds(20));
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Down, folderPt, global::AwAUI.Platform.PointerButtons.Left, td + TimeSpan.FromMilliseconds(120));
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Up, folderPt, global::AwAUI.Platform.PointerButtons.None, td + TimeSpan.FromMilliseconds(140));
                    });
                    await Task.Delay(400);
                    await OnUi(() => root.RunFrame());
                }
                Check(string.Equals(ActiveList.CurrentPath.TrimEnd('/'), subDir.TrimEnd('/'), StringComparison.Ordinal),
                    $"Double-click entered FolderA (currentPath={ActiveList.CurrentPath})");

                // 6. Navigate back and double-click arc.zip -> enters __archive: !
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    await ActiveList.NavigateToAsync(tempRoot);
                    Invalidate();
                });
                await Task.Delay(350);
                await OnUi(() => root.RunFrame());
                var zipIdx = ActiveList.Entries.ToList().FindIndex(e => e.Name == "arc.zip");
                if (zipIdx >= 0)
                {
                    await OnUi(() =>
                    {
                        var liveCanvas = FindCanvas(root.RootElement);
                        if (liveCanvas == null) return;
                        var zr = liveCanvas.GetBoundingClientRect();
                        var zipPt = new global::AwAUI.Point(zr.X + 120f, zr.Y + FileListHeaderView.ListTopInset + zipIdx * FastFileListView.RowHeight + 15f);
                        var tz = tKey + TimeSpan.FromMilliseconds(1500);
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Down, zipPt, global::AwAUI.Platform.PointerButtons.Left, tz);
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Up, zipPt, global::AwAUI.Platform.PointerButtons.None, tz + TimeSpan.FromMilliseconds(20));
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Down, zipPt, global::AwAUI.Platform.PointerButtons.Left, tz + TimeSpan.FromMilliseconds(120));
                        SendMouse(root, global::AwAUI.Platform.RawPointerEventType.Up, zipPt, global::AwAUI.Platform.PointerButtons.None, tz + TimeSpan.FromMilliseconds(140));
                    });
                    await Task.Delay(400);
                    await OnUi(() => root.RunFrame());
                }
                Check(ActiveList.CurrentPath.StartsWith(VirtualPath.ArchivePrefix, StringComparison.Ordinal),
                    $"Double-click entered ZIP archive (currentPath={ActiveList.CurrentPath})");
            }

            // 7. Live Drag & Drop Move + Option-Copy verification
            var moveOk = await ExecuteDroppedFilesAsync([fileA], destDir, forceCopy: false);
            Check(moveOk && !File.Exists(fileA) && File.Exists(Path.Combine(destDir, "sample.txt")),
                "Drop moved sample.txt into DestB");
            var copyOk = await ExecuteDroppedFilesAsync([fileB], destDir, forceCopy: true);
            Check(copyOk && File.Exists(fileB) && File.Exists(Path.Combine(destDir, "copyme.txt")),
                "Option-Drop copied copyme.txt into DestB while keeping original");

            // 8. Check MillerColumnsView single-surface & large dir FPS in live MacWindow
            var largeDir = Path.Combine(tempRoot, "BigDir");
            Directory.CreateDirectory(largeDir);
            for (var i = 0; i < 600; i++)
                File.WriteAllText(Path.Combine(largeDir, $"f-{i:0000}.txt"), "x");

            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                ActiveList.SetViewMode(ViewMode.List);
                await ActiveList.NavigateToAsync(largeDir);
                Invalidate();
            });
            await Task.Delay(450);
            var fpsSw = System.Diagnostics.Stopwatch.StartNew();
            const int frames = 30;
            for (var i = 0; i < frames; i++)
            {
                await OnUi(() => root?.RunFrame());
                await Task.Delay(1);
            }
            fpsSw.Stop();
            var fps = frames / Math.Max(0.001, fpsSw.Elapsed.TotalSeconds);
            Check(fps >= 20, $"600-entry live MacWindow List throughput: {fps:0.#} FPS ({fpsSw.ElapsedMilliseconds}ms / {frames} frames)");

            await OnUi(() =>
            {
                ActiveList.SetViewMode(ViewMode.Column);
                Invalidate();
            });
            await Task.Delay(350);
            await OnUi(() => root?.RunFrame());
            Check(_mountedMillerView?.UsesSingleSurfacePerColumn == true, "MillerColumnsView live single-surface DrawingSurface active");

            Console.WriteLine(failures.Count == 0
                ? "[VERIFY] ALL LIVE CHECKS PASSED"
                : $"[VERIFY] {failures.Count} FAILED: {string.Join("; ", failures)}");
            Environment.Exit(failures.Count == 0 ? 0 : 1);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VERIFY ERROR] {ex}");
            Environment.Exit(2);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    public void NavigateFromExternal(string path)
        => Dispatcher.UIThread.Post(() => NavigateTo(path));

    public void OpenPathFromExternal(string path, bool isDirectory)
        => Dispatcher.UIThread.Post(() => OpenPathOrArchive(path, isDirectory));

    /// <summary>
    /// Hit-tests whether a left mouse-down at <paramref name="windowPoint"/> starts on a draggable
    /// local file item so macOS delays window ordering and keeps the window below foreground apps during drag.
    /// </summary>
    public bool CanBeginBackgroundFileDragAt(global::AwAUI.Point windowPoint)
    {
        if (_pendingRenamePath != null
            || _showSuperPreview
            || _showCopilot
            || _showGlobalSearch
            || _showTaskOverlay
            || _showFileDelivery
            || _showSubscription
            || _contextMenu != null
            || IsNativeContextMenuOpen
            || _showPaneLayoutPopup
            || _showGroupPresetsPopup
            || AwModalHost.HasOpenModal)
            return false;

        if (_vm.IsMultiPane && _vm.VisiblePanes.Count > 1)
        {
            for (var i = 0; i < _vm.VisiblePanes.Count; i++)
            {
                var paneTab = _vm.VisiblePanes[i];
                var paneState = GetOrCreateTabState(paneTab);
                if (!IsFileContentSurfaceActive(paneState, paneTab.FileList)) continue;
                var hit = paneTab.FileList.ViewMode switch
                {
                    ViewMode.Column => paneState.MountedMillerView?.CanBeginBackgroundDragAtWindowPoint(windowPoint) ?? false,
                    ViewMode.Gallery => paneState.MountedGalleryView?.CanBeginBackgroundDragAtWindowPoint(windowPoint) ?? false,
                    _ => paneState.MountedFileListView?.CanBeginBackgroundDragAtWindowPoint(windowPoint) ?? false
                };
                if (hit) return true;
            }
            return false;
        }

        if (!IsFileContentSurfaceActive(ActiveTabState, ActiveList))
            return false;

        return ActiveList.ViewMode switch
        {
            ViewMode.Column => _mountedMillerView?.CanBeginBackgroundDragAtWindowPoint(windowPoint) ?? false,
            ViewMode.Gallery => _mountedGalleryView?.CanBeginBackgroundDragAtWindowPoint(windowPoint) ?? false,
            _ => _mountedFileListView?.CanBeginBackgroundDragAtWindowPoint(windowPoint) ?? false
        };
    }

    private async Task RunRealTestIpcLoopAsync(string ipcDir)
    {
        Directory.CreateDirectory(ipcDir);
        var cmdPath = Path.Combine(ipcDir, "cmd.txt");
        var respPath = Path.Combine(ipcDir, "resp.json");
        var tmpResp = Path.Combine(ipcDir, "resp.json.tmp");
        Console.WriteLine($"[REAL-TEST-IPC] listening in {ipcDir}");

        while (true)
        {
            try
            {
                if (!File.Exists(cmdPath))
                {
                    await Task.Delay(25).ConfigureAwait(false);
                    continue;
                }
                var line = (await File.ReadAllTextAsync(cmdPath).ConfigureAwait(false)).Trim();
                File.Delete(cmdPath);
                if (string.IsNullOrEmpty(line)) continue;

                var body = await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    try { return await HandleRealTestCommandAsync(line); }
                    catch (Exception ex) { return $"{{\"ok\":false,\"error\":\"{EscapeJson(ex.Message)}\"}}"; }
                });
                await File.WriteAllTextAsync(tmpResp, body).ConfigureAwait(false);
                File.Move(tmpResp, respPath, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[REAL-TEST-IPC] error: {ex.Message}");
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    private async Task<string> HandleRealTestCommandAsync(string line)
    {
        var parts = line.Split('\t');
        var cmd = parts[0].ToLowerInvariant();
        var fl = ActiveList;

        switch (cmd)
        {
            case "state":
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "navigate" when parts.Length >= 2:
                ActiveTabState.Page = "Files";
                await fl.NavigateToAsync(parts[1]);
                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Invalidate();
                    Root?.RunFrame();
                    return BuildRealTestStateJson();
                });

            case "newtab":
            {
                var target = parts.Length >= 2 ? parts[1] : VirtualPath.Home;
                if (string.Equals(target, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase))
                {
                    OpenSettingsTab();
                }
                else if (string.Equals(target, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase))
                {
                    OpenDisksTab();
                }
                else if (VirtualPath.TryParsePluginPath(target, out var pluginId, out var surfaceId))
                {
                    OpenPluginSurface(pluginId, surfaceId);
                }
                else
                {
                    var isHome = VirtualPath.IsHomePath(target);
                    var tab = CreateAndAddTab(path: isHome ? null : target, select: true, openHome: isHome);
                    if (tab != null && !isHome && Directory.Exists(target))
                        await tab.FileList.NavigateToAsync(target);
                }
                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Invalidate();
                    Root?.RunFrame();
                    return BuildRealTestStateJson();
                });
            }

            case "selecttab" when parts.Length >= 2 && int.TryParse(parts[1], out var tabIdx):
                SelectTabAt(tabIdx);
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "viewmode" when parts.Length >= 2 && Enum.TryParse<ViewMode>(parts[1], true, out var mode):
                fl.SetViewMode(mode);
                Invalidate();
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "treeexpand" when parts.Length >= 2:
            {
                var expanded = _mountedFileListView?.ToggleTreeExpand(parts[1]) ?? false;
                await Task.Delay(250).ConfigureAwait(false);
                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Invalidate();
                    Root?.RunFrame();
                    return $"{{\"ok\":true,\"expanded\":{(expanded ? "true" : "false")},\"isExpanded\":{(_mountedFileListView?.IsTreeExpanded(parts[1]) == true ? "true" : "false")}}}";
                });
            }

            case "creategroup" when parts.Length >= 2:
            {
                var pinSvc = _services.GetRequiredService<IPinnedFolderService>();
                var gid = await pinSvc.CreateGroupAsync(parts[1]);
                Invalidate();
                Root?.RunFrame();
                return $"{{\"ok\":true,\"groupId\":{gid}}}";
            }

            case "deletegroup" when parts.Length >= 2 && int.TryParse(parts[1], out var delGid):
            {
                var pinSvc = _services.GetRequiredService<IPinnedFolderService>();
                await pinSvc.DeleteGroupAsync(delGid);
                Invalidate();
                Root?.RunFrame();
                return "{\"ok\":true}";
            }

            case "togglecollapse" when parts.Length >= 2 && int.TryParse(parts[1], out var colGid):
                fl.ToggleCustomGroupCollapsed(colGid);
                Invalidate();
                Root?.RunFrame();
                return "{\"ok\":true}";

            case "pin" when parts.Length >= 2:
            {
                var pinSvc = _services.GetRequiredService<IPinnedFolderService>();
                var p = parts[1];
                var gid = parts.Length >= 3 && int.TryParse(parts[2], out var parsedG) ? parsedG : 0;
                var name = Path.GetFileName(p.TrimEnd('/', '\\'));
                await pinSvc.PinAsync(p, string.IsNullOrEmpty(name) ? p : name, gid);
                await Task.Delay(120);
                Invalidate();
                Root?.RunFrame();
                return BuildRealTestStateJson();
            }

            case "expandsection" when parts.Length >= 2:
                _mountedSidebarView?.SetSectionCollapsed(parts[1], false);
                Invalidate();
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "unpin" when parts.Length >= 2:
            {
                var pinSvc = _services.GetRequiredService<IPinnedFolderService>();
                await pinSvc.UnpinAsync(parts[1]);
                Invalidate();
                Root?.RunFrame();
                return "{\"ok\":true}";
            }

            case "clearstaging":
                _services.GetService<FileDeliveryService>()?.ClearStaging();
                return "{\"ok\":true}";

            case "showdeliverydrop":
#if !WINDOWS
                MacExplorer.AwAUI.Platform.MacOS.AwFileDeliveryController.Current?.ShowDropWindow();
#endif
                return BuildRealTestStateJson();

            case "hidedeliverydrop":
#if !WINDOWS
                MacExplorer.AwAUI.Platform.MacOS.AwFileDeliveryController.Current?.HideDropWindow();
#endif
                return BuildRealTestStateJson();

            case "showdeliverypopover":
#if !WINDOWS
                MacExplorer.AwAUI.Platform.MacOS.AwFileDeliveryController.Current?.ShowPopover();
#endif
                return BuildRealTestStateJson();

            case "hidedeliverypopover":
#if !WINDOWS
                MacExplorer.AwAUI.Platform.MacOS.AwFileDeliveryController.Current?.HidePopover();
#endif
                return BuildRealTestStateJson();

            case "resetsidebar":
                fl.ResetSidebarDefaults();
                WorkspaceSidebarPreferences.SetWidthDeferred(_services.GetService<ISettingsService>(), 240);
                if (_mountedSidebarView != null) _mountedSidebarView.SidebarWidth = 240;
                Invalidate();
                Root?.RunFrame();
                return "{\"ok\":true}";

            case "setrail" when parts.Length >= 2 && bool.TryParse(parts[1], out var rail):
                SetRailMode(rail);
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "createtabgroup" when parts.Length >= 2:
            {
                var targetTabs = parts.Length >= 3
                    ? parts[2].Split(',', StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => int.TryParse(s, out var idx) && idx >= 0 && idx < _vm.Tabs.Count ? _vm.Tabs[idx] : null)
                        .OfType<ExplorerTabViewModel>()
                        .ToArray()
                    : (_vm.SelectedTab != null ? [_vm.SelectedTab] : []);
                if (targetTabs.Length > 0)
                {
                    var tg = _vm.CreateGroup(targetTabs, parts[1]);
                    Invalidate();
                    Root?.RunFrame();
                    return $"{{\"ok\":true,\"tabGroupId\":\"{EscapeJson(GroupIdOf(tg))}\",\"color\":\"{EscapeJson(GroupColorHex(tg))}\"}}";
                }
                return "{\"ok\":false,\"error\":\"no selected tab\"}";
            }

            case "toggletabgroup" when parts.Length >= 2:
                if (FindVmGroup(parts[1]) is { } toggleGrp)
                    _vm.ToggleGroup(toggleGrp);
                Invalidate();
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "setwindowframe" when parts.Length >= 5:
#if !WINDOWS
                if (Root?.Host?.Window is global::AwAUI.MacOS.MacWindow mw
                    && double.TryParse(parts[1], out var wx)
                    && double.TryParse(parts[2], out var wy)
                    && double.TryParse(parts[3], out var ww)
                    && double.TryParse(parts[4], out var wh))
                {
                    MacWindowChromeBridge.SetWindowFrameScreenCg(mw, wx, wy, ww, wh);
                    Root.RunFrame();
                }
#endif
                return BuildRealTestStateJson();

            case "activate":
#if !WINDOWS
                if (Root?.Host?.Window is global::AwAUI.MacOS.MacWindow mwAct)
                {
                    mwAct.Activate();
                    MacWindowChromeBridge.EnsureKeyAndFirstResponder(mwAct);
                }
#else
                Root?.Host?.Window?.Activate();
#endif
                return "{\"ok\":true}";

            case "closesuperpreview":
                SetSuperPreviewOpen(false);
                Root?.RunFrame();
                return "{\"ok\":true}";

            case "opensettings":
                OpenSettingsTab(
                    parts.Length >= 2 && !string.IsNullOrEmpty(parts[1]) ? parts[1] : null,
                    parts.Length >= 3 && !string.IsNullOrEmpty(parts[2]) ? parts[2] : null,
                    parts.Length >= 4 && !string.IsNullOrEmpty(parts[3]) ? parts[3] : null);
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "opendisks":
                OpenDisksTab();
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "contextmenu":
            {
                var target = parts.Length >= 2 ? parts[1] : "";
                var x = parts.Length >= 3 && float.TryParse(parts[2], out var px) ? px : 320f;
                var y = parts.Length >= 4 && float.TryParse(parts[3], out var py) ? py : 190f;
                FileSystemEntry? entry = null;
                if (!string.Equals(target, "blank", StringComparison.OrdinalIgnoreCase))
                {
                    entry = !string.IsNullOrEmpty(target)
                        ? fl.Entries.FirstOrDefault(e => string.Equals(e.FullPath, target, StringComparison.Ordinal) || string.Equals(e.Name, target, StringComparison.OrdinalIgnoreCase))
                        : fl.Entries.FirstOrDefault();
                    if (entry != null) SetSingleSelection(fl, entry);
                }
                OpenEntryContextMenu(fl, entry, new global::AwAUI.Point(x, y));
                Root?.RunFrame();
                return BuildRealTestStateJson();
            }

            case "dismissmenu":
                DismissContextMenu();
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "millerinfo":
                fl.EnsureRootColumnInitialized();
                Root?.RunFrame();
                return BuildMillerInfoJson(fl);

            case "millerclick" when parts.Length >= 3 && int.TryParse(parts[1], out var mCol):
            {
                fl.EnsureRootColumnInitialized();
                var mEntries = fl.GetEntriesForColumn(mCol);
                var mTarget = mEntries.FirstOrDefault(e => string.Equals(e.Name, parts[2], StringComparison.OrdinalIgnoreCase)
                    || string.Equals(e.FullPath, parts[2], StringComparison.Ordinal));
                if (mTarget == null)
                    return $"{{\"ok\":false,\"error\":\"entry not found in col {mCol}: {EscapeJson(parts[2])}\"}}";
                fl.SelectSingleColumnEntry(mCol, mTarget);
                SyncSelectionFromFileList(fl);
                Invalidate();
                await Task.Delay(250).ConfigureAwait(false);
                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Root?.RunFrame();
                    return BuildMillerInfoJson(fl);
                });
            }

            case "millerblank" when parts.Length >= 2 && int.TryParse(parts[1], out var bCol):
                fl.FocusColumn(bCol, trimRight: true, clearSelection: true);
                SyncSelectionFromFileList(fl);
                Invalidate();
                Root?.RunFrame();
                return BuildMillerInfoJson(fl);

            case "millerctx" when parts.Length >= 3 && int.TryParse(parts[1], out var cCol):
            {
                fl.EnsureRootColumnInitialized();
                var cEntries = fl.GetEntriesForColumn(cCol);
                FileSystemEntry? cEntry = null;
                if (!string.Equals(parts[2], "blank", StringComparison.OrdinalIgnoreCase))
                {
                    cEntry = cEntries.FirstOrDefault(e => string.Equals(e.Name, parts[2], StringComparison.OrdinalIgnoreCase)
                        || string.Equals(e.FullPath, parts[2], StringComparison.Ordinal));
                    if (cEntry == null)
                        return $"{{\"ok\":false,\"error\":\"entry not found in col {cCol}: {EscapeJson(parts[2])}\"}}";
                }
                var cx = parts.Length >= 4 && float.TryParse(parts[3], out var cpx) ? cpx : 340f;
                var cy = parts.Length >= 5 && float.TryParse(parts[4], out var cpy) ? cpy : 220f;
                OpenColumnContextMenu(fl, cCol, cEntry, new global::AwAUI.Point(cx, cy));
                await Task.Delay(120).ConfigureAwait(false);
                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    Root?.RunFrame();
                    return $"{{\"ok\":true,\"inWindowOpen\":{(_contextMenu != null ? "true" : "false")},\"nativeOpen\":{(IsNativeContextMenuOpen ? "true" : "false")},\"lastOpenMs\":{_lastContextMenuOpenTickMs}}}";
                });
            }

            case "ctxmenuinfo":
                Root?.RunFrame();
                return $"{{\"ok\":true,\"inWindowOpen\":{(_contextMenu != null ? "true" : "false")},\"nativeOpen\":{(IsNativeContextMenuOpen ? "true" : "false")},\"lastOpenMs\":{_lastContextMenuOpenTickMs}}}";

            case "opensubmenu" when parts.Length >= 2:
            {
#if !WINDOWS
                var opened = _nativeContextMenu?.TryOpenSubmenuByLabel(parts[1]) == true;
#else
                var opened = false;
#endif
                Root?.RunFrame();
                return $"{{\"ok\":{(opened ? "true" : "false")}}}";
            }

            case "superpreview" when parts.Length >= 2:
            {
                var p = parts[1];
                var entry = fl.Entries.FirstOrDefault(e => string.Equals(e.FullPath, p, StringComparison.Ordinal));
                if (entry == null && (File.Exists(p) || Directory.Exists(p)))
                {
                    var isDir = Directory.Exists(p);
                    var fi = isDir ? null : new FileInfo(p);
                    var di = isDir ? new DirectoryInfo(p) : null;
                    entry = new FileSystemEntry
                    {
                        Name = Path.GetFileName(p.TrimEnd('/')),
                        FullPath = p,
                        IsDirectory = isDir,
                        Extension = isDir ? "" : Path.GetExtension(p),
                        Size = fi?.Length ?? 0,
                        Created = fi?.CreationTime ?? di?.CreationTime ?? DateTime.Now,
                        LastModified = fi?.LastWriteTime ?? di?.LastWriteTime ?? DateTime.Now
                    };
                }
                if (entry == null)
                    return $"{{\"ok\":false,\"error\":\"entry not found: {EscapeJson(p)}\"}}";
                _selectedEntry = entry;
                _showSuperPreview = true;
                Invalidate();
                Root?.RunFrame();
                return BuildRealTestStateJson();
            }

            case "focuslist":
                _mountedFileListView?.FocusSurface();
                Root?.RunFrame();
                return "{\"ok\":true}";

            case "grouppresets":
                ToggleGroupPresetsPopup();
                Root?.RunFrame();
                return $"{{\"ok\":true,\"groupPresetsOpen\":{(_showGroupPresetsPopup ? "true" : "false")},\"paneLayoutOpen\":{(_showPaneLayoutPopup ? "true" : "false")}}}";

            case "panelayout" when parts.Length >= 2 && Enum.TryParse<PaneLayout>(parts[1], true, out var reqLayout):
                ApplyPaneLayout(reqLayout);
                Root?.RunFrame();
                return BuildRealTestStateJson();

            case "panelayout":
                TogglePaneLayoutPopup();
                Root?.RunFrame();
                return $"{{\"ok\":true,\"groupPresetsOpen\":{(_showGroupPresetsPopup ? "true" : "false")},\"paneLayoutOpen\":{(_showPaneLayoutPopup ? "true" : "false")}}}";

            case "toolbardrop" when parts.Length >= 2:
                CloseAllLightPopovers(except: "toolbar");
                _mountedToolbarView?.OpenDropdown(parts[1]);
                Invalidate();
                Root?.RunFrame();
                return $"{{\"ok\":true,\"toolbarDrop\":\"{EscapeJson(parts[1])}\"}}";

            case "inwindowctxmenu":
            {
                var prev = _useInWindowContextMenuForCapture;
                _useInWindowContextMenuForCapture = true;
                var x = parts.Length >= 2 && float.TryParse(parts[1], out var px) ? px : 360f;
                var y = parts.Length >= 3 && float.TryParse(parts[2], out var py) ? py : 210f;
                OpenEntryContextMenu(fl, fl.Entries.FirstOrDefault(), new global::AwAUI.Point(x, y));
                _useInWindowContextMenuForCapture = prev;
                Root?.RunFrame();
                return "{\"ok\":true}";
            }

            case "dismissallpopovers":
                DismissContextMenu();
                CloseAllLightPopovers();
                AwModalHost.CloseAll();
                Invalidate();
                Root?.RunFrame();
                return "{\"ok\":true}";

            case "pluginlist":
            {
                var pm = _services.GetService<PluginManager>();
                if (pm == null) return "{\"ok\":false,\"error\":\"no PluginManager\"}";
                var sb = new System.Text.StringBuilder("{\"ok\":true,\"plugins\":[");
                for (var i = 0; i < pm.Plugins.Count; i++)
                {
                    var p = pm.Plugins[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"id\":\"").Append(EscapeJson(p.Manifest.Id))
                      .Append("\",\"name\":\"").Append(EscapeJson(p.Manifest.Name))
                      .Append("\",\"version\":\"").Append(EscapeJson(p.Manifest.Version))
                      .Append("\",\"enabled\":").Append(p.Enabled ? "true" : "false")
                      .Append(",\"builtIn\":").Append(p.IsBuiltIn ? "true" : "false")
                      .Append(",\"running\":").Append(p.Running ? "true" : "false")
                      .Append(",\"commands\":").Append(p.Manifest.Commands?.Length ?? 0)
                      .Append(",\"sidebar\":").Append(p.Manifest.Contributions?.SidebarItems?.Length ?? 0)
                      .Append(",\"decorations\":").Append(p.Manifest.Contributions?.FileDecorations != null ? "true" : "false")
                      .Append(",\"dynamicMenus\":").Append(p.Manifest.Contributions?.ContextMenus?.Length ?? 0)
                      .Append(",\"previews\":").Append(p.Manifest.Contributions?.Previews?.Length ?? 0)
                      .Append('}');
                }
                sb.Append("]}");
                return sb.ToString();
            }

            case "pluginbadges":
            {
                var coord = _services.GetService<PluginContributionCoordinator>();
                if (coord == null) return "{\"ok\":false,\"error\":\"no coordinator\"}";
                await coord.RefreshSidebarBadgesAsync(CancellationToken.None).ConfigureAwait(true);
                var items = coord.GetSidebarItems();
                var sb = new System.Text.StringBuilder("{\"ok\":true,\"items\":[");
                for (var i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"pluginId\":\"").Append(EscapeJson(it.PluginId))
                      .Append("\",\"surfaceId\":\"").Append(EscapeJson(it.SurfaceId))
                      .Append("\",\"title\":\"").Append(EscapeJson(it.Title))
                      .Append("\",\"badgeCount\":").Append(it.BadgeCount)
                      .Append(",\"tooltip\":\"").Append(EscapeJson(it.BadgeTooltip ?? ""))
                      .Append("\"}");
                }
                sb.Append("]}");
                return sb.ToString();
            }

            case "plugindec" when parts.Length >= 2:
            {
                var coord = _services.GetService<PluginContributionCoordinator>();
                if (coord == null) return "{\"ok\":false,\"error\":\"no coordinator\"}";
                var dir = parts[1];
                var entries = Directory.Exists(dir)
                    ? Directory.EnumerateFileSystemEntries(dir).Take(50).Select(p => new FileSystemEntry
                    {
                        Name = Path.GetFileName(p),
                        FullPath = p,
                        IsDirectory = Directory.Exists(p)
                    }).ToArray()
                    : [];
                var badges = await coord.DecorateDirectoryAsync(dir, entries, CancellationToken.None).ConfigureAwait(true);
                var sb = new System.Text.StringBuilder("{\"ok\":true,\"count\":").Append(badges.Count).Append(",\"items\":{");
                var idx = 0;
                foreach (var (name, badge) in badges)
                {
                    if (idx++ > 0) sb.Append(',');
                    sb.Append('"').Append(EscapeJson(name)).Append("\":{\"text\":\"").Append(EscapeJson(badge.Text))
                      .Append("\",\"color\":\"").Append(EscapeJson(badge.Color)).Append("\"}");
                }
                sb.Append("}}");
                return sb.ToString();
            }

            case "openplugin" when parts.Length >= 3:
            {
                var pid = parts[1];
                var sid = parts[2];
                PendingPluginSurfaceLaunch? launch = null;
                if (parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3]))
                {
                    var files = parts[3].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(p => new MacExplorer.PluginSdk.PluginFile(p, "local", Directory.Exists(p)))
                        .ToArray();
                    if (files.Length > 0)
                    {
                        var pm = _services.GetRequiredService<PluginManager>();
                        var session = await pm.OpenSurfaceSessionAsync(pid, files, CancellationToken.None).ConfigureAwait(true);
                        var inv = new MacExplorer.PluginSdk.PluginInvocation(Guid.NewGuid().ToString("N"), sid, files, session.WorkDirectory) { Culture = "zh-CN" };
                        var schema = await session.OpenSurfaceV2Async(sid, inv, null, null, TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(true);
                        launch = new PendingPluginSurfaceLaunch(pid, sid, session, inv, InitialSchemaV2: schema);
                    }
                }
                OpenPluginSurface(pid, sid, launch);
                Root?.RunFrame();
                return "{\"ok\":true}";
            }

            case "openpluginmodal" when parts.Length >= 3:
            {
                var pid = parts[1];
                var cmdId = parts[2];
                var filePaths = parts.Length >= 4 && !string.IsNullOrWhiteSpace(parts[3])
                    ? parts[3].Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    : [];
                var pluginFiles = filePaths.Select(p => new MacExplorer.PluginSdk.PluginFile(p, "local", Directory.Exists(p))).ToArray();
                var pm = _services.GetRequiredService<PluginManager>();
                var plugin = pm.Plugins.FirstOrDefault(p => string.Equals(p.Manifest.Id, pid, StringComparison.Ordinal));
                var cmdObj = plugin?.Manifest.Commands?.FirstOrDefault(c => string.Equals(c.Id, cmdId, StringComparison.Ordinal));
                if (cmdObj == null) return $"{{\"ok\":false,\"error\":\"command not found: {EscapeJson(pid)}:{EscapeJson(cmdId)}\"}}";
                var exec = _services.GetRequiredService<PluginCommandExecutor>();
                var host = new PluginExecutionHost(
                    App.DesktopLifetime.MainWindow,
                    fl,
                    () => !IsMounted,
                    () => fl.CurrentPath ?? "",
                    () => fl.RefreshAsync(),
                    _ => { },
                    msg => fl.StatusText = msg,
                    CancellationToken.None,
                    OpenSurfaceTab: (s, inv, sc) => fl.OpenPreparedPluginSurfaceTabAsync(s, inv, sc),
                    OpenSurfaceV2Tab: (s, inv, sc) => fl.OpenPreparedPluginSurfaceV2TabAsync(s, inv, sc));
                var execTask = exec.ExecuteAsync(pid, cmdObj, pluginFiles, host);
                _ = execTask.ContinueWith(t =>
                {
                    if (t.IsFaulted) Console.WriteLine($"[IPC PLUGIN CMD ERROR] {t.Exception?.GetBaseException().Message}");
                    else Console.WriteLine($"[IPC PLUGIN CMD DONE] {pid}:{cmdId} ok={t.Result.Success} msg={t.Result.Message}");
                });
                Root?.RunFrame();
                return $"{{\"ok\":true,\"started\":true,\"pluginId\":\"{EscapeJson(pid)}\",\"commandId\":\"{EscapeJson(cmdId)}\"}}";
            }

            case "pluginstatus":
            {
                var st = ActiveTabState;
                var modals = AwModalHost.Snapshot();
                var topModal = modals.Count > 0 ? modals[^1] : null;
                var sv = st.PluginSurface;
                var keys = sv?.GetDataModelSnapshot().Keys.Take(40).ToArray() ?? [];
                return $"{{\"ok\":true,\"page\":\"{EscapeJson(st.Page)}\",\"pluginId\":\"{EscapeJson(sv?.PluginId ?? st.PluginId ?? "")}\",\"surfaceId\":\"{EscapeJson(sv?.SurfaceId ?? st.SurfaceId ?? "")}\",\"loading\":{(st.PluginSurfaceLoading ? "true" : "false")},\"error\":\"{EscapeJson(st.PluginSurfaceError ?? "")}\",\"title\":\"{EscapeJson(sv?.CurrentTitle ?? st.PluginTitle ?? "")}\",\"hasLiveSession\":{(sv?.HasLiveSession == true ? "true" : "false")},\"registryCount\":{sv?.Renderer?.ActiveRegistryCount ?? 0},\"headerActions\":{sv?.CurrentHeaderActions.Count() ?? 0},\"modalOpen\":{(topModal != null ? "true" : "false")},\"modalTitle\":\"{EscapeJson(topModal?.Title ?? "")}\",\"dataKeys\":[\"{string.Join("\",\"", keys.Select(k => EscapeJson(k)))}\"]}}";
            }

            case "pluginevent" when parts.Length >= 2:
            {
                var sv = ActiveTabState.PluginSurface;
                if (sv == null) return "{\"ok\":false,\"error\":\"no active PluginSurface\"}";
                var actionId = parts[1];
                Dictionary<string, System.Text.Json.JsonElement>? payload = null;
                if (parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]))
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(parts[2]);
                    payload = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.Ordinal);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                        payload[prop.Name] = prop.Value.Clone();
                }
                var capturedPayload = payload;
                await sv.DispatchExternalEventAsync(actionId, capturedPayload).ConfigureAwait(false);
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => Root?.RunFrame());
                return $"{{\"ok\":true,\"actionId\":\"{EscapeJson(actionId)}\",\"registryCount\":{sv.Renderer?.ActiveRegistryCount ?? 0}}}";
            }

            case "openpreview" when parts.Length >= 2:
            {
                var targetPath = parts[1];
                var isDir = Directory.Exists(targetPath);
                OpenSuperPreviewForHomePath(targetPath);
                Root?.RunFrame();
                return $"{{\"ok\":true,\"previewOpen\":{(_showSuperPreview ? "true" : "false")},\"isDir\":{(isDir ? "true" : "false")}}}";
            }

            case "closepreview":
                _showSuperPreview = false;
                Invalidate();
                Root?.RunFrame();
                return "{\"ok\":true}";

            case "installplugin" when parts.Length >= 2:
            {
                var pkgPath = parts[1];
                var pm = _services.GetRequiredService<PluginManager>();
                var installed = await pm.InstallAsync(pkgPath, "local", CancellationToken.None).ConfigureAwait(true);
                return $"{{\"ok\":true,\"id\":\"{EscapeJson(installed.Manifest.Id)}\",\"version\":\"{EscapeJson(installed.Manifest.Version)}\"}}";
            }

            case "dismissmodal":
                AwModalHost.DismissTop();
                Invalidate();
                Root?.RunFrame();
                return "{\"ok\":true}";

            case "captureframe" when parts.Length >= 2:
            {
#if !WINDOWS
                var outFile = parts[1];
                Directory.CreateDirectory(Path.GetDirectoryName(outFile) ?? ".");
                if (Root?.Host?.Window is global::AwAUI.MacOS.MacWindow macCap)
                {
                    Invalidate();
                    Root?.RunFrame();
                    using var bmp = macCap.CaptureContent();
                    if (bmp != null)
                    {
                        using var compat = new Avalonia.Media.Imaging.Bitmap(bmp);
                        compat.Save(outFile);
                        return $"{{\"ok\":true,\"width\":{bmp.Width},\"height\":{bmp.Height}}}";
                    }
                }
#endif
                return "{\"ok\":false,\"error\":\"capture failed\"}";
            }

            case "quit":
                var quitTask = Task.Run(async () => { await Task.Delay(80); Environment.Exit(0); });
                GC.KeepAlive(quitTask);
                return "{\"ok\":true}";

            default:
                return $"{{\"ok\":false,\"error\":\"unknown command: {EscapeJson(cmd)}\"}}";
        }
    }

    private string BuildMillerInfoJson(FileListViewModel fl)
    {
        var sb = new System.Text.StringBuilder(1024);
        sb.Append("{\"ok\":true,\"columnCount\":").Append(fl.MillerColumns.Count);
        sb.Append(",\"mountedColumnCount\":").Append(_mountedMillerView?.ColumnCount ?? -1);
        sb.Append(",\"activeColumnIndex\":").Append(fl.ActiveColumnIndex);
        sb.Append(",\"inlineDetailVisible\":").Append(fl.IsColumnInlinePreviewVisible ? "true" : "false");
        sb.Append(",\"inlineDetailShowing\":").Append(_mountedMillerView?.IsInlineDetailShowing == true ? "true" : "false");
        sb.Append(",\"drawCount\":").Append(_mountedMillerView?.ColumnSurfaceDrawCount ?? -1);
        sb.Append(",\"isStackAnimating\":").Append(_mountedMillerView?.IsStackAnimating == true ? "true" : "false");
        sb.Append(",\"selectedPath\":\"").Append(EscapeJson(fl.SelectedEntries.LastOrDefault()?.FullPath ?? "")).Append('"');
        sb.Append(",\"inWindowMenuOpen\":").Append(_contextMenu != null ? "true" : "false");
        sb.Append(",\"nativeMenuOpen\":").Append(IsNativeContextMenuOpen ? "true" : "false");
        sb.Append(",\"columns\":[");
        for (var i = 0; i < fl.MillerColumns.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var c = fl.MillerColumns[i];
            sb.Append("{\"index\":").Append(i)
              .Append(",\"path\":\"").Append(EscapeJson(c.DirectoryPath)).Append('"')
              .Append(",\"entryCount\":").Append(c.Entries.Count)
              .Append(",\"expandedChildPath\":\"").Append(EscapeJson(c.ExpandedChildPath ?? "")).Append('"')
              .Append(",\"isLoading\":").Append(c.IsLoading ? "true" : "false")
              .Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private string BuildRealTestStateJson()
    {
#if !WINDOWS
        var mac = Root?.Host?.Window as global::AwAUI.MacOS.MacWindow;
        global::AwAUI.Rect ToScreen(global::AwAUI.Rect r)
            => mac != null ? MacWindowChromeBridge.WindowRectToScreenCg(mac, r) : r;

        var winRect = mac != null ? MacWindowChromeBridge.GetWindowFrameScreenCg(mac) : default;
        var keyState = mac != null ? MacWindowChromeBridge.DescribeKeyState(mac) : "";
#else
        global::AwAUI.Rect ToScreen(global::AwAUI.Rect r) => r;
        var winRect = default(global::AwAUI.Rect);
        var keyState = "";
#endif
        var fl = ActiveList;
        var sb = new System.Text.StringBuilder(4096);
        sb.Append("{\"ok\":true,\"pid\":").Append(Environment.ProcessId);
        sb.Append(",\"window\":"); AppendRect(sb, winRect);
        sb.Append(",\"activePage\":\"").Append(EscapeJson(ActivePage)).Append('"');
        sb.Append(",\"currentPath\":\"").Append(EscapeJson(fl.CurrentPath)).Append('"');
        sb.Append(",\"selectedPath\":\"").Append(EscapeJson(_selectedEntry?.FullPath ?? "")).Append('"');
        sb.Append(",\"viewMode\":\"").Append(fl.ViewMode).Append('"');
        sb.Append(",\"superPreviewOpen\":").Append(_showSuperPreview ? "true" : "false");
        sb.Append(",\"focusedTag\":\"").Append(EscapeJson(Root?.FocusManager.FocusedElement?.Tag ?? "")).Append('"');
        sb.Append(",\"lastKey\":\"").Append(EscapeJson(_lastKeyInfo)).Append('"');
        sb.Append(",\"keyState\":\"").Append(EscapeJson(keyState)).Append('"');
        sb.Append(",\"vmPinCount\":").Append(fl.PinnedFolders.Count);
        sb.Append(",\"vmAllPinCount\":").Append(fl.AllPinnedFolders.Count);
        sb.Append(",\"favoritesCollapsed\":").Append((_mountedSidebarView?.IsSectionCollapsed("favorites") == true) ? "true" : "false");
        sb.Append(",\"slotMorphActive\":").Append((_mountedFileListView?.IsMorphActive == true) ? "true" : "false");
        sb.Append(",\"surfaceId\":").Append(_mountedFileListView?.SurfaceInstanceId ?? -1);
        sb.Append(",\"dragActive\":").Append(FileDragService.IsInternalDragActive ? "true" : "false");
        sb.Append(",\"millerSingleSurface\":").Append((_mountedMillerView?.UsesSingleSurfacePerColumn == true) ? "true" : "false");
        sb.Append(",\"selectedTabIndex\":").Append(_vm.SelectedTab != null ? _vm.Tabs.IndexOf(_vm.SelectedTab) : -1);
        sb.Append(",\"tabCount\":").Append(_vm.Tabs.Count);

        // Tabs with screen rects
        sb.Append(",\"tabs\":[");
        var tabRects = _mountedTabStrip?.GetTabRects() ?? [];
        for (var i = 0; i < _vm.Tabs.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var t = _vm.Tabs[i];
            var ts = GetOrCreateTabState(t);
            var tr = tabRects.FirstOrDefault(x => x.Index == i).Rect;
            sb.Append("{\"index\":").Append(i)
              .Append(",\"page\":\"").Append(EscapeJson(ts.Page)).Append('"')
              .Append(",\"path\":\"").Append(EscapeJson(t.FileList.CurrentPath)).Append('"')
              .Append(",\"title\":\"").Append(EscapeJson(t.Title)).Append('"')
              .Append(",\"groupId\":\"").Append(EscapeJson(t.Group != null ? GroupIdOf(t.Group) : "")).Append('"')
              .Append(",\"groupName\":\"").Append(EscapeJson(t.Group?.Name ?? "")).Append('"')
              .Append(",\"rect\":");
            AppendRect(sb, ToScreen(tr));
            sb.Append('}');
        }
        sb.Append(']');

        // Tab groups with header screen rects
        sb.Append(",\"tabGroups\":[");
        var grpRects = _mountedTabStrip?.GetGroupHeaderRects() ?? [];
        for (var i = 0; i < _vm.Groups.Count; i++)
        {
            if (i > 0) sb.Append(',');
            var g = _vm.Groups[i];
            var gid = GroupIdOf(g);
            var gr = grpRects.FirstOrDefault(x => string.Equals(x.GroupId, gid, StringComparison.Ordinal)).Rect;
            sb.Append("{\"id\":\"").Append(EscapeJson(gid)).Append('"')
              .Append(",\"name\":\"").Append(EscapeJson(g.Name)).Append('"')
              .Append(",\"collapsed\":").Append(g.IsCollapsed ? "true" : "false")
              .Append(",\"memberCount\":").Append(_vm.Members(g).Count())
              .Append(",\"rect\":");
            AppendRect(sb, ToScreen(gr));
            sb.Append('}');
        }
        sb.Append(']');

        // Entries with screen rects
        var vpRect = _mountedFileListView != null ? ToScreen(_mountedFileListView.GetViewportWindowRect()) : default;
        sb.Append(",\"listViewport\":"); AppendRect(sb, vpRect);
        sb.Append(",\"entries\":[");
        var entries = fl.Entries;
        var eLimit = Math.Min(entries.Count, 80);
        for (var i = 0; i < eLimit; i++)
        {
            if (i > 0) sb.Append(',');
            var e = entries[i];
            global::AwAUI.Rect er = default;
            var hasRect = _mountedFileListView != null && _mountedFileListView.TryGetEntryWindowRect(e.FullPath, out er);
            sb.Append("{\"name\":\"").Append(EscapeJson(e.Name)).Append('"')
              .Append(",\"path\":\"").Append(EscapeJson(e.FullPath)).Append('"')
              .Append(",\"isDir\":").Append(e.IsDirectory ? "true" : "false")
              .Append(",\"rect\":");
            AppendRect(sb, hasRect ? ToScreen(er) : default);
            sb.Append('}');
        }
        sb.Append(']');

        // Sidebar snapshot
        sb.Append(",\"sidebarSectionOrder\":[");
        for (var i = 0; i < fl.SidebarSectionOrder.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(EscapeJson(fl.SidebarSectionOrder[i])).Append('"');
        }
        sb.Append(']');
        sb.Append(",\"pluginOrder\":[");
        var pOrder = fl.GetAllPluginSidebarOrderKeys();
        for (var i = 0; i < pOrder.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(EscapeJson(pOrder[i])).Append('"');
        }
        sb.Append(']');

        if (_mountedSidebarView != null)
        {
            var snap = _mountedSidebarView.GetRectSnapshot();
            sb.Append(",\"sidebarWidth\":").Append(snap.Width);
            sb.Append(",\"sidebarResizeRect\":"); AppendRect(sb, ToScreen(snap.ResizeHandleRect));
            sb.Append(",\"sidebarFavoritesHeaderRect\":"); AppendRect(sb, ToScreen(snap.FavoritesHeaderRect));
            sb.Append(",\"sidebarPins\":[");
            for (var i = 0; i < snap.Pins.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var p = snap.Pins[i];
                sb.Append("{\"id\":").Append(p.Id)
                  .Append(",\"groupId\":").Append(p.GroupId)
                  .Append(",\"name\":\"").Append(EscapeJson(p.Name)).Append('"')
                  .Append(",\"path\":\"").Append(EscapeJson(p.Path)).Append('"')
                  .Append(",\"rect\":");
                AppendRect(sb, ToScreen(p.Rect));
                sb.Append('}');
            }
            sb.Append(']');
            sb.Append(",\"sidebarGroups\":[");
            for (var i = 0; i < snap.CustomGroups.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var g = snap.CustomGroups[i];
                sb.Append("{\"id\":").Append(g.Id)
                  .Append(",\"name\":\"").Append(EscapeJson(g.Name)).Append('"')
                  .Append(",\"collapsed\":").Append(g.Collapsed ? "true" : "false")
                  .Append(",\"rect\":");
                AppendRect(sb, ToScreen(g.Rect));
                sb.Append('}');
            }
            sb.Append(']');
            sb.Append(",\"sidebarSections\":[");
            for (var i = 0; i < snap.Sections.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var s = snap.Sections[i];
                sb.Append("{\"key\":\"").Append(EscapeJson(s.Key)).Append('"')
                  .Append(",\"headerRect\":");
                AppendRect(sb, ToScreen(s.HeaderRect));
                sb.Append(",\"containerRect\":");
                AppendRect(sb, ToScreen(s.ContainerRect));
                sb.Append('}');
            }
            sb.Append(']');
            sb.Append(",\"sidebarPlugins\":[");
            for (var i = 0; i < snap.PluginItems.Count; i++)
            {
                if (i > 0) sb.Append(',');
                var pi = snap.PluginItems[i];
                sb.Append("{\"route\":\"").Append(EscapeJson(pi.Route)).Append('"')
                  .Append(",\"rect\":");
                AppendRect(sb, ToScreen(pi.Rect));
                sb.Append('}');
            }
            sb.Append(']');
        }

        // File delivery diagnostic
#if !WINDOWS
        var fd = MacExplorer.AwAUI.Platform.MacOS.AwFileDeliveryController.Current?.GetDiagnosticInfo();
        sb.Append(",\"delivery\":");
        if (fd is { } d)
        {
            sb.Append("{\"state\":").Append(d.State)
              .Append(",\"iconX\":").Append(d.IconX.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"iconY\":").Append(d.IconY.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
              .Append(",\"polls\":").Append(d.Polls)
              .Append(",\"starts\":").Append(d.Starts)
              .Append(",\"dropVisible\":").Append(d.DropVisible ? "true" : "false")
              .Append(",\"dropFrame\":"); AppendRect(sb, d.DropFrame);
            sb.Append(",\"popoverVisible\":").Append(d.PopoverVisible ? "true" : "false")
              .Append(",\"popoverFrame\":"); AppendRect(sb, d.PopoverFrame);
            sb.Append(",\"stagedPaths\":[");
            for (var i = 0; i < d.StagedPaths.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append('"').Append(EscapeJson(d.StagedPaths[i])).Append('"');
            }
            sb.Append("]}");
        }
        else
        {
            sb.Append("null");
        }
#else
        sb.Append(",\"delivery\":null");
#endif

        sb.Append('}');
        return sb.ToString();
    }

    private static void AppendRect(System.Text.StringBuilder sb, global::AwAUI.Rect r)
    {
        sb.Append("{\"x\":").Append(r.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
          .Append(",\"y\":").Append(r.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
          .Append(",\"w\":").Append(r.Width.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
          .Append(",\"h\":").Append(r.Height.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
          .Append('}');
    }

    private static string EscapeJson(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
    }
}
