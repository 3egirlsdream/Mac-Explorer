using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;
using SkiaSharp;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// 1:1 AwAUI port of Views/FinderSidebarView.axaml (Scheme A macOS Semantic Tinted).
/// Preserves floating rounded container, collapsible rail mode (48px), exact section order,
/// Scheme A icon colors, recursive folder trees, mounted volumes/network shares with eject,
/// plugin workspaces, AI smart section (collapsed by default), custom groups, and pinned Settings footer.
/// </summary>
public sealed class FinderSidebarView : ReactiveViewComponent
{
    private const string SidebarSheetName = "macexplorer.finder-sidebar";
    internal const string LegacySidebarWidthSettingKey = "sidebar_width";
    internal const double CompactBreakpoint = 1180;
    internal const int DefaultExpandedPaneWidth = 240;
    internal const int DefaultCompactPaneWidth = 220;
    internal const int MinExpandedPaneWidth = 150;
    internal const int MaxExpandedPaneWidth = 420;
    internal const int RailSidebarWidth = 48;
    internal const int SidebarHorizontalMargin = 12; // margin-left: 4px + margin-right: 8px
    internal const int SingleColumnFallbackThreshold = 185;
    private const int MaxTreeDepth = 8;
    private const int PinSlotLeaveDebounceMs = 140;

    private static bool _stylesRegistered;
    private static readonly ConcurrentDictionary<string, ImageSource> ChevronIconCache = new(StringComparer.Ordinal);
    private static global::AwAUI.Graphics.Bitmap? _lightStaticBackdrop;
    private static global::AwAUI.Graphics.Bitmap? _darkStaticBackdrop;
    private static readonly object StaticBackdropLock = new();

    private FileListViewModel _fileList;
    private readonly IServiceProvider _services;
    private Action<string> _onNavigatePath;
    private Action<string> _onOpenPage;
    private Action<string, string> _onOpenPluginSurface;
    private Action<bool>? _onRailModeChanged;

    private string _activePage;
    private bool _hasWallpaper;
    private bool _isRailMode;
    private bool _initializedCollapseState;

    private readonly Dictionary<string, bool> _sectionCollapsed = new(StringComparer.Ordinal)
    {
        ["favorites"] = false,
        ["recent_files"] = false,
        ["locations"] = false,
        ["mounts"] = false,
        ["plugins"] = false,
        ["ai"] = true
    };

    private readonly FileDragService.HoverOpenScheduler _hoverOpen = new(FileDragService.HoverOpenDelayMs);
    private string? _dropTargetRowKey;
    private string? _dropTargetHeaderKey;
    private PinDropHint? _pinDropHint;
    private ExternalPinDropHint? _externalPinDropHint;
    private System.Threading.CancellationTokenSource? _pinSlotLeaveCts;
    private GroupDropHint? _groupDropHint;
    private SectionDropHint? _sectionDropHint;
    private PluginDropHint? _pluginDropHint;

    private PinnedFolder? _pressedPin;
    private global::AwAUI.Point _pinPressPos;
    private bool _draggingPin;
    private long _pinPointerId = -1L;

    private int? _pressedGroupId;
    private global::AwAUI.Point _groupPressPos;
    private bool _draggingGroup;
    private long _groupPointerId = -1L;

    private string? _pressedSectionKey;
    private global::AwAUI.Point _sectionPressPos;
    private bool _draggingSection;
    private long _sectionPointerId = -1L;

    private string? _pressedPluginRoute;
    private global::AwAUI.Point _pluginPressPos;
    private bool _draggingPlugin;
    private long _pluginPointerId = -1L;

    private bool _suppressClickAfterDrag;

    private int? _editingGroupId;
    private string _editingGroupDraft = string.Empty;
    private readonly Ref<Element> _editingGroupInputRef = new();
    private bool _finishingGroupRename;
    private bool _suppressGroupNextEnter;
    private bool _suppressGroupBlurCommit;
    private int? _groupRenameSelectionApplied;
    private int? _groupRenameAutoFocused;

    private readonly Ref<Element> _rootRef = new();
    private readonly Ref<Element> _resizeHandleRef = new();
    private readonly ScrollController _sidebarScroll = new();
    internal ScrollController SidebarScrollForTest => _sidebarScroll;
    private readonly List<(PinnedFolder Pin, Ref<Element> Ref)> _pinRowRefs = [];
    private readonly Dictionary<int, Ref<Element>> _groupHeaderRefs = new();
    private readonly Dictionary<string, Ref<Element>> _sectionHeaderRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _sectionContainerRefs = new(StringComparer.Ordinal);
    private readonly List<(string Route, Ref<Element> Ref)> _pluginRowRefs = [];
    private readonly Dictionary<string, Ref<Element>> _folderRowRefs = new(StringComparer.Ordinal);

    private int _preferredSidebarWidth;
    private int? _dragSidebarWidth;
    private bool _isMultiPane;
    private bool _forceCompact;
    private double _workspaceWidth;
    private bool _resizingSidebar;
    private long _resizePointerId = -1L;
    private float _resizeStartX;
    private int _resizeStartWidth;

    private Action<bool>? _dragStateChangedHandler;
    private System.Collections.ObjectModel.ObservableCollection<PluginSidebarItemModel>? _trackedPluginItems;
    private readonly List<PluginSidebarItemModel> _subscribedPluginItems = [];

    private SidebarDiskTreeItem? _fallbackSystemDisk;
    private IVolumeMonitorService? _volumeMonitor;
    private INetworkLocationService? _networkLocations;
    private IPinnedFolderService? _pinnedFolders;
    private FeatureAccessService? _featureAccess;
    private ISettingsService? _settingsService;
    private Action? _volumesChangedHandler;
    private Action? _networkChangedHandler;
    private EventHandler? _pinsChangedHandler;
    private Action? _featureAccessChangedHandler;
    private Action<string>? _settingsChangedHandler;
    private Action<bool>? _themeChangedHandler;
    private Action? _languageChangedHandler;

    public FileListViewModel FileList
    {
        get => _fileList;
        set
        {
            if (ReferenceEquals(_fileList, value) || value == null) return;
            _fileList = value;
            if (IsMounted) RebindFileList();
            ScheduleInvalidate();
        }
    }

    public string ActivePage
    {
        get => _activePage;
        set
        {
            if (string.Equals(_activePage, value, StringComparison.Ordinal)) return;
            _activePage = value ?? "";
            ScheduleInvalidate();
        }
    }

    public bool HasWallpaper
    {
        get => _hasWallpaper;
        set
        {
            if (_hasWallpaper == value) return;
            _hasWallpaper = value;
            ScheduleInvalidate();
        }
    }

    public bool IsRailMode
    {
        get => _isRailMode;
        set
        {
            if (_isRailMode == value) return;
            _isRailMode = value;
            ScheduleInvalidate();
        }
    }

    public bool IsMultiPane
    {
        get => _isMultiPane;
        set
        {
            if (_isMultiPane == value) return;
            var prevCompact = ResolveLayout().IsCompact;
            _isMultiPane = value;
            if (_resizingSidebar && prevCompact != ResolveLayout().IsCompact)
                EndSidebarResize(_resizeHandleRef.Current ?? _rootRef.Current);
            if (IsMounted) ScheduleInvalidate();
        }
    }

    /// <summary>Forces compact sidebar layout (220px default, narrow clamp), e.g. in split-pane mode.</summary>
    public bool ForceCompact
    {
        get => _forceCompact;
        set
        {
            if (_forceCompact == value) return;
            var prevCompact = ResolveLayout().IsCompact;
            _forceCompact = value;
            if (_resizingSidebar && prevCompact != ResolveLayout().IsCompact)
                EndSidebarResize(_resizeHandleRef.Current ?? _rootRef.Current);
            if (IsMounted) ScheduleInvalidate();
        }
    }

    /// <summary>Available workspace width in logical pixels (0 if unknown); drives compact breakpoint (1180px) and dynamic max width.</summary>
    public double WorkspaceWidth
    {
        get => _workspaceWidth;
        set
        {
            var normalized = double.IsFinite(value) && value > 0 ? value : 0;
            if (_workspaceWidth.Equals(normalized)) return;
            var prevCompact = ResolveLayout().IsCompact;
            _workspaceWidth = normalized;
            if (_resizingSidebar && prevCompact != ResolveLayout().IsCompact)
                EndSidebarResize(_resizeHandleRef.Current ?? _rootRef.Current);
            if (IsMounted) ScheduleInvalidate();
        }
    }

    private bool EffectiveForceCompact => _forceCompact || _isMultiPane;

    /// <summary>Current active AI mode key (faces/category/location/time/text) when ActivePage is Ai.</summary>
    public string? ActiveAiMode { get; set; }

    /// <summary>Optional callback when user clicks a specific AI section item (People/Categories/Locations/Dates/TextSearch).</summary>
    public Action<AiViewMode>? OnOpenAiSection { get; set; }

    /// <summary>Optional callback triggered on right-click of pinned folders, system folders, mounted volumes, and custom groups: (kind, pathOrId, windowPos).</summary>
    public Action<string, string, global::AwAUI.Point>? OnItemContextMenu { get; set; }

    /// <summary>Optional callback invoked with the live mounted instance on mount/unmount (safe across reconciliation).</summary>
    public Action<FinderSidebarView?>? OnBind { get; set; }

    /// <summary>Optional callback when user creates a new custom sidebar group.</summary>
    public Action? OnCreateCustomGroup { get; set; }

    /// <summary>Optional callback when user renames a custom sidebar group (groupId, currentName).</summary>
    public Action<int, string>? OnRenameCustomGroup { get; set; }

    /// <summary>Optional callback when user deletes a custom sidebar group (groupId, groupName).</summary>
    public Action<int, string>? OnDeleteCustomGroup { get; set; }

    /// <summary>Optional callback when user clicks the footer Subscription / Trial badge.</summary>
    public Action? OnOpenSubscription { get; set; }

    /// <summary>Current effective expanded sidebar pane width (including 12px horizontal margins), matching ResponsiveWorkspaceLayout.</summary>
    public int SidebarWidth
    {
        get => ResolveLayout().PaneWidth;
        set
        {
            var next = value <= 0 ? 0 : Math.Clamp(value, MinExpandedPaneWidth, MaxExpandedPaneWidth);
            if (_preferredSidebarWidth == next) return;
            _preferredSidebarWidth = next;
            if (IsMounted) ScheduleInvalidate();
        }
    }

    /// <summary>Effective CSS surface width of the sidebar element (pane width minus 12px horizontal margins, or 48px in rail mode).</summary>
    public int SidebarSurfaceWidth => _isRailMode ? RailSidebarWidth : ResolveLayout().SurfaceWidth;

    /// <summary>Whether the sidebar is currently in compact layout (narrow window or split pane).</summary>
    public bool IsCompactLayout => ResolveLayout().IsCompact;

    static FinderSidebarView()
    {
        EnsureStyles();
    }

