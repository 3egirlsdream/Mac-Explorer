using MacExplorer.Services.Subscriptions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MacExplorer.Views.Dialogs;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.Logging;
using Avalonia.Platform;
using Avalonia.Media.Imaging;
using Microsoft.Extensions.DependencyInjection;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel : ObservableObject, IDisposable
{
    private readonly MemoryDiagnosticLifetime? _memoryLifetime;
    internal long DiagnosticId => _memoryLifetime?.Id ?? 0;
    private readonly IFileService _fileService;
    private readonly IContextMenuService? _contextMenuService;
    private readonly IMetadataService? _metadataService;
    private readonly IThumbnailService? _thumbnailService;
    private readonly FolderPhotoCoverService? _folderPhotoCoverService;
    private readonly IQuickLookService? _quickLookService;
    private readonly INativeContextMenuService? _nativeContextMenuService;
    private readonly IDragDropBridge? _dragDropBridge;
    private readonly IDirectoryChangeNotifier? _directoryChangeNotifier;
    private readonly IClipboardService? _clipboardService;
    internal bool HasPasteableContent => _clipboardService?.HasPasteableContent == true;
    private readonly IApplicationLauncherService? _launcherService;
    private readonly ISettingsService? _settingsService;
    private readonly IArchiveService? _archiveService;
    private readonly ILogger<FileListViewModel>? _logger;
    private readonly IGitStatusService? _gitStatusService;
    private readonly IDisplayNameService? _displayNameService;
    private readonly IVolumeMonitorService? _volumeMonitorService;
    private IRemoteConnectionService? _remoteConnectionService;
    private Func<IRemoteConnectionService?>? _remoteConnectionServiceFactory;
    private IRemoteFileService? _sftpFileService;
    private Func<IRemoteFileService?>? _sftpFileServiceFactory;
    private IRemoteFileEditService? _remoteFileEditService;
    private Func<IRemoteFileEditService?>? _remoteFileEditServiceFactory;
    private IOpenWithAppService? _openWithAppService;
    private Func<IOpenWithAppService?>? _openWithAppServiceFactory;
    private readonly IFileTagService? _fileTagService;
    private ILocalSendService? _localSendService;
    private Func<ILocalSendService?>? _localSendServiceFactory;

    private IRemoteConnectionService? RemoteConnections
        => _remoteConnectionService ??= _remoteConnectionServiceFactory?.Invoke();
    private IRemoteFileService? RemoteFiles
        => _sftpFileService ??= _sftpFileServiceFactory?.Invoke();
    private IRemoteFileEditService? RemoteEdits
        => _remoteFileEditService ??= _remoteFileEditServiceFactory?.Invoke();
    private IOpenWithAppService? OpenWithApps
        => _openWithAppService ??= _openWithAppServiceFactory?.Invoke();
    private ILocalSendService? LocalSend
        => _localSendService ??= _localSendServiceFactory?.Invoke();
    private readonly IAirDropService? _airDropService;
    private static readonly Lazy<Bitmap> AirDropIcon = new(() =>
        new Bitmap(AssetLoader.Open(new Uri("avares://MacExplorer/Assets/airdrop-logo.png"))));
    private static readonly Lazy<Bitmap> LocalSendIcon = new(() =>
        new Bitmap(AssetLoader.Open(new Uri("avares://MacExplorer/Assets/localsend-logo.png"))));
    private FileListColumnLayoutService _columnLayoutService;

    public event Action? TransientInteractionStarted;

    // Sub-viewmodels
    private readonly NavigationViewModel _navigation;
    private readonly FileOpsViewModel _fileOps;
    private readonly SearchViewModel _search;
    private readonly ArchiveViewModel _archive;
    private readonly AiViewModel _ai;
    private readonly PinnedFoldersViewModel _pinnedFolders;
    private readonly SortFilterViewModel _sortFilter;

    public ArchiveViewModel Archive => _archive;
    public Window? OwnerWindow => _topLevelWindow;
    internal Guid TaskOriginId { get; } = Guid.NewGuid();

    public void SetOwnerWindow(Window? owner)
    {
        _topLevelWindow = owner;
    }

    private bool _isRefreshingFromNotification;
    private FileSystemEntry? _lastClickedEntry;
    private string? _lastClickedPath;
    private readonly object _directoryWorkLock = new();
    private CancellationTokenSource _directoryWorkCts = new();
    private readonly CancellationTokenSource _startupSidebarCts = new();
    private IDisposable? _searchMemoryLease;
    private int _directoryWorkGeneration;
    private int _activeAiTextSearchWorkGeneration = -1;
    private string? _metadataLoadPath;
    private Task? _metadataLoadTask;
    private int _metadataLoadGeneration;
    private CancellationTokenSource? _metadataLoadDebounceCts;
    private int _selectionPreviewSuppressionDepth;
    private bool _disposed;
    public bool IsBrowseOnly { get; init; }
    internal void ResetBrowseHistory()
    {
        if (IsBrowseOnly) _navigation.ResetHistoryToCurrentLocation();
    }
    private bool _directoryNotificationsPaused;

    public void SetDirectoryNotificationsPaused(bool paused)
    {
        _directoryNotificationsPaused = paused;
        if (paused) StopDirectoryWork();
        else if (!string.IsNullOrEmpty(CurrentPath) && !IsDeliveryStaging && !TagPathHelper.IsTagPath(CurrentPath))
        {
            _navigation.SetWatchedDirectory(CurrentPath);
            UpdateTreeSubscriptions();
            UpdateColumnSubscriptions();
            _ = RestoreTreeBranchesAsync();
            _ = RefreshOpenColumnBranchesAsync();
        }
    }
    private Window? _topLevelWindow;

    private const string LastDirectorySettingKey = "navigation_last_directory";
    private const string PreviewPaneVisibleSettingKey = "IsPreviewPaneVisible";
    private const string MetadataPanelVisibleSettingKey = "IsMetadataPanelVisible";
    private const int SelectionMetadataDelayMs = 350;

    // ── Properties that remain in coordinator ──

    [ObservableProperty]
    private ObservableCollection<FileSystemEntry> _entries = [];

    [ObservableProperty]
    private ObservableCollection<FileSystemEntry> _selectedEntries = new MacExplorer.Collections.RangeObservableCollection<FileSystemEntry>();

    internal string? SelectionAnchorPath => _lastClickedPath;

    private readonly HashSet<FileSystemEntry> _selectedEntriesSet = [];
    private readonly HashSet<FileSystemEntry> _selectionFlaggedEntries = [];

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private bool _isDirectoryLoading;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _readErrorMessage = string.Empty;

    [ObservableProperty]
    private string _searchScopePath = string.Empty;

    private string _locationStatusText = string.Empty;
    private string _locationStatusTooltip = string.Empty;
    private bool _isRemoteLocation;
    private bool _isRemoteLocationConnected;
    private RemoteServerInfo? _locationRemoteServer;

    public string StatusSummaryText => FileListStatusFormatter.FormatSelectionSummary(Entries, SelectedEntries);
    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusText);
    public string LocationStatusText
    {
        get => _locationStatusText;
        private set
        {
            if (!SetProperty(ref _locationStatusText, value)) return;
            OnPropertyChanged(nameof(HasLocationStatus));
        }
    }
    public string LocationStatusTooltip
    {
        get => _locationStatusTooltip;
        private set => SetProperty(ref _locationStatusTooltip, value);
    }
    public bool HasLocationStatus => !string.IsNullOrWhiteSpace(LocationStatusText);
    public bool IsRemoteLocation
    {
        get => _isRemoteLocation;
        private set
        {
            if (!SetProperty(ref _isRemoteLocation, value)) return;
            OnPropertyChanged(nameof(IsRemoteLocationDisconnected));
        }
    }
    public bool IsRemoteLocationConnected
    {
        get => _isRemoteLocationConnected;
        private set
        {
            if (!SetProperty(ref _isRemoteLocationConnected, value)) return;
            OnPropertyChanged(nameof(IsRemoteLocationDisconnected));
        }
    }
    public bool IsRemoteLocationDisconnected => IsRemoteLocation && !IsRemoteLocationConnected;
    internal FileListColumnLayoutService ColumnLayoutService => _columnLayoutService;

    [ObservableProperty]
    private bool _isContextMenuVisible;

    [ObservableProperty]
    private double _contextMenuX;

    [ObservableProperty]
    private double _contextMenuY;

    [ObservableProperty]
    private ObservableCollection<ContextMenuAction> _contextMenuActions = [];

    [ObservableProperty]
    private FileSystemEntry? _contextMenuEntry;

    [ObservableProperty]
    private bool _isMetadataPanelVisible;

    [ObservableProperty]
    private FileMetadata? _currentMetadata;

    [ObservableProperty]
    private bool _isPreviewPaneVisible;

    [ObservableProperty]
    private bool _isInfoPanelVisible;

    // Enums - kept here for backward compatibility
    public enum ScrollMode { ResetToTop, RestoreNavigation, ScrollToSelected, PreservePosition }
    public ScrollMode ScrollBehaviorAfterLoad { get; set; } = ScrollMode.ResetToTop;
    public event Action? ScrollToSelectionRequested;
    public event Action? CaptureNavigationAnchorRequested;

    // Forwarded properties from sub-viewmodels for binding
    public string CurrentPath => _navigation.CurrentPath;
    public bool CanGoBack => _navigation.CanGoBack;
    public bool CanGoForward => _navigation.CanGoForward;
    public bool IsHomePage => _navigation.IsHomePage;
    public ObservableCollection<BreadcrumbSegment> Breadcrumbs => _navigation.Breadcrumbs;
    public string CurrentLocationTitle
    {
        get
        {
            var breadcrumbTitle = Breadcrumbs.LastOrDefault()?.DisplayName;
            return !string.IsNullOrWhiteSpace(breadcrumbTitle)
                ? breadcrumbTitle
                : IsHomePage ? MacExplorer.Services.Impl.LocalizationText.Get("工作台") : AppBranding.Name;
        }
    }
    public string HomeDirectory => _fileService.HomeDirectory;

    public string CurrentLocationIcon
    {
        get
        {
            if (IsSearchMode) return AppIcons.Search;
            if (IsHomePage) return AppIcons.Workbench;
            return GetLocationIcon(CurrentPath);
        }
    }

    public string GetLocationIcon(string location)
    {
        if (location == VirtualPath.Disks) return AppIcons.ExternalDrive;
        if (location == VirtualPath.Git) return AppIcons.GitBranch;
        if (location == VirtualPath.Settings) return AppIcons.Settings;
        if (VirtualPath.IsPluginPath(location)) return ResolvePluginRouteIcon(location);
        if (location == FileDeliveryService.StagingPath) return AppIcons.Download;
        if (location == VirtualPath.Network || VirtualPath.IsRemotePath(location) || SmbAddress.TryParseUncHost(location, out _)) return AppIcons.Network;
        if (TagPathHelper.IsTagPath(location)) return AppIcons.Tag;
        var path = Platforms.Abstractions.PlatformPath.IsDriveOrRootPath(location)
            ? Platforms.Abstractions.PlatformPath.Normalize(location)
            : location == "/" ? "/" : location.TrimEnd('/', '\\');
        var cmp = Platforms.Abstractions.PlatformPath.Comparison;
        var item = SidebarFavorites.Concat(SidebarLocations).Concat(SidebarAiItems)
            .FirstOrDefault(item => string.Equals(
                Platforms.Abstractions.PlatformPath.IsDriveOrRootPath(item.Path)
                    ? Platforms.Abstractions.PlatformPath.Normalize(item.Path)
                    : item.Path == "/" ? "/" : item.Path.TrimEnd('/', '\\'),
                path, cmp));
        if (!string.IsNullOrWhiteSpace(item?.IconData)) return item.IconData;
        if (!OperatingSystem.IsWindows() && CloudDrive.IsSupported && CloudDrive.IsInICloudDrive(location)) return AppIcons.Cloud;
        if (!OperatingSystem.IsWindows() && path == "/Applications") return AppIcons.Apps;
        if (string.Equals(path, _fileService.TrashDirectory.TrimEnd('/', '\\'), cmp) || location == VirtualPath.SystemTrash) return AppIcons.Trash;
        if (LocalVolumes.FirstOrDefault(volume => Platforms.Abstractions.PlatformPath.PathsEqual(
            Platforms.Abstractions.PlatformPath.Normalize(volume.Path), path)) is { } localVolume) return localVolume.IconData;
        if (ExternalVolumes.FirstOrDefault(volume => Platforms.Abstractions.PlatformPath.PathsEqual(
            Platforms.Abstractions.PlatformPath.Normalize(volume.Path), path)) is { } volume) return volume.IconData;
        return AppIcons.Folder;
    }

    public string? GetRestorableDirectoryPath()
    {
        var path = _settingsService?.Get(LastDirectorySettingKey);
        return !string.IsNullOrEmpty(path) && Directory.Exists(path) ? path : null;
    }

    internal void PrepareInitialDirectoryView()
    {
        // Navigation still owns history, access checks and loading; skip an unused home surface.
        if (string.IsNullOrEmpty(CurrentPath)) _navigation.IsHomePage = false;
    }

    internal Task PrepareRestoredDirectoryViewAsync(string path)
    {
        PrepareInitialDirectoryView();
        if (path == VirtualPath.Git)
        {
            NavigateToGitWorkspace();
            return Task.CompletedTask;
        }
        if (VirtualPath.IsPluginPath(path))
        {
            NavigateToPluginPage(path);
            return Task.CompletedTask;
        }
        return _navigation.NavigateToAsync(path);
    }

    // Archive state forwarded
    public bool IsArchiveView => _navigation.IsArchiveView;
    public string? CurrentArchivePath => _navigation.CurrentArchivePath;
    public string CurrentArchiveInternalPath => _navigation.CurrentArchiveInternalPath;
    public bool IsCompressDialogVisible => _archive.IsCompressDialogVisible;
    public CompressOptions? PendingCompressOptions => _archive.PendingCompressOptions;

    // Search state forwarded
    public bool IsSearchMode => _navigation.IsSearchMode;
    public string SearchQuery => _navigation.SearchQuery;

    // Tag state is encoded in the virtual path so back/forward history can restore it.
    public bool IsTagView => TagPathHelper.IsTagPath(_navigation.CurrentPath);
    public FileTag? CurrentTag => TagPathHelper.TryParse(_navigation.CurrentPath, out var tag) ? ResolveTag(tag) : null;
    public string DeleteSelectionDescription => MacExplorer.Services.Impl.LocalizationText.Get(IsTagView ? "删除" : "ui.024");
    internal FileTag ResolveTag(FileTag tag) => _navigation.ResolveTag(tag);

    public ObservableCollection<PinnedFolder> PinnedFolders => _pinnedFolders.PinnedFolders;
    public IReadOnlyList<PinnedFolder> AllPinnedFolders => _pinnedFolders.AllPinnedFolders;
    public IReadOnlyList<PinnedFolderGroup> CustomGroups => _pinnedFolders.CustomGroups;

    // ── Sidebar items (instance-based for localized names) ──
    private IReadOnlyList<SidebarItem> _sidebarFavorites = [];
    private IReadOnlyList<SidebarItem> _sidebarLocations = [];
    private IReadOnlyList<SidebarItem> _sidebarAiItems = [];

    public IReadOnlyList<SidebarItem> SidebarFavorites => _sidebarFavorites;
    public IReadOnlyList<SidebarItem> SidebarLocations => _sidebarLocations;
    public IReadOnlyList<SidebarItem> SidebarAiItems => _sidebarAiItems;
    public ObservableCollection<FileTag> SidebarTags { get; } = [];

    // ── Sidebar localized names ──
    public string UserName { get; private set; } = "";
    public string DesktopName { get; private set; } = "";
    public string DocumentsName { get; private set; } = "";
    public string DownloadsName { get; private set; } = "";
    public string PicturesName { get; private set; } = "";
    public string MusicName { get; private set; } = "";
    public string ApplicationsName { get; private set; } = "";
    public string VolumeName { get; private set; } = "";
    public string TrashName { get; private set; } = "";

    // ── Sidebar visibility toggles ──
    public bool ShowSidebarUsername { get; set; } = true;
    public bool ShowSidebarDesktop { get; set; } = true;
    public bool ShowSidebarDocuments { get; set; } = true;
    public bool ShowSidebarDownloads { get; set; } = true;
    public bool ShowSidebarPictures { get; set; } = true;
    public bool ShowSidebarMusic { get; set; } = true;
    public bool ShowSidebarMacintoshHd { get; set; } = true;
    public bool ShowSidebarGitWorkspace { get; set; } = true;
    public bool ShowSidebarApplications { get; set; } = !OperatingSystem.IsWindows();
    public bool ShowSidebarTrash { get; set; } = true;
    public bool ShowSidebarAiPeople { get; set; } = AiViewModel.IsSupportedOnCurrentPlatform;
    public bool ShowSidebarAiCategories { get; set; } = AiViewModel.IsSupportedOnCurrentPlatform;
    public bool ShowSidebarAiLocations { get; set; } = AiViewModel.IsSupportedOnCurrentPlatform;
    public bool ShowSidebarAiDates { get; set; } = AiViewModel.IsSupportedOnCurrentPlatform;
    public bool ShowSidebarAiTextSearch { get; set; } = AiViewModel.IsSupportedOnCurrentPlatform;
    public bool ShowSidebarFolderTreeExpandButton { get; set; } = true;
    public string SidebarLayoutMode { get; set; } = SidebarLayoutList;
    public bool UseSidebarCardLayout => string.Equals(SidebarLayoutMode, SidebarLayoutCards, StringComparison.OrdinalIgnoreCase);
    public bool ShowSidebarAiSection => ShowSidebarAiPeople || ShowSidebarAiCategories
        || ShowSidebarAiLocations || ShowSidebarAiDates || ShowSidebarAiTextSearch;
    public int VisibleSidebarFavoritesCount =>
        (ShowSidebarUsername ? 1 : 0)
        + (ShowSidebarDesktop ? 1 : 0)
        + (ShowSidebarDocuments ? 1 : 0)
        + (ShowSidebarDownloads ? 1 : 0)
        + (ShowSidebarPictures ? 1 : 0)
        + (ShowSidebarMusic ? 1 : 0)
        + PinnedFolders.Count;
    public bool ShowAdditionalLocalVolumes => VisibleLocalDiskTreeItems.Any(d => !d.IsSystemDisk);
    public int VisibleSidebarLocationsCount =>
        VisibleLocalDiskCount
        + (ShowSidebarICloudItem ? 1 : 0)
        + (ShowSidebarNetwork ? 1 : 0)
        + (ShowSidebarApplications ? 1 : 0)
        + (ShowSidebarTrash ? 1 : 0);
    public int VisibleSidebarAiCount =>
        (ShowSidebarAiPeople ? 1 : 0)
        + (ShowSidebarAiCategories ? 1 : 0)
        + (ShowSidebarAiLocations ? 1 : 0)
        + (ShowSidebarAiDates ? 1 : 0)
        + (ShowSidebarAiTextSearch ? 1 : 0);

    // ── Sidebar collapse states ──
    private bool _isFavoritesCollapsed;
    public bool IsFavoritesSectionCollapsed
    {
        get => _isFavoritesCollapsed;
        set { if (SetProperty(ref _isFavoritesCollapsed, value)) _settingsService?.Set("sidebar_favorites_collapsed", value); }
    }

    private bool _isLocationsCollapsed;
    public bool IsLocationsSectionCollapsed
    {
        get => _isLocationsCollapsed;
        set { if (SetProperty(ref _isLocationsCollapsed, value)) _settingsService?.Set("sidebar_locations_collapsed", value); }
    }

    private bool _isMountsCollapsed;
    public bool IsMountsSectionCollapsed
    {
        get => _isMountsCollapsed;
        set { if (SetProperty(ref _isMountsCollapsed, value)) _settingsService?.Set("sidebar_mounts_collapsed", value); }
    }

    private bool _isPluginsCollapsed;
    public bool IsPluginsSectionCollapsed
    {
        get => _isPluginsCollapsed;
        set { if (SetProperty(ref _isPluginsCollapsed, value)) _settingsService?.Set("sidebar_plugins_collapsed", value); }
    }

    private bool _isAiCollapsed;
    public bool IsAiSectionCollapsed
    {
        get => _isAiCollapsed;
        set { if (SetProperty(ref _isAiCollapsed, value)) _settingsService?.Set("sidebar_ai_collapsed", value); }
    }

    private bool _isTagsCollapsed;
    public bool IsTagsSectionCollapsed
    {
        get => _isTagsCollapsed;
        set { if (SetProperty(ref _isTagsCollapsed, value)) _settingsService?.Set("sidebar_tags_collapsed", value); }
    }

    // ── Sidebar section ordering ──
    internal const string SidebarSectionOrderSettingKey = "sidebar_section_order";
    internal const string SidebarPluginItemOrderSettingKey = "sidebar_plugin_item_order";
    public static readonly string[] DefaultSidebarSectionOrder = ["favorites", "recent_files", "locations", "mounts", "plugins", "ai", "custom_groups"];
    private IReadOnlyList<string> _sidebarSectionOrder = DefaultSidebarSectionOrder;
    public IReadOnlyList<string> SidebarSectionOrder
    {
        get => _sidebarSectionOrder;
        private set => SetProperty(ref _sidebarSectionOrder, value);
    }

    // ── Local & External volumes ──
    public ObservableCollection<VolumeInfo> LocalVolumes { get; } = [];
    public ObservableCollection<VolumeInfo> ExternalVolumes { get; } = [];

    // ── Trash helpers ──
    public string TrashPath => _fileService.TrashDirectory;
    public bool IsTrashActive => CurrentPath == TrashPath;

    // AI state forwarded
    public bool IsAiView => _navigation.IsAiView;
    public AiViewMode AiViewMode => _ai.AiViewMode;
    public bool IsAiTextSearchPage => CurrentPath == VirtualPath.AiTextSearch;
    public bool IsCustomWorkspacePage => IsHomePage || IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage || IsAiTextSearchPage || IsSettingsPage || IsPluginPage;
    public int? CurrentFaceClusterId => _ai.CurrentFaceClusterId;
    public string? CurrentAiContextLabel => _ai.CurrentAiContextLabel;
    public bool IsAiAnalysisEnabled
    {
        get => _ai.IsAiAnalysisEnabled;
        set => _ai.IsAiAnalysisEnabled = value;
    }
    public ObservableCollection<FaceCluster> FaceClusters => _ai.FaceClusters;
    public ObservableCollection<AiCategory> AiCategories => _ai.AiCategories;
    public ObservableCollection<AiCategory> TextTokens => _ai.TextTokens;

    // Sort/Filter state forwarded
    public ViewMode ViewMode => _sortFilter.ViewMode;
    public SortField SortField => _sortFilter.SortField;
    public bool SortAscending => _sortFilter.SortAscending;
    public SortPriority SortPriority
    {
        get => _sortFilter.SortPriority;
        set => _sortFilter.SortPriority = value;
    }
    public GroupField GroupField
    {
        get => _sortFilter.GroupField;
        set => _sortFilter.GroupField = value;
    }
    public ObservableCollection<FileGroup> Groups => _sortFilter.Groups;
    public bool HideSystemFiles
    {
        get => _sortFilter.HideSystemFiles;
        set => _sortFilter.HideSystemFiles = value;
    }
    public bool HideDotFiles
    {
        get => _sortFilter.HideDotFiles;
        set => _sortFilter.HideDotFiles = value;
    }
    public bool HideDotFolders
    {
        get => _sortFilter.HideDotFolders;
        set => _sortFilter.HideDotFolders = value;
    }

    // Pending select for auto-selection after navigation
    public string? PendingSelectFileName
    {
        get => _navigation.PendingSelectFileName;
        set => _navigation.PendingSelectFileName = value;
    }

    // Cut paths from FileOps
    public HashSet<string> CutPaths => _fileOps.CutPaths;

    // Public access for command palette providers
    public FileOpsViewModel FileOps => _fileOps;

    // Events triggered by command palette commands (consumed by MainWindow)
    public event Action? RequestBatchRename;
    public event Action? RequestRemoteConnection;
    public event Action? RequestShowTaskPanel;

    public void RaiseRequestBatchRename() => RaiseRequestBatchRename(CreateBatchRenameRequest());
    public void RaiseRequestRemoteConnection() => RequestRemoteConnection?.Invoke();
    public void RaiseRequestShowTaskPanel() => RequestShowTaskPanel?.Invoke();

    // Refresh helper for command palette actions that modify the directory
    public async Task RefreshAfterCreateAsync(string newName)
    {
        await RefreshAsync();
        PendingSelectFileName = newName;
    }

    public bool IsRestoringNavigation => ScrollBehaviorAfterLoad == ScrollMode.RestoreNavigation;
    public string? RestoredNavigationAnchorPath => _navigation.CurrentHistoryEntry?.SelectedEntryPath;
    public string? RestoredNavigationAnchorName => _navigation.CurrentHistoryEntry?.SelectedEntryName;
    public double? RestoredNavigationAnchorViewportY => _navigation.CurrentHistoryEntry?.SelectedEntryViewportY;
    public double? RestoredNavigationScrollOffsetY => _navigation.CurrentHistoryEntry?.SelectedEntryScrollOffsetY;
    private double? _capturedNavigationAnchorViewportY;
    private double? _capturedNavigationScrollOffsetY;

    public void SaveCurrentNavigationAnchor(double? viewportY, double? scrollOffsetY)
    {
        _capturedNavigationAnchorViewportY = viewportY;
        _capturedNavigationScrollOffsetY = scrollOffsetY;
    }

    private void CaptureCurrentNavigationViewState()
    {
        if (_navigation.CurrentHistoryEntry is { } history) history.Preferences = CaptureDirectoryPreferences();
        _capturedNavigationAnchorViewportY = null;
        _capturedNavigationScrollOffsetY = null;
        CaptureNavigationAnchorRequested?.Invoke();

        var selected = SelectedEntries.FirstOrDefault();
        _navigation.SaveCurrentHistorySelection(
            selected?.FullPath,
            selected?.Name,
            _capturedNavigationAnchorViewportY,
            _capturedNavigationScrollOffsetY);

        if (_navigation.IsSearchMode)
            _navigation.UpdateCurrentSearchResults(_sortFilter.RawEntries.ToArray());
    }

    private readonly ILocalizationService? _localizationService;

    private void OnInterfaceLanguageChanged()
    {
        if (_disposed) return;
        CloseContextMenu();
        ApplyInterfaceSidebarNames();
        var tags = SidebarTags.ToArray();
        SidebarTags.Clear();
        foreach (var tag in tags) SidebarTags.Add(tag);
        if (IsAiView)
            _navigation.UpdateBreadcrumbsForAi(AiPathHelper.GetModeName(_ai.AiViewMode), AiPathHelper.GetTopLevelPath(_ai.AiViewMode), _ai.CurrentAiContextLabel);
        else _navigation.UpdateBreadcrumbs();
        OnPropertyChanged(nameof(CurrentLocationTitle));
        OnPropertyChanged(nameof(CurrentTag));
        OnPropertyChanged(nameof(StatusSummaryText));
        OnPropertyChanged(nameof(DeleteSelectionDescription));
        foreach (var entry in Entries) entry.RefreshLocalizedText();
        RefreshLocationStatus();
    }

    public FileListViewModel(
        NavigationViewModel navigation,
        FileOpsViewModel fileOps,
        SearchViewModel search,
        ArchiveViewModel archive,
        AiViewModel ai,
        PinnedFoldersViewModel pinnedFolders,
        SortFilterViewModel sortFilter,
        IFileService fileService,
        IContextMenuService? contextMenuService = null,
        IMetadataService? metadataService = null,
        IThumbnailService? thumbnailService = null,
        IQuickLookService? quickLookService = null,
        INativeContextMenuService? nativeContextMenuService = null,
        IClipboardService? clipboardService = null,
        IApplicationLauncherService? launcherService = null,
        ISettingsService? settingsService = null,
        IArchiveService? archiveService = null,
        IDragDropBridge? dragDropBridge = null,
        IDirectoryChangeNotifier? directoryChangeNotifier = null,
        ILoggerFactory? loggerFactory = null,
        IGitStatusService? gitStatusService = null,
        IDisplayNameService? displayNameService = null,
        IVolumeMonitorService? volumeMonitorService = null,
        IRemoteConnectionService? remoteConnectionService = null,
        IRemoteFileService? sftpFileService = null,
        IRemoteFileEditService? remoteFileEditService = null,
        IOpenWithAppService? openWithAppService = null,
        IFileTagService? fileTagService = null,
        MacExplorer.Services.Plugins.PluginManager? pluginManager = null,
        IBackgroundTaskManager? conversionTaskManager = null,
        MacExplorer.Copilot.IAppCapabilityRegistry? appCapabilities = null,
        ILocalSendService? localSendService = null,
        ILocalizationService? localizationService = null,
        IAirDropService? airDropService = null,
        Func<MacExplorer.Copilot.IAppCapabilityRegistry>? appCapabilitiesFactory = null,
        IGitWorkspaceService? gitWorkspaceService = null)
    {
        _memoryLifetime = MemoryDiagnostics.Track(this, DiagnosticObjectKind.FileList, navigation.DiagnosticId);
        _localizationService = localizationService ?? LocalizationService.Current;
        if (_localizationService != null) _localizationService.LanguageChanged += OnInterfaceLanguageChanged;
        _navigation = navigation;
        _fileOps = fileOps;
        _search = search;
        _archive = archive;
        _ai = ai;
        _archive.TaskOriginId = TaskOriginId;
        _fileOps.TaskOriginId = TaskOriginId;
        _ai.TaskOriginId = TaskOriginId;
        _pinnedFolders = pinnedFolders;
        _sortFilter = sortFilter;
        _fileService = fileService;
        _contextMenuService = contextMenuService;
        _metadataService = metadataService;
        _thumbnailService = thumbnailService;
        if (thumbnailService != null) _folderPhotoCoverService = new FolderPhotoCoverService(thumbnailService);
        _quickLookService = quickLookService;
        _nativeContextMenuService = nativeContextMenuService;
        _clipboardService = clipboardService;
        _launcherService = launcherService;
        _settingsService = settingsService;
        if (_settingsService != null) _settingsService.SettingChanged += OnSettingsChanged;
        _archiveService = archiveService;
        _dragDropBridge = dragDropBridge;
        _directoryChangeNotifier = directoryChangeNotifier;
        _logger = loggerFactory?.CreateLogger<FileListViewModel>();
        _gitStatusService = gitStatusService;
        if (_gitStatusService != null) _gitStatusService.RepositoryChanged += OnGitRepositoryChanged;
        _gitWorkspaceService = gitWorkspaceService;
        SubscribeGitWorkspace();
        SubscribePluginContributions();
        _displayNameService = displayNameService;
        _volumeMonitorService = volumeMonitorService;
        _remoteConnectionService = remoteConnectionService;
        _sftpFileService = sftpFileService;
        _remoteFileEditService = remoteFileEditService;
        _openWithAppService = openWithAppService;
        _fileTagService = fileTagService;
        _pluginManager = pluginManager;
        if (_pluginManager != null) _pluginManager.Changed += OnPluginsChanged;
        _conversionTaskManager = conversionTaskManager;
        _appCapabilities = appCapabilities;
        _appCapabilitiesFactory = appCapabilitiesFactory;
        _localSendService = localSendService;
        _airDropService = airDropService;
        _columnLayoutService = new FileListColumnLayoutService(settingsService);

        // Initialize sidebar names with cheap defaults. macOS localized names are
        // resolved in the background so process launches do not block first paint.
        var home = _fileService.HomeDirectory;
        InitializeSidebarDisplayNames(home);

        // Wire up RenameRequested event from FileOps
        _fileOps.RequestRename += OnFileOpsRenameRequested;

        // Keep a HashSet mirror of SelectedEntries for O(1) lookups during render
        SelectedEntries.CollectionChanged += OnSelectedEntriesCollectionChanged;
        Entries.CollectionChanged += OnEntriesCollectionChanged;

        // Wire up PropertyChanged events from sub-viewmodels to forward notifications
        _navigation.PropertyChanged += OnNavigationPropertyChanged;
        _ai.PropertyChanged += OnAiPropertyChanged;
        _archive.PropertyChanged += OnArchivePropertyChanged;
        _pinnedFolders.PropertyChanged += OnPinnedFoldersPropertyChanged;
        _sortFilter.PropertyChanged += OnSortFilterPropertyChanged;
        _fileOps.PropertyChanged += OnFileOpsPropertyChanged;
        if (_fileTagService != null)
        {
            _fileTagService.TagsChanged += OnTagsChanged;
            _fileTagService.TagRenamed += OnTagRenamed;
        }

        // Restore without invoking the setters that persist user changes.
        if (_settingsService != null)
        {
            _isPreviewPaneVisible = _settingsService.Get(PreviewPaneVisibleSettingKey, false);
            _isMetadataPanelVisible = _settingsService.Get(MetadataPanelVisibleSettingKey, false);
            _isInfoPanelVisible = _settingsService.Get("IsInfoPanelVisible", false);
        }

        // Seed sidebar tags and volumes immediately from the lightweight startup snapshot (zero disk/WNet I/O).
        SeedSidebarFromStartupSnapshot();

        // Build sidebar items with localized names
        _sidebarFavorites = BuildSidebarFavorites();
        _sidebarLocations = BuildSidebarLocations();
        _sidebarAiItems = BuildSidebarAiItems();

        // Load sidebar visibility settings
        LoadSidebarVisibility();

        // Load collapse states from settings
        _isFavoritesCollapsed = _settingsService?.Get("sidebar_favorites_collapsed", false) ?? false;
        _isRecentFilesCollapsed = _settingsService?.Get(SidebarRecentFilesCollapsedSettingKey, false) ?? false;
        _isLocationsCollapsed = _settingsService?.Get("sidebar_locations_collapsed", false) ?? false;
        _isMountsCollapsed = _settingsService?.Get("sidebar_mounts_collapsed", false) ?? false;
        _isPluginsCollapsed = _settingsService?.Get("sidebar_plugins_collapsed", false) ?? false;
        _isAiCollapsed = _settingsService?.Get("sidebar_ai_collapsed", true) ?? true;
        _isTagsCollapsed = _settingsService?.Get("sidebar_tags_collapsed", false) ?? false;
        LoadSidebarSectionOrder();
        LoadSidebarItemOrdersAndFilters();
        SubscribeRecentFilesHistory();
        SubscribeCloudDrive();

        // Populate system root immediately without blocking the UI thread on DeviceIoControl or WNet.
        RefreshLocalDiskTreeItems();
        if (_volumeMonitorService != null)
        {
            _volumeMonitorService.VolumesChanged += OnVolumesChanged;
            if (!OperatingSystem.IsWindows() || RuntimePaths.TestRoot != null)
            {
                RefreshExternalVolumes();
                MacExplorer.Services.Impl.StartupProfiler.Mark("sidebar_volumes_ready", once: true);
            }
        }
        else
        {
            MacExplorer.Services.Impl.StartupProfiler.Mark("sidebar_volumes_ready", once: true);
        }

        RefreshLocationStatus();
        // Hidden tabs still own their directory contents and must receive move/delete updates.
        _directoryChangeNotifier?.Subscribe(this);
        MacExplorer.Services.Impl.StartupProfiler.Mark("filelist_vm_created", once: true);
    }

    internal void UseStartupSnapshot(StartupSnapshotService? startupSnapshot)
    {
        _startupSnapshot = startupSnapshot;
        _pinnedFolders.UseStartupSnapshot(startupSnapshot);
        SeedSidebarFromStartupSnapshot();
        if (_volumeMonitorService != null && OperatingSystem.IsWindows() && RuntimePaths.TestRoot == null)
            _ = RefreshStartupVolumesAsync(_startupSidebarCts.Token);
        _ = LoadSidebarDataDeferredAsync(_startupSidebarCts.Token);
    }

    internal void UseLazyColdServices(
        Func<IRemoteConnectionService?>? remoteConnectionServiceFactory = null,
        Func<IRemoteFileService?>? sftpFileServiceFactory = null,
        Func<IRemoteFileEditService?>? remoteFileEditServiceFactory = null,
        Func<IOpenWithAppService?>? openWithAppServiceFactory = null,
        Func<ILocalSendService?>? localSendServiceFactory = null)
    {
        _remoteConnectionServiceFactory = remoteConnectionServiceFactory;
        _sftpFileServiceFactory = sftpFileServiceFactory;
        _remoteFileEditServiceFactory = remoteFileEditServiceFactory;
        _openWithAppServiceFactory = openWithAppServiceFactory;
        _localSendServiceFactory = localSendServiceFactory;
    }

    internal bool HasResolvedOpenWithService => _openWithAppService != null;
    internal bool HasResolvedLocalSendService => _localSendService != null;
    internal bool HasResolvedRemoteEditService => _remoteFileEditService != null;

    internal void UseColumnLayoutService(FileListColumnLayoutService columnLayoutService)
    {
        _columnLayoutService = columnLayoutService;
    }

    partial void OnEntriesChanging(ObservableCollection<FileSystemEntry> value)
    {
        Entries.CollectionChanged -= OnEntriesCollectionChanged;
    }

    partial void OnEntriesChanged(ObservableCollection<FileSystemEntry> value)
    {
        value.CollectionChanged += OnEntriesCollectionChanged;
        OnPropertyChanged(nameof(StatusSummaryText));
        RebuildTreeRows();
        SyncRootColumnFromEntries();
    }

    partial void OnStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasStatusMessage));
    }

    private void OnEntriesCollectionChanged(
        object? sender,
        System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(StatusSummaryText));
        RebuildTreeRows();
        SyncRootColumnFromEntries();
    }

    private int _locationStatusGeneration;
    private Task<IReadOnlyList<DriveSpaceSnapshot>>? _driveSpaceTask;
    private string? _driveSpacePath;
    private static readonly object DriveEnumerationGate = new();

    private void RefreshLocationStatus()
    {
        var generation = ++_locationStatusGeneration;
        if (_navigation.IsRemoteView && !string.IsNullOrWhiteSpace(_navigation.CurrentRemoteServerId))
        {
            var serverId = _navigation.CurrentRemoteServerId;
            var server = RemoteConnections?.GetSavedServers()
                .FirstOrDefault(candidate => string.Equals(candidate.Id, serverId, StringComparison.Ordinal));
            var connected = RemoteConnections?.IsConnected(serverId) == true;
            var displayName = string.IsNullOrWhiteSpace(server?.DisplayName) ? serverId : server.DisplayName;
            var status = FileListStatusFormatter.GetRemoteLocationStatus(displayName, connected);

            SetLocationRemoteServer(server);
            IsRemoteLocation = true;
            IsRemoteLocationConnected = connected;
            LocationStatusText = status.Text;
            LocationStatusTooltip = status.Tooltip;
            return;
        }

        SetLocationRemoteServer(null);
        IsRemoteLocation = false;
        IsRemoteLocationConnected = false;

        if (_navigation.IsHomePage
            || _navigation.IsAiView
            || _navigation.IsArchiveView
            || IsTagView
            || string.IsNullOrWhiteSpace(_navigation.CurrentPath)
            || VirtualPath.IsRemotePath(_navigation.CurrentPath)
            || AiPathHelper.IsAiPath(_navigation.CurrentPath)
            || TagPathHelper.IsTagPath(_navigation.CurrentPath)
            || ArchivePathHelper.IsArchivePath(_navigation.CurrentPath))
        {
            ClearLocationStatus();
            return;
        }

        _ = RefreshLocalLocationStatusAsync(_navigation.CurrentPath, generation);
    }

    private async Task RefreshLocalLocationStatusAsync(string path, int generation)
    {
        var dispatcher = Dispatcher.UIThread;
        LocationStatus? status = null;
        try
        {
            if (_driveSpaceTask == null || _driveSpaceTask.IsCompleted || _driveSpacePath != path)
            {
                _driveSpacePath = path;
                _driveSpaceTask = Task.Run(() => GetDriveSpaceSnapshots(path));
            }
            status = FileListStatusFormatter.GetLocalLocationStatus(path, await _driveSpaceTask);
        }
        catch { }
        if (_disposed || generation != _locationStatusGeneration) return;
        await dispatcher.InvokeAsync(() =>
        {
            if (_disposed || generation != _locationStatusGeneration) return;
            if (status is { } value)
            {
                LocationStatusText = value.Text;
                LocationStatusTooltip = value.Tooltip;
            }
            else
            {
                ClearLocationStatus();
            }
        });
    }

    private void SetLocationRemoteServer(RemoteServerInfo? server)
    {
        if (ReferenceEquals(_locationRemoteServer, server))
            return;

        if (_locationRemoteServer != null)
            _locationRemoteServer.PropertyChanged -= OnLocationRemoteServerPropertyChanged;

        _locationRemoteServer = server;
        if (_locationRemoteServer != null)
            _locationRemoteServer.PropertyChanged += OnLocationRemoteServerPropertyChanged;
    }

    private void OnLocationRemoteServerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RemoteServerInfo.IsConnected))
            return;

        if (Dispatcher.UIThread.CheckAccess())
            RefreshLocationStatus();
        else
            Dispatcher.UIThread.Post(RefreshLocationStatus);
    }

    private static IReadOnlyList<DriveSpaceSnapshot> GetDriveSpaceSnapshots(string path)
    {
        if (OperatingSystem.IsMacOS() && Platforms.MacOS.MacSandboxNative.TryGetVolumeSpace(
                path, out var available, out var freeSpace, out var total))
            return [new DriveSpaceSnapshot(path, freeSpace, total, available)];

        var snapshots = new List<DriveSpaceSnapshot>();
        DriveInfo[] drives;
        try
        {
            // macOS mount enumeration uses a shared native buffer across file-list instances.
            lock (DriveEnumerationGate) drives = DriveInfo.GetDrives();
        }
        catch
        {
            return snapshots;
        }

        foreach (var drive in drives)
        {
            try
            {
                if (!drive.IsReady)
                    continue;

                snapshots.Add(new DriveSpaceSnapshot(
                    drive.RootDirectory.FullName,
                    drive.AvailableFreeSpace,
                    drive.TotalSize));
            }
            catch
            {
                // A volume can disappear while DriveInfo is being queried.
            }
        }

        return snapshots;
    }

    private void ClearLocationStatus()
    {
        LocationStatusText = string.Empty;
        LocationStatusTooltip = string.Empty;
    }

    private void InitializeSidebarDisplayNames(string home)
    {
        UserName = Path.GetFileName(home);
        DesktopName = "桌面";
        DocumentsName = "文稿";
        DownloadsName = "下载";
        PicturesName = "图片";
        MusicName = "音乐";
        ApplicationsName = "应用程序";
        VolumeName = OperatingSystem.IsWindows()
            ? Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\")
            : "Macintosh HD";
        TrashName = OperatingSystem.IsWindows() ? "回收站" : "废纸篓";
        if (OperatingSystem.IsWindows())
            ShowSidebarApplications = false;

        ApplyInterfaceSidebarNames();
        if (_displayNameService != null)
            _ = LoadLocalizedSidebarDisplayNamesAsync(home, _displayNameService);
    }

    private StartupSnapshotService? _startupSnapshot;

    private void SeedSidebarFromStartupSnapshot()
    {
        if (_startupSnapshot?.GetSnapshot() is not { } snapshot)
            return;

        if (snapshot.LocalVolumes.Length > 0 && LocalVolumes.Count == 0)
        {
            foreach (var vol in snapshot.LocalVolumes)
                LocalVolumes.Add(vol);
            RefreshLocalDiskTreeItems();
        }
        if (snapshot.ExternalVolumes.Length > 0 && ExternalVolumes.Count == 0)
        {
            foreach (var vol in snapshot.ExternalVolumes)
                ExternalVolumes.Add(vol);
        }
        if (snapshot.SidebarTags.Length > 0)
        {
            ReplaceSidebarTags(snapshot.SidebarTags);
        }
    }

    private async Task RefreshStartupVolumesAsync(CancellationToken cancellationToken)
    {
        if (_volumeMonitorService == null || _disposed) return;
        try
        {
            await _volumeMonitorService.RefreshStartupVolumesAsync((local, external) =>
            {
                if (cancellationToken.IsCancellationRequested || _disposed) return;
                var localArr = local as VolumeInfo[] ?? local.ToArray();
                var externalArr = external as VolumeInfo[] ?? external.ToArray();
                Dispatcher.UIThread.Post(() =>
                {
                    if (cancellationToken.IsCancellationRequested || _disposed) return;
                    ApplyVolumeSnapshot(localArr, externalArr);
                    MacExplorer.Services.Impl.StartupProfiler.Mark("sidebar_volumes_ready", once: true);
                });
                _startupSnapshot?.Update(current => current with
                {
                    LocalVolumes = localArr,
                    ExternalVolumes = externalArr
                });
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to refresh startup volumes");
        }
    }

    private void ApplyVolumeSnapshot(IReadOnlyList<VolumeInfo> nextLocal, IReadOnlyList<VolumeInfo> nextExternal)
    {
        var changed = false;
        if (!VolumesEqual(LocalVolumes, nextLocal))
        {
            LocalVolumes.Clear();
            foreach (var vol in nextLocal)
                LocalVolumes.Add(vol);
            changed = true;
        }
        if (!VolumesEqual(ExternalVolumes, nextExternal))
        {
            ExternalVolumes.Clear();
            foreach (var vol in nextExternal)
                ExternalVolumes.Add(vol);
            changed = true;
        }
        if (!changed) return;
        RefreshLocalDiskTreeItems();
        _sidebarLocations = BuildSidebarLocations();
        OnPropertyChanged(nameof(SidebarLocations));
        OnPropertyChanged(nameof(ShowAdditionalLocalVolumes));
        OnPropertyChanged(nameof(VisibleSidebarLocationsCount));
        OnPropertyChanged(nameof(ShowSidebarLocationsSection));
        OnPropertyChanged(nameof(CurrentLocationIcon));
    }

    private static bool VolumesEqual(IReadOnlyList<VolumeInfo> current, IReadOnlyList<VolumeInfo> next)
    {
        if (current.Count != next.Count) return false;
        for (var i = 0; i < current.Count; i++)
        {
            var a = current[i];
            var b = next[i];
            if (!string.Equals(a.Path, b.Path, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal)
                || a.IsExternal != b.IsExternal
                || a.IsNetwork != b.IsNetwork
                || a.IsRemovable != b.IsRemovable)
                return false;
        }
        return true;
    }

    private async Task LoadSidebarDataDeferredAsync(CancellationToken cancellationToken)
    {
        try
        {
            var pinsTask = Task.Run(async () =>
            {
                if (cancellationToken.IsCancellationRequested || _disposed) return;
                await _pinnedFolders.LoadPinnedFoldersAsync().ConfigureAwait(false);
            }, cancellationToken);
            var tagsTask = Task.Run(async () =>
            {
                if (cancellationToken.IsCancellationRequested || _disposed) return;
                await LoadSidebarTagsAsync(cancellationToken).ConfigureAwait(false);
            }, cancellationToken);
            await Task.WhenAll(pinsTask, tagsTask).ConfigureAwait(false);
            MacExplorer.Services.Impl.StartupProfiler.Mark("sidebar_pins_tags_ready", once: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to load sidebar data during startup");
        }
    }

    private async Task LoadSidebarTagsAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<FileTag> tags;
        if (_fileTagService == null)
        {
            tags = FileTagCatalog.FinderColors;
        }
        else
        {
            try
            {
                tags = await _fileTagService.GetSidebarTagsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "Failed to load sidebar tags");
                tags = FileTagCatalog.FinderColors;
            }
        }

        var snapshot = tags as FileTag[] ?? tags.ToArray();
        _startupSnapshot?.Update(current => current with { SidebarTags = snapshot });
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!_disposed) ReplaceSidebarTags(snapshot);
        }
        else
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_disposed) ReplaceSidebarTags(snapshot);
            });
        }
    }

    private void ReplaceSidebarTags(IEnumerable<FileTag> tags)
    {
        var snapshot = tags.ToArray();
        if (SidebarTags.SequenceEqual(snapshot)) return;
        SidebarTags.Clear();
        foreach (var tag in snapshot)
            SidebarTags.Add(tag);
        _navigation.SetTagDefinitions(snapshot);
        OnPropertyChanged(nameof(CurrentTag));
        OnPropertyChanged(nameof(SidebarTags));
    }

    private int _tagsRefreshVersion;
    private int _tagsRefreshQueued;
    private bool _workspaceVisible = true;
    private bool _tagDirectoryRefreshPending;
    private Task? _tagContentsRefreshTask;
    private string? _tagContentsRefreshPath;
    private int _tagContentsRefreshVersion = -1;

    private Task RefreshTagContentsAsync()
    {
        if (!_workspaceVisible) { _tagDirectoryRefreshPending = true; return Task.CompletedTask; }
        return HandleTagNavigationAsync(CurrentPath, false);
    }

    private async Task RefreshTagContentsCoreAsync(string path, bool recordHistory)
    {
        int version;
        do
        {
            if (_disposed) return;
            version = Volatile.Read(ref _tagsRefreshVersion);
            await LoadTagContentsAsync(path, recordHistory);
            if (CurrentPath == path && _tagContentsRefreshPath == path)
                _tagContentsRefreshVersion = version;
            recordHistory = false;
        } while (IsTagView && CurrentPath == path && _workspaceVisible && !_directoryNotificationsPaused
            && version != Volatile.Read(ref _tagsRefreshVersion));
    }

    internal void SetWorkspaceVisible(bool visible)
    {
        var changed = _workspaceVisible != visible;
        if (_workspaceVisible != visible)
            MemoryDiagnostics.Operation(DiagnosticAction.WorkspaceVisibility, DiagnosticId, visible: visible);
        _workspaceVisible = visible;
        if (!visible) CancelDocumentIndex();
        else if (changed) ResumeDocumentIndex();
        if (!visible || !_tagDirectoryRefreshPending) return;
        _tagDirectoryRefreshPending = false;
        if (!_disposed && IsTagView && !_directoryNotificationsPaused) _ = RefreshTagContentsAsync();
    }

    private void OnTagsChanged(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _tagsRefreshVersion);
        ScheduleTagsRefresh();
    }

    private void ScheduleTagsRefresh()
    {
        if (Interlocked.Exchange(ref _tagsRefreshQueued, 1) != 0) return;
        Dispatcher.UIThread.Post(async () =>
        {
            var version = Volatile.Read(ref _tagsRefreshVersion);
            try
            {
                if (_disposed) return;
                await LoadSidebarTagsAsync();
                if (IsTagView && !_directoryNotificationsPaused)
                {
                    if (_workspaceVisible)
                    {
                        if (_tagContentsRefreshVersion != Volatile.Read(ref _tagsRefreshVersion))
                            await RefreshTagContentsAsync();
                    }
                    else _tagDirectoryRefreshPending = true;
                }
            }
            finally
            {
                Volatile.Write(ref _tagsRefreshQueued, 0);
                if (!_disposed && version != Volatile.Read(ref _tagsRefreshVersion)) ScheduleTagsRefresh();
            }
        }, DispatcherPriority.Background);
    }

    private async Task LoadLocalizedSidebarDisplayNamesAsync(string home, IDisplayNameService displayNameService)
    {
        try
        {
            var token = _startupSidebarCts.Token;
            if (RuntimePaths.TestRoot == null && displayNameService is Platforms.MacCatalyst.Services.MacDisplayNameService)
                await Task.Delay(500, token).ConfigureAwait(false);

            var names = await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var trashPath = _fileService.TrashDirectory;
                var trashFallback = OperatingSystem.IsWindows() ? "回收站" : "废纸篓";
                var trashDisplayName = displayNameService.GetDisplayName(trashPath);
                if (string.IsNullOrEmpty(trashDisplayName) || trashDisplayName.StartsWith(".", StringComparison.Ordinal))
                    trashDisplayName = trashFallback;

                var desktopPath = Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Desktop");
                var documentsPath = Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Documents");
                var downloadsPath = Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Downloads");
                var picturesPath = Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Pictures");
                var musicPath = Platforms.Abstractions.PlatformPath.GetUserFolder(home, "Music");
                var rootPath = _fileService.RootDirectory;
                var rootFallback = OperatingSystem.IsWindows()
                    ? Platforms.Abstractions.PlatformPath.FormatWindowsDriveName(rootPath)
                    : "Macintosh HD";

                return new SidebarDisplayNames(
                    ValueOrFallback(displayNameService.GetUserName(), Path.GetFileName(home)),
                    LocalizedOrFallback(displayNameService.GetDisplayName(desktopPath), "桌面", desktopPath),
                    LocalizedOrFallback(displayNameService.GetDisplayName(documentsPath), "文稿", documentsPath),
                    LocalizedOrFallback(displayNameService.GetDisplayName(downloadsPath), "下载", downloadsPath),
                    LocalizedOrFallback(displayNameService.GetDisplayName(picturesPath), "图片", picturesPath),
                    LocalizedOrFallback(displayNameService.GetDisplayName(musicPath), "音乐", musicPath),
                    OperatingSystem.IsWindows() ? "应用程序" : LocalizedOrFallback(displayNameService.GetDisplayName("/Applications"), "应用程序", "/Applications"),
                    ValueOrFallback(displayNameService.GetDisplayName(rootPath), rootFallback),
                    ValueOrFallback(trashDisplayName, trashFallback));
            });

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed) return;
                ApplySidebarDisplayNames(names);
                ApplyInterfaceSidebarNames();
            });
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Failed to load localized sidebar display names");
        }
    }

    private static string ValueOrFallback(string? value, string fallback)
        => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string LocalizedOrFallback(string? value, string fallback, string path)
    {
        if (string.IsNullOrWhiteSpace(value))
            return fallback;
        var fileName = Path.GetFileName(path);
        return string.Equals(value, fileName, StringComparison.Ordinal) ? fallback : value;
    }

    private void ApplySidebarDisplayNames(SidebarDisplayNames names)
    {
        var favoritesChanged = false;
        var locationsChanged = false;
        if (UserName != names.UserName) { UserName = names.UserName; favoritesChanged = true; OnPropertyChanged(nameof(UserName)); }
        if (DesktopName != names.DesktopName) { DesktopName = names.DesktopName; favoritesChanged = true; OnPropertyChanged(nameof(DesktopName)); }
        if (DocumentsName != names.DocumentsName) { DocumentsName = names.DocumentsName; favoritesChanged = true; OnPropertyChanged(nameof(DocumentsName)); }
        if (DownloadsName != names.DownloadsName) { DownloadsName = names.DownloadsName; favoritesChanged = true; OnPropertyChanged(nameof(DownloadsName)); }
        if (PicturesName != names.PicturesName) { PicturesName = names.PicturesName; favoritesChanged = true; OnPropertyChanged(nameof(PicturesName)); }
        if (MusicName != names.MusicName) { MusicName = names.MusicName; favoritesChanged = true; OnPropertyChanged(nameof(MusicName)); }
        if (ApplicationsName != names.ApplicationsName) { ApplicationsName = names.ApplicationsName; locationsChanged = true; OnPropertyChanged(nameof(ApplicationsName)); }
        if (VolumeName != names.VolumeName) { VolumeName = names.VolumeName; locationsChanged = true; OnPropertyChanged(nameof(VolumeName)); }
        if (TrashName != names.TrashName) { TrashName = names.TrashName; locationsChanged = true; OnPropertyChanged(nameof(TrashName)); }

        if (favoritesChanged)
        {
            _sidebarFavorites = BuildSidebarFavorites();
            OnPropertyChanged(nameof(SidebarFavorites));
        }
        if (locationsChanged)
        {
            RefreshLocalDiskTreeItems();
            _sidebarLocations = BuildSidebarLocations();
            OnPropertyChanged(nameof(SidebarLocations));
        }
    }

    private void ApplyInterfaceSidebarNames()
    {
        var trashLabel = OperatingSystem.IsWindows()
            ? "回收站"
            : MacExplorer.Services.Impl.LocalizationText.Get("废纸篓");
        ApplySidebarDisplayNames(new SidebarDisplayNames(UserName,
            MacExplorer.Services.Impl.LocalizationText.Get("桌面"), MacExplorer.Services.Impl.LocalizationText.Get("文稿"), MacExplorer.Services.Impl.LocalizationText.Get("下载"),
            MacExplorer.Services.Impl.LocalizationText.Get("图片"), MacExplorer.Services.Impl.LocalizationText.Get("音乐"), MacExplorer.Services.Impl.LocalizationText.Get("应用程序"), VolumeName,
            trashLabel));
        OnPropertyChanged(nameof(LocationsSectionTitle));
    }

    private sealed record SidebarDisplayNames(
        string UserName,
        string DesktopName,
        string DocumentsName,
        string DownloadsName,
        string PicturesName,
        string MusicName,
        string ApplicationsName,
        string VolumeName,
        string TrashName);

    private void OnFileOpsRenameRequested(FileSystemEntry entry)
    {
        if (ShouldBlockCloudAction(entry, CloudFileAction.Rename)) return;
        RenameRequested?.Invoke(entry);
    }

    private void OnNavigationPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(NavigationViewModel.CurrentPath) or nameof(NavigationViewModel.IsHomePage)
            or nameof(NavigationViewModel.IsSearchMode))
            MemoryDiagnostics.Operation(DiagnosticAction.LocationChanged, DiagnosticId, _navigation.DiagnosticId);
        // Forward property change notifications for properties that are delegated to _navigation
        if (e.PropertyName is nameof(NavigationViewModel.IsHomePage)
            or nameof(NavigationViewModel.CurrentPath)
            or nameof(NavigationViewModel.CanGoBack)
            or nameof(NavigationViewModel.CanGoForward)
            or nameof(NavigationViewModel.IsArchiveView)
            or nameof(NavigationViewModel.IsAiView)
            or nameof(NavigationViewModel.IsRemoteView)
            or nameof(NavigationViewModel.IsSmbHostView)
            or nameof(NavigationViewModel.CurrentRemoteServerId)
            or nameof(NavigationViewModel.IsSearchMode)
            or nameof(NavigationViewModel.SearchQuery)
            or nameof(NavigationViewModel.Breadcrumbs))
        {
            OnPropertyChanged(e.PropertyName);
        }

        if (e.PropertyName == nameof(NavigationViewModel.CurrentPath)
            || (e.PropertyName == nameof(NavigationViewModel.IsSearchMode) && IsSearchMode))
            _pendingPastedPaths = null;

        if (e.PropertyName == nameof(NavigationViewModel.IsSearchMode))
        {
            if (IsSearchMode)
            {
                _searchMemoryLease ??= App.Services?.GetService<Services.Search.SearchMemoryCoordinator>()
                    ?.AcquireSession(string.IsNullOrWhiteSpace(SearchScopePath) ? CurrentPath : SearchScopePath, prewarm: true);
            }
            else
            {
                _searchMemoryLease?.Dispose();
                _searchMemoryLease = null;
            }
        }

        if (e.PropertyName == nameof(NavigationViewModel.CurrentPath))
        {
            SetWritableZipRevision(null);
            OnPropertyChanged(nameof(CanModifyArchive));
            OnPropertyChanged(nameof(CanCreateItems));
            OnPropertyChanged(nameof(IsNetworkPage));
            OnPropertyChanged(nameof(IsDiskManagementPage));
            OnPropertyChanged(nameof(IsGitWorkspacePage));
            OnPropertyChanged(nameof(IsSettingsPage));
            OnPropertyChanged(nameof(IsPluginPage));
            OnPropertyChanged(nameof(IsAiTextSearchPage));
            OnPropertyChanged(nameof(IsCustomWorkspacePage));
            OnTreeLocationChanged();
            OnColumnLocationChanged();
            _restoredPreferencePath = null;
            if (!IsPreferenceDirectory(CurrentPath))
                ResetColumnLayoutForNonDirectoryView();
            _restoringDirectoryPreferences = true;
            try { ClearFileListFilters(); } finally { _restoringDirectoryPreferences = false; }
            StatusText = string.Empty;
            ReadErrorMessage = string.Empty;
            OnPropertyChanged(nameof(IsTagView));
            OnPropertyChanged(nameof(CurrentTag));
            OnPropertyChanged(nameof(DeleteSelectionDescription));
        }

        if (e.PropertyName is nameof(NavigationViewModel.IsHomePage) or nameof(NavigationViewModel.IsAiView))
        {
            OnPropertyChanged(nameof(IsAiTextSearchPage));
            OnPropertyChanged(nameof(IsCustomWorkspacePage));
        }

        if (e.PropertyName is nameof(NavigationViewModel.CurrentPath)
            or nameof(NavigationViewModel.IsHomePage)
            or nameof(NavigationViewModel.Breadcrumbs))
        {
            OnPropertyChanged(nameof(CurrentLocationTitle));
        }

        if (e.PropertyName is nameof(NavigationViewModel.CurrentPath)
            or nameof(NavigationViewModel.IsHomePage)
            or nameof(NavigationViewModel.IsSearchMode))
        {
            OnPropertyChanged(nameof(CurrentLocationIcon));
        }

        if (e.PropertyName is nameof(NavigationViewModel.CurrentPath)
            or nameof(NavigationViewModel.IsHomePage)
            or nameof(NavigationViewModel.IsArchiveView)
            or nameof(NavigationViewModel.IsAiView)
            or nameof(NavigationViewModel.IsRemoteView)
            or nameof(NavigationViewModel.IsSmbHostView)
            or nameof(NavigationViewModel.CurrentRemoteServerId))
        {
            RefreshLocationStatus();
            RebuildTreeRows();
            SyncRootColumnFromEntries();
        }
    }

    private void OnAiPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AiViewModel.IsAiAnalysisEnabled))
        {
            if (IsAiAnalysisEnabled) ResumeDocumentIndex(); else CancelDocumentIndex();
        }
        if (e.PropertyName is nameof(AiViewModel.AiViewMode)
            or nameof(AiViewModel.CurrentFaceClusterId)
            or nameof(AiViewModel.CurrentAiContextLabel)
            or nameof(AiViewModel.CurrentTextSearchQuery)
            or nameof(AiViewModel.IsAiAnalysisEnabled)
            or nameof(AiViewModel.FaceClusters)
            or nameof(AiViewModel.AiCategories)
            or nameof(AiViewModel.TextTokens))
        {
            OnPropertyChanged(e.PropertyName);
            if (e.PropertyName == nameof(AiViewModel.AiViewMode))
            {
                OnPropertyChanged(nameof(IsAiTextSearchPage));
                OnPropertyChanged(nameof(IsCustomWorkspacePage));
            }
        }
    }

    private void OnArchivePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ArchiveViewModel.IsCompressDialogVisible)
            or nameof(ArchiveViewModel.PendingCompressOptions))
        {
            OnPropertyChanged(e.PropertyName);
        }
    }

    private void OnPinnedFoldersPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PinnedFoldersViewModel.LoadError) && _pinnedFolders.LoadError != null)
            StatusText = _pinnedFolders.LoadError;
        if (e.PropertyName is nameof(PinnedFoldersViewModel.PinnedFolders)
            or nameof(PinnedFoldersViewModel.AllPinnedFolders) or nameof(PinnedFoldersViewModel.CustomGroups))
        {
            OnPropertyChanged(e.PropertyName);
            if (e.PropertyName == nameof(PinnedFoldersViewModel.PinnedFolders))
            {
                OnPropertyChanged(nameof(VisibleSidebarFavoritesCount));
                OnPropertyChanged(nameof(ShowSidebarFavoritesSection));
            }
        }
    }

    private void OnSortFilterPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_restoringDirectoryPreferences) { OnPropertyChanged(e.PropertyName); return; }
        if (e.PropertyName is nameof(SortFilterViewModel.ViewMode) or nameof(SortFilterViewModel.GroupField)
            or nameof(SortFilterViewModel.SortField) or nameof(SortFilterViewModel.SortAscending)
            or nameof(SortFilterViewModel.SortPriority))
        {
            if (!TrySyncGlobalDirectoryDefault(e.PropertyName))
                SaveDirectoryPreferences();
        }
        if (e.PropertyName == nameof(SortFilterViewModel.ViewMode))
            MemoryDiagnostics.Operation(DiagnosticAction.ViewMode, DiagnosticId, mode: (int)ViewMode);
        if (e.PropertyName == nameof(SortFilterViewModel.ColumnFilters))
        {
            BeginTreeQueryChange();
            BeginColumnQueryChange();
            var selection = CaptureEntryLoadSelectionState();
            SnapshotApplying?.Invoke();
            _sortFilter.ApplySortAndGroup(sortedEntries => Entries = sortedEntries);
            var selected = GetSelectableEntries().Where(entry => selection.SelectedPaths.Contains(entry.FullPath)).ToArray();
            ReplaceSelection(selected, selected.FirstOrDefault(entry => entry.FullPath == selection.AnchorPath));
            SnapshotApplied?.Invoke();
            OnPropertyChanged(nameof(ColumnFilters));
            OnPropertyChanged(nameof(FileNameFilter));
            OnPropertyChanged(nameof(HasFileListFilters));
            _ = ReprojectTreeBranchesAsync();
            _ = ReprojectColumnsAsync();
        }

        if (e.PropertyName is nameof(SortFilterViewModel.ViewMode)
            or nameof(SortFilterViewModel.SortField)
            or nameof(SortFilterViewModel.SortAscending)
            or nameof(SortFilterViewModel.SortPriority)
            or nameof(SortFilterViewModel.GroupField)
            or nameof(SortFilterViewModel.Groups)
            or nameof(SortFilterViewModel.HideSystemFiles)
            or nameof(SortFilterViewModel.HideDotFiles)
            or nameof(SortFilterViewModel.HideDotFolders))
        {
            if (e.PropertyName == nameof(SortFilterViewModel.ViewMode))
            {
                OnTreeModeChanged();
                OnColumnModeChanged();
            }
            if (e.PropertyName == nameof(SortFilterViewModel.Groups)) RebuildTreeRows();
            OnPropertyChanged(e.PropertyName);
        }

        // Re-apply sort/group/filter when sort, group, or hide settings change
        if (!_isHibernated
            && e.PropertyName is nameof(SortFilterViewModel.SortField)
            or nameof(SortFilterViewModel.SortAscending)
            or nameof(SortFilterViewModel.SortPriority)
            or nameof(SortFilterViewModel.GroupField)
            or nameof(SortFilterViewModel.HideSystemFiles)
            or nameof(SortFilterViewModel.HideDotFiles)
            or nameof(SortFilterViewModel.HideDotFolders))
        {
            BeginTreeQueryChange();
            BeginColumnQueryChange();
            _sortFilter.ApplySortAndGroup(sortedEntries => Entries = sortedEntries);
            _ = ReprojectTreeBranchesAsync();
            _ = ReprojectColumnsAsync();
        }
    }

    private void OnFileOpsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileOpsViewModel.CutPaths))
        {
            OnPropertyChanged(nameof(CutPaths));
        }
    }

    // ── Refresh from notification ──

    public async Task RefreshFromNotification()
    {
        if (_disposed || _directoryNotificationsPaused || _isRefreshingFromNotification || IsDeliveryStaging) return;
        if (!IsArchiveView && !_navigation.NeedsRefreshFromNotification(IsArchiveView, IsAiView)) return;
        _isRefreshingFromNotification = true;
        try
        {
            ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            if (IsArchiveView)
                await RefreshAsync();
            else if (IsRemoteView)
                await RefreshRemoteDirectoryAsync();
            else
                await LoadDirectoryContentsAsync(forceRefresh: true);
        }
        finally { _isRefreshingFromNotification = false; }
    }

    // ── Navigation Commands ──

    [RelayCommand]
    public async Task NavigateToAsync(string path)
    {
        using var operation = MemoryDiagnostics.BeginOperation(DiagnosticAction.Navigate, DiagnosticId);
        try
        {
            await NavigateToCoreAsync(path);
            operation?.Complete(count: Entries.Count);
        }
        catch (OperationCanceledException) { operation?.Complete(DiagnosticOutcome.Cancelled); throw; }
        catch { operation?.Complete(DiagnosticOutcome.Failed); throw; }
    }

    private async Task NavigateToCoreAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (ViewMode == ViewMode.Column && !_forcingColumnRootNavigation && TryFocusExistingColumnPath(path)) return;
        if (!FeatureAccess.TryUse(FeatureAccess.ForPath(path))) return;
        if (IsBrowseOnly && !(path == FileDeliveryService.StagingPath && _deliveryStaging != null) && !TagPathHelper.IsTagPath(path) && !Path.IsPathFullyQualified(path)) return;

        if (path == FileDeliveryService.StagingPath && _deliveryStaging != null)
        {
            ExitHibernationForDirectAction();
            CaptureCurrentNavigationViewState();
            await LoadDeliveryStagingAsync(recordHistory: true);
            return;
        }

        if (DistributionChannel.IsAppStore && Path.IsPathFullyQualified(path))
        {
            path = DirectoryAccess.Current.ResolvePath(path);
            if (!DirectoryAccess.Current.CanAccess(path))
            {
                if (_topLevelWindow?.StorageProvider is not { } storage)
                { StatusText = MacExplorer.Services.Impl.LocalizationText.Get("此位置需要通过系统选择器授权。"); return; }
                var selected = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
                    { Title = MacExplorer.Services.Impl.LocalizationText.Get("选择文件夹以授权访问"), AllowMultiple = false });
                if (selected.Count == 0) return;
                path = selected[0].Path.LocalPath;
            }
        }
        ExitHibernationForDirectAction();
        CaptureCurrentNavigationViewState();
        if (_navigation.IsSearchMode)
            _search.Reset();

        if (VirtualPath.IsHomePath(path))
        {
            GoHome();
            return;
        }

        _navigation.RecordInitialHomeIfNeeded();

        if (path == VirtualPath.Disks)
        {
            if (IsAiView) { CancelDirectoryWork(); _ai.Reset(); }
            NavigateToDisks();
            return;
        }

        if (path == VirtualPath.Network)
        {
            if (IsAiView) { CancelDirectoryWork(); _ai.Reset(); }
            NavigateToNetwork();
            return;
        }

        if (path == VirtualPath.Git)
        {
            if (IsAiView) { CancelDirectoryWork(); _ai.Reset(); }
            NavigateToGitWorkspace();
            return;
        }

        if (path == VirtualPath.Settings)
        {
            if (IsAiView) { CancelDirectoryWork(); _ai.Reset(); }
            NavigateToSettings();
            return;
        }

        if (VirtualPath.IsPluginPath(path))
        {
            if (IsAiView) { CancelDirectoryWork(); _ai.Reset(); }
            NavigateToPluginPage(path);
            return;
        }

        // Intercept archive sentinel paths
        if (ArchivePathHelper.IsArchivePath(path))
        {
            await NavigateToArchiveAsync(path);
            return;
        }

        // Intercept AI sentinel paths
        if (AiPathHelper.IsAiPath(path))
        {
            await HandleAiNavigationAsync(path);
            return;
        }

        // Intercept tag virtual paths.
        if (TagPathHelper.IsTagPath(path))
        {
            if (string.Equals(_navigation.CurrentPath, path, StringComparison.Ordinal) && Entries.Count > 0)
                await RefreshAsync();
            else
                await HandleTagNavigationAsync(path);
            return;
        }

        // Intercept remote server paths
        if (VirtualPath.IsRemotePath(path))
        {
            await NavigateToRemoteAsync(path);
            return;
        }

        // Intercept bare Windows UNC host paths (\\IP or \\hostname) -> SMB share listing view.
        if (CanBrowseUncHost(path))
        {
            await NavigateToSmbHostAsync(path);
            return;
        }

        // Reset AI runtime state (NavigationViewModel.NavigateToAsync handles flag reset)
        _ai.Reset();
        _navigation.IsSearchMode = false;
        _navigation.SearchQuery = string.Empty;

        if (string.IsNullOrEmpty(PendingSelectFileName))
        {
            ScrollBehaviorAfterLoad = ScrollMode.ResetToTop;
        }

        if (_navigation.CurrentPath == path && Entries.Count > 0
            && _pendingTabViewState == null
            && string.IsNullOrEmpty(PendingSelectFileName)
            && !_navigation.IsAiView && !_navigation.IsArchiveView && !_navigation.IsRemoteView && !_navigation.IsSmbHostView) return;

        CancelDirectoryWork();
        CancelQueuedMetadataLoad();
        _metadataLoadGeneration++;
        _metadataLoadPath = null;
        _metadataLoadTask = null;
        CurrentMetadata = null;

        _navigation.IsHomePage = false;

        await _navigation.NavigateToAsync(path);
        await RestoreDirectoryPreferencesAsync(path);

        try
        {
            await LoadDirectoryContentsAsync(showPlaceholder: true);
        }
        catch (Exception ex)
        {
            if (CurrentPath == path) StatusText = FormatDirectoryErrorMessage(ex, "无法访问: {0}");
        }

        if (!_disposed && !IsSearchMode && string.Equals(_navigation.CurrentPath, path, StringComparison.Ordinal))
        {
            _navigation.SetWatchedDirectory(path);
            _settingsService?.SetDeferred(LastDirectorySettingKey, path);
        }
    }

    public async Task RevealFileAsync(FileSystemEntry entry)
    {
        if (entry.IsDirectory)
        {
            await NavigateToAsync(entry.FullPath);
            return;
        }

        await RevealEntryInParentAsync(entry);
    }

    public async Task RevealEntryInParentAsync(FileSystemEntry entry)
    {
        var fullPath = Path.IsPathFullyQualified(entry.FullPath) ? Path.GetFullPath(entry.FullPath) : entry.FullPath;
        var parentPath = Path.GetDirectoryName(fullPath);
        if (entry.IsVirtual || string.IsNullOrEmpty(parentPath)
            || !Directory.Exists(parentPath) || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("项目或所在目录已不存在");
            return;
        }

        if (IsHomePage || IsSettingsPage || IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage
            || !PlatformPath.PathsEqual(CurrentPath, parentPath)
            || IsSearchMode || IsAiView || IsArchiveView || IsRemoteView || IsSmbHostView
            || !Entries.Any(candidate => PlatformPath.PathsEqual(candidate.FullPath, fullPath)))
            await NavigateToAsync(parentPath);

        if (ViewMode == ViewMode.Column)
        {
            var columnIndex = FindColumnIndexByDirectory(parentPath);
            if (columnIndex >= 0)
            {
                var columnTarget = GetEntriesForColumn(columnIndex)
                    .FirstOrDefault(candidate => PlatformPath.PathsEqual(candidate.FullPath, fullPath));
                if (columnTarget == null || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
                {
                    ClearSelection();
                    StatusText = MacExplorer.Services.Impl.LocalizationText.Get("项目或所在目录已不存在");
                    return;
                }
                ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
                SelectSingleColumnEntry(columnIndex, columnTarget);
                MillerColumnFocusRequested?.Invoke(columnIndex);
                ScrollToSelectionRequested?.Invoke();
                return;
            }
        }

        if (!PlatformPath.PathsEqual(CurrentPath, parentPath) || IsSearchMode
            || !string.IsNullOrEmpty(ReadErrorMessage))
            return;
        var target = Entries.FirstOrDefault(candidate => PlatformPath.PathsEqual(candidate.FullPath, fullPath));
        if (target == null || (!File.Exists(fullPath) && !Directory.Exists(fullPath)))
        {
            ClearSelection();
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("项目或所在目录已不存在");
            return;
        }
        ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        SetSelection([target], target);
        ScrollToSelectionRequested?.Invoke();
    }

    [RelayCommand]
    public async Task NavigateUpAsync()
    {
        if (IsHomePage || IsDeliveryStaging || IsSettingsPage) return;
        if (ViewMode == ViewMode.Column && ActiveColumnIndex > 0 && MoveColumnFocusLeft()) return;
        if (IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage) { GoHome(); return; }
        if (IsSmbHostView) { NavigateToNetwork(); return; }
        if (SmbAddress.TryParseUncShareRoot(_navigation.CurrentPath, out var uncHost, out var uncShare))
        {
            var shareRoot = SmbAddress.NormalizeUncHostPath(uncHost) + @"\" + uncShare;
            if (string.Equals(_navigation.CurrentPath.TrimEnd('\\', '/'), shareRoot, StringComparison.OrdinalIgnoreCase))
            {
                await NavigateToAsync(SmbAddress.NormalizeUncHostPath(uncHost));
                return;
            }
        }

        if (IsTagView)
        {
            GoHome();
            return;
        }

        if (IsAiView)
        {
            var aiParent = AiPathHelper.GetParentPath(_navigation.CurrentPath);
            if (string.IsNullOrEmpty(aiParent))
                GoHome();
            else
                await NavigateToAsync(aiParent);
            return;
        }

        if (IsArchiveView && _navigation.CurrentArchivePath != null)
        {
            if (!string.IsNullOrEmpty(_navigation.CurrentArchiveInternalPath))
            {
                var parent = Path.GetDirectoryName(_navigation.CurrentArchiveInternalPath.TrimEnd('/'))?.Replace('\\', '/') ?? "";
                await NavigateToAsync(ArchivePathHelper.Build(_navigation.CurrentArchivePath!, parent));
            }
            else
            {
                var parentDir = Path.GetDirectoryName(_navigation.CurrentArchivePath) ?? "/";
                await NavigateToAsync(parentDir);
            }
            return;
        }

        var parentPath = _fileService.GetParentPath(_navigation.CurrentPath);
        if (parentPath != _navigation.CurrentPath)
            await NavigateToAsync(parentPath);
    }

    [RelayCommand]
    public async Task NavigateBackAsync()
    {
        if (!_navigation.CanGoBack) return;
        CaptureCurrentNavigationViewState();
        ScrollBehaviorAfterLoad = ScrollMode.RestoreNavigation;
        await _navigation.NavigateBackAsync();
        await ReloadAfterHistoryNavigation();
    }

    [RelayCommand]
    public async Task NavigateForwardAsync()
    {
        if (!_navigation.CanGoForward) return;
        CaptureCurrentNavigationViewState();
        ScrollBehaviorAfterLoad = ScrollMode.ResetToTop;
        await _navigation.NavigateForwardAsync();
        await ReloadAfterHistoryNavigation();
    }

    private async Task ReloadAfterHistoryNavigation()
    {
        ExitHibernationForDirectAction();
        try
        {
            await RestoreDirectoryPreferencesAsync(CurrentPath, _navigation.CurrentHistoryEntry?.Preferences);
            if (!FeatureAccess.TryUse(FeatureAccess.ForPath(_navigation.CurrentPath))) { GoHome(); return; }
            if (_navigation.CurrentHistoryEntry is { IsHomePage: true })
            {
                GoHome();
                return;
            }
            if (_navigation.CurrentHistoryEntry is { IsSearchMode: true } searchEntry)
            {
                await RestoreSearchHistoryEntryAsync(searchEntry);
                return;
            }

            var path = _navigation.CurrentPath;
            if (path == FileDeliveryService.StagingPath && _deliveryStaging != null)
            {
                await LoadDeliveryStagingAsync(recordHistory: false);
            }
            else if (path == VirtualPath.Disks)
            {
                NavigateToDisks();
            }
            else if (path == VirtualPath.Network)
            {
                NavigateToNetwork();
            }
            else if (path == VirtualPath.Git)
            {
                NavigateToGitWorkspace();
            }
            else if (path == VirtualPath.Settings)
            {
                NavigateToSettings();
            }
            else if (VirtualPath.IsPluginPath(path))
            {
                NavigateToPluginPage(path);
            }
            else if (ArchivePathHelper.IsArchivePath(path))
            {
                await NavigateToArchiveAsync(path);
            }
            else if (AiPathHelper.IsAiPath(path))
            {
                await HandleAiNavigationAsync(path);
            }
            else if (TagPathHelper.IsTagPath(path))
            {
                await HandleTagNavigationAsync(path);
            }
            else if (VirtualPath.IsRemotePath(path))
            {
                await NavigateToRemoteAsync(path);
            }
            else if (CanBrowseUncHost(path))
            {
                await NavigateToSmbHostAsync(path, recordHistory: false);
            }
            else
            {
                // Returning to a normal directory — reset special view flags
                _navigation.IsArchiveView = false;
                _navigation.IsAiView = false;
                _navigation.IsRemoteView = false;
                _navigation.IsSmbHostView = false;
                _navigation.CurrentArchivePath = null;
                _navigation.CurrentArchiveInternalPath = "";
                _navigation.CurrentFaceClusterId = null;
                _navigation.CurrentAiContextLabel = null;
                _navigation.CurrentRemoteServerId = null;
                _navigation.CurrentSmbHost = null;
                CancelDirectoryWork();
                _ai.Reset();
                _navigation.UpdateBreadcrumbs();
                try
                {
                    await LoadDirectoryContentsAsync(showPlaceholder: true);
                    if (string.Equals(_navigation.CurrentPath, path, StringComparison.Ordinal))
                    {
                        _navigation.SetWatchedDirectory(path);
                        _settingsService?.SetDeferred(LastDirectorySettingKey, path);
                    }
                }
                catch (Exception ex)
                {
                    if (CurrentPath == path) StatusText = FormatDirectoryErrorMessage(ex, "无法访问: {0}");
                }
            }
        }
        finally
        {
            _navigation.EndHistoryNavigation();
        }
    }

    [RelayCommand]
    public void GoHome()
    {
        if (IsBrowseOnly) return;
        ExitHibernationForDirectAction();
        CaptureCurrentNavigationViewState();
        CancelDirectoryWork();
        _navigation.GoHome();
        OnPropertyChanged(nameof(CurrentLocationTitle));
        _settingsService?.SetDeferred(LastDirectorySettingKey, "");
        _search.Reset();
        _ai.Reset();
        Entries.Clear();
        StatusText = "";
        SelectedEntries.Clear();
    }

    [RelayCommand]
    public async Task OpenEntryAsync(FileSystemEntry entry)
    {
        if (IsBrowseOnly)
        {
            if (entry.IsFolder) await NavigateToAsync(entry.FullPath);
            else if (_quickLookService != null) await _quickLookService.PreviewFileAsync(entry.FullPath);
            return;
        }
        _logger?.LogDebug("[OpenEntry] Called: path={Path}, isDir={IsDir}, isVirtual={IsVirtual}, iconKey={IconKey}, isArchiveView={IsArchiveView}",
            entry.FullPath, entry.IsDirectory, entry.IsVirtual, entry.IconKey, IsArchiveView);

        if (_fileTagService != null && !entry.IsVirtual && Services.Impl.FileTagService.IsSupportedPath(entry.FullPath))
        {
            try { await _fileTagService.GetFileTagsAsync(entry.FullPath); }
            catch (Exception ex) { _logger?.LogDebug(ex, "Unable to retry tags for {Path}", entry.FullPath); }
        }

        // Virtual AI folder: navigate into AI detail
        if (IsTrashActive)
        {
            ContextMenuActions = new ObservableCollection<ContextMenuAction>(BuildTrashFileContextMenu(entry));
        }
        else if (entry.IsVirtual)
        {
            await NavigateToAsync(entry.FullPath);
            return;
        }

        // Archive view: directory -> navigate deeper
        if (IsArchiveView && entry.IsDirectory)
        {
            var (archPath, entryInternalPath) = ArchivePathHelper.Parse(entry.FullPath);
            await NavigateToAsync(ArchivePathHelper.Build(archPath, entryInternalPath));
            return;
        }

        // Archive view: file -> extract to temp and open
        if (IsArchiveView && !entry.IsDirectory)
        {
            if (_launcherService == null) return;
            try
            {
                var (archPath, entryKey) = ArchivePathHelper.Parse(entry.FullPath);
                var tempFile = await _archive.ExtractEntryToTempWithPasswordAsync(
                    archPath, entryKey, PromptPasswordAsync);
                if (tempFile != null)
                    await _launcherService.OpenFileAsync(tempFile);
            }
            catch (Exception ex)
            {
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("打开文件失败: {0}", ex.Message);
            }
            return;
        }

        // SMB host share list view: double-click opens \\host\share (prompting credentials only if required).
        if (IsSmbHostView && entry.IsDirectory)
        {
            await OpenSmbShareFromHostViewAsync(entry);
            return;
        }

        // Remote view: directory -> navigate deeper
        if (IsRemoteView && entry.IsDirectory)
        {
            await NavigateToAsync(entry.FullPath);
            return;
        }

        // Remote view: file -> download to temp and open
        if (IsRemoteView && !entry.IsDirectory)
        {
            if (RemoteEdits is not { } remoteEdits || RemoteConnections == null) return;
            try
            {
                var (serverId, remotePath) = VirtualPath.ParseRemotePath(entry.FullPath);
                var localPath = await remoteEdits.DownloadForEditAsync(remotePath, serverId);
                remoteEdits.WatchForChanges(localPath, remotePath, serverId);
                if (_launcherService != null)
                    await _launcherService.OpenFileAsync(localPath);
            }
            catch (Exception ex)
            {
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("打开文件失败: {0}", ex.Message);
            }
            return;
        }

        if (IsTagView && !File.Exists(entry.FullPath) && !Directory.Exists(entry.FullPath))
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("项目不存在，已刷新: {0}", entry.Name);
            await RefreshAsync();
            return;
        }

        if (!entry.IsDirectory && !IsTagView && !IsRemoteView && !File.Exists(entry.FullPath) && !Directory.Exists(entry.FullPath))
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("项目不存在，已刷新: {0}", entry.Name);
            ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            await LoadDirectoryContentsAsync(forceRefresh: true);
            return;
        }

        if (!entry.IsDirectory && TryInterceptCloudOpen(entry))
            return;

        // Normal view: double-click archive file -> enter archive browsing
        if (!entry.IsDirectory && _archiveService?.IsArchiveFile(entry.FullPath) == true)
        {
            await NavigateToAsync(ArchivePathHelper.Build(entry.FullPath, ""));
            return;
        }

        if (entry.IsDirectory)
        {
            // .app bundles should be launched as applications, not navigated into
            if (entry.IsApplication || entry.IconKey == "app-bundle")
            {
                if (_launcherService != null)
                    await _launcherService.OpenFileAsync(entry.FullPath);
            }
            else
                await NavigateToAsync(entry.FullPath);
        }
        else if (_launcherService != null)
        {
            _logger?.LogDebug("[OpenEntry] Opening file via launcherService: {Path}", entry.FullPath);
            await _launcherService.OpenFileAsync(entry.FullPath);
        }
        else
        {
            _logger?.LogWarning("[OpenEntry] _launcherService is null, cannot open file");
        }
    }

    [RelayCommand]
    public async Task OpenEntriesAsync(IReadOnlyList<FileSystemEntry> entries)
    {
        if (entries == null || entries.Count == 0) return;
        if (entries.Count == 1)
        {
            await OpenEntryAsync(entries[0]);
            return;
        }

        if (IsBrowseOnly)
        {
            foreach (var entry in entries)
            {
                if (entry.IsFolder) await NavigateToAsync(entry.FullPath);
                else if (_quickLookService != null) await _quickLookService.PreviewFileAsync(entry.FullPath);
            }
            return;
        }

        if (IsTagView)
        {
            var missing = entries.FirstOrDefault(e => !File.Exists(e.FullPath) && !Directory.Exists(e.FullPath));
            if (missing != null)
            {
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("项目不存在，已刷新: {0}", missing.Name);
                await RefreshAsync();
                return;
            }
        }
        else if (!IsArchiveView && !IsRemoteView)
        {
            var missing = entries.FirstOrDefault(e => !e.IsDirectory && !File.Exists(e.FullPath) && !Directory.Exists(e.FullPath));
            if (missing != null)
            {
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("项目不存在，已刷新: {0}", missing.Name);
                ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
                await LoadDirectoryContentsAsync(forceRefresh: true);
                return;
            }
        }

        if (IsArchiveView || IsRemoteView)
        {
            foreach (var entry in entries)
                await OpenEntryAsync(entry);
            return;
        }

        var localFilesToLaunch = new List<string>();
        foreach (var entry in entries)
        {
            if (entry.IsDirectory && !entry.IsApplication && entry.IconKey != "app-bundle")
            {
                if (_topLevelWindow is MacExplorer.Views.MainWindow mainWindow)
                {
                    try { await mainWindow.OpenNewTabAsync(entry.FullPath); }
                    catch (Exception ex) { _logger?.LogWarning(ex, "Failed to open tab for {Path}", entry.FullPath); }
                }
            }
            else if (!string.IsNullOrWhiteSpace(entry.FullPath))
            {
                if (!TryInterceptCloudOpen(entry))
                    localFilesToLaunch.Add(entry.FullPath);
            }
        }

        if (localFilesToLaunch.Count > 0 && _launcherService != null)
        {
            try
            {
                await _launcherService.OpenFilesAsync(localFilesToLaunch);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Failed to open files via launcherService");
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("打开文件失败: {0}", ex.Message);
            }
        }
    }

    // ── Archive Navigation ──

    private async Task NavigateToArchiveAsync(string sentinelPath)
    {
        var (archivePath, internalPath) = ArchivePathHelper.Parse(sentinelPath);
        var work = BeginDirectoryWork();
        _navigation.SetWatchedDirectory(null);
        _navigation.IsHomePage = false;
        _navigation.IsArchiveView = true;
        _navigation.IsAiView = false;
        _navigation.IsRemoteView = false;
        _ai.Reset();
        _navigation.IsSearchMode = false;
        _navigation.CurrentArchivePath = archivePath;
        _navigation.CurrentArchiveInternalPath = internalPath;
        _navigation.CurrentPath = sentinelPath;
        _navigation.UpdateBreadcrumbsForArchive();
        if (!IsRestoringNavigation && string.IsNullOrEmpty(PendingSelectFileName)) ScrollBehaviorAfterLoad = ScrollMode.ResetToTop;
        IsDirectoryLoading = IsLoading = true;
        ClearSelection();
        try
        {
            var probe = ProbeWritableZipAsync(archivePath);
            var opened = await _archive.NavigateToArchiveAsync(
                archivePath, internalPath,
                _ => { }, () => { },
                entries => { if (IsCurrentDirectoryWork(work)) ApplyEntries(entries); },
                msg => { if (IsCurrentDirectoryWork(work)) StatusText = msg; },
                _ => { },
                () => IsCurrentDirectoryWork(work) ? PromptPasswordAsync() : Task.FromResult<string?>(null));
            if (!IsCurrentDirectoryWork(work)) return;
            if (opened)
            {
                await UpdateZipCapabilitiesAsync(archivePath, work, probe);
                if (IsCurrentDirectoryWork(work)) _navigation.UpdateHistoryForSentinelPath(sentinelPath);
            }
            else
            {
                ReadErrorMessage = string.IsNullOrEmpty(StatusText) ? "无法读取归档" : StatusText;
                ApplyEntries([]);
            }
        }
        finally
        {
            if (IsCurrentDirectoryWork(work)) IsDirectoryLoading = IsLoading = false;
        }
    }

    // ── Remote Server Navigation ──

    public bool IsRemoteView => _navigation.IsRemoteView;
    public string? CurrentRemoteServerId => _navigation.CurrentRemoteServerId;

    private async Task NavigateToRemoteAsync(string sentinelPath)
    {
        if (!FeatureAccess.TryUse(PremiumFeature.Network)) return;
        if (RemoteConnections is not { } remoteConnections || RemoteFiles is not { } sftpFiles)
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("远程连接服务未初始化");
            return;
        }

        var (serverId, remotePath) = VirtualPath.ParseRemotePath(sentinelPath);

        if (string.IsNullOrEmpty(PendingSelectFileName))
            ScrollBehaviorAfterLoad = ScrollMode.ResetToTop;

        var work = BeginDirectoryWork();
        var selectionState = CaptureEntryLoadSelectionState();
        _navigation.SetWatchedDirectory(null);
        _navigation.IsHomePage = false;
        _navigation.IsArchiveView = false;
        _navigation.IsAiView = false;
        _navigation.IsRemoteView = true;
        _navigation.CurrentRemoteServerId = serverId;
        _ai.Reset();
        _navigation.IsSearchMode = false;

        IsDirectoryLoading = IsLoading = true;
        _navigation.CurrentPath = sentinelPath;
        _navigation.UpdateBreadcrumbsForRemote(remotePath);
        await RestoreDirectoryPreferencesAsync(sentinelPath);
        ClearSelection();

        try
        {
            if (!remoteConnections.IsConnected(serverId))
            {
                if (IsCurrentDirectoryWork(work))
                {
                    StatusText = MacExplorer.Services.Impl.LocalizationText.Get("服务器未连接");
                    ApplyEntries([]);
                }
                return;
            }

            sftpFiles.SetCurrentServer(serverId);
            await StreamDirectoryEntriesAsync(
                sftpFiles,
                remotePath,
                work,
                selectionState,
                restoreInitialSelection: true);
            if (!IsCurrentDirectoryWork(work)) return;
            RefreshLocationStatus();
            _navigation.UpdateHistoryForSentinelPath(sentinelPath);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentDirectoryWork(work))
            {
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("无法访问远程目录: {0}", ex.Message);
                ReadErrorMessage = ex.Message;
                ApplyEntries([]);
            }
            _logger?.LogError(ex, "Failed to navigate to remote path {Path}", sentinelPath);
        }
        finally
        {
            if (IsCurrentDirectoryWork(work))
                IsDirectoryLoading = IsLoading = false;
        }
    }

    private async Task RefreshRemoteDirectoryAsync(bool showLoadingOverlay = false)
    {
        if (RemoteConnections is not { } remoteConnections || RemoteFiles is not { } sftpFiles
            || string.IsNullOrEmpty(_navigation.CurrentRemoteServerId)
            || !VirtualPath.IsRemotePath(_navigation.CurrentPath))
            return;

        var (serverId, remotePath) = VirtualPath.ParseRemotePath(_navigation.CurrentPath);
        if (!string.Equals(serverId, _navigation.CurrentRemoteServerId, StringComparison.Ordinal))
            return;

        var work = BeginDirectoryWork();
        var selectionState = CaptureEntryLoadSelectionState();
        showLoadingOverlay |= IsDirectoryLoading;
        if (showLoadingOverlay)
            IsLoading = true;
        try
        {
            if (!remoteConnections.IsConnected(serverId))
            {
                if (IsCurrentDirectoryWork(work))
                    StatusText = MacExplorer.Services.Impl.LocalizationText.Get("服务器未连接");
                return;
            }

            sftpFiles.SetCurrentServer(serverId);
            await StreamDirectoryEntriesAsync(
                sftpFiles,
                remotePath,
                work,
                selectionState,
                restoreInitialSelection: false);
            if (IsCurrentDirectoryWork(work))
                RefreshLocationStatus();
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (showLoadingOverlay && IsCurrentDirectoryWork(work))
                IsDirectoryLoading = IsLoading = false;
        }
    }

    public async Task ConnectToServerAsync(RemoteServerInfo server)
    {
        if (OperatingSystem.IsWindows() && NetworkMountAddress.IsSmbHostOnly(server))
        {
            if (!FeatureAccess.TryUse(PremiumFeature.Network)) return;
            await NavigateToSmbHostAsync(SmbAddress.NormalizeUncHostPath(server.Host));
            return;
        }
        if (RemoteConnections is not { } remoteConnections) return;
        var coordinator = App.Services?.GetService<IServerConnectionCoordinator>();
        if (coordinator?.GetMountedVolume(server) is { } mounted)
        {
            await NavigateToAsync(mounted.Path); return;
        }
        if (!FeatureAccess.TryUse(PremiumFeature.Network)) return;
        try
        {
            if (coordinator != null) await NavigateToAsync(await coordinator.ConnectAsync(server));
            else
            {
                await remoteConnections.GetOrConnectAsync(server);
                await NavigateToAsync(VirtualPath.BuildRemotePath(server.Id, server.DefaultPath));
            }
        }
        catch (Exception ex)
        {
            NetworkError = null;
            StatusText = NetworkError = LocalizationText.Get("network.connect-error", ex.Message);
        }
    }

    public void DisconnectServer(string serverId)
    {
        RemoteConnections?.Disconnect(serverId);
        if (_navigation.CurrentRemoteServerId == serverId)
            GoHome();
    }

    // ── AI Navigation ──

    private async Task HandleAiNavigationAsync(string sentinelPath)
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform)
        {
            GoHome();
            return;
        }
        var work = BeginDirectoryWork();
        _navigation.SetWatchedDirectory(null);
        _navigation.IsHomePage = false;
        _navigation.IsArchiveView = false;
        _navigation.IsRemoteView = false;
        _navigation.IsAiView = true;
        _navigation.IsSearchMode = false;
        _navigation.CurrentPath = sentinelPath;
        var info = AiPathHelper.Parse(sentinelPath);
        _navigation.UpdateBreadcrumbsForAi(AiPathHelper.GetModeName(info.Mode), AiPathHelper.GetTopLevelPath(info.Mode), info.TagValue);
        if (!IsRestoringNavigation) ScrollBehaviorAfterLoad = ScrollMode.ResetToTop;
        IsDirectoryLoading = IsLoading = true;
        ClearSelection();
        var applied = false;
        try
        {
            await _ai.HandleAiNavigationAsync(
                sentinelPath,
                _ => { },
                () =>
                {
                    if (IsCurrentDirectoryWork(work))
                        _navigation.UpdateBreadcrumbsForAi(AiPathHelper.GetModeName(_ai.AiViewMode),
                            AiPathHelper.GetTopLevelPath(_ai.AiViewMode), _ai.CurrentAiContextLabel);
                },
                entries =>
                {
                    if (!IsCurrentDirectoryWork(work)) return;
                    applied = true;
                    ApplyEntries(entries);
                    ResolveRealEntries(entries, work);
                },
                msg => { if (IsCurrentDirectoryWork(work)) StatusText = msg; },
                _ => { },
                () => { if (IsCurrentDirectoryWork(work)) OnPropertyChanged(nameof(Entries)); },
                canCommit: () => IsCurrentDirectoryWork(work));
            if (!IsCurrentDirectoryWork(work)) return;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!IsCurrentDirectoryWork(work)) return;
                if (!applied)
                {
                    if (StatusText.StartsWith(LocalizationText.Get("加载 AI 视图失败:"), StringComparison.Ordinal)) ReadErrorMessage = StatusText;
                    ApplyEntries([]);
                }
                _navigation.UpdateHistoryForSentinelPath(sentinelPath);
            });
        }
        finally
        {
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
            {
                if (IsCurrentDirectoryWork(work)) IsDirectoryLoading = IsLoading = false;
            }
            else
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (IsCurrentDirectoryWork(work)) IsDirectoryLoading = IsLoading = false;
                });
            }
        }
    }

    // ── Refresh ──

    [RelayCommand]
    public async Task RefreshAsync()
    {
        ExitHibernationForDirectAction();
        if (IsDeliveryStaging) { await LoadDeliveryStagingAsync(recordHistory: false); return; }
        if (IsHomePage || IsSettingsPage) return;
        if (IsDiskManagementPage)
        {
            DiskManagementRefreshRequested?.Invoke();
            return;
        }
        if (IsNetworkPage)
        {
            App.Services?.GetService<INetworkDiscoveryService>()?.Refresh();
            return;
        }
        if (IsGitWorkspacePage)
        {
            GitWorkspaceRefreshRequested?.Invoke();
            return;
        }

        if (IsRemoteView)
        {
            var showRemoteLoadingOverlay = Entries.Count == 0;
            ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            try
            {
                await RefreshRemoteDirectoryAsync(showRemoteLoadingOverlay);
            }
            catch (Exception ex)
            {
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("刷新失败: {0}", ex.Message);
            }
            return;
        }
        if (IsSmbHostView)
        {
            await RefreshSmbHostAsync();
            return;
        }

        if (IsTagView)
        {
            await HandleTagNavigationAsync(_navigation.CurrentPath, recordHistory: false);
            return;
        }

        if (IsArchiveView && _navigation.CurrentArchivePath is { } archivePath)
        {
            var work = BeginDirectoryWork();
            IsLoading = true;
            ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            try
            {
                var probe = ProbeWritableZipAsync(archivePath);
                var opened = await _archive.NavigateToArchiveAsync(archivePath, _navigation.CurrentArchiveInternalPath,
                    _ => { }, () => { },
                    entries => { if (IsCurrentDirectoryWork(work)) ApplyEntriesPreservingSelection(entries); },
                    message => { if (IsCurrentDirectoryWork(work)) StatusText = message; },
                    _ => { },
                    () => IsCurrentDirectoryWork(work) ? PromptPasswordAsync() : Task.FromResult<string?>(null));
                if (!IsCurrentDirectoryWork(work)) return;
                if (opened) await UpdateZipCapabilitiesAsync(archivePath, work, probe);
                else SetWritableZipRevision(null);
            }
            catch (Exception ex)
            {
                if (IsCurrentDirectoryWork(work)) StatusText = LocalizationText.Get("刷新失败: {0}", ex.Message);
            }
            finally
            {
                if (IsCurrentDirectoryWork(work)) IsLoading = IsDirectoryLoading = false;
            }
            return;
        }

        if (IsAiView)
        {
            if (_disposed) return;
            var info = AiPathHelper.Parse(_navigation.CurrentPath);
            if (info.IsTopLevel
                && info.Mode == AiViewMode.TextSearch
                && _ai.CurrentTextSearchQuery is { } textQuery
                && !string.IsNullOrWhiteSpace(textQuery))
            {
                await SearchAiTagsCoreAsync(textQuery, preserveScroll: true);
                return;
            }

            var work = BeginDirectoryWork();
            await RunOnUiThreadAsync(() =>
            {
                if (!IsCurrentDirectoryWork(work)) return;
                IsLoading = true;
                ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            });
            if (!IsCurrentDirectoryWork(work)) return;

            try
            {
                if (info.IsTopLevel)
                {
                    await _ai.LoadAiTopLevelAsync(
                        info.Mode,
                        entries =>
                        {
                            if (!IsCurrentDirectoryWork(work)) return;
                            ApplyEntries(entries);
                            ResolveRealEntries(entries, work);
                        },
                        msg => { if (IsCurrentDirectoryWork(work)) StatusText = msg; },
                        () => { if (IsCurrentDirectoryWork(work)) OnPropertyChanged(nameof(Entries)); },
                        canCommit: () => IsCurrentDirectoryWork(work));
                }
                else if (info.IsFaceDetail)
                {
                    await _ai.LoadFaceClusterEntriesAsync(
                        info.FaceClusterId!.Value,
                        entries =>
                        {
                            if (!IsCurrentDirectoryWork(work)) return;
                            ApplyEntries(entries);
                            ResolveRealEntries(entries, work);
                        },
                        msg => { if (IsCurrentDirectoryWork(work)) StatusText = msg; });
                }
                else
                {
                    await _ai.LoadAiCategoryEntriesAsync(
                        info.TagType!,
                        info.TagValue!,
                        entries =>
                        {
                            if (!IsCurrentDirectoryWork(work)) return;
                            ApplyEntries(entries);
                            ResolveRealEntries(entries, work);
                        },
                        msg => { if (IsCurrentDirectoryWork(work)) StatusText = msg; });
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (IsCurrentDirectoryWork(work))
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        if (IsCurrentDirectoryWork(work))
                            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("刷新失败: {0}", ex.Message);
                    });
                }
            }
            finally
            {
                if (IsCurrentDirectoryWork(work))
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        if (IsCurrentDirectoryWork(work))
                            IsLoading = false;
                    });
                }
            }
            return;
        }



        ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        var path = CurrentPath;
        try
        {
            await LoadDirectoryContentsAsync(forceRefresh: true, showPlaceholder: !string.IsNullOrWhiteSpace(ReadErrorMessage));
        }
        catch (Exception ex)
        {
            if (CurrentPath == path) StatusText = FormatDirectoryErrorMessage(ex, "刷新失败: {0}");
        }
    }

    // ── Selection ──

    internal IReadOnlyList<FileSystemEntry> GetSelectableEntries() =>
        ViewMode == ViewMode.Column
            ? GetEntriesForColumn(ActiveColumnIndex)
            : ViewMode == ViewMode.Tree && IsTreeExpansionEnabled
            ? _treeVisibleEntries
            : GroupField != GroupField.None
            ? Groups.SelectMany(g => g.Entries).ToList()
            : Entries;

    private static int FindEntryIndexByPath(IReadOnlyList<FileSystemEntry> list, string fullPath)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i].FullPath, fullPath, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    private void SetSelectionAnchor(FileSystemEntry entry)
    {
        _lastClickedEntry = entry;
        _lastClickedPath = entry.FullPath;
    }

    private void OnSelectedEntriesCollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems != null)
            foreach (FileSystemEntry item in e.NewItems) _selectedEntriesSet.Add(item);
        if (e.OldItems != null)
            foreach (FileSystemEntry item in e.OldItems) _selectedEntriesSet.Remove(item);
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset)
        {
            _selectedEntriesSet.Clear();
            _selectedEntriesSet.UnionWith(SelectedEntries);
        }

        UpdateEntrySelectionFlags();
        OnPropertyChanged(nameof(StatusSummaryText));

        if (IsSelectionPreviewSuppressed)
            return;

        if (IsInfoPanelVisible || IsColumnInlinePreviewVisible)
        {
            if (SelectedEntries.Count == 1)
                QueueMetadataLoad(SelectedEntries[0]);
            else
            {
                CancelQueuedMetadataLoad();
                _metadataLoadGeneration++;
                _metadataLoadPath = null;
                _metadataLoadTask = null;
                CurrentMetadata = null;
            }
        }
    }

    private void UpdateEntrySelectionFlags()
    {
        var selected = SelectedEntries.ToHashSet();

        foreach (var entry in _selectionFlaggedEntries.ToArray())
        {
            if (selected.Contains(entry))
                continue;

            entry.IsSelected = false;
            _selectionFlaggedEntries.Remove(entry);
        }

        foreach (var entry in selected)
        {
            entry.IsSelected = true;
            _selectionFlaggedEntries.Add(entry);
        }
    }

    /// <summary>
    /// Updates the shared selection collection in place so Avalonia views keep
    /// their CollectionChanged subscriptions and refresh preview/details state.
    /// </summary>
    private void ReplaceSelection(IEnumerable<FileSystemEntry> entries, FileSystemEntry? anchor = null)
    {
        var replacement = entries.Distinct().ToList();
        if (SelectedEntries is MacExplorer.Collections.RangeObservableCollection<FileSystemEntry> range)
        {
            range.ReplaceAll(replacement);
        }
        else if (SelectedEntries.Count == replacement.Count)
        {
            for (var i = 0; i < replacement.Count; i++)
            {
                if (!ReferenceEquals(SelectedEntries[i], replacement[i]))
                    SelectedEntries[i] = replacement[i];
            }
        }
        else
        {
            SelectedEntries.Clear();
            foreach (var entry in replacement)
                SelectedEntries.Add(entry);
        }

        if (anchor != null)
            SetSelectionAnchor(anchor);
        else if (replacement.Count == 0)
        {
            _lastClickedEntry = null;
            _lastClickedPath = null;
        }
    }

    public bool IsEntrySelected(FileSystemEntry entry) => _selectedEntriesSet.Contains(entry);

    public bool IsSelectionPreviewSuppressed => _selectionPreviewSuppressionDepth > 0;

    public void NotifyTransientInteractionStarted()
        => TransientInteractionStarted?.Invoke();

    public void SetSelection(IEnumerable<FileSystemEntry> entries, FileSystemEntry? anchor = null)
    {
        ReplaceSelection(entries, anchor);
    }

    public void SelectEntryForContextMenu(FileSystemEntry entry)
    {
        _selectionPreviewSuppressionDepth++;
        try
        {
            SelectEntry(entry);
        }
        finally
        {
            _selectionPreviewSuppressionDepth--;
        }
    }

    public void SelectEntry(FileSystemEntry entry, bool cmdKey = false, bool shiftKey = false)
    {
        if (shiftKey && _lastClickedPath != null)
        {
            var list = GetSelectableEntries();
            var startIdx = FindEntryIndexByPath(list, _lastClickedPath);
            var endIdx = FindEntryIndexByPath(list, entry.FullPath);
            if (startIdx < 0 || endIdx < 0) return;

            var anchor = list[startIdx];

            if (startIdx > endIdx) (startIdx, endIdx) = (endIdx, startIdx);

            var range = new List<FileSystemEntry>(endIdx - startIdx + 1);
            for (int i = startIdx; i <= endIdx; i++)
                range.Add(list[i]);

            if (cmdKey)
            {
                ReplaceSelection(SelectedEntries.Concat(range), anchor);
            }
            else
            {
                ReplaceSelection(range, anchor);
            }
        }
        else if (cmdKey)
        {
            if (_selectedEntriesSet.Contains(entry))
            {
                _selectedEntriesSet.Remove(entry);
                SelectedEntries.Remove(entry);
            }
            else
            {
                _selectedEntriesSet.Add(entry);
                SelectedEntries.Add(entry);
            }
            SetSelectionAnchor(entry);
        }
        else
        {
            SetSelectionAnchor(entry);
            if (SelectedEntries.Count == 1 && SelectedEntries[0] == entry)
                return;

            if (SelectedEntries.Count == 1)
            {
                // 使用 Replace（单事件）代替 Clear+Add（两个事件）
                _selectedEntriesSet.Remove(SelectedEntries[0]);
                SelectedEntries[0] = entry;
                _selectedEntriesSet.Add(entry);
            }
            else
            {
                ReplaceSelection([entry], entry);
            }
        }
    }

    public void SelectAll()
    {
        if (IsDirectoryLoading) return;
        var selectable = GetSelectableEntries();
        if (selectable.Count == 0)
        {
            ClearSelection();
            return;
        }
        ReplaceSelection(selectable, selectable[0]);
    }

    [RelayCommand]
    public void ClearSelection()
    {
        if (SelectedEntries.Count == 0) return;

        SelectedEntries.Clear();

        _lastClickedEntry = null;
        _lastClickedPath = null;
    }

    // ── Context Menu ──

    internal void PrepareFileContextMenu(FileSystemEntry entry, double x, double y)
    {
        if (IsBrowseOnly) return;
        _ = Task.Run(ActivateAppWindow);

        ContextMenuEntry = entry;
        _contextGitMenu = BuildGitMenuForEntry(entry);
        ContextMenuX = x;
        ContextMenuY = y;
    }

    public async Task ShowFileContextMenuAsync(FileSystemEntry entry, double x, double y)
    {
        if (IsBrowseOnly) return;
        PrepareFileContextMenu(entry, x, y);

        if (entry.IsVirtual)
        {
            var actions = new List<ContextMenuAction>
            {
                new() { Label = MacExplorer.Services.Impl.LocalizationText.Get("打开"), IconSvg = Icons.Open, Execute = () => OpenEntryCommand.ExecuteAsync(entry) }
            };
            if (entry.VirtualFolderType == "face")
            {
                actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("重命名"), IconSvg = Icons.Rename, Execute = () => { _fileOps.RaiseRequestRename(entry); return Task.CompletedTask; } });
            }
            ContextMenuActions = new ObservableCollection<ContextMenuAction>(actions);
        }
        else if (IsArchiveView)
        {
            var contextEntries = GetSelectedContextEntries(entry);
            var actions = new List<ContextMenuAction>
            {
                new() { Label = LocalizationText.Get("打开"), IconSvg = Icons.Open, Execute = () => OpenEntriesAsync(contextEntries) }
            };
            if (!entry.IsDirectory && contextEntries.Count == 1)
                actions.Add(new() { Label = LocalizationText.Get("archive.extract_item"), IconSvg = AppIcons.Extract,
                    Execute = () => ExtractArchiveItemAsync(entry) });
            if (contextEntries.Count > 1 || entry.IsDirectory)
                actions.Add(new() { Label = LocalizationText.Get("archive.extract_selected"), IconSvg = AppIcons.Extract,
                    Execute = () => ExtractArchiveSelectionAsync(contextEntries) });
            if (CanModifyArchive)
            {
                actions.Add(new() { Label = LocalizationText.Get("拷贝"), IconSvg = Icons.Copy, ShortcutId = ShortcutIds.Copy,
                    IsQuickAction = true, Execute = () => CopyArchiveSelectionAsync(contextEntries) });
                actions.Add(BuildArchivePasteAction());
                actions.Add(new() { Label = LocalizationText.Get("ui.006"), IconSvg = Icons.Delete,
                    ShortcutId = ShortcutIds.Trash, IsQuickAction = true, Execute = () => RequestDeleteEntriesAsync(contextEntries) });
            }
            ContextMenuActions = new(actions);
        }
        else
        {
            ContextMenuActions = new ObservableCollection<ContextMenuAction>(
                await BuildFileContextMenuAsync(entry, includeDynamicActions: false, _contextGitMenu));
        }

        IsContextMenuVisible = true;
    }

    public async Task ShowBackgroundContextMenuAsync(double x, double y)
    {
        if (IsBrowseOnly) return;
        _ = Task.Run(ActivateAppWindow);

        ContextMenuEntry = null;
        ContextMenuX = x;
        ContextMenuY = y;

        if (IsTrashActive)
        {
            ContextMenuActions = new ObservableCollection<ContextMenuAction>(BuildTrashBackgroundContextMenu());
        }
        else if (IsArchiveView)
        {
            if (CanModifyArchive) await LoadNewItemActionsAsync();
            ContextMenuActions = new(BuildArchiveBackgroundActions());
        }
        else if (IsTagView)
        {
            ContextMenuActions = new ObservableCollection<ContextMenuAction>
            {
                new() { Label = MacExplorer.Services.Impl.LocalizationText.Get("粘贴"), IconSvg = Icons.Paste, IsEnabled = _clipboardService?.GetPasteKind() is ClipboardPasteKind.InAppFiles or ClipboardPasteKind.ExternalFiles, Execute = PasteAsync },
                new() { Label = MacExplorer.Services.Impl.LocalizationText.Get("刷新"), IconSvg = Icons.Refresh, Execute = RefreshAsync }
            };
        }
        else if (IsAiView)
        {
            ContextMenuActions = new ObservableCollection<ContextMenuAction>();
        }
        else
        {
            ContextMenuActions = new ObservableCollection<ContextMenuAction>(await BuildBackgroundContextMenuAsync());
        }

        IsContextMenuVisible = true;
    }

    // ── Direct menu builders (no service dependency) ──────────────

    public async Task<IReadOnlyList<ContextMenuAction>> LoadCompleteFileContextMenuAsync(FileSystemEntry entry, bool preserveGitMenu = false)
        => IsBrowseOnly ? [] : await BuildFileContextMenuAsync(entry, includeDynamicActions: true,
            preserveGitMenu ? _contextGitMenu : BuildGitMenuForEntry(entry));

    private async Task<List<ContextMenuAction>> BuildFileContextMenuAsync(
        FileSystemEntry entry,
        bool includeDynamicActions, ContextMenuAction? gitMenu)
    {
        var actions = new List<ContextMenuAction>();
        var contextEntries = GetSelectedContextEntries(entry);
        var contextPaths = contextEntries.Where(IsUsableLocalEntry).Select(item => item.FullPath).ToArray();
        var isRemote = VirtualPath.IsRemotePath(entry.FullPath);
        var builtInStates = await GetBuiltInOpenWithStatesAsync();
        if (entry.SearchMatches.Count > 0)
            actions.Add(new ContextMenuAction { Label = LocalizationText.Get("content.matches"), Execute = async () =>
            {
                if (_topLevelWindow != null) await new MacExplorer.Views.Dialogs.ContentMatchDialog(entry, SearchQuery).ShowDialog(_topLevelWindow);
            } });

        // Open
        var defaultAppPaths = isRemote || _contextMenuService == null
            || (contextEntries.Count == 1 && (entry.IsDirectory || _archiveService?.IsArchiveFile(entry.FullPath) == true))
            ? []
            : contextEntries.Where(item => !item.IsDirectory && IsUsableLocalEntry(item))
                .Select(item => item.FullPath).ToArray();
        actions.Add(new ContextMenuAction
        {
            Label = MacExplorer.Services.Impl.LocalizationText.Get("打开"),
            IconSvg = Icons.Open,
            LoadIconGroupAsync = defaultAppPaths.Length > 0 && _contextMenuService != null
                ? () => _contextMenuService.GetDefaultApplicationIconsAsync(defaultAppPaths)
                : null,
            Execute = () => OpenEntriesAsync(contextEntries)
        });

        var contextDirectories = contextEntries.Where(e => e.IsDirectory && !e.IsApplication && e.IconKey != "app-bundle").ToList();
        if (contextDirectories.Count > 0)
        {
            actions.Add(new ContextMenuAction
            {
                Label = MacExplorer.Services.Impl.LocalizationText.Get("在新页签中打开"),
                Execute = async () =>
                {
                    if (_topLevelWindow is MacExplorer.Views.MainWindow mainWindow)
                    {
                        foreach (var dir in contextDirectories)
                            await mainWindow.OpenNewTabAsync(dir.FullPath);
                    }
                }
            });
        }

        if (_contextMenuService != null && includeDynamicActions)
        {
            var openWith = isRemote
                ? await BuildOpenWithActionsForRemoteAsync(entry)
                : await _contextMenuService.GetOpenWithActionsAsync(entry.FullPath, contextPaths);
            if (!isRemote && _launcherService != null)
                openWith = [.. openWith, .. BuildDisabledBuiltInOpenWithActions(entry, builtInStates, contextPaths)];
            if (!isRemote)
                openWith = WrapCloudOpenWithActions(entry, openWith);
            if (openWith.Count > 0)
            {
                actions.Add(new ContextMenuAction
                {
                    Label = MacExplorer.Services.Impl.LocalizationText.Get("打开方式"),
                    IconSvg = AppIcons.Apps,
                    SubItems = openWith
                });
            }
        }
        else if (_contextMenuService != null)
        {
            actions.Add(new ContextMenuAction
            {
                Label = MacExplorer.Services.Impl.LocalizationText.Get("打开方式"),
                IconSvg = AppIcons.Apps,
                SubItems =
                [
                    new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("正在加载…"), IsEnabled = false }
                ]
            });
        }

        if (entry.IsDirectory && (entry.IsApplication || entry.IconKey == "app-bundle") && !isRemote)
        {
            actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("显示包内容"), IconSvg = Icons.Folder, Execute = () => NavigateToAsync(entry.FullPath) });
        }

        actions.Add(ContextMenuAction.Separator);

        var cloudDownloadingSelection = contextEntries.Any(IsEntryDownloadingFromCloud);
        var cloudBlockedCopy = ShouldBlockAnyCloudAction(contextEntries, CloudFileAction.Copy);
        var cloudBlockedCompress = ShouldBlockAnyCloudAction(contextEntries, CloudFileAction.Compress);
        var cloudBlockedRename = ShouldBlockAnyCloudAction(contextEntries, CloudFileAction.Rename);
        var cloudBlockedDelete = ShouldBlockAnyCloudAction(contextEntries, CloudFileAction.Delete);
        var cloudBlockedCut = ShouldBlockAnyCloudAction(contextEntries, CloudFileAction.CutMark);

        var cloudActions = BuildCloudContextMenuActions(entry);
        if (cloudActions.Count > 0)
        {
            actions.AddRange(cloudActions);
            actions.Add(ContextMenuAction.Separator);
        }

        // File operations
        actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("拷贝"), IconSvg = Icons.Copy, ShortcutId = ShortcutIds.Copy, IsQuickAction = true, IsEnabled = !cloudBlockedCopy, Execute = () => { CopySelected(); return Task.CompletedTask; } });
        actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("剪切"), IconSvg = Icons.Cut, ShortcutId = ShortcutIds.Cut, IsQuickAction = true, IsEnabled = !cloudBlockedCut, Execute = () => { CutSelected(); return Task.CompletedTask; } });

        var batchSelection = SelectedEntries.Count > 1 && _selectedEntriesSet.Contains(entry);
        actions.Add(new ContextMenuAction { Label = batchSelection ? MacExplorer.Services.Impl.LocalizationText.Get("重命名 {0} 项…", SelectedEntries.Count) : MacExplorer.Services.Impl.LocalizationText.Get("重命名"),
            IconSvg = Icons.Rename, ShortcutText = "↩",
            IsEnabled = !cloudBlockedRename && (!batchSelection || CanBatchRename),
            Execute = () => { if (batchSelection) RaiseRequestBatchRename(); else _fileOps.RaiseRequestRename(entry); return Task.CompletedTask; } });

        var operationEntries = NormalizeTreeOperationEntries(contextEntries);
        var canUseLocalFileTools = !isRemote
            && !entry.IsVirtual
            && !IsArchiveView
            && operationEntries.All(IsUsableLocalEntry);

        actions.Add(BuildMoveToContextMenuAction(entry, canUseLocalFileTools && !cloudDownloadingSelection));
        if (canUseLocalFileTools && !IsTrashActive && !IsBrowseOnly
            && operationEntries.All(item => Path.IsPathFullyQualified(item.FullPath)))
        {
            var paths = operationEntries.Select(item => item.FullPath).ToArray();
            var sendItems = new List<ContextMenuAction>();
            if (_airDropService?.IsSupported == true)
                sendItems.Add(new ContextMenuAction
                {
                    Label = LocalizationText.Get("airdrop.send"),
                    IconImage = AirDropIcon.Value,
                    Tag = "airdrop-send",
                    Execute = () =>
                    {
                        // Let the context menu close before AppKit presents its sharing sheet.
                        Dispatcher.UIThread.Post(() => _ = SendAirDropAsync(paths));
                        return Task.CompletedTask;
                    }
                });
            if (LocalSend is { Enabled: true } localSend)
                sendItems.Add(new ContextMenuAction
                {
                    Label = LocalizationText.Get("localsend.send_by_ip"),
                    IconImage = LocalSendIcon.Value,
                    Tag = "localsend-manual",
                    Execute = async () =>
                    {
                        if (_topLevelWindow is not { IsVisible: true } owner) return;
                        var peer = await new LocalSendAddressDialog(localSend).ShowDialog<LocalSendDevice?>(owner);
                        if (peer != null) _ = localSend.SendAsync(peer, paths);
                    }
                });
            if (sendItems.Count > 0)
                actions.Add(new ContextMenuAction
                {
                    Label = LocalizationText.Get("发送"),
                    IconSvg = Icons.Send,
                    SubItems = sendItems
                });
        }

        actions.Add(new ContextMenuAction
        {
            Label = MacExplorer.Services.Impl.LocalizationText.Get("删除"),
            IconSvg = Icons.Delete,
            ShortcutId = ShortcutIds.Trash,
            IsQuickAction = true,
            IsEnabled = !cloudBlockedDelete,
            Execute = () =>
        {
            if (!_selectedEntriesSet.Contains(entry)) { ClearSelection(); SelectedEntries.Add(entry); }
            return RequestDeleteSelectedAsync();
        }
        });

        actions.Add(ContextMenuAction.Separator);

        actions.AddRange(BuildPluginContextMenus(entry));

        // Archive (skip for remote paths)
        if (!isRemote)
        {
            if (_archiveService?.IsArchiveFile(entry.FullPath) == true)
                actions.Add(BuildExtractContextMenuAction(entry));
            else
                actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("压缩"), IconSvg = AppIcons.Compress, IsEnabled = !cloudBlockedCompress && !cloudDownloadingSelection, Execute = () => { ShowCompressDialog(); return Task.CompletedTask; } });
        }

        actions.Add(ContextMenuAction.Separator);
        actions.Add(new ContextMenuAction
        {
            Label = MacExplorer.Services.Impl.LocalizationText.Get("复制路径"),
            IconSvg = Icons.CopyPath,
            ShortcutId = ShortcutIds.CopyPath,
            Execute = () => CopyPathsAsync(contextEntries)
        });

        if (!entry.IsVirtual && !isRemote && Path.IsPathFullyQualified(entry.FullPath)
            && (IsTagView || (IsSearchMode && !_search.WasHomePageBeforeSearch
            && Path.IsPathFullyQualified(CurrentPath) && Path.IsPathFullyQualified(SearchScopePath)
            && !PlatformPath.PathsEqual(Path.GetDirectoryName(entry.FullPath) ?? string.Empty,
                Path.TrimEndingDirectorySeparator(SearchScopePath))
            && entry.FullPath.StartsWith(Path.EndsInDirectorySeparator(SearchScopePath)
                    ? SearchScopePath : SearchScopePath + Path.DirectorySeparatorChar,
                PlatformPath.Comparison))))
        {
            actions.Add(new ContextMenuAction
            {
                Label = MacExplorer.Services.Impl.LocalizationText.Get("打开文件所在目录"),
                Execute = () => RevealEntryInParentAsync(entry)
            });
        }

        // Finder/Terminal actions (skip for remote paths)
        if (!isRemote)
        {
            actions.Add(ContextMenuAction.Separator);
            if (_launcherService != null)
            {
                if (!OperatingSystem.IsWindows() && builtInStates.RevealInFinder)
                    actions.Add(BuildRevealInFinderAction(entry.FullPath, contextPaths));
                if (DistributionChannel.SupportsSystemIntegration && builtInStates.OpenInTerminal)
                    actions.Add(BuildOpenInTerminalAction(GetTerminalDirectoryPath(entry)));
            }
            if (_contextMenuService != null && includeDynamicActions)
                actions.AddRange(await _contextMenuService.GetTopLevelOpenWithActionsAsync(entry.FullPath, contextPaths));
        }
        else if (includeDynamicActions)
        {
            var topLevelOpenWith = await BuildTopLevelOpenWithActionsForRemoteAsync(entry);
            if (topLevelOpenWith.Count > 0)
            {
                actions.Add(ContextMenuAction.Separator);
                actions.AddRange(topLevelOpenWith);
            }
        }

        // Pin (skip for remote paths)
        if (entry.IsDirectory && includeDynamicActions && !isRemote)
        {
            actions.Add(ContextMenuAction.Separator);
            var isPinned = await _fileOps.IsFolderPinnedAsync(entry.FullPath);
            actions.Add(new ContextMenuAction
            {
                Label = MacExplorer.Services.Impl.LocalizationText.Get(isPinned ? "取消固定" : "固定到常用位置"),
                IconSvg = Icons.Pin,
                Execute = isPinned
                    ? () => UnpinFolderAsync(entry.FullPath)
                    : () => PinFolderAsync(entry.FullPath, entry.Name)
            });
        }

        if (!isRemote && !IsArchiveView)
        {
            actions.Add(await BuildTagsContextMenuAsync(entry));
            if (gitMenu != null) actions.Add(gitMenu);
        }

        // Info
        actions.Add(ContextMenuAction.Separator);
        actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("查看文件信息"), IconSvg = Icons.Info, ShortcutId = ShortcutIds.Info, Execute = () => ShowMetadataCommand.ExecuteAsync(entry) });

        return actions;
    }

    private async Task<(bool RevealInFinder, bool OpenInTerminal)> GetBuiltInOpenWithStatesAsync()
    {
        if (OpenWithApps is not { } openWith)
            return (!OperatingSystem.IsWindows(), true);

        var topLevel = await openWith.GetTopLevelAppsAsync();
        return (
            !OperatingSystem.IsWindows() && topLevel.Any(app => BuiltInOpenWithActions.IsRevealInFinder(app.BundleId)),
            topLevel.Any(app => BuiltInOpenWithActions.IsOpenInTerminal(app.BundleId)));
    }

    private IReadOnlyList<ContextMenuAction> BuildDisabledBuiltInOpenWithActions(
        FileSystemEntry entry,
        (bool RevealInFinder, bool OpenInTerminal) states,
        IReadOnlyList<string>? allPaths = null)
    {
        var includeRevealInFinder = !OperatingSystem.IsWindows() && !states.RevealInFinder;
        var includeOpenInTerminal = DistributionChannel.SupportsSystemIntegration && !states.OpenInTerminal;
        if (!includeRevealInFinder && !includeOpenInTerminal)
            return [];

        var actions = new List<ContextMenuAction>();
        if (includeRevealInFinder)
            actions.Add(BuildRevealInFinderAction(entry.FullPath, allPaths));
        if (includeOpenInTerminal)
            actions.Add(BuildOpenInTerminalAction(GetTerminalDirectoryPath(entry)));
        return actions;
    }

    private ContextMenuAction BuildRevealInFinderAction(string path, IReadOnlyList<string>? allPaths = null)
    {
        var targetPaths = allPaths is { Count: > 0 } ? allPaths : [path];
        return new ContextMenuAction
        {
            Label = LocalizationText.Get(BuiltInOpenWithActions.RevealInFinderLabel),
            IconSvg = Icons.Finder,
            LoadIconBase64Async = OpenWithApps is not { } openWith
                ? null
                : () => openWith.GetAppIconBase64Async(BuiltInOpenWithActions.RevealInFinderBundleId),
            Execute = () => _launcherService!.RevealInFinderAsync(targetPaths)
        };
    }

    private ContextMenuAction BuildOpenInTerminalAction(string directoryPath)
    {
        return new ContextMenuAction
        {
            Label = OperatingSystem.IsWindows()
                ? BuiltInOpenWithActions.WindowsTerminalLabel
                : LocalizationText.Get(BuiltInOpenWithActions.OpenInTerminalLabel),
            IconSvg = Icons.Terminal,
            LoadIconBase64Async = OpenWithApps is not { } openWith
                ? null
                : () => openWith.GetAppIconBase64Async(BuiltInOpenWithActions.OpenInTerminalBundleId),
            Execute = () => _launcherService!.OpenInTerminalAsync(directoryPath)
        };
    }

    private static string GetTerminalDirectoryPath(FileSystemEntry entry)
        => entry.IsDirectory ? entry.FullPath : Path.GetDirectoryName(entry.FullPath) ?? entry.FullPath;

    private async Task<List<ContextMenuAction>> BuildBackgroundOpenWithSubmenuAsync(
        string currentPath,
        (bool RevealInFinder, bool OpenInTerminal) builtInStates)
    {
        if (OpenWithApps is not { } openWith || _launcherService == null)
            return [];

        var actions = new List<ContextMenuAction>();
        foreach (var app in await openWith.GetSubmenuAppsAsync())
        {
            if (BuiltInOpenWithActions.IsBuiltIn(app.BundleId))
                continue;

            var configuredApp = app;
            actions.Add(new ContextMenuAction
            {
                Label = configuredApp.Label,
                IconSvg = Icons.Open,
                LoadIconBase64Async = () => openWith.GetAppIconBase64Async(configuredApp.BundleId),
                Execute = () => _launcherService.OpenFileWithAppAsync(currentPath, configuredApp.BundleId)
            });
        }

        if (DistributionChannel.SupportsSystemIntegration && !builtInStates.OpenInTerminal)
            actions.Add(BuildOpenInTerminalAction(currentPath));

        return actions;
    }

    private async Task<IReadOnlyList<ContextMenuAction>> BuildOpenWithActionsForRemoteAsync(FileSystemEntry entry)
    {
        if (RemoteEdits == null || RemoteConnections == null || OpenWithApps is not { } openWith || _launcherService == null)
            return [];

        try
        {
            var actions = new List<ContextMenuAction>();

            foreach (var app in await openWith.GetSubmenuAppsAsync())
            {
                if (BuiltInOpenWithActions.IsBuiltIn(app.BundleId))
                    continue;
                actions.Add(BuildRemoteOpenWithAction(entry, app, app.Label));
            }
            return actions;
        }
        catch (Exception ex)
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("准备文件失败: {0}", ex.Message);
            return [];
        }
    }

    private async Task<IReadOnlyList<ContextMenuAction>> BuildTopLevelOpenWithActionsForRemoteAsync(
        FileSystemEntry entry)
    {
        if (RemoteEdits == null || RemoteConnections == null
            || OpenWithApps is not { } openWith || _launcherService == null)
            return [];

        try
        {
            return (await openWith.GetTopLevelAppsAsync())
                .Where(app => !BuiltInOpenWithActions.IsBuiltIn(app.BundleId))
                .Select(app => BuildRemoteOpenWithAction(entry, app, LocalizationText.Get("在 {0} 中打开", app.DisplayLabel)))
                .ToList();
        }
        catch (Exception ex)
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("准备打开方式失败: {0}", ex.Message);
            return [];
        }
    }

    private ContextMenuAction BuildRemoteOpenWithAction(
        FileSystemEntry entry,
        OpenWithApp app,
        string label)
    {
        var bundleId = app.BundleId;
        return new ContextMenuAction
        {
            Label = label,
            IconSvg = Icons.Open,
            LoadIconBase64Async = () => OpenWithApps!.GetAppIconBase64Async(bundleId),
            Execute = async () =>
            {
                try
                {
                    var (serverId, remotePath) = VirtualPath.ParseRemotePath(entry.FullPath);
                    StatusText = MacExplorer.Services.Impl.LocalizationText.Get("正在下载 {0}...", entry.Name);
                    var localPath = await RemoteEdits!.DownloadForEditAsync(remotePath, serverId);
                    RemoteEdits.WatchForChanges(localPath, remotePath, serverId);
                    StatusText = "";
                    await _launcherService!.OpenFileWithAppAsync(localPath, bundleId);
                }
                catch (Exception ex)
                {
                    StatusText = MacExplorer.Services.Impl.LocalizationText.Get("打开失败: {0}", ex.Message);
                }
            }
        };
    }

    public async Task<IReadOnlyList<ContextMenuAction>> LoadCompleteBackgroundContextMenuAsync()
        => IsBrowseOnly || IsTrashActive || IsArchiveView || IsTagView || IsAiView
            ? ContextMenuActions.ToArray() : await BuildBackgroundContextMenuAsync();

    private async Task<List<ContextMenuAction>> BuildBackgroundContextMenuAsync()
    {
        var actions = new List<ContextMenuAction>();
        var currentPath = _navigation.CurrentPath;

        await LoadNewItemActionsAsync();
        actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("新建"), IconSvg = AppIcons.Plus, SubItems = NewItemActions });

        actions.Add(ContextMenuAction.Separator);

        actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("粘贴"), IconSvg = Icons.Paste, ShortcutId = ShortcutIds.Paste, IsQuickAction = true, IsEnabled = _clipboardService?.HasPasteableContent ?? false, Execute = () => PasteCommand.ExecuteAsync(null) });

        actions.Add(ContextMenuAction.Separator);

        actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("刷新"), IconSvg = Icons.Refresh, ShortcutId = ShortcutIds.Refresh, Execute = () => RefreshCommand.ExecuteAsync(null) });

        var builtInStates = await GetBuiltInOpenWithStatesAsync();

        if (DistributionChannel.SupportsSystemIntegration && _launcherService != null && builtInStates.OpenInTerminal)
        {
            actions.Add(ContextMenuAction.Separator);
            actions.Add(BuildOpenInTerminalAction(currentPath));
        }

        if (_contextMenuService != null)
            actions.AddRange(await _contextMenuService.GetTopLevelOpenWithActionsAsync(currentPath));

        var openWithSubmenu = await BuildBackgroundOpenWithSubmenuAsync(currentPath, builtInStates);
        if (openWithSubmenu.Count > 0)
        {
            actions.Add(ContextMenuAction.Separator);
            actions.Add(new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("打开方式"), IconSvg = AppIcons.Apps, SubItems = openWithSubmenu });
        }

        actions.Add(ContextMenuAction.Separator);
        actions.Add(new ContextMenuAction
        {
            Label = MacExplorer.Services.Impl.LocalizationText.Get("复制路径"),
            IconSvg = Icons.CopyPath,
            ShortcutId = ShortcutIds.CopyPath,
            Execute = () => _clipboardService?.CopyTextAsync(currentPath) ?? Task.CompletedTask
        });

        var gitMenu = BuildBackgroundGitMenu();
        if (gitMenu != null) { actions.Add(ContextMenuAction.Separator); actions.Add(gitMenu); }
        var pluginBgMenus = BuildDynamicPluginMenusForBackground();
        if (pluginBgMenus.Count > 0)
        {
            if (gitMenu == null) actions.Add(ContextMenuAction.Separator);
            actions.AddRange(pluginBgMenus);
        }
        return actions;
    }

    private List<ContextMenuAction> BuildTrashFileContextMenu(FileSystemEntry entry)
    {
        return
        [
            new ContextMenuAction
            {
                Label = MacExplorer.Services.Impl.LocalizationText.Get("永久删除"),
                IconSvg = Icons.Delete,
                Execute = () => PermanentlyDeleteContextEntriesAsync(entry)
            }
        ];
    }

    private IReadOnlyList<FileSystemEntry> GetContextEntries(FileSystemEntry entry)
        => NormalizeTreeOperationEntries(GetSelectedContextEntries(entry));

    private IReadOnlyList<FileSystemEntry> GetSelectedContextEntries(FileSystemEntry entry)
        => _selectedEntriesSet.Contains(entry) && SelectedEntries.Count > 0
            ? SelectedEntries.ToArray()
            : [entry];

    private static bool IsUsableLocalEntry(FileSystemEntry entry)
        => !string.IsNullOrWhiteSpace(entry.FullPath)
            && !entry.IsVirtual
            && !VirtualPath.IsRemotePath(entry.FullPath);

    private ContextMenuAction BuildMoveToContextMenuAction(FileSystemEntry entry, bool isEnabled)
    {
        var destinations = BuildMoveDestinationActions(entry, isEnabled);
        return new ContextMenuAction
        {
            Label = MacExplorer.Services.Impl.LocalizationText.Get("移动到"),
            IsEnabled = isEnabled,
            SubItems = destinations
        };
    }

    private IReadOnlyList<ContextMenuAction> BuildMoveDestinationActions(FileSystemEntry entry, bool isEnabled)
    {
        if (!isEnabled)
            return [new ContextMenuAction { Label = MacExplorer.Services.Impl.LocalizationText.Get("此项目无法移动"), IsEnabled = false }];

        var selectedEntries = GetContextEntries(entry);
        var destinations = new List<(string Path, string DisplayName)>();

        foreach (var pinnedFolder in AllPinnedFolders)
            AddMoveDestination(destinations, pinnedFolder.FolderPath, pinnedFolder.DisplayName);

        var home = _fileService.HomeDirectory;
        AddMoveDestination(destinations, Path.Combine(home, "Desktop"), "桌面");
        AddMoveDestination(destinations, Path.Combine(home, "Documents"), "文稿");
        AddMoveDestination(destinations, Path.Combine(home, "Downloads"), "下载");

        var actions = destinations
            .Where(destination => CanMoveEntriesTo(selectedEntries, destination.Path))
            .GroupBy(destination => destination.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Select(destination => new ContextMenuAction
            {
                Label = destination.DisplayName,
                IconSvg = Icons.Folder,
                Execute = () => MoveContextEntriesToAsync(entry, destination.Path)
            })
            .ToList();

        if (actions.Count > 0)
            actions.Add(ContextMenuAction.Separator);

        actions.Add(new ContextMenuAction
        {
            Label = MacExplorer.Services.Impl.LocalizationText.Get("选取…"),
            IconSvg = Icons.Folder,
            Execute = () => PickMoveDestinationAsync(entry)
        });

        return actions;
    }

    private static void AddMoveDestination(
        ICollection<(string Path, string DisplayName)> destinations,
        string path,
        string displayName)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;

        destinations.Add((path, string.IsNullOrWhiteSpace(displayName) ? Path.GetFileName(path) : displayName));
    }

    private static bool CanMoveEntriesTo(IReadOnlyList<FileSystemEntry> entries, string targetPath)
    {
        var normalizedTarget = Path.GetFullPath(targetPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        return entries.All(entry =>
        {
            var normalizedSource = Path.GetFullPath(entry.FullPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (string.Equals(normalizedSource, normalizedTarget, StringComparison.OrdinalIgnoreCase))
                return false;

            return !entry.IsDirectory
                || !normalizedTarget.StartsWith(normalizedSource + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        });
    }

    private async Task PickMoveDestinationAsync(FileSystemEntry entry)
    {
        var storage = _topLevelWindow?.StorageProvider;
        if (storage == null)
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("无法打开文件夹选择器");
            return;
        }

        IsContextMenuVisible = false;
        var folders = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = MacExplorer.Services.Impl.LocalizationText.Get("移动到"),
            AllowMultiple = false
        });
        var targetPath = folders.FirstOrDefault()?.Path.LocalPath;
        if (string.IsNullOrWhiteSpace(targetPath))
            return;

        await MoveContextEntriesToAsync(entry, targetPath);
    }

    private async Task MoveContextEntriesToAsync(FileSystemEntry entry, string targetPath)
    {
        var entries = GetContextEntries(entry);
        if (!Directory.Exists(targetPath) || !CanMoveEntriesTo(entries, targetPath))
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("无法移动到这个位置");
            return;
        }

        IsContextMenuVisible = false;
        await MoveEntriesAsync(entries, new FileSystemEntry
        {
            FullPath = targetPath,
            Name = Path.GetFileName(targetPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            IsDirectory = true,
            IconKey = "folder"
        });
    }

    private async Task PermanentlyDeleteContextEntriesAsync(FileSystemEntry entry)
    {
        var entries = GetContextEntries(entry);
        if (entries.Count == 0 || entries.Any(item => !IsUsableLocalEntry(item)))
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("此项目无法永久删除");
            return;
        }

        IsContextMenuVisible = false;
        if (_topLevelWindow == null)
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("无法显示永久删除确认窗口");
            return;
        }

        var subject = entries.Count == 1
            ? MacExplorer.Services.Impl.LocalizationText.Get("confirm.item_quote", entries[0].Name)
            : MacExplorer.Services.Impl.LocalizationText.Get("confirm.selected_items", entries.Count);
        var message = MacExplorer.Services.Impl.LocalizationText.Get("confirm.permanent_delete_message", subject);
        var dialog = new ConfirmDialog("ui.358", message, "ui.358", isDanger: true);
        if (!await dialog.ShowDialog<bool>(_topLevelWindow))
            return;

        try { await PermanentlyDeleteCheckedAsync(entries); }
        catch (Exception ex)
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("永久删除失败: {0}", ex.Message);
        }
    }

    public async Task PermanentlyDeleteCheckedAsync(IReadOnlyList<FileSystemEntry> entries)
    {
        if (IsBrowseOnly || entries.Count == 0 || entries.Any(item => !IsUsableLocalEntry(item)))
            throw new InvalidOperationException("当前文件无法永久删除。");
        if (_fileService is CompositeFileService composite)
            await composite.PermanentlyDeleteBatchAsync(entries.Select(item => item.FullPath).ToArray());
        else
            foreach (var item in entries) await _fileService.DeletePermanentlyAsync(item.FullPath);
        ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        await LoadDirectoryContentsAsync(forceRefresh: true);
        StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已永久删除");
    }

    private List<ContextMenuAction> BuildTrashBackgroundContextMenu()
    {
        return
        [
            new ContextMenuAction
            {
                Label = MacExplorer.Services.Impl.LocalizationText.Get("清倒废纸篓"),
                IconSvg = Icons.Delete,
                Execute = () => EmptyTrashFromMenuAsync(preserveScroll: false)
            }
        ];
    }

    internal async Task EmptyTrashFromMenuAsync(bool preserveScroll = false)
    {
        if (!_fileService.CanEmptyTrashDirectly)
        {
            await PromptFullDiskAccessForTrashAsync();
            return;
        }
        try
        {
            await _fileService.EmptyTrashAsync();
            if (preserveScroll) ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            await LoadDirectoryContentsAsync(forceRefresh: true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (FullDiskAccessRequiredException)
        {
            await PromptFullDiskAccessForTrashAsync();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to empty Trash");
            StatusText = LocalizationText.Get("operation.empty_trash_failed", FileOperationErrors.FormatUserMessage(ex));
        }
    }

    private async Task PromptFullDiskAccessForTrashAsync()
    {
        if (_topLevelWindow == null)
        {
            StatusText = LocalizationText.Get("operation.empty_trash_fda_message");
            return;
        }
        var dialog = new ConfirmDialog(
            "operation.empty_trash_fda_title",
            "operation.empty_trash_fda_message",
            "operation.open_system_settings");
        if (!await dialog.ShowDialog<bool>(_topLevelWindow))
            return;
        if (_launcherService == null) return;
        try { await _launcherService.OpenFullDiskAccessSettingsAsync(); }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to open Full Disk Access settings");
            StatusText = ex.Message;
        }
    }

    private async Task<List<ContextMenuAction>> WireUpContextMenuActionsAsync(IReadOnlyList<ContextMenuAction> actions, FileSystemEntry entry)
    {
        var result = new List<ContextMenuAction>();
        foreach (var action in actions)
        {
            if (action.IsSeparator)
            {
                result.Add(action);
                continue;
            }
            if (action.Label == "打开")
            {
                var contextEntries = GetSelectedContextEntries(entry);
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsEnabled = action.IsEnabled,
                    IconBase64 = action.IconBase64,
                    LoadIconBase64Async = action.LoadIconBase64Async,
                    LoadIconGroupAsync = action.LoadIconGroupAsync,
                    Execute = () => OpenEntriesAsync(contextEntries)
                });
            }
            else if (action.Label == "显示包内容")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    IsEnabled = action.IsEnabled,
                    Execute = () => NavigateToAsync(entry.FullPath)
                });
            }
            else if (action.Label == "查看文件信息")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsEnabled = action.IsEnabled,
                    Execute = () => ShowMetadataCommand.ExecuteAsync(entry)
                });
            }
            else if (action.Label == "拷贝")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsQuickAction = action.IsQuickAction,
                    Execute = async () => { _fileOps.CopySelectedCommand.Execute(NormalizeTreeOperationEntries(SelectedEntries)); await Task.CompletedTask; }
                });
            }
            else if (action.Label == "剪切")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsQuickAction = action.IsQuickAction,
                    Execute = () => { CutSelected(); return Task.CompletedTask; }
                });
            }
            else if (action.Label == "粘贴")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsQuickAction = action.IsQuickAction,
                    IsEnabled = _clipboardService?.HasPasteableContent ?? false,
                    Execute = () => PasteCommand.ExecuteAsync(null)
                });
            }
            else if (action.ShortcutId == ShortcutIds.Trash || action.Label == "删除")
            {
                result.Add(new ContextMenuAction
                {
                    Label = MacExplorer.Services.Impl.LocalizationText.Get("删除"),
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsQuickAction = action.IsQuickAction,
                    Execute = () =>
                    {
                        if (!_selectedEntriesSet.Contains(entry))
                        {
                            SelectedEntries.Clear();
                            SelectedEntries.Add(entry);
                        }
                        return RequestDeleteSelectedAsync();
                    }
                });
            }
            else if (action.Label == "重命名")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsQuickAction = action.IsQuickAction,
                    Execute = () =>
                    {
                        _fileOps.RaiseRequestRename(entry);
                        return Task.CompletedTask;
                    }
                });
            }
            else if (action.Label == "解压")
            {
                result.Add(BuildExtractContextMenuAction(entry));
            }
            else if (action.Label == "压缩")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    Execute = () => { ShowCompressDialog(); return Task.CompletedTask; }
                });
            }
            else if (action.Label == "固定到常用位置" || action.Label == "取消固定")
            {
                var isPinned = await _fileOps.IsFolderPinnedAsync(entry.FullPath);
                result.Add(new ContextMenuAction
                {
                    Label = MacExplorer.Services.Impl.LocalizationText.Get(isPinned ? "取消固定" : "固定到常用位置"),
                    IconSvg = Icons.Pin,
                    Execute = isPinned
                        ? () => UnpinFolderAsync(entry.FullPath)
                        : () => PinFolderAsync(entry.FullPath, entry.Name)
                });
            }
            else
            {
                result.Add(action);
            }
        }

        if (!VirtualPath.IsRemotePath(entry.FullPath) && !IsArchiveView)
            result.Add(await BuildTagsContextMenuAsync(entry));

        return result;
    }

    private List<ContextMenuAction> WireUpBackgroundContextMenuActions(IReadOnlyList<ContextMenuAction> actions)
    {
        var result = new List<ContextMenuAction>();
        foreach (var action in actions)
        {
            if (action.IsSeparator) { result.Add(action); continue; }

            if (action.Label == "新建文件夹")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    Execute = () => CreateNewFolderCommand.ExecuteAsync(null)
                });
            }
            else if (action.Label == "新建文件")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    Execute = () => CreateNewFileCommand.ExecuteAsync(null)
                });
            }
            else if (action.Label == "粘贴")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    IsQuickAction = action.IsQuickAction,
                    IsEnabled = _clipboardService?.HasPasteableContent ?? false,
                    Execute = () => PasteCommand.ExecuteAsync(null)
                });
            }
            else if (action.Label == "刷新")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    ShortcutId = action.ShortcutId,
                    ShortcutText = action.ShortcutText,
                    Execute = () => RefreshCommand.ExecuteAsync(null)
                });
            }
            else
            {
                result.Add(action);
            }
        }
        return result;
    }

    private List<ContextMenuAction> WireUpTrashFileContextMenuActions(IReadOnlyList<ContextMenuAction> actions, FileSystemEntry entry)
    {
        var result = new List<ContextMenuAction>();
        foreach (var action in actions)
        {
            if (action.IsSeparator) { result.Add(action); continue; }
            if (action.Label == "永久删除")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    Execute = () => PermanentlyDeleteContextEntriesAsync(entry)
                });
            }
            else { result.Add(action); }
        }
        return result;
    }

    private List<ContextMenuAction> WireUpTrashBackgroundContextMenuActions(IReadOnlyList<ContextMenuAction> actions)
    {
        var result = new List<ContextMenuAction>();
        foreach (var action in actions)
        {
            if (action.IsSeparator) { result.Add(action); continue; }
            if (action.Label == "清倒废纸篓")
            {
                result.Add(new ContextMenuAction
                {
                    Label = action.Label,
                    IconSvg = action.IconSvg,
                    Execute = () => EmptyTrashFromMenuAsync(preserveScroll: true)
                });
            }
            else { result.Add(action); }
        }
        return result;
    }

    [RelayCommand]
    public void CloseContextMenu()
    {
        IsContextMenuVisible = false;
        ContextMenuActions.Clear();
        ContextMenuEntry = null;
    }

    // ── Metadata ──

    [RelayCommand]
    public async Task ShowMetadataAsync(FileSystemEntry entry)
    {
        if (SelectedEntries.Count != 1 || !ReferenceEquals(SelectedEntries[0], entry))
            ReplaceSelection([entry], entry);

        IsInfoPanelVisible = true;
        await LoadMetadataAsync(entry);
    }

    private Task LoadMetadataAsync(FileSystemEntry entry)
    {
        if (_metadataService == null)
            return Task.CompletedTask;

        if (entry.IsDirectory)
        {
            _metadataLoadGeneration++;
            _metadataLoadPath = null;
            _metadataLoadTask = null;
            CurrentMetadata = null;
            return Task.CompletedTask;
        }

        if (CurrentMetadata?.FullPath == entry.FullPath)
            return Task.CompletedTask;

        if (string.Equals(_metadataLoadPath, entry.FullPath, StringComparison.Ordinal)
            && _metadataLoadTask is { IsCompleted: false } inFlight)
            return inFlight;

        var generation = ++_metadataLoadGeneration;
        _metadataLoadPath = entry.FullPath;
        _metadataLoadTask = LoadMetadataCoreAsync(entry, generation);
        return _metadataLoadTask;
    }

    private void QueueMetadataLoad(FileSystemEntry entry)
    {
        CancelQueuedMetadataLoad();
        _metadataLoadGeneration++;
        _metadataLoadPath = null;
        _metadataLoadTask = null;

        var cts = new CancellationTokenSource();
        _metadataLoadDebounceCts = cts;
        _ = QueueMetadataLoadCoreAsync(entry, cts);
    }

    private async Task QueueMetadataLoadCoreAsync(FileSystemEntry entry, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(SelectionMetadataDelayMs, cts.Token).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (!cts.IsCancellationRequested && IsInfoPanelVisible && SelectedEntries.Count == 1
                    && ReferenceEquals(SelectedEntries[0], entry))
                    _ = LoadMetadataAsync(entry);
            }, DispatcherPriority.Background);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_metadataLoadDebounceCts, cts))
                    _metadataLoadDebounceCts = null;
                cts.Dispose();
            }, DispatcherPriority.Background);
        }
    }

    private void CancelQueuedMetadataLoad()
    {
        _metadataLoadDebounceCts?.Cancel();
    }

    private async Task LoadMetadataCoreAsync(FileSystemEntry entry, int generation)
    {
        try
        {
            var metadata = await _metadataService!.GetMetadataAsync(entry.FullPath).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _metadataLoadGeneration)
                    CurrentMetadata = metadata;
            }, DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _metadataLoadGeneration)
                    StatusText = MacExplorer.Services.Impl.LocalizationText.Get("获取元数据失败: {0}", ex.Message);
            }, DispatcherPriority.Background);
        }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _metadataLoadGeneration)
                {
                    _metadataLoadPath = null;
                    _metadataLoadTask = null;
                }
            }, DispatcherPriority.Background);
        }
    }

    [RelayCommand]
    public void CloseMetadata()
    {
        IsMetadataPanelVisible = false;
        CancelQueuedMetadataLoad();
        _metadataLoadGeneration++;
        _metadataLoadPath = null;
        _metadataLoadTask = null;
        CurrentMetadata = null;
    }

    // ── File Operations ──

    [RelayCommand]
    public void CopySelected() => _ = CopySelectedAsync();

    internal async Task CopySelectedAsync()
    {
        if (!CanCopySelection) return;
        if (IsArchiveView)
        {
            await CopyArchiveSelectionAsync(SelectedEntries.ToArray());
            return;
        }
        var entries = NormalizeTreeOperationEntries(SelectedEntries);
        if (ShouldBlockAnyCloudAction(entries, CloudFileAction.Copy)) return;
        _fileOps.CopySelectedCommand.Execute(entries);
        StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已拷贝 {0} 项", entries.Count);
    }

    public Task CopyPathAsync() => CopyPathsAsync(SelectedEntries);

    internal Task<bool> CopyPathAsync(IReadOnlyCollection<FileSystemEntry> entries) => CopyPathsAsync(entries);

    internal static string JoinCopiedPaths(IEnumerable<FileSystemEntry> entries, string newLine)
        => string.Join(newLine, entries.Select(entry => entry.FullPath));

    private async Task<bool> CopyPathsAsync(IReadOnlyCollection<FileSystemEntry> entries)
    {
        if (_clipboardService == null) return false;

        var paths = entries.Count == 0
            ? CurrentPath
            : JoinCopiedPaths(entries, Environment.NewLine);
        if (string.IsNullOrWhiteSpace(paths)) return false;

        await _clipboardService.CopyTextAsync(paths);
        StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已复制路径");
        return true;
    }

    [RelayCommand]
    public void CutSelected()
    {
        if (IsBrowseOnly) return;
        if (SelectedEntries.Count == 0) return;
        var entries = NormalizeTreeOperationEntries(SelectedEntries);
        if (ShouldBlockAnyCloudAction(entries, CloudFileAction.CutMark)) return;
        _fileOps.CutSelectedFromTag(entries, CurrentTag);
        StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已剪切 {0} 项", entries.Count);
    }

    [RelayCommand]
    public async Task PasteAsync()
    {
        if (IsBrowseOnly || IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage || IsSettingsPage) return;
        if (_clipboardService == null) return;
        var destination = ActiveOperationDirectory;
        var searchAtPaste = IsSearchMode ? SearchQuery : null;
        if (_clipboardService.PendingFileCopy is { } copy)
        {
            try { if (!await copy || !IsPasteDestinationVisible(destination, searchAtPaste)) return; }
            catch { return; } // The copy action reports preparation errors.
        }
        if (IsArchiveView)
        {
            await PasteIntoZipAsync();
            return;
        }

        if (CurrentTag is { } tag)
        {
            var tagPasteKind = _clipboardService.GetPasteKind();
            if (tagPasteKind is ClipboardPasteKind.None or ClipboardPasteKind.Image) return;
            if (tagPasteKind == ClipboardPasteKind.ExternalFiles && !_clipboardService.TryAdoptExternalFiles())
            {
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("clipboard.files_unavailable");
                return;
            }
            var clipboard = _clipboardService.GetClipboardEntry();
            if (clipboard is { IsEmpty: false }) await PasteFilesIntoTagAsync(clipboard, tag);
            return;
        }

        if (IsHomePage || IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage || IsSettingsPage || string.IsNullOrWhiteSpace(_navigation.CurrentPath)) return;

        var kind = _clipboardService.GetPasteKind();
        if (kind == ClipboardPasteKind.None) return;

        if (kind == ClipboardPasteKind.Image)
        {
            await PasteImageFromClipboardAsync();
            return;
        }

        if (kind == ClipboardPasteKind.ExternalFiles && !_clipboardService.TryAdoptExternalFiles())
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("clipboard.files_unavailable");
            return;
        }
        if (!_clipboardService.HasClipboardFiles) return;
        if (CloudDrive.IsSupported && _clipboardService.GetClipboardEntry() is { IsEmpty: false } pendingCloudClip)
        {
            if (pendingCloudClip.Operation == ClipboardOperation.Cut)
            {
                if (ShouldBlockCloudPathsMove(pendingCloudClip.SourcePaths, destination)) return;
            }
            else if (pendingCloudClip.SourcePaths.Any(p => !Directory.Exists(p) && (CloudDrive.IsDownloading(p) || CloudDrive.IsCloudOnly(p))))
            {
                return;
            }
        }

        FileOperationResult? result = null;
        string status;
        try
        {
            await _fileOps.PasteAsync(destination, onResult: completed => result = completed);
            status = result is { Warnings.Count: > 0 }
                ? LocalizationText.Get("已粘贴 {0} 项；{1}", result.CompletedPaths.Count, string.Join("；", result.Warnings))
                : LocalizationText.Get("已粘贴");
        }
        catch (OperationCanceledException)
        {
            if (IsPasteDestinationVisible(destination, searchAtPaste))
                StatusText = LocalizationText.Get("粘贴已取消，已复制的文件保留在目标目录");
            return;
        }
        catch (Exception ex)
        {
            if (!IsPasteDestinationVisible(destination, searchAtPaste)) return;
            if (result is not { CompletedPaths.Count: > 0 })
            {
                StatusText = LocalizationText.Get("粘贴失败: {0}", FileOperationErrors.FormatUserMessage(ex));
                return;
            }
            status = result.FailedPaths.Count == 0
                ? LocalizationText.Get("已粘贴 {0} 项；{1}", result.CompletedPaths.Count, string.Join("；", result.Warnings))
                : LocalizationText.Get("粘贴未完整完成；已完成：{0}；{1}", string.Join("、", result.CompletedPaths), FileOperationErrors.FormatUserMessage(ex));
        }

        if (!IsPasteDestinationVisible(destination, searchAtPaste)) return;
        try
        {
            if (ViewMode == ViewMode.Column && FindColumnIndexByDirectory(destination) > 0)
                await RefreshDirectoryOrColumnAsync(destination);
            else
                await RefreshPastedFilesAsync(result?.CompletedPaths ?? []);
            if (IsPasteDestinationVisible(destination, searchAtPaste)) StatusText = status;
        }
        catch (Exception ex)
        {
            if (IsPasteDestinationVisible(destination, searchAtPaste)) StatusText = LocalizationText.Get("刷新失败: {0}", ex.Message);
        }
    }

    private bool IsPasteDestinationVisible(string destination, string? searchAtPaste = null)
        => !_disposed
            && (CurrentPath == destination || (ViewMode == ViewMode.Column && FindColumnIndexByDirectory(destination) >= 0))
            && (!IsSearchMode || SearchQuery == searchAtPaste);

    // Consume the request when the destination snapshot is published. A file watcher
    // can supersede the refresh started by paste while a large folder is still loading.
    private IReadOnlyList<string>? _pendingPastedPaths;

    private void QueuePastedSelection(IReadOnlyList<string> completedPaths)
    {
        _pendingPastedPaths = completedPaths.Count > 0 && (_settingsService?.Get(SelectAfterPasteSettingKey, true) ?? true)
            ? completedPaths : null;
    }

    private async Task RefreshPastedFilesAsync(IReadOnlyList<string> paths)
    {
        QueuePastedSelection(paths);
        if (IsSearchMode)
        {
            if (_pendingPastedPaths != null) await ExitSearchAsync();
            return;
        }
        ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        if (IsRemoteView) await RefreshRemoteDirectoryAsync();
        else await LoadDirectoryContentsAsync(forceRefresh: true);
    }

    private bool TrySelectPastedEntries()
    {
        if (_pendingPastedPaths is not { } paths) return false;
        _pendingPastedPaths = null;
        var requested = paths.ToHashSet(StringComparer.Ordinal);
        var visible = GetSelectableEntries().Where(entry => requested.Remove(entry.FullPath))
            .ToDictionary(entry => entry.FullPath, StringComparer.Ordinal);
        var selected = paths.Select(path => visible.GetValueOrDefault(path)).OfType<FileSystemEntry>().ToArray();
        if (selected.Length == 0) return false;
        ReplaceSelection(selected, selected[0]);
        ScrollToSelectionRequested?.Invoke();
        return true;
    }

    private async Task PasteImageFromClipboardAsync()
    {
        var targetPath = _navigation.CurrentPath;
        var searchAtPaste = IsSearchMode ? SearchQuery : null;
        bool IsTargetVisible() => IsPasteDestinationVisible(targetPath, searchAtPaste);
        try
        {
            var image = _clipboardService?.ReadExternalImage();
            if (image == null)
            {
                if (IsTargetVisible()) StatusText = MacExplorer.Services.Impl.LocalizationText.Get("无法读取剪贴板中的图片");
                return;
            }
            await _fileOps.PasteImageAsync(targetPath, image,
                msg => { if (IsTargetVisible()) SetStatusText(msg); },
                async createdName =>
                {
                    var refreshHere = IsTargetVisible();
                    _directoryChangeNotifier?.NotifyChanged([targetPath], refreshHere ? this : null);
                    if (!refreshHere) return;
                    var createdPath = _fileService.CombinePath(targetPath, createdName);
                    await RefreshPastedFilesAsync([createdPath]);
                    if (!IsTargetVisible()) return;
                    RefreshLocationStatus();
                });
        }
        catch (Exception ex)
        {
            if (IsTargetVisible()) StatusText = MacExplorer.Services.Impl.LocalizationText.Get("粘贴图片失败: {0}", ex.Message);
        }
    }

    // Delete confirmation dialog state
    [ObservableProperty]
    private bool _isDeleteConfirmDialogVisible;

    [ObservableProperty]
    private bool _isTagDeleteConfirmDialogVisible;

    public int DeleteConfirmItemCount { get; private set; }
    public string DeleteConfirmFirstItemName { get; private set; } = "";
    public bool DeleteConfirmIncludesRemoteFiles => _pendingDeleteEntries?.Any(entry => VirtualPath.IsRemotePath(entry.FullPath)) == true;
    public bool DeleteConfirmIncludesArchiveEntries => _pendingArchiveDeleteRevision != null;
    private FileSystemEntry[]? _pendingDeleteEntries;
    private bool _deleteInProgress;
    public FileTag? PendingDeleteTag { get; private set; }
    public string PendingDeleteTagName => PendingDeleteTag?.Name ?? "";

    [RelayCommand]
    public void ShowDeleteConfirmDialog()
        => _ = RequestDeleteSelectedAsync();

    // All existing menu/toolbar/keyboard entry points use the wrapper above.
    // Capture the selection before displaying a dialog or starting any I/O.
    public Task RequestDeleteSelectedAsync() => RequestDeleteEntriesAsync(SelectedEntries);

    internal async Task RequestDeleteEntriesAsync(IEnumerable<FileSystemEntry> selection)
    {
        if (IsBrowseOnly || _deleteInProgress || IsDeleteConfirmDialogVisible || (IsArchiveView && !CanModifyArchive)) return;
        var entries = NormalizeTreeOperationEntries(selection.Where(entry => !entry.IsVirtual)).ToArray();
        if (entries.Length == 0) return;
        if (ShouldBlockAnyCloudAction(entries, CloudFileAction.Delete)) return;
        IsContextMenuVisible = false;
        if (CurrentTag is { } tag)
        {
            _deleteInProgress = true;
            try { await SetFileTagAsync(entries.Select(entry => entry.FullPath).ToArray(), tag, false); }
            finally { _deleteInProgress = false; }
            return;
        }
        // SFTP ignores moveToTrash and deletes permanently. Never let a preference
        // intended for recoverable local Trash operations silence that warning.
        if (!IsArchiveView && !ConfirmBeforeTrash && !IsTrashActive && !entries.Any(entry => VirtualPath.IsRemotePath(entry.FullPath)))
        {
            await ExecuteDeleteSelectedAsync(entries);
            return;
        }

        _pendingArchiveDeleteRevision = IsArchiveView ? _writableZipRevision : null;
        _pendingDeleteEntries = entries;
        DeleteConfirmItemCount = entries.Length;
        DeleteConfirmFirstItemName = entries[0].Name;
        IsDeleteConfirmDialogVisible = true;
    }

    [RelayCommand]
    public async Task ConfirmDeleteSelectedAsync()
    {
        if (IsBrowseOnly) return;
        var entries = _pendingDeleteEntries;
        var zipRevision = _pendingArchiveDeleteRevision;
        CancelDeleteConfirmDialog();
        if (entries != null) await ExecuteDeleteSelectedAsync(entries, zipRevision);
    }

    [RelayCommand]
    public void CancelDeleteConfirmDialog()
    {
        _pendingDeleteEntries = null;
        _pendingArchiveDeleteRevision = null;
        IsDeleteConfirmDialogVisible = false;
        DeleteConfirmItemCount = 0;
        DeleteConfirmFirstItemName = "";
    }

    public void ShowTagDeleteConfirmDialog(FileTag tag)
    {
        if (IsBrowseOnly) return;
        if (tag.IsFinderColor) return;
        IsContextMenuVisible = false;
        PendingDeleteTag = tag;
        IsTagDeleteConfirmDialogVisible = true;
    }

    [RelayCommand]
    public async Task ConfirmDeleteTagAsync()
    {
        if (IsBrowseOnly) return;
        IsTagDeleteConfirmDialogVisible = false;
        var tag = PendingDeleteTag;
        PendingDeleteTag = null;
        if (tag != null && _fileTagService != null)
            await RunTagActionAsync(() => _fileTagService.DeleteTagAsync(tag));
    }

    [RelayCommand]
    public void CancelTagDeleteConfirmDialog()
    {
        IsTagDeleteConfirmDialogVisible = false;
        PendingDeleteTag = null;
    }

    private async Task ExecuteDeleteSelectedAsync(IReadOnlyList<FileSystemEntry> entries, ZipRevision? zipRevision = null)
    {
        if (_deleteInProgress || entries.Count == 0) return;
        _deleteInProgress = true;
        try
        {
            if (zipRevision is { } expected) await DeleteZipEntriesAsync(entries, expected);
            else await DeleteEntriesCheckedAsync(entries);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText = MacExplorer.Services.Impl.LocalizationText.Get("删除失败: {0}", ex.Message); }
        finally { _deleteInProgress = false; }
    }

    public async Task DeleteEntriesCheckedAsync(IReadOnlyList<FileSystemEntry> entries)
    {
        if (IsBrowseOnly) throw new InvalidOperationException("只读窗格不能修改文件。");
        await _fileOps.DeleteSelectedAsync(entries, _navigation.CurrentPath,
            SetStatusText, this);
        ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        await RefreshAsync();
        RefreshLocationStatus();
        _directoryChangeNotifier?.NotifyChanged([_navigation.CurrentPath], this);
    }

    [RelayCommand]
    public Task CreateNewFolderAsync() => CreateNewFolderInDirectoryAsync(ActiveOperationDirectory);

    [RelayCommand]
    public Task CreateNewFileAsync(string? extension = null) => CreateNewFileInDirectoryAsync(ActiveOperationDirectory, extension);

    public async Task MoveEntryAsync(FileSystemEntry source, FileSystemEntry targetFolder)
    {
        if (IsBrowseOnly) return;
        try
        {
            await MoveEntryCheckedAsync(source, targetFolder);
        }
        catch (FileOperationPartialException ex)
        {
            await LoadDirectoryContentsAsync(forceRefresh: true);
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("移动未完整完成；已移动：{0}；{1}", string.Join("、", ex.Result.CompletedPaths), ex.InnerException?.Message);
        }
        catch (Exception ex) { StatusText = MacExplorer.Services.Impl.LocalizationText.Get("移动失败: {0}", ex.Message); }
    }

    public async Task MoveEntryCheckedAsync(FileSystemEntry source, FileSystemEntry targetFolder)
        => await MoveEntryCheckedDetailedAsync(source, targetFolder);

    public async Task<FileOperationResult> MoveEntryCheckedDetailedAsync(FileSystemEntry source, FileSystemEntry targetFolder)
    {
        if (IsBrowseOnly) throw new InvalidOperationException("只读窗格不能修改文件。");
        var result = await _fileOps.MoveEntryDetailedAsync(source, targetFolder, SetStatusText);
        ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        await LoadDirectoryContentsAsync(forceRefresh: true);
        if (result.Warnings.Count > 0) StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已移动到 {0}；{1}", string.Join("、", result.CompletedPaths), string.Join("；", result.Warnings));
        return result;
    }

    public async Task<IReadOnlyList<string>> CopyEntryCheckedAsync(
        FileSystemEntry source, FileSystemEntry targetFolder)
        => (await CopyEntryCheckedDetailedAsync(source, targetFolder)).CompletedPaths;

    public async Task<FileOperationResult> CopyEntryCheckedDetailedAsync(
        FileSystemEntry source, FileSystemEntry targetFolder)
    {
        if (IsBrowseOnly) throw new InvalidOperationException("只读窗格不能复制文件。");
        if (!targetFolder.IsDirectory) throw new InvalidOperationException("目标不是文件夹。");
        var result = await _fileOps.CopyEntriesDetailedAsync([source.FullPath], targetFolder.FullPath);
        ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        await LoadDirectoryContentsAsync(forceRefresh: true);
        if (result.Warnings.Count > 0) StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已复制；{0}", string.Join("；", result.Warnings));
        return result;
    }

    public async Task MoveEntriesAsync(IReadOnlyList<FileSystemEntry> entries, FileSystemEntry targetFolder)
    {
        if (IsBrowseOnly) return;
        entries = NormalizeTreeOperationEntries(entries);
        if (ShouldBlockCloudMove(entries, targetFolder.FullPath)) return;
        try
        {
            await _fileOps.MoveEntriesAsync(
                entries,
                targetFolder,
                SetStatusText
            );
            ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            await LoadDirectoryContentsAsync(forceRefresh: true);
            if (_fileOps.LastOperationResult is { Warnings.Count: > 0 } result)
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已移动 {0} 项；{1}", result.CompletedPaths.Count, string.Join("；", result.Warnings));
        }
        catch (OperationCanceledException) { }
        catch (FileOperationPartialException ex)
        {
            await LoadDirectoryContentsAsync(forceRefresh: true);
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("移动未完整完成；已移动：{0}；{1}", string.Join("、", ex.Result.CompletedPaths), ex.InnerException?.Message);
        }
        catch (Exception ex)
        {
            if (_fileOps.LastOperationResult is { CompletedPaths.Count: > 0 } result)
            {
                await LoadDirectoryContentsAsync(forceRefresh: true);
                StatusText = MacExplorer.Services.Impl.LocalizationText.Get("移动未完整完成；已移动：{0}；{1}", string.Join("、", result.CompletedPaths), ex.Message);
            }
            else StatusText = MacExplorer.Services.Impl.LocalizationText.Get("移动失败: {0}", ex.Message);
        }
    }

    public event Action<FileSystemEntry>? RenameRequested;

    public void RequestRename(FileSystemEntry entry)
    {
        if (IsBrowseOnly) return;
        RenameRequested?.Invoke(entry);
    }

    public async Task<bool> RenameEntryAsync(FileSystemEntry entry, string newName)
    {
        if (IsBrowseOnly) return false;
        if (ArchivePathHelper.IsArchivePath(entry.FullPath)) return await RenameNewZipItemAsync(entry, newName);
        // Virtual face cluster rename
        if (entry.IsVirtual && entry.VirtualFolderType == "face")
        {
            var clusterId = int.Parse(entry.VirtualFolderKey!);
            await _ai.RenameFaceClusterAsync(clusterId, newName);

            // Update virtual entry in Entries
            var path = $"{VirtualPath.AiFacePrefix}{clusterId}";
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].FullPath == path)
                {
                    var old = Entries[i];
                    Entries[i] = new FileSystemEntry
                    {
                        FullPath = old.FullPath,
                        Name = newName,
                        IsDirectory = old.IsDirectory,
                        IconKey = old.IconKey,
                        ThumbnailUrl = old.ThumbnailUrl,
                        Size = old.Size,
                        LastModified = old.LastModified,
                        Created = old.Created,
                        IsVirtual = old.IsVirtual,
                        VirtualFolderType = old.VirtualFolderType,
                        VirtualFolderKey = old.VirtualFolderKey,
                        VirtualItemCount = old.VirtualItemCount,
                    };
                    ReplaceSelection([Entries[i]], Entries[i]);
                    break;
                }
            }
            return true;
        }

        // Other virtual entries cannot be renamed
        if (entry.IsVirtual)
            return false;

        try
        {
            var oldPath = entry.FullPath;
            var wasPinned = entry.IsDirectory && await _fileOps.IsFolderPinnedAsync(oldPath);
            await _fileOps.RenameEntryAsync(entry, newName, IsAiView, SetStatusText);

            if (entry.IsDirectory)
                _navigation.RecordDirectoryRename(oldPath, Path.Combine(Path.GetDirectoryName(oldPath) ?? "", newName));

            if (wasPinned)
                await _pinnedFolders.LoadPinnedFoldersAsync();

            ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            await LoadDirectoryContentsAsync(forceRefresh: true);

            var renamed = Entries.FirstOrDefault(e => e.Name == newName);
            if (renamed != null)
                ReplaceSelection([renamed], renamed);

            RefreshLocationStatus();
            _directoryChangeNotifier?.NotifyChanged([_navigation.CurrentPath], this);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("重命名失败: {0}", ex.Message);
            return false;
        }
    }

    // ── Archive Operations ──

    private ContextMenuAction BuildExtractContextMenuAction(FileSystemEntry entry)
    {
        var archiveName = ArchiveExtractionPathHelper.GetArchiveFolderName(entry.FullPath);
        return new ContextMenuAction
        {
            Label = MacExplorer.Services.Impl.LocalizationText.Get("解压"),
            IconSvg = AppIcons.Compress,
            SubItems =
            [
                new ContextMenuAction
                {
                    Label = MacExplorer.Services.Impl.LocalizationText.Get("解压到当前文件夹"),
                    IconSvg = AppIcons.Folder,
                    Execute = () =>
                    {
                        ExtractHere(entry);
                        return Task.CompletedTask;
                    }
                },
                new ContextMenuAction
                {
                    Label = MacExplorer.Services.Impl.LocalizationText.Get("解压到 {0}", archiveName),
                    IconSvg = AppIcons.NewFolder,
                    Execute = () =>
                    {
                        ExtractToNamedFolder(entry);
                        return Task.CompletedTask;
                    }
                },
                new ContextMenuAction
                {
                    Label = LocalizationText.Get("archive.smart_extract"),
                    Execute = () => QueueArchiveExtraction(entry.FullPath,
                        new(Path.GetDirectoryName(entry.FullPath)!, ArchiveExtractionMode.Smart))
                },
                new ContextMenuAction
                {
                    Label = LocalizationText.Get("archive.extract_elsewhere"),
                    Execute = async () =>
                    {
                        if (await PickArchiveDestinationAsync() is { } destination)
                            await QueueArchiveExtraction(entry.FullPath, new(destination, ArchiveExtractionMode.Smart));
                    }
                }
            ]
        };
    }

    public void ExtractHere(FileSystemEntry entry)
        => _ = QueueArchiveExtraction(entry.FullPath,
            new(Path.GetDirectoryName(entry.FullPath) ?? CurrentPath, ArchiveExtractionMode.CurrentFolder));

    public void ExtractToNamedFolder(FileSystemEntry entry, Action? onOpenFolder = null)
        => _ = QueueArchiveExtraction(entry.FullPath,
            new(Path.GetDirectoryName(entry.FullPath) ?? CurrentPath, ArchiveExtractionMode.NamedFolder), onOpenFolder: onOpenFolder);

    public void ShowCompressDialog()
    {
        if (IsBrowseOnly) return;
        var entries = NormalizeTreeOperationEntries(SelectedEntries).ToList();
        if (entries.Count == 0 && ContextMenuEntry != null)
            entries.Add(ContextMenuEntry);
        if (ShouldBlockAnyCloudAction(entries, CloudFileAction.Compress)) return;
        _archive.ShowCompressDialog(
            NormalizeTreeOperationEntries(SelectedEntries).ToList(),
            ContextMenuEntry,
            CurrentTag,
            ArchivePreferences.ReadFormat(_settingsService)
        );
    }

    public bool RequestCompressForEntries(
        IReadOnlyList<FileSystemEntry>? entries,
        string? expectedCurrentPath = null)
    {
        if (_disposed || IsBrowseOnly || IsArchiveView || entries == null || entries.Count == 0)
            return false;
        if (expectedCurrentPath != null
            && !string.Equals(CurrentPath, expectedCurrentPath, StringComparison.Ordinal)
            && !SameArchivePath(CurrentPath, expectedCurrentPath))
            return false;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry == null
                || entry.IsVirtual
                || string.IsNullOrWhiteSpace(entry.FullPath)
                || VirtualPath.IsRemotePath(entry.FullPath)
                || ArchivePathHelper.IsArchivePath(entry.FullPath)
                || !Path.IsPathFullyQualified(entry.FullPath))
            {
                return false;
            }
        }

        var normalized = NormalizeTreeOperationEntries(entries)
            .DistinctBy(e => e.FullPath, StringComparer.Ordinal)
            .ToList();
        if (normalized.Count == 0)
            return false;
        if (ShouldBlockAnyCloudAction(normalized, CloudFileAction.Compress)
            || normalized.Any(IsEntryDownloadingFromCloud))
            return false;

        var previousOptions = _archive.PendingCompressOptions;
        var wasVisible = _archive.IsCompressDialogVisible;
        _archive.ShowCompressDialog(
            normalized,
            contextMenuEntry: null,
            CurrentTag,
            ArchivePreferences.ReadFormat(_settingsService));
        return _archive.IsCompressDialogVisible
            && _archive.PendingCompressOptions != null
            && (!wasVisible || !ReferenceEquals(_archive.PendingCompressOptions, previousOptions));
    }

    public void ConfirmCompress(CompressOptions options)
    {
        if (IsBrowseOnly) return;
        _archive.ConfirmCompress(
            options,
            _fileTagService,
            _directoryChangeNotifier,
            async () => await RefreshAsync(),
            SetStatusText
        );
    }

    public void CancelCompressDialog() => _archive.CancelCompressDialog();

    private async Task<string?> PromptPasswordAsync()
    {
        return await RunOnUiThreadAsync(async () =>
        {
            if (_topLevelWindow == null) return null;
            var dialog = new PasswordDialog();
            using var modalBlock = _topLevelWindow is MacExplorer.Views.MainWindow mainWindow
                ? mainWindow.BlockModalParentInteraction()
                : null;
            return await dialog.ShowDialogAsync(_topLevelWindow);
        });
    }

    private void SetStatusText(string message)
    {
        if (Application.Current is not null && !Dispatcher.UIThread.CheckAccess())
            Dispatcher.UIThread.Post(() => StatusText = message);
        else
            StatusText = message;
    }

    private static Task RunOnUiThreadAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }
        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    private static async Task<T> RunOnUiThreadAsync<T>(Func<Task<T>> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            return await action();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                completion.SetResult(await action());
            }
            catch (Exception ex)
            {
                completion.SetException(ex);
            }
        });
        return await completion.Task;
    }

    // ── Search ──

    [RelayCommand]
    public async Task SearchAsync(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            await ExitSearchAsync();
            return;
        }

        CaptureCurrentNavigationViewState();
        var wasHomePage = IsHomePage;
        var searchCurrentPath = wasHomePage || IsTagView ? null : _navigation.CurrentPath;
        var searchRoot = string.IsNullOrEmpty(searchCurrentPath) ? HomeDirectory : searchCurrentPath;
        SearchScopePath = searchRoot;
        CancelDirectoryWork();
        _ai.Reset();
        _search.EnterSearchMode(wasHomePage);
        _navigation.SetWatchedDirectory(null);
        _navigation.IsHomePage = false;
        _navigation.IsArchiveView = false;
        _navigation.IsAiView = false;
        _navigation.IsRemoteView = false;
        _navigation.IsSmbHostView = false;
        _navigation.CurrentArchivePath = null;
        _navigation.CurrentArchiveInternalPath = "";
        _navigation.CurrentFaceClusterId = null;
        _navigation.CurrentAiContextLabel = null;
        _navigation.CurrentRemoteServerId = null;
        _navigation.CurrentSmbHost = null;
        _navigation.IsSearchMode = true;
        _navigation.SearchQuery = query;
        _navigation.PushOrReplaceSearchHistory(query, searchRoot, wasHomePage, []);
        ScrollBehaviorAfterLoad = ScrollMode.ResetToTop;
        ClearSelection();
        IsLoading = true;

        try
        {
            await _search.SearchAsync(
                query,
                HomeDirectory,
                searchCurrentPath,
                entries =>
                {
                    ApplyEntries(entries);
                    _navigation.UpdateCurrentSearchResults(_sortFilter.RawEntries.ToArray());
                },
                msg => StatusText = msg
            );
            NotifySearchScopeSummaryChanged();
            _navigation.UpdateCurrentSearchResults(_sortFilter.RawEntries.ToArray());
        }
        finally { IsLoading = false; }
    }

    public Task<IReadOnlyList<FileSystemEntry>> GetSearchSuggestionsAsync(
        string query,
        int maxResults,
        CancellationToken cancellationToken)
    {
        var searchRoot = IsHomePage
            || string.IsNullOrEmpty(_navigation.CurrentPath)
            || VirtualPath.IsRemotePath(_navigation.CurrentPath)
            || AiPathHelper.IsAiPath(_navigation.CurrentPath)
            || TagPathHelper.IsTagPath(_navigation.CurrentPath)
            || ArchivePathHelper.IsArchivePath(_navigation.CurrentPath)
                ? HomeDirectory
                : _navigation.CurrentPath;

        return _search.GetSuggestionsAsync(
            searchRoot,
            query,
            maxResults,
            cancellationToken);
    }

    public async Task ExitSearchAsync()
    {
        CaptureCurrentNavigationViewState();
        var wasHomePage = _search.WasHomePageBeforeSearch;
        _search.ExitSearchMode(true);
        _navigation.RemoveCurrentSearchHistory();
        _navigation.IsSearchMode = false;
        _navigation.SearchQuery = string.Empty;
        SearchScopePath = string.Empty;
        StatusText = string.Empty;

        if (wasHomePage)
        {
            _navigation.IsHomePage = true;
            SelectedEntries.Clear();
            return;
        }

        await RestoreDirectoryPreferencesAsync(CurrentPath, _navigation.CurrentHistoryEntry?.Preferences);
        await RefreshAsync();
    }

    private async Task RestoreSearchHistoryEntryAsync(NavigationHistoryEntry entry)
    {
        CancelDirectoryWork();
        _ai.Reset();
        _navigation.SetWatchedDirectory(null);
        _search.RestoreSearchMode(entry.SearchQuery, entry.WasHomePageBeforeSearch);
        SearchScopePath = entry.SearchRootPath ?? entry.Path;
        _navigation.IsHomePage = false;
        _navigation.IsArchiveView = false;
        _navigation.IsAiView = false;
        _navigation.IsRemoteView = false;
        _navigation.IsSmbHostView = false;
        _navigation.CurrentArchivePath = null;
        _navigation.CurrentArchiveInternalPath = "";
        _navigation.CurrentFaceClusterId = null;
        _navigation.CurrentAiContextLabel = null;
        _navigation.CurrentRemoteServerId = null;
        _navigation.CurrentSmbHost = null;
        _navigation.IsSearchMode = true;
        _navigation.SearchQuery = entry.SearchQuery;
        if (entry.HasSearchResultsSnapshot)
        {
            ApplyEntries(entry.SearchResults);
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("搜索 \"{0}\" — 找到 {1} 项", entry.SearchQuery, entry.SearchResults.Count);
            return;
        }
        MemoryDiagnostics.Record("search.history_reloaded", new EmptyDiagnosticData());
        ApplyEntries([]);
        // Live search can keep streaming until the next navigation. It must not
        // suppress recording that next navigation as another back/forward action.
        _navigation.EndHistoryNavigation();
        IsLoading = true;
        try
        {
            await _search.SearchAsync(entry.SearchQuery, HomeDirectory, entry.SearchRootPath,
                entries =>
                {
                    if (!ReferenceEquals(_navigation.CurrentHistoryEntry, entry)) return;
                    ApplyEntries(entries);
                    _navigation.UpdateCurrentSearchResults(entries);
                }, message => { if (ReferenceEquals(_navigation.CurrentHistoryEntry, entry)) StatusText = message; });
        }
        finally { if (ReferenceEquals(_navigation.CurrentHistoryEntry, entry)) IsLoading = false; }
    }

    // ── Tags ──

    public Task NavigateToTagAsync(FileTag tag) => NavigateToAsync(tag.VirtualPath);

    private Task HandleTagNavigationAsync(string sentinelPath, bool recordHistory = true)
    {
        if (!recordHistory && _tagContentsRefreshPath == sentinelPath && _tagContentsRefreshTask is { IsCompleted: false })
            return _tagContentsRefreshTask;
        _tagContentsRefreshPath = sentinelPath;
        return _tagContentsRefreshTask = RefreshTagContentsCoreAsync(sentinelPath, recordHistory);
    }

    private async Task LoadTagContentsAsync(string sentinelPath, bool recordHistory)
    {
        if (_fileTagService == null || !TagPathHelper.TryParse(sentinelPath, out var tag))
        {
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("标签服务未初始化");
            return;
        }

        var work = BeginDirectoryWork();
        _navigation.SetWatchedDirectory(null);
        _navigation.IsHomePage = false;
        _navigation.IsArchiveView = false;
        _navigation.IsAiView = false;
        _navigation.IsRemoteView = false;
        _navigation.IsSearchMode = false;
        _navigation.SearchQuery = string.Empty;
        _navigation.CurrentArchivePath = null;
        _navigation.CurrentArchiveInternalPath = string.Empty;
        _navigation.CurrentFaceClusterId = null;
        _navigation.CurrentAiContextLabel = null;
        _navigation.CurrentRemoteServerId = null;
        _ai.Reset();
        _search.Reset();
        _navigation.CurrentPath = sentinelPath;
        _navigation.UpdateBreadcrumbs();
        if (recordHistory)
            _navigation.UpdateHistoryForSentinelPath(sentinelPath);
        var showPlaceholder = recordHistory || IsDirectoryLoading || Entries.Count == 0;
        ScrollBehaviorAfterLoad = recordHistory ? ScrollMode.ResetToTop : ScrollMode.PreservePosition;
        IsDirectoryLoading = showPlaceholder;
        IsLoading = true;
        if (showPlaceholder) ClearSelection();

        try
        {
            var paths = await _fileTagService.FindFilePathsAsync(tag, work.Token);
            var entries = new List<FileSystemEntry>(Math.Min(paths.Count, 2000));
            await Task.Run(async () =>
            {
                foreach (var path in paths.Distinct(StringComparer.Ordinal))
                {
                    work.Token.ThrowIfCancellationRequested();
                    if (!File.Exists(path) && !Directory.Exists(path))
                        continue;

                    var entry = await _fileService.GetEntryAsync(path);
                    if (entry != null)
                        entries.Add(entry);
                }
            }, work.Token);

            if (!IsCurrentDirectoryWork(work))
                return;

            ApplyEntries(entries);
            ResolveRealEntries(entries, work);
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("标签“{0}” · {1} 项", ResolveTag(tag).DisplayName, entries.Count);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!IsCurrentDirectoryWork(work)) return;
            StatusText = MacExplorer.Services.Impl.LocalizationText.Get("加载标签失败: {0}", ex.Message);
            ReadErrorMessage = ex.Message;
            if (showPlaceholder) ApplyEntries([]);
            _logger?.LogError(ex, "Failed to load tag {Tag}", tag.Name);
        }
        finally
        {
            if (IsCurrentDirectoryWork(work)) IsDirectoryLoading = IsLoading = false;
        }
    }

    // ── AI View Commands ──

    [RelayCommand]
    public async Task NavigateToAiViewAsync(AiViewMode mode)
    {
        await NavigateToAsync(AiPathHelper.GetTopLevelPath(mode));
    }

    [RelayCommand]
    public async Task NavigateToFaceClusterAsync(int clusterId)
    {
        await NavigateToAsync($"{VirtualPath.AiFacePrefix}{clusterId}");
    }

    public async Task NavigateToAiCategoryAsync(string tagType, string tagValue)
    {
        await NavigateToAsync($"{VirtualPath.AiPrefix}{tagType}:{tagValue}");
    }

    public async Task RenameFaceClusterAsync(int clusterId, string name)
    {
        await _ai.RenameFaceClusterAsync(clusterId, name);
    }

    [RelayCommand]
    public Task SearchAiTagsAsync(string query)
        => SearchAiTagsCoreAsync(query, preserveScroll: false);

    private async Task SearchAiTagsCoreAsync(string query, bool preserveScroll)
    {
        if (_disposed) return;
        if (!FeatureAccess.TryUse(PremiumFeature.ContentSearch)) return;
        if (string.IsNullOrWhiteSpace(query)) return;

        var work = BeginDirectoryWork();
        Volatile.Write(ref _activeAiTextSearchWorkGeneration, work.Generation);

        await RunOnUiThreadAsync(() =>
        {
            if (!IsCurrentDirectoryWork(work)) return;
            if (preserveScroll)
                ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
            IsLoading = true;
        });

        if (!IsCurrentDirectoryWork(work)) return;

        try
        {
            await _ai.SearchAiTagsAsync(
                query,
                entries =>
                {
                    if (!IsCurrentDirectoryWork(work)) return;
                    ApplyEntries(entries);
                    if (SelectedEntries.Count == 0)
                    {
                        CancelQueuedMetadataLoad();
                        _metadataLoadGeneration++;
                        _metadataLoadPath = null;
                        _metadataLoadTask = null;
                        CurrentMetadata = null;
                    }
                    ResolveRealEntries(entries, work);
                },
                msg =>
                {
                    if (!IsCurrentDirectoryWork(work)) return;
                    StatusText = msg;
                },
                canCommit: () => IsCurrentDirectoryWork(work),
                cancellationToken: work.Token);
        }
        finally
        {
            if (IsCurrentDirectoryWork(work))
            {
                await RunOnUiThreadAsync(() =>
                {
                    if (IsCurrentDirectoryWork(work))
                        IsLoading = false;
                });
            }
        }
    }

    public string? CurrentTextSearchQuery => _ai.CurrentTextSearchQuery;

    public void ClearTextSearchQuery()
    {
        if (_disposed) return;
        var isCurrentAiTextPage = IsAiView && IsAiTextSearchPage;
        var ownsCurrentDirectoryWork =
            Volatile.Read(ref _activeAiTextSearchWorkGeneration) == Volatile.Read(ref _directoryWorkGeneration);
        Volatile.Write(ref _activeAiTextSearchWorkGeneration, -1);

        if (isCurrentAiTextPage || ownsCurrentDirectoryWork)
            CancelDirectoryWork();

        _ai.ClearTextSearchQuery();

        if (!isCurrentAiTextPage)
            return;

        CancelQueuedMetadataLoad();
        _metadataLoadGeneration++;
        _metadataLoadPath = null;
        _metadataLoadTask = null;
        CurrentMetadata = null;
        ClearSelection();
        ApplyEntries([]);
        StatusText = string.Empty;
    }

    // ── Sort/Filter ──

    public void NotifySidebarVisibilityChanged() => OnPropertyChanged("SidebarVisibilityChanged");

    // ── Sidebar Commands ──

    [RelayCommand]
    public async Task EjectVolumeAsync(VolumeInfo vol)
    {
        if (IsBrowseOnly) return;
        if (_volumeMonitorService == null) return;
        if (vol.IsNetwork && !await ConfirmNetworkUnmountAsync()) return;
        NetworkError = null;
        var result = await _volumeMonitorService.EjectVolumeWithResultAsync(vol.Path);
        if (!result.Success)
            StatusText = NetworkError = string.IsNullOrWhiteSpace(result.ErrorMessage)
                ? LocalizationText.Get("network.eject-error", vol.DisplayName)
                : LocalizationText.Get("network.eject-error-detail", vol.DisplayName, result.ErrorMessage);
    }

    [RelayCommand]
    public void ToggleFavoritesCollapsed()
    {
        IsFavoritesSectionCollapsed = !IsFavoritesSectionCollapsed;
    }

    [RelayCommand]
    public void ToggleLocationsCollapsed()
    {
        IsLocationsSectionCollapsed = !IsLocationsSectionCollapsed;
    }

    [RelayCommand]
    public void ToggleMountsCollapsed()
    {
        IsMountsSectionCollapsed = !IsMountsSectionCollapsed;
    }

    [RelayCommand]
    public void TogglePluginsCollapsed()
    {
        IsPluginsSectionCollapsed = !IsPluginsSectionCollapsed;
    }

    [RelayCommand]
    public void ToggleAiCollapsed()
    {
        IsAiSectionCollapsed = !IsAiSectionCollapsed;
    }

    [RelayCommand]
    public void ToggleTagsCollapsed()
    {
        IsTagsSectionCollapsed = !IsTagsSectionCollapsed;
    }

    private void SyncSidebarCollapseStatesFromSettings()
    {
        if (_settingsService == null) return;
        var favorites = _settingsService.Get("sidebar_favorites_collapsed", false);
        if (_isFavoritesCollapsed != favorites) { _isFavoritesCollapsed = favorites; OnPropertyChanged(nameof(IsFavoritesSectionCollapsed)); }
        var recent = _settingsService.Get(SidebarRecentFilesCollapsedSettingKey, false);
        if (_isRecentFilesCollapsed != recent) { _isRecentFilesCollapsed = recent; OnPropertyChanged(nameof(IsRecentFilesSectionCollapsed)); }
        var locations = _settingsService.Get("sidebar_locations_collapsed", false);
        if (_isLocationsCollapsed != locations) { _isLocationsCollapsed = locations; OnPropertyChanged(nameof(IsLocationsSectionCollapsed)); }
        var mounts = _settingsService.Get("sidebar_mounts_collapsed", false);
        if (_isMountsCollapsed != mounts) { _isMountsCollapsed = mounts; OnPropertyChanged(nameof(IsMountsSectionCollapsed)); }
        var plugins = _settingsService.Get("sidebar_plugins_collapsed", false);
        if (_isPluginsCollapsed != plugins) { _isPluginsCollapsed = plugins; OnPropertyChanged(nameof(IsPluginsSectionCollapsed)); }
        var ai = _settingsService.Get("sidebar_ai_collapsed", true);
        if (_isAiCollapsed != ai) { _isAiCollapsed = ai; OnPropertyChanged(nameof(IsAiSectionCollapsed)); }
        var tags = _settingsService.Get("sidebar_tags_collapsed", false);
        if (_isTagsCollapsed != tags) { _isTagsCollapsed = tags; OnPropertyChanged(nameof(IsTagsSectionCollapsed)); }
    }

    public void LoadSidebarSectionOrder()
    {
        var raw = _settingsService?.Get(SidebarSectionOrderSettingKey);
        var normalized = NormalizeSidebarSectionOrder(raw);
        if (!_sidebarSectionOrder.SequenceEqual(normalized, StringComparer.Ordinal))
            SidebarSectionOrder = normalized;
    }

    public void MoveSidebarSection(string sectionKey, string anchorKey, bool afterAnchor)
    {
        if (string.Equals(sectionKey, anchorKey, StringComparison.Ordinal)) return;
        var list = SidebarSectionOrder.ToList();
        if (!list.Remove(sectionKey)) return;
        var anchorIndex = list.IndexOf(anchorKey);
        if (anchorIndex < 0) return;
        var insertIndex = afterAnchor ? anchorIndex + 1 : anchorIndex;
        list.Insert(insertIndex, sectionKey);
        var updated = list.ToArray();
        _settingsService?.Set(SidebarSectionOrderSettingKey, string.Join(",", updated));
        if (!_sidebarSectionOrder.SequenceEqual(updated, StringComparer.Ordinal))
            SidebarSectionOrder = updated;
    }

    private static string[] NormalizeSidebarSectionOrder(string? raw)
    {
        var result = new List<string>(DefaultSidebarSectionOrder.Length);
        if (!string.IsNullOrWhiteSpace(raw))
        {
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (DefaultSidebarSectionOrder.Contains(token, StringComparer.Ordinal) && !result.Contains(token, StringComparer.Ordinal))
                    result.Add(token);
            }
        }
        foreach (var key in DefaultSidebarSectionOrder)
        {
            if (!result.Contains(key, StringComparer.Ordinal))
                result.Add(key);
        }
        return result.ToArray();
    }

    // ── Sidebar Helpers ──

    public void LoadSidebarVisibility()
    {
        if (_settingsService == null) return;
        ShowSidebarUsername = _settingsService.Get("sidebar_show_username", true);
        ShowSidebarDesktop = _settingsService.Get("sidebar_show_desktop", true);
        ShowSidebarDocuments = _settingsService.Get("sidebar_show_documents", true);
        ShowSidebarDownloads = _settingsService.Get("sidebar_show_downloads", true);
        ShowSidebarPictures = _settingsService.Get("sidebar_show_pictures", true);
        ShowSidebarMusic = _settingsService.Get("sidebar_show_music", true);
        var wasRecentShown = ShowSidebarRecentFiles;
        ShowSidebarRecentFiles = _settingsService.Get(SidebarShowRecentFilesSettingKey, false);
        if (ShowSidebarRecentFiles && (!wasRecentShown || RecentOpenedFiles.Count == 0))
        {
            var history = _homeWorkspaceHistory ?? App.Services?.GetService(typeof(HomeWorkspaceService)) as HomeWorkspaceService;
            if (history != null)
                SeedRecentOpenedFilesFromSnapshot(history);
            _ = RefreshRecentOpenedFilesAsync();
        }
        ShowSidebarMacintoshHd = _settingsService.Get("sidebar_show_macintosh_hd", true);
        ShowSidebarICloud = !OperatingSystem.IsWindows() && _settingsService.Get(SidebarShowICloudSettingKey, true);
        ShowSidebarNetwork = _settingsService.Get(SidebarShowNetworkSettingKey, true);
        ShowSidebarGitWorkspace = _settingsService.Get("sidebar_show_git_workspace", true);
        ShowSidebarMountsSectionEnabled = _settingsService.Get(SidebarShowMountsSectionSettingKey, true);
        ShowSidebarApplications = !OperatingSystem.IsWindows() && _settingsService.Get("sidebar_show_applications", true);
        ShowSidebarTrash = DistributionChannel.SupportsSystemIntegration && _settingsService.Get("sidebar_show_trash", true);
        var aiSupported = AiViewModel.IsSupportedOnCurrentPlatform;
        ShowSidebarAiPeople = aiSupported && _settingsService.Get("sidebar_show_ai_people", true);
        ShowSidebarAiCategories = aiSupported && _settingsService.Get("sidebar_show_ai_categories", true);
        ShowSidebarAiLocations = aiSupported && _settingsService.Get("sidebar_show_ai_locations", true);
        ShowSidebarAiDates = aiSupported && _settingsService.Get("sidebar_show_ai_dates", true);
        ShowSidebarAiTextSearch = aiSupported && _settingsService.Get("sidebar_show_ai_text_search", true);
        ShowSidebarFolderTreeExpandButton = _settingsService.Get("sidebar_show_folder_tree_expand_button", true);
        SidebarLayoutMode = NormalizeSidebarLayoutMode(_settingsService.Get(SidebarLayoutModeSettingKey, SidebarLayoutList));
        RefreshLocalDiskTreeItems();
        OnPropertyChanged(nameof(ShowSidebarUsername));
        OnPropertyChanged(nameof(ShowSidebarDesktop));
        OnPropertyChanged(nameof(ShowSidebarDocuments));
        OnPropertyChanged(nameof(ShowSidebarDownloads));
        OnPropertyChanged(nameof(ShowSidebarPictures));
        OnPropertyChanged(nameof(ShowSidebarMusic));
        OnPropertyChanged(nameof(ShowSidebarMacintoshHd));
        OnPropertyChanged(nameof(ShowSidebarICloud));
        OnPropertyChanged(nameof(ShowSidebarICloudItem));
        OnPropertyChanged(nameof(ShowSidebarNetwork));
        OnPropertyChanged(nameof(ShowSidebarMountsSectionEnabled));
        OnPropertyChanged(nameof(ShowAdditionalLocalVolumes));
        OnPropertyChanged(nameof(ShowSidebarGitWorkspace));
        OnPropertyChanged(nameof(ShowSidebarApplications));
        OnPropertyChanged(nameof(ShowSidebarTrash));
        OnPropertyChanged(nameof(ShowSidebarAiPeople));
        OnPropertyChanged(nameof(ShowSidebarAiCategories));
        OnPropertyChanged(nameof(ShowSidebarAiLocations));
        OnPropertyChanged(nameof(ShowSidebarAiDates));
        OnPropertyChanged(nameof(ShowSidebarAiTextSearch));
        OnPropertyChanged(nameof(ShowSidebarFolderTreeExpandButton));
        OnPropertyChanged(nameof(SidebarLayoutMode));
        OnPropertyChanged(nameof(UseSidebarCardLayout));
        RefreshSidebarComputedVisibilityProperties();
    }

    private void RefreshExternalVolumes()
    {
        var nextLocal = _volumeMonitorService?.LocalVolumes is { } lv ? lv as IReadOnlyList<VolumeInfo> ?? lv.ToArray() : [];
        var nextExternal = _volumeMonitorService?.ExternalVolumes is { } ev ? ev as IReadOnlyList<VolumeInfo> ?? ev.ToArray() : [];
        var changed = false;
        if (!VolumesEqual(LocalVolumes, nextLocal))
        {
            LocalVolumes.Clear();
            foreach (var vol in nextLocal)
                LocalVolumes.Add(vol);
            changed = true;
        }
        if (!VolumesEqual(ExternalVolumes, nextExternal))
        {
            ExternalVolumes.Clear();
            foreach (var vol in nextExternal)
                ExternalVolumes.Add(vol);
            changed = true;
        }
        if (!changed && LocalDiskTreeItems.Count > 0)
            return;
        RefreshLocalDiskTreeItems();
        _sidebarLocations = BuildSidebarLocations();
        OnPropertyChanged(nameof(SidebarLocations));
        OnPropertyChanged(nameof(ShowAdditionalLocalVolumes));
        OnPropertyChanged(nameof(VisibleSidebarLocationsCount));
        OnPropertyChanged(nameof(ShowSidebarLocationsSection));
        OnPropertyChanged(nameof(CurrentLocationIcon));
    }

    private async void OnVolumesChanged()
    {
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var wasNetworkVolume = ExternalVolumes.Any(v => v.IsNetwork && DirectoryAccess.IsWithin(CurrentPath, v.Path));
            var wasLocalExternalVolume = !wasNetworkVolume && ExternalVolumes.Any(v => !v.IsNetwork && DirectoryAccess.IsWithin(CurrentPath, v.Path));
            RefreshExternalVolumes();
            RefreshLocationStatus();

            // If currently browsing a removed volume, navigate to Network or root
            if (wasNetworkVolume || wasLocalExternalVolume || (!string.IsNullOrEmpty(CurrentPath) && CurrentPath.StartsWith("/Volumes/", StringComparison.Ordinal)))
            {
                var stillMounted = ExternalVolumes.Any(v =>
                    DirectoryAccess.IsWithin(CurrentPath, v.Path));
                if (!stillMounted)
                    _ = NavigateToAsync(wasNetworkVolume ? VirtualPath.Network : _fileService.RootDirectory);
            }
        });
    }

    [RelayCommand]
    public void ToggleViewMode()
    {
        SetViewMode(_sortFilter.ViewMode == ViewMode.Grid ? ViewMode.List : ViewMode.Grid);
    }

    public void SetViewMode(ViewMode viewMode)
    {
        if (IsBrowseOnly && viewMode == ViewMode.Gallery) return;
        if (_sortFilter.ViewMode == viewMode) return;
        _sortFilter.ViewMode = viewMode;
    }

    public void SetSort(SortField field, bool? ascending = null)
    {
        _sortFilter.SetSort(field, ascending);
        OnPropertyChanged(nameof(SortField));
        OnPropertyChanged(nameof(SortAscending));
    }

    // ── Preview Pane ──

    [RelayCommand]
    public void TogglePreviewPane()
    {
        IsPreviewPaneVisible = !IsPreviewPaneVisible;
    }

    [RelayCommand]
    public void ToggleMetadataPanel()
    {
        IsMetadataPanelVisible = !IsMetadataPanelVisible;
        if (IsMetadataPanelVisible && SelectedEntries.Count == 1)
            _ = LoadMetadataAsync(SelectedEntries[0]);
        else if (!IsMetadataPanelVisible)
            CurrentMetadata = null;
    }

    [RelayCommand]
    public void ToggleInfoPanel()
    {
        if (ToggleColumnInlinePreview()) return;
        IsInfoPanelVisible = !IsInfoPanelVisible;
        if (IsInfoPanelVisible && SelectedEntries.Count == 1)
            QueueMetadataLoad(SelectedEntries[0]);
        else if (!IsInfoPanelVisible)
        {
            CancelQueuedMetadataLoad();
            _metadataLoadGeneration++;
            _metadataLoadPath = null;
            _metadataLoadTask = null;
            CurrentMetadata = null;
        }
    }

    public Task QuickLookSelectedAsync()
    {
        if (_quickLookService == null || SelectedEntries.Count != 1)
            return Task.CompletedTask;

        var entry = SelectedEntries[0];
        if (TryInterceptCloudQuickLook(entry))
            return Task.CompletedTask;

        return _quickLookService.PreviewFileAsync(entry.FullPath);
    }

    public Task QuickLookPathAsync(string path)
    {
        if (CloudDrive.IsSupported && (CloudDrive.IsCloudOnly(path) || CloudDrive.IsDownloading(path)))
        {
            if (!CloudDrive.IsDownloading(path))
            {
                _ = CloudDrive.EnsureDownloadedAsync(path, onReady: async () =>
                {
                    if (_disposed || _quickLookService == null) return;
                    await _quickLookService.PreviewFileAsync(path);
                });
            }
            return Task.CompletedTask;
        }
        return _quickLookService?.PreviewFileAsync(path) ?? Task.CompletedTask;
    }

    /// <summary>
    /// Lets in-window preview surfaces reuse the same archive password prompt
    /// as normal archive navigation.
    /// </summary>
    public Task<string?> RequestArchivePasswordAsync() => PromptPasswordAsync();

    public Task<byte[]?> GetPreviewThumbnailAsync(
        FileSystemEntry entry,
        int maxPixelSize = 512,
        CancellationToken cancellationToken = default)
    {
        if (_thumbnailService == null || entry.IsDirectory)
            return Task.FromResult<byte[]?>(null);

        return _thumbnailService.GetThumbnailAsync(entry.FullPath, maxPixelSize, cancellationToken);
    }

    internal Task<string?> GetPreviewThumbnailCachePathAsync(
        FileSystemEntry entry,
        int maxPixelSize = 512,
        CancellationToken cancellationToken = default)
    {
        if (_thumbnailService == null || entry.IsDirectory)
            return Task.FromResult<string?>(null);

        return _thumbnailService.GetThumbnailCachePathAsync(entry.FullPath, maxPixelSize, cancellationToken);
    }

    internal Task<string?> GetListThumbnailCachePathAsync(FileSystemEntry entry, int pixelSize, CancellationToken ct)
        => ArchivePathHelper.IsArchivePath(entry.FullPath)
            ? ShowArchiveThumbnails && _archiveService is ArchiveService archive
                && _thumbnailService is Platforms.MacCatalyst.Services.MacThumbnailService thumbnails
                ? thumbnails.GetArchiveThumbnailCachePathAsync(archive, entry, pixelSize, ct)
                : Task.FromResult<string?>(null)
            : !entry.IsVirtual && Path.IsPathRooted(entry.FullPath)
            ? _thumbnailService?.GetThumbnailCachePathAsync(entry.FullPath, pixelSize, ct)
                ?? Task.FromResult<string?>(null)
            : Task.FromResult<string?>(null);

    internal Task<string?> GetColumnThumbnailCachePathAsync(FileSystemEntry entry, int pixelSize, CancellationToken ct)
        => _thumbnailService?.IsImageFile(entry.Extension) == true
            ? GetListThumbnailCachePathAsync(entry, pixelSize, ct)
            : Task.FromResult<string?>(null);

    internal Task<ThumbnailResult?> GetListThumbnailAsync(FileSystemEntry entry, int pixelSize, CancellationToken ct)
        => ArchivePathHelper.IsArchivePath(entry.FullPath)
            ? ShowArchiveThumbnails && _archiveService is ArchiveService archive
                && _thumbnailService is Platforms.MacCatalyst.Services.MacThumbnailService thumbnails
                ? thumbnails.GetArchiveThumbnailAsync(archive, entry, pixelSize, ct)
                : Task.FromResult<ThumbnailResult?>(null)
            : !entry.IsVirtual && Path.IsPathRooted(entry.FullPath)
            ? _thumbnailService?.GetThumbnailResultAsync(entry.FullPath, pixelSize, ct)
                ?? Task.FromResult<ThumbnailResult?>(null)
            : Task.FromResult<ThumbnailResult?>(null);

    /// <summary>
    /// Column View uses 18px icons: render thumbnails only for image files so text/code/document
    /// entries keep crisp color-coded file-type icons (matching macOS Finder Column View).
    /// </summary>
    internal Task<ThumbnailResult?> GetColumnThumbnailAsync(FileSystemEntry entry, int pixelSize, CancellationToken ct)
        => _thumbnailService?.IsImageFile(entry.Extension) == true
            ? GetListThumbnailAsync(entry, pixelSize, ct)
            : Task.FromResult<ThumbnailResult?>(null);

    internal Task<Avalonia.Media.Imaging.Bitmap?> GetFolderPhotoBitmapAsync(FileSystemEntry entry, int pixelSize, CancellationToken ct)
        => entry.IsFolder && entry.IsReadable && !entry.IsSymbolicLink && !entry.IsVirtual && !IsRemoteView && !IsArchiveView
            && _folderPhotoCoverService != null
            ? _folderPhotoCoverService.CreateBitmapAsync(entry.FullPath, pixelSize, ct, PhotoCoverStyle)
            : Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(null);

    internal Task<ThumbnailResult?> GetFolderPhotoCoverAsync(FileSystemEntry entry, int pixelSize, CancellationToken ct)
        => entry.IsFolder && entry.IsReadable && !entry.IsSymbolicLink && !entry.IsVirtual && !IsRemoteView && !IsArchiveView
            && _folderPhotoCoverService != null
            ? _folderPhotoCoverService.CreateAsync(entry.FullPath, pixelSize, ct, PhotoCoverStyle)
            : Task.FromResult<ThumbnailResult?>(null);

    internal Task<IReadOnlyList<Controls.FrostedFolderCard>?> GetPortfolioCardsAsync(FileSystemEntry entry, int pixelSize,
        CancellationToken ct)
        => entry.IsFolder && entry.IsReadable && !entry.IsSymbolicLink && !entry.IsVirtual && !IsRemoteView && !IsArchiveView
            && FolderPhotoCoverStyles.IsPortfolio(PhotoCoverStyle) && _folderPhotoCoverService != null
            ? _folderPhotoCoverService.LoadPortfolioCardsAsync(entry.FullPath, pixelSize, ct)
            : Task.FromResult<IReadOnlyList<Controls.FrostedFolderCard>?>(null);

    internal event Action? FolderCoversRefreshRequested;

    partial void OnIsPreviewPaneVisibleChanged(bool value)
    {
        if (_restoringDirectoryPreferences) return;
        if (_directoryPreferences == null) _settingsService?.Set(PreviewPaneVisibleSettingKey, value);
        else SaveDirectoryPreferences();
    }

    partial void OnIsMetadataPanelVisibleChanged(bool value)
    {
        if (_restoringDirectoryPreferences) return;
        if (_directoryPreferences == null) _settingsService?.Set(MetadataPanelVisibleSettingKey, value);
        else SaveDirectoryPreferences();
    }

    partial void OnIsInfoPanelVisibleChanged(bool value)
    {
        MemoryDiagnostics.Operation(DiagnosticAction.InfoPanelVisibility, DiagnosticId, visible: value);
        if (_restoringDirectoryPreferences) return;
        OnUserChangedInfoPanelVisibility(value);
        if (_directoryPreferences == null) _settingsService?.Set("IsInfoPanelVisible", value);
        else SaveDirectoryPreferences();
    }

    // ── Ratings ──

    public int GetRating(string filePath) => _pinnedFolders.GetRating(filePath);

    public async Task SetRatingAsync(string filePath, int rating)
    {
        if (IsBrowseOnly) return;
        await _pinnedFolders.SetRatingAsync(filePath, rating, () => OnPropertyChanged(nameof(Entries)));
    }

    // ── Pinned Folders ──

    public async Task<bool> IsFolderPinnedAsync(string path)
    {
        return await _fileOps.IsFolderPinnedAsync(path);
    }

    public async Task PinFolderAsync(string path, string displayName)
    {
        if (IsBrowseOnly) return;
        await _fileOps.PinFolderAsync(path, displayName);
        await _pinnedFolders.LoadPinnedFoldersAsync();
    }

    public async Task UnpinFolderAsync(string path)
    {
        if (IsBrowseOnly) return;
        await _fileOps.UnpinFolderAsync(path);
        await _pinnedFolders.LoadPinnedFoldersAsync();
    }

    public async Task PinFolderAsync(string path, string displayName, int groupId)
    {
        if (IsBrowseOnly) return;
        await _pinnedFolders.PinFolderAsync(path, displayName, groupId);
    }

    public async Task UnpinFolderAsync(string path, int groupId)
    {
        if (IsBrowseOnly) return;
        await _pinnedFolders.UnpinFolderAsync(path, groupId);
    }

    public void ToggleCustomGroupCollapsed(int groupId) => _pinnedFolders.ToggleGroupCollapsed(groupId);

    public Task MovePinnedFolderAsync(PinnedFolder pin, int targetGroupId, int? anchorId, bool afterAnchor)
        => IsBrowseOnly ? Task.CompletedTask : _pinnedFolders.MovePinnedFolderAsync(pin, targetGroupId, anchorId, afterAnchor);

    public Task MoveCustomGroupAsync(int groupId, int? anchorGroupId, bool afterAnchor)
        => IsBrowseOnly ? Task.CompletedTask : _pinnedFolders.MoveGroupAsync(groupId, anchorGroupId, afterAnchor);

    public Task ReorderPinnedFolderAsync(string sourcePath, string targetPath)
        => _pinnedFolders.ReorderPinnedFolderAsync(sourcePath, targetPath);



    // ── Load Directory Contents ──

    private async Task LoadDirectoryContentsAsync(bool forceRefresh = false, bool showPlaceholder = false)
    {
        using var operation = MemoryDiagnostics.BeginOperation(DiagnosticAction.DirectoryLoad, DiagnosticId);
        try
        {
            await LoadDirectoryContentsCoreAsync(forceRefresh, showPlaceholder, operation);
        }
        catch (OperationCanceledException) { operation?.Complete(DiagnosticOutcome.Cancelled); throw; }
        catch { operation?.Complete(DiagnosticOutcome.Failed); throw; }
    }

    private async Task LoadDirectoryContentsCoreAsync(bool forceRefresh, bool showPlaceholder, MemoryDiagnosticOperation? operation)
    {
        var work = BeginDirectoryWork();
        var path = _navigation.CurrentPath;
        var previousEntryCount = Entries.Count;
        showPlaceholder |= IsDirectoryLoading;
        ReadErrorMessage = string.Empty;
        var selectionState = CaptureEntryLoadSelectionState();
        if (showPlaceholder)
        {
            IsDirectoryLoading = true;
            ClearSelection();
        }
        IsLoading = showPlaceholder || Entries.Count == 0;
        IReadOnlyList<FileSystemEntry> entries;
        // The search index may be stale. Showing it before the directory snapshot
        // causes a second visible replacement, even when both are already sorted.
        try
        {
            if (showPlaceholder && path != _fileService.TrashDirectory
                && !await Task.Run(() => Directory.Exists(path), work.Token))
                throw new DirectoryNotFoundException($"路径不存在: {path}");
            EnsureSnapshotWorkIsCurrent(work);
            entries = await StreamDirectoryEntriesAsync(
                _fileService,
                path,
                work,
                selectionState,
                restoreInitialSelection: showPlaceholder);
        }
        catch (OperationCanceledException)
        {
            operation?.Complete(DiagnosticOutcome.Cancelled);
            return;
        }
        catch (Exception ex)
        {
            if (!IsCurrentDirectoryWork(work)) { operation?.Complete(DiagnosticOutcome.Cancelled); return; }
            ReadErrorMessage = IsDirectoryAccessDenied(ex)
                ? MacExplorer.Services.Impl.LocalizationText.Get("folder.read_denied")
                : ex.Message;
            if (showPlaceholder) ApplyEntries([]);
            throw;
        }
        finally
        {
            if (IsCurrentDirectoryWork(work))
            {
                IsDirectoryLoading = false;
                IsLoading = false;
            }
        }
        if (!IsCurrentDirectoryWork(work)) { operation?.Complete(DiagnosticOutcome.Cancelled); return; }

        if (previousEntryCount >= 8_000 && entries.Count < previousEntryCount / 2)
            MemoryPressureRelief.Current.NotifyLargeDirectoryLeft(previousEntryCount);

        if (forceRefresh || showPlaceholder)
        {
            _folderPhotoCoverService?.ClearPortfolioCache();
            FolderCoversRefreshRequested?.Invoke();
        }
        StartDirectoryBackgroundWork(entries, work, includeAnalysis: true);
        if (App.IsSearchIndexerInitialized
            && !IsRemoteView && !IsArchiveView && !IsHomePage && !IsSettingsPage
            && !IsAiView && !IsTagView && !IsDiskManagementPage && !IsNetworkPage
            && !IsGitWorkspacePage && !IsDeliveryStaging && !IsSearchMode
            && path != _fileService.TrashDirectory
            && Path.IsPathFullyQualified(path))
        {
            App.Services?.GetService<MacExplorer.Services.Search.SearchIndexer>()
                ?.ReconcileDirectory(path, force: forceRefresh);
        }
        _ = RefreshOpenTreeBranchesAsync();
        _ = RefreshOpenColumnBranchesAsync();
        RefreshLocationStatus();

        // Batch load ratings for current directory
        _ = _pinnedFolders.GetRating(_navigation.CurrentPath); // Just to initialize
        operation?.Complete(count: entries.Count);
    }

    private static bool IsDirectoryAccessDenied(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is UnauthorizedAccessException or System.ComponentModel.Win32Exception { NativeErrorCode: 1 or 13 })
                return true;
        }
        var message = ex.Message;
        return !string.IsNullOrEmpty(message)
            && (message.Contains("UnauthorizedAccess_IODenied", StringComparison.OrdinalIgnoreCase)
                || message.Contains("UnauthorizedAccess", StringComparison.OrdinalIgnoreCase));
    }

    private static string FormatDirectoryErrorMessage(Exception ex, string wrapperKey)
        => IsDirectoryAccessDenied(ex)
            ? MacExplorer.Services.Impl.LocalizationText.Get("folder.read_denied")
            : MacExplorer.Services.Impl.LocalizationText.Get(wrapperKey, ex.Message);

    private void StartDirectoryBackgroundWork(
        IReadOnlyList<FileSystemEntry> entries,
        DirectoryWork work,
        bool includeAnalysis)
    {
        _ = ResolveIconsInBackgroundAsync(entries, work);
        _ = ResolveGitStatusAsync(work);
        _ = ResolvePluginDecorationsAsync(work);
        if (includeAnalysis)
            _ = TriggerImageAnalysisAsync(entries, work);
    }

    internal Task ResolveFileIconsAsync(IReadOnlyList<FileSystemEntry> entries, CancellationToken token)
        => _fileService.ResolveAppIconsAsync(entries, cancellationToken: token);

    private async Task ResolveIconsInBackgroundAsync(IReadOnlyList<FileSystemEntry> entries, DirectoryWork work)
    {
        try
        {
            // IconUrl notifies the realized images directly; replacing/rebuilding
            // the list for icon-only changes would make rows flash again.
            await _fileService.ResolveAppIconsAsync(entries, cancellationToken: work.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger?.LogError(ex, "Failed to resolve app icons"); }
    }

    private async Task TriggerImageAnalysisAsync(IReadOnlyList<FileSystemEntry> entries, DirectoryWork work)
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return;
        var images = _ai.TriggerImageAnalysisAsync(
            entries,
            _navigation.CurrentPath,
            work.Token
        );
        try
        {
            await Task.WhenAll(images, IndexVisibleDocumentsAsync(entries, work.Token));
        }
        catch (OperationCanceledException) when (work.Token.IsCancellationRequested) { }
        catch (Exception ex) { _logger?.LogWarning(ex, "Document indexing failed"); }
    }

    private void ResolveRealEntries(IReadOnlyList<FileSystemEntry> entries, DirectoryWork? existingWork = null)
    {
        if (!entries.Any(e => !e.IsVirtual)) return;
        var work = existingWork ?? BeginDirectoryWork();
        _ = ResolveIconsInBackgroundAsync(entries, work);
    }

    private Task<IReadOnlyList<FileSystemEntry>> StreamDirectoryEntriesAsync(
        IFileService service,
        string path,
        DirectoryWork work,
        EntryLoadSelectionState selectionState,
        bool restoreInitialSelection)
        => StreamDirectorySnapshotsAsync(service, path, work, selectionState, restoreInitialSelection);

    private void ApplyEntries(IReadOnlyList<FileSystemEntry> entries)
    {
        var selectionState = CaptureEntryLoadSelectionState();
        SnapshotApplying?.Invoke();
        ApplyEntriesCore(entries);
        ApplyCachedFolderSizesToEntries(entries, IsHomePage || IsCustomWorkspacePage || IsSmbHostView || IsRemoteView ? null : _navigation.CurrentPath);
        FinalizeEntriesLoad(selectionState, completed: true);
        SnapshotApplied?.Invoke();
    }

    private void ApplyEntriesCore(IReadOnlyList<FileSystemEntry> entries)
    {
        SyncActiveCloudDownloadStates(entries);
        _sortFilter.SetRawEntries(entries);
        _sortFilter.ApplySortAndGroup(sortedEntries => Entries = sortedEntries);
    }

    private EntryLoadSelectionState CaptureEntryLoadSelectionState() => new(
        SelectedEntries.Select(entry => entry.FullPath).ToHashSet(StringComparer.Ordinal),
        _lastClickedPath,
        PendingSelectFileName,
        ScrollBehaviorAfterLoad);

    private void FinalizeEntriesLoad(EntryLoadSelectionState state, bool completed)
    {
        if (completed && TrySelectPastedEntries()) return;

        var restoredSelection = new List<FileSystemEntry>();
        FileSystemEntry? restoredAnchor = null;

        // Restore selected entry when navigating back/forward
        if (IsRestoringNavigation)
        {
            var savedPath = _navigation.CurrentHistoryEntry?.SelectedEntryPath
                ?? _navigation.GetSavedSelectedEntryPath(_navigation.CurrentPath);
            var savedName = _navigation.CurrentHistoryEntry?.SelectedEntryName
                ?? _navigation.GetSavedSelectedEntryName(_navigation.CurrentPath);
            FileSystemEntry? entry = null;
            if (savedPath != null)
                entry = Entries.FirstOrDefault(e => string.Equals(e.FullPath, savedPath, StringComparison.Ordinal));
            if (entry == null && savedName != null)
                entry = Entries.FirstOrDefault(e => e.Name == savedName);
            if (entry != null)
            {
                restoredSelection.Add(entry);
                restoredAnchor = entry;
            }
        }

        // Auto-select a specific file (e.g. from breadcrumb search suggestion)
        if (state.PendingSelectFileName != null)
        {
            var target = Entries.FirstOrDefault(e => e.Name == state.PendingSelectFileName);
            if (target != null)
            {
                restoredSelection.Clear();
                restoredSelection.Add(target);
                restoredAnchor = target;
            }
            if (completed && string.Equals(PendingSelectFileName, state.PendingSelectFileName, StringComparison.Ordinal))
                PendingSelectFileName = null;
        }
        else if (restoredSelection.Count == 0 && state.SelectedPaths.Count > 0)
        {
            restoredSelection = GetSelectableEntries()
                .Where(e => state.SelectedPaths.Contains(e.FullPath))
                .ToList();

            restoredAnchor = state.AnchorPath == null
                ? restoredSelection.FirstOrDefault()
                : restoredSelection.FirstOrDefault(e => string.Equals(e.FullPath, state.AnchorPath, StringComparison.Ordinal))
                    ?? restoredSelection.FirstOrDefault();
        }

        if (restoredSelection.Count > 0 || completed)
            ReplaceSelection(restoredSelection, restoredAnchor);

        // Reset to PreservePosition so background icon/thumbnail updates don't affect scroll.
        // During history restore, keep the mode alive until the view actually scrolls to the target.
        if (completed && ScrollBehaviorAfterLoad is not ScrollMode.RestoreNavigation and not ScrollMode.ScrollToSelected)
        {
            ScrollBehaviorAfterLoad = ScrollMode.PreservePosition;
        }
    }

    private async Task ResolveGitStatusAsync(DirectoryWork work)
    {
        if (_gitStatusService == null) return;
        try
        {
            work.Token.ThrowIfCancellationRequested();
            var directoryPath = _navigation.CurrentPath;
            var repoStatus = await _gitStatusService.GetRepoStatusAsync(directoryPath);
            if (!IsCurrentDirectoryWork(work)) return;
            if (repoStatus == null)
            {
                _directoryGitRepository = null;
                return;
            }
            var snapshot = new List<FileSystemEntry>(Entries);
            _logger?.LogDebug("[GIT] ResolveGitStatusAsync start, path={Path}, entries={Count}", directoryPath, snapshot.Count);

            var repoRoot = repoStatus.RepoRoot.TrimEnd('/', '\\');
            var pathComparison = Platforms.Abstractions.PlatformPath.Comparison;
            var repoRootSlash = repoRoot + "/";
            var repoRootBackslash = repoRoot + "\\";
            var currentRelativePath = Path.GetRelativePath(repoRoot, directoryPath).Replace('\\', '/');

            var (changed, isRepoDir) = await Task.Run(() =>
            {
                work.Token.ThrowIfCancellationRequested();
                var anyChanged = false;
                var candidates = new List<(int index, string relativePath)>();

                for (int i = 0; i < snapshot.Count; i++)
                {
                    var entry = snapshot[i];
                    if (entry.IsVirtual) continue;
                    var fullPath = entry.FullPath;
                    if (!fullPath.StartsWith(repoRootSlash, pathComparison)
                        && !fullPath.StartsWith(repoRootBackslash, pathComparison))
                        continue;

                    if (entry.GitStatus != GitFileStatus.None)
                    {
                        snapshot[i] = CopyWithGit(entry, repoRoot, entry.GitStatus, entry.HasGitChanges);
                        anyChanged = true;
                        continue;
                    }

                    var relativePath = fullPath[(repoRoot.Length + 1)..].Replace('\\', '/');
                    if (repoStatus.FileStatuses.TryGetValue(relativePath, out var status))
                    {
                        if (status == GitFileStatus.Ignored) continue;
                        snapshot[i] = CopyWithGit(entry, repoRoot, gitStatus: status);
                        anyChanged = true;
                    }
                    else
                    {
                        candidates.Add((i, relativePath));
                    }
                }

                var ignoredPaths = candidates.Count > 0 || currentRelativePath != "."
                    ? GitStatusService.GetIgnoredPaths(repoRoot)
                    : [];
                work.Token.ThrowIfCancellationRequested();

                var repoDir = GitStatusService.IsRepositoryPath(currentRelativePath)
                    && !ignoredPaths.Contains(currentRelativePath)
                    && !HasAncestorPath(currentRelativePath, ignoredPaths);

                if (candidates.Count > 0)
                {
                    foreach (var (index, relativePath) in candidates)
                    {
                        if (ignoredPaths.Contains(relativePath)
                            || HasAncestorPath(relativePath, ignoredPaths))
                            continue;

                        var entry = snapshot[index];
                        if (entry.IsDirectory)
                        {
                            if (repoStatus.HasAnyChange(relativePath))
                                snapshot[index] = CopyWithGit(entry, repoRoot, hasGitChanges: true);
                            else
                                snapshot[index] = CopyWithGit(entry, repoRoot, gitStatus: GitFileStatus.Unmodified);
                        }
                        else
                        {
                            snapshot[index] = CopyWithGit(entry, repoRoot, gitStatus: GitFileStatus.Unmodified);
                        }
                        anyChanged = true;
                    }
                }

                return (anyChanged, repoDir);
            }, work.Token);

            if (!IsCurrentDirectoryWork(work)) return;
            _directoryGitRepository = isRepoDir ? (directoryPath, repoRoot) : null;

            if (changed && IsCurrentDirectoryWork(work))
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (!IsCurrentDirectoryWork(work)) return;
                    Performance.FileListPerformanceMetrics.GitItemsUpdated(
                        FileGitPresentationUpdater.Apply(Entries, snapshot));
                });
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _logger?.LogWarning(ex, "Git status resolve failed"); }
    }

    public void StopDirectoryWork()
    {
        CancelDirectoryWork();
        _navigation.SetWatchedDirectory(null);
        PauseTreeWork();
        PauseColumnWork();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _searchMemoryLease?.Dispose();
        _searchMemoryLease = null;
        CancelDocumentIndex();
        _columnLayoutService.Committed -= SaveDirectoryPreferences;
        _disposed = true;
        _folderPhotoCoverService?.ClearPortfolioCache();
        if (_gitStatusService != null) _gitStatusService.RepositoryChanged -= OnGitRepositoryChanged;
        if (_gitWorkspaceService != null) _gitWorkspaceService.Changed -= OnGitWorkspaceChanged;
        UnsubscribePluginContributions();
        UnsubscribeRecentFilesHistory();
        UnsubscribeCloudDrive();
        UnsubscribeFolderSizes();
        _memoryLifetime?.SetState(DiagnosticObjectState.Disposed);
        _navigation.ReleaseDiagnosticLifetime();
        if (_localizationService != null) _localizationService.LanguageChanged -= OnInterfaceLanguageChanged;
        if (_settingsService != null) _settingsService.SettingChanged -= OnSettingsChanged;
        if (_pluginManager != null) _pluginManager.Changed -= OnPluginsChanged;
        DisposePendingPluginSurface();
        _pluginLifetime.Cancel();
        StopTreeWork();
        StopColumnWork();
        _directoryChangeNotifier?.Unsubscribe(this);

        try
        {
            _startupSidebarCts.Cancel();
            lock (_directoryWorkLock)
            {
                _directoryWorkCts.Cancel();
                _directoryWorkCts.Dispose();
                _directoryWorkGeneration++;
            }
            CancelQueuedMetadataLoad();
            _navigation.SetWatchedDirectory(null);
        }
        catch { }
        _fileOps.RequestRename -= OnFileOpsRenameRequested;
        Entries.CollectionChanged -= OnEntriesCollectionChanged;
        SelectedEntries.CollectionChanged -= OnSelectedEntriesCollectionChanged;
        _navigation.PropertyChanged -= OnNavigationPropertyChanged;
        _ai.PropertyChanged -= OnAiPropertyChanged;
        Volatile.Write(ref _activeAiTextSearchWorkGeneration, -1);
        _ai.Reset();
        _archive.PropertyChanged -= OnArchivePropertyChanged;
        _pinnedFolders.PropertyChanged -= OnPinnedFoldersPropertyChanged;
        _pinnedFolders.Dispose();
        _sortFilter.PropertyChanged -= OnSortFilterPropertyChanged;
        _fileOps.PropertyChanged -= OnFileOpsPropertyChanged;
        if (_fileTagService != null)
        {
            _fileTagService.TagsChanged -= OnTagsChanged;
            _fileTagService.TagRenamed -= OnTagRenamed;
        }
        SetLocationRemoteServer(null);
        if (_volumeMonitorService != null)
            _volumeMonitorService.VolumesChanged -= OnVolumesChanged;
        _metadataLoadDebounceCts?.Dispose();
        _startupSidebarCts.Dispose();
        _selectedEntriesSet.Clear();
        _selectionFlaggedEntries.Clear();
        SelectedEntries.Clear();
        Entries.Clear();
        _sortFilter.ClearEntries();
        SidebarTags.Clear();
        _lastClickedEntry = null;
        _lastClickedPath = null;
        CurrentMetadata = null;
        _navigation.ClearAllHistory();
    }

    private DirectoryWork BeginDirectoryWork()
    {
        lock (_directoryWorkLock)
        {
            if (_disposed)
                return new DirectoryWork(++_directoryWorkGeneration, new CancellationToken(canceled: true));
            _directoryWorkCts.Cancel();
            _directoryWorkCts.Dispose();
            _directoryWorkCts = new CancellationTokenSource();
            return new DirectoryWork(++_directoryWorkGeneration, _directoryWorkCts.Token);
        }
    }

    private void CancelDirectoryWork()
    {
        lock (_directoryWorkLock)
        {
            if (_disposed)
            {
                _directoryWorkGeneration++;
                return;
            }
            _directoryWorkCts.Cancel();
            _directoryWorkCts.Dispose();
            _directoryWorkCts = new CancellationTokenSource();
            _directoryWorkGeneration++;
        }
        IsLoading = false;
        IsDirectoryLoading = false;
    }

    private bool IsCurrentDirectoryWork(DirectoryWork work)
    {
        return !_disposed
            && !work.Token.IsCancellationRequested
            && Volatile.Read(ref _directoryWorkGeneration) == work.Generation;
    }

    private readonly record struct DirectoryWork(int Generation, CancellationToken Token);
    private sealed record EntryLoadSelectionState(
        HashSet<string> SelectedPaths,
        string? AnchorPath,
        string? PendingSelectFileName,
        ScrollMode ScrollBehavior);

    private void ApplyEntriesPreservingSelection(IReadOnlyList<FileSystemEntry> entries)
    {
        ApplyEntries(entries);
    }

    private static bool HasAncestorPath(string relativePath, HashSet<string> paths)
    {
        var slash = relativePath.LastIndexOf('/');
        while (slash > 0)
        {
            if (paths.Contains(relativePath[..slash]))
                return true;
            slash = relativePath.LastIndexOf('/', slash - 1);
        }
        return false;
    }

    private static FileSystemEntry CopyWithGit(FileSystemEntry src, string repoRoot, GitFileStatus gitStatus = GitFileStatus.None, bool hasGitChanges = false) => new()
    {
        FullPath = src.FullPath,
        Name = src.Name,
        IsDirectory = src.IsDirectory,
        Size = src.Size,
        LastModified = src.LastModified,
        Created = src.Created,
        Extension = src.Extension,
        IsHidden = src.IsHidden,
        IsSymbolicLink = src.IsSymbolicLink,
        IsReadable = src.IsReadable,
        IsWritable = src.IsWritable,
        Package = src.Package,
        IconKey = src.IconKey,
        IconUrl = src.IconUrl,
        ThumbnailUrl = src.ThumbnailUrl,
        IsVirtual = src.IsVirtual,
        VirtualFolderType = src.VirtualFolderType,
        VirtualFolderKey = src.VirtualFolderKey,
        VirtualItemCount = src.VirtualItemCount,
        GitRepoRoot = repoRoot,
        GitStatus = gitStatus,
        HasGitChanges = hasGitChanges
    };

    /// <summary>
    /// Check if a path is under /Applications and needs to merge /System/Applications counterpart.
    /// These paths should not use the index because the merge logic is in GetDirectoryContentsAsync.
    /// </summary>
    private static bool IsApplicationsPath(string path)
    {
        return path == "/Applications" || path.StartsWith("/Applications/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Activates the app window so that subsequent clicks (e.g. context menu items)
    /// are processed immediately without needing an extra focus click.
    /// </summary>
    private void ActivateAppWindow()
    {
        // Handled natively by Avalonia's window management
    }

    private List<SidebarItem> BuildSidebarFavorites()
    {
        var home = _fileService.HomeDirectory;
        return new()
        {
            new() { Name = UserName, Path = home, IconKey = "person", IconData = Icons.Person, IconColor = "#54A3F7" },
            new() { Name = DesktopName, Path = home + "/Desktop", IconKey = "desktop", IconData = Icons.Desktop, IconColor = "#54A3F7" },
            new() { Name = DocumentsName, Path = home + "/Documents", IconKey = "filetext", IconData = Icons.FileText, IconColor = "#3B82F6" },
            new() { Name = DownloadsName, Path = home + "/Downloads", IconKey = "download", IconData = Icons.Download, IconColor = "#22C55E" },
            new() { Name = PicturesName, Path = home + "/Pictures", IconKey = "image", IconData = Icons.Image, IconColor = "#E8912D" },
            new() { Name = MusicName, Path = home + "/Music", IconKey = "music", IconData = Icons.Music, IconColor = "#EC4899" },
        };
    }

    private List<SidebarItem> BuildSidebarLocations()
    {
        var rootPath = OperatingSystem.IsWindows()
            ? Platforms.Abstractions.PlatformPath.Normalize(_fileService.RootDirectory)
            : "/";
        var items = new List<SidebarItem>
        {
            new() { Name = VolumeName, Path = rootPath, IconKey = "folder", IconData = Icons.ExternalDrive, IconColor = "#22D3EE" },
        };
        foreach (var vol in LocalVolumes)
        {
            items.Add(new SidebarItem
            {
                Name = vol.DisplayName,
                Path = Platforms.Abstractions.PlatformPath.Normalize(vol.Path),
                IconKey = "folder",
                IconData = Icons.ExternalDrive,
                IconColor = "#22D3EE"
            });
        }
        return items;
    }

    private List<SidebarItem> BuildSidebarAiItems()
    {
        if (!AiViewModel.IsSupportedOnCurrentPlatform) return [];
        return new()
        {
            new() { Name = "人物", Path = VirtualPath.AiPeople, IconKey = "people", IconData = Icons.People, IconColor = "#EC4899" },
            new() { Name = "分类", Path = VirtualPath.AiCategories, IconKey = "grid", IconData = Icons.Grid, IconColor = "#8B5CF6" },
            new() { Name = "地点", Path = VirtualPath.AiLocations, IconKey = "location", IconData = Icons.Location, IconColor = "#EF4444" },
            new() { Name = "日期", Path = VirtualPath.AiDates, IconKey = "calendar", IconData = Icons.Calendar, IconColor = "#F59E0B" },
            new() { Name = "文字搜索", Path = VirtualPath.AiTextSearch, IconKey = "search", IconData = Icons.Search, IconColor = "#3B82F6" },
        };
    }

}

// Enums - kept here for backward compatibility
public enum ViewMode { Grid, List, Column, Gallery, Tree }
public enum SortField { Name, Modified, Size, Type, Created, Extension }
public enum SortPriority { Files, Folders, None }
public enum GroupField { None, Type, Modified, Size }

public class FileGroup
{
    public string Name { get; init; } = "";
    public List<FileSystemEntry> Entries { get; init; } = [];
}