    public FinderSidebarView(
        FileListViewModel fileList,
        IServiceProvider services,
        string activePage,
        Action<string> onNavigatePath,
        Action<string> onOpenPage,
        Action<string, string> onOpenPluginSurface,
        bool hasWallpaper = false,
        bool isRailMode = false,
        Action<bool>? onRailModeChanged = null)
    {
        _fileList = fileList;
        _services = services;
        _activePage = activePage ?? "";
        _onNavigatePath = onNavigatePath;
        _onOpenPage = onOpenPage;
        _onOpenPluginSurface = onOpenPluginSurface;
        _hasWallpaper = hasWallpaper;
        _isRailMode = isRailMode;
        _onRailModeChanged = onRailModeChanged;

        EnsureStyles();
        InitializeCollapseStates();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is FinderSidebarView next && ReferenceEquals(_services, next._services);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not FinderSidebarView next) return false;
        return ReferenceEquals(_fileList, next._fileList)
            && string.Equals(_activePage, next._activePage, StringComparison.Ordinal)
            && string.Equals(ActiveAiMode, next.ActiveAiMode, StringComparison.Ordinal)
            && _hasWallpaper == next._hasWallpaper
            && _isRailMode == next._isRailMode
            && _isMultiPane == next._isMultiPane
            && _forceCompact == next._forceCompact
            && _workspaceWidth.Equals(next._workspaceWidth);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not FinderSidebarView next) return;
        _onNavigatePath = next._onNavigatePath;
        _onOpenPage = next._onOpenPage;
        _onOpenPluginSurface = next._onOpenPluginSurface;
        _onRailModeChanged = next._onRailModeChanged;
        OnOpenAiSection = next.OnOpenAiSection;
        OnItemContextMenu = next.OnItemContextMenu;
        OnBind = next.OnBind;
        OnCreateCustomGroup = next.OnCreateCustomGroup;
        OnRenameCustomGroup = next.OnRenameCustomGroup;
        OnDeleteCustomGroup = next.OnDeleteCustomGroup;
        OnOpenSubscription = next.OnOpenSubscription;

        var changed = false;
        var prevCompact = ResolveLayout().IsCompact;
        if (!ReferenceEquals(_fileList, next._fileList))
        {
            _fileList = next._fileList;
            if (IsMounted) RebindFileList();
            changed = true;
        }
        if (!string.Equals(_activePage, next._activePage, StringComparison.Ordinal))
        {
            _activePage = next._activePage;
            changed = true;
        }
        if (_hasWallpaper != next._hasWallpaper)
        {
            _hasWallpaper = next._hasWallpaper;
            changed = true;
        }
        if (_isRailMode != next._isRailMode)
        {
            _isRailMode = next._isRailMode;
            changed = true;
        }
        if (_isMultiPane != next._isMultiPane)
        {
            _isMultiPane = next._isMultiPane;
            changed = true;
        }
        if (_forceCompact != next._forceCompact)
        {
            _forceCompact = next._forceCompact;
            changed = true;
        }
        if (!_workspaceWidth.Equals(next._workspaceWidth))
        {
            _workspaceWidth = next._workspaceWidth;
            changed = true;
        }
        if (!string.Equals(ActiveAiMode, next.ActiveAiMode, StringComparison.Ordinal))
        {
            ActiveAiMode = next.ActiveAiMode;
            changed = true;
        }
        if (_resizingSidebar && prevCompact != ResolveLayout().IsCompact)
            EndSidebarResize(_resizeHandleRef.Current ?? _rootRef.Current);

        if (IsMounted)
        {
            OnBind?.Invoke(this);
            if (changed) Invalidate();
        }
    }

    /// <summary>Updates caller-owned state in a single pass without remounting the sidebar.</summary>
    public void UpdateState(
        FileListViewModel? fileList = null,
        string? activePage = null,
        bool? hasWallpaper = null,
        bool? isRailMode = null,
        double? workspaceWidth = null,
        bool? forceCompact = null)
    {
        var changed = false;
        var prevCompact = ResolveLayout().IsCompact;
        if (fileList != null && !ReferenceEquals(_fileList, fileList))
        {
            _fileList = fileList;
            if (IsMounted) RebindFileList();
            changed = true;
        }
        if (activePage != null && !string.Equals(_activePage, activePage, StringComparison.Ordinal))
        {
            _activePage = activePage;
            changed = true;
        }
        if (hasWallpaper.HasValue && _hasWallpaper != hasWallpaper.Value)
        {
            _hasWallpaper = hasWallpaper.Value;
            changed = true;
        }
        if (isRailMode.HasValue && _isRailMode != isRailMode.Value)
        {
            _isRailMode = isRailMode.Value;
            changed = true;
        }
        if (workspaceWidth.HasValue)
        {
            var normalized = double.IsFinite(workspaceWidth.Value) && workspaceWidth.Value > 0 ? workspaceWidth.Value : 0;
            if (!_workspaceWidth.Equals(normalized))
            {
                _workspaceWidth = normalized;
                changed = true;
            }
        }
        if (forceCompact.HasValue && _forceCompact != forceCompact.Value)
        {
            _forceCompact = forceCompact.Value;
            changed = true;
        }
        if (_resizingSidebar && prevCompact != ResolveLayout().IsCompact)
            EndSidebarResize(_resizeHandleRef.Current ?? _rootRef.Current);
        if (changed && IsMounted) ScheduleInvalidate();
    }

    private void RebindFileList()
    {
        UntrackAll();
        Track(_fileList);
        TrackCollection(_fileList.PinnedFolders);
        if (_fileList.CustomGroups is System.Collections.Specialized.INotifyCollectionChanged cg)
            TrackCollection(cg);
        TrackCollection(_fileList.RecentOpenedFiles);
        TrackCollection(_fileList.AdditionalLocalDiskTreeItems);
        TrackCollection(_fileList.ExternalVolumes);
        TrackCollection(_fileList.LocalVolumes);
        TrackCollection(_fileList.PluginSidebarItems);
        SyncPluginItemSubscriptions(_fileList.PluginSidebarItems);
    }

    private void SyncPluginItemSubscriptions(System.Collections.ObjectModel.ObservableCollection<PluginSidebarItemModel>? next)
    {
        if (!ReferenceEquals(_trackedPluginItems, next))
        {
            if (_trackedPluginItems != null)
                _trackedPluginItems.CollectionChanged -= OnPluginSidebarItemsCollectionChanged;
            ClearPluginItemSubscriptions();
            _trackedPluginItems = next;
            if (_trackedPluginItems != null)
                _trackedPluginItems.CollectionChanged += OnPluginSidebarItemsCollectionChanged;
        }

        if (_trackedPluginItems == null)
            return;

        for (var i = _subscribedPluginItems.Count - 1; i >= 0; i--)
        {
            var existing = _subscribedPluginItems[i];
            if (!_trackedPluginItems.Contains(existing))
            {
                existing.PropertyChanged -= OnPluginSidebarItemPropertyChanged;
                _subscribedPluginItems.RemoveAt(i);
            }
        }

        foreach (var item in _trackedPluginItems)
        {
            if (!_subscribedPluginItems.Contains(item))
            {
                item.PropertyChanged += OnPluginSidebarItemPropertyChanged;
                _subscribedPluginItems.Add(item);
            }
        }
    }

    private void ClearPluginItemSubscriptions()
    {
        foreach (var item in _subscribedPluginItems)
            item.PropertyChanged -= OnPluginSidebarItemPropertyChanged;
        _subscribedPluginItems.Clear();
    }

    private void UnbindPluginItemSubscriptions()
    {
        if (_trackedPluginItems != null)
        {
            _trackedPluginItems.CollectionChanged -= OnPluginSidebarItemsCollectionChanged;
            _trackedPluginItems = null;
        }
        ClearPluginItemSubscriptions();
    }

    protected override void OnSourcePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (IsSidebarRelevantProperty(e.PropertyName))
            ScheduleInvalidate();
    }

    private static bool IsSidebarRelevantProperty(string? propertyName)
        => string.IsNullOrEmpty(propertyName)
            || propertyName is nameof(FileListViewModel.CurrentPath)
                or nameof(FileListViewModel.CurrentRemoteServerId)
                or nameof(FileListViewModel.IsAiView)
                or nameof(FileListViewModel.AiViewMode)
                or nameof(FileListViewModel.IsNetworkPage)
                or nameof(FileListViewModel.IsTrashActive)
                or nameof(FileListViewModel.UserName)
                or nameof(FileListViewModel.HomeDirectory)
                or nameof(FileListViewModel.DesktopName)
                or nameof(FileListViewModel.DocumentsName)
                or nameof(FileListViewModel.DownloadsName)
                or nameof(FileListViewModel.PicturesName)
                or nameof(FileListViewModel.MusicName)
                or nameof(FileListViewModel.ApplicationsName)
                or nameof(FileListViewModel.VolumeName)
                or nameof(FileListViewModel.TrashName)
                or nameof(FileListViewModel.TrashPath)
                or nameof(FileListViewModel.LocationsSectionTitle)
                or nameof(FileListViewModel.PinnedFolders)
                or nameof(FileListViewModel.CustomGroups)
                or nameof(FileListViewModel.RecentOpenedFiles)
                or nameof(FileListViewModel.AdditionalLocalDiskTreeItems)
                or nameof(FileListViewModel.LocalDiskTreeItems)
                or nameof(FileListViewModel.VisibleLocalDiskTreeItems)
                or nameof(FileListViewModel.ExternalVolumes)
                or nameof(FileListViewModel.LocalVolumes)
                or nameof(FileListViewModel.PluginSidebarItems)
                or nameof(FileListViewModel.PluginSidebarItemOrder)
                or nameof(FileListViewModel.SidebarSectionOrder)
                or nameof(FileListViewModel.SidebarFavoritesItemOrder)
                or nameof(FileListViewModel.SidebarLocationsItemOrder)
                or nameof(FileListViewModel.SidebarAiItemOrder)
                or nameof(FileListViewModel.UseSidebarCardLayout)
                or nameof(FileListViewModel.GitDirtyRepositoryCount)
                or nameof(FileListViewModel.HasGitDirtyRepositories)
                or nameof(FileListViewModel.ShowAdditionalLocalVolumes)
                or nameof(FileListViewModel.VisibleSidebarFavoritesCount)
                or nameof(FileListViewModel.VisibleSidebarLocationsCount)
                or nameof(FileListViewModel.VisibleSidebarPluginsCount)
                or nameof(FileListViewModel.VisibleSidebarAiCount)
                or nameof(FileListViewModel.VisibleSidebarRecentFilesCount)
                or nameof(FileListViewModel.ShowSidebarFavoritesSection)
                or nameof(FileListViewModel.ShowSidebarRecentFilesSection)
                or nameof(FileListViewModel.ShowSidebarRecentFiles)
                or nameof(FileListViewModel.ShowSidebarLocationsSection)
                or nameof(FileListViewModel.ShowSidebarPluginsSection)
                or nameof(FileListViewModel.ShowSidebarAiSection)
                or nameof(FileListViewModel.ShowSidebarMountsSectionEnabled)
                or nameof(FileListViewModel.ShowSidebarUsername)
                or nameof(FileListViewModel.ShowSidebarDesktop)
                or nameof(FileListViewModel.ShowSidebarDocuments)
                or nameof(FileListViewModel.ShowSidebarDownloads)
                or nameof(FileListViewModel.ShowSidebarPictures)
                or nameof(FileListViewModel.ShowSidebarMusic)
                or nameof(FileListViewModel.ShowSidebarMacintoshHd)
                or nameof(FileListViewModel.ShowSidebarICloud)
                or nameof(FileListViewModel.ShowSidebarICloudItem)
                or nameof(FileListViewModel.ShowSidebarNetwork)
                or nameof(FileListViewModel.ShowSidebarApplications)
                or nameof(FileListViewModel.ShowSidebarTrash)
                or nameof(FileListViewModel.ShowSidebarGitWorkspace)
                or nameof(FileListViewModel.ShowSidebarAiPeople)
                or nameof(FileListViewModel.ShowSidebarAiCategories)
                or nameof(FileListViewModel.ShowSidebarAiLocations)
                or nameof(FileListViewModel.ShowSidebarAiDates)
                or nameof(FileListViewModel.ShowSidebarAiTextSearch)
                or nameof(FileListViewModel.ShowSidebarFolderTreeExpandButton);

    private void OnPluginSidebarItemsCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        SyncPluginItemSubscriptions(_trackedPluginItems);
    }

    private void OnPluginSidebarItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PluginSidebarItemModel.BadgeCount)
            or nameof(PluginSidebarItemModel.HasBadge)
            or nameof(PluginSidebarItemModel.BadgeTooltip)
            or nameof(PluginSidebarItemModel.Title)
            or nameof(PluginSidebarItemModel.IconData)
            or null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsMounted) ScheduleInvalidate();
            });
        }
    }

    private void InitializeCollapseStates()
    {
        if (_initializedCollapseState) return;
        _initializedCollapseState = true;
        var settings = _services.GetService<ISettingsService>();
        if (settings != null)
        {
            _preferredSidebarWidth = LoadPreferredWidth(settings);
            _sectionCollapsed["favorites"] = settings.Get("sidebar_favorites_collapsed", false);
            _sectionCollapsed["recent_files"] = settings.Get(FileListViewModel.SidebarRecentFilesCollapsedSettingKey, false);
            _sectionCollapsed["locations"] = settings.Get("sidebar_locations_collapsed", false);
            _sectionCollapsed["mounts"] = settings.Get("sidebar_mounts_collapsed", false);
            _sectionCollapsed["plugins"] = settings.Get("sidebar_plugins_collapsed", false);
            // AI 智能 defaults to collapsed (matches light-files.png & native-main-window.png)
            _sectionCollapsed["ai"] = settings.Get("sidebar_ai_collapsed", true);
        }
        else
        {
            _sectionCollapsed["favorites"] = _fileList.IsFavoritesSectionCollapsed;
            _sectionCollapsed["recent_files"] = _fileList.IsRecentFilesSectionCollapsed;
            _sectionCollapsed["locations"] = _fileList.IsLocationsSectionCollapsed;
            _sectionCollapsed["mounts"] = _fileList.IsMountsSectionCollapsed;
            _sectionCollapsed["plugins"] = _fileList.IsPluginsSectionCollapsed;
            _sectionCollapsed["ai"] = true;
        }
    }

    private void SyncCollapseStatesFromSettings(ISettingsService settings)
    {
        _sectionCollapsed["favorites"] = settings.Get("sidebar_favorites_collapsed", false);
        _sectionCollapsed["recent_files"] = settings.Get(FileListViewModel.SidebarRecentFilesCollapsedSettingKey, false);
        _sectionCollapsed["locations"] = settings.Get("sidebar_locations_collapsed", false);
        _sectionCollapsed["mounts"] = settings.Get("sidebar_mounts_collapsed", false);
        _sectionCollapsed["plugins"] = settings.Get("sidebar_plugins_collapsed", false);
        _sectionCollapsed["ai"] = settings.Get("sidebar_ai_collapsed", true);
    }

    protected override void OnMount()
    {
        base.OnMount();
        RebindFileList();
        OnBind?.Invoke(this);

        _volumeMonitor = _services.GetService<IVolumeMonitorService>();
        if (_volumeMonitor != null)
        {
            _volumesChangedHandler = () => Dispatcher.UIThread.Post(ScheduleInvalidate);
            _volumeMonitor.VolumesChanged += _volumesChangedHandler;
        }

        _networkLocations = _services.GetService<INetworkLocationService>();
        if (_networkLocations != null)
        {
            _networkChangedHandler = () => Dispatcher.UIThread.Post(ScheduleInvalidate);
            _networkLocations.Changed += _networkChangedHandler;
        }

        _pinnedFolders = _services.GetService<IPinnedFolderService>();
        if (_pinnedFolders != null)
        {
            _pinsChangedHandler = (_, _) => Dispatcher.UIThread.Post(ScheduleInvalidate);
            _pinnedFolders.Changed += _pinsChangedHandler;
        }

        _featureAccess = _services.GetService<FeatureAccessService>() ?? FeatureAccess.Current;
        if (_featureAccess != null)
        {
            _featureAccessChangedHandler = () => Dispatcher.UIThread.Post(ScheduleInvalidate);
            _featureAccess.Changed += _featureAccessChangedHandler;
        }

        _settingsService = _services.GetService<ISettingsService>();
        if (_settingsService != null)
        {
            _settingsChangedHandler = key =>
            {
                var isWidthKey = string.Equals(key, WorkspaceSidebarPreferences.WidthKey, StringComparison.Ordinal)
                    || string.Equals(key, LegacySidebarWidthSettingKey, StringComparison.Ordinal);
                var isSectionKey = key.StartsWith("sidebar_", StringComparison.Ordinal);
                if (!isWidthKey && !isSectionKey)
                    return;
                Dispatcher.UIThread.Post(() =>
                {
                    if (!IsMounted) return;
                    if (isWidthKey && !_resizingSidebar)
                        _preferredSidebarWidth = LoadPreferredWidth(_settingsService);
                    if (isSectionKey)
                        SyncCollapseStatesFromSettings(_settingsService);
                    ScheduleInvalidate();
                });
            };
            _settingsService.SettingChanged += _settingsChangedHandler;
        }

        _themeChangedHandler = _ => Dispatcher.UIThread.Post(ScheduleInvalidate);
        ThemeStylesheet.Changed += _themeChangedHandler;

        if (LocalizationService.Current is { } loc)
        {
            _languageChangedHandler = () => Dispatcher.UIThread.Post(ScheduleInvalidate);
            loc.LanguageChanged += _languageChangedHandler;
        }

        _dragStateChangedHandler = active =>
        {
            if (!active)
                Dispatcher.UIThread.Post(() => CancelSidebarDrag(invalidate: true, cancelFileDrag: false));
        };
        FileDragService.DragStateChanged += _dragStateChangedHandler;
    }

    protected override void OnUnmount()
    {
        OnBind?.Invoke(null);
        if (_dragStateChangedHandler != null)
        {
            FileDragService.DragStateChanged -= _dragStateChangedHandler;
            _dragStateChangedHandler = null;
        }
        CancelSidebarDrag(invalidate: false, cancelFileDrag: false);
        _editingGroupId = null;
        _editingGroupDraft = string.Empty;
        _groupRenameSelectionApplied = null;
        _groupRenameAutoFocused = null;
        _hoverOpen.Dispose();

        if (_volumeMonitor != null && _volumesChangedHandler != null)
            _volumeMonitor.VolumesChanged -= _volumesChangedHandler;
        _volumesChangedHandler = null;
        _volumeMonitor = null;

        if (_networkLocations != null && _networkChangedHandler != null)
            _networkLocations.Changed -= _networkChangedHandler;
        _networkChangedHandler = null;
        _networkLocations = null;

        if (_pinnedFolders != null && _pinsChangedHandler != null)
            _pinnedFolders.Changed -= _pinsChangedHandler;
        _pinsChangedHandler = null;
        _pinnedFolders = null;

        if (_featureAccess != null && _featureAccessChangedHandler != null)
            _featureAccess.Changed -= _featureAccessChangedHandler;
        _featureAccessChangedHandler = null;
        _featureAccess = null;

        if (_settingsService != null && _settingsChangedHandler != null)
            _settingsService.SettingChanged -= _settingsChangedHandler;
        _settingsChangedHandler = null;
        _settingsService = null;

        CancelExternalPinSlotClear();

        if (_themeChangedHandler != null)
            ThemeStylesheet.Changed -= _themeChangedHandler;
        _themeChangedHandler = null;

        if (LocalizationService.Current is { } loc && _languageChangedHandler != null)
            loc.LanguageChanged -= _languageChangedHandler;
        _languageChangedHandler = null;

        UnbindPluginItemSubscriptions();
        base.OnUnmount();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate(SidebarStylesCss, SidebarSheetName);
    }

    internal const string SidebarStylesCss = """
.fsb-root {
  position: relative;
  width: 228px;
  min-width: 138px;
  max-width: 408px;
  margin: 4px 8px 12px 4px;
  display: flex;
  flex-direction: column;
  border-radius: 10px;
  border: none;
  background: transparent;
  box-shadow: none;
  overflow: visible;
  flex-shrink: 0;
  transition: width 160ms ease, min-width 160ms ease, max-width 160ms ease;
}
.fsb-root:focus,
.fsb-root:focus-visible {
  outline: none;
}
.fsb-root.resizing {
  transition: none;
}
.fsb-root.multi-pane {
  margin: 4px 8px 4px 4px;
}
.fsb-resize-handle {
  position: absolute;
  top: 6px;
  right: -3px;
  bottom: 6px;
  width: 6px;
  cursor: col-resize;
  background: transparent;
  z-index: 20;
}
.fsb-sub-pill {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  gap: 5px;
  margin: 0 6px 5px 6px;
  padding: 4px 10px;
  border-radius: 999px;
  background: var(--interaction-selected);
  color: var(--accent);
  font-size: 11px;
  font-weight: 600;
  cursor: pointer;
  user-select: none;
  transition: filter 110ms ease;
}
.fsb-sub-pill:hover {
  filter: brightness(0.96);
}
.fsb-sub-pill:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}
.fsb-sub-pill.rail {
  width: 28px;
  height: 22px;
  padding: 0;
  margin: 0 0 4px 0;
}
.fsb-clip-inner {
  position: relative;
  z-index: 1;
  border-radius: 10px;
  overflow: hidden;
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
  background: transparent;
}
.fsb-content-layer {
  position: relative;
  z-index: 1;
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
  width: 100%;
  height: 100%;
}
.fsb-root.rail-mode {
  width: 48px;
  min-width: 48px;
  max-width: 48px;
  margin: 4px 0 12px 0;
}
.fsb-root.rail-mode.multi-pane {
  margin: 4px 0 4px 0;
}

.fsb-scroll {
  flex: 1;
  min-height: 0;
  overflow-y: auto;
  overflow-x: hidden;
  padding: 8px 4px 6px 4px;
  display: flex;
  flex-direction: column;
}
.fsb-root.rail-mode .fsb-scroll {
  padding: 8px 2px 6px 2px;
  align-items: center;
}

.fsb-rail-toggle-row {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: center;
  min-height: 28px;
  margin: 0 0 2px 0;
}

.fsb-section {
  display: flex;
  flex-direction: column;
  width: 100%;
}
.fsb-root.rail-mode .fsb-section {
  align-items: center;
}

.fsb-section-header {
  display: flex;
  flex-direction: row;
  align-items: center;
  min-height: 24px;
  margin: 12px 4px 2px 4px;
  padding: 0 6px 0 10px;
  border-radius: 7px;
  background: transparent;
  cursor: pointer;
  gap: 4px;
  user-select: none;
  transition: background-color 110ms ease, box-shadow 110ms ease;
}
.fsb-section-header.first {
  margin-top: 2px;
}
.fsb-section-header:hover {
  background: var(--sidebar-hover-bg);
  box-shadow: var(--sidebar-hover-outline);
}
.fsb-section-header:focus-visible {
  outline: none;
  background: var(--sidebar-hover-bg);
  box-shadow: var(--focus-outline-shadow);
}

.fsb-section-title {
  flex: 1;
  min-width: 0;
  font-family: var(--font-ui);
  font-size: 11px;
  font-weight: 600;
  line-height: 16px;
  letter-spacing: 0.33px;
  color: var(--sidebar-section-title);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.fsb-count-pill {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 18px;
  height: 16px;
  padding: 0 6px;
  border-radius: 999px;
  background: var(--sidebar-badge-bg);
  color: var(--sidebar-badge-fg);
  font-size: 10px;
  font-weight: 600;
  line-height: 14px;
  flex-shrink: 0;
}

.fsb-header-chevron {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 14px;
  height: 14px;
  opacity: 0.65;
  flex-shrink: 0;
  transition: opacity 110ms ease;
}
.fsb-section-header:hover .fsb-header-chevron,
.fsb-section-header:focus-visible .fsb-header-chevron {
  opacity: 1;
}

.fsb-toggle-btn {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 22px;
  height: 22px;
  border-radius: 6px;
  background: transparent;
  cursor: pointer;
  flex-shrink: 0;
  transition: background-color 110ms ease;
}
.fsb-toggle-btn:hover {
  background: var(--interaction-hover);
}
.fsb-toggle-btn:focus-visible {
  outline: none;
  background: var(--interaction-hover);
  box-shadow: var(--focus-outline-shadow);
}
.fsb-toggle-btn:active {
  background: var(--interaction-pressed);
}

.fsb-header-action {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 20px;
  height: 20px;
  border-radius: 5px;
  background: transparent;
  cursor: pointer;
  flex-shrink: 0;
  opacity: 0;
  pointer-events: none;
  transition: background-color 110ms ease, opacity 110ms ease;
}
.fsb-section-header:hover .fsb-header-action,
.fsb-section-header:focus-within .fsb-header-action {
  opacity: 1;
  pointer-events: auto;
}
.fsb-header-action:hover {
  background: var(--interaction-hover);
}
.fsb-header-action:focus-visible {
  outline: none;
  opacity: 1;
  pointer-events: auto;
  background: var(--interaction-hover);
  box-shadow: var(--focus-outline-shadow);
}

.fsb-divider {
  position: relative;
  height: 1px;
  background: var(--sidebar-divider);
  margin: 6px 14px;
  flex-shrink: 0;
  overflow: visible;
}

.fsb-grid-host {
  display: grid;
  grid-template-columns: 1fr 1fr;
  column-gap: 4px;
  row-gap: 2px;
  margin: 0 4px;
  width: calc(100% - 8px);
  box-sizing: border-box;
}
.fsb-grid-host.single-col {
  grid-template-columns: 1fr;
}
.fsb-item.fsb-grid-item {
  margin: 1px 0;
  padding: 3px 8px 3px 10px;
  min-height: 28px;
  min-width: 0;
}
.fsb-item.fsb-grid-item .fsb-item-label {
  margin-left: 7px;
  font-size: 12.5px;
}

.fsb-pin-slot {
  position: absolute;
  left: 8px;
  right: 8px;
  height: 30px;
  border-radius: 8px;
  padding: 0 10px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 6px;
  box-sizing: border-box;
  pointer-events: none;
  z-index: 25;
  box-shadow: var(--shadow-control);
  background: rgba(241, 246, 253, 0.96);
  border: 1.2px dashed rgba(36, 99, 212, 0.44);
}
.fsb-root.dark .fsb-pin-slot {
  background: rgba(42, 58, 68, 0.95);
  border: 1.2px dashed rgba(89, 219, 254, 0.53);
}
.fsb-pin-slot-text {
  flex: 1;
  min-width: 0;
  font-family: var(--font-ui);
  font-size: 11px;
  font-weight: 500;
  line-height: 16px;
  color: var(--accent);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}

.fsb-item {
  position: relative;
  display: flex;
  flex-direction: row;
  align-items: center;
  min-height: 28px;
  margin: 1px 4px;
  padding: 3px 8px 3px 10px;
  border-radius: 8px;
  background: transparent;
  cursor: pointer;
  user-select: none;
  box-sizing: border-box;
  transition: background-color 110ms ease, box-shadow 110ms ease;
}
.fsb-item.tree-child {
  min-height: 26px;
  margin: 0.5px 4px;
}
.fsb-item:hover {
  background: var(--sidebar-hover-bg);
  box-shadow: var(--sidebar-hover-outline);
}
.fsb-item.active,
.fsb-item.active:hover {
  background: var(--sidebar-selected-bg);
  box-shadow: var(--sidebar-selected-outline);
}
.fsb-root.dark .fsb-item.active:hover {
  background: rgba(255, 255, 255, 0.11);
}
.fsb-root.light.rail-mode .fsb-item.active,
.fsb-root.light.rail-mode .fsb-item.active:hover {
  background: rgba(15, 23, 42, 0.045);
  box-shadow: none;
}
.fsb-item:focus-visible,
.fsb-item.active:focus-visible,
.fsb-root.light.rail-mode .fsb-item:focus-visible,
.fsb-root.light.rail-mode .fsb-item.active:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}

.fsb-root.rail-mode .fsb-item {
  width: 40px;
  min-width: 40px;
  max-width: 40px;
  min-height: 28px;
  padding: 3px 0;
  margin: 1px 0;
  border-radius: 8px;
  justify-content: center;
}

.fsb-item-label {
  flex: 1;
  min-width: 0;
  margin-left: 8px;
  font-family: var(--font-ui);
  font-size: 13px;
  font-weight: 400;
  line-height: 20px;
  color: var(--text-primary);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
.fsb-item.tree-child .fsb-item-label {
  font-size: 12.5px;
}

.fsb-tree-chevron {
  display: inline-flex;
  align-items: center;
  justify-content: flex-start;
  width: 12px;
  height: 16px;
  margin-right: 2px;
  border-radius: 4px;
  flex-shrink: 0;
  cursor: pointer;
}
.fsb-tree-chevron:focus-visible {
  outline: none;
  background: var(--interaction-hover);
  box-shadow: var(--focus-outline-shadow);
}
.fsb-tree-chevron-spacer {
  width: 14px;
  height: 16px;
  flex-shrink: 0;
}

.fsb-item-action {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  width: 20px;
  height: 20px;
  margin-left: 4px;
  border-radius: 5px;
  background: transparent;
  cursor: pointer;
  flex-shrink: 0;
  opacity: 0;
  pointer-events: none;
  transition: background-color 110ms ease, opacity 110ms ease;
}
.fsb-item:hover .fsb-item-action,
.fsb-item:focus-within .fsb-item-action {
  opacity: 1;
  pointer-events: auto;
}
.fsb-item-action:hover {
  background: var(--interaction-hover);
}
.fsb-item-action:focus-visible {
  outline: none;
  opacity: 1;
  pointer-events: auto;
  background: var(--interaction-hover);
  box-shadow: var(--focus-outline-shadow);
}

.fsb-badge {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  min-width: 18px;
  height: 18px;
  padding: 0 5px;
  margin-left: 6px;
  border-radius: 999px;
  background: var(--interaction-selected);
  color: var(--accent);
  font-size: 10px;
  font-weight: 500;
  line-height: 14px;
  flex-shrink: 0;
}
.fsb-root.dark .fsb-badge {
  background: rgba(255, 255, 255, 0.086);
}
.fsb-badge-dot {
  position: absolute;
  top: 2px;
  right: 4px;
  width: 7px;
  height: 7px;
  border-radius: 999px;
  background: var(--accent);
  pointer-events: none;
}

.fsb-footer {
  flex-shrink: 0;
  border-top: 1px solid var(--sidebar-divider);
  background: var(--sidebar-footer-grad);
  border-radius: 0 0 10px 10px;
  padding: 6px 4px;
}
.fsb-root.rail-mode .fsb-footer {
  display: flex;
  flex-direction: column;
  align-items: center;
  padding: 6px 2px;
}
""";

    internal Node BuildForTest() => Build();

    internal static bool IsSpaceActivationKey(global::AwAUI.UI.KeyEvent ke)
        => string.Equals(ke.Key, " ", StringComparison.Ordinal)
           || string.Equals(ke.Key, "Space", StringComparison.Ordinal)
           || FileDragService.IsSpaceKey(ke);

    internal static bool IsActivationKey(global::AwAUI.UI.KeyEvent ke)
        => string.Equals(ke.Key, "Enter", StringComparison.Ordinal)
           || IsSpaceActivationKey(ke);

    internal static bool TryHandleActivationKey(global::AwAUI.UI.KeyEvent ke, Action? activate)
    {
        if (activate == null || !IsActivationKey(ke))
            return false;
        ke.PreventDefault();
        ke.StopPropagation();
        activate();
        return true;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var fl = _fileList;
        var rail = _isRailMode;
        var layout = ResolveLayout();

        var useCardLayout = IsCardLayoutEffective(rail, fl.UseSidebarCardLayout, layout.PaneWidth);
        var rootClasses = "fsb-root"
            + (dark ? " dark" : " light")
            + (_hasWallpaper ? " glass" : "")
            + (rail ? " rail-mode" : "")
            + (useCardLayout ? " card-mode" : "")
            + (_isMultiPane ? " multi-pane" : "")
            + (_resizingSidebar ? " resizing" : "");

        var root = new Div
        {
            Class = rootClasses,
            TabIndex = -1,
            Style = BuildRootInlineStyle(rail, layout.SurfaceWidth),
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape"
                    && (_draggingPin || _draggingGroup || _draggingSection || _draggingPlugin
                        || _dropTargetRowKey != null || _dropTargetHeaderKey != null
                        || _pinDropHint != null || _externalPinDropHint != null || _groupDropHint != null
                        || _sectionDropHint != null || _pluginDropHint != null
                        || FileDragService.IsInternalDragActive))
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    CancelSidebarDrag();
                }
            },
            Ref = _rootRef,
            OnPointerMove = !rail ? HandleRootPointerMove : null,
            OnPointerUp = !rail ? HandleRootPointerUp : null,
            OnPointerCancel = !rail ? e =>
            {
                if (_resizingSidebar)
                    EndSidebarResize(_rootRef.Current ?? e.CurrentTarget);
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
            } : null
        };
        _pinRowRefs.Clear();
        _groupHeaderRefs.Clear();
        _sectionHeaderRefs.Clear();
        _sectionContainerRefs.Clear();
        _pluginRowRefs.Clear();
        _folderRowRefs.Clear();
        var scroll = new Div { Key = "fsb-scroll-inner", Class = "fsb-scroll" };

        if (rail)
        {
            var topToggle = new Div { Class = "fsb-rail-toggle-row" };
            topToggle.Children.Add(BuildSidebarToggleButton(dark, expand: true));
            scroll.Children.Add(topToggle);
        }

        var connectedMounts = GetConnectedMounts(fl);
        var sectionOrder = rail
            ? FileListViewModel.DefaultSidebarSectionOrder
            : (fl.SidebarSectionOrder ?? FileListViewModel.DefaultSidebarSectionOrder);

        var firstVisible = true;
        foreach (var key in sectionOrder)
        {
            Node? section = key switch
            {
                "favorites" when fl.ShowSidebarFavoritesSection => BuildFavoritesSection(fl, dark, rail, firstVisible),
                "recent_files" when !rail && fl.ShowSidebarRecentFilesSection && fl.RecentOpenedFiles.Count > 0 => BuildRecentFilesSection(fl, dark, firstVisible),
                "locations" when fl.ShowSidebarLocationsSection => BuildLocationsSection(fl, dark, rail, firstVisible),
                "mounts" when !rail && fl.ShowSidebarMountsSectionEnabled && connectedMounts.Count > 0 => BuildMountsSection(fl, dark, connectedMounts, firstVisible),
                "plugins" when fl.ShowSidebarPluginsSection => BuildPluginsSection(fl, dark, rail, firstVisible),
                "ai" when !rail && fl.ShowSidebarAiSection => BuildAiSection(fl, dark, firstVisible),
                "custom_groups" when !rail && fl.CustomGroups.Count > 0 => BuildCustomGroupsSection(fl, dark, firstVisible),
                _ => null
            };
            if (section != null)
            {
                section.Key = $"fsb-sec:{key}";
                if (section is Div sDiv && key != "custom_groups")
                {
                    var sRef = new Ref<Element>();
                    sDiv.Ref = sRef;
                    _sectionContainerRefs[key] = sRef;
                    if (_sectionDropHint is { } sh && string.Equals(sh.AnchorSectionKey, key, StringComparison.Ordinal))
                    {
                        var edgeStyle = sh.AfterAnchor ? "bottom:-1px;" : "top:-1px;";
                        sDiv.Style = "position:relative;";
                        sDiv.Children.Add(new Div
                        {
                            Class = "pin-drop-line",
                            Style = $"position:absolute;left:8px;right:8px;{edgeStyle}height:2px;background:var(--accent);border-radius:1px;pointer-events:none;z-index:20;"
                        });
                    }
                }
                scroll.Children.Add(section);
                firstVisible = false;
            }
        }

        var contentLayer = new Div { Class = "fsb-content-layer" };
        contentLayer.Children.Add(AppScrollArea.Wrap(scroll, controller: _sidebarScroll, key: "fsb-scroll-area"));
        contentLayer.Children.Add(BuildFooter(dark, rail));

        var useLiveGlass = _hasWallpaper || ThemeStylesheet.IsThemedBackdrop;
        if (useLiveGlass)
        {
            root.Children.Add(new AwBackdropGlassSurface
            {
                CornerRadius = 10f,
                IsPopupGlass = true,
                ForceLiveBlur = true,
                PreferClampedWallpaper = true,
                BlurRadius = dark ? 24f : 18f,
                OuterShadow = ShadowPreset.PopupGlass,
                RimThickness = 0.5f,
                InlineStyle = "flex:1;min-height:0;width:100%;",
                Child = contentLayer
            });
        }
        else
        {
            var clipInner = new Div { Class = "fsb-clip-inner" };
            clipInner.Children.Add(new DrawingSurface
            {
                Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;z-index:0;",
                ClipToBounds = false,
                PaintVersion = dark ? 1 : 0,
                Draw = ctx => PaintStaticSidebarSurface(ctx, dark)
            });
            clipInner.Children.Add(contentLayer);
            root.Children.Add(clipInner);
            // Outer-only cleared-interior PopupGlass shadow strictly outside the rounded rect (after clipInner at z-index 2).
            root.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.PopupGlass, 10f, dark ? 1 : 0, dark, zIndex: 2));
        }

        if (!rail)
        {
            var handle = new Div
            {
                Ref = _resizeHandleRef,
                Class = "fsb-resize-handle",
                OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Left) return;
                    e.StopPropagation();
                    BeginSidebarResize(e.PointerId, e.Position.X, e.CurrentTarget);
                },
                OnPointerMove = e =>
                {
                    if (!_resizingSidebar) return;
                    if ((e.Buttons & PointerButtons.Left) == 0)
                    {
                        EndSidebarResize(e.CurrentTarget ?? _rootRef.Current);
                        return;
                    }
                    UpdateSidebarResize(e.Position.X);
                },
                OnPointerUp = e =>
                {
                    if (_resizingSidebar)
                        UpdateSidebarResize(e.Position.X);
                    EndSidebarResize(e.CurrentTarget ?? _rootRef.Current);
                },
                OnPointerCancel = e => EndSidebarResize(e.CurrentTarget ?? _rootRef.Current)
            };
            handle.Attributes["title"] = "拖动调整侧栏宽度";
            root.Children.Add(handle);
        }

        return root;
    }

    private Div BuildFavoritesSection(FileListViewModel fl, bool dark, bool rail, bool isFirst)
    {
        var section = new Div { Class = "fsb-section" };
        var collapsed = !rail && IsCollapsed("favorites");
        var useCardLayout = IsCardLayoutEffective(rail, fl.UseSidebarCardLayout, ResolveLayout().PaneWidth);

        if (!rail)
        {
            var favHeader = BuildSectionHeader(
                key: "favorites",
                title: Loc("ui.318", "常用位置"),
                collapsed: collapsed,
                collapsedCount: fl.VisibleSidebarFavoritesCount,
                isFirst: isFirst,
                dark: dark,
                hoverAction: null,
                trailingControl: BuildSidebarToggleButton(dark, expand: false));
            AttachGroupHeaderDropHandlers(favHeader, headerKey: "favorites", groupId: 0, allowGroupReorder: false);
            section.Children.Add(favHeader);
        }

        if (collapsed)
            return section;

        var home = PlatformPath.Normalize(fl.HomeDirectory);
        var current = NormalizedCurrentPath(fl);
        var favorites = new Dictionary<string, Func<Div?>>(StringComparer.Ordinal)
        {
            ["username"] = () => fl.ShowSidebarUsername
                ? BuildItem(
                    label: string.IsNullOrWhiteSpace(fl.UserName) ? Path.GetFileName(home.TrimEnd('/', '\\')) : fl.UserName,
                    iconPath: AppIcons.Person,
                    iconColor: "#3B82F6",
                    active: IsPathActive(current, home),
                    rail: rail,
                    isGridCardItem: useCardLayout,
                    dropRowKey: $"fav:home:{home}",
                    dropTargetPath: home,
                    contextMenuKind: "folder",
                    contextMenuTarget: home,
                    onClick: () => NavigatePath(home))
                : null,
            ["desktop"] = () => fl.ShowSidebarDesktop
                ? BuildSystemFolderItem(fl.DesktopName, "桌面", AppIcons.Desktop, "#0EA5E9", PlatformPath.GetUserFolder(home, "Desktop"), current, rail, useCardLayout)
                : null,
            ["documents"] = () => fl.ShowSidebarDocuments
                ? BuildSystemFolderItem(fl.DocumentsName, "文稿", AppIcons.FileText, "#6366F1", PlatformPath.GetUserFolder(home, "Documents"), current, rail, useCardLayout)
                : null,
            ["downloads"] = () => fl.ShowSidebarDownloads
                ? BuildSystemFolderItem(fl.DownloadsName, "下载", AppIcons.Download, "#10B981", PlatformPath.GetUserFolder(home, "Downloads"), current, rail, useCardLayout)
                : null,
            ["pictures"] = () => fl.ShowSidebarPictures
                ? BuildSystemFolderItem(fl.PicturesName, "图片", AppIcons.Image, "#F59E0B", PlatformPath.GetUserFolder(home, "Pictures"), current, rail, useCardLayout)
                : null,
            ["music"] = () => fl.ShowSidebarMusic
                ? BuildSystemFolderItem(fl.MusicName, "音乐", AppIcons.Music, "#EC4899", PlatformPath.GetUserFolder(home, "Music"), current, rail, useCardLayout)
                : null
        };

        var visibleFavoriteItems = new List<Div>();
        var order = fl.SidebarFavoritesItemOrder ?? FileListViewModel.DefaultSidebarFavoritesItemOrder;
        foreach (var id in order)
        {
            if (favorites.Remove(id, out var factory) && factory() is { } item)
                visibleFavoriteItems.Add(item);
        }
        foreach (var remaining in favorites.Values)
        {
            if (remaining() is { } item)
                visibleFavoriteItems.Add(item);
        }

        if (useCardLayout)
        {
            var gridHost = new Div
            {
                Class = visibleFavoriteItems.Count <= 1 ? "fsb-grid-host single-col" : "fsb-grid-host"
            };
            for (var i = 0; i < visibleFavoriteItems.Count; i++)
            {
                var item = visibleFavoriteItems[i];
                if (visibleFavoriteItems.Count > 1 && visibleFavoriteItems.Count % 2 == 1 && i == visibleFavoriteItems.Count - 1)
                    AppendInlineStyle(item, "grid-column:span 2;");
                gridHost.Children.Add(item);
            }
            section.Children.Add(gridHost);
        }
        else
        {
            foreach (var item in visibleFavoriteItems)
                section.Children.Add(item);
        }

        if (!rail)
        {
            if (fl.PinnedFolders.Count > 0)
            {
                var divider = new Div { Class = "fsb-divider" };
                AttachPinZoneDropHandlers(divider, groupId: 0, anchorId: fl.PinnedFolders[0].Id, afterAnchor: false, hostKey: "favorites:divider");
                if (_externalPinDropHint is { } dh && string.Equals(dh.HostKey, "favorites:divider", StringComparison.Ordinal))
                    divider.Children.Add(BuildExternalPinSlotOverlay(dh.Label, dark, "top:-15px;"));
                section.Children.Add(divider);
            }

            var pinsHost = new Div
            {
                Style = fl.PinnedFolders.Count > 0
                    ? "position:relative;display:flex;flex-direction:column;width:100%;min-height:8px;padding-bottom:4px;overflow:visible;"
                    : "position:relative;display:flex;flex-direction:column;width:100%;min-height:10px;overflow:visible;"
            };
            var showTree = fl.ShowSidebarFolderTreeExpandButton;
            foreach (var pin in fl.PinnedFolders)
                pinsHost.Children.Add(BuildPinnedFolderBlock(pin, current, dark, showTree));

            var tailAnchorId = fl.PinnedFolders.Count > 0 ? fl.PinnedFolders[^1].Id : (int?)null;
            AttachPinZoneDropHandlers(pinsHost, groupId: 0, anchorId: tailAnchorId, afterAnchor: true, hostKey: "favorites:tail");
            if (_externalPinDropHint is { } th && string.Equals(th.HostKey, "favorites:tail", StringComparison.Ordinal))
                pinsHost.Children.Add(BuildExternalPinSlotOverlay(th.Label, dark, "bottom:-12px;"));
            section.Children.Add(pinsHost);
        }

        return section;
    }

    private Div BuildRecentFilesSection(FileListViewModel fl, bool dark, bool isFirst)
    {
        var section = new Div { Class = "fsb-section" };
        var collapsed = IsCollapsed("recent_files");
        section.Children.Add(BuildSectionHeader(
            key: "recent_files",
            title: Loc("sidebar.recent_files.title", "最近打开的文件"),
            collapsed: collapsed,
            collapsedCount: fl.RecentOpenedFiles.Count,
            isFirst: isFirst,
            dark: dark));

        if (collapsed)
            return section;

        var iconColor = dark ? "#B8BEC8" : "#4A505A";
        foreach (var recent in fl.RecentOpenedFiles)
        {
            var path = recent.Path;
            var item = BuildItem(
                label: recent.Name,
                iconPath: AppIcons.History,
                iconColor: iconColor,
                active: false,
                rail: false,
                tooltip: path,
                onClick: () => OpenRecentFile(path));
            section.Children.Add(item);
        }
        return section;
    }

    private Div BuildLocationsSection(FileListViewModel fl, bool dark, bool rail, bool isFirst)
    {
        var section = new Div { Class = "fsb-section" };
        var collapsed = !rail && IsCollapsed("locations");
        var sectionTitle = string.IsNullOrWhiteSpace(fl.LocationsSectionTitle) ? "这台 Mac" : fl.LocationsSectionTitle;

        if (!rail)
        {
            section.Children.Add(BuildSectionHeader(
                key: "locations",
                title: sectionTitle,
                collapsed: collapsed,
                collapsedCount: fl.VisibleSidebarLocationsCount,
                isFirst: isFirst,
                dark: dark));
        }

        if (collapsed)
            return section;

        var current = NormalizedCurrentPath(fl);
        var rootDir = PlatformPath.Normalize(OperatingSystem.IsWindows()
            ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")
            : "/");
        var showTree = !rail && fl.ShowSidebarFolderTreeExpandButton;
        var volumeColor = dark ? "#94A3B8" : "#64748B";
        var iCloudPath = !OperatingSystem.IsWindows()
            ? (_services.GetService<ICloudDriveService>()?.ICloudDrivePath ?? fl.CloudDrive?.ICloudDrivePath)
            : null;
        var trashPath = !string.IsNullOrWhiteSpace(fl.TrashPath)
            ? fl.TrashPath
            : Path.Combine(fl.HomeDirectory, ".Trash");

        var blocks = new Dictionary<string, Action<Div>>(StringComparer.Ordinal)
        {
            ["disks"] = host =>
            {
                if (fl.ShowSidebarMacintoshHd)
                {
                    var sysDisk = fl.SystemDiskTreeItem ?? EnsureFallbackSystemDisk(rootDir, fl.VolumeName);
                    var displayName = !string.IsNullOrWhiteSpace(fl.VolumeName)
                        ? fl.VolumeName
                        : (!string.IsNullOrWhiteSpace(sysDisk.DisplayName) ? sysDisk.DisplayName : "Macintosh HD");
                    host.Children.Add(BuildDiskTreeBlock(
                        sysDisk,
                        displayName,
                        rootDir,
                        current,
                        volumeColor,
                        dark,
                        rail,
                        showTree));
                }

                if (fl.AdditionalLocalDiskTreeItems.Count > 0)
                {
                    foreach (var disk in fl.AdditionalLocalDiskTreeItems)
                    {
                        host.Children.Add(BuildDiskTreeBlock(
                            disk,
                            disk.DisplayName,
                            disk.Path,
                            current,
                            volumeColor,
                            dark,
                            rail,
                            showTree));
                    }
                }
            },
            ["icloud"] = host =>
            {
                if (!fl.ShowSidebarICloudItem) return;
                var label = Loc("sidebar.locations.icloud", "iCloud 云盘");
                var active = !string.IsNullOrWhiteSpace(iCloudPath) && IsPathActive(current, iCloudPath);
                host.Children.Add(BuildItem(
                    label: label,
                    iconPath: AppIcons.Cloud,
                    iconColor: "#0EA5E9",
                    active: active,
                    rail: rail,
                    dropRowKey: !string.IsNullOrWhiteSpace(iCloudPath) ? $"loc:icloud:{iCloudPath}" : null,
                    dropTargetPath: iCloudPath,
                    contextMenuKind: !string.IsNullOrWhiteSpace(iCloudPath) ? "folder" : null,
                    contextMenuTarget: iCloudPath,
                    onClick: () =>
                    {
                        if (!string.IsNullOrWhiteSpace(iCloudPath))
                            NavigatePath(iCloudPath);
                    }));
            },
            ["network"] = host =>
            {
                if (!fl.ShowSidebarNetwork) return;
                var active = string.Equals(_activePage, "Network", StringComparison.Ordinal) || fl.IsNetworkPage;
                host.Children.Add(BuildItem(
                    label: Loc("network.title", "网络"),
                    iconPath: AppIcons.Network,
                    iconColor: "#0EA5E9",
                    active: active,
                    rail: rail,
                    onClick: () => _onOpenPage("Network")));
            },
            ["applications"] = host =>
            {
                if (!fl.ShowSidebarApplications) return;
                const string appsPath = "/Applications";
                host.Children.Add(BuildItem(
                    label: string.IsNullOrWhiteSpace(fl.ApplicationsName) ? "应用程序" : fl.ApplicationsName,
                    iconPath: AppIcons.Apps,
                    iconColor: "#8B5CF6",
                    active: IsPathActive(current, appsPath),
                    rail: rail,
                    dropRowKey: "loc:apps",
                    dropTargetPath: appsPath,
                    contextMenuKind: "folder",
                    contextMenuTarget: appsPath,
                    onClick: () => NavigatePath(appsPath)));
            },
            ["trash"] = host =>
            {
                if (!fl.ShowSidebarTrash) return;
                var active = fl.IsTrashActive || IsPathActive(current, trashPath);
                host.Children.Add(BuildItem(
                    label: string.IsNullOrWhiteSpace(fl.TrashName) ? "废纸篓" : fl.TrashName,
                    iconPath: AppIcons.Trash,
                    iconColor: "#94A3B8",
                    active: active,
                    rail: rail,
                    dropRowKey: "loc:trash",
                    dropTargetPath: trashPath,
                    contextMenuKind: "folder",
                    contextMenuTarget: trashPath,
                    onClick: () => NavigatePath(trashPath)));
            }
        };

        var order = fl.SidebarLocationsItemOrder ?? FileListViewModel.DefaultSidebarLocationsItemOrder;
        foreach (var id in order)
        {
            if (blocks.Remove(id, out var add))
                add(section);
        }
        foreach (var remaining in blocks.Values)
            remaining(section);

        return section;
    }

    private Div BuildMountsSection(
        FileListViewModel fl,
        bool dark,
        List<MountEntry> mounts,
        bool isFirst)
    {
        var section = new Div { Class = "fsb-section" };
        var collapsed = IsCollapsed("mounts");

        var diskTitle = Loc("disk.title", "磁盘管理");
        var gearBtn = new Div
        {
            Class = "fsb-header-action",
            TabIndex = 0,
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                _onOpenPage("Disks");
            },
            OnKeyDown = ke => TryHandleActivationKey(ke, () => _onOpenPage("Disks"))
        };
        gearBtn.Attributes["title"] = diskTitle;
        gearBtn.Attributes["role"] = "button";
        gearBtn.Attributes["aria-label"] = diskTitle;
        gearBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Settings, 12, dark ? "#A4AAB5" : "#59606B"));

        section.Children.Add(BuildSectionHeader(
            key: "mounts",
            title: Loc("network.mounts", "挂载"),
            collapsed: collapsed,
            collapsedCount: mounts.Count,
            isFirst: isFirst,
            dark: dark,
            hoverAction: gearBtn));

        if (collapsed)
            return section;

        var current = NormalizedCurrentPath(fl);
        var ejectColor = dark ? "#A4AAB5" : "#59606B";

        foreach (var entry in mounts)
        {
            var rowKey = $"mount:{entry.Identity}";
            var active = entry.NetworkRow is { Server.ServiceType: RemoteServiceType.Sftp } sftpRow
                ? (fl.IsRemoteView && fl.CurrentRemoteServerId == sftpRow.Server!.Id)
                : (entry.NetworkRow?.Volume != null
                    ? DirectoryAccess.IsWithin(fl.CurrentPath, entry.NetworkRow.Volume.Path)
                    : (!string.IsNullOrWhiteSpace(entry.Path) && IsPathActive(current, entry.Path)));

            var ejectTitle = entry.NetworkRow?.Server != null
                ? Loc("network.disconnect", "断开连接")
                : Loc("ui.319", "推出");
            var ejectBtn = new Div
            {
                Class = "fsb-item-action",
                TabIndex = 0,
                OnPointerDown = e => e.StopPropagation(),
                OnClick = e =>
                {
                    e.StopPropagation();
                    EjectMount(entry);
                },
                OnKeyDown = ke => TryHandleActivationKey(ke, () => EjectMount(entry))
            };
            ejectBtn.Attributes["title"] = ejectTitle;
            ejectBtn.Attributes["role"] = "button";
            ejectBtn.Attributes["aria-label"] = ejectTitle;
            ejectBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Eject, 12, ejectColor));

            var row = BuildItem(
                label: entry.DisplayName,
                iconPath: entry.IconPath,
                iconColor: "#14B8A6",
                active: active,
                rail: false,
                tooltip: entry.Tooltip,
                dropRowKey: !string.IsNullOrWhiteSpace(entry.Path) ? rowKey : null,
                dropTargetPath: !string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : null,
                trailingControl: ejectBtn,
                contextMenuKind: "mount",
                contextMenuTarget: !string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : entry.Identity,
                onClick: () => OpenMount(entry));

            section.Children.Add(row);
        }

        return section;
    }

    private Div BuildPluginsSection(FileListViewModel fl, bool dark, bool rail, bool isFirst)
    {
        var section = new Div { Class = "fsb-section" };
        var collapsed = !rail && IsCollapsed("plugins");

        if (!rail)
        {
            section.Children.Add(BuildSectionHeader(
                key: "plugins",
                title: Loc("ui.183", "插件"),
                collapsed: collapsed,
                collapsedCount: fl.VisibleSidebarPluginsCount,
                isFirst: isFirst,
                dark: dark));
        }

        if (collapsed)
            return section;

        var gitColor = dark ? "#FB923C" : "#F97316";
        var (beforeGit, afterGit) = SplitPluginItems(fl);

        foreach (var pi in beforeGit)
            section.Children.Add(BuildPluginItemRow(pi, gitColor, rail));

        if (fl.ShowSidebarGitWorkspace)
        {
            var gitActive = string.Equals(_activePage, "Git", StringComparison.Ordinal);
            var gitBadge = fl.HasGitDirtyRepositories ? fl.GitDirtyRepositoryCount.ToString() : null;
            var gitRow = BuildItem(
                label: Loc("gitw.title", "Git 仓库"),
                iconPath: AppIcons.GitBranch,
                iconColor: gitColor,
                active: gitActive,
                rail: rail,
                badge: gitBadge,
                badgeTooltip: Loc("gitw.badge-hint", "有未提交更改的仓库"),
                onClick: () => _onOpenPage("Git"));
            AttachPluginReorderHandlers(gitRow, VirtualPath.Git, rail);
            section.Children.Add(gitRow);
        }

        foreach (var pi in afterGit)
            section.Children.Add(BuildPluginItemRow(pi, gitColor, rail));

        return section;
    }

    private Div BuildPluginItemRow(PluginSidebarItemModel pi, string iconColor, bool rail)
    {
        var active = string.Equals(_activePage, "PluginSurface", StringComparison.Ordinal)
            && string.Equals(_fileList.CurrentPath, pi.VirtualRoute, StringComparison.Ordinal);
        var row = BuildItem(
            label: pi.Title,
            iconPath: !string.IsNullOrWhiteSpace(pi.IconData) ? pi.IconData : AppIcons.PuzzlePiece,
            iconColor: iconColor,
            active: active,
            rail: rail,
            badge: pi.HasBadge ? pi.BadgeCount.ToString() : null,
            badgeTooltip: pi.BadgeTooltip,
            onClick: () => _onOpenPluginSurface(pi.PluginId, pi.SurfaceId));
        AttachPluginReorderHandlers(row, pi.VirtualRoute, rail);
        return row;
    }

    private void AttachPluginReorderHandlers(Div row, string route, bool rail)
    {
        if (rail) return;
        var elRef = new Ref<Element>();
        row.Ref = elRef;
        _pluginRowRefs.Add((route, elRef));

        if (_pluginDropHint is { } ph && string.Equals(ph.AnchorRoute, route, StringComparison.Ordinal))
        {
            var edgeStyle = ph.AfterAnchor ? "bottom:-1px;" : "top:-1px;";
            row.Style = "position:relative;";
            row.Children.Add(new Div
            {
                Class = "pin-drop-line",
                Style = $"position:absolute;left:8px;right:8px;{edgeStyle}height:2px;background:var(--accent);border-radius:1px;pointer-events:none;z-index:20;"
            });
        }

        var prevDown = row.OnPointerDown;
        row.OnPointerDown = e =>
        {
            prevDown?.Invoke(e);
            if (e.Button != PointerButtons.Left) return;
            _pressedPluginRoute = route;
            _pluginPressPos = e.Position;
            _draggingPlugin = false;
            _pluginPointerId = e.PointerId;
            _suppressClickAfterDrag = false;
        };
    }

    private Div BuildAiSection(FileListViewModel fl, bool dark, bool isFirst)
    {
        var section = new Div { Class = "fsb-section" };
        var collapsed = IsCollapsed("ai");
        var useCardLayout = IsCardLayoutEffective(false, fl.UseSidebarCardLayout, ResolveLayout().PaneWidth);

        section.Children.Add(BuildSectionHeader(
            key: "ai",
            title: Loc("ui.131", "AI 智能"),
            collapsed: collapsed,
            collapsedCount: fl.VisibleSidebarAiCount,
            isFirst: isFirst,
            dark: dark));

        if (collapsed)
            return section;

        var aiColor = dark ? "#818CF8" : "#6366F1";
        var isAiPage = string.Equals(_activePage, "Ai", StringComparison.Ordinal) || fl.IsAiView;
        var activeAiMode = !string.IsNullOrEmpty(ActiveAiMode)
            ? AiSearchView.ToAiViewMode(ActiveAiMode)
            : fl.AiViewMode;

        var aiItems = new Dictionary<string, Func<Div?>>(StringComparer.Ordinal)
        {
            ["people"] = () => fl.ShowSidebarAiPeople
                ? BuildItem(Loc("ui.143", "人物"), AppIcons.People, aiColor, isAiPage && activeAiMode == AiViewMode.People, false, isGridCardItem: useCardLayout, onClick: () => OpenAi(AiViewMode.People))
                : null,
            ["categories"] = () => fl.ShowSidebarAiCategories
                ? BuildItem(Loc("ui.152", "分类"), AppIcons.Grid, aiColor, isAiPage && activeAiMode == AiViewMode.Categories, false, isGridCardItem: useCardLayout, onClick: () => OpenAi(AiViewMode.Categories))
                : null,
            ["locations"] = () => fl.ShowSidebarAiLocations
                ? BuildItem(Loc("ui.163", "地点"), AppIcons.Location, aiColor, isAiPage && activeAiMode == AiViewMode.Locations, false, isGridCardItem: useCardLayout, onClick: () => OpenAi(AiViewMode.Locations))
                : null,
            ["dates"] = () => fl.ShowSidebarAiDates
                ? BuildItem(Loc("ui.200", "日期"), AppIcons.Calendar, aiColor, isAiPage && activeAiMode == AiViewMode.Dates, false, isGridCardItem: useCardLayout, onClick: () => OpenAi(AiViewMode.Dates))
                : null,
            ["textsearch"] = () => fl.ShowSidebarAiTextSearch
                ? BuildItem(Loc("ui.196", "文字搜索"), AppIcons.Search, aiColor, isAiPage && activeAiMode == AiViewMode.TextSearch, false, isGridCardItem: useCardLayout, onClick: () => OpenAi(AiViewMode.TextSearch))
                : null
        };

        var visibleAi = new List<(string Id, Div Item)>();
        var order = fl.SidebarAiItemOrder ?? FileListViewModel.DefaultSidebarAiItemOrder;
        foreach (var id in order)
        {
            if (aiItems.Remove(id, out var factory) && factory() is { } item)
                visibleAi.Add((id, item));
        }
        foreach (var (id, remaining) in aiItems)
        {
            if (remaining() is { } item)
                visibleAi.Add((id, item));
        }

        if (useCardLayout)
        {
            var gridHost = new Div { Class = "fsb-grid-host" };
            var idx = 0;
            while (idx < visibleAi.Count)
            {
                var cur = visibleAi[idx];
                var isFullRow = string.Equals(cur.Id, "textsearch", StringComparison.Ordinal);
                if (isFullRow)
                {
                    AppendInlineStyle(cur.Item, "grid-column:span 2;");
                    gridHost.Children.Add(cur.Item);
                    idx++;
                }
                else if (idx + 1 < visibleAi.Count && !string.Equals(visibleAi[idx + 1].Id, "textsearch", StringComparison.Ordinal))
                {
                    gridHost.Children.Add(cur.Item);
                    gridHost.Children.Add(visibleAi[idx + 1].Item);
                    idx += 2;
                }
                else
                {
                    AppendInlineStyle(cur.Item, "grid-column:span 2;");
                    gridHost.Children.Add(cur.Item);
                    idx++;
                }
            }
            section.Children.Add(gridHost);
        }
        else
        {
            foreach (var (_, item) in visibleAi)
                section.Children.Add(item);
        }

        return section;
    }

    private Div BuildCustomGroupsSection(FileListViewModel fl, bool dark, bool isFirst)
    {
        var host = new Div { Class = "fsb-section" };
        var current = NormalizedCurrentPath(fl);
        var showTree = fl.ShowSidebarFolderTreeExpandButton;

        for (var i = 0; i < fl.CustomGroups.Count; i++)
        {
            var group = fl.CustomGroups[i];
            var key = $"group:{group.Id}";
            var collapsed = group.IsCollapsed;
            var groupId = group.Id;
            var groupName = group.Name;

            var isEditingGroup = _editingGroupId == groupId;
            Node? titleOverride = null;
            if (isEditingGroup)
            {
                titleOverride = new global::AwAUI.UI.Input
                {
                    Key = $"fsb-group-rename:{groupId}",
                    Ref = _editingGroupInputRef,
                    Value = _editingGroupDraft,
                    Style = "flex:1;min-width:60px;height:20px;padding:0 5px;border-radius:4px;border:none;outline:none;background:var(--surface-elevated);color:var(--text-primary);font-family:var(--font-ui);font-size:11.5px;font-weight:600;box-shadow:var(--shadow-control);caret-color:var(--input-caret);box-sizing:border-box;",
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e => e.StopPropagation(),
                    OnDoubleClick = e => e.StopPropagation(),
                    OnInput = e => _editingGroupDraft = e.Value ?? string.Empty,
                    OnSubmit = _ =>
                    {
                        if (_suppressGroupNextEnter)
                        {
                            _suppressGroupNextEnter = false;
                            return;
                        }
                        CommitInlineGroupRename(groupId, groupName);
                    },
                    OnBlur = _ =>
                    {
                        if (_suppressGroupBlurCommit || _finishingGroupRename) return;
                        CommitInlineGroupRename(groupId, groupName);
                    },
                    OnKeyDown = ke =>
                    {
                        if (ke.Key == "Enter")
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            _suppressGroupNextEnter = true;
                            CommitInlineGroupRename(groupId, groupName);
                            Dispatcher.UIThread.Post(() => _suppressGroupNextEnter = false);
                        }
                        else if (ke.Key == "Escape")
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            _suppressGroupBlurCommit = true;
                            CancelInlineGroupRename();
                            Dispatcher.UIThread.Post(() => _suppressGroupBlurCommit = false);
                        }
                        else if (IsSpaceActivationKey(ke)
                            || ke.Key is "ArrowLeft" or "ArrowRight" or "ArrowUp" or "ArrowDown" or "Home" or "End" or "Backspace" or "Delete")
                        {
                            ke.StopPropagation();
                        }
                    }
                };
                if (IsMounted && _groupRenameAutoFocused != groupId)
                {
                    _groupRenameAutoFocused = groupId;
                    ScheduleGroupRenameFocus(groupId);
                }
            }

            var header = BuildSectionHeader(
                key: key,
                title: group.Name,
                collapsed: collapsed,
                collapsedCount: group.Folders.Count,
                isFirst: isFirst && i == 0,
                dark: dark,
                hoverAction: null,
                titleOverride: titleOverride,
                onToggleOverride: () =>
                {
                    if (_editingGroupId == groupId) return;
                    fl.ToggleCustomGroupCollapsed(groupId);
                    if (IsMounted) Invalidate();
                });
            var ghRef = new Ref<Element>();
            header.Ref = ghRef;
            _groupHeaderRefs[groupId] = ghRef;
            header.OnPointerDown = e =>
            {
                if (_editingGroupId == groupId)
                {
                    if (e.Button == PointerButtons.Right)
                        e.StopPropagation();
                    return;
                }
                if (e.Button == PointerButtons.Right)
                {
                    e.StopPropagation();
                    OnItemContextMenu?.Invoke("custom_group", groupId.ToString(), e.Position);
                    return;
                }
                if (e.Button == PointerButtons.Left)
                {
                    _pressedGroupId = groupId;
                    _groupPressPos = e.Position;
                    _draggingGroup = false;
                    _groupPointerId = e.PointerId;
                    _suppressClickAfterDrag = false;
                }
            };
            AttachGroupHeaderDropHandlers(header, headerKey: key, groupId: groupId, allowGroupReorder: true);
            host.Children.Add(header);

            if (!collapsed)
            {
                var bodyHost = new Div
                {
                    Style = "position:relative;display:flex;flex-direction:column;width:100%;min-height:8px;padding-bottom:6px;overflow:visible;"
                };
                foreach (var pin in group.Folders)
                    bodyHost.Children.Add(BuildPinnedFolderBlock(pin, current, dark, showTree));
                var tailAnchorId = group.Folders.Count > 0 ? group.Folders[^1].Id : (int?)null;
                var bodyHostKey = $"group:{groupId}:tail";
                AttachPinZoneDropHandlers(bodyHost, groupId: groupId, anchorId: tailAnchorId, afterAnchor: true, hostKey: bodyHostKey);
                if (_externalPinDropHint is { } bh && string.Equals(bh.HostKey, bodyHostKey, StringComparison.Ordinal))
                    bodyHost.Children.Add(BuildExternalPinSlotOverlay(bh.Label, dark, "bottom:-10px;"));
                host.Children.Add(bodyHost);
            }
        }

        return host;
    }

    private Div BuildPinnedFolderBlock(PinnedFolder pin, string current, bool dark, bool showTree)
    {
        var container = new Div { Style = "display:flex;flex-direction:column;width:100%;" };
        var folderColor = dark ? "#59DBFE" : "#29C5F6";
        var rowKey = $"pin:{pin.GroupId}:{pin.Id}:{pin.FolderPath}";
        var active = IsPathActive(current, pin.FolderPath);

        var unpinTitle = Loc("ui.315", "取消固定");
        var unpinBtn = new Div
        {
            Class = "fsb-item-action",
            TabIndex = 0,
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                UnpinFolder(pin);
            },
            OnKeyDown = ke => TryHandleActivationKey(ke, () => UnpinFolder(pin))
        };
        unpinBtn.Attributes["title"] = unpinTitle;
        unpinBtn.Attributes["role"] = "button";
        unpinBtn.Attributes["aria-label"] = unpinTitle;
        unpinBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Pin, 12, dark ? "#A4AAB5" : "#59606B"));

        var chevron = showTree
            ? BuildTreeChevron(pin.CanExpand, pin.IsExpanded, dark, () => TogglePinnedFolder(pin))
            : null;

        var row = BuildItem(
            label: pin.DisplayName,
            iconPath: AppIcons.FolderSolid,
            iconColor: folderColor,
            active: active,
            rail: false,
            tooltip: pin.FolderPath,
            dropRowKey: rowKey,
            dropTargetPath: pin.FolderPath,
            pinAnchor: pin,
            leadingControl: chevron,
            trailingControl: unpinBtn,
            contextMenuKind: "pin",
            contextMenuTarget: pin.FolderPath,
            onClick: () => NavigatePath(pin.FolderPath));
        container.Children.Add(row);

        if (showTree && pin.IsExpanded && pin.Children.Count > 0)
        {
            foreach (var child in pin.Children)
                AppendTreeNode(container, child, current, dark, 1);
        }

        return container;
    }

    private Div BuildDiskTreeBlock(
        SidebarDiskTreeItem disk,
        string displayName,
        string targetPath,
        string current,
        string iconColor,
        bool dark,
        bool rail,
        bool showTree)
    {
        var container = new Div
        {
            Style = rail
                ? "display:flex;flex-direction:column;align-items:center;"
                : "display:flex;flex-direction:column;width:100%;"
        };
        var active = IsPathActive(current, targetPath);

        var chevron = showTree
            ? BuildTreeChevron(disk.CanExpand, disk.IsExpanded, dark, () => ToggleDiskTree(disk))
            : null;

        container.Children.Add(BuildItem(
            label: displayName,
            iconPath: AppIcons.ExternalDrive,
            iconColor: iconColor,
            active: active,
            rail: rail,
            tooltip: displayName,
            dropRowKey: $"disk:{targetPath}",
            dropTargetPath: targetPath,
            leadingControl: chevron,
            contextMenuKind: "mount",
            contextMenuTarget: targetPath,
            onClick: () => NavigatePath(targetPath)));

        if (showTree && disk.IsExpanded && disk.Children.Count > 0)
        {
            foreach (var child in disk.Children)
                AppendTreeNode(container, child, current, dark, 1);
        }

        return container;
    }

    private void AppendTreeNode(Div container, SidebarFolderTreeNode node, string current, bool dark, int depth)
    {
        if (depth > MaxTreeDepth) return;
        var padLeft = 10 + Math.Min(depth, MaxTreeDepth) * 14;
        var folderColor = dark ? "#59DBFE" : "#29C5F6";
        var chevron = BuildTreeChevron(node.CanExpand, node.IsExpanded, dark, () => ToggleTreeNode(node));

        var row = BuildItem(
            label: node.Name,
            iconPath: AppIcons.FolderSolid,
            iconColor: folderColor,
            active: IsPathActive(current, node.FullPath),
            rail: false,
            isTreeChild: true,
            paddingLeftPx: padLeft,
            tooltip: node.Name,
            dropRowKey: $"tree:{node.FullPath}",
            dropTargetPath: node.FullPath,
            leadingControl: chevron,
            contextMenuKind: "folder",
            contextMenuTarget: node.FullPath,
            onClick: () => NavigatePath(node.FullPath));
        container.Children.Add(row);

        if (node.IsExpanded && node.Children.Count > 0)
        {
            foreach (var child in node.Children)
                AppendTreeNode(container, child, current, dark, depth + 1);
        }
    }

    private Div BuildFooter(bool dark, bool rail)
    {
        var footer = new Div { Class = "fsb-footer" };

        var subBadge = BuildSubscriptionBadge(dark, rail);
        if (subBadge != null)
            footer.Children.Add(subBadge);

        var active = string.Equals(_activePage, "Settings", StringComparison.Ordinal);
        var settingsIconColor = dark ? "#9AA3B2" : "#646D7A";
        footer.Children.Add(BuildItem(
            label: Loc("ui.072", "设置"),
            iconPath: AppIcons.Settings,
            iconColor: settingsIconColor,
            active: active,
            rail: rail,
            onClick: () => _onOpenPage("Settings")));
        return footer;
    }

    private Div? BuildSubscriptionBadge(bool dark, bool rail)
    {
        var access = _featureAccess ?? _services.GetService<FeatureAccessService>() ?? FeatureAccess.Current;
        var snapshot = access?.Snapshot;
        var show = snapshot is { State: FeatureAccessState.AppTrial or FeatureAccessState.Free };
        if (!show && DistributionChannel.IsAppStore && OnOpenSubscription != null)
            show = true;
        if (!show) return null;

        string label;
        if (snapshot?.State == FeatureAccessState.AppTrial)
        {
            if (snapshot.ExpiresAt is { } expires)
            {
                var days = Math.Max(0, (int)Math.Ceiling((expires - DateTimeOffset.UtcNow).TotalDays));
                label = days > 0 ? $"试用剩余 {days} 天" : "试用中";
            }
            else
            {
                label = "试用中";
            }
        }
        else
        {
            label = "升级 Pro";
        }

        var pill = new Div
        {
            Class = rail ? "fsb-sub-pill rail" : "fsb-sub-pill",
            TabIndex = 0,
            OnClick = _ => OpenSubscription(),
            OnKeyDown = ke => TryHandleActivationKey(ke, OpenSubscription)
        };
        pill.Attributes["title"] = label;
        pill.Attributes["role"] = "button";
        pill.Attributes["aria-label"] = label;
        pill.Children.Add(FluentIcon.CreatePathIcon(AppIcons.StarOutline, rail ? 11 : 12, dark ? "#8AB4FF" : "#2463D4"));
        if (!rail)
            pill.Children.Add(new Span(label));
        return pill;
    }

    private void OpenSubscription()
    {
        if (OnOpenSubscription != null)
        {
            OnOpenSubscription();
            return;
        }
        var access = _featureAccess ?? _services.GetService<FeatureAccessService>() ?? FeatureAccess.Current;
        var subscription = _services.GetService<SubscriptionService>() ?? access?.Subscription;
        AwModalHost.Show(
            "Pro 订阅",
            close => new SubscriptionView(access, close, PremiumFeature.None, subscription),
            width: 520,
            maxHeight: 680);
    }

    /// <summary>Starts inline editing for a custom sidebar group header.</summary>
    public void BeginInlineRenameGroup(int groupId, string currentName)
    {
        if (_editingGroupId == groupId) return;
        _editingGroupId = groupId;
        _editingGroupDraft = currentName ?? string.Empty;
        _finishingGroupRename = false;
        _suppressGroupNextEnter = false;
        _suppressGroupBlurCommit = false;
        _groupRenameSelectionApplied = null;
        _groupRenameAutoFocused = null;
        if (IsMounted) Invalidate();
    }

    private void CancelInlineGroupRename()
    {
        if (!_editingGroupId.HasValue) return;
        _suppressGroupBlurCommit = true;
        _editingGroupId = null;
        _editingGroupDraft = string.Empty;
        _groupRenameSelectionApplied = null;
        _groupRenameAutoFocused = null;
        _suppressGroupNextEnter = false;
        if (IsMounted) Invalidate();
        Dispatcher.UIThread.Post(() => _suppressGroupBlurCommit = false);
    }

    private void CommitInlineGroupRename(int groupId, string originalName)
    {
        if (_finishingGroupRename || _editingGroupId != groupId) return;
        _finishingGroupRename = true;
        _suppressGroupBlurCommit = true;
        var trimmed = _editingGroupDraft.Trim();
        try
        {
            _editingGroupId = null;
            _editingGroupDraft = string.Empty;
            _groupRenameSelectionApplied = null;
            _groupRenameAutoFocused = null;
            _suppressGroupNextEnter = false;
            if (IsMounted) Invalidate();
            if (!string.IsNullOrEmpty(trimmed) && !string.Equals(trimmed, originalName, StringComparison.Ordinal))
                LaunchFireAndForget(CommitRenameGroupAsync(groupId, trimmed));
        }
        finally
        {
            _finishingGroupRename = false;
            Dispatcher.UIThread.Post(() => _suppressGroupBlurCommit = false);
        }
    }

    private async Task CommitRenameGroupAsync(int groupId, string trimmed)
    {
        var pinService = _pinnedFolders ?? _services.GetService<IPinnedFolderService>();
        if (pinService == null) return;
        try
        {
            await pinService.RenameGroupAsync(groupId, trimmed).ConfigureAwait(false);
            Dispatcher.UIThread.Post(ScheduleInvalidate);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"重命名失败：{ex.Message}", "error");
        }
    }

    private void ScheduleGroupRenameFocus(int groupId, int attempt = 0)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted || _editingGroupId != groupId) return;
            if (_editingGroupInputRef.Current is { } el)
            {
                if (!el.IsFocused)
                    el.Focus();
                if (_groupRenameSelectionApplied != groupId && el is InputElement inputEl)
                {
                    _groupRenameSelectionApplied = groupId;
                    inputEl.SelectAll();
                }
            }
            else if (attempt < 2)
            {
                ScheduleGroupRenameFocus(groupId, attempt + 1);
            }
        }, DispatcherPriority.Loaded);
    }

    /// <summary>Cancels any active inline group rename, pointer-capture sidebar reorder, or drag-over indicator (e.g. Escape).</summary>
    public bool CancelActiveReorder()
    {
        var hadRename = _editingGroupId.HasValue;
        if (hadRename)
            CancelInlineGroupRename();
        var had = _draggingPin || _pressedPin != null
            || _draggingGroup || _pressedGroupId != null
            || _draggingSection || _pressedSectionKey != null
            || _draggingPlugin || _pressedPluginRoute != null
            || _pinDropHint != null || _externalPinDropHint != null || _groupDropHint != null
            || _sectionDropHint != null || _pluginDropHint != null;
        if (had)
            CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
        return hadRename || had;
    }

    public bool IsAnyReorderActive
        => _draggingPin || _draggingGroup || _draggingSection || _draggingPlugin;

    public bool IsSectionCollapsed(string key) => IsCollapsed(key);

    public void SetSectionCollapsed(string key, bool collapsed)
    {
        if (IsCollapsed(key) == collapsed) return;
        ToggleSection(key);
    }

    public SidebarRectSnapshot GetRectSnapshot()
    {
        var pins = new List<(int Id, int GroupId, string Path, string Name, global::AwAUI.Rect Rect)>();
        foreach (var (pin, elRef) in _pinRowRefs)
        {
            if (elRef.Current is { } el)
                pins.Add((pin.Id, pin.GroupId, pin.FolderPath, pin.DisplayName, el.GetBoundingClientRect()));
        }
        var groups = new List<(int Id, string Name, bool Collapsed, global::AwAUI.Rect Rect)>();
        foreach (var g in _fileList.CustomGroups)
        {
            if (_groupHeaderRefs.TryGetValue(g.Id, out var r) && r.Current is { } el)
                groups.Add((g.Id, g.Name, g.IsCollapsed, el.GetBoundingClientRect()));
        }
        var sections = new List<(string Key, global::AwAUI.Rect HeaderRect, global::AwAUI.Rect ContainerRect)>();
        foreach (var key in _fileList.SidebarSectionOrder)
        {
            var hr = _sectionHeaderRefs.TryGetValue(key, out var hRef) && hRef.Current is { } hEl ? hEl.GetBoundingClientRect() : default;
            var cr = _sectionContainerRefs.TryGetValue(key, out var cRef) && cRef.Current is { } cEl ? cEl.GetBoundingClientRect() : default;
            if (hr.Width > 0 || cr.Width > 0)
                sections.Add((key, hr, cr));
        }
        var plugins = new List<(string Route, global::AwAUI.Rect Rect)>();
        foreach (var (route, r) in _pluginRowRefs)
        {
            if (r.Current is { } el)
                plugins.Add((route, el.GetBoundingClientRect()));
        }
        var favHeaderRect = _sectionHeaderRefs.TryGetValue("favorites", out var fh) && fh.Current is { } fhEl
            ? fhEl.GetBoundingClientRect()
            : default;
        var resizeRect = _resizeHandleRef.Current is { } rzEl ? rzEl.GetBoundingClientRect() : default;
        return new SidebarRectSnapshot(SidebarWidth, favHeaderRect, resizeRect, pins, groups, sections, plugins);
    }

    public readonly record struct SidebarRectSnapshot(
        int Width,
        global::AwAUI.Rect FavoritesHeaderRect,
        global::AwAUI.Rect ResizeHandleRect,
        IReadOnlyList<(int Id, int GroupId, string Path, string Name, global::AwAUI.Rect Rect)> Pins,
        IReadOnlyList<(int Id, string Name, bool Collapsed, global::AwAUI.Rect Rect)> CustomGroups,
        IReadOnlyList<(string Key, global::AwAUI.Rect HeaderRect, global::AwAUI.Rect ContainerRect)> Sections,
        IReadOnlyList<(string Route, global::AwAUI.Rect Rect)> PluginItems);

    internal readonly record struct SidebarLayoutMetrics(
        bool IsCompact,
        int PaneWidth,
        int SurfaceWidth,
        int MinPaneWidth,
        int MaxPaneWidth,
        int RailWidth);

    private SidebarLayoutMetrics ResolveLayout()
        => ResolveSidebarLayout(_workspaceWidth, EffectiveForceCompact, _dragSidebarWidth ?? _preferredSidebarWidth);

    internal static SidebarLayoutMetrics ResolveSidebarLayout(double workspaceWidth, bool forceCompact, int preferredPaneWidth = 0)
    {
        var hasWidth = double.IsFinite(workspaceWidth) && workspaceWidth > 0;
        var compact = forceCompact || (hasWidth && workspaceWidth < CompactBreakpoint);
        int maxPaneWidth;
        if (hasWidth)
        {
            maxPaneWidth = Math.Max(0, Math.Min(MaxExpandedPaneWidth, (int)Math.Floor(workspaceWidth - 64)));
            if (compact)
                maxPaneWidth = Math.Min(maxPaneWidth, Math.Max(MinExpandedPaneWidth, (int)Math.Floor(workspaceWidth - 280)));
        }
        else
        {
            maxPaneWidth = MaxExpandedPaneWidth;
        }
        var minPaneWidth = Math.Min(MinExpandedPaneWidth, maxPaneWidth);
        var defaultPaneWidth = compact ? DefaultCompactPaneWidth : DefaultExpandedPaneWidth;
        var paneWidth = Math.Clamp(preferredPaneWidth > 0 ? preferredPaneWidth : defaultPaneWidth, minPaneWidth, maxPaneWidth);
        var surfaceWidth = Math.Max(0, paneWidth - SidebarHorizontalMargin);
        return new SidebarLayoutMetrics(compact, paneWidth, surfaceWidth, minPaneWidth, maxPaneWidth, RailSidebarWidth);
    }

    internal static int ResolveDragPaneWidth(double workspaceWidth, bool forceCompact, int startPaneWidth, float deltaX)
    {
        var candidate = Math.Max(1, (int)Math.Round(startPaneWidth + deltaX));
        return ResolveSidebarLayout(workspaceWidth, forceCompact, candidate).PaneWidth;
    }

    internal static bool IsCardLayoutEffective(bool isRailMode, bool useSidebarCardLayout, int paneWidth)
        => !isRailMode && useSidebarCardLayout && paneWidth >= SingleColumnFallbackThreshold;

    internal static string? BuildRootInlineStyle(bool isRailMode, int surfaceWidth)
        => isRailMode
            ? null
            : $"width:{surfaceWidth}px;min-width:{surfaceWidth}px;max-width:{surfaceWidth}px;";

    internal static int LoadPreferredWidth(ISettingsService? settings)
    {
        if (settings == null) return 0;
        var width = WorkspaceSidebarPreferences.GetWidth(settings);
        if (width > 0) return width;
        var legacy = settings.Get(LegacySidebarWidthSettingKey, 0);
        return legacy > 0 ? legacy : 0;
    }

    internal static bool CommitSidebarResize(ISettingsService? settings, int startPaneWidth, int finalPaneWidth, ref int preferredPaneWidth)
    {
        if (finalPaneWidth == startPaneWidth) return false;
        preferredPaneWidth = finalPaneWidth;
        WorkspaceSidebarPreferences.SetWidthDeferred(settings, finalPaneWidth);
        return true;
    }

    internal static void PersistRailModeChange(ISettingsService? settings, bool nextRailMode, bool forceCompact)
    {
        if (!forceCompact)
            WorkspaceSidebarPreferences.SetOpen(settings, !nextRailMode);
    }

    private void BeginSidebarResize(long pointerId, float pointerX, global::AwAUI.UI.Element? target)
    {
        _resizingSidebar = true;
        _resizePointerId = pointerId;
        _resizeStartX = pointerX;
        _resizeStartWidth = ResolveLayout().PaneWidth;
        _dragSidebarWidth = _resizeStartWidth;
        target?.SetPointerCapture(pointerId);
        Invalidate();
    }

    private void UpdateSidebarResize(float pointerX)
    {
        var prevPaneWidth = ResolveLayout().PaneWidth;
        var candidate = Math.Max(1, (int)Math.Round(_resizeStartWidth + (pointerX - _resizeStartX)));
        _dragSidebarWidth = candidate;
        if (ResolveLayout().PaneWidth != prevPaneWidth)
            Invalidate();
    }

    private void EndSidebarResize(global::AwAUI.UI.Element? target = null)
    {
        if (!_resizingSidebar) return;
        var finalWidth = ResolveLayout().PaneWidth;
        _resizingSidebar = false;
        _dragSidebarWidth = null;
        if (_resizePointerId >= 0)
        {
            target?.ReleasePointerCapture(_resizePointerId);
            _resizePointerId = -1L;
        }
        CommitSidebarResize(_settingsService ?? _services.GetService<ISettingsService>(), _resizeStartWidth, finalWidth, ref _preferredSidebarWidth);
        Invalidate();
    }

    private void CancelSidebarDrag(bool invalidate = true, bool cancelFileDrag = true)
    {
        _hoverOpen.Cancel();
        CancelExternalPinSlotClear();
        var hadState = _dropTargetRowKey != null
            || _dropTargetHeaderKey != null
            || _pinDropHint != null
            || _externalPinDropHint != null
            || _groupDropHint != null
            || _sectionDropHint != null
            || _pluginDropHint != null
            || _pressedPin != null
            || _draggingPin
            || _pressedGroupId != null
            || _draggingGroup
            || _pressedSectionKey != null
            || _draggingSection
            || _pressedPluginRoute != null
            || _draggingPlugin;

        var rootEl = _rootRef.Current;
        if (rootEl != null)
        {
            if (_pinPointerId >= 0) rootEl.ReleasePointerCapture(_pinPointerId);
            if (_groupPointerId >= 0) rootEl.ReleasePointerCapture(_groupPointerId);
            if (_sectionPointerId >= 0) rootEl.ReleasePointerCapture(_sectionPointerId);
            if (_pluginPointerId >= 0) rootEl.ReleasePointerCapture(_pluginPointerId);
        }

        _dropTargetRowKey = null;
        _dropTargetHeaderKey = null;
        _pinDropHint = null;
        _externalPinDropHint = null;
        _groupDropHint = null;
        _sectionDropHint = null;
        _pluginDropHint = null;
        _pressedPin = null;
        _draggingPin = false;
        _pinPointerId = -1L;
        _pressedGroupId = null;
        _draggingGroup = false;
        _groupPointerId = -1L;
        _pressedSectionKey = null;
        _draggingSection = false;
        _sectionPointerId = -1L;
        _pressedPluginRoute = null;
        _draggingPlugin = false;
        _pluginPointerId = -1L;
        _suppressClickAfterDrag = false;

        if (cancelFileDrag && FileDragService.IsInternalDragActive)
            FileDragService.CancelActiveDrag();

        if (invalidate && hadState && IsMounted)
            Invalidate();
    }

    private void HandleRootPointerMove(PointerEvent e)
    {
        if ((e.Buttons & PointerButtons.Left) == 0)
        {
            if (_resizingSidebar)
            {
                EndSidebarResize(_rootRef.Current ?? e.CurrentTarget);
                return;
            }
            if (_pressedPin != null || _draggingPin
                || _pressedGroupId != null || _draggingGroup
                || _pressedSectionKey != null || _draggingSection
                || _pressedPluginRoute != null || _draggingPlugin)
            {
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
            }
            return;
        }

        if (_resizingSidebar)
        {
            UpdateSidebarResize(e.Position.X);
            return;
        }

        // 1. Pinned folder reorder / cross-group move (pointer capture — zero OS drag)
        if (_pressedPin is { } srcPin)
        {
            if (!_draggingPin)
            {
                if (Math.Abs(e.Position.X - _pinPressPos.X) < FileDragService.DragStartThresholdPx
                    && Math.Abs(e.Position.Y - _pinPressPos.Y) < FileDragService.DragStartThresholdPx)
                    return;
                _draggingPin = true;
                _suppressClickAfterDrag = true;
                _rootRef.Current?.SetPointerCapture(e.PointerId);
            }
            UpdatePinReorderHint(srcPin, e.Position);
            return;
        }

        // 2. Custom group header reorder
        if (_pressedGroupId is { } srcGroupId)
        {
            if (!_draggingGroup)
            {
                if (Math.Abs(e.Position.X - _groupPressPos.X) < FileDragService.DragStartThresholdPx
                    && Math.Abs(e.Position.Y - _groupPressPos.Y) < FileDragService.DragStartThresholdPx)
                    return;
                _draggingGroup = true;
                _suppressClickAfterDrag = true;
                _rootRef.Current?.SetPointerCapture(e.PointerId);
            }
            UpdateGroupReorderHint(srcGroupId, e.Position);
            return;
        }

        // 3. Built-in sidebar section reorder
        if (_pressedSectionKey is { } srcSec)
        {
            if (!_draggingSection)
            {
                if (Math.Abs(e.Position.X - _sectionPressPos.X) < FileDragService.DragStartThresholdPx
                    && Math.Abs(e.Position.Y - _sectionPressPos.Y) < FileDragService.DragStartThresholdPx)
                    return;
                _draggingSection = true;
                _suppressClickAfterDrag = true;
                _rootRef.Current?.SetPointerCapture(e.PointerId);
            }
            UpdateSectionReorderHint(srcSec, e.Position);
            return;
        }

        // 4. Plugin ("扩展") sidebar item reorder
        if (_pressedPluginRoute is { } srcRoute)
        {
            if (!_draggingPlugin)
            {
                if (Math.Abs(e.Position.X - _pluginPressPos.X) < FileDragService.DragStartThresholdPx
                    && Math.Abs(e.Position.Y - _pluginPressPos.Y) < FileDragService.DragStartThresholdPx)
                    return;
                _draggingPlugin = true;
                _suppressClickAfterDrag = true;
                _rootRef.Current?.SetPointerCapture(e.PointerId);
            }
            UpdatePluginReorderHint(srcRoute, e.Position);
        }
    }

    private void HandleRootPointerUp(PointerEvent e)
    {
        if (_resizingSidebar)
        {
            UpdateSidebarResize(e.Position.X);
            EndSidebarResize(_rootRef.Current ?? e.CurrentTarget);
            return;
        }

        if (_pressedPin is { } srcPin)
        {
            var wasDragging = _draggingPin;
            if (wasDragging && !_pinDropHint.HasValue && _dropTargetHeaderKey == null)
                UpdatePinReorderHint(srcPin, e.Position);
            var hint = _pinDropHint;
            var dropHeader = _dropTargetHeaderKey;
            CancelSidebarDrag(invalidate: wasDragging, cancelFileDrag: false);
            if (!wasDragging) return;
            if (hint.HasValue)
            {
                LaunchFireAndForget(MovePinDefaultAsync(srcPin.Id, srcPin.GroupId, hint.Value.GroupId, hint.Value.AnchorId, hint.Value.AfterAnchor));
            }
            else if (string.Equals(dropHeader, "favorites", StringComparison.Ordinal))
            {
                LaunchFireAndForget(MovePinDefaultAsync(srcPin.Id, srcPin.GroupId, 0, anchorId: null, afterAnchor: true));
            }
            else if (dropHeader != null && dropHeader.StartsWith("group:", StringComparison.Ordinal)
                && int.TryParse(dropHeader["group:".Length..], out var targetGroupId))
            {
                LaunchFireAndForget(MovePinDefaultAsync(srcPin.Id, srcPin.GroupId, targetGroupId, anchorId: null, afterAnchor: true));
            }
            return;
        }

        if (_pressedGroupId is { } srcGroupId)
        {
            var wasDragging = _draggingGroup;
            if (wasDragging && !_groupDropHint.HasValue)
                UpdateGroupReorderHint(srcGroupId, e.Position);
            var hint = _groupDropHint;
            CancelSidebarDrag(invalidate: wasDragging, cancelFileDrag: false);
            if (wasDragging && hint is { AnchorGroupId: { } targetGroupId } && targetGroupId != srcGroupId)
                LaunchFireAndForget(MoveGroupDefaultAsync(srcGroupId, targetGroupId, hint.Value.AfterAnchor));
            return;
        }

        if (_pressedSectionKey is { } srcSec)
        {
            var wasDragging = _draggingSection;
            if (wasDragging && !_sectionDropHint.HasValue)
                UpdateSectionReorderHint(srcSec, e.Position);
            var hint = _sectionDropHint;
            CancelSidebarDrag(invalidate: wasDragging, cancelFileDrag: false);
            if (wasDragging && hint.HasValue && !string.Equals(srcSec, hint.Value.AnchorSectionKey, StringComparison.Ordinal))
            {
                _fileList.MoveSidebarSection(srcSec, hint.Value.AnchorSectionKey, hint.Value.AfterAnchor);
                Invalidate();
            }
            return;
        }

        if (_pressedPluginRoute is { } srcRoute)
        {
            var wasDragging = _draggingPlugin;
            if (wasDragging && !_pluginDropHint.HasValue)
                UpdatePluginReorderHint(srcRoute, e.Position);
            var hint = _pluginDropHint;
            CancelSidebarDrag(invalidate: wasDragging, cancelFileDrag: false);
            if (wasDragging && hint.HasValue && !string.Equals(srcRoute, hint.Value.AnchorRoute, StringComparison.Ordinal))
            {
                _fileList.MovePluginSidebarItem(srcRoute, hint.Value.AnchorRoute, hint.Value.AfterAnchor);
                Invalidate();
            }
        }
    }

    private void UpdatePinReorderHint(PinnedFolder srcPin, global::AwAUI.Point pos)
    {
        PinDropHint? nextHint = null;
        string? nextHeader = null;

        for (var i = 0; i < _pinRowRefs.Count; i++)
        {
            var (pin, r) = _pinRowRefs[i];
            if (r.Current is not { } el) continue;
            var rect = el.GetBoundingClientRect();
            if (!rect.Contains(pos)) continue;
            if (pin.Id == srcPin.Id) break;
            if (pin.GroupId != srcPin.GroupId && _fileList.AllPinnedFolders.Any(p => p.GroupId == pin.GroupId && string.Equals(p.FolderPath, srcPin.FolderPath, StringComparison.Ordinal)))
                break;
            var ratio = rect.Height > 0 ? (pos.Y - rect.Y) / rect.Height : 0.5f;
            nextHint = new PinDropHint(pin.GroupId, pin.Id, ratio >= 0.5f);
            break;
        }

        if (!nextHint.HasValue)
        {
            if (_sectionHeaderRefs.TryGetValue("favorites", out var favRef) && favRef.Current is { } favEl && favEl.GetBoundingClientRect().Contains(pos))
                nextHeader = "favorites";
            else
            {
                foreach (var (gid, gRef) in _groupHeaderRefs)
                {
                    if (gRef.Current is { } gEl && gEl.GetBoundingClientRect().Contains(pos))
                    {
                        nextHeader = $"group:{gid}";
                        break;
                    }
                }
            }
        }

        if (_pinDropHint != nextHint || _dropTargetHeaderKey != nextHeader)
        {
            _pinDropHint = nextHint;
            _dropTargetHeaderKey = nextHeader;
            Invalidate();
        }
    }

    private void UpdateGroupReorderHint(int srcGroupId, global::AwAUI.Point pos)
    {
        GroupDropHint? nextHint = null;
        foreach (var (gid, gRef) in _groupHeaderRefs)
        {
            if (gid == srcGroupId || gRef.Current is not { } el) continue;
            var rect = el.GetBoundingClientRect();
            if (!rect.Contains(pos)) continue;
            var ratio = rect.Height > 0 ? (pos.Y - rect.Y) / rect.Height : 0.5f;
            nextHint = new GroupDropHint($"group:{gid}", gid, ratio >= 0.5f);
            break;
        }
        if (_groupDropHint != nextHint)
        {
            _groupDropHint = nextHint;
            Invalidate();
        }
    }

    private void UpdateSectionReorderHint(string srcSectionKey, global::AwAUI.Point pos)
    {
        SectionDropHint? nextHint = null;
        foreach (var (key, sRef) in _sectionContainerRefs)
        {
            if (string.Equals(key, srcSectionKey, StringComparison.Ordinal) || sRef.Current is not { } el) continue;
            var rect = el.GetBoundingClientRect();
            if (!rect.Contains(pos)) continue;
            var ratio = rect.Height > 0 ? (pos.Y - rect.Y) / rect.Height : 0.5f;
            nextHint = new SectionDropHint(key, ratio >= 0.5f);
            break;
        }
        if (_sectionDropHint != nextHint)
        {
            _sectionDropHint = nextHint;
            Invalidate();
        }
    }

    private void UpdatePluginReorderHint(string srcRoute, global::AwAUI.Point pos)
    {
        PluginDropHint? nextHint = null;
        for (var i = 0; i < _pluginRowRefs.Count; i++)
        {
            var (route, r) = _pluginRowRefs[i];
            if (string.Equals(route, srcRoute, StringComparison.Ordinal) || r.Current is not { } el) continue;
            var rect = el.GetBoundingClientRect();
            if (!rect.Contains(pos)) continue;
            var ratio = rect.Height > 0 ? (pos.Y - rect.Y) / rect.Height : 0.5f;
            nextHint = new PluginDropHint(route, ratio >= 0.5f);
            break;
        }
        if (_pluginDropHint != nextHint)
        {
            _pluginDropHint = nextHint;
            Invalidate();
        }
    }

    private void HandleCreateCustomGroup()
    {
        if (OnCreateCustomGroup != null)
        {
            OnCreateCustomGroup();
            return;
        }
        LaunchFireAndForget(CreateCustomGroupDefaultAsync());
    }

    private void HandleRenameCustomGroup(int groupId, string currentName)
    {
        if (OnRenameCustomGroup != null)
        {
            OnRenameCustomGroup(groupId, currentName);
            return;
        }
        LaunchFireAndForget(RenameCustomGroupDefaultAsync(groupId, currentName));
    }

    private void HandleDeleteCustomGroup(int groupId, string groupName)
    {
        if (OnDeleteCustomGroup != null)
        {
            OnDeleteCustomGroup(groupId, groupName);
            return;
        }
        LaunchFireAndForget(DeleteCustomGroupDefaultAsync(groupId, groupName));
    }

    private async Task CreateCustomGroupDefaultAsync()
    {
        var pinService = _pinnedFolders ?? _services.GetService<IPinnedFolderService>();
        if (pinService == null) return;
        var name = await PromptGroupNameAsync("新建自定义分组", "输入分组名称", string.Empty);
        var trimmed = name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return;
        try
        {
            await pinService.CreateGroupAsync(trimmed).ConfigureAwait(false);
            Dispatcher.UIThread.Post(ScheduleInvalidate);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"创建分组失败：{ex.Message}", "error");
        }
    }

    private async Task RenameCustomGroupDefaultAsync(int groupId, string currentName)
    {
        var pinService = _pinnedFolders ?? _services.GetService<IPinnedFolderService>();
        if (pinService == null) return;
        var name = await PromptGroupNameAsync("重命名分组", "输入新分组名称", currentName);
        var trimmed = name?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || string.Equals(trimmed, currentName, StringComparison.Ordinal))
            return;
        try
        {
            await pinService.RenameGroupAsync(groupId, trimmed).ConfigureAwait(false);
            Dispatcher.UIThread.Post(ScheduleInvalidate);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"重命名失败：{ex.Message}", "error");
        }
    }

    private async Task DeleteCustomGroupDefaultAsync(int groupId, string groupName)
    {
        var pinService = _pinnedFolders ?? _services.GetService<IPinnedFolderService>();
        if (pinService == null) return;
        var ok = await AwCoreDialogs.ConfirmAsync(
            "删除分组",
            $"确定删除分组“{groupName}”？组内文件夹不会被删除，仅移除分组。",
            "删除",
            isDanger: true);
        if (!ok) return;
        try
        {
            await pinService.DeleteGroupAsync(groupId).ConfigureAwait(false);
            Dispatcher.UIThread.Post(ScheduleInvalidate);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"删除分组失败：{ex.Message}", "error");
        }
    }

    private static Task<string?> PromptGroupNameAsync(string title, string placeholder, string initialValue)
        => AwModalHost.ShowAsync<string>(
            title,
            finish => new PromptGroupNameModalContent(placeholder, initialValue, finish),
            width: 360);

    private sealed class PromptGroupNameModalContent : global::AwAUI.UI.Component
    {
        private readonly string _placeholder;
        private readonly Action<string?> _finish;
        private string _draft;
        private bool _suppressNextEnter;

        public PromptGroupNameModalContent(string placeholder, string initialValue, Action<string?> finish)
        {
            _placeholder = placeholder;
            _draft = initialValue ?? string.Empty;
            _finish = finish;
        }

        protected override void OnMount()
        {
            base.OnMount();
            Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted) return;
                foreach (var rootEl in GetRootElements())
                {
                    if (FindInputElement(rootEl) is { } inputEl)
                    {
                        inputEl.Focus();
                        if (!string.IsNullOrEmpty(_draft))
                            inputEl.SelectAll();
                        break;
                    }
                }
            }, DispatcherPriority.Loaded);
        }

        private static global::AwAUI.UI.InputElement? FindInputElement(global::AwAUI.UI.Element el)
        {
            if (el is global::AwAUI.UI.InputElement ie) return ie;
            foreach (var child in el.Children)
            {
                if (FindInputElement(child) is { } found) return found;
            }
            return null;
        }

        protected override Node Build()
        {
            var root = new Div
            {
                TabIndex = 0,
                Style = "display:flex;flex-direction:column;padding:16px;gap:10px;",
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.StopPropagation();
                        _finish(null);
                    }
                }
            };
            var group = new Div { Class = "settings-group" };
            var row = new Div { Class = "settings-row", Style = "min-height:38px;padding:5px 14px;" };
            row.Children.Add(new global::AwAUI.UI.Input
            {
                Placeholder = _placeholder,
                Value = _draft,
                Style = "flex:1;height:28px;padding:0 4px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:13px;caret-color:var(--input-caret);",
                OnInput = e => _draft = e.Value ?? string.Empty,
                OnSubmit = e =>
                {
                    if (_suppressNextEnter)
                    {
                        _suppressNextEnter = false;
                        return;
                    }
                    _finish(e.Value ?? _draft);
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.StopPropagation();
                        _finish(null);
                    }
                    else if (ke.Key == "Enter")
                    {
                        ke.StopPropagation();
                        _suppressNextEnter = true;
                        _finish(_draft);
                        Dispatcher.UIThread.Post(() => _suppressNextEnter = false);
                    }
                    else if (FileDragService.IsSpaceKey(ke))
                    {
                        ke.StopPropagation();
                    }
                }
            });
            group.Children.Add(row);
            root.Children.Add(group);

            var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;gap:8px;padding-top:4px;" };
            footer.Children.Add(GlobalControls.Button("取消", () => _finish(null), "secondary", compact: true));
            footer.Children.Add(GlobalControls.Button("保存", () => _finish(_draft), "primary", compact: true));
            root.Children.Add(footer);
            return root;
        }
    }

    private Div BuildSidebarToggleButton(bool dark, bool expand)
    {
        void ToggleRailMode()
        {
            var next = !_isRailMode;
            _isRailMode = next;
            PersistRailModeChange(_settingsService ?? _services.GetService<ISettingsService>(), next, EffectiveForceCompact);
            _onRailModeChanged?.Invoke(next);
            if (IsMounted) Invalidate();
        }

        var toggleTitle = expand ? Loc("ui.542", "展开侧栏") : Loc("ui.runtime.163", "收起侧栏");
        var btn = new Div
        {
            Class = "fsb-toggle-btn",
            TabIndex = 0,
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                ToggleRailMode();
            },
            OnKeyDown = ke => TryHandleActivationKey(ke, ToggleRailMode)
        };
        btn.Attributes["title"] = toggleTitle;
        btn.Attributes["role"] = "button";
        btn.Attributes["aria-label"] = toggleTitle;
        var icon = expand ? AppIcons.PanelLeftExpand : AppIcons.PanelLeftContract;
        btn.Children.Add(FluentIcon.CreatePathIcon(icon, 14, dark ? "#A4AAB5" : "#59606B"));
        return btn;
    }

    private Div BuildSectionHeader(
        string key,
        string title,
        bool collapsed,
        int collapsedCount,
        bool isFirst,
        bool dark,
        Node? hoverAction = null,
        Node? trailingControl = null,
        Action? onToggleOverride = null,
        Node? titleOverride = null)
    {
        var isHeaderDropTarget = string.Equals(_dropTargetHeaderKey, key, StringComparison.Ordinal);
        var groupLine = _groupDropHint is { } gh && string.Equals(gh.HeaderKey, key, StringComparison.Ordinal) ? gh : (GroupDropHint?)null;
        var headerExternalSlot = _externalPinDropHint is { } eh && string.Equals(eh.HostKey, key, StringComparison.Ordinal) ? eh : (ExternalPinDropHint?)null;
        var headerStyle = "position:relative;overflow:visible;" + (isHeaderDropTarget ? "background:var(--interaction-selected);box-shadow:inset 0 0 0 1.5px var(--accent);" : "");
        var isEditingTitle = titleOverride != null;

        void ActivateToggle()
        {
            if (isEditingTitle) return;
            if (onToggleOverride != null) onToggleOverride();
            else ToggleSection(key);
        }

        var header = new Div
        {
            Class = isFirst ? "fsb-section-header first" : "fsb-section-header",
            TabIndex = isEditingTitle ? -1 : 0,
            Style = headerStyle,
            OnClick = _ =>
            {
                if (_suppressClickAfterDrag)
                {
                    _suppressClickAfterDrag = false;
                    return;
                }
                ActivateToggle();
            },
            OnKeyDown = ke =>
            {
                if (isEditingTitle) return;
                TryHandleActivationKey(ke, ActivateToggle);
            }
        };
        var hRef = new Ref<Element>();
        header.Ref = hRef;
        _sectionHeaderRefs[key] = hRef;
        if (!key.StartsWith("group:", StringComparison.Ordinal))
        {
            header.OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left) return;
                _pressedSectionKey = key;
                _sectionPressPos = e.Position;
                _draggingSection = false;
                _sectionPointerId = e.PointerId;
                _suppressClickAfterDrag = false;
            };
        }
        header.Attributes["title"] = title;
        header.Attributes["role"] = "button";
        header.Attributes["aria-label"] = title;
        header.Attributes["aria-expanded"] = collapsed ? "false" : "true";

        if (groupLine.HasValue)
        {
            var edgeStyle = groupLine.Value.AfterAnchor ? "bottom:-1px;" : "top:-1px;";
            header.Children.Add(new Div
            {
                Class = "pin-drop-line",
                Style = $"position:absolute;left:8px;right:8px;{edgeStyle}height:2px;background:var(--accent);border-radius:1px;pointer-events:none;z-index:15;"
            });
        }

        if (titleOverride != null)
            header.Children.Add(titleOverride);
        else
            header.Children.Add(new Span(title) { Class = "fsb-section-title" });

        if (hoverAction != null)
            header.Children.Add(hoverAction);

        if (collapsed && collapsedCount > 0)
            header.Children.Add(new Span(collapsedCount.ToString()) { Class = "fsb-count-pill" });

        var chevronWrap = new Div { Class = "fsb-header-chevron" };
        chevronWrap.Children.Add(CreateChevron(!collapsed, FluentIcon.TreeChevronSize, FluentIcon.ResolveTreeChevronHex(dark)));
        header.Children.Add(chevronWrap);

        if (trailingControl != null)
            header.Children.Add(trailingControl);

        if (headerExternalSlot.HasValue)
            header.Children.Add(BuildExternalPinSlotOverlay(headerExternalSlot.Value.Label, dark, "bottom:-15px;"));

        return header;
    }

    private Div? BuildTreeChevron(bool canExpand, bool isExpanded, bool dark, Action onToggle)
    {
        if (!canExpand)
            return null;

        var chevron = new Div
        {
            Class = "fsb-tree-chevron",
            TabIndex = 0,
            OnPointerDown = e => e.StopPropagation(),
            OnClick = e =>
            {
                e.StopPropagation();
                onToggle();
            },
            OnKeyDown = ke => TryHandleActivationKey(ke, onToggle)
        };
        chevron.Attributes["role"] = "button";
        chevron.Attributes["aria-expanded"] = isExpanded ? "true" : "false";
        chevron.Children.Add(CreateChevron(isExpanded, FluentIcon.TreeChevronSize, FluentIcon.ResolveTreeChevronHex(dark)));
        return chevron;
    }

    private Div BuildSystemFolderItem(
        string? localizedName,
        string fallback,
        string iconPath,
        string iconColor,
        string folderPath,
        string current,
        bool rail,
        bool isGridCardItem = false)
    {
        var label = string.IsNullOrWhiteSpace(localizedName) ? fallback : localizedName;
        return BuildItem(
            label: label,
            iconPath: iconPath,
            iconColor: iconColor,
            active: IsPathActive(current, folderPath),
            rail: rail,
            isGridCardItem: isGridCardItem,
            tooltip: label,
            dropRowKey: $"sys:{folderPath}",
            dropTargetPath: folderPath,
            contextMenuKind: "folder",
            contextMenuTarget: folderPath,
            onClick: () => NavigatePath(folderPath));
    }

    private Div BuildItem(
        string label,
        string iconPath,
        string iconColor,
        bool active,
        bool rail,
        bool isTreeChild = false,
        bool isGridCardItem = false,
        int? paddingLeftPx = null,
        string? tooltip = null,
        string? badge = null,
        string? badgeTooltip = null,
        string? dropRowKey = null,
        string? dropTargetPath = null,
        PinnedFolder? pinAnchor = null,
        Node? leadingControl = null,
        bool leadingSpacerForTree = false,
        Node? trailingControl = null,
        string? contextMenuKind = null,
        string? contextMenuTarget = null,
        Action? onClick = null)
    {
        var cls = "fsb-item"
            + (active ? " active" : "")
            + (isTreeChild ? " tree-child" : "")
            + (isGridCardItem ? " fsb-grid-item" : "");
        var isDropHighlighted = !string.IsNullOrEmpty(dropRowKey) && string.Equals(_dropTargetRowKey, dropRowKey, StringComparison.Ordinal);
        PinDropHint? activePinLine = pinAnchor != null
            && _pinDropHint is { } ph
            && ph.GroupId == pinAnchor.GroupId
            && ph.AnchorId == pinAnchor.Id
                ? ph
                : null;
        ExternalPinDropHint? activeExternalPinSlot = pinAnchor != null
            && _externalPinDropHint is { } eph
            && eph.GroupId == pinAnchor.GroupId
            && eph.AnchorId == pinAnchor.Id
            && string.Equals(eph.HostKey, $"pin:{pinAnchor.GroupId}:{pinAnchor.Id}", StringComparison.Ordinal)
                ? eph
                : null;

        var styleParts = new StringBuilder();
        if (pinAnchor != null)
            styleParts.Append("overflow:visible;");
        if (paddingLeftPx.HasValue)
            styleParts.Append($"padding-left:{paddingLeftPx.Value}px;");
        if (isDropHighlighted)
            styleParts.Append("background:var(--interaction-selected);box-shadow:inset 0 0 0 1.5px var(--accent);");

        var row = new Div
        {
            Class = cls,
            TabIndex = onClick != null ? 0 : null,
            Style = styleParts.Length > 0 ? styleParts.ToString() : null,
            OnClick = _ =>
            {
                if (_suppressClickAfterDrag)
                {
                    _suppressClickAfterDrag = false;
                    return;
                }
                onClick?.Invoke();
            },
            OnKeyDown = onClick != null
                ? ke => TryHandleActivationKey(ke, onClick)
                : null
        };

        var enablePinDrag = pinAnchor != null && !rail;
        if (enablePinDrag && pinAnchor != null)
        {
            var pinRef = new Ref<Element>();
            row.Ref = pinRef;
            _pinRowRefs.Add((pinAnchor, pinRef));
        }
        row.OnPointerDown = e =>
        {
            if (e.Button == PointerButtons.Right && !string.IsNullOrEmpty(contextMenuKind) && !string.IsNullOrEmpty(contextMenuTarget))
            {
                e.StopPropagation();
                OnItemContextMenu?.Invoke(contextMenuKind, contextMenuTarget, e.Position);
                return;
            }
            if (e.Button == PointerButtons.Left)
            {
                _suppressClickAfterDrag = false;
                if (enablePinDrag)
                {
                    _pressedPin = pinAnchor;
                    _pinPressPos = e.Position;
                    _draggingPin = false;
                    _pinPointerId = e.PointerId;
                }
            }
        };

        if (!string.IsNullOrEmpty(dropRowKey) && !string.IsNullOrEmpty(dropTargetPath))
        {
            var capturedDropKey = dropRowKey;
            var capturedTargetPath = dropTargetPath;
            var capturedPin = pinAnchor;

            void HandleRowDragOver(global::AwAUI.UI.DragEvent e)
            {
                // Ignore custom group header drags over folder rows
                if (TryExtractGroupId(e.Data, out _))
                {
                    e.Effect = DragDropEffects.None;
                    return;
                }

                var isInternalPinDrag = TryExtractPinDrag(e.Data, out var srcPinId, out var srcGroupId);
                var paths = FileDragService.ExtractPaths(e.Data);
                var rect = e.CurrentTarget?.GetBoundingClientRect();
                var ratio = rect is { Height: > 0 } r
                    ? Math.Clamp((e.Position.Y - r.Y) / r.Height, 0f, 1f)
                    : 0.5f;

                if (capturedPin != null && (isInternalPinDrag || (AreAllDirectories(paths) && (ratio < 0.25f || ratio > 0.75f))))
                {
                    if (isInternalPinDrag && srcPinId == capturedPin.Id && srcGroupId == capturedPin.GroupId)
                    {
                        e.Effect = DragDropEffects.None;
                        ClearDropIndicatorForRow(capturedDropKey, capturedPin);
                        return;
                    }
                    var afterAnchor = isInternalPinDrag ? ratio >= 0.5f : ratio > 0.75f;
                    var pinEffect = isInternalPinDrag
                        ? DragDropEffects.Move
                        : ((e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link : DragDropEffects.Copy);
                    e.Effect = pinEffect;
                    e.StopPropagation();
                    e.PreventDefault();
                    _hoverOpen.Cancel();

                    if (isInternalPinDrag)
                    {
                        var nextHint = new PinDropHint(capturedPin.GroupId, capturedPin.Id, afterAnchor);
                        if (_pinDropHint != nextHint || _externalPinDropHint != null || _dropTargetRowKey != null || _groupDropHint != null || _dropTargetHeaderKey != null)
                        {
                            CancelExternalPinSlotClear();
                            _pinDropHint = nextHint;
                            _externalPinDropHint = null;
                            _dropTargetRowKey = null;
                            _groupDropHint = null;
                            _dropTargetHeaderKey = null;
                            Invalidate();
                        }
                    }
                    else
                    {
                        ShowExternalPinDropHint(new ExternalPinDropHint(
                            capturedPin.GroupId,
                            capturedPin.Id,
                            afterAnchor,
                            FormatPinSlotLabel(paths),
                            $"pin:{capturedPin.GroupId}:{capturedPin.Id}"));
                    }
                    return;
                }

                var crossVolume = paths.Any(p => !FileDropPolicy.AreSameVolume(p, capturedTargetPath));
                var effect = FileDropPolicy.GetEffect(paths, capturedTargetPath, e.AllowedEffects, e.Modifiers, forceCopyCrossVolume: crossVolume);
                e.Effect = effect;
                if (effect != DragDropEffects.None)
                {
                    e.StopPropagation();
                    e.PreventDefault();
                    CancelExternalPinSlotClear();
                    var changed = !string.Equals(_dropTargetRowKey, capturedDropKey, StringComparison.Ordinal)
                        || _pinDropHint != null
                        || _externalPinDropHint != null
                        || _groupDropHint != null
                        || _dropTargetHeaderKey != null;
                    _dropTargetRowKey = capturedDropKey;
                    _pinDropHint = null;
                    _externalPinDropHint = null;
                    _groupDropHint = null;
                    _dropTargetHeaderKey = null;
                    _hoverOpen.Schedule($"dir:{capturedTargetPath}", () => NavigatePath(capturedTargetPath));
                    if (changed) Invalidate();
                }
                else
                {
                    ClearDropIndicatorForRow(capturedDropKey, capturedPin);
                }
            }

            row.OnDragEnter = HandleRowDragOver;
            row.OnDragOver = HandleRowDragOver;
            row.OnDragLeave = _ =>
            {
                if (ClearDropIndicatorForRow(capturedDropKey, capturedPin))
                    _hoverOpen.Cancel();
                if (capturedPin != null && _externalPinDropHint is { } eph
                    && string.Equals(eph.HostKey, $"pin:{capturedPin.GroupId}:{capturedPin.Id}", StringComparison.Ordinal))
                {
                    ScheduleExternalPinSlotClear();
                }
            };
            row.OnDrop = e =>
            {
                _hoverOpen.Cancel();
                if (TryExtractGroupId(e.Data, out _))
                    return;

                var isInternalPinDrag = TryExtractPinDrag(e.Data, out var srcPinId, out var srcGroupId);
                var paths = FileDragService.ExtractPaths(e.Data);
                var rect = e.CurrentTarget?.GetBoundingClientRect();
                var ratio = rect is { Height: > 0 } r
                    ? Math.Clamp((e.Position.Y - r.Y) / r.Height, 0f, 1f)
                    : 0.5f;

                if (capturedPin != null && (isInternalPinDrag || (AreAllDirectories(paths) && (ratio < 0.25f || ratio > 0.75f))))
                {
                    e.StopPropagation();
                    e.PreventDefault();
                    var afterAnchor = isInternalPinDrag ? ratio >= 0.5f : ratio > 0.75f;
                    CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
                    if (isInternalPinDrag)
                    {
                        if (srcPinId != capturedPin.Id || srcGroupId != capturedPin.GroupId)
                            LaunchFireAndForget(MovePinDefaultAsync(srcPinId, srcGroupId, capturedPin.GroupId, capturedPin.Id, afterAnchor));
                    }
                    else
                    {
                        LaunchFireAndForget(PinDirectoriesAtDefaultAsync(paths, capturedPin.GroupId, capturedPin.Id, afterAnchor));
                    }
                    return;
                }

                var crossVolume = paths.Any(p => !FileDropPolicy.AreSameVolume(p, capturedTargetPath));
                var effect = FileDropPolicy.GetEffect(paths, capturedTargetPath, e.AllowedEffects, e.Modifiers, forceCopyCrossVolume: crossVolume);
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
                if (effect != DragDropEffects.None)
                {
                    e.StopPropagation();
                    e.PreventDefault();
                    FileDragService.DispatchFileDrop(paths, capturedTargetPath, forceCopy: effect == DragDropEffects.Copy);
                }
            };
        }

        row.Attributes["title"] = tooltip ?? label;
        row.Attributes["role"] = "button";
        row.Attributes["aria-label"] = label;
        if (active)
            row.Attributes["aria-current"] = "page";

        if (activePinLine.HasValue)
        {
            var edgeStyle = activePinLine.Value.AfterAnchor ? "bottom:-1px;" : "top:-1px;";
            row.Children.Add(new Div
            {
                Class = "pin-drop-line",
                Style = $"position:absolute;left:8px;right:8px;{edgeStyle}height:2px;background:var(--accent);border-radius:1px;pointer-events:none;z-index:15;"
            });
        }
        else if (activeExternalPinSlot.HasValue)
        {
            var edgeStyle = activeExternalPinSlot.Value.AfterAnchor ? "bottom:-15px;" : "top:-15px;";
            row.Children.Add(BuildExternalPinSlotOverlay(activeExternalPinSlot.Value.Label, ThemeStylesheet.IsDark, edgeStyle));
        }

        if (!rail)
        {
            if (leadingControl != null)
                row.Children.Add(leadingControl);
            else if (leadingSpacerForTree)
                row.Children.Add(new Div { Class = "fsb-tree-chevron-spacer" });
        }

        row.Children.Add(FluentIcon.CreatePathIcon(iconPath, 16, iconColor));

        if (!rail)
        {
            row.Children.Add(new Span(label) { Class = "fsb-item-label" });
            if (!string.IsNullOrEmpty(badge))
            {
                var badgeEl = new Span(badge) { Class = "fsb-badge" };
                if (!string.IsNullOrEmpty(badgeTooltip))
                    badgeEl.Attributes["title"] = badgeTooltip;
                row.Children.Add(badgeEl);
            }
            if (trailingControl != null)
                row.Children.Add(trailingControl);
        }
        else if (!string.IsNullOrEmpty(badge))
        {
            var dot = new Div { Class = "fsb-badge-dot" };
            if (!string.IsNullOrEmpty(badgeTooltip))
                dot.Attributes["title"] = badgeTooltip;
            row.Children.Add(dot);
        }

        return row;
    }

    private static Image CreateChevron(bool expanded, float size, string color)
    {
        var key = $"{size}|{(expanded ? 1 : 0)}|{color}";
        var source = ChevronIconCache.GetOrAdd(key, _ =>
        {
            var path = expanded ? AppIcons.ChevronDown : AppIcons.ChevronRight;
            var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{size}\" height=\"{size}\" viewBox=\"0 0 24 24\"><path d=\"{path}\" fill=\"{color}\" fill-rule=\"evenodd\"/></svg>";
            return ImageSource.FromSvg(SvgDocument.Parse(svg));
        });
        return new Image
        {
            Source = source,
            Width = size,
            Height = size,
            Style = $"width:{size}px;height:{size}px;flex-shrink:0;"
        };
    }

    private bool IsCollapsed(string key)
        => _sectionCollapsed.TryGetValue(key, out var c) && c;

    private void ToggleSection(string key)
    {
        var next = !IsCollapsed(key);
        _sectionCollapsed[key] = next;
        switch (key)
        {
            case "favorites":
                _fileList.IsFavoritesSectionCollapsed = next;
                break;
            case "recent_files":
                _fileList.IsRecentFilesSectionCollapsed = next;
                break;
            case "locations":
                _fileList.IsLocationsSectionCollapsed = next;
                break;
            case "mounts":
                _fileList.IsMountsSectionCollapsed = next;
                break;
            case "plugins":
                _fileList.IsPluginsSectionCollapsed = next;
                break;
            case "ai":
                _fileList.IsAiSectionCollapsed = next;
                break;
        }
        if (IsMounted) Invalidate();
    }

    private SidebarDiskTreeItem EnsureFallbackSystemDisk(string rootPath, string? volumeName)
    {
        if (_fallbackSystemDisk != null && PlatformPath.PathsEqual(_fallbackSystemDisk.Path, rootPath))
            return _fallbackSystemDisk;
        _fallbackSystemDisk = new SidebarDiskTreeItem
        {
            Path = rootPath,
            DisplayName = string.IsNullOrWhiteSpace(volumeName) ? "Macintosh HD" : volumeName,
            IsSystemDisk = true,
            CanExpand = true
        };
        return _fallbackSystemDisk;
    }

    private List<MountEntry> GetConnectedMounts(FileListViewModel fl)
    {
        var result = new List<MountEntry>();
        var seenPaths = new HashSet<string>(PlatformPath.Comparer);

        var rootDir = PlatformPath.Normalize(OperatingSystem.IsWindows()
            ? (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")
            : "/");

        var rawExternal = _volumeMonitor?.ExternalVolumes ?? (IReadOnlyList<VolumeInfo>)fl.ExternalVolumes;

        // 1. Connected network locations from INetworkLocationService (matches FinderSidebarView.axaml.cs)
        var netRows = (_networkLocations?.GetLocations(includeDiscovered: false)
            ?? NetworkLocationService.Build([], rawExternal, [], null))
            .Where(r => r.IsConnected)
            .ToArray();

        foreach (var row in netRows)
        {
            var path = row.Volume != null
                ? (row.Server != null ? NetworkMountAddress.LocationWithin(row.Server, row.Volume.Path) : row.Volume.Path)
                : "";
            if (!string.IsNullOrWhiteSpace(path))
            {
                var norm = PlatformPath.Normalize(path);
                if (PlatformPath.PathsEqual(norm, rootDir)) continue;
                seenPaths.Add(norm);
            }
            result.Add(new MountEntry(
                Identity: $"net:{row.Identity}",
                DisplayName: row.DisplayName,
                Path: path,
                Tooltip: string.IsNullOrWhiteSpace(row.Address) || row.Address == "—" ? row.Name : row.Address,
                IconPath: AppIcons.Network,
                NetworkRow: row,
                Volume: row.Volume));
        }

        // 2. Non-network external/DMG volumes (exclude system root '/')
        foreach (var vol in rawExternal)
        {
            if (vol.IsNetwork) continue;
            var norm = PlatformPath.Normalize(vol.Path);
            if (string.IsNullOrWhiteSpace(norm) || PlatformPath.PathsEqual(norm, rootDir)) continue;
            if (!seenPaths.Add(norm)) continue;
            result.Add(new MountEntry(
                Identity: $"vol:{norm}",
                DisplayName: string.IsNullOrWhiteSpace(vol.DisplayName) ? Path.GetFileName(norm.TrimEnd('/')) : vol.DisplayName,
                Path: vol.Path,
                Tooltip: vol.Path,
                IconPath: AppIcons.ExternalDrive,
                NetworkRow: null,
                Volume: vol));
        }

        return result;
    }

    private (List<PluginSidebarItemModel> BeforeGit, List<PluginSidebarItemModel> AfterGit) SplitPluginItems(FileListViewModel fl)
    {
        var before = new List<PluginSidebarItemModel>();
        var after = new List<PluginSidebarItemModel>();
        var items = fl.PluginSidebarItems;
        if (items.Count == 0)
            return (before, after);

        var order = fl.PluginSidebarItemOrder;
        if (order == null || order.Count == 0)
        {
            after.AddRange(items);
            return (before, after);
        }

        var gitIndex = -1;
        for (var i = 0; i < order.Count; i++)
        {
            if (string.Equals(order[i], VirtualPath.Git, StringComparison.Ordinal))
            {
                gitIndex = i;
                break;
            }
        }

        if (gitIndex <= 0)
        {
            after.AddRange(items);
            return (before, after);
        }

        var beforeRoutes = new HashSet<string>(order.Take(gitIndex), StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (beforeRoutes.Contains(item.VirtualRoute))
                before.Add(item);
            else
                after.Add(item);
        }

        return (before, after);
    }

    private string NormalizedCurrentPath(FileListViewModel fl)
    {
        if (string.IsNullOrWhiteSpace(fl.CurrentPath)) return "";
        if (fl.CurrentPath.StartsWith("virtual:", StringComparison.OrdinalIgnoreCase) ||
            fl.CurrentPath.StartsWith("__", StringComparison.Ordinal))
            return fl.CurrentPath;
        return PlatformPath.Normalize(fl.CurrentPath);
    }

    private bool IsPathActive(string normalizedCurrent, string candidatePath)
    {
        if (!string.Equals(_activePage, "Files", StringComparison.Ordinal))
            return false;
        if (string.IsNullOrWhiteSpace(normalizedCurrent) || string.IsNullOrWhiteSpace(candidatePath))
            return false;
        return PlatformPath.PathsEqual(normalizedCurrent, PlatformPath.Normalize(candidatePath));
    }

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    private void NavigatePath(string path)
    {
        if (VirtualPath.TryParsePluginPath(path, out var pluginId, out var surfaceId))
        {
            _onOpenPluginSurface(pluginId, surfaceId);
            return;
        }
        _onNavigatePath(path);
    }

    private void OpenAi(AiViewMode mode)
    {
        if (OnOpenAiSection != null)
        {
            OnOpenAiSection(mode);
            return;
        }
        _onOpenPage($"ai:{AiSearchView.FromAiViewMode(mode)}");
    }

    private void OpenRecentFile(string path)
        => LaunchFireAndForget(_fileList.OpenRecentFileAsync(path));

    private void UnpinFolder(PinnedFolder pin)
        => LaunchFireAndForget(_fileList.UnpinFolderAsync(pin.FolderPath, pin.GroupId));

    private void OpenMount(MountEntry entry)
    {
        if (entry.Volume != null)
        {
            NavigatePath(!string.IsNullOrWhiteSpace(entry.Path) ? entry.Path : entry.Volume.Path);
            return;
        }
        if (entry.NetworkRow?.Server is { } server)
            LaunchFireAndForget(_fileList.ConnectToServerAsync(server));
    }

    private void EjectMount(MountEntry entry)
    {
        if (entry.NetworkRow?.Server is { } server)
            LaunchFireAndForget(DisconnectAndRefreshAsync(server));
        else if (entry.Volume is { } vol)
            LaunchFireAndForget(EjectAndRefreshAsync(vol));
    }

    private async Task DisconnectAndRefreshAsync(RemoteServerInfo server)
    {
        try { await _fileList.DisconnectServerAsync(server); }
        finally { Dispatcher.UIThread.Post(ScheduleInvalidate); }
    }

    private async Task EjectAndRefreshAsync(VolumeInfo vol)
    {
        try
        {
            if (_volumeMonitor != null)
                await _volumeMonitor.EjectVolumeAsync(vol.Path);
            else
                await _fileList.EjectVolumeAsync(vol);
        }
        finally { Dispatcher.UIThread.Post(ScheduleInvalidate); }
    }

    private void TogglePinnedFolder(PinnedFolder pin)
        => LaunchFireAndForget(TogglePinnedFolderAsync(pin));

    private async Task TogglePinnedFolderAsync(PinnedFolder pin)
    {
        await pin.ToggleExpandAsync(_fileList.HideDotFolders);
        Dispatcher.UIThread.Post(ScheduleInvalidate);
    }

    private void ToggleDiskTree(SidebarDiskTreeItem disk)
        => LaunchFireAndForget(ToggleDiskTreeAsync(disk));

    private async Task ToggleDiskTreeAsync(SidebarDiskTreeItem disk)
    {
        await disk.ToggleExpandAsync(_fileList.HideDotFolders);
        Dispatcher.UIThread.Post(ScheduleInvalidate);
    }

    private void ToggleTreeNode(SidebarFolderTreeNode node)
        => LaunchFireAndForget(ToggleTreeNodeAsync(node));

    private async Task ToggleTreeNodeAsync(SidebarFolderTreeNode node)
    {
        await node.ToggleExpandAsync(_fileList.HideDotFolders);
        Dispatcher.UIThread.Post(ScheduleInvalidate);
    }

    private bool ClearDropIndicatorForRow(string rowKey, PinnedFolder? pin)
    {
        var changed = false;
        if (string.Equals(_dropTargetRowKey, rowKey, StringComparison.Ordinal))
        {
            _dropTargetRowKey = null;
            changed = true;
        }
        if (pin != null && _pinDropHint is { } ph && ph.GroupId == pin.GroupId && ph.AnchorId == pin.Id)
        {
            _pinDropHint = null;
            changed = true;
        }
        if (changed) Invalidate();
        return changed;
    }

    private static void AppendInlineStyle(Div element, string extraCss)
    {
        var current = element.Style.ToString();
        if (string.IsNullOrWhiteSpace(current))
            element.Style = extraCss;
        else
            element.Style = current.EndsWith(';') ? current + extraCss : current + ";" + extraCss;
    }

    private static string FormatPinSlotLabel(IReadOnlyList<string> folderPaths)
    {
        if (folderPaths.Count == 1)
        {
            var raw = folderPaths[0].TrimEnd('/', '\\');
            var name = Path.GetFileName(raw);
            if (string.IsNullOrWhiteSpace(name)) name = folderPaths[0];
            var loc = LocalizationText.Get("sidebar.drop.pin_single", name);
            return string.IsNullOrWhiteSpace(loc) || string.Equals(loc, "sidebar.drop.pin_single", StringComparison.Ordinal)
                ? $"松开以固定“{name}”"
                : loc;
        }
        var multi = LocalizationText.Get("sidebar.drop.pin_multiple", folderPaths.Count);
        return string.IsNullOrWhiteSpace(multi) || string.Equals(multi, "sidebar.drop.pin_multiple", StringComparison.Ordinal)
            ? $"松开以固定 {folderPaths.Count} 个文件夹"
            : multi;
    }

    private static Div BuildExternalPinSlotOverlay(string label, bool dark, string verticalEdgeCss)
    {
        var accentHex = dark ? "#59DBFE" : "#2463D4";
        var slot = new Div
        {
            Class = "fsb-pin-slot",
            Style = verticalEdgeCss
        };
        slot.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Pin, 13, accentHex));
        slot.Children.Add(new Span(label) { Class = "fsb-pin-slot-text" });
        return slot;
    }

    private void ShowExternalPinDropHint(ExternalPinDropHint hint)
    {
        CancelExternalPinSlotClear();
        if (_externalPinDropHint == hint
            && _dropTargetRowKey == null
            && _dropTargetHeaderKey == null
            && _pinDropHint == null
            && _groupDropHint == null)
            return;

        _externalPinDropHint = hint;
        _dropTargetRowKey = null;
        _dropTargetHeaderKey = null;
        _pinDropHint = null;
        _groupDropHint = null;
        Invalidate();
    }

    private void ScheduleExternalPinSlotClear()
    {
        if (_externalPinDropHint == null) return;
        CancelExternalPinSlotClear();
        var cts = new System.Threading.CancellationTokenSource();
        _pinSlotLeaveCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(PinSlotLeaveDebounceMs, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || !IsMounted) return;
                if (_externalPinDropHint != null)
                {
                    _externalPinDropHint = null;
                    Invalidate();
                }
            });
        }, token);
    }

    private void CancelExternalPinSlotClear()
    {
        if (_pinSlotLeaveCts == null) return;
        try { _pinSlotLeaveCts.Cancel(); } catch { }
        try { _pinSlotLeaveCts.Dispose(); } catch { }
        _pinSlotLeaveCts = null;
    }

    private ExternalPinDropHint ResolveNearestPinZoneHint(int groupId, global::AwAUI.Point pos, string label, string fallbackHostKey, int? fallbackAnchorId, bool fallbackAfter)
    {
        var rows = new List<(PinnedFolder Pin, global::AwAUI.Rect Rect)>();
        for (var i = 0; i < _pinRowRefs.Count; i++)
        {
            var (pin, r) = _pinRowRefs[i];
            if (pin.GroupId != groupId || r.Current is not { } el) continue;
            var rect = el.GetBoundingClientRect();
            if (rect.Height > 0)
                rows.Add((pin, rect));
        }
        if (rows.Count > 0)
        {
            rows.Sort((a, b) => a.Rect.Y.CompareTo(b.Rect.Y));
            for (var i = 0; i < rows.Count; i++)
            {
                var (pin, rect) = rows[i];
                if (pos.Y < rect.Y + rect.Height * 0.5f)
                    return new ExternalPinDropHint(groupId, pin.Id, false, label, $"pin:{groupId}:{pin.Id}");
            }
            var last = rows[^1];
            return new ExternalPinDropHint(groupId, last.Pin.Id, true, label, $"pin:{groupId}:{last.Pin.Id}");
        }
        return new ExternalPinDropHint(groupId, fallbackAnchorId, fallbackAfter, label, fallbackHostKey);
    }

    private void AttachPinZoneDropHandlers(Div zone, int groupId, int? anchorId, bool afterAnchor, string hostKey)
    {
        var isDivider = hostKey.EndsWith(":divider", StringComparison.Ordinal);

        void HandleZoneDragOver(global::AwAUI.UI.DragEvent e)
        {
            if (TryExtractGroupId(e.Data, out _))
                return;

            var isInternalPin = TryExtractPinDrag(e.Data, out _, out _);
            var paths = FileDragService.ExtractPaths(e.Data);
            if (!isInternalPin && !AreAllDirectories(paths))
                return;

            e.Effect = isInternalPin
                ? DragDropEffects.Move
                : ((e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link : DragDropEffects.Copy);
            e.StopPropagation();
            e.PreventDefault();
            _hoverOpen.Cancel();

            if (isInternalPin)
            {
                CancelExternalPinSlotClear();
                var nextHint = new PinDropHint(groupId, anchorId, afterAnchor);
                if (_pinDropHint != nextHint || _externalPinDropHint != null || _dropTargetRowKey != null || _groupDropHint != null || _dropTargetHeaderKey != null)
                {
                    _pinDropHint = nextHint;
                    _externalPinDropHint = null;
                    _dropTargetRowKey = null;
                    _groupDropHint = null;
                    _dropTargetHeaderKey = null;
                    Invalidate();
                }
            }
            else
            {
                var label = FormatPinSlotLabel(paths);
                var hint = isDivider
                    ? new ExternalPinDropHint(groupId, anchorId, afterAnchor, label, hostKey)
                    : ResolveNearestPinZoneHint(groupId, e.Position, label, hostKey, anchorId, afterAnchor);
                ShowExternalPinDropHint(hint);
            }
        }

        zone.OnDragEnter = HandleZoneDragOver;
        zone.OnDragOver = HandleZoneDragOver;
        zone.OnDragLeave = _ =>
        {
            if (_externalPinDropHint is { } eph && (string.Equals(eph.HostKey, hostKey, StringComparison.Ordinal) || eph.GroupId == groupId))
                ScheduleExternalPinSlotClear();
        };
        zone.OnDrop = e =>
        {
            _hoverOpen.Cancel();
            if (TryExtractGroupId(e.Data, out _))
                return;

            if (TryExtractPinDrag(e.Data, out var srcPinId, out var srcPinGroupId))
            {
                e.StopPropagation();
                e.PreventDefault();
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
                LaunchFireAndForget(MovePinDefaultAsync(srcPinId, srcPinGroupId, groupId, anchorId, afterAnchor));
                return;
            }

            var paths = FileDragService.ExtractPaths(e.Data);
            if (AreAllDirectories(paths))
            {
                e.StopPropagation();
                e.PreventDefault();
                var resolved = isDivider
                    ? new ExternalPinDropHint(groupId, anchorId, afterAnchor, string.Empty, hostKey)
                    : ResolveNearestPinZoneHint(groupId, e.Position, string.Empty, hostKey, anchorId, afterAnchor);
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
                LaunchFireAndForget(PinDirectoriesAtDefaultAsync(paths, resolved.GroupId, resolved.AnchorId, resolved.AfterAnchor));
            }
        };
    }

    private void AttachGroupHeaderDropHandlers(Div header, string headerKey, int groupId, bool allowGroupReorder)
    {
        void HandleHeaderDragOver(global::AwAUI.UI.DragEvent e)
        {
            if (allowGroupReorder && TryExtractGroupId(e.Data, out var srcGroupId))
            {
                if (srcGroupId == groupId)
                {
                    e.Effect = DragDropEffects.None;
                    if (_groupDropHint is { } cur && string.Equals(cur.HeaderKey, headerKey, StringComparison.Ordinal))
                    {
                        _groupDropHint = null;
                        Invalidate();
                    }
                    return;
                }
                var rect = e.CurrentTarget?.GetBoundingClientRect();
                var ratio = rect is { Height: > 0 } r ? Math.Clamp((e.Position.Y - r.Y) / r.Height, 0f, 1f) : 0.5f;
                var after = ratio >= 0.5f;
                var nextHint = new GroupDropHint(headerKey, groupId, after);
                e.Effect = DragDropEffects.Move;
                e.StopPropagation();
                e.PreventDefault();
                CancelExternalPinSlotClear();
                if (_groupDropHint != nextHint || _dropTargetHeaderKey != null || _dropTargetRowKey != null || _pinDropHint != null || _externalPinDropHint != null)
                {
                    _groupDropHint = nextHint;
                    _dropTargetHeaderKey = null;
                    _dropTargetRowKey = null;
                    _pinDropHint = null;
                    _externalPinDropHint = null;
                    Invalidate();
                }
                return;
            }

            var isInternalPin = TryExtractPinDrag(e.Data, out _, out _);
            var paths = FileDragService.ExtractPaths(e.Data);
            if (isInternalPin)
            {
                e.Effect = DragDropEffects.Move;
                e.StopPropagation();
                e.PreventDefault();
                CancelExternalPinSlotClear();
                var changed = !string.Equals(_dropTargetHeaderKey, headerKey, StringComparison.Ordinal)
                    || _groupDropHint != null || _dropTargetRowKey != null || _pinDropHint != null || _externalPinDropHint != null;
                _dropTargetHeaderKey = headerKey;
                _groupDropHint = null;
                _dropTargetRowKey = null;
                _pinDropHint = null;
                _externalPinDropHint = null;
                if (changed) Invalidate();
            }
            else if (AreAllDirectories(paths))
            {
                e.Effect = (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link : DragDropEffects.Copy;
                e.StopPropagation();
                e.PreventDefault();
                var firstPin = groupId == 0
                    ? _fileList.PinnedFolders.FirstOrDefault()
                    : _fileList.CustomGroups.FirstOrDefault(g => g.Id == groupId)?.Folders.FirstOrDefault();
                ShowExternalPinDropHint(new ExternalPinDropHint(
                    groupId,
                    firstPin?.Id,
                    AfterAnchor: firstPin == null,
                    FormatPinSlotLabel(paths),
                    headerKey));
            }
            else
            {
                e.Effect = DragDropEffects.None;
            }
        }

        header.OnDragEnter = HandleHeaderDragOver;
        header.OnDragOver = HandleHeaderDragOver;
        header.OnDragLeave = _ =>
        {
            var changed = false;
            if (string.Equals(_dropTargetHeaderKey, headerKey, StringComparison.Ordinal))
            {
                _dropTargetHeaderKey = null;
                changed = true;
            }
            if (_groupDropHint is { } cur && string.Equals(cur.HeaderKey, headerKey, StringComparison.Ordinal))
            {
                _groupDropHint = null;
                changed = true;
            }
            if (_externalPinDropHint is { } eph && string.Equals(eph.HostKey, headerKey, StringComparison.Ordinal))
                ScheduleExternalPinSlotClear();
            if (changed) Invalidate();
        };
        header.OnDrop = e =>
        {
            if (allowGroupReorder && TryExtractGroupId(e.Data, out var srcGroupId))
            {
                e.StopPropagation();
                e.PreventDefault();
                var rect = e.CurrentTarget?.GetBoundingClientRect();
                var ratio = rect is { Height: > 0 } r ? Math.Clamp((e.Position.Y - r.Y) / r.Height, 0f, 1f) : 0.5f;
                var after = ratio >= 0.5f;
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
                if (srcGroupId != groupId)
                    LaunchFireAndForget(MoveGroupDefaultAsync(srcGroupId, groupId, after));
                return;
            }

            if (TryExtractPinDrag(e.Data, out var srcPinId, out var srcPinGroupId))
            {
                e.StopPropagation();
                e.PreventDefault();
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
                LaunchFireAndForget(MovePinDefaultAsync(srcPinId, srcPinGroupId, groupId, anchorId: null, afterAnchor: true));
                return;
            }

            var paths = FileDragService.ExtractPaths(e.Data);
            if (AreAllDirectories(paths))
            {
                e.StopPropagation();
                e.PreventDefault();
                var firstPin = groupId == 0
                    ? _fileList.PinnedFolders.FirstOrDefault()
                    : _fileList.CustomGroups.FirstOrDefault(g => g.Id == groupId)?.Folders.FirstOrDefault();
                CancelSidebarDrag(invalidate: true, cancelFileDrag: false);
                LaunchFireAndForget(PinDirectoriesAtDefaultAsync(paths, groupId, firstPin?.Id, afterAnchor: firstPin == null));
            }
        };
    }

    private bool TryExtractPinDrag(DataTransfer? data, out int pinId, out int groupId)
    {
        pinId = 0;
        groupId = 0;
        if (data != null && data.Custom.TryGetValue(FileDragService.CustomPinFormat, out var raw) && raw is { Length: > 0 })
        {
            var text = Encoding.UTF8.GetString(raw);
            var sep = text.IndexOf(':');
            if (sep > 0
                && int.TryParse(text[..sep], out pinId)
                && int.TryParse(text[(sep + 1)..], out groupId))
                return true;
        }
        if (_draggingPin && _pressedPin != null)
        {
            pinId = _pressedPin.Id;
            groupId = _pressedPin.GroupId;
            return true;
        }
        return false;
    }

    private bool TryExtractGroupId(DataTransfer? data, out int groupId)
    {
        groupId = 0;
        if (data != null && data.Custom.TryGetValue(FileDragService.CustomGroupFormat, out var raw) && raw is { Length: > 0 })
        {
            var text = Encoding.UTF8.GetString(raw);
            if (int.TryParse(text, out groupId))
                return true;
        }
        if (_draggingGroup && _pressedGroupId.HasValue)
        {
            groupId = _pressedGroupId.Value;
            return true;
        }
        return false;
    }

    private static bool AreAllDirectories(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return false;
        for (var i = 0; i < paths.Count; i++)
        {
            var p = paths[i];
            if (string.IsNullOrWhiteSpace(p) || !Directory.Exists(p))
                return false;
        }
        return true;
    }

    private void StartInternalDrag(global::AwAUI.UI.Element source, DataTransfer data)
    {
        var task = RunInternalDragAsync(source, data);
        GC.KeepAlive(task);
    }

    private async Task RunInternalDragAsync(global::AwAUI.UI.Element source, DataTransfer data)
    {
        try
        {
            await source.StartDragAsync(data, DragDropEffects.Move).ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            Dispatcher.UIThread.Post(() => CancelSidebarDrag(invalidate: true, cancelFileDrag: false));
        }
    }

    private async Task MovePinDefaultAsync(int pinId, int sourceGroupId, int targetGroupId, int? anchorId, bool afterAnchor)
    {
        var pinService = _pinnedFolders ?? _services.GetService<IPinnedFolderService>();
        if (pinService == null) return;
        try
        {
            await pinService.MoveAsync(pinId, sourceGroupId, targetGroupId, anchorId, afterAnchor).ConfigureAwait(false);
            Dispatcher.UIThread.Post(ScheduleInvalidate);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"移动常用位置失败：{ex.Message}", "error"));
        }
    }

    private async Task MoveGroupDefaultAsync(int groupId, int? anchorGroupId, bool afterAnchor)
    {
        var pinService = _pinnedFolders ?? _services.GetService<IPinnedFolderService>();
        if (pinService == null) return;
        try
        {
            await pinService.MoveGroupAsync(groupId, anchorGroupId, afterAnchor).ConfigureAwait(false);
            Dispatcher.UIThread.Post(ScheduleInvalidate);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"移动分组失败：{ex.Message}", "error"));
        }
    }

    private async Task PinDirectoriesAtDefaultAsync(IReadOnlyList<string> paths, int groupId, int? anchorId, bool afterAnchor)
    {
        var pinService = _pinnedFolders ?? _services.GetService<IPinnedFolderService>();
        if (pinService == null) return;
        var ordered = afterAnchor ? paths.Reverse().ToArray() : paths.ToArray();
        try
        {
            foreach (var rawPath in ordered)
            {
                if (string.IsNullOrWhiteSpace(rawPath) || !Directory.Exists(rawPath)) continue;
                var full = PlatformPath.Normalize(rawPath);
                var name = Path.GetFileName(full.TrimEnd('/', '\\'));
                if (string.IsNullOrWhiteSpace(name)) name = full;
                try
                {
                    await pinService.PinAtAsync(full, name, groupId, anchorId, afterAnchor).ConfigureAwait(false);
                }
                catch (NotSupportedException)
                {
                    await pinService.PinAsync(full, name, groupId).ConfigureAwait(false);
                }
            }
            Dispatcher.UIThread.Post(ScheduleInvalidate);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() => ToastManager.Show($"固定文件夹失败：{ex.Message}", "error"));
        }
    }

    private static void LaunchFireAndForget(Task task)
    {
        _ = task;
    }

    private static void PaintStaticSidebarSurface(DrawingSurfacePaintContext ctx, bool dark)
    {
        var box = ctx.ContentBox;
        if (box.Width <= 0.5f || box.Height <= 0.5f)
            return;

        var dc = ctx.DrawingContext;
        var rect = new global::AwAUI.Rect(0f, 0f, box.Width, box.Height);
        var shape = new global::AwAUI.RoundRect(rect, 10f);

        // 1. Pre-blurred static backdrop bitmap matching Controls/SidebarAppearance.RenderBackdropBitmap
        var backdrop = GetOrCreateStaticBackdrop(dark);
        dc.DrawImage(backdrop, rect, ImageSampling.Linear, 1f);

        // 2. Exact PopupGlassColor tint (#66FFFFFF Light / #CC30302F Dark)
        var tint = dark
            ? global::AwAUI.Color.FromRgba(48, 48, 47, 204)
            : global::AwAUI.Color.FromRgba(255, 255, 255, 102);
        dc.FillRoundRect(in shape, tint);

        // 3. Exact 0.5px PopupGlassRimBrush (#1AFFFFFF Dark / #80FFFFFF Light) inside the rounded rect
        var rim = dark
            ? global::AwAUI.Color.FromRgba(255, 255, 255, 26)
            : global::AwAUI.Color.FromRgba(255, 255, 255, 128);
        var rimRect = new global::AwAUI.Rect(0.25f, 0.25f, Math.Max(0f, box.Width - 0.5f), Math.Max(0f, box.Height - 0.5f));
        var rimShape = new global::AwAUI.RoundRect(rimRect, 9.75f);
        dc.StrokeRoundRect(in rimShape, rim, new Stroke(0.5f));
    }

    private static global::AwAUI.Graphics.Bitmap GetOrCreateStaticBackdrop(bool dark)
    {
        var existing = dark ? _darkStaticBackdrop : _lightStaticBackdrop;
        if (existing != null)
            return existing;

        lock (StaticBackdropLock)
        {
            existing = dark ? _darkStaticBackdrop : _lightStaticBackdrop;
            if (existing != null)
                return existing;

            using var sk = RenderStaticBackdropBitmap(dark);
            var aw = CopySkToAwBitmap(sk);
            if (dark) _darkStaticBackdrop = aw;
            else _lightStaticBackdrop = aw;
            return aw;
        }
    }

    private static SKBitmap RenderStaticBackdropBitmap(bool dark, int width = 130, int height = 110)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var raw = new SKBitmap(info);
        using (var canvas = new SKCanvas(raw))
        {
            canvas.Clear(SKColor.Parse(dark ? "#252625" : "#F7F8FA"));
            canvas.Scale(width / 520f, height / 440f);
            if (dark)
            {
                DrawRadialGlow(canvas, new SKPoint(40, 75), 600, "#084B4D48");
            }
            else
            {
                DrawRadialGlow(canvas, new SKPoint(40, 75), 430, "#55C8D5E4");
                DrawRadialGlow(canvas, new SKPoint(520, 450), 390, "#38E8D9C7");
                DrawRadialGlow(canvas, new SKPoint(380, -130), 310, "#20DAD4E7");
            }
        }

        var radius = dark ? 24f : 18f;
        var sigmaX = Math.Max(0.5f, radius * 0.5f * (width / 520f));
        var sigmaY = Math.Max(0.5f, radius * 0.5f * (height / 440f));
        var blurred = new SKBitmap(info);
        using (var canvas = new SKCanvas(blurred))
        using (var filter = SKImageFilter.CreateBlur(sigmaX, sigmaY, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { ImageFilter = filter })
        {
            canvas.DrawBitmap(raw, 0, 0, paint);
        }
        return blurred;
    }

    private static void DrawRadialGlow(SKCanvas canvas, SKPoint center, float radius, string color)
    {
        var tint = SKColor.Parse(color);
        using var shader = SKShader.CreateRadialGradient(
            center,
            radius,
            [tint, tint.WithAlpha((byte)(tint.Alpha * 0.45)), tint.WithAlpha(0)],
            [0f, 0.5f, 1f],
            SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, IsDither = true, Shader = shader };
        canvas.DrawRect(new SKRect(0, 0, 520, 440), paint);
    }

    private static global::AwAUI.Graphics.Bitmap CopySkToAwBitmap(SKBitmap src)
    {
        var aw = new global::AwAUI.Graphics.Bitmap(
            new global::AwAUI.PixelSize(src.Width, src.Height),
            global::AwAUI.Graphics.PixelFormat.Bgra8888);
        var srcBase = src.GetPixels();
        var srcStride = src.RowBytes;
        var copyBytes = Math.Min(src.Width * 4, aw.RowBytes);
        for (var row = 0; row < src.Height; row++)
        {
            var dstSpan = aw.GetRow(row);
            var srcPtr = IntPtr.Add(srcBase, row * srcStride);
            unsafe
            {
                Buffer.MemoryCopy(
                    (void*)srcPtr,
                    Unsafe.AsPointer(ref MemoryMarshal.GetReference(dstSpan)),
                    dstSpan.Length,
                    copyBytes);
            }
        }
        aw.Invalidate();
        return aw;
    }

    private readonly record struct PinDropHint(int GroupId, int? AnchorId, bool AfterAnchor);
    private readonly record struct ExternalPinDropHint(int GroupId, int? AnchorId, bool AfterAnchor, string Label, string HostKey);
    private readonly record struct GroupDropHint(string HeaderKey, int? AnchorGroupId, bool AfterAnchor);
    private readonly record struct SectionDropHint(string AnchorSectionKey, bool AfterAnchor);
    private readonly record struct PluginDropHint(string AnchorRoute, bool AfterAnchor);

    private sealed record MountEntry(
        string Identity,
        string DisplayName,
        string Path,
        string Tooltip,
        string IconPath,
        NetworkLocationRow? NetworkRow,
        VolumeInfo? Volume);
}
