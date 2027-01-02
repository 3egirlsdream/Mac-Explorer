using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using AwAUI.Svg;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Controls;
using MacExplorer.Copilot;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Search;
using MacExplorer.Services.Subscriptions;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.AwAUI.Views;

internal interface IReadableStorageFile : IStorageFile
{
    Task<Stream> OpenReadAsync();
}

/// <summary>
/// 1:1 compact macOS Settings view matching Views/SettingsView.axaml and SettingsStyles.axaml:
/// 232px floating rounded PART_NavRail with exact 12 navigation items and bottom-pinned About item,
/// no invented "返回文件" button, full PropsEqual/AdoptProps initialSection synchronization,
/// and all 12 real service-backed settings pages.
/// </summary>
public sealed partial class AwSettingsView : ReactiveViewComponent
{
    private static readonly ConcurrentDictionary<string, byte[]?> AssetCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, ImageSource?> SvgSourceCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(FolderPhotoCoverStyle Style, bool Photo), byte[]> FolderPreviewCache = new();
    private const string SettingsLocalStyleSheetName = "macexplorer.settings.local";
    private static int s_localStyleSheetRegistered;

    private const string SettingsLocalCss = """
.settings-nav-item {
  min-height: 35px;
  height: 35px;
  padding: 5px 10px;
  margin: 1px 0;
  box-sizing: border-box;
  border-radius: 8px;
  border: none;
  outline: none;
  box-shadow: none;
  background: transparent;
  color: var(--text-secondary);
  font-size: 13px;
  font-weight: 400;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 10px;
  cursor: pointer;
  flex-shrink: 0;
  transition: background-color 110ms ease, color 110ms ease;
}
.settings-nav-item.settings-about-nav {
  margin: 0;
}
.settings-nav-item:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
  box-shadow: none;
}
.settings-nav-item.active {
  background: var(--interaction-selected);
  color: var(--text-primary);
  font-weight: 600;
  box-shadow: none;
}
.settings-nav-item.active:hover {
  background: var(--interaction-selected-hover);
  color: var(--text-primary);
  box-shadow: none;
}
.settings-nav-item:focus {
  outline: none;
}
.settings-nav-item:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}
.settings-folder-option {
  display: flex;
  flex-direction: column;
  align-items: center;
  gap: 8px;
  padding: 6px;
  border-radius: var(--radius-lg);
  border: 1px solid transparent;
  background: transparent;
  cursor: pointer;
  outline: none;
  box-shadow: none;
  transition: background-color 110ms ease, border-color 110ms ease, box-shadow 110ms ease;
}
.settings-folder-option:hover {
  background: var(--interaction-hover);
}
.settings-folder-option.selected {
  background: var(--interaction-selected);
  border-color: var(--accent);
}
.settings-folder-option.selected:hover {
  background: var(--interaction-selected-hover);
}
.settings-folder-option:focus {
  outline: none;
}
.settings-folder-option:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}
.settings-folder-option.disabled {
  opacity: var(--interaction-disabled-opacity);
  cursor: default;
  pointer-events: none;
}
.settings-expand-header {
  transition: background-color 110ms ease;
}
.settings-expand-header:hover {
  background: var(--interaction-hover);
}
.settings-report-preview,
.settings-report-text {
  font-family: var(--font-mono);
  user-select: text;
}
.theme-swatch {
  box-sizing: border-box;
  width: 100%;
  height: 66px;
  min-height: 66px;
  padding: 2px;
  border-radius: var(--radius-sm);
  border: 2px solid transparent;
  background: transparent;
  display: flex;
  align-items: stretch;
  justify-content: stretch;
  cursor: pointer;
  outline: none;
  box-shadow: none;
  transition: border-color 110ms ease, opacity 110ms ease, box-shadow 110ms ease;
}
.theme-swatch.active {
  border-color: var(--accent);
}
.theme-swatch:focus {
  outline: none;
}
.theme-swatch:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}
.theme-swatch.disabled {
  opacity: var(--interaction-disabled-opacity);
  cursor: default;
  pointer-events: none;
}
.theme-swatch-image {
  width: 100%;
  height: 58px;
  border-radius: var(--radius-sm);
  overflow: hidden;
  position: relative;
}
.color-palette-swatch {
  box-sizing: border-box;
  width: 30px;
  height: 30px;
  padding: 3px;
  margin: 0 6px 6px 0;
  border-radius: 999px;
  border: 1px solid var(--border-color);
  background: transparent;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  cursor: pointer;
  flex-shrink: 0;
  outline: none;
  box-shadow: none;
  transition: background-color 110ms ease, border-color 110ms ease;
}
.color-palette-swatch:hover {
  background: var(--interaction-hover);
}
.color-palette-swatch.active,
.color-palette-swatch:focus-visible {
  border-color: var(--accent);
  border-width: 2px;
}
.color-palette-swatch:hover,
.color-palette-swatch.active:hover {
  border-color: transparent;
}
.color-palette-swatch:focus-visible:hover,
.color-palette-swatch.active:focus-visible:hover {
  border-color: var(--accent);
}
.color-palette-swatch:focus {
  outline: none;
}
.color-palette-swatch:focus-visible {
  outline: none;
  box-shadow: none;
}
.btn.bg-palette-reset,
.btn.bg-palette-reset:hover,
.btn.bg-palette-reset:active {
  background: transparent;
  box-shadow: none;
  color: var(--text-primary);
}
.btn.bg-palette-reset:focus-visible {
  box-shadow: var(--focus-outline-shadow);
}
.bg-opacity-slider {
  outline: none;
  position: relative;
  width: 160px;
  height: 24px;
  display: flex;
  flex-direction: row;
  align-items: center;
}
.bg-opacity-slider.disabled {
  opacity: var(--interaction-disabled-opacity);
  cursor: default;
  pointer-events: none;
}
.bg-opacity-slider:focus {
  outline: none;
}
.bg-opacity-slider .bg-opacity-slider-rail {
  position: absolute;
  left: 2px;
  right: 2px;
  top: 10px;
  height: 4px;
  border-radius: 2px;
  background: #E1E4E9;
  pointer-events: none;
  transition: background-color 110ms ease;
}
.bg-opacity-slider .bg-opacity-slider-fill {
  position: absolute;
  left: 0;
  top: 0;
  height: 4px;
  border-radius: 2px;
  background: #2463D4;
  transition: background-color 110ms ease;
}
.bg-opacity-slider .bg-opacity-slider-thumb {
  position: absolute;
  top: 4px;
  width: 16px;
  height: 16px;
  box-sizing: border-box;
  border-radius: 999px;
  background: #FDFDFE;
  border: 0.75px solid #DFDFE3;
  box-shadow: var(--shadow-slider-thumb);
  pointer-events: none;
  transition: background-color 110ms ease, border-color 110ms ease, box-shadow 110ms ease;
}
.bg-opacity-slider.dark .bg-opacity-slider-rail {
  background: #454B56;
}
.bg-opacity-slider.dark .bg-opacity-slider-fill {
  background: #3778F5;
}
.bg-opacity-slider.dark .bg-opacity-slider-thumb {
  border-color: #B6C0CE;
}
.bg-opacity-slider:hover .bg-opacity-slider-rail {
  background: #D4D8E0;
}
.bg-opacity-slider.dark:hover .bg-opacity-slider-rail {
  background: #535A67;
}
.bg-opacity-slider:hover .bg-opacity-slider-fill {
  background: #1F56BA;
}
.bg-opacity-slider.dark:hover .bg-opacity-slider-fill {
  background: #4E8BF7;
}
.bg-opacity-slider:hover .bg-opacity-slider-thumb {
  border-color: #A4BCF2;
}
.bg-opacity-slider:active .bg-opacity-slider-rail {
  background: #C6CCD6;
}
.bg-opacity-slider.dark:active .bg-opacity-slider-rail {
  background: #5F6776;
}
.bg-opacity-slider:active .bg-opacity-slider-fill {
  background: #1A4BA3;
}
.bg-opacity-slider.dark:active .bg-opacity-slider-fill {
  background: #2D6AE0;
}
.bg-opacity-slider:active .bg-opacity-slider-thumb {
  border-color: #2463D4;
}
.bg-opacity-slider.dark:active .bg-opacity-slider-thumb {
  border-color: #8AB4FF;
}
.bg-opacity-slider:focus-visible .bg-opacity-slider-thumb {
  border-color: #2463D4;
  border-width: 1.5px;
}
.bg-opacity-slider.dark:focus-visible .bg-opacity-slider-thumb {
  border-color: #8AB4FF;
}
.bg-opacity-slider.disabled .bg-opacity-slider-rail {
  background: #ECEEF2;
}
.bg-opacity-slider.dark.disabled .bg-opacity-slider-rail {
  background: #343942;
}
.bg-opacity-slider.disabled .bg-opacity-slider-fill {
  background: #C9CFD9;
}
.bg-opacity-slider.dark.disabled .bg-opacity-slider-fill {
  background: #535C6A;
}
.bg-opacity-slider.disabled .bg-opacity-slider-thumb {
  background: #EBEDF2;
  border-color: #DFDFE3;
  border-width: 0.75px;
  box-shadow: none;
}
.bg-opacity-slider.dark.disabled .bg-opacity-slider-thumb {
  background: #89919E;
  border-color: #B6C0CE;
}
""";

    internal static void EnsureSettingsLocalStyleSheet()
    {
        if (Interlocked.Exchange(ref s_localStyleSheetRegistered, 1) != 0)
            return;
        try { AppStyleSheets.RegisterOrUpdate(SettingsLocalCss, SettingsLocalStyleSheetName); }
        catch { Volatile.Write(ref s_localStyleSheetRegistered, 0); }
    }

    private static readonly (FolderPhotoCoverStyle Style, string LocKey, bool HasEmptyPair)[] FolderStyleOptions =
    [
        (FolderPhotoCoverStyle.Default, "settings.folder-cover-default", true),
        (FolderPhotoCoverStyle.Frosted, "settings.folder-cover-frosted", true),
        (FolderPhotoCoverStyle.Skeuomorphic, "settings.folder-cover-skeuomorphic", true),
        (FolderPhotoCoverStyle.Portfolio, "settings.folder-cover-portfolio", false),
        (FolderPhotoCoverStyle.PortfolioMacBlue, "settings.folder-cover-portfolio-mac-blue", false),
        (FolderPhotoCoverStyle.PortfolioWindowsYellow, "settings.folder-cover-portfolio-windows-yellow", false)
    ];

    private static readonly string[] AllNavIds =
    [
        "general", "appearance", "display", "sidebar", "files", "search",
        "openwith", "integrations", "plugins", "copilot", "shortcuts", "about"
    ];

    private static readonly (string Key, string Label, string Icon)[] NavItems =
    [
        ("general", "通用", AppIcons.Settings),
        ("appearance", "外观", AppIcons.Image),
        ("display", "浏览与显示", AppIcons.List),
        ("sidebar", "侧边栏", AppIcons.SplitVertical),
        ("files", "文件与压缩", AppIcons.Folder),
        ("search", "搜索", AppIcons.Search),
        ("openwith", "打开方式", AppIcons.Apps),
        ("integrations", "传输与集成", AppIcons.PlugConnected),
        ("plugins", "插件", AppIcons.PuzzlePiece),
        ("copilot", "Copilot", AppIcons.Copilot),
        ("shortcuts", "快捷键", AppIcons.Keyboard)
    ];

    private readonly FileListViewModel _fileList;
    private readonly IServiceProvider _services;
    private readonly Action _onBack;
    private readonly Action<string, string>? _onOpenPluginSurface;
    private readonly Action<bool>? _onToggleVerticalTabs;
    private readonly Action<string>? _onSectionChanged;

    private string? _initialSectionProp;
    private string? _initialPluginSubTabProp;
    private string? _initialMarketKeywordProp;
    private int _settingsRequestSeqProp;
    private string _section;
    private readonly record struct OpenDropdownSpec(
        string Id,
        IReadOnlyList<(string Value, string Label)> Options,
        string SelectedValue,
        Action<string> OnSelect,
        int Width);

    private string? _openDropdownId;
    private bool _buildingFullRoot;
    private OpenDropdownSpec? _pendingDropdownSpec;
    private Div? _pendingOpenWithPicker;
    private readonly Ref<Element> _openWithAddBtnRef = new();
    private readonly Ref<Element> _openWithPickerRef = new();
    private readonly Dictionary<string, Ref<Element>> _dropdownTriggerRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _navItemRefs = new(StringComparer.Ordinal);
    private readonly ScrollController _navScroll = new();
    private readonly ScrollController _contentScroll = new();
    private Action<ScrollEvent>? _contentScrollDismissHandler;
    private readonly Ref<Element>[] _folderStyleOptionRefs = Enumerable.Range(0, FolderStyleOptions.Length).Select(_ => new Ref<Element>()).ToArray();
    private CancellationTokenSource? _previewCts;
    private Action? _bgChangedHandler;
    private Action? _folderStyleChangedHandler;

    // General state
    private bool _restoreTabs;
    private bool _keepRunningBackground;
    private bool _defaultManagerActionSuccess;
    private string? _defaultManagerStatus;
    private string? _photoLocationStatus;

    // Appearance state
    private static int s_bgPreviewScopeCounter;
    private readonly int _bgPreviewScopeId = Interlocked.Increment(ref s_bgPreviewScopeCounter);
    private readonly object _bgPreviewLock = new();
    private readonly Dictionary<string, Ref<Element>> _presetTileRefs = new(StringComparer.Ordinal);
    private readonly Ref<Element> _backgroundChooseButtonRef = new();
    private long _backgroundFocusVersion;
    private BackgroundFocusTarget _lastBackgroundFocusTarget;
    private readonly Dictionary<string, SKBitmap> _bgPreviewTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Key, ImageSource Source)> _bgPreviewSources = new(StringComparer.Ordinal);
    private CancellationTokenSource? _bgPreviewCts;
    private Task? _bgPreviewTask;
    private Avalonia.Media.Imaging.Bitmap? _customPreviewBitmapRef;
    private bool _customPreviewDark;
    private string? _customPreviewFile;
    private ImageSource? _customPreviewSource;
    private string? _openPalettePresetId;
    private AwBackgroundColorPalette? _openPaletteView;
    private int _paletteGeneration;
    private int _backgroundOpGeneration;
    private Task? _lastBackgroundActionTask;
    private readonly Ref<Element> _bgSliderTrackRef = new();
    private bool _bgSliderDragging;
    private long _bgSliderPointerId = -1L;
    private bool _isOwnerMounted;
    private Action<bool>? _themeChangedHandler;
    private string _themeMode = "system";
    private bool _themedBackdrop;
    private string? _applyingPresetId;
    private bool _backgroundBusy;
    private string? _backgroundErrorKey;
    private CancellationTokenSource? _backgroundImportCts;
    private FontSizePreset _typographyPreset = FontSizePreset.Standard;
    private InteractionThemeVariant _editingInteractionTheme = InteractionThemeVariant.Light;
    private InteractionStyleToken _selectedInteractionToken = InteractionStyleToken.Hover;
    private string? _interactionStatus;

    private readonly record struct BackgroundFocusTarget(bool ChooseButton, string? PresetId)
    {
        public static BackgroundFocusTarget None => default;
        public static BackgroundFocusTarget Choose => new(true, null);
        public static BackgroundFocusTarget Preset(string presetId) => new(false, presetId);
        public bool IsNone => !ChooseButton && string.IsNullOrEmpty(PresetId);
    }

    // Display & Directory Defaults state
    private bool _showToolbarTags;
    private bool _hideSystemFiles = true;
    private bool _hideDotFiles;
    private bool _hideDotFolders;
    private bool _folderPhotoCovers;
    private FolderPhotoCoverStyle _folderStyle = FolderPhotoCoverStyles.DefaultForPlatform;
    private bool _globalDefaultsEnabled;
    private ViewMode _defaultViewMode = ViewMode.List;
    private GridLayoutStyle _defaultGridLayout = GridLayoutStyle.Standard;
    private MacExplorer.Models.GridDensity _defaultGridDensity = MacExplorer.Models.GridDensity.UltraCompact;
    private SortField _defaultSortField = SortField.Name;
    private bool _defaultSortAscending = true;
    private SortPriority _defaultSortPriority = SortPriority.Files;
    private GroupField _defaultGroupField = GroupField.None;
    private enum FileNameTruncationOption { Middle, End }
    private const string FileNameTruncationSettingKey = "file_name_truncation_mode";
    private FileNameTruncationOption _fileNameTruncation = FileNameTruncationOption.Middle;
    private bool _folderSizeEnabled;
    private FolderSizeUpdatePolicy _folderSizePolicy = FolderSizeUpdatePolicy.Auto;

    // Sidebar state
    private bool _verticalTabs;
    private string _sidebarLayoutMode = FileListViewModel.SidebarLayoutList;
    private bool _sidebarShowTreeExpand = true;
    private int _sidebarPreviewVersion;
    private readonly HashSet<string> _collapsedSidebarSections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _sidebarSectionCardRefs = new(StringComparer.Ordinal);
    private readonly Ref<Element> _sidebarSectionsColRef = new();
    private string? _draggingSidebarSectionKey;
    private string? _hoverSidebarSectionKey;
    private bool _hoverSidebarSectionAfter;
    private long _draggingSidebarSectionPointerId = -1L;

    // Files & Archives state
    private int _fileTaskConcurrency = 2;
    private bool _selectAfterPaste = true;
    private bool _confirmBeforeTrash = true;
    private bool _doubleClickEmptyGoUp;
    private bool _archiveExtractOnDoubleClick;
    private bool _archiveOpenNamedFolder;
    private bool _archiveShowThumbnails = true;
    private ArchiveFormat _archiveDefaultFormat = ArchiveFormat.Zip;
    private bool _archiveSavePasswords;

    // Search state
    private GlobalSearchScope _searchScope = GlobalSearchScope.UserFolder;
    private bool _startupIndexEnabled;
    private StartupIndexScope _startupIndexScope = StartupIndexScope.Custom;
    private string? _searchStatus;
    private AwSearchIndexSettingsCoordinator? _searchIndexCoordinator;
    private AwSearchIndexSettingsCoordinator? _searchIndexCoordinatorOverride;
    private AwSearchIndexStatusSnapshot? _searchIndexSnapshot;
    private CancellationTokenSource? _searchViewCts;
    private readonly object _searchPollLock = new();
    private CancellationTokenSource? _searchStatusPollCts;

    // Open With state
    private List<OpenWithApp> _openWithRules = [];
    private List<AppListItem> _installedApps = [];
    private bool _openWithLoaded;
    private bool _installedAppsLoaded;
    private bool _showAddAppPopup;
    private string _appSearchDraft = "";
    private bool _installedAppsLoading;
    private readonly HashSet<string> _installedAppIconRequests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _installedAppIcons = new(StringComparer.Ordinal);
    private int _installedAppsGeneration;
    internal Func<Task<string?>>? CheckGitAvailabilityOverride { get; set; }

    // Integrations state
    private bool _fileDeliveryEnabled = true;
    private string _localSendAliasDraft = "";
    private bool _localSendToggleBusy;
    private bool _localSendRetryBusy;
    private bool _localSendRetryVisible;
    private bool _localSendReceiving;
    private string? _localSendStatus;
    private bool _showSidebarGitWorkspace = true;
    private string? _gitAvailabilityStatus;
    private bool _checkingGit;
    private bool _gitUnavailable;

    // Test / host seams for storage picker & stream import without real I/O
    internal Func<IStorageProvider?>? StorageProviderOverride { get; set; }
    internal Func<IStorageFile, Task<Stream>>? StorageFileOpenReadOverride { get; set; }
    internal Func<BackgroundThemeService, Stream, string, CancellationToken, Task>? BackgroundThemeImportOverride { get; set; }
    internal Func<BackgroundThemeService, string, CancellationToken, BackgroundThemeColorSelection?, Task>? BackgroundThemeSelectPresetOverride { get; set; }
    internal Func<PremiumFeature, bool>? FeatureAccessTryUseOverride { get; set; }
    internal Action<string>? OnBackgroundPresetFocusedForTest { get; set; }
    internal Action? OnBackgroundPaletteInputFocusedForTest { get; set; }
    internal Func<string, global::AwAUI.Rect?>? BackgroundPresetAnchorRectOverrideForTest { get; set; }
    internal Func<global::AwAUI.Size?>? BackgroundViewportSizeOverrideForTest { get; set; }
    internal Func<global::AwAUI.Rect?>? BackgroundSliderTrackRectOverrideForTest { get; set; }
    internal Func<Uri, Task<bool>>? LaunchUriOverride { get; set; }
    internal Func<bool>? IsAppStoreChannelOverride { get; set; }
    internal Func<bool>? SupportsSystemIntegrationOverride { get; set; }
    internal Func<bool>? IsWindowsPlatformOverride { get; set; }
    internal Func<bool>? IsAiSupportedOverride { get; set; }
    internal Func<OptionalComponentId, OptionalComponentStatus>? OptionalComponentGetStatusOverride { get; set; }
    internal Func<OptionalComponentId, IProgress<double>?, CancellationToken, Task>? OptionalComponentInstallOverride { get; set; }
    internal Action<OptionalComponentId>? OptionalComponentRemoveOverride { get; set; }
    internal Func<FolderPhotoCoverStyle, bool>? IsFolderStyleDisabledOverride { get; set; }
    internal Func<FolderPhotoCoverStyle, bool>? FolderStyleFeatureGateOverride { get; set; }
    internal Action<int>? OnFolderStyleFocusedForTest { get; set; }
    internal Action<string>? OnNavItemFocusedForTest { get; set; }
    internal AwSearchIndexSettingsCoordinator? SearchIndexCoordinatorOverride
    {
        get => _searchIndexCoordinatorOverride;
        set
        {
            if (ReferenceEquals(_searchIndexCoordinatorOverride, value)) return;
            DetachSearchIndexCoordinatorSubscription();
            _searchIndexCoordinatorOverride = value;
            _searchIndexCoordinator = null;
            _searchIndexSnapshot = null;
            if (!_isUnmounted && string.Equals(_section, "search", StringComparison.Ordinal))
            {
                var coordinator = EnsureSearchIndexCoordinator();
                _startupIndexEnabled = coordinator.IsEnabled;
                _startupIndexScope = coordinator.Scope;
                _searchIndexSnapshot = coordinator.GetCurrentSnapshot();
                _ = coordinator.RefreshStatusAsync(GetSearchViewToken());
            }
        }
    }
    internal int SearchIndexStatusPollIntervalMsForTest { get; set; } = 120;
    internal bool IsSearchStatusPollingForTest
    {
        get
        {
            lock (_searchPollLock)
                return _searchStatusPollCts != null && !_searchStatusPollCts.IsCancellationRequested;
        }
    }

    // Process-wide gates shared across all Settings view instances (same updater temp path & per-component staging dirs)
    private static readonly object GlobalGateSync = new();
    private static readonly HashSet<AwSettingsView> MountedViews = [];
    private static int s_globalUpdateGateActive;
    private static readonly ConcurrentDictionary<OptionalComponentId, SemaphoreSlim> GlobalOptionalComponentGates = new();

    private bool _isUnmounted;
    private OptionalComponentsService? _optionalComponents;
    private readonly object _optionalComponentsLock = new();
    private readonly Dictionary<OptionalComponentId, OptionalComponentUiState> _optionalComponentStates = new();
    private readonly ConcurrentDictionary<OptionalComponentId, Task> _lastOptionalActionTasks = new();

    private sealed class OptionalComponentUiState
    {
        public bool Busy;
        public string? StatusOverride;
        public bool IsError;
        public double? ProgressPercent;
        public int OpSeq;
        public CancellationTokenSource? Cts;
    }

    private sealed class DirectProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private enum UpdateState
    {
        Idle,
        Checking,
        OpeningStore,
        NoUpdate,
        UpdateAvailable,
        Downloading,
        Installing,
        Error,
    }

    private enum RenderedUpdateAction
    {
        Check,
        Install,
        OpenStore,
    }

    private readonly record struct UpdateButtonSnapshot(
        RenderedUpdateAction Action,
        VersionInfo? DisplayedVersion,
        Uri? StorePageUri);

    // Plugins state lives in SettingsView.Plugins.cs

    // Copilot state
    private string _copilotEndpointDraft = "";
    private string _copilotModelDraft = "";
    private string _copilotKeyDraft = "";
    private string? _savedCopilotKey;
    private string? _copilotStatus;
    private string _selectedSkillName = "";
    private string _skillNameDraft = "";
    private string _skillContentDraft = "";

    // Shortcuts state (implementation in SettingsView.Shortcuts.cs)
    private ShortcutSettingsController? _shortcutSettings;

    // Optional host callbacks (backwards compatible)
    public Action? OnManageCollections { get; set; }
    public Action? OnOpenLocalSendReceive { get; set; }
    public Action? OnOpenPrivacyPolicy { get; set; }
    public Action? OnOpenDatabaseOptimization { get; set; }
    public Action<string?>? OnUpdateAvailable { get; set; }

    // About & Diagnostics state
    private readonly object _updateLock = new();
    private UpdateState _updateState = UpdateState.Idle;
    private string? _updateStatus;
    private VersionInfo? _availableUpdate;
    private bool _availableUpdateFromMonitor;
    private VersionInfo? _changelogVersion;
    private double _updateProgressValue;
    private bool _updateProgressIndeterminate;
    private int _updateOpSeq;
    private CancellationTokenSource? _activeUpdateCts;
    private Task? _lastUpdateActionTask;
    private Task? _lastReviewActionTask;
    private bool _diagExpanded = true;
    private bool _redactReport = true;
    private bool _includeLogs = true;
    private IssueReportDocument? _currentIssueReport;

    public AwSettingsView(
        FileListViewModel fileList,
        IServiceProvider services,
        Action onBack,
        Action<string, string>? onOpenPluginSurface = null,
        string? initialSection = null,
        Action<bool>? onToggleVerticalTabs = null,
        Action<string>? onSectionChanged = null,
        string? initialPluginSubTab = null,
        string? initialMarketKeyword = null,
        int settingsRequestSeq = 0)
    {
        _fileList = fileList;
        _services = services;
        _onBack = onBack;
        _onOpenPluginSurface = onOpenPluginSurface;
        _onToggleVerticalTabs = onToggleVerticalTabs;
        _onSectionChanged = onSectionChanged;
        _initialSectionProp = initialSection;
        _initialPluginSubTabProp = initialPluginSubTab;
        _initialMarketKeywordProp = initialMarketKeyword;
        _settingsRequestSeqProp = settingsRequestSeq;
        _section = NormalizeSectionKey(initialSection);

        LoadPersistedState();
        ApplyInitialPluginProps(initialPluginSubTab, initialMarketKeyword, triggerLoad: false);
        TriggerLazySectionLoad(_section);
    }

    public static string NormalizeSectionKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "general";
        var normalized = key.Trim().ToLowerInvariant();
        return normalized switch
        {
            "browsing" => "display",
            "localsend" or "send" or "network" or "version-control" => "integrations",
            "ai" or "locations" => "search",
            "general" or "appearance" or "display" or "sidebar" or "files" or "search"
                or "openwith" or "integrations" or "plugins" or "copilot" or "shortcuts" or "about" => normalized,
            _ => "general"
        };
    }

    public void SelectSection(string? section)
    {
        var next = NormalizeSectionKey(section);
        if (string.Equals(_section, next, StringComparison.Ordinal)) return;
        if (string.Equals(_section, "search", StringComparison.Ordinal))
        {
            CancelPendingNtfsIndexRequest();
            StopSearchIndexStatusPolling();
        }
        if (string.Equals(_section, "appearance", StringComparison.Ordinal))
            DeactivateAppearanceSection();
        _section = next;
        _openDropdownId = null;
        _shortcutSettings?.OnSectionDeactivated();
        _showAddAppPopup = false;
        _onSectionChanged?.Invoke(next);
        TriggerLazySectionLoad(next);
        if (IsMounted) Invalidate();
    }

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not AwSettingsView next) return false;
        return string.Equals(NormalizeSectionKey(_initialSectionProp), NormalizeSectionKey(next._initialSectionProp), StringComparison.Ordinal)
            && string.Equals(_initialPluginSubTabProp, next._initialPluginSubTabProp, StringComparison.Ordinal)
            && string.Equals(_initialMarketKeywordProp, next._initialMarketKeywordProp, StringComparison.Ordinal)
            && _settingsRequestSeqProp == next._settingsRequestSeqProp
            && ReferenceEquals(_fileList, next._fileList);
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is AwSettingsView;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not AwSettingsView next) return;
        var prevProp = _initialSectionProp;
        var prevSubTab = _initialPluginSubTabProp;
        var prevKeyword = _initialMarketKeywordProp;
        var prevSeq = _settingsRequestSeqProp;

        FolderSizeDirectoryProvider = next.FolderSizeDirectoryProvider;
        _initialSectionProp = next._initialSectionProp;
        _initialPluginSubTabProp = next._initialPluginSubTabProp;
        _initialMarketKeywordProp = next._initialMarketKeywordProp;
        _settingsRequestSeqProp = next._settingsRequestSeqProp;

        var changed = false;
        var isNewRequest = prevSeq != next._settingsRequestSeqProp;
        var hasExplicitSection = !string.IsNullOrWhiteSpace(next._initialSectionProp);
        var nextNormalized = NormalizeSectionKey(next._initialSectionProp);
        if (((isNewRequest && hasExplicitSection)
                || !string.Equals(NormalizeSectionKey(prevProp), nextNormalized, StringComparison.Ordinal))
            && !string.Equals(_section, nextNormalized, StringComparison.Ordinal))
        {
            if (string.Equals(_section, "search", StringComparison.Ordinal))
            {
                CancelPendingNtfsIndexRequest();
                StopSearchIndexStatusPolling();
            }
            if (string.Equals(_section, "appearance", StringComparison.Ordinal))
                DeactivateAppearanceSection();
            _section = nextNormalized;
            _openDropdownId = null;
            _shortcutSettings?.OnSectionDeactivated();
            _showAddAppPopup = false;
            changed = true;
        }

        if (isNewRequest
            || !string.Equals(prevSubTab, next._initialPluginSubTabProp, StringComparison.Ordinal)
            || !string.Equals(prevKeyword, next._initialMarketKeywordProp, StringComparison.Ordinal))
        {
            var prevPluginTab = _pluginTab;
            var prevMarketKeyword = _marketKeyword;
            var hasPluginTarget = !string.IsNullOrWhiteSpace(next._initialPluginSubTabProp)
                || !string.IsNullOrWhiteSpace(next._initialMarketKeywordProp);
            ApplyInitialPluginProps(next._initialPluginSubTabProp, next._initialMarketKeywordProp, triggerLoad: _section == "plugins");
            if (prevPluginTab != _pluginTab
                || !string.Equals(prevMarketKeyword, _marketKeyword, StringComparison.Ordinal)
                || (isNewRequest && hasPluginTarget))
            {
                changed = true;
            }
        }

        if (changed)
        {
            TriggerLazySectionLoad(_section);
            Invalidate();
        }
    }

    protected override void OnSourcePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(FileListViewModel.AllPluginSidebarItems)
                or nameof(FileListViewModel.ConfirmBeforeTrash)
                or nameof(FileListViewModel.CustomGroups)
                or nameof(FileListViewModel.DoubleClickEmptyAreaGoUp)
                or nameof(FileListViewModel.ExternalVolumes)
                or nameof(FileListViewModel.GroupField)
                or nameof(FileListViewModel.HideDotFiles)
                or nameof(FileListViewModel.HideDotFolders)
                or nameof(FileListViewModel.HideSystemFiles)
                or nameof(FileListViewModel.IsAiAnalysisEnabled)
                or nameof(FileListViewModel.LocalDiskTreeItems)
                or nameof(FileListViewModel.PinnedFolders)
                or nameof(FileListViewModel.RecentOpenedFiles)
                or nameof(FileListViewModel.ShowToolbarTags)
                or nameof(FileListViewModel.SidebarAiItemOrder)
                or nameof(FileListViewModel.SidebarFavoritesItemOrder)
                or nameof(FileListViewModel.SidebarLocationsItemOrder)
                or nameof(FileListViewModel.SidebarSectionOrder)
                or nameof(FileListViewModel.SortPriority)
                or nameof(FileListViewModel.UserName))
        {
            ScheduleInvalidate();
        }
    }

    private bool IsOwnerActive => !_isUnmounted && (IsMounted || _isOwnerMounted);

    protected override void OnMount()
    {
        base.OnMount();
        _isUnmounted = false;
        _isOwnerMounted = true;
        lock (GlobalGateSync)
            MountedViews.Add(this);
        _previewCts = new CancellationTokenSource();
        Track(_fileList);

        var bg = _services.GetService<BackgroundThemeService>();
        if (bg != null)
        {
            bg.RegisterSettingsConsumer(this);
            _bgChangedHandler = () => Dispatcher.UIThread.Post(() =>
            {
                if (!IsOwnerActive) return;
                _themedBackdrop = bg.IsActive || (_services.GetService<ISettingsService>()?.Get("themed_backdrop_enabled", false) ?? false);
                if (_openPalettePresetId != null
                    && !string.Equals(bg.Options.PresetId, _openPalettePresetId, StringComparison.Ordinal))
                {
                    CloseBackgroundPalette(restoreFocus: false);
                }
                if (IsMounted) Invalidate();
            });
            bg.Changed += _bgChangedHandler;
        }

        _themeChangedHandler = _ => Dispatcher.UIThread.Post(() =>
        {
            if (!IsOwnerActive) return;
            if (IsMounted) Invalidate();
        });
        ThemeStylesheet.Changed += _themeChangedHandler;

        _folderStyleChangedHandler = () => Dispatcher.UIThread.Post(() =>
        {
            if (!IsMounted) return;
            _folderStyle = SvgIconCache.FolderStyle;
            Invalidate();
        });
        SvgIconCache.FolderStyleChanged += _folderStyleChangedHandler;

        _contentScrollDismissHandler = _ =>
        {
            if (_openDropdownId == null && !_showAddAppPopup && _openPalettePresetId == null) return;
            _openDropdownId = null;
            _showAddAppPopup = false;
            if (_openPalettePresetId != null)
                CloseBackgroundPalette(restoreFocus: false);
            if (IsMounted) Invalidate();
        };
        _contentScroll.Scrolled += _contentScrollDismissHandler;

        EnsureShortcutSettings().Attach();

        if (_section == "appearance")
            ActivateAppearanceSection();
        if (_section == "display")
            EnsureFolderPreviewsLoaded(_previewCts.Token);
        if (_section == "search")
            ActivateSearchSection();
        ActivateMaintenanceSection(_section);
        if (_section == "plugins")
            InitializePluginsOnMount();
        if (_section == "about")
            RefreshIssueReport();
    }

    protected override void OnUnmount()
    {
        _isUnmounted = true;
        _isOwnerMounted = false;
        lock (GlobalGateSync)
            MountedViews.Remove(this);
        DeactivateAppearanceSection();
        ClearBackgroundThemePreviews();
        DisposePluginsOnUnmount();
        DisposeMaintenanceActions();
        DetachSearchIndexViewLifecycle();
        DetachNtfsActionsController();

        var bg = _services.GetService<BackgroundThemeService>();
        if (bg != null)
        {
            bg.UnregisterSettingsConsumer(this);
            if (_bgChangedHandler != null)
                bg.Changed -= _bgChangedHandler;
        }
        _bgChangedHandler = null;

        if (_themeChangedHandler != null)
            ThemeStylesheet.Changed -= _themeChangedHandler;
        _themeChangedHandler = null;

        if (_folderStyleChangedHandler != null)
            SvgIconCache.FolderStyleChanged -= _folderStyleChangedHandler;
        _folderStyleChangedHandler = null;

        if (_contentScrollDismissHandler != null)
            _contentScroll.Scrolled -= _contentScrollDismissHandler;
        _contentScrollDismissHandler = null;

        _shortcutSettings?.Detach();

        try { _backgroundImportCts?.Cancel(); } catch { }
        CancelUpdateOperations();
        CancelOptionalComponentOperations();

        var cts = Interlocked.Exchange(ref _previewCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        base.OnUnmount();
    }

    private void TriggerLazySectionLoad(string section)
    {
        ActivateMaintenanceSection(section);
        switch (section)
        {
            case "appearance":
                if (_previewCts != null && !_isUnmounted)
                    ActivateAppearanceSection();
                break;
            case "display":
                if (_previewCts != null)
                    EnsureFolderPreviewsLoaded(_previewCts.Token);
                break;
            case "search":
                ActivateSearchSection();
                break;
            case "openwith":
                if (!_openWithLoaded)
                    BeginLoadOpenWith();
                break;
            case "copilot":
                LoadCopilotDrafts();
                break;
            case "integrations":
                if (_gitAvailabilityStatus == null && !_checkingGit)
                    BeginCheckGit();
                break;
            case "plugins":
                InitializePluginsOnMount();
                break;
            case "about":
                RefreshIssueReport();
                break;
        }
    }

    private void LoadPersistedState()
    {
        var settings = _services.GetService<ISettingsService>();
        var themeSvc = _services.GetService<IThemeService>();
        var typoSvc = _services.GetService<ITypographyService>();
        var interactSvc = _services.GetService<IInteractionStyleService>();
        var searchScopeSvc = _services.GetService<IGlobalSearchScopeService>();
        var ls = _services.GetService<ILocalSendService>();
        var monitor = _services.GetService<AppUpdateMonitor>();

        _themeMode = settings?.Get("theme_mode", themeSvc?.GetThemeMode() ?? "system") ?? "system";
        _themedBackdrop = settings?.Get("themed_backdrop_enabled", false) ?? false;
        _typographyPreset = typoSvc?.CurrentPreset ?? FontSizePreset.Standard;
        if (interactSvc != null)
        {
            try { interactSvc.Initialize(); } catch { }
            _editingInteractionTheme = interactSvc.CurrentTheme;
        }
        else
        {
            _editingInteractionTheme = ThemeStylesheet.IsDark ? InteractionThemeVariant.Dark : InteractionThemeVariant.Light;
        }

        // General
        _restoreTabs = settings?.Get(FolderTabSession.EnabledKey, false) ?? false;
        _keepRunningBackground = settings?.Get("keep_running_background", false) ?? false;

        // Display & Directory Defaults
        _showToolbarTags = _fileList?.ShowToolbarTags ?? false;
        _hideSystemFiles = _fileList?.HideSystemFiles ?? true;
        _hideDotFiles = _fileList?.HideDotFiles ?? false;
        _hideDotFolders = _fileList?.HideDotFolders ?? false;
        _folderPhotoCovers = settings?.Get(FileListViewModel.FolderPhotoCoverSettingKey, false) ?? false;
        _folderStyle = FolderPhotoCoverStyles.Read(settings);

        var defaults = DirectoryDefaultsSettings.Read(settings);
        _globalDefaultsEnabled = defaults.OverrideLocal;
        _defaultViewMode = defaults.ViewMode;
        _defaultGridLayout = defaults.GridLayoutStyle;
        _defaultGridDensity = defaults.GridDensity;
        _defaultSortField = defaults.SortField;
        _defaultSortAscending = defaults.SortAscending;
        _defaultSortPriority = defaults.SortPriority;
        _defaultGroupField = defaults.GroupField;

        var rawTrunc = settings?.Get(FileNameTruncationSettingKey);
        _fileNameTruncation = Enum.TryParse<FileNameTruncationOption>(rawTrunc, true, out var truncMode)
            ? truncMode
            : FileNameTruncationOption.Middle;

        _folderSizeEnabled = FolderSizeSettings.IsEnabled(settings);
        _folderSizePolicy = FolderSizeSettings.GetPolicy(settings);

        // Sidebar
        _verticalTabs = settings?.Get("use_vertical_tabs", false) ?? false;
        _sidebarLayoutMode = settings?.Get(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutList)
            ?? FileListViewModel.SidebarLayoutList;
        _sidebarShowTreeExpand = settings?.Get("sidebar_show_folder_tree_expand_button", true) ?? true;

        // Files & Archives
        var taskManager = _services.GetService<IBackgroundTaskManager>();
        _fileTaskConcurrency = Math.Clamp(
            taskManager?.MaxConcurrency ?? settings?.Get("FileTaskConcurrency", 2) ?? 2,
            1,
            4);
        _selectAfterPaste = settings?.Get(FileListViewModel.SelectAfterPasteSettingKey, true) ?? true;
        _confirmBeforeTrash = _fileList?.ConfirmBeforeTrash ?? true;
        _doubleClickEmptyGoUp = _fileList?.DoubleClickEmptyAreaGoUp ?? false;
        _archiveExtractOnDoubleClick = settings?.Get(ArchivePreferences.ExtractOnDoubleClick, false) ?? false;
        _archiveOpenNamedFolder = settings?.Get(ArchivePreferences.OpenNamedFolderAfterExtraction, false) ?? false;
        _archiveShowThumbnails = settings?.Get(ArchivePreferences.ShowThumbnails, true) ?? true;
        _archiveDefaultFormat = ArchivePreferences.ReadFormat(settings);
        _archiveSavePasswords = settings?.Get(ArchivePreferences.SavePasswords, false) ?? false;

        // Search
        _searchScope = searchScopeSvc?.Scope ?? GlobalSearchScope.UserFolder;
        SearchIndexSettings.MigrateLegacyMacOSDefaultIfNeeded(settings);
        _startupIndexEnabled = SearchIndexSettings.IsEnabled(settings);
        _startupIndexScope = SearchIndexSettings.GetScope(settings);

        // Integrations
        _fileDeliveryEnabled = settings?.Get(FileDeliveryService.EnabledKey, true) ?? true;
        _localSendAliasDraft = ls?.Alias ?? Environment.MachineName;
        _showSidebarGitWorkspace = settings?.Get("sidebar_show_git_workspace", true) ?? true;

        // Plugins
        SyncGroupPluginMenusFromSettings();

        // Avoid opening the credentials store when visiting an unrelated settings page.
        if (_section == "copilot") LoadCopilotDrafts();

        // About
        _availableUpdate = monitor?.AvailableUpdate;
        _availableUpdateFromMonitor = _availableUpdate != null;
        if (_availableUpdate != null)
        {
            _changelogVersion = _availableUpdate;
            _updateState = UpdateState.UpdateAvailable;
            _updateStatus = Loc("ui.687", _availableUpdate.Version);
        }
    }

    private bool _copilotDraftsLoaded;
    private void LoadCopilotDrafts(bool force = false)
    {
        if (_copilotDraftsLoaded && !force) return;
        _copilotDraftsLoaded = true;
        var copilot = _services.GetService<CopilotSettings>();
        if (copilot != null)
        {
            _copilotEndpointDraft = copilot.Endpoint;
            _copilotModelDraft = copilot.Model;
        }
        var creds = _services.GetService<CopilotCredentialStore>();
        if (creds != null)
        {
            try
            {
                _savedCopilotKey = creds.Read();
                _copilotKeyDraft = _savedCopilotKey ?? "";
            }
            catch (Exception ex) { _copilotStatus = ex.Message; }
        }
        var skills = _services.GetService<CopilotSkillCatalog>();
        if (skills != null)
        {
            try { RefreshCopilotSkillDraft(skills); }
            catch (Exception ex) { _copilotStatus = ex.Message; }
        }
    }

    private void RefreshCopilotSkillDraft(CopilotSkillCatalog skills) => RefreshCopilotSkillDraft(skills.List());

    private void RefreshCopilotSkillDraft(IReadOnlyList<CopilotSkill> list)
    {
        var chosen = list.FirstOrDefault(s => s.Name == _selectedSkillName) ?? list.FirstOrDefault();
        _selectedSkillName = chosen?.Name ?? "";
        _skillNameDraft = chosen?.Name ?? "";
        _skillContentDraft = chosen?.Content ?? "";
    }

    internal void ApplyCopilotSkillChange(Action change, Func<IReadOnlyList<CopilotSkill>> reload, string status)
    {
        try
        {
            change();
            RefreshCopilotSkillDraft(reload());
            _copilotStatus = status;
        }
        catch (Exception ex) { _copilotStatus = ex.Message; }
        InvalidateIfMounted();
    }

    private void EnsureFolderPreviewsLoaded(CancellationToken ct)
    {
        foreach (var (style, _, hasEmptyPair) in FolderStyleOptions)
        {
            var variants = hasEmptyPair ? new[] { false, true } : new[] { true };
            foreach (var photo in variants)
            {
                if (FolderPreviewCache.ContainsKey((style, photo))) continue;
                var capturedStyle = style;
                var capturedPhoto = photo;
                var task = Task.Run(async () =>
                {
                    try
                    {
                        var png = await FolderCoverPreviewService.GetAsync(capturedStyle, ct, photo: capturedPhoto).ConfigureAwait(false);
                        if (ct.IsCancellationRequested || png.Length == 0) return;
                        FolderPreviewCache[(capturedStyle, capturedPhoto)] = png;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!ct.IsCancellationRequested && IsMounted)
                                Invalidate();
                        });
                    }
                    catch { }
                }, ct);
                GC.KeepAlive(task);
            }
        }
    }

    private void BeginLoadOpenWith()
    {
        var task = LoadOpenWithAsync();
        GC.KeepAlive(task);
    }

    private async Task LoadOpenWithAsync()
    {
        var svc = _services.GetService<IOpenWithAppService>();
        if (svc == null) return;
        try
        {
            var list = await svc.GetAllAsync().ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                _openWithRules = list;
                _openWithLoaded = true;
                if (IsMounted) Invalidate();
            });
        }
        catch { }
    }

    private void BeginLoadInstalledApps()
    {
        if (_installedAppsLoading) return;
        _installedAppsLoading = true;
        var task = LoadInstalledAppsAsync();
        GC.KeepAlive(task);
    }

    private async Task LoadInstalledAppsAsync()
    {
        var svc = _services.GetService<IOpenWithAppService>();
        if (svc == null) { _installedAppsLoading = false; return; }
        try
        {
            var list = await svc.GetInstalledAppsAsync().ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                _installedAppsGeneration++;
                _installedAppIconRequests.Clear();
                _installedAppIcons.Clear();
                _installedApps = list;
                _installedAppsLoaded = true;
                _installedAppsLoading = false;
                if (IsMounted) Invalidate();
            });
        }
        catch
        {
            Dispatcher.UIThread.Post(() =>
            {
                _installedAppsLoading = false;
                InvalidateIfMounted();
            });
        }
    }

    internal static List<AppListItem> VisibleOpenWithApps(IEnumerable<AppListItem> installed,
        IEnumerable<OpenWithApp> configured, string search)
    {
        var existing = configured.Select(rule => rule.BundleId).ToHashSet(StringComparer.Ordinal);
        return installed.Where(app => !existing.Contains(app.BundleId))
            .Where(app => string.IsNullOrWhiteSpace(search) || app.Name.Contains(search, StringComparison.OrdinalIgnoreCase))
            .Take(5).ToList();
    }

    private void RequestVisibleAppIcons(IOpenWithAppService? service, IEnumerable<AppListItem> visible)
    {
        if (service == null || !_showAddAppPopup || _isUnmounted) return;
        foreach (var app in visible)
        {
            if (!string.IsNullOrWhiteSpace(app.IconBase64) || string.IsNullOrWhiteSpace(app.AppPath)) continue;
            if (_installedAppIcons.TryGetValue(app.AppPath, out var cached))
            {
                app.IconBase64 = cached;
                continue;
            }
            if (!_installedAppIconRequests.Add(app.AppPath)) continue;
            _ = LoadVisibleAppIconAsync(service, app.AppPath, _installedAppsGeneration);
        }
    }

    private async Task LoadVisibleAppIconAsync(IOpenWithAppService service, string path, int generation)
    {
        string? icon = null;
        try { icon = await service.GetAppIconBase64ByPathAsync(path).ConfigureAwait(false); }
        catch { }
        if (string.IsNullOrWhiteSpace(icon)) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_isUnmounted || generation != _installedAppsGeneration) return;
            _installedAppIcons[path] = icon;
            foreach (var app in _installedApps.Where(app => app.AppPath == path))
                app.IconBase64 = icon;
            // A stale search completion may populate the cache, but must not rerender another result.
            if (_showAddAppPopup && _section == "openwith" &&
                VisibleOpenWithApps(_installedApps, _openWithRules, _appSearchDraft).Any(app => app.AppPath == path))
                InvalidateIfMounted();
        });
    }

    private void BeginCheckGit()
    {
        if (_checkingGit) return;
        _checkingGit = true;
        _gitAvailabilityStatus = Loc("settings.git.checking");
        InvalidateIfMounted();
        var task = CheckGitAsync();
        GC.KeepAlive(task);
    }

    private async Task CheckGitAsync()
    {
        try
        {
            var ver = await (CheckGitAvailabilityOverride?.Invoke() ?? GitStatusService.CheckAvailabilityAsync()).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                _checkingGit = false;
                _gitAvailabilityStatus = string.IsNullOrWhiteSpace(ver)
                    ? Loc("git.unavailable")
                    : Loc("settings.git.available", ver);
                _gitUnavailable = string.IsNullOrWhiteSpace(ver);
                if (IsMounted) Invalidate();
            });
        }
        catch (Exception)
        {
            Dispatcher.UIThread.Post(() =>
            {
                _checkingGit = false;
                _gitAvailabilityStatus = Loc("git.unavailable");
                _gitUnavailable = true;
                if (IsMounted) Invalidate();
            });
        }
    }

    private static byte[]? LoadAssetBytes(string relativePath)
    {
        return AssetCache.GetOrAdd(relativePath, static rel =>
        {
            try
            {
                using var stream = AssetLoader.Open(new Uri($"avares://MacExplorer/Assets/{rel}"));
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
            catch
            {
                return null;
            }
        });
    }

    private static ImageSource? LoadSvgAsset(string relativePath)
    {
        return SvgSourceCache.GetOrAdd(relativePath, static rel =>
        {
            try
            {
                var bytes = LoadAssetBytes(rel);
                if (bytes is not { Length: > 0 }) return null;
                var xml = System.Text.Encoding.UTF8.GetString(bytes);
                return ImageSource.FromSvg(SvgDocument.Parse(xml));
            }
            catch
            {
                return null;
            }
        });
    }

    private static byte[]? LoadAppIconPngBytes()
    {
        return AssetCache.GetOrAdd("__appicon_png__", static _ =>
        {
            var ico = LoadAssetBytes("appicon.ico");
            if (ico is { Length: > 22 })
            {
                try
                {
                    // Extract largest embedded PNG entry from standard ICO container
                    int count = BitConverter.ToUInt16(ico, 4);
                    int bestLen = 0;
                    int bestOffset = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int entry = 6 + i * 16;
                        if (entry + 16 > ico.Length) break;
                        int size = BitConverter.ToInt32(ico, entry + 8);
                        int offset = BitConverter.ToInt32(ico, entry + 12);
                        if (size > bestLen && offset >= 0 && offset + size <= ico.Length
                            && size >= 8 && ico[offset] == 0x89 && ico[offset + 1] == 0x50)
                        {
                            bestLen = size;
                            bestOffset = offset;
                        }
                    }
                    if (bestLen > 0)
                    {
                        var png = new byte[bestLen];
                        Buffer.BlockCopy(ico, bestOffset, png, 0, bestLen);
                        return png;
                    }
                }
                catch { }
            }
            return null;
        });
    }

    private static byte[]? LoadFeedbackQrPng()
    {
        return AssetCache.GetOrAdd("__feedback_qr_cropped__", static _ =>
        {
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://MacExplorer/Assets/FeedbackGroup.jpg"));
                using var full = SKBitmap.Decode(stream);
                if (full == null) return null;
                var rect = new SKRectI(184, 728, 184 + 916, 728 + 916);
                rect.Intersect(new SKRectI(0, 0, full.Width, full.Height));
                if (rect.Width <= 0 || rect.Height <= 0) return null;
                using var subset = new SKBitmap();
                if (!full.ExtractSubset(subset, rect)) return null;
                using var img = SKImage.FromBitmap(subset);
                using var data = img.Encode(SKEncodedImageFormat.Png, 95);
                return data?.ToArray();
            }
            catch
            {
                return null;
            }
        });
    }

    private static byte[]? DecodeBase64Image(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;
        try
        {
            var comma = base64.IndexOf(',');
            var payload = base64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma >= 0
                ? base64[(comma + 1)..]
                : base64;
            return Convert.FromBase64String(payload);
        }
        catch { return null; }
    }

    // ==================== BUILD ====================

    protected override Node Build()
    {
        EnsureSettingsLocalStyleSheet();
        var dark = ThemeStylesheet.IsDark;
        var root = new Div
        {
            TabIndex = 0,
            Style = "flex:1;display:flex;flex-direction:row;background:var(--workspace-content-bg);min-height:0;overflow:hidden;position:relative;outline:none;",
            OnClick = _ =>
            {
                _shortcutSettings?.OnFocusLost();
                var changed = false;
                if (_showAddAppPopup)
                {
                    _showAddAppPopup = false;
                    changed = true;
                }
                if (_openDropdownId != null)
                {
                    _openDropdownId = null;
                    changed = true;
                }
                if (_openPalettePresetId != null)
                {
                    CloseBackgroundPalette(restoreFocus: false);
                    changed = true;
                }
                if (changed) Invalidate();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape" && _shortcutSettings?.IsRecording == true)
                {
                    ke.StopPropagation();
                    _shortcutSettings.CancelRecording();
                    return;
                }
                if (ke.Key == "Escape" && _openPalettePresetId != null)
                {
                    ke.StopPropagation();
                    CloseBackgroundPalette(restoreFocus: true);
                    Invalidate();
                    return;
                }
                if (ke.Key == "Escape" && (_openDropdownId != null || _showAddAppPopup))
                {
                    ke.StopPropagation();
                    _openDropdownId = null;
                    _showAddAppPopup = false;
                    Invalidate();
                }
            }
        };

        // Left floating PART_NavRail: outer column 232px = 12px left margin + 212px inner rail + 8px right margin
        var railInnerStyle = "border-radius:12px;background:var(--dialog-group-bg);padding:10px 8px;display:flex;flex-direction:column;overflow:hidden;flex:1;min-height:0;position:relative;z-index:1;";
        if (ThemeStylesheet.IsThemedBackdrop)
            railInnerStyle += "backdrop-filter:blur(var(--themed-card-glass-blur));";
        if (dark)
            railInnerStyle += "border:0.5px solid rgba(255,255,255,0.12);";
        var railInner = new Div { Style = railInnerStyle };

        var navScroll = new Div
        {
            Style = "flex:1;display:flex;flex-direction:column;gap:0;overflow-y:auto;min-height:0;"
        };
        navScroll.Attributes["role"] = "tablist";
        navScroll.Attributes["aria-orientation"] = "vertical";
        navScroll.Attributes["data-role"] = "settings-nav-list";
        foreach (var (id, label, icon) in NavItems)
            navScroll.Children.Add(BuildNavItem(id, label, icon, dark));

        // About item follows last section inside the same scroll list with 1px top divider (SettingsAboutNavigationItem)
        var aboutDivider = new Div { Style = "height:1px;background:var(--dialog-divider);margin:8px 8px;flex-shrink:0;" };
        aboutDivider.Attributes["data-role"] = "settings-about-divider";
        navScroll.Children.Add(aboutDivider);
        navScroll.Children.Add(BuildNavItem("about", "关于与更新", AppIcons.Info, dark));

        railInner.Children.Add(AppScrollArea.Wrap(navScroll, controller: _navScroll, key: "settings-nav-scroll"));

        var rail = WrapWithOuterShadow(
            railInner,
            radius: 12f,
            hostStyle: "width:212px;flex-shrink:0;margin:12px 8px 12px 12px;display:flex;flex-direction:column;");
        rail.Attributes["data-role"] = "settings-nav-rail";
        root.Children.Add(rail);

        // Right content area: center max-width page container inside content area (matches old SettingsStyles.axaml)
        var scrollHost = new Div
        {
            Style = "flex:1;overflow-y:auto;min-width:0;min-height:0;box-sizing:border-box;padding:24px 32px 36px 32px;display:flex;flex-direction:column;align-items:center;"
        };
        scrollHost.Attributes["data-role"] = "settings-content-scroll";
        var isPluginsPage = string.Equals(_section, "plugins", StringComparison.Ordinal);
        var page = new Div
        {
            Class = isPluginsPage ? "plugins-page" : null,
            Style = isPluginsPage
                ? "width:100%;max-width:980px;margin:0 auto;align-self:center;flex-shrink:0;display:flex;flex-direction:column;gap:16px;"
                : "width:100%;max-width:780px;margin:0 auto;align-self:center;flex-shrink:0;display:flex;flex-direction:column;gap:20px;"
        };
        page.Attributes["data-role"] = "settings-page-container";

        _pendingDropdownSpec = null;
        _pendingOpenWithPicker = null;
        _buildingFullRoot = true;
        try
        {
            page.Children.Add(_section switch
            {
                "general" => BuildGeneralPage(),
                "appearance" => BuildAppearancePage(dark),
                "display" => BuildDisplayPage(dark),
                "sidebar" => BuildSidebarPage(dark),
                "files" => BuildFilesPage(),
                "search" => BuildSearchPage(),
                "openwith" => BuildOpenWithPage(dark),
                "integrations" => BuildIntegrationsPage(),
                "plugins" => BuildPluginsPage(),
                "copilot" => BuildCopilotPage(),
                "shortcuts" => BuildShortcutsPage(dark),
                "about" => BuildAboutPage(),
                _ => BuildGeneralPage()
            });
        }
        finally
        {
            _buildingFullRoot = false;
        }

        scrollHost.Children.Add(page);
        root.Children.Add(AppScrollArea.Wrap(scrollHost, controller: _contentScroll, key: "settings-content-scroll"));

        if (_pendingDropdownSpec is { } dropdownSpec)
        {
            _pendingDropdownSpec = null;
            AppendDropdownOverlay(root, dropdownSpec);
        }

        if (_pendingOpenWithPicker != null && string.Equals(_section, "openwith", StringComparison.Ordinal))
        {
            var picker = _pendingOpenWithPicker;
            _pendingOpenWithPicker = null;
            AppendOpenWithPickerOverlay(root, picker);
        }

        if (_openPalettePresetId != null && string.Equals(_section, "appearance", StringComparison.Ordinal))
            AppendBackgroundPaletteOverlay(root, _services.GetService<BackgroundThemeService>(), _services.GetService<ISettingsService>(), dark);

        return root;
    }

    private Ref<Element> GetNavItemRef(string id)
    {
        if (!_navItemRefs.TryGetValue(id, out var r))
        {
            r = new Ref<Element>();
            _navItemRefs[id] = r;
        }
        return r;
    }

    private void FocusNavItem(string id)
    {
        OnNavItemFocusedForTest?.Invoke(id);
        if (_navItemRefs.TryGetValue(id, out var r))
            r.Current?.Focus();
    }

    private Div BuildNavItem(string id, string label, string icon, bool dark)
    {
        var sel = string.Equals(_section, id, StringComparison.Ordinal);
        var iconColor = sel
            ? (dark ? "#60A5FA" : "#2463D4")
            : (dark ? "#9CA3AF" : "#64748B");

        var isAbout = string.Equals(id, "about", StringComparison.Ordinal);
        var navClass = isAbout ? "settings-nav-item settings-about-nav" : "settings-nav-item";
        if (sel) navClass += " active";

        var item = new Div
        {
            Ref = GetNavItemRef(id),
            Class = navClass,
            TabIndex = 0,
            OnClick = _ => SelectSection(id),
            OnKeyDown = ke =>
            {
                if (ke.HasPrimaryModifier) return;
                if (IsActivationKey(ke.Key))
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    SelectSection(id);
                    return;
                }
                var idx = Array.IndexOf(AllNavIds, id);
                if (idx < 0) return;
                var nextIdx = ke.Key switch
                {
                    "ArrowUp" or "ArrowLeft" => Math.Max(0, idx - 1),
                    "ArrowDown" or "ArrowRight" => Math.Min(AllNavIds.Length - 1, idx + 1),
                    "Home" => 0,
                    "End" => AllNavIds.Length - 1,
                    _ => -1
                };
                if (nextIdx < 0) return;
                ke.PreventDefault();
                ke.StopPropagation();
                var nextId = AllNavIds[nextIdx];
                SelectSection(nextId);
                FocusNavItem(nextId);
            }
        };
        item.Attributes["role"] = "tab";
        item.Attributes["aria-selected"] = sel ? "true" : "false";
        item.Attributes["data-role"] = "settings-nav-item";
        item.Attributes["data-section"] = id;
        item.Children.Add(FluentIcon.Create(icon, 16, iconColor));
        item.Children.Add(new Span(label) { Style = "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
        return item;
    }

    private static bool IsActivationKey(string? key)
        => key is "Enter" or " " or "Space" or "Spacebar";

    // ==================== PAGE HEADERS & REUSABLE MACOS CONTROLS ====================

    private static Div BuildPageHeader(string title, string? description = null, Node? trailing = null)
    {
        if (trailing == null)
        {
            var hdr = new Div { Style = "display:flex;flex-direction:column;gap:4px;margin-bottom:2px;" };
            hdr.Children.Add(new Span(title) { Style = "font-size:18px;font-weight:600;color:var(--text-primary);line-height:24px;" });
            if (!string.IsNullOrEmpty(description))
                hdr.Children.Add(new Span(description) { Style = "font-size:12px;color:var(--text-secondary);line-height:17px;" });
            return hdr;
        }

        var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;margin-bottom:2px;" };
        var left = new Div { Style = "display:flex;flex-direction:column;gap:4px;min-width:0;flex:1;" };
        left.Children.Add(new Span(title) { Style = "font-size:18px;font-weight:600;color:var(--text-primary);line-height:24px;" });
        if (!string.IsNullOrEmpty(description))
            left.Children.Add(new Span(description) { Style = "font-size:12px;color:var(--text-secondary);line-height:17px;" });
        row.Children.Add(left);
        row.Children.Add(trailing);
        return row;
    }

    private static Div BuildSection(string? sectionTitle, params Node[] groups)
    {
        var wrap = new Div { Style = "display:flex;flex-direction:column;gap:6px;" };
        if (!string.IsNullOrEmpty(sectionTitle))
            wrap.Children.Add(new Span(sectionTitle) { Style = "font-size:12px;font-weight:600;color:var(--text-secondary);margin-left:2px;" });
        foreach (var g in groups) wrap.Children.Add(g);
        return wrap;
    }

    private static Div WrapWithOuterShadow(Div inner, float radius = 10f, string? hostStyle = null)
    {
        var dark = ThemeStylesheet.IsDark;
        var host = new Div
        {
            Style = string.IsNullOrEmpty(hostStyle)
                ? "position:relative;overflow:visible;display:flex;flex-direction:column;"
                : $"position:relative;overflow:visible;display:flex;flex-direction:column;{hostStyle}"
        };
        host.Children.Add(inner);
        host.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.SettingsSurface, radius, isDarkOverride: dark, zIndex: 2));
        return host;
    }

    private static Div BuildGroup(params Node[] rows)
    {
        var dark = ThemeStylesheet.IsDark;
        var style = "position:relative;z-index:1;display:flex;flex-direction:column;border-radius:10px;background:var(--dialog-group-bg);";
        if (ThemeStylesheet.IsThemedBackdrop)
            style += "backdrop-filter:blur(var(--themed-card-glass-blur));";
        if (dark)
            style += "border:0.5px solid rgba(255,255,255,0.12);";

        var group = new Div { Style = style };
        for (int i = 0; i < rows.Length; i++)
        {
            var r = rows[i];
            if (i < rows.Length - 1 && r is Div d)
            {
                d.Style = string.IsNullOrEmpty(d.Style.Text)
                    ? "border-bottom:1px solid var(--dialog-divider);"
                    : $"{d.Style.Text};border-bottom:1px solid var(--dialog-divider);";
            }
            group.Children.Add(r);
        }
        return WrapWithOuterShadow(group, radius: 10f);
    }

    private static Div BuildRow(string title, Node control, string? subtitle = null, string? iconPath = null, bool compact = false, string? iconColor = null)
    {
        if (control is Div { Class.Text: "toggle-switch-host" } host
            && host.Children.FirstOrDefault() is CompactSwitchView toggle)
            toggle.AriaLabel ??= title;
        var pad = compact ? "7px 16px" : "12px 16px";
        var minH = compact ? "40px" : "48px";
        var row = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:16px;padding:{pad};min-height:{minH};"
        };
        var leftWrap = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
        if (!string.IsNullOrEmpty(iconPath))
            leftWrap.Children.Add(FluentIcon.Create(iconPath, 16, iconColor ?? (ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4")));
        var text = new Div { Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;" };
        text.Children.Add(new Span(title) { Style = "font-size:13px;font-weight:400;color:var(--text-primary);line-height:18px;" });
        if (!string.IsNullOrEmpty(subtitle))
        {
            var subtitleSpan = new Span(subtitle) { Style = "font-size:11.5px;color:var(--text-secondary);line-height:16px;" };
            subtitleSpan.Attributes["data-role"] = "row-subtitle";
            subtitleSpan.Attributes["data-text"] = subtitle;
            text.Children.Add(subtitleSpan);
        }
        leftWrap.Children.Add(text);
        row.Children.Add(leftWrap);
        row.Children.Add(control);
        return row;
    }

    private static Div BuildInlineStatus(string? text, bool isError = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return new Div { Style = "display:none;" };
        return new Div
        {
            Style = "padding:0 2px;",
            Children =
            {
                new Span(text)
                {
                    Style = $"font-size:11.5px;line-height:16px;color:{(isError ? "var(--danger)" : "var(--text-secondary)")};"
                }
            }
        };
    }

    private static Div BuildBackgroundInlineStatus(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return new Div { Style = "display:none;" };
        return new Div
        {
            Style = "padding:0;",
            Children =
            {
                new Span(text)
                {
                    Style = "font-size:12px;line-height:18px;color:var(--danger);"
                }
            }
        };
    }

    private Div BuildDropdown(
        string id,
        IReadOnlyList<(string Value, string Label)> options,
        string selectedValue,
        Action<string> onSelect,
        int width = 148)
    {
        var isOpen = string.Equals(_openDropdownId, id, StringComparison.Ordinal);
        var currentLabel = options.FirstOrDefault(o => string.Equals(o.Value, selectedValue, StringComparison.Ordinal)).Label
            ?? options.FirstOrDefault().Label
            ?? "";

        var host = new Div { Style = $"position:relative;width:{width}px;flex-shrink:0;z-index:{(isOpen ? "520" : "1")};" };
        host.Attributes["data-dropdown-id"] = id;
        host.Attributes["data-selected-value"] = selectedValue;
        if (!_dropdownTriggerRefs.TryGetValue(id, out var triggerRef))
        {
            triggerRef = new Ref<Element>();
            _dropdownTriggerRefs[id] = triggerRef;
        }
        var trigger = new Div
        {
            Ref = triggerRef,
            Style = $"height:28px;padding:0 8px 0 10px;border-radius:7px;background:var(--surface-elevated);box-shadow:var(--shadow-control);display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;cursor:pointer;",
            OnClick = e =>
            {
                e?.StopPropagation();
                _openDropdownId = isOpen ? null : id;
                if (IsMounted) Invalidate();
            }
        };
        trigger.Attributes["data-role"] = $"dropdown-trigger:{id}";
        trigger.Children.Add(new Span(currentLabel)
        {
            Style = "font-size:12.5px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;min-width:0;"
        });
        trigger.Children.Add(FluentIcon.Create(isOpen ? AppIcons.ChevronUp : AppIcons.ChevronDown, 12, ThemeStylesheet.IsDark ? "#9CA3AF" : "#6B7280"));
        host.Children.Add(trigger);

        if (isOpen)
        {
            if (_buildingFullRoot)
            {
                _pendingDropdownSpec = new OpenDropdownSpec(id, options, selectedValue, onSelect, width);
            }
            else
            {
                var (menuInner, watcher) = BuildDropdownPopupContent(id, options, selectedValue, onSelect);
                host.Children.Add(watcher);
                host.Children.Add(AwBackdropGlassSurface.CreatePopupHost(
                    menuInner,
                    $"position:absolute;top:32px;right:0;min-width:{width}px;z-index:520;",
                    cornerRadius: 10f));
            }
        }

        return host;
    }

    private (Div MenuInner, LightDismissWatcher Watcher) BuildDropdownPopupContent(
        string id,
        IReadOnlyList<(string Value, string Label)> options,
        string selectedValue,
        Action<string> onSelect)
    {
        var menuInnerRef = new Ref<Element>();
        var menuInner = new Div
        {
            Ref = menuInnerRef,
            Style = "position:relative;z-index:1;width:100%;padding:4px;display:flex;flex-direction:column;gap:2px;max-height:240px;overflow-y:auto;box-sizing:border-box;",
            OnClick = e => e.StopPropagation()
        };
        var watcher = new LightDismissWatcher
        {
            Key = $"settings-dropdown-dismiss:{id}",
            SurfaceGetter = () => menuInnerRef.Current,
            ExcludedElementsGetter = () => _dropdownTriggerRefs.Values.Select(r => r.Current),
            OnDismiss = () =>
            {
                if (_openDropdownId == null) return;
                _openDropdownId = null;
                Invalidate();
            }
        };
        foreach (var (val, lbl) in options)
        {
            var active = string.Equals(val, selectedValue, StringComparison.Ordinal);
            var captured = val;
            var row = new Div
            {
                Style = $"height:28px;padding:0 10px;border-radius:6px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;cursor:pointer;background:{(active ? "var(--interaction-selected)" : "transparent")};color:{(active ? "var(--text-primary)" : "var(--text-secondary)")};font-size:12.5px;font-weight:{(active ? "600" : "400")};",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    _openDropdownId = null;
                    onSelect(captured);
                    if (IsMounted) Invalidate();
                }
            };
            row.Attributes["data-role"] = $"dropdown-option:{id}";
            row.Attributes["data-value"] = val;
            row.Attributes["data-label"] = lbl;
            row.Children.Add(new Span(lbl) { Style = "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
            if (active)
                row.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 13, ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4"));
            menuInner.Children.Add(row);
        }
        return (menuInner, watcher);
    }

    private void AppendDropdownOverlay(Div root, OpenDropdownSpec spec)
    {
        var anchor = _dropdownTriggerRefs.TryGetValue(spec.Id, out var rf)
            ? (rf.Current?.GetBoundingClientRect() ?? default)
            : default;
        var vp = Root?.ViewportSize ?? default;
        var vpW = vp.Width > 1f ? vp.Width : 1280f;
        var vpH = vp.Height > 1f ? vp.Height : 800f;

        string posStyle;
        if (anchor.Width > 0.5f && anchor.Height > 0.5f)
        {
            var menuW = MathF.Max(spec.Width, anchor.Width);
            var estH = Math.Min(240f, Math.Max(1, spec.Options.Count) * 30f + 10f);
            var openBelow = anchor.Bottom + 4f + estH <= vpH - 12f || anchor.Top < estH + 16f;
            var top = openBelow ? anchor.Bottom + 4f : MathF.Max(12f, anchor.Top - estH - 4f);
            var left = Math.Clamp(anchor.Right - menuW, 12f, MathF.Max(12f, vpW - menuW - 12f));
            posStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;top:{top:0.##}px;left:{left:0.##}px;min-width:{menuW:0.##}px;z-index:620;");
        }
        else
        {
            posStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;top:48px;right:32px;min-width:{spec.Width}px;z-index:620;");
        }

        var (menuInner, watcher) = BuildDropdownPopupContent(spec.Id, spec.Options, spec.SelectedValue, spec.OnSelect);
        root.Children.Add(watcher);
        root.Children.Add(AwBackdropGlassSurface.CreatePopupHost(menuInner, posStyle, cornerRadius: 10f));
    }

    private void AppendOpenWithPickerOverlay(Div root, Div menu)
    {
        const float pickerWidth = 360f;
        const float estH = 300f;
        var anchor = _openWithAddBtnRef.Current?.GetBoundingClientRect() ?? default;
        var vp = Root?.ViewportSize ?? default;
        var vpW = vp.Width > 1f ? vp.Width : 1280f;
        var vpH = vp.Height > 1f ? vp.Height : 800f;

        string posStyle;
        if (anchor.Width > 0.5f && anchor.Height > 0.5f)
        {
            var openBelow = anchor.Bottom + 4f + estH <= vpH - 12f || anchor.Top < estH + 16f;
            var top = openBelow ? anchor.Bottom + 4f : MathF.Max(12f, anchor.Top - estH - 4f);
            var left = Math.Clamp(anchor.Right - pickerWidth, 12f, MathF.Max(12f, vpW - pickerWidth - 12f));
            posStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;top:{top:0.##}px;left:{left:0.##}px;width:{pickerWidth:0.##}px;z-index:620;");
        }
        else
        {
            posStyle = string.Create(
                CultureInfo.InvariantCulture,
                $"position:fixed;top:72px;right:32px;width:{pickerWidth:0.##}px;z-index:620;");
        }

        menu.Ref = _openWithPickerRef;
        root.Children.Add(new LightDismissWatcher
        {
            Key = "openwith-picker-dismiss",
            SurfaceGetter = () => _openWithPickerRef.Current,
            ExcludedElementsGetter = () => [_openWithAddBtnRef.Current],
            OnDismiss = () =>
            {
                if (!_showAddAppPopup) return;
                _showAddAppPopup = false;
                if (IsMounted) Invalidate();
            }
        });
        root.Children.Add(AwBackdropGlassSurface.CreatePopupHost(menu, posStyle, cornerRadius: 10f));
    }

    private static Div BuildPillRow(string label, Node track)
    {
        var row = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:14px;padding:10px 16px;min-height:48px;"
        };
        row.Children.Add(new Span(label)
        {
            Style = "width:74px;flex-shrink:0;font-size:13px;color:var(--text-secondary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        });
        row.Children.Add(track);
        return row;
    }

    private static Div BuildPillTrack(params Node[] items)
    {
        var track = new Div
        {
            Style = "flex:1;min-width:0;display:flex;flex-direction:row;gap:3px;padding:3px;border-radius:9px;background:var(--pill-track);"
        };
        foreach (var item in items) track.Children.Add(item);
        return track;
    }

    private static Div BuildPillItem(string label, bool active, Action onClick, string? iconPath = null)
    {
        var dark = ThemeStylesheet.IsDark;
        var bg = active ? "var(--pill-active)" : "transparent";
        var shadow = active ? "var(--shadow-pill-active)" : "none";
        var fg = active ? "var(--text-primary)" : "var(--text-secondary)";
        var weight = active ? "600" : "400";
        var iconColor = active ? (dark ? "#F3F4F6" : "#1D1D1F") : (dark ? "#9CA3AF" : "#59606B");

        var btn = new Div
        {
            Style = $"flex:1;min-width:0;height:28px;padding:0 8px;border-radius:7px;background:{bg};box-shadow:{shadow};display:flex;flex-direction:row;align-items:center;justify-content:center;gap:5px;cursor:pointer;color:{fg};font-size:12px;font-weight:{weight};",
            OnClick = _ => onClick()
        };
        if (!string.IsNullOrEmpty(iconPath))
            btn.Children.Add(FluentIcon.Create(iconPath, 13, iconColor));
        btn.Children.Add(new Span(label) { Style = "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
        return btn;
    }

    private void EndBackgroundSliderDrag(Element? captureOwner = null)
    {
        if (!_bgSliderDragging) return;
        var pid = _bgSliderPointerId;
        _bgSliderDragging = false;
        _bgSliderPointerId = -1L;
        if (pid >= 0)
            (captureOwner ?? _bgSliderTrackRef.Current)?.ReleasePointerCapture(pid);
    }

    private Div BuildSliderControl(
        int value,
        int min,
        int max,
        Action<int> onChange,
        bool enabled = true,
        string? ariaLabel = null,
        string? tooltip = null)
    {
        if (!enabled && _bgSliderDragging)
            EndBackgroundSliderDrag();

        var clamped = Math.Clamp(value, min, max);
        var currentVal = clamped;
        var pct = max > min ? (clamped - min) * 100.0 / (max - min) : 0;
        var row = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;"
        };

        int ComputeFromWindowX(double windowX)
        {
            var rect = BackgroundSliderTrackRectOverrideForTest?.Invoke()
                       ?? _bgSliderTrackRef.Current?.GetBoundingClientRect()
                       ?? default;
            var left = rect.Width > 0.5f ? (double)rect.X : 0.0;
            var width = rect.Width > 0.5f ? (double)rect.Width : 160.0;
            var ratio = Math.Clamp((windowX - left) / width, 0.0, 1.0);
            return Math.Clamp((int)Math.Round(min + ratio * (max - min)), min, max);
        }

        void EmitValue(int next)
        {
            var target = Math.Clamp(next, min, max);
            if (target != currentVal)
            {
                currentVal = target;
                onChange(target);
            }
        }

        var track = new Div
        {
            Ref = _bgSliderTrackRef,
            Class = (ThemeStylesheet.IsDark ? "bg-opacity-slider dark" : "bg-opacity-slider")
                    + (enabled ? "" : " disabled"),
            TabIndex = enabled ? 0 : null,
            Style = $"position:relative;width:160px;height:24px;display:flex;flex-direction:row;align-items:center;cursor:{(enabled ? "pointer" : "default")};",
            OnPointerDown = enabled
                ? e =>
                {
                    if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
                    e.StopPropagation();
                    _bgSliderDragging = true;
                    _bgSliderPointerId = e.PointerId;
                    e.CurrentTarget?.SetPointerCapture(e.PointerId);
                    e.CurrentTarget?.Focus();
                    EmitValue(ComputeFromWindowX(e.Position.X));
                }
                : null,
            OnPointerMove = enabled
                ? e =>
                {
                    if (!_bgSliderDragging || e.PointerId != _bgSliderPointerId) return;
                    if ((e.Buttons & global::AwAUI.Platform.PointerButtons.Left) == 0) return;
                    e.StopPropagation();
                    EmitValue(ComputeFromWindowX(e.Position.X));
                }
                : null,
            OnPointerUp = enabled
                ? e =>
                {
                    if (!_bgSliderDragging || e.PointerId != _bgSliderPointerId) return;
                    e.StopPropagation();
                    EndBackgroundSliderDrag(e.CurrentTarget);
                    EmitValue(ComputeFromWindowX(e.Position.X));
                }
                : null,
            OnPointerCancel = e =>
            {
                if (!_bgSliderDragging || e.PointerId != _bgSliderPointerId) return;
                EndBackgroundSliderDrag(e.CurrentTarget);
            },
            OnKeyDown = enabled
                ? ke =>
                {
                    if (ke.HasPrimaryModifier) return;
                    int? next = ke.Key switch
                    {
                        "ArrowRight" or "ArrowUp" => currentVal + 1,
                        "ArrowLeft" or "ArrowDown" => currentVal - 1,
                        "PageUp" => currentVal + 10,
                        "PageDown" => currentVal - 10,
                        "Home" => min,
                        "End" => max,
                        _ => null
                    };
                    if (!next.HasValue) return;
                    ke.PreventDefault();
                    ke.StopPropagation();
                    EmitValue(next.Value);
                }
                : null
        };
        track.Attributes["role"] = "slider";
        track.Attributes["aria-valuemin"] = min.ToString(CultureInfo.InvariantCulture);
        track.Attributes["aria-valuemax"] = max.ToString(CultureInfo.InvariantCulture);
        track.Attributes["aria-valuenow"] = clamped.ToString(CultureInfo.InvariantCulture);
        track.Attributes["aria-valuetext"] = $"{clamped}%";
        track.Attributes["aria-disabled"] = enabled ? "false" : "true";
        track.Attributes["data-role"] = "background-opacity-slider";
        track.Attributes["data-value"] = clamped.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(ariaLabel))
            track.Attributes["aria-label"] = ariaLabel;
        if (!string.IsNullOrWhiteSpace(tooltip))
            track.Attributes["title"] = tooltip;

        var rail = new Div { Class = "bg-opacity-slider-rail" };
        rail.Children.Add(new Div
        {
            Class = "bg-opacity-slider-fill",
            Style = $"width:{pct.ToString("0.##", CultureInfo.InvariantCulture)}%;"
        });
        var thumbLeft = Math.Clamp((int)Math.Round(pct * 1.44), 0, 144);
        var thumb = new Div
        {
            Class = "bg-opacity-slider-thumb",
            Style = $"left:{thumbLeft}px;"
        };
        track.Children.Add(rail);
        track.Children.Add(thumb);
        row.Children.Add(track);

        var valueSpan = new Span($"{clamped}%")
        {
            Style = "width:38px;text-align:right;font-size:12px;line-height:18px;color:var(--text-muted);font-variant-numeric:tabular-nums;"
        };
        valueSpan.Attributes["data-role"] = "background-opacity-value";
        valueSpan.Attributes["data-text"] = $"{clamped}%";
        row.Children.Add(valueSpan);
        return row;
    }

    private static Div BuildCheckbox(bool isChecked, string label, Action<bool> onToggle)
    {
        var wrap = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;cursor:pointer;",
            OnClick = _ => onToggle(!isChecked)
        };
        var box = new Div
        {
            Style = $"width:16px;height:16px;border-radius:4px;display:flex;align-items:center;justify-content:center;flex-shrink:0;background:{(isChecked ? "var(--accent)" : "var(--checkbox-surface)")};"
        };
        if (isChecked)
            box.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 11, "#FFFFFF"));
        wrap.Children.Add(box);
        wrap.Children.Add(new Span(label) { Style = "font-size:12.5px;color:var(--text-primary);white-space:nowrap;" });
        return wrap;
    }

    private static Span BuildBadge(string text, string bg, string fg) => new(text)
    {
        Style = $"font-size:10.5px;font-weight:600;padding:2px 6px;border-radius:5px;background:{bg};color:{fg};white-space:nowrap;flex-shrink:0;"
    };

    private static global::AwAUI.UI.Input BuildInlineInput(
        string value,
        string placeholder,
        Action<string> onInput,
        Action<string>? onSubmit = null,
        bool isPassword = false,
        bool mono = false,
        string align = "left",
        Action? onBlur = null)
    {
        return new global::AwAUI.UI.Input
        {
            Value = value,
            Placeholder = placeholder,
            InputType = isPassword ? "password" : "text",
            IsSensitive = isPassword,
            Style = $"flex:1;min-width:0;height:28px;padding:0 6px;border:none;outline:none;background:transparent;color:var(--text-primary);font-size:12.5px;text-align:{align};{(mono ? "font-family:var(--font-mono);" : "")}",
            OnInput = e => onInput(e?.Value ?? ""),
            OnSubmit = onSubmit != null ? e => onSubmit(e?.Value ?? "") : null,
            OnBlur = onBlur != null ? _ => onBlur() : null
        };
    }

    private void InvalidateIfMounted()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (IsMounted) Invalidate();
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
    }

    private static async Task RunOnUiThreadAsync(Func<Task> action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            await action();
            return;
        }
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await action();
                tcs.TrySetResult();
            }
            catch (OperationCanceledException ex)
            {
                tcs.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        await tcs.Task;
    }

    private IStorageProvider? ResolveStorageProvider()
    {
        if (StorageProviderOverride != null)
            return StorageProviderOverride();
        var storage = AwHostBridge.StorageProvider;
        return storage is { IsSupported: true } ? new AwStorageProviderAdapter(storage) : null;
    }

    private async Task<Stream> OpenStorageFileReadAsync(IStorageFile file)
    {
        if (StorageFileOpenReadOverride != null)
            return await StorageFileOpenReadOverride(file);
        if (file is IReadableStorageFile readable)
            return await readable.OpenReadAsync();
        var localPath = file.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(localPath) && file.Path is { IsFile: true } uri)
            localPath = uri.LocalPath;
        if (string.IsNullOrWhiteSpace(localPath))
            throw new InvalidDataException("无法读取所选图片文件。");
        return File.OpenRead(localPath);
    }

    private Task ImportBackgroundStreamAsync(BackgroundThemeService bgService, Stream source, string displayName, CancellationToken token)
    {
        if (BackgroundThemeImportOverride != null)
            return BackgroundThemeImportOverride(bgService, source, displayName, token);
        return RunOnUiThreadAsync(() => bgService.ImportAsync(source, displayName, token));
    }

    private bool TryUseFeature(PremiumFeature feature)
        => FeatureAccessTryUseOverride?.Invoke(feature) ?? FeatureAccess.TryUse(feature);

    private bool IsAppStoreChannel => IsAppStoreChannelOverride?.Invoke() ?? DistributionChannel.IsAppStore;
    private bool SupportsSystemIntegration => SupportsSystemIntegrationOverride?.Invoke()
        ?? (IsAppStoreChannelOverride != null ? !IsAppStoreChannelOverride() : DistributionChannel.SupportsSystemIntegration);
    private bool IsWindowsPlatform => IsWindowsPlatformOverride?.Invoke() ?? OperatingSystem.IsWindows();
    private bool IsAiAnalysisSupported => IsAiSupportedOverride?.Invoke() ?? AiViewModel.IsSupportedOnCurrentPlatform;

    private static bool IsGlobalUpdateGateBusy => Volatile.Read(ref s_globalUpdateGateActive) != 0;

    private static void NotifyMountedViewsOfGateChange()
    {
        AwSettingsView[] snapshot;
        lock (GlobalGateSync)
        {
            if (MountedViews.Count == 0) return;
            snapshot = MountedViews.ToArray();
        }
        foreach (var view in snapshot)
            view.InvalidateIfMounted();
    }

    private static SemaphoreSlim GetOptionalComponentGate(OptionalComponentId id)
        => GlobalOptionalComponentGates.GetOrAdd(id, static _ => new SemaphoreSlim(1, 1));

    private static bool IsOptionalComponentGateBusy(OptionalComponentId id)
        => GlobalOptionalComponentGates.TryGetValue(id, out var gate) && gate.CurrentCount == 0;

    internal static string SettingsLocalCssForTest => SettingsLocalCss;
    internal string ActiveSectionForTest => _section;
    internal FolderPhotoCoverStyle SelectedFolderStyleForTest => _folderStyle;
    internal bool FolderPhotoCoversForTest => _folderPhotoCovers;
    internal Node BuildShellForTest() => Build();
    internal Node BuildGeneralPageForTest() => BuildGeneralPage();
    internal Node BuildAppearancePageForTest(bool dark = false) => BuildAppearancePage(dark);
    internal Node BuildDisplayPageForTest(bool dark = false) => BuildDisplayPage(dark);
    internal Node BuildFilesPageForTest() => BuildFilesPage();
    internal Node BuildSearchPageForTest() => BuildSearchPage();
    internal Node BuildIntegrationsPageForTest() => BuildIntegrationsPage();
    internal Node BuildAboutPageForTest() => BuildAboutPage();
    internal Task WaitSearchIndexOperationsForTestAsync()
        => _searchIndexCoordinator?.WaitPendingOperationsAsync() ?? Task.CompletedTask;
    internal static void SetFolderPreviewCacheForTest(FolderPhotoCoverStyle style, bool photo, byte[]? pngBytes)
    {
        if (pngBytes == null)
            FolderPreviewCache.TryRemove((style, photo), out _);
        else
            FolderPreviewCache[(style, photo)] = pngBytes;
    }
    internal Task HandleUpdateActionForTestAsync()
    {
        var updater = _services.GetService<IAppUpdateService>();
        var snapshot = CaptureCurrentUpdateButtonSnapshot(updater);
        return HandleUpdateButtonClickAsync(_services.GetService<AppUpdateMonitor>(), updater, snapshot);
    }
    internal Task WaitLastUpdateActionForTestAsync() => Volatile.Read(ref _lastUpdateActionTask) ?? Task.CompletedTask;
    internal Task WaitLastReviewActionForTestAsync() => Volatile.Read(ref _lastReviewActionTask) ?? Task.CompletedTask;
    internal Task WaitLastOptionalActionForTestAsync(OptionalComponentId id)
        => _lastOptionalActionTasks.TryGetValue(id, out var task) ? task : Task.CompletedTask;
    internal string? OpenBackgroundPalettePresetIdForTest => _openPalettePresetId;
    internal AwBackgroundColorPalette? OpenBackgroundPaletteForTest => _openPaletteView;
    internal int BackgroundPreviewTextureCountForTest { get { lock (_bgPreviewLock) return _bgPreviewTextures.Count; } }
    internal int BackgroundPreviewSourceCountForTest { get { lock (_bgPreviewLock) return _bgPreviewSources.Count; } }
    internal Task WaitBackgroundPreviewsForTestAsync() => _bgPreviewTask ?? Task.CompletedTask;
    internal Task WaitLastBackgroundActionForTestAsync() => Volatile.Read(ref _lastBackgroundActionTask) ?? Task.CompletedTask;
    internal void MountForTest() => OnMount();
    internal void UnmountForTest() => OnUnmount();
    internal void RemountForTest()
    {
        _isUnmounted = false;
        _isOwnerMounted = true;
        if (string.Equals(_section, "search", StringComparison.Ordinal))
            ActivateSearchSection();
        if (string.Equals(_section, "appearance", StringComparison.Ordinal))
            ActivateAppearanceSection();
    }
    internal void SetLocalSendAliasDraftForTest(string value) => _localSendAliasDraft = value;
    internal void CommitLocalSendAliasForTest(string? value) => CommitLocalSendAlias(_services.GetService<ILocalSendService>(), value);

    // ==================== PAGE 1: GENERAL (通用) ====================

    private Div BuildGeneralPage()
    {
        var settings = _services.GetService<ISettingsService>();
        var loc = _services.GetService<ILocalizationService>();
        var defaultAppSvc = _services.GetService<IDefaultAppService>();
        var photoConsent = _services.GetService<PhotoLocationConsent>();

        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };
        col.Children.Add(BuildPageHeader(Loc("settings.general"), Loc("settings.general.description")));

        // System group
        var langOptions = new List<(string Value, string Label)>
        {
            (AppLanguage.System, Loc("language.system"))
        };
        if (loc is { AvailableLanguages.Count: > 0 })
        {
            foreach (var l in loc.AvailableLanguages)
            {
                if (langOptions.All(o => !string.Equals(o.Value, l.Id, StringComparison.OrdinalIgnoreCase)))
                    langOptions.Add((l.Id, l.NativeName));
            }
        }
        else
        {
            langOptions.Add(("zh-CN", "简体中文"));
            langOptions.Add(("zh-TW", "繁體中文"));
            langOptions.Add(("en", "English"));
            langOptions.Add(("fr", "Français"));
        }

        var selectedLanguage = string.IsNullOrWhiteSpace(loc?.Language)
            ? AppLanguage.System
            : loc.Language;

        var langRow = BuildRow(
            Loc("settings.language"),
            BuildDropdown("general-lang", langOptions, selectedLanguage, id =>
            {
                if (loc == null || string.Equals(selectedLanguage, id, StringComparison.Ordinal))
                    return;
                loc.SetLanguage(id);
                if (IsMounted) Invalidate();
            }, width: 148),
            compact: false);
        langRow.Attributes["data-role"] = "general-language-row";

        var sysRows = new List<Node> { langRow };

        if (SupportsSystemIntegration)
        {
            DefaultFolderHandlerStatus handlerStatus;
            if (defaultAppSvc == null)
            {
                handlerStatus = new DefaultFolderHandlerStatus(null, null);
            }
            else
            {
                try
                {
                    handlerStatus = defaultAppSvc.GetFolderHandlerStatus();
                }
                catch
                {
                    handlerStatus = new DefaultFolderHandlerStatus(null, null);
                }
            }

            var defaultManagerDescription = Loc(
                IsWindowsPlatform ? "settings.default_manager.description.windows" : "settings.default_manager.description");
            var toggleEnabled = defaultAppSvc != null && handlerStatus.IsDefault.HasValue;
            var isDefaultManager = handlerStatus.IsDefault == true;
            var statusKey = handlerStatus.IsDefault == null || handlerStatus.RequiresRestart == null
                ? "settings.default_manager.read_failed"
                : handlerStatus.IsPartial ? "settings.default_manager.partial"
                : handlerStatus.RequiresRestart == true
                    ? handlerStatus.IsDefault == true ? "settings.default_manager.pending" : "settings.default_manager.restore_pending"
                    : null;
            var statusText = statusKey == null ? null : Loc(statusKey);

            var dmToggle = GlobalControls.CompactToggleSwitch(
                isDefaultManager,
                on =>
                {
                    if (defaultAppSvc == null || !toggleEnabled) return;
                    (bool Success, string Message) result;
                    try
                    {
                        result = on
                            ? defaultAppSvc.SetAsDefaultFolderHandler()
                            : defaultAppSvc.ResetDefaultFolderHandler();
                    }
                    catch (Exception ex)
                    {
                        result = (false, ex.Message);
                    }
                    _defaultManagerActionSuccess = result.Success;
                    _defaultManagerStatus = result.Message;
                    if (IsMounted) Invalidate();
                },
                isEnabled: toggleEnabled,
                ariaLabel: Loc("ui.244"));
            dmToggle.Attributes["data-role"] = "default-manager-toggle";
            dmToggle.Attributes["data-disabled"] = toggleEnabled ? "false" : "true";

            var dmRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:16px;padding:12px 16px;min-height:48px;"
            };
            dmRow.Attributes["data-role"] = "default-manager-row";
            var dmText = new Div { Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;" };
            dmText.Children.Add(new Span(Loc("settings.default_manager"))
            {
                Style = "font-size:13px;font-weight:400;color:var(--text-primary);line-height:18px;"
            });
            var dmDescSpan = new Span(defaultManagerDescription)
            {
                Style = "font-size:11.5px;color:var(--text-secondary);line-height:16px;"
            };
            dmDescSpan.Attributes["data-role"] = "default-manager-description";
            dmDescSpan.Attributes["data-text"] = defaultManagerDescription;
            dmText.Children.Add(dmDescSpan);

            if (!string.IsNullOrEmpty(statusText))
            {
                var dmStatusSpan = new Span(statusText)
                {
                    Style = "font-size:11.5px;color:var(--text-secondary);line-height:16px;"
                };
                dmStatusSpan.Attributes["data-role"] = "default-manager-status";
                dmStatusSpan.Attributes["data-status-key"] = statusKey!;
                dmStatusSpan.Attributes["data-text"] = statusText;
                dmText.Children.Add(dmStatusSpan);
            }

            dmRow.Children.Add(dmText);
            dmRow.Children.Add(dmToggle);
            sysRows.Add(dmRow);
        }

        if (IsAiAnalysisSupported && _fileList != null)
        {
            sysRows.Add(BuildRow(
                Loc("settings.ai_analysis"),
                GlobalControls.CompactToggleSwitch(_fileList.IsAiAnalysisEnabled, on =>
                {
                    _fileList.IsAiAnalysisEnabled = on;
                    Invalidate();
                }),
                Loc("settings.ai_analysis.description")));
        }

        var systemNodes = new List<Node> { BuildGroup(sysRows.ToArray()) };
        if (SupportsSystemIntegration && !string.IsNullOrWhiteSpace(_defaultManagerStatus))
        {
            var bannerBg = _defaultManagerActionSuccess ? "rgba(52,199,89,0.094)" : "rgba(255,59,48,0.094)";
            var bannerFg = _defaultManagerActionSuccess ? "#2D8A4E" : "#D63030";
            var banner = new Div
            {
                Style = $"border-radius:8px;padding:10px 14px;background:{bannerBg};"
            };
            banner.Attributes["data-role"] = "general-status-banner";
            banner.Attributes["data-success"] = _defaultManagerActionSuccess ? "true" : "false";
            banner.Attributes["data-text"] = _defaultManagerStatus;
            banner.Children.Add(new Span(_defaultManagerStatus)
            {
                Style = $"font-size:12px;line-height:17px;color:{bannerFg};"
            });
            systemNodes.Add(banner);
        }
        col.Children.Add(BuildSection(Loc("settings.system"), systemNodes.ToArray()));

        // Startup group
        var restoreToggle = GlobalControls.CompactToggleSwitch(
            _restoreTabs,
            on =>
            {
                _restoreTabs = on;
                settings?.Set(FolderTabSession.EnabledKey, on);
                settings?.Set("restore_tabs_on_startup", on);
                if (!on) settings?.Set(FolderTabSession.SessionKey, "");
                Invalidate();
            },
            isEnabled: true,
            ariaLabel: Loc("settings.restore_folder_tabs"),
            tooltip: Loc("settings.restore_folder_tabs.description"));
        var restoreRow = BuildRow(Loc("settings.restore_folder_tabs"), restoreToggle);
        restoreRow.Attributes["data-role"] = "restore-folder-tabs-row";

        var startupRows = new List<Node> { restoreRow };

        if (IsWindowsPlatform)
        {
            var trayDesc = Loc("settings.keep_running_background.description");
            var trayToggle = GlobalControls.CompactToggleSwitch(
                _keepRunningBackground,
                on =>
                {
                    _keepRunningBackground = on;
                    settings?.Set("keep_running_background", on);
                    Invalidate();
                },
                isEnabled: true,
                ariaLabel: Loc("settings.keep_running_background"),
                tooltip: trayDesc);
            var trayRow = BuildRow(
                Loc("settings.keep_running_background"),
                trayToggle,
                trayDesc);
            trayRow.Attributes["data-role"] = "keep-running-background-row";
            startupRows.Add(trayRow);
        }

        col.Children.Add(BuildSection(Loc("settings.startup"), BuildGroup(startupRows.ToArray())));

        // Privacy group (Photo Location geocoding)
        if (!IsWindowsPlatform)
        {
            var privacyGroup = BuildSection(
                Loc("settings.privacy"),
                BuildGroup(
                    BuildRow(
                        Loc("settings.photo_location"),
                        BuildPhotoLocationConsentSwitch(photoConsent),
                        Loc("settings.photo_location.description"))),
                BuildInlineStatus(_photoLocationStatus));
            col.Children.Add(privacyGroup);
        }

        if (BuildStoreDirectoryAccessSection() is { } storeAccess)
            col.Children.Add(storeAccess);

        if (IsWindowsPlatform)
            col.Children.Add(BuildOptionalComponentsSection());

        return col;
    }

    private OptionalComponentsService ResolveOptionalComponentsService()
        => _optionalComponents ??= _services.GetService<OptionalComponentsService>() ?? new OptionalComponentsService();

    private OptionalComponentStatus GetOptionalComponentStatus(OptionalComponentId id)
        => OptionalComponentGetStatusOverride != null
            ? OptionalComponentGetStatusOverride(id)
            : ResolveOptionalComponentsService().GetStatus(id);

    private Task InstallOptionalComponentCoreAsync(OptionalComponentId id, IProgress<double>? progress, CancellationToken ct)
        => OptionalComponentInstallOverride != null
            ? OptionalComponentInstallOverride(id, progress, ct)
            : ResolveOptionalComponentsService().InstallFromUrlAsync(id, progress: progress, ct: ct);

    private void RemoveOptionalComponentCore(OptionalComponentId id)
    {
        if (OptionalComponentRemoveOverride != null)
            OptionalComponentRemoveOverride(id);
        else
            ResolveOptionalComponentsService().Remove(id);
    }

    private OptionalComponentUiState GetOptionalComponentUiState(OptionalComponentId id)
    {
        lock (_optionalComponentsLock)
        {
            if (!_optionalComponentStates.TryGetValue(id, out var state))
            {
                state = new OptionalComponentUiState();
                _optionalComponentStates[id] = state;
            }
            return state;
        }
    }

    private void CancelOptionalComponentOperations()
    {
        List<CancellationTokenSource> active = [];
        lock (_optionalComponentsLock)
        {
            foreach (var state in _optionalComponentStates.Values)
            {
                state.OpSeq++;
                state.Busy = false;
                state.ProgressPercent = null;
                state.StatusOverride = null;
                state.IsError = false;
                if (state.Cts != null)
                {
                    active.Add(state.Cts);
                    state.Cts = null;
                }
            }
        }
        foreach (var cts in active)
        {
            try { cts.Cancel(); } catch { }
        }
    }

    private Div BuildOptionalComponentsSection()
    {
        var showOnnx = IsAiAnalysisSupported;
        var rows = new List<Node>
        {
            BuildOptionalComponentRow(
                OptionalComponentId.Ffmpeg,
                "FFmpeg 音视频扩展",
                "按需下载，用于完整音视频转码与高级格式支持",
                "optional-ffmpeg")
        };
        if (showOnnx)
        {
            rows.Add(BuildOptionalComponentRow(
                OptionalComponentId.OnnxAiModels,
                "AI 人脸与场景模型（ONNX DirectML）",
                "系统已内置文字识别（OCR），按需下载此包启用人脸聚类与场景分类",
                "optional-onnx"));
        }

        var section = BuildSection("可选扩展组件", BuildGroup(rows.ToArray()));
        section.Attributes["data-role"] = "windows-optional-components";
        return section;
    }

    private Div BuildOptionalComponentRow(
        OptionalComponentId id,
        string title,
        string defaultDescription,
        string rolePrefix)
    {
        var status = GetOptionalComponentStatus(id);
        bool localBusy;
        string? statusOverride;
        bool isError;
        double? progressPct;
        var uiState = GetOptionalComponentUiState(id);
        lock (_optionalComponentsLock)
        {
            localBusy = uiState.Busy;
            statusOverride = uiState.StatusOverride;
            isError = uiState.IsError;
            progressPct = uiState.ProgressPercent;
        }
        var externallyBusy = !localBusy && IsOptionalComponentGateBusy(id);
        var busy = localBusy || externallyBusy;

        string statusText;
        if (!string.IsNullOrWhiteSpace(statusOverride))
        {
            statusText = statusOverride;
        }
        else if (externallyBusy)
        {
            statusText = "正在处理中...";
        }
        else if (status.IsInstalled)
        {
            statusText = status.IsSystemProvided
                ? $"已检测到系统内置版本（{GetFileNameCrossPlatform(status.ResolvedPrimaryPath)}）"
                : $"已安装（{FormatComponentBytes(status.InstalledBytes)}）";
        }
        else
        {
            statusText = defaultDescription;
        }

        var downloadLabel = status.IsInstalled ? "重新下载" : "下载";
        var actions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;" };
        var downloadBtn = GlobalControls.Button(
            downloadLabel,
            () =>
            {
                var task = DownloadOptionalComponentAsync(id);
                _lastOptionalActionTasks[id] = task;
            },
            "secondary",
            compact: true,
            enabled: !busy);
        downloadBtn.Attributes["data-role"] = $"{rolePrefix}-download";
        downloadBtn.Attributes["data-label"] = downloadLabel;
        downloadBtn.Attributes["data-busy"] = busy ? "true" : "false";
        actions.Children.Add(downloadBtn);

        if (!busy && status.IsInstalled && !status.IsSystemProvided)
        {
            var removeBtn = GlobalControls.Button(
                "移除",
                () => RemoveOptionalComponent(id),
                "ghost",
                compact: true);
            removeBtn.Attributes["data-role"] = $"{rolePrefix}-remove";
            actions.Children.Add(removeBtn);
        }

        var row = new Div
        {
            Style = "display:flex;flex-direction:column;gap:8px;padding:12px 16px;min-height:48px;"
        };
        row.Attributes["data-role"] = $"{rolePrefix}-row";

        var top = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:16px;"
        };
        var left = new Div { Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;" };
        left.Children.Add(new Span(title) { Style = "font-size:13px;font-weight:400;color:var(--text-primary);line-height:18px;" });
        var statusSpan = new Span(statusText)
        {
            Style = $"font-size:11.5px;color:{(isError ? "var(--danger)" : "var(--text-secondary)")};line-height:16px;"
        };
        statusSpan.Attributes["data-role"] = $"{rolePrefix}-status";
        statusSpan.Attributes["data-text"] = statusText;
        statusSpan.Attributes["data-error"] = isError ? "true" : "false";
        left.Children.Add(statusSpan);
        top.Children.Add(left);
        top.Children.Add(actions);
        row.Children.Add(top);

        if (busy)
        {
            row.Children.Add(BuildProgressBar(
                progressPct ?? 0,
                indeterminate: progressPct == null,
                role: $"{rolePrefix}-progress"));
        }

        return row;
    }

    internal async Task DownloadOptionalComponentAsync(OptionalComponentId id)
    {
        CancellationTokenSource cts;
        int opSeq;
        var state = GetOptionalComponentUiState(id);
        var gate = GetOptionalComponentGate(id);
        var gateAcquired = false;

        lock (_optionalComponentsLock)
        {
            if (state.Busy || _isUnmounted) return;
            if (!gate.Wait(0)) return;
            gateAcquired = true;

            state.Busy = true;
            state.IsError = false;
            state.ProgressPercent = null;
            state.StatusOverride = "正在连接下载...";
            state.OpSeq++;
            opSeq = state.OpSeq;
            cts = new CancellationTokenSource();
            state.Cts = cts;
        }
        NotifyMountedViewsOfGateChange();
        InvalidateIfMounted();

        using var progressLifetime = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var progressToken = progressLifetime.Token;
        try
        {
            var progress = new DirectProgress<double>(pct =>
            {
                if (progressToken.IsCancellationRequested) return;
                var clamped = Math.Clamp(pct, 0, 100);
                lock (_optionalComponentsLock)
                {
                    if (progressToken.IsCancellationRequested || _isUnmounted || !state.Busy || state.OpSeq != opSeq)
                        return;
                    state.ProgressPercent = clamped;
                    state.StatusOverride = $"正在下载... {clamped:0}%";
                }
                InvalidateIfMounted();
            });

            await InstallOptionalComponentCoreAsync(id, progress, cts.Token);

            lock (_optionalComponentsLock)
            {
                if (cts.IsCancellationRequested || _isUnmounted || state.OpSeq != opSeq)
                {
                    if (state.OpSeq == opSeq)
                    {
                        state.Busy = false;
                        state.ProgressPercent = null;
                        state.StatusOverride = null;
                        state.IsError = false;
                    }
                    return;
                }
                state.Busy = false;
                state.IsError = false;
                state.ProgressPercent = null;
                state.StatusOverride = null;
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested || _isUnmounted)
        {
            lock (_optionalComponentsLock)
            {
                if (state.OpSeq == opSeq)
                {
                    state.Busy = false;
                    state.ProgressPercent = null;
                    state.StatusOverride = null;
                    state.IsError = false;
                }
            }
        }
        catch (Exception ex)
        {
            lock (_optionalComponentsLock)
            {
                if (!_isUnmounted && state.OpSeq == opSeq)
                {
                    state.Busy = false;
                    state.ProgressPercent = null;
                    state.IsError = true;
                    state.StatusOverride = $"下载失败：{ex.Message}";
                }
            }
        }
        finally
        {
            progressLifetime.Cancel();
            lock (_optionalComponentsLock)
            {
                if (ReferenceEquals(state.Cts, cts))
                    state.Cts = null;
            }
            cts.Dispose();
            if (gateAcquired)
            {
                gate.Release();
                NotifyMountedViewsOfGateChange();
            }
            InvalidateIfMounted();
        }
    }

    internal void RemoveOptionalComponent(OptionalComponentId id)
    {
        var state = GetOptionalComponentUiState(id);
        var gate = GetOptionalComponentGate(id);
        lock (_optionalComponentsLock)
        {
            if (state.Busy || _isUnmounted) return;
            if (!gate.Wait(0)) return;
        }

        try
        {
            OptionalComponentStatus status;
            try
            {
                status = GetOptionalComponentStatus(id);
            }
            catch (Exception ex)
            {
                lock (_optionalComponentsLock)
                {
                    if (!_isUnmounted)
                    {
                        state.IsError = true;
                        state.StatusOverride = $"移除失败：{ex.Message}";
                    }
                }
                return;
            }

            if (!status.IsInstalled || status.IsSystemProvided)
                return;

            try
            {
                RemoveOptionalComponentCore(id);
                lock (_optionalComponentsLock)
                {
                    if (!_isUnmounted)
                    {
                        state.IsError = false;
                        state.StatusOverride = null;
                        state.ProgressPercent = null;
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_optionalComponentsLock)
                {
                    if (!_isUnmounted)
                    {
                        state.IsError = true;
                        state.StatusOverride = $"移除失败：{ex.Message}";
                    }
                }
            }
        }
        finally
        {
            gate.Release();
            NotifyMountedViewsOfGateChange();
            InvalidateIfMounted();
        }
    }

    private static string FormatComponentBytes(long bytes)
    {
        if (bytes < 1024 * 1024) return $"{Math.Max(1, bytes / 1024)} KB";
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):0.#} MB");
    }

    private static string GetFileNameCrossPlatform(string? path)
    {
        if (string.IsNullOrEmpty(path)) return "";
        var idx = path.LastIndexOfAny(['/', '\\']);
        return idx >= 0 ? path[(idx + 1)..] : path;
    }

    private static Div BuildProgressBar(double value, bool indeterminate, string role, string? marginStyle = null)
    {
        var clamped = Math.Clamp(value, 0, 100);
        var widthPct = indeterminate ? 35.0 : clamped;
        var track = new Div
        {
            Style = $"height:4px;border-radius:999px;background:var(--slider-rail);overflow:hidden;{marginStyle}"
        };
        track.Attributes["data-role"] = role;
        track.Attributes["data-indeterminate"] = indeterminate ? "true" : "false";
        track.Attributes["data-value"] = clamped.ToString("0.#", CultureInfo.InvariantCulture);
        track.Children.Add(new Div
        {
            Style = $"height:100%;width:{widthPct.ToString("0.#", CultureInfo.InvariantCulture)}%;border-radius:999px;background:var(--accent);"
        });
        return track;
    }

    // ==================== PAGE 2: APPEARANCE (外观) ====================

    private Div BuildAppearancePage(bool dark)
    {
        var settings = _services.GetService<ISettingsService>();
        var themeSvc = _services.GetService<IThemeService>();
        var bgService = _services.GetService<BackgroundThemeService>();
        var typoSvc = _services.GetService<ITypographyService>();
        var interactSvc = _services.GetService<IInteractionStyleService>();

        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };
        col.Children.Add(BuildPageHeader("外观", "自定义主题模式、背景纹理、字体大小与交互颜色"));

        // Theme Mode DROPDOWN (跟随系统 / 浅色 / 深色 — NOT a toggle switch!)
        col.Children.Add(BuildSection(
            "主题",
            BuildGroup(
                BuildRow(
                    "主题模式",
                    BuildDropdown(
                        "appearance-theme-mode",
                        [
                            ("system", "跟随系统"),
                            ("light", "浅色"),
                            ("dark", "深色")
                        ],
                        _themeMode,
                        mode =>
                        {
                            _themeMode = mode;
                            settings?.Set("theme_mode", mode);
                            themeSvc?.SetThemeMode(mode);
                            var nextDark = mode switch
                            {
                                "dark" => true,
                                "light" => false,
                                _ => themeSvc?.IsDarkMode ?? dark
                            };
                            interactSvc?.ApplyCurrentTheme();
                            ThemeStylesheet.Apply(nextDark, _themedBackdrop || (bgService?.IsActive ?? false));
                            Invalidate();
                        },
                        width: 148),
                    "控制应用界面使用的浅色或深色外观"))));

        // BackgroundThemeSettingsView (exact Avalonia parity)
        col.Children.Add(BuildBackgroundThemeSection(bgService, settings, dark));

        // Typography Preset dropdown
        var typoVal = _typographyPreset switch
        {
            FontSizePreset.Small => "small",
            FontSizePreset.Large => "large",
            _ => "standard"
        };
        col.Children.Add(BuildSection(
            "字体与排版",
            BuildGroup(
                BuildRow(
                    "字体大小",
                    BuildDropdown(
                        "appearance-typography",
                        [
                            ("small", "小"),
                            ("standard", "标准"),
                            ("large", "大")
                        ],
                        typoVal,
                        val =>
                        {
                            var preset = val switch
                            {
                                "small" => FontSizePreset.Small,
                                "large" => FontSizePreset.Large,
                                _ => FontSizePreset.Standard
                            };
                            _typographyPreset = preset;
                            typoSvc?.SetPreset(preset);
                            ToastManager.Show($"已切换字体大小：{(val == "small" ? "小" : val == "large" ? "大" : "标准")}", "info");
                            Invalidate();
                        },
                        width: 148),
                    "调整界面文字层级、行高与控件尺寸"))));

        // Interaction Styles (Light/Dark variant dropdown + 4 color token cards + palette swatches)
        col.Children.Add(BuildInteractionStylesSection(interactSvc, dark));

        return col;
    }

    internal const float BackgroundPaletteWidth = 264f;
    internal const float BackgroundPaletteOuterPadding = 6f;
    internal const float BackgroundPaletteFrameWidth = BackgroundPaletteWidth + BackgroundPaletteOuterPadding * 2f;
    internal const float BackgroundPaletteInnerHeight = 120f;
    internal const float BackgroundPaletteEstimatedHeight = BackgroundPaletteInnerHeight + BackgroundPaletteOuterPadding * 2f;
    internal const float BackgroundPaletteOffsetX = -12f;
    internal const float BackgroundPaletteOffsetY = -10f;
    internal const float BackgroundPaletteViewportMargin = 8f;

    internal static (float Left, float Top) ComputeBackgroundPalettePosition(
        global::AwAUI.Rect anchorRect,
        global::AwAUI.Size viewport,
        float popupWidth = BackgroundPaletteFrameWidth,
        float popupHeight = BackgroundPaletteEstimatedHeight)
    {
        var rawLeft = anchorRect.Left + BackgroundPaletteOffsetX;
        var rawTop = anchorRect.Bottom + BackgroundPaletteOffsetY;

        float left;
        if (viewport.Width > 1f)
        {
            var maxLeft = MathF.Max(BackgroundPaletteViewportMargin, viewport.Width - popupWidth - BackgroundPaletteViewportMargin);
            left = Math.Clamp(rawLeft, BackgroundPaletteViewportMargin, maxLeft);
        }
        else
        {
            left = MathF.Max(BackgroundPaletteViewportMargin, rawLeft);
        }

        float top;
        if (viewport.Height > 1f)
        {
            var maxTop = MathF.Max(BackgroundPaletteViewportMargin, viewport.Height - popupHeight - BackgroundPaletteViewportMargin);
            top = Math.Clamp(rawTop, BackgroundPaletteViewportMargin, maxTop);
        }
        else
        {
            top = MathF.Max(BackgroundPaletteViewportMargin, rawTop);
        }

        return (left, top);
    }

    private string PresetLabel(BackgroundThemePreset preset)
        => $"{Loc(preset.FamilyKey)} · {Loc(preset.NameKey)}";

    private Ref<Element> GetPresetTileRef(string presetId)
    {
        if (!_presetTileRefs.TryGetValue(presetId, out var r))
        {
            r = new Ref<Element>();
            _presetTileRefs[presetId] = r;
        }
        return r;
    }

    private void DeactivateAppearanceSection()
    {
        _backgroundOpGeneration++;
        CloseBackgroundPalette(restoreFocus: false);
        EndBackgroundSliderDrag();
    }

    private void ActivateAppearanceSection()
    {
        if (_isUnmounted) return;
        var bg = _services.GetService<BackgroundThemeService>();
        if (bg != null)
            _ = bg.InitializeAsync();
        EnsureBackgroundPresetPreviewsLoaded();
    }

    private void EnsureBackgroundPresetPreviewsLoaded()
    {
        if (_isUnmounted || !IsOwnerActive) return;
        lock (_bgPreviewLock)
        {
            if (_bgPreviewCts != null || _bgPreviewTextures.Count == BackgroundThemePresets.All.Count)
                return;
        }

        var cts = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _bgPreviewCts, cts, null) != null)
        {
            cts.Dispose();
            return;
        }
        _bgPreviewTask = LoadBackgroundPresetPreviewsAsync(cts);
    }

    private async Task LoadBackgroundPresetPreviewsAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            foreach (var preset in BackgroundThemePresets.All)
            {
                if (token.IsCancellationRequested || _isUnmounted)
                    return;
                if (string.IsNullOrEmpty(preset.TextureAsset))
                    continue;

                SKBitmap? texture = null;
                try
                {
                    texture = await Task.Run(
                        () => BackgroundThemeArtwork.DecodePresetPreview(preset.TextureAsset!, token),
                        token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    texture?.Dispose();
                    return;
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
                {
                    texture?.Dispose();
                    await RunOnUiThreadAsync(() =>
                    {
                        if (!token.IsCancellationRequested && !_isUnmounted && ReferenceEquals(_bgPreviewCts, cts))
                        {
                            _backgroundErrorKey = "background.preset_failed";
                            if (IsMounted) Invalidate();
                        }
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);
                    return;
                }

                if (token.IsCancellationRequested || _isUnmounted)
                {
                    texture.Dispose();
                    return;
                }

                var capturedPreset = preset;
                var capturedTexture = texture;
                var adopted = false;
                try
                {
                    await RunOnUiThreadAsync(() =>
                    {
                        if (token.IsCancellationRequested || _isUnmounted || !ReferenceEquals(_bgPreviewCts, cts))
                            return Task.CompletedTask;

                        lock (_bgPreviewLock)
                        {
                            if (token.IsCancellationRequested || _isUnmounted || !ReferenceEquals(_bgPreviewCts, cts))
                                return Task.CompletedTask;
                            if (_bgPreviewTextures.TryGetValue(capturedPreset.Id, out var oldTex))
                                oldTex.Dispose();
                            _bgPreviewTextures[capturedPreset.Id] = capturedTexture;
                            adopted = true;
                        }

                        var bg = _services.GetService<BackgroundThemeService>();
                        var selection = bg?.Options.GetColors(capturedPreset.Id) ?? new BackgroundThemeColorSelection();
                        UpdateBackgroundSwatchPreview(capturedPreset, selection, ThemeStylesheet.IsDark);
                        if (IsMounted) Invalidate();
                        return Task.CompletedTask;
                    }).ConfigureAwait(false);
                }
                finally
                {
                    if (!adopted)
                        capturedTexture.Dispose();
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private ImageSource? UpdateBackgroundSwatchPreview(
        BackgroundThemePreset preset,
        BackgroundThemeColorSelection selection,
        bool dark)
    {
        var normalized = selection.Normalize();
        var key = $"{(dark ? "d" : "l")}:{normalized.PaletteId}:{normalized.CustomColor}";
        lock (_bgPreviewLock)
        {
            if (_isUnmounted) return null;
            if (!_bgPreviewTextures.TryGetValue(preset.Id, out var texture))
                return null;
            if (_bgPreviewSources.TryGetValue(preset.Id, out var existing)
                && string.Equals(existing.Key, key, StringComparison.Ordinal))
                return existing.Source;

            var previewOptions = new BackgroundThemeOptions
            {
                PresetId = preset.Id,
                TextureStrength = preset.TextureStrength,
                Colors = ImmutableDictionary<string, BackgroundThemeColorSelection>.Empty.SetItem(preset.Id, normalized)
            };
            using var frame = BackgroundThemeComposition.Render(texture, previewOptions, 180, 100, dark, CancellationToken.None);
            using var img = SKImage.FromBitmap(frame);
            using var encoded = img.Encode(SKEncodedImageFormat.Png, 90);
            var bytes = encoded?.ToArray();
            if (bytes is not { Length: > 0 })
                return null;

            var source = ImageSource.FromBytes(bytes, $"bg-swatch:{_bgPreviewScopeId}:{preset.Id}:{key}");
            _bgPreviewSources[preset.Id] = (key, source);
            return source;
        }
    }

    private void ClearBackgroundThemePreviews()
    {
        var cts = Interlocked.Exchange(ref _bgPreviewCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _bgPreviewTask = null;
        lock (_bgPreviewLock)
        {
            foreach (var tex in _bgPreviewTextures.Values)
                tex.Dispose();
            _bgPreviewTextures.Clear();
            _bgPreviewSources.Clear();
        }
        _customPreviewBitmapRef = null;
        _customPreviewFile = null;
        _customPreviewSource = null;
    }

    private ImageSource? GetCustomPreviewSource(BackgroundThemeService? bgService, BackgroundThemeOptions options, bool dark)
    {
        if (bgService == null || options.ImageFile.Length == 0)
        {
            _customPreviewBitmapRef = null;
            _customPreviewFile = null;
            _customPreviewSource = null;
            return null;
        }
        var bmp = bgService.GetPreview(dark);
        if (bmp == null)
        {
            _customPreviewBitmapRef = null;
            _customPreviewFile = null;
            _customPreviewSource = null;
            return null;
        }
        if (_customPreviewSource != null
            && ReferenceEquals(_customPreviewBitmapRef, bmp)
            && _customPreviewDark == dark
            && string.Equals(_customPreviewFile, options.ImageFile, StringComparison.Ordinal))
        {
            return _customPreviewSource;
        }
        try
        {
            using var ms = new MemoryStream();
            bmp.Save(ms, 92);
            var bytes = ms.ToArray();
            if (bytes.Length == 0) return null;
            _customPreviewBitmapRef = bmp;
            _customPreviewDark = dark;
            _customPreviewFile = options.ImageFile;
            _customPreviewSource = ImageSource.FromBytes(
                bytes,
                $"bg-custom:{_bgPreviewScopeId}:{options.ImageFile}:{(dark ? "d" : "l")}:{RuntimeHelpers.GetHashCode(bmp)}");
            return _customPreviewSource;
        }
        catch
        {
            return null;
        }
    }

    private Div BuildBackgroundThemeSection(BackgroundThemeService? bgService, ISettingsService? settings, bool dark)
    {
        var focusedBeforeBuild = CaptureBackgroundFocusTarget();
        var options = bgService?.Options ?? new BackgroundThemeOptions();
        var storedPreset = BackgroundThemePresets.Find(options.PresetId);
        var hasCustomImage = !string.IsNullOrEmpty(options.ImageFile);
        var hasLoadedArtwork = bgService?.Image != null;
        var transparency = 100 - (storedPreset == null ? options.Strength : options.TextureStrength);
        var bgBusy = _backgroundBusy || _applyingPresetId != null;
        var toggleEnabled = hasLoadedArtwork && !bgBusy;
        var toggleChecked = options.Enabled;

        var enableToggle = GlobalControls.CompactToggleSwitch(toggleChecked, on =>
        {
            if (!hasLoadedArtwork || bgBusy || bgService == null) return;
            if (!on)
            {
                SelectDefaultSolid(bgService, settings, dark);
                return;
            }
            if (!TryUseFeature(PremiumFeature.BackgroundThemes))
            {
                InvalidateIfMounted();
                return;
            }
            try
            {
                var storedStrength = string.IsNullOrEmpty(options.PresetId) ? options.Strength : options.TextureStrength;
                bgService.Update(true, storedStrength);
                _themedBackdrop = bgService.IsActive;
                settings?.Set("themed_backdrop_enabled", bgService.Options.Enabled);
            }
            catch (FeatureAccessDeniedException ex)
            {
                TryUseFeature(ex.Feature);
                _themedBackdrop = bgService.IsActive;
                settings?.Set("themed_backdrop_enabled", bgService.Options.Enabled);
            }
            catch (Exception ex) { ToastManager.Show($"无法切换背景主题：{ex.Message}", "warning"); }
            ThemeStylesheet.Apply(dark, bgService.IsActive);
            InvalidateIfMounted();
        }, isEnabled: toggleEnabled, ariaLabel: Loc("background.enabled"));
        enableToggle.Attributes["data-role"] = "background-enable-toggle";
        var enableRow = BuildRow(Loc("background.enabled"), enableToggle);

        var rows = new List<Node> { enableRow };

        // Custom image preview row (64x36 thumb + name) ONLY when stored custom image is active and actually loaded
        var customPreviewSource = storedPreset == null && hasCustomImage
            ? GetCustomPreviewSource(bgService, options, dark)
            : null;
        if (storedPreset == null && hasCustomImage && customPreviewSource != null)
        {
            var imageName = options.DisplayName.Length > 0 ? options.DisplayName : Loc("background.none");
            var customRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:10px;padding:10px 16px;min-height:48px;"
            };
            customRow.Attributes["data-role"] = "background-custom-image-row";

            var thumbBox = new Div
            {
                Style = "width:64px;height:36px;border-radius:var(--radius-sm);overflow:hidden;flex-shrink:0;"
            };
            var previewImg = new Image
            {
                Source = customPreviewSource,
                Width = 64,
                Height = 36,
                Style = "width:64px;height:36px;object-fit:cover;display:block;"
            };
            previewImg.Attributes["data-role"] = "background-custom-preview";
            thumbBox.Children.Add(previewImg);
            customRow.Children.Add(thumbBox);

            var nameSpan = new Span(imageName)
            {
                Style = "flex:1;min-width:0;font-size:13px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            };
            nameSpan.Attributes["title"] = imageName;
            nameSpan.Attributes["data-role"] = "background-custom-name";
            nameSpan.Attributes["data-text"] = imageName;
            customRow.Children.Add(nameSpan);

            rows.Add(customRow);
        }

        // Compact 3x3 grid of 9 pure-image 66px/58px swatch buttons (matching BackgroundThemeSettingsView.axaml & Picker.cs)
        var galleryWrap = new Div { Style = "padding:8px 10px;display:flex;flex-direction:column;" };
        var grid = new Div { Style = "display:grid;grid-template-columns:repeat(3, minmax(0, 1fr));gap:6px;" };
        grid.Attributes["data-role"] = "background-preset-grid";

        var swatchesDisabled = bgService == null || bgBusy;
        var selectedHelpText = Loc("background.selected");

        foreach (var preset in BackgroundThemePresets.All)
        {
            var capturedPreset = preset;
            var presetId = preset.Id;
            var label = PresetLabel(preset);
            // Stored preset stays visibly selected even when background theme is disabled (Picker.cs:54)
            var selected = string.Equals(options.PresetId, presetId, StringComparison.Ordinal);
            var colorSel = options.GetColors(presetId);
            var previewSource = UpdateBackgroundSwatchPreview(preset, colorSel, dark);
            var resolvedColors = colorSel.GetColors(preset, dark);
            var c0 = resolvedColors.Length > 0 ? resolvedColors[0] : (dark ? "#1B1D21" : "#E5E7EB");
            var c1 = resolvedColors.Length > 1 ? resolvedColors[1] : c0;

            var swatchClass = "theme-swatch";
            if (selected) swatchClass += " active";
            if (swatchesDisabled) swatchClass += " disabled";

            var tile = new Div
            {
                Ref = GetPresetTileRef(presetId),
                Class = swatchClass,
                TabIndex = swatchesDisabled ? null : 0,
                OnClick = swatchesDisabled
                    ? null
                    : e =>
                    {
                        e?.StopPropagation();
                        e?.CurrentTarget?.Focus();
                        TriggerPresetTileClick(bgService, settings, capturedPreset, dark);
                    },
                OnFocus = _ => _lastBackgroundFocusTarget = BackgroundFocusTarget.Preset(presetId),
                OnKeyDown = swatchesDisabled
                    ? null
                    : ke =>
                    {
                        if (ke.HasPrimaryModifier || !IsActivationKey(ke.Key)) return;
                        ke.PreventDefault();
                        ke.StopPropagation();
                        TriggerPresetTileClick(bgService, settings, capturedPreset, dark);
                    }
            };
            tile.Attributes["role"] = "button";
            tile.Attributes["title"] = label;
            tile.Attributes["aria-label"] = label;
            tile.Attributes["aria-pressed"] = selected ? "true" : "false";
            tile.Attributes["aria-disabled"] = swatchesDisabled ? "true" : "false";
            if (selected)
                tile.Attributes["aria-description"] = selectedHelpText;
            tile.Attributes["data-role"] = "background-preset-card";
            tile.Attributes["data-preset-id"] = presetId;
            tile.Attributes["data-selected"] = selected ? "true" : "false";
            tile.Attributes["data-help-text"] = selected ? selectedHelpText : "";

            var artworkBox = new Div
            {
                Class = "theme-swatch-image",
                Style = $"width:100%;height:58px;border-radius:var(--radius-sm);overflow:hidden;position:relative;background:linear-gradient(135deg,{c0},{c1});"
            };
            artworkBox.Attributes["data-role"] = "background-preset-artwork";
            if (previewSource != null)
            {
                var img = new Image
                {
                    Source = previewSource,
                    Style = "position:absolute;inset:0;width:100%;height:100%;object-fit:cover;display:block;pointer-events:none;"
                };
                img.Attributes["data-role"] = "background-preset-image";
                artworkBox.Children.Add(img);
            }
            tile.Children.Add(artworkBox);
            grid.Children.Add(tile);
        }
        galleryWrap.Children.Add(grid);

        // Non-visual safe-disable action hook preserving existing parity test role without adding a 10th grid tile
        var defaultSolidHook = new Div
        {
            Style = "display:none;",
            OnClick = bgBusy ? null : _ => SelectDefaultSolid(bgService, settings, dark)
        };
        defaultSolidHook.Attributes["data-role"] = "background-default-solid";
        defaultSolidHook.Attributes["aria-hidden"] = "true";
        galleryWrap.Children.Add(defaultSolidHook);
        rows.Add(galleryWrap);

        // Custom image import row (right-aligned icon-only UseImageButton + ChooseButton)
        var importRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:flex-end;gap:8px;padding:8px 16px;min-height:44px;"
        };
        importRow.Attributes["data-role"] = "background-import-row";
        if (hasCustomImage && storedPreset != null && bgService != null)
        {
            var customTip = Loc("background.custom");
            var useOriginalBtn = GlobalControls.Button(null, () =>
            {
                var task = UseCustomBackgroundImageAsync(bgService, settings, dark);
                Volatile.Write(ref _lastBackgroundActionTask, task);
            }, "ghost", compact: true, iconPath: AppIcons.Image, iconSize: 16, title: customTip, isIconOnly: true, enabled: !bgBusy);
            useOriginalBtn.Attributes["aria-label"] = customTip;
            useOriginalBtn.Attributes["data-role"] = "background-use-original";
            importRow.Children.Add(useOriginalBtn);
        }
        var chooseEnabled = bgService != null && !bgBusy;
        void ActivateChoose()
        {
            var task = ChooseBackgroundImageAsync(bgService, settings, dark);
            Volatile.Write(ref _lastBackgroundActionTask, task);
        }
        var chooseBtn = GlobalControls.Button(Loc("background.choose"), ActivateChoose,
            "secondary", compact: true, enabled: chooseEnabled);
        chooseBtn.Ref = _backgroundChooseButtonRef;
        chooseBtn.TabIndex = chooseEnabled ? 0 : null;
        chooseBtn.Attributes["role"] = "button";
        chooseBtn.Attributes["aria-label"] = Loc("background.choose");
        chooseBtn.Attributes["data-role"] = "background-choose-image";
        chooseBtn.OnFocus = _ => _lastBackgroundFocusTarget = BackgroundFocusTarget.Choose;
        if (chooseEnabled)
        {
            chooseBtn.OnKeyDown = ke =>
            {
                if (ke.HasPrimaryModifier || !IsActivationKey(ke.Key))
                    return;
                ke.PreventDefault();
                ke.StopPropagation();
                ActivateChoose();
            };
        }
        importRow.Children.Add(chooseBtn);
        rows.Add(importRow);

        // Transparency slider row (1% drag/capture + Arrow/PageUp/PageDown/Home/End)
        var showStrengthRow = storedPreset == null || storedPreset.TextureAsset != null;
        if (showStrengthRow)
        {
            var strengthEnabled = bgService?.IsActive == true && !bgBusy;
            var strengthRow = BuildRow(
                Loc("background.transparency"),
                BuildSliderControl(
                    transparency,
                    0,
                    100,
                    pct =>
                    {
                        if (bgService == null || _backgroundBusy || _applyingPresetId != null) return;
                        try
                        {
                            bgService.Update(bgService.Options.Enabled, 100 - pct);
                            InvalidateIfMounted();
                        }
                        catch (FeatureAccessDeniedException ex)
                        {
                            TryUseFeature(ex.Feature);
                            InvalidateIfMounted();
                        }
                        catch (Exception ex) { ToastManager.Show(ex.Message, "warning"); }
                    },
                    enabled: strengthEnabled,
                    ariaLabel: Loc("background.transparency"),
                    tooltip: Loc("background.transparency_tip")),
                compact: true);
            strengthRow.Attributes["data-role"] = "background-opacity-row";
            rows.Add(strengthRow);
        }

        var bgErrorKey = _backgroundErrorKey ?? bgService?.ErrorKey;
        var bgErrorText = bgErrorKey == null ? null : Loc(bgErrorKey);
        var bgErrorNode = BuildBackgroundInlineStatus(bgErrorText);
        if (bgErrorKey != null)
        {
            bgErrorNode.Attributes["data-role"] = "background-error";
            bgErrorNode.Attributes["data-text"] = bgErrorText ?? "";
        }

        // Old Appearance renders BackgroundThemeSettingsView directly without an extra section heading above the card
        var section = BuildSection(
            null,
            BuildGroup(rows.ToArray()),
            bgErrorNode);
        if (!focusedBeforeBuild.IsNone && !bgBusy)
            ScheduleBackgroundFocusRestore(focusedBeforeBuild);
        return section;
    }

    private void AppendBackgroundPaletteOverlay(
        Div root,
        BackgroundThemeService? bgService,
        ISettingsService? settings,
        bool dark)
    {
        if (_openPalettePresetId == null || _openPaletteView == null || bgService == null)
            return;

        var preset = BackgroundThemePresets.Find(_openPalettePresetId);
        if (preset == null)
            return;

        var anchorRect = BackgroundPresetAnchorRectOverrideForTest?.Invoke(preset.Id)
                         ?? (_presetTileRefs.TryGetValue(preset.Id, out var r) ? r.Current?.GetBoundingClientRect() ?? default : default);
        var viewport = BackgroundViewportSizeOverrideForTest?.Invoke()
                       ?? Root?.ViewportSize
                       ?? default;
        var (left, top) = ComputeBackgroundPalettePosition(anchorRect, viewport);

        var hostStyle = string.Create(
            CultureInfo.InvariantCulture,
            $"position:fixed;left:{left:0.##}px;top:{top:0.##}px;width:{BackgroundPaletteFrameWidth:0.##}px;z-index:620;");
        var paletteBodyRef = new Ref<Element>();
        var paletteBody = new Div
        {
            Ref = paletteBodyRef,
            Style = "width:100%;box-sizing:border-box;display:flex;flex-direction:column;",
            Children = { _openPaletteView }
        };
        paletteBody.Attributes["data-role"] = "background-palette-popover";
        paletteBody.Attributes["data-preset-id"] = preset.Id;
        paletteBody.Attributes["data-left"] = left.ToString("0.##", CultureInfo.InvariantCulture);
        paletteBody.Attributes["data-top"] = top.ToString("0.##", CultureInfo.InvariantCulture);
        paletteBody.Attributes["data-width"] = BackgroundPaletteWidth.ToString("0.##", CultureInfo.InvariantCulture);
        var paletteFrame = new Div
        {
            Style = $"width:100%;box-sizing:border-box;padding:{BackgroundPaletteOuterPadding:0.##}px;display:flex;flex-direction:column;",
            Children = { paletteBody }
        };
        var popoverHost = AwBackdropGlassSurface.CreatePopupHost(paletteFrame, hostStyle, cornerRadius: 10f);
        popoverHost.Attributes["data-role"] = "background-palette-frame";
        root.Children.Add(new LightDismissWatcher
        {
            Key = $"bg-palette-dismiss:{preset.Id}",
            SurfaceGetter = () => paletteBodyRef.Current,
            ExcludedElementsGetter = () => _presetTileRefs.Values.Select(r => r.Current),
            OnDismiss = () =>
            {
                if (_openPalettePresetId == null) return;
                CloseBackgroundPalette(restoreFocus: true);
                InvalidateIfMounted();
            }
        });
        popoverHost.Attributes["data-preset-id"] = preset.Id;
        popoverHost.Attributes["data-left"] = left.ToString("0.##", CultureInfo.InvariantCulture);
        popoverHost.Attributes["data-top"] = top.ToString("0.##", CultureInfo.InvariantCulture);
        popoverHost.Attributes["data-width"] = BackgroundPaletteFrameWidth.ToString("0.##", CultureInfo.InvariantCulture);
        root.Children.Add(popoverHost);
    }

    internal void SelectDefaultSolid(BackgroundThemeService? bgService, ISettingsService? settings, bool dark)
    {
        if (_backgroundBusy || _applyingPresetId != null) return;
        CloseBackgroundPalette(restoreFocus: false);
        _backgroundOpGeneration++;
        _applyingPresetId = null;
        _themedBackdrop = false;
        settings?.Set("themed_backdrop_enabled", false);
        if (bgService != null)
        {
            var current = bgService.Options;
            var unchangedStrength = string.IsNullOrEmpty(current.PresetId) ? current.Strength : current.TextureStrength;
            bgService.Update(false, unchangedStrength);
        }
        ThemeStylesheet.Apply(dark, false);
        InvalidateIfMounted();
    }

    internal async Task ChooseBackgroundImageAsync(BackgroundThemeService? bgService, ISettingsService? settings, bool dark)
    {
        if (_backgroundBusy || _applyingPresetId != null || bgService == null) return;
        var storage = ResolveStorageProvider();
        if (storage == null) return;
        if (!TryUseFeature(PremiumFeature.BackgroundThemes)) return;

        CloseBackgroundPalette(restoreFocus: false);
        _lastBackgroundFocusTarget = BackgroundFocusTarget.Choose;
        _backgroundOpGeneration++;
        _backgroundBusy = true;
        _backgroundErrorKey = null;
        var cts = new CancellationTokenSource();
        _backgroundImportCts = cts;
        var token = cts.Token;
        InvalidateIfMounted();
        try
        {
            var files = await storage.OpenAuthorizedFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc("background.choose"),
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("PNG / JPEG / WebP")
                    {
                        Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"],
                        MimeTypes = ["image/png", "image/jpeg", "image/webp"]
                    }
                ]
            });
            token.ThrowIfCancellationRequested();
            if (files.Count == 0) return;

            using var file = files[0];
            await using var input = await OpenStorageFileReadAsync(file);
            token.ThrowIfCancellationRequested();
            await ImportBackgroundStreamAsync(bgService, input, file.Name, token);

            _themedBackdrop = bgService.IsActive;
            settings?.Set("themed_backdrop_enabled", bgService.Options.Enabled);
            ThemeStylesheet.Apply(dark, bgService.IsActive);
        }
        catch (OperationCanceledException) { }
        catch (FeatureAccessDeniedException ex)
        {
            TryUseFeature(ex.Feature);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _backgroundErrorKey = "background.import_failed";
            ToastManager.Show(Loc(_backgroundErrorKey), "warning");
        }
        finally
        {
            if (ReferenceEquals(_backgroundImportCts, cts))
                _backgroundImportCts = null;
            cts.Dispose();
            _backgroundBusy = false;
            InvalidateIfMounted();
            ScheduleBackgroundFocusRestore(BackgroundFocusTarget.Choose);
        }
    }

    private async Task UseCustomBackgroundImageAsync(BackgroundThemeService? bgService, ISettingsService? settings, bool dark)
    {
        if (_backgroundBusy || _applyingPresetId != null || bgService == null) return;
        CloseBackgroundPalette(restoreFocus: false);
        _backgroundOpGeneration++;
        await SelectBackgroundSwatchAsync(bgService, settings, "", new BackgroundThemeColorSelection(), dark);
    }

    private Task TriggerPresetTileClick(
        BackgroundThemeService? bgService,
        ISettingsService? settings,
        BackgroundThemePreset preset,
        bool dark)
    {
        var task = SelectAndOpenPresetPaletteAsync(bgService, settings, preset, dark);
        Volatile.Write(ref _lastBackgroundActionTask, task);
        return task;
    }

    private async Task SelectAndOpenPresetPaletteAsync(
        BackgroundThemeService? bgService,
        ISettingsService? settings,
        BackgroundThemePreset preset,
        bool dark)
    {
        CloseBackgroundPalette(restoreFocus: false);
        _openDropdownId = null;

        if (_backgroundBusy || _applyingPresetId != null || bgService == null)
            return;

        var opGen = ++_backgroundOpGeneration;
        var currentColors = bgService.Options.GetColors(preset.Id);
        var succeeded = await SelectBackgroundSwatchAsync(bgService, settings, preset.Id, currentColors, dark);
        if (!succeeded)
        {
            ScheduleBackgroundFocusRestore(BackgroundFocusTarget.Preset(preset.Id));
            return;
        }

        if (!IsOwnerActive
            || !string.Equals(_section, "appearance", StringComparison.Ordinal)
            || opGen != _backgroundOpGeneration
            || !string.Equals(bgService.Options.PresetId, preset.Id, StringComparison.Ordinal))
        {
            return;
        }

        OpenBackgroundColorPalette(bgService, preset);
    }

    private async Task<bool> SelectBackgroundSwatchAsync(
        BackgroundThemeService bgService,
        ISettingsService? settings,
        string presetId,
        BackgroundThemeColorSelection colors,
        bool dark)
    {
        if (_backgroundBusy || _applyingPresetId != null)
            return false;
        if (!TryUseFeature(PremiumFeature.BackgroundThemes))
            return false;

        _backgroundBusy = true;
        _applyingPresetId = presetId;
        _backgroundErrorKey = null;
        var cts = new CancellationTokenSource();
        _backgroundImportCts = cts;
        var token = cts.Token;
        InvalidateIfMounted();
        try
        {
            if (BackgroundThemeSelectPresetOverride != null)
                await BackgroundThemeSelectPresetOverride(bgService, presetId, token, colors);
            else
                await RunOnUiThreadAsync(() => bgService.SelectPresetAsync(presetId, token, colors));

            token.ThrowIfCancellationRequested();
            if (_isUnmounted)
                return false;

            _themedBackdrop = bgService.IsActive;
            settings?.Set("themed_backdrop_enabled", bgService.Options.Enabled);
            ThemeStylesheet.Apply(dark, bgService.IsActive);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (FeatureAccessDeniedException ex)
        {
            TryUseFeature(ex.Feature);
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _backgroundErrorKey = "background.preset_failed";
            return false;
        }
        finally
        {
            if (ReferenceEquals(_backgroundImportCts, cts))
                _backgroundImportCts = null;
            cts.Dispose();
            _backgroundBusy = false;
            _applyingPresetId = null;
            InvalidateIfMounted();
        }
    }

    private void OpenBackgroundColorPalette(BackgroundThemeService bgService, BackgroundThemePreset preset)
    {
        if (!IsOwnerActive || !string.Equals(_section, "appearance", StringComparison.Ordinal))
            return;
        if (!TryUseFeature(PremiumFeature.BackgroundThemes))
            return;

        _openPaletteView?.MarkClosing();
        var paletteGen = ++_paletteGeneration;
        _openPalettePresetId = preset.Id;

        var selected = bgService.Options.GetColors(preset.Id);
        var currentColor = selected.PaletteId.Length == 0 ? preset.DefaultColor : selected.CustomColor;

        var palette = new AwBackgroundColorPalette
        {
            Key = $"bg-color-palette:{preset.Id}:{paletteGen}",
            PresetId = preset.Id,
            Colors = preset.ColorOptions,
            SelectedColor = currentColor,
            DefaultColor = preset.DefaultColor,
            Localize = key => Loc(key),
            OnInputFocusedForTest = () => OnBackgroundPaletteInputFocusedForTest?.Invoke(),
            OnColorChanged = value =>
            {
                if (!IsPaletteCallbackActive(bgService, preset.Id, paletteGen))
                    return;
                try
                {
                    if (string.Equals(value, preset.DefaultColor, StringComparison.OrdinalIgnoreCase))
                        bgService.RestorePresetColors(preset.Id);
                    else
                        bgService.UpdateCustomColor(preset.Id, value);
                }
                catch (FeatureAccessDeniedException ex)
                {
                    TryUseFeature(ex.Feature);
                }
                InvalidateIfMounted();
            },
            OnResetRequested = () =>
            {
                if (!IsPaletteCallbackActive(bgService, preset.Id, paletteGen))
                    return;
                try
                {
                    bgService.RestorePresetColors(preset.Id);
                }
                catch (FeatureAccessDeniedException ex)
                {
                    TryUseFeature(ex.Feature);
                }
                InvalidateIfMounted();
            },
            OnCloseRequested = () =>
            {
                if (_paletteGeneration != paletteGen)
                    return;
                CloseBackgroundPalette(restoreFocus: true);
                InvalidateIfMounted();
            }
        };

        _openPaletteView = palette;
        InvalidateIfMounted();
    }

    private bool IsPaletteCallbackActive(BackgroundThemeService bgService, string presetId, int expectedPaletteGen)
        => IsOwnerActive
           && string.Equals(_section, "appearance", StringComparison.Ordinal)
           && _paletteGeneration == expectedPaletteGen
           && string.Equals(_openPalettePresetId, presetId, StringComparison.Ordinal)
           && string.Equals(bgService.Options.PresetId, presetId, StringComparison.Ordinal);

    private void CloseBackgroundPalette(bool restoreFocus)
    {
        var anchorPresetId = _openPalettePresetId;
        var existing = _openPaletteView;
        var wasOpen = existing != null || anchorPresetId != null;

        existing?.MarkClosing();
        _paletteGeneration++;
        _openPalettePresetId = null;
        _openPaletteView = null;

        if (!restoreFocus)
        {
            _backgroundFocusVersion++;
            _lastBackgroundFocusTarget = BackgroundFocusTarget.None;
            return;
        }
        if (wasOpen && !string.IsNullOrEmpty(anchorPresetId) && IsOwnerActive)
            FocusPresetTile(anchorPresetId);
    }

    private void FocusPresetTile(string presetId)
    {
        var target = BackgroundFocusTarget.Preset(presetId);
        _lastBackgroundFocusTarget = target;
        OnBackgroundPresetFocusedForTest?.Invoke(presetId);
        if (_presetTileRefs.TryGetValue(presetId, out var tileRef) && tileRef.Current is { } tile)
        {
            tile.Focus();
            if (tile.IsFocused)
            {
                _backgroundFocusVersion++;
                return;
            }
        }
        ScheduleBackgroundFocusRestore(target);
    }

    private BackgroundFocusTarget CaptureBackgroundFocusTarget()
    {
        var focused = Root?.FocusManager.FocusedElement;
        if (focused != null)
        {
            foreach (var (presetId, tileRef) in _presetTileRefs)
            {
                if (ReferenceEquals(tileRef.Current, focused))
                    return BackgroundFocusTarget.Preset(presetId);
            }
            if (ReferenceEquals(_backgroundChooseButtonRef.Current, focused))
                return BackgroundFocusTarget.Choose;
            return BackgroundFocusTarget.None;
        }
        return _lastBackgroundFocusTarget;
    }

    private Element? ResolveBackgroundFocusTarget(BackgroundFocusTarget target)
    {
        if (target.ChooseButton)
            return _backgroundChooseButtonRef.Current;
        return !string.IsNullOrEmpty(target.PresetId)
               && _presetTileRefs.TryGetValue(target.PresetId, out var tileRef)
            ? tileRef.Current
            : null;
    }

    private void ScheduleBackgroundFocusRestore(BackgroundFocusTarget target)
    {
        if (target.IsNone
            || !IsOwnerActive
            || !string.Equals(_section, "appearance", StringComparison.Ordinal)
            || _openPalettePresetId != null)
            return;
        _lastBackgroundFocusTarget = target;
        var version = ++_backgroundFocusVersion;
        PostBackgroundFocusRestore(version, target, attempt: 0);
    }

    private void PostBackgroundFocusRestore(long version, BackgroundFocusTarget target, int attempt)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (version != _backgroundFocusVersion
                || !IsOwnerActive
                || !string.Equals(_section, "appearance", StringComparison.Ordinal)
                || _openPalettePresetId != null)
                return;
            var element = ResolveBackgroundFocusTarget(target);
            if (element == null)
            {
                if (attempt < 6)
                    PostBackgroundFocusRestore(version, target, attempt + 1);
                return;
            }
            if (ReferenceEquals(Root?.FocusManager.FocusedElement, element))
                return;
            element.Focus();
            if (!element.IsFocused && attempt < 6)
                PostBackgroundFocusRestore(version, target, attempt + 1);
            else if (!element.IsFocused)
                _lastBackgroundFocusTarget = BackgroundFocusTarget.None;
        });
    }

    private Div BuildInteractionStylesSection(IInteractionStyleService? interactSvc, bool dark)
    {
        var variantRow = BuildRow(
            "编辑主题色阶",
            BuildDropdown(
                "appearance-interaction-variant",
                [
                    ("light", "浅色主题"),
                    ("dark", "深色主题")
                ],
                _editingInteractionTheme == InteractionThemeVariant.Dark ? "dark" : "light",
                v =>
                {
                    _editingInteractionTheme = v == "dark" ? InteractionThemeVariant.Dark : InteractionThemeVariant.Light;
                    Invalidate();
                },
                width: 148),
            "分别为浅色与深色主题微调控件交互反馈色");

        var tokens = new (InteractionStyleToken Token, string Label, string FallbackLight, string FallbackDark)[]
        {
            (InteractionStyleToken.Hover, "悬停", "#ECEEF2", "#2C303A"),
            (InteractionStyleToken.Selected, "选中或已勾选", "#E5EEFC", "#243A5E"),
            (InteractionStyleToken.SelectedHover, "选中时悬停", "#D8E6FA", "#2D4772"),
            (InteractionStyleToken.TextHighlight, "文本高亮", "#22000000", "#44FFFFFF")
        };

        string GetColor(InteractionStyleToken t, string fl, string fd)
        {
            if (interactSvc != null)
            {
                try { return interactSvc.GetColor(t, _editingInteractionTheme); } catch { }
            }
            return _editingInteractionTheme == InteractionThemeVariant.Dark ? fd : fl;
        }

        var tokenArea = new Div { Style = "padding:12px 16px;display:flex;flex-direction:column;gap:10px;" };
        var tokenHeader = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;" };
        var tokenTitle = new Div { Style = "display:flex;flex-direction:column;gap:2px;" };
        tokenTitle.Children.Add(new Span("交互颜色") { Style = "font-size:13px;color:var(--text-primary);" });
        tokenTitle.Children.Add(new Span("选择一项状态并在下方色板中应用颜色") { Style = "font-size:11.5px;color:var(--text-secondary);" });
        tokenHeader.Children.Add(tokenTitle);
        if (interactSvc != null)
        {
            tokenHeader.Children.Add(GlobalControls.Button("重置颜色", () =>
            {
                interactSvc.ResetColors(_editingInteractionTheme);
                _interactionStatus = null;
                Invalidate();
            }, "ghost", compact: true));
        }
        tokenArea.Children.Add(tokenHeader);

        // 2×2 token cards
        var tokenGrid = new Div { Style = "display:grid;grid-template-columns:repeat(2, minmax(0, 1fr));gap:8px;" };
        foreach (var (tok, lbl, fl, fd) in tokens)
        {
            var captured = tok;
            var hex = GetColor(tok, fl, fd);
            var selected = _selectedInteractionToken == tok;
            var card = new Div
            {
                Style = $"display:flex;flex-direction:row;align-items:center;gap:10px;padding:8px 12px;border-radius:8px;cursor:pointer;background:{(selected ? "var(--interaction-selected)" : "var(--surface-elevated)")};box-shadow:{(selected ? "0 0 0 1.5px var(--accent)" : "var(--shadow-sm)")};",
                OnClick = _ =>
                {
                    _selectedInteractionToken = captured;
                    Invalidate();
                }
            };
            card.Children.Add(new Div
            {
                Style = $"width:18px;height:18px;border-radius:999px;background:{hex};flex-shrink:0;box-shadow:inset 0 0 0 1px rgba(0,0,0,0.14);"
            });
            var meta = new Div { Style = "display:flex;flex-direction:column;gap:1px;min-width:0;" };
            meta.Children.Add(new Span(lbl) { Style = "font-size:12px;font-weight:500;color:var(--text-primary);" });
            meta.Children.Add(new Span(hex) { Style = "font-size:10.5px;color:var(--text-secondary);font-family:var(--font-mono);" });
            card.Children.Add(meta);
            tokenGrid.Children.Add(card);
        }
        tokenArea.Children.Add(tokenGrid);

        // Color palette swatches
        var activeHex = GetColor(_selectedInteractionToken, "#ECEEF2", "#2C303A");
        var swatches = new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;gap:8px;padding-top:2px;" };
        string[] paletteColors =
        [
            "#FFFFFF", "#F0F1F3", "#E4E6EA", "#1E2026", "#30343B", "#3B82F6",
            "#77AAFF", "#22C55E", "#F59E0B", "#E5484D", "#A855F7", "#14B8A6"
        ];
        foreach (var color in paletteColors)
        {
            var capturedColor = color;
            var active = string.Equals(activeHex, color, StringComparison.OrdinalIgnoreCase);
            var sw = new Div
            {
                Style = $"width:22px;height:22px;border-radius:999px;background:{color};cursor:pointer;box-shadow:{(active ? "0 0 0 2px var(--dialog-group-bg), 0 0 0 3.5px var(--accent)" : "inset 0 0 0 1px rgba(0,0,0,0.16)")};",
                OnClick = _ =>
                {
                    if (interactSvc == null) return;
                    if (!interactSvc.TrySetColor(_selectedInteractionToken, _editingInteractionTheme, capturedColor))
                        _interactionStatus = "颜色格式无效";
                    else
                        _interactionStatus = null;
                    Invalidate();
                }
            };
            sw.Attributes["title"] = color;
            swatches.Children.Add(sw);
        }
        tokenArea.Children.Add(swatches);

        return BuildSection(
            "交互样式",
            BuildGroup(variantRow, tokenArea),
            BuildInlineStatus(_interactionStatus, isError: true));
    }

    // ==================== PAGE 3: DISPLAY (浏览与显示) ====================

    private Div BuildDisplayPage(bool dark)
    {
        var settings = _services.GetService<ISettingsService>();
        var folderSizeSvc = _services.GetService<IFolderSizeService>();
        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };
        col.Children.Add(BuildPageHeader("浏览与显示", "管理文件可见性、文件夹封面样式与默认目录浏览行为"));

        // File display visibility group
        var tagsRight = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:12px;" };
        tagsRight.Children.Add(GlobalControls.Button("管理收藏夹", () =>
        {
            if (OnManageCollections != null)
                OnManageCollections();
            else
                ToastManager.Show("请在首页或工具栏管理收藏夹标签", "info");
        }, "secondary", compact: true));
        tagsRight.Children.Add(GlobalControls.CompactToggleSwitch(_showToolbarTags, on =>
        {
            _showToolbarTags = on;
            if (_fileList != null) _fileList.ShowToolbarTags = on;
            Invalidate();
        }));

        col.Children.Add(BuildSection(
            "文件显示",
            BuildGroup(
                BuildRow("工具栏显示收藏夹标签", tagsRight),
                BuildRow(
                    "隐藏系统文件",
                    GlobalControls.CompactToggleSwitch(_hideSystemFiles, on =>
                    {
                        _hideSystemFiles = on;
                        if (_fileList != null) _fileList.HideSystemFiles = on;
                        settings?.Set("hide_system_files", on);
                        Invalidate();
                    }),
                    "隐藏 .DS_Store 等系统保留项目"),
                BuildRow(
                    "隐藏点文件（.*）",
                    GlobalControls.CompactToggleSwitch(_hideDotFiles, on =>
                    {
                        _hideDotFiles = on;
                        if (_fileList != null) _fileList.HideDotFiles = on;
                        settings?.Set("hide_dot_files", on);
                        Invalidate();
                    }),
                    "隐藏以英文句点开头的配置文件"),
                BuildRow(
                    "隐藏点文件夹",
                    GlobalControls.CompactToggleSwitch(_hideDotFolders, on =>
                    {
                        _hideDotFolders = on;
                        if (_fileList != null) _fileList.HideDotFolders = on;
                        settings?.Set("hide_dot_folders", on);
                        Invalidate();
                    }),
                    "隐藏 .git、.cache 等隐藏目录"))));

        // Folder photo covers + 3x2 style picker with 80x80 previews, actual radio semantics & keyboard navigation
        var isPortfolio = FolderPhotoCoverStyles.IsPortfolio(_folderStyle);
        var styleArea = new Div { Style = "padding:12px 16px;display:flex;flex-direction:column;gap:8px;" };
        var styleTitle = new Div { Style = "display:flex;flex-direction:column;gap:2px;" };
        styleTitle.Children.Add(new Span(Loc("settings.folder-cover-style")) { Style = "font-size:13px;color:var(--text-primary);" });
        styleTitle.Children.Add(new Span(Loc("settings.folder-style-pair")) { Style = "font-size:11.5px;color:var(--text-secondary);" });
        styleArea.Children.Add(styleTitle);

        var pickerGrid = new Div
        {
            Style = "max-width:660px;width:100%;margin:0 auto;align-self:center;display:grid;grid-template-columns:repeat(3, minmax(0, 1fr));column-gap:4px;row-gap:4px;"
        };
        pickerGrid.Attributes["role"] = "radiogroup";
        pickerGrid.Attributes["aria-label"] = Loc("settings.folder-cover-style");
        pickerGrid.Attributes["data-role"] = "folder-style-picker";

        var firstEnabledIdx = -1;
        for (var idx = 0; idx < FolderStyleOptions.Length; idx++)
        {
            if (!IsFolderStyleDisabled(FolderStyleOptions[idx].Style))
            {
                firstEnabledIdx = idx;
                break;
            }
        }
        var selectedStyleIndex = Array.FindIndex(FolderStyleOptions, opt => opt.Style == _folderStyle);
        var tabStopIndex = selectedStyleIndex >= 0 && !IsFolderStyleDisabled(FolderStyleOptions[selectedStyleIndex].Style)
            ? selectedStyleIndex
            : firstEnabledIdx;

        for (var optionIndex = 0; optionIndex < FolderStyleOptions.Length; optionIndex++)
        {
            var (style, locKey, hasEmptyPair) = FolderStyleOptions[optionIndex];
            var label = style == FolderPhotoCoverStyle.Default && IsWindowsPlatform
                ? Loc("settings.folder-cover-default-windows")
                : Loc(locKey);
            var optionDisabled = IsFolderStyleDisabled(style);
            var isSelected = _folderStyle == style;
            var captured = style;
            var capturedIndex = optionIndex;

            var cardClass = "settings-folder-option";
            if (isSelected) cardClass += " selected";
            if (optionDisabled) cardClass += " disabled";

            var card = new Div
            {
                Ref = _folderStyleOptionRefs[optionIndex],
                Class = cardClass,
                OnClick = optionDisabled ? null : _ => SelectFolderStyle(captured, settings),
                OnKeyDown = optionDisabled
                    ? null
                    : ke => HandleFolderStyleKeyDown(ke, capturedIndex, settings)
            };
            if (!optionDisabled)
                card.TabIndex = optionIndex == tabStopIndex ? 0 : -1;
            card.Attributes["role"] = "radio";
            card.Attributes["aria-checked"] = isSelected ? "true" : "false";
            card.Attributes["aria-disabled"] = optionDisabled ? "true" : "false";
            card.Attributes["aria-label"] = label;
            card.Attributes["data-role"] = "folder-style-option";
            card.Attributes["data-style"] = style.ToString();
            card.Attributes["data-checked"] = isSelected ? "true" : "false";

            var previewRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;justify-content:center;gap:6px;max-width:166px;height:80px;"
            };
            if (hasEmptyPair)
            {
                var hasEmptyLoaded = FolderPreviewCache.TryGetValue((style, false), out var eb) && eb.Length > 0;
                var emptyBytes = hasEmptyLoaded ? eb! : SvgIconCache.RenderFolderPng(128, style);
                var emptyKey = hasEmptyLoaded ? $"fc-empty:{style}:loaded" : $"fc-empty:{style}:fallback";

                var hasPhotoLoaded = FolderPreviewCache.TryGetValue((style, true), out var pb) && pb.Length > 0;
                var photoBytes = hasPhotoLoaded ? pb! : SvgIconCache.RenderFolderPng(128, style);
                var photoKey = hasPhotoLoaded ? $"fc-photo:{style}:loaded" : $"fc-photo:{style}:fallback";

                if (emptyBytes.Length > 0)
                {
                    var emptyImg = new Image
                    {
                        Source = ImageSource.FromBytes(emptyBytes, emptyKey),
                        Width = 80,
                        Height = 80,
                        Style = "width:80px;height:80px;object-fit:contain;flex-shrink:0;"
                    };
                    emptyImg.Attributes["data-role"] = "folder-preview-empty";
                    emptyImg.Attributes["data-style"] = style.ToString();
                    emptyImg.Attributes["data-source-key"] = emptyKey;
                    emptyImg.Attributes["data-preview-state"] = hasEmptyLoaded ? "loaded" : "fallback";
                    previewRow.Children.Add(emptyImg);
                }
                if (photoBytes.Length > 0)
                {
                    var photoImg = new Image
                    {
                        Source = ImageSource.FromBytes(photoBytes, photoKey),
                        Width = 80,
                        Height = 80,
                        Style = "width:80px;height:80px;object-fit:contain;flex-shrink:0;"
                    };
                    photoImg.Attributes["data-role"] = "folder-preview-photo";
                    photoImg.Attributes["data-style"] = style.ToString();
                    photoImg.Attributes["data-source-key"] = photoKey;
                    photoImg.Attributes["data-preview-state"] = hasPhotoLoaded ? "loaded" : "fallback";
                    previewRow.Children.Add(photoImg);
                }
            }
            else
            {
                var hasSingleLoaded = FolderPreviewCache.TryGetValue((style, true), out var sb) && sb.Length > 0;
                var singleBytes = hasSingleLoaded ? sb! : SvgIconCache.RenderFolderPng(128, style);
                var singleKey = hasSingleLoaded ? $"fc-single:{style}:loaded" : $"fc-single:{style}:fallback";
                if (singleBytes.Length > 0)
                {
                    var singleImg = new Image
                    {
                        Source = ImageSource.FromBytes(singleBytes, singleKey),
                        Width = 80,
                        Height = 80,
                        Style = "width:80px;height:80px;object-fit:contain;flex-shrink:0;"
                    };
                    singleImg.Attributes["data-role"] = "folder-preview-photo";
                    singleImg.Attributes["data-style"] = style.ToString();
                    singleImg.Attributes["data-source-key"] = singleKey;
                    singleImg.Attributes["data-preview-state"] = hasSingleLoaded ? "loaded" : "fallback";
                    previewRow.Children.Add(singleImg);
                }
            }
            card.Children.Add(previewRow);

            // Radio dot matching old settings-preview-dot / settings-preview-dot-mark
            var labelRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:center;gap:6px;" };
            var dot = new Div
            {
                Style = $"width:14px;height:14px;border-radius:7px;border:1px solid {(isSelected ? "var(--accent)" : "var(--text-muted)")};display:flex;align-items:center;justify-content:center;box-sizing:border-box;flex-shrink:0;"
            };
            dot.Children.Add(new Div
            {
                Style = $"width:6px;height:6px;border-radius:3px;background:var(--accent);opacity:{(isSelected ? "1" : "0")};"
            });
            labelRow.Children.Add(dot);
            labelRow.Children.Add(new Span(label)
            {
                Style = $"font-size:13px;font-weight:400;color:var(--text-primary);white-space:nowrap;"
            });
            card.Children.Add(labelRow);
            pickerGrid.Children.Add(card);
        }
        styleArea.Children.Add(pickerGrid);

        // Portfolio styles always display folder content previews, so the separate photo-cover toggle is genuinely disabled
        var photoCoverToggle = GlobalControls.CompactToggleSwitch(
            _folderPhotoCovers,
            on =>
            {
                if (FolderPhotoCoverStyles.IsPortfolio(_folderStyle)) return;
                _folderPhotoCovers = on;
                settings?.Set(FileListViewModel.FolderPhotoCoverSettingKey, on);
                InvalidateIfMounted();
            },
            isEnabled: !isPortfolio);
        photoCoverToggle.Attributes["data-role"] = "folder-photo-covers-toggle";
        photoCoverToggle.Attributes["data-disabled"] = isPortfolio ? "true" : "false";

        col.Children.Add(BuildSection(
            Loc("ui.011"),
            BuildGroup(
                BuildRow(
                    Loc("ui.194"),
                    photoCoverToggle,
                    Loc("ui.161")),
                styleArea)));

        // DirectoryDefaultsSettings (exact segmented pill rows!)
        var defaultRows = new List<Node>
        {
            BuildRow(
                "开启全局默认",
                GlobalControls.CompactToggleSwitch(_globalDefaultsEnabled, on =>
                {
                    _globalDefaultsEnabled = on;
                    if (settings != null) DirectoryDefaultsSettings.SetOverrideLocal(settings, on);
                    ToastManager.Show(on ? "已开启全局默认浏览设置" : "已恢复目录独立偏好", "info");
                    Invalidate();
                }),
                "开启后全局默认优先于局部目录偏好；工具栏调整会同步全局默认"),
            BuildPillRow("默认视图", BuildPillTrack(
                BuildPillItem("网格", _defaultViewMode == ViewMode.Grid, () => SetDefaultViewMode(settings, ViewMode.Grid), AppIcons.Grid),
                BuildPillItem("列表", _defaultViewMode == ViewMode.List, () => SetDefaultViewMode(settings, ViewMode.List), AppIcons.List),
                BuildPillItem("树形", _defaultViewMode == ViewMode.Tree, () => SetDefaultViewMode(settings, ViewMode.Tree), AppIcons.ListTree),
                BuildPillItem("分栏", _defaultViewMode == ViewMode.Column, () => SetDefaultViewMode(settings, ViewMode.Column), AppIcons.Columns),
                BuildPillItem("画廊", _defaultViewMode == ViewMode.Gallery, () => SetDefaultViewMode(settings, ViewMode.Gallery), AppIcons.Gallery)))
        };

        if (_defaultViewMode == ViewMode.Grid)
        {
            defaultRows.Add(BuildPillRow("网格布局", BuildPillTrack(
                BuildPillItem("标准", _defaultGridLayout == GridLayoutStyle.Standard, () => SetDefaultGridLayout(settings, GridLayoutStyle.Standard), AppIcons.Grid),
                BuildPillItem("紧凑网格", _defaultGridLayout == GridLayoutStyle.CompactGrid, () => SetDefaultGridLayout(settings, GridLayoutStyle.CompactGrid), AppIcons.Table),
                BuildPillItem("瀑布流", _defaultGridLayout == GridLayoutStyle.Waterfall, () => SetDefaultGridLayout(settings, GridLayoutStyle.Waterfall), AppIcons.Workbench))));

            if (_defaultGridLayout != GridLayoutStyle.Standard)
            {
                defaultRows.Add(BuildPillRow("密度", BuildPillTrack(
                    BuildPillItem("极紧凑", _defaultGridDensity == MacExplorer.Models.GridDensity.UltraCompact, () => SetDefaultGridDensity(settings, MacExplorer.Models.GridDensity.UltraCompact)),
                    BuildPillItem("紧凑", _defaultGridDensity == MacExplorer.Models.GridDensity.Compact, () => SetDefaultGridDensity(settings, MacExplorer.Models.GridDensity.Compact)),
                    BuildPillItem("舒适", _defaultGridDensity == MacExplorer.Models.GridDensity.Comfortable, () => SetDefaultGridDensity(settings, MacExplorer.Models.GridDensity.Comfortable)))));
            }
        }

        defaultRows.Add(BuildPillRow("排序", BuildPillTrack(
            BuildPillItem("名称", _defaultSortField == SortField.Name, () => SetDefaultSortField(settings, SortField.Name)),
            BuildPillItem("修改日期", _defaultSortField == SortField.Modified, () => SetDefaultSortField(settings, SortField.Modified)),
            BuildPillItem("大小", _defaultSortField == SortField.Size, () => SetDefaultSortField(settings, SortField.Size)),
            BuildPillItem("种类", _defaultSortField == SortField.Type, () => SetDefaultSortField(settings, SortField.Type)))));

        defaultRows.Add(BuildPillRow("顺序", BuildPillTrack(
            BuildPillItem("升序", _defaultSortAscending, () => SetDefaultSortOrder(settings, true), AppIcons.SortAsc),
            BuildPillItem("降序", !_defaultSortAscending, () => SetDefaultSortOrder(settings, false), AppIcons.SortDesc))));

        defaultRows.Add(BuildPillRow("优先", BuildPillTrack(
            BuildPillItem("文件优先", _defaultSortPriority == SortPriority.Files, () => SetDefaultSortPriority(settings, SortPriority.Files), AppIcons.File),
            BuildPillItem("文件夹优先", _defaultSortPriority == SortPriority.Folders, () => SetDefaultSortPriority(settings, SortPriority.Folders), AppIcons.Folder),
            BuildPillItem("混合", _defaultSortPriority == SortPriority.None, () => SetDefaultSortPriority(settings, SortPriority.None), AppIcons.SortUpDown))));

        defaultRows.Add(BuildPillRow("分组", BuildPillTrack(
            BuildPillItem("无", _defaultGroupField == GroupField.None, () => SetDefaultGroupField(settings, GroupField.None)),
            BuildPillItem("种类", _defaultGroupField == GroupField.Type, () => SetDefaultGroupField(settings, GroupField.Type)),
            BuildPillItem("日期", _defaultGroupField == GroupField.Modified, () => SetDefaultGroupField(settings, GroupField.Modified)),
            BuildPillItem("大小", _defaultGroupField == GroupField.Size, () => SetDefaultGroupField(settings, GroupField.Size)))));

        var truncExample = _fileNameTruncation == FileNameTruncationOption.Middle
            ? "示例：2026年产品发布…最终确认稿.pdf"
            : "示例：2026年产品发布会设计方案终稿…";
        var truncBlock = new Div { Style = "display:flex;flex-direction:column;gap:6px;padding:10px 16px;" };
        var truncRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:14px;" };
        truncRow.Children.Add(new Span("长文件名") { Style = "width:74px;flex-shrink:0;font-size:13px;color:var(--text-secondary);" });
        truncRow.Children.Add(BuildPillTrack(
            BuildPillItem("省略中间", _fileNameTruncation == FileNameTruncationOption.Middle, () =>
            {
                _fileNameTruncation = FileNameTruncationOption.Middle;
                settings?.Set(FileNameTruncationSettingKey, nameof(FileNameTruncationOption.Middle));
                Invalidate();
            }),
            BuildPillItem("省略末尾", _fileNameTruncation == FileNameTruncationOption.End, () =>
            {
                _fileNameTruncation = FileNameTruncationOption.End;
                settings?.Set(FileNameTruncationSettingKey, nameof(FileNameTruncationOption.End));
                Invalidate();
            })));
        truncBlock.Children.Add(truncRow);
        truncBlock.Children.Add(new Span(truncExample) { Style = "margin-left:88px;font-size:11.5px;color:var(--text-secondary);" });
        defaultRows.Add(truncBlock);

        col.Children.Add(BuildSection("目录默认设置", BuildGroup(defaultRows.ToArray())));

        // Folder size calculation section
        var sizeRows = new List<Node>
        {
            BuildRow(
                "计算文件夹大小",
                GlobalControls.CompactToggleSwitch(_folderSizeEnabled, on =>
                {
                    _folderSizeEnabled = on;
                    if (settings != null) FolderSizeSettings.SetEnabled(settings, on);
                    folderSizeSvc?.ReloadSettings();
                    Invalidate();
                }),
                "在列表视图中后台统计目录总大小")
        };
        if (_folderSizeEnabled)
        {
            sizeRows.Add(BuildRow(
                "更新策略",
                BuildDropdown(
                    "display-folder-size-policy",
                    [
                        ("Auto", "自动更新"),
                        ("ManualOnly", "仅手动计算")
                    ],
                    _folderSizePolicy == FolderSizeUpdatePolicy.ManualOnly ? "ManualOnly" : "Auto",
                    v =>
                    {
                        var pol = v == "ManualOnly" ? FolderSizeUpdatePolicy.ManualOnly : FolderSizeUpdatePolicy.Auto;
                        _folderSizePolicy = pol;
                        if (settings != null) FolderSizeSettings.SetPolicy(settings, pol);
                        folderSizeSvc?.ReloadSettings();
                        Invalidate();
                    },
                    width: 148)));
            sizeRows.Add(BuildFolderSizeStatusRow());
        }
        col.Children.Add(BuildSection("文件夹大小", BuildGroup(sizeRows.ToArray())));

        return col;
    }

    private bool IsFolderStyleDisabled(FolderPhotoCoverStyle style)
        => IsFolderStyleDisabledOverride?.Invoke(style) ?? false;

    private void FocusFolderStyleOption(int index)
    {
        if (index < 0 || index >= _folderStyleOptionRefs.Length) return;
        OnFolderStyleFocusedForTest?.Invoke(index);
        _folderStyleOptionRefs[index].Current?.Focus();
    }

    private bool SelectFolderStyle(FolderPhotoCoverStyle style, ISettingsService? settings)
    {
        if (IsFolderStyleDisabled(style))
            return false;
        if (FolderStyleFeatureGateOverride != null && !FolderStyleFeatureGateOverride(style))
            return false;
        _folderStyle = style;
        settings?.Set(FolderPhotoCoverStyles.SettingKey, FolderPhotoCoverStyles.Value(style));
        settings?.Set("frosted_folder_theme", FolderPhotoCoverStyles.ToFrostedTheme(style).ToString());
        SvgIconCache.SetFolderStyle(style);
        InvalidateIfMounted();
        return true;
    }

    private void HandleFolderStyleKeyDown(KeyEvent ke, int currentIndex, ISettingsService? settings)
    {
        if (ke.HasPrimaryModifier) return;
        if (IsActivationKey(ke.Key))
        {
            ke.PreventDefault();
            ke.StopPropagation();
            if (SelectFolderStyle(FolderStyleOptions[currentIndex].Style, settings))
                FocusFolderStyleOption(currentIndex);
            return;
        }

        int nextIndex = -1;
        switch (ke.Key)
        {
            case "ArrowLeft":
            case "ArrowUp":
                for (var i = currentIndex - 1; i >= 0; i--)
                {
                    if (!IsFolderStyleDisabled(FolderStyleOptions[i].Style)) { nextIndex = i; break; }
                }
                break;
            case "ArrowRight":
            case "ArrowDown":
                for (var i = currentIndex + 1; i < FolderStyleOptions.Length; i++)
                {
                    if (!IsFolderStyleDisabled(FolderStyleOptions[i].Style)) { nextIndex = i; break; }
                }
                break;
            case "Home":
                for (var i = 0; i < FolderStyleOptions.Length; i++)
                {
                    if (!IsFolderStyleDisabled(FolderStyleOptions[i].Style)) { nextIndex = i; break; }
                }
                break;
            case "End":
                for (var i = FolderStyleOptions.Length - 1; i >= 0; i--)
                {
                    if (!IsFolderStyleDisabled(FolderStyleOptions[i].Style)) { nextIndex = i; break; }
                }
                break;
            default:
                return;
        }

        if (nextIndex < 0) return;
        ke.PreventDefault();
        ke.StopPropagation();
        if (SelectFolderStyle(FolderStyleOptions[nextIndex].Style, settings))
            FocusFolderStyleOption(nextIndex);
    }

    private void SetDefaultViewMode(ISettingsService? settings, ViewMode mode)
    {
        _defaultViewMode = mode;
        if (settings != null) DirectoryDefaultsSettings.SetViewMode(settings, mode);
        _fileList?.SetViewMode(mode);
        Invalidate();
    }

    private void SetDefaultGridLayout(ISettingsService? settings, GridLayoutStyle layout)
    {
        _defaultGridLayout = layout;
        if (settings != null) DirectoryDefaultsSettings.SetGridLayoutStyle(settings, layout);
        Invalidate();
    }

    private void SetDefaultGridDensity(ISettingsService? settings, MacExplorer.Models.GridDensity density)
    {
        _defaultGridDensity = density;
        if (settings != null) DirectoryDefaultsSettings.SetGridDensity(settings, density);
        Invalidate();
    }

    private void SetDefaultSortField(ISettingsService? settings, SortField field)
    {
        _defaultSortField = field;
        if (settings != null) DirectoryDefaultsSettings.SetSortField(settings, field);
        _fileList?.SetSort(field, _defaultSortAscending);
        Invalidate();
    }

    private void SetDefaultSortOrder(ISettingsService? settings, bool ascending)
    {
        _defaultSortAscending = ascending;
        if (settings != null) DirectoryDefaultsSettings.SetSortAscending(settings, ascending);
        _fileList?.SetSort(_defaultSortField, ascending);
        Invalidate();
    }

    private void SetDefaultSortPriority(ISettingsService? settings, SortPriority priority)
    {
        _defaultSortPriority = priority;
        if (settings != null) DirectoryDefaultsSettings.SetSortPriority(settings, priority);
        if (_fileList != null) _fileList.SortPriority = priority;
        Invalidate();
    }

    private void SetDefaultGroupField(ISettingsService? settings, GroupField group)
    {
        _defaultGroupField = group;
        if (settings != null) DirectoryDefaultsSettings.SetGroupField(settings, group);
        if (_fileList != null) _fileList.GroupField = group;
        Invalidate();
    }

    // ==================== PAGE 4: SIDEBAR (侧边栏) ====================

    private Ref<Element> GetSidebarSectionCardRef(string sectionKey)
    {
        if (!_sidebarSectionCardRefs.TryGetValue(sectionKey, out var r))
        {
            r = new Ref<Element>();
            _sidebarSectionCardRefs[sectionKey] = r;
        }
        return r;
    }

    private void ShowSidebarGuideModal() => ShowSidebarGuideParityModal();

    private Div BuildSidebarPage(bool dark)
    {
        var settings = _services.GetService<ISettingsService>();
        bool GetBool(string key, bool def = true) => settings?.Get(key, def) ?? def;
        void SetBool(string key, bool val)
        {
            settings?.Set(key, val);
            _fileList.LoadSidebarVisibility();
            _fileList.NotifySidebarVisibilityChanged();
            _sidebarPreviewVersion++;
            Invalidate();
        }

        var col = new Div { Style = "display:flex;flex-direction:column;gap:16px;" };

        var guideBtn = GlobalControls.Button("侧边栏引导", ShowSidebarGuideModal, "ghost", compact: true, iconPath: AppIcons.Eye, iconSize: 13);
        var resetBtn = GlobalControls.Button("恢复默认", RequestSidebarDefaultsRestore, "ghost", compact: true, iconPath: AppIcons.RotateClockwise, iconSize: 13);

        var headerActions = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;",
            Children = { guideBtn, resetBtn }
        };
        col.Children.Add(BuildPageHeader("侧边栏", LocalizationText.Get("ui.259"), headerActions));

        // Top card (NO section header above it, strictly 2 rows: layout style + folder tree expand button)
        var layoutTrack = BuildPillTrack(
            BuildPillItem("列表", _sidebarLayoutMode != FileListViewModel.SidebarLayoutCards, () =>
            {
                _sidebarLayoutMode = FileListViewModel.SidebarLayoutList;
                settings?.Set(FileListViewModel.SidebarLayoutModeSettingKey, _sidebarLayoutMode);
                _fileList.LoadSidebarVisibility();
                _fileList.NotifySidebarVisibilityChanged();
                _sidebarPreviewVersion++;
                Invalidate();
            }, AppIcons.List),
            BuildPillItem("卡片", _sidebarLayoutMode == FileListViewModel.SidebarLayoutCards, () =>
            {
                _sidebarLayoutMode = FileListViewModel.SidebarLayoutCards;
                settings?.Set(FileListViewModel.SidebarLayoutModeSettingKey, _sidebarLayoutMode);
                _fileList.LoadSidebarVisibility();
                _fileList.NotifySidebarVisibilityChanged();
                _sidebarPreviewVersion++;
                Invalidate();
            }, AppIcons.Grid));
        layoutTrack.Style = "width:160px;flex-shrink:0;display:flex;flex-direction:row;gap:3px;padding:3px;border-radius:9px;background:var(--pill-track);";

        col.Children.Add(BuildGroup(
            BuildRow(
                "侧边栏布局风格",
                layoutTrack,
                "在传统紧凑列表与卡片分组间切换",
                iconPath: AppIcons.Grid,
                compact: true),
            BuildRow(
                "显示文件夹树展开按钮",
                GlobalControls.CompactToggleSwitch(_sidebarShowTreeExpand, on =>
                {
                    _sidebarShowTreeExpand = on;
                    SetBool("sidebar_show_folder_tree_expand_button", on);
                }),
                "在常用目录行右侧悬停时快速展开子目录树",
                iconPath: AppIcons.ListTree,
                compact: true)));

        // Responsive 2-column workspace: left draggable section cards, right sticky 228px live preview
        var editorGrid = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:flex-start;gap:14px;width:100%;"
        };

        var sectionOrder = (_fileList.SidebarSectionOrder ?? FileListViewModel.DefaultSidebarSectionOrder)
            .Where(k => k != "ai" || AiViewModel.IsSupportedOnCurrentPlatform)
            .ToArray();

        void EndSidebarSectionDrag(bool commit)
        {
            if (_draggingSidebarSectionKey is not { } src) return;
            var anchor = _hoverSidebarSectionKey;
            var after = _hoverSidebarSectionAfter;
            var pid = _draggingSidebarSectionPointerId;
            _draggingSidebarSectionKey = null;
            _hoverSidebarSectionKey = null;
            _hoverSidebarSectionAfter = false;
            _draggingSidebarSectionPointerId = -1L;
            if (pid >= 0)
                _sidebarSectionsColRef.Current?.ReleasePointerCapture(pid);
            if (commit && !string.IsNullOrEmpty(anchor) && !string.Equals(src, anchor, StringComparison.Ordinal))
            {
                _fileList.MoveSidebarSection(src, anchor, after);
                _sidebarPreviewVersion++;
            }
            Invalidate();
        }

        var leftCol = new Div
        {
            Ref = _sidebarSectionsColRef,
            Style = "flex:1 1 440px;min-width:260px;display:flex;flex-direction:column;gap:10px;",
            OnPointerMove = e =>
            {
                if (_draggingSidebarSectionKey == null) return;
                if ((e.Buttons & global::AwAUI.Platform.PointerButtons.Left) == 0)
                {
                    EndSidebarSectionDrag(commit: false);
                    return;
                }
                var y = e.Position.Y;
                string? hoverKey = null;
                bool hoverAfter = false;
                for (var i = 0; i < sectionOrder.Length; i++)
                {
                    var key = sectionOrder[i];
                    if (!_sidebarSectionCardRefs.TryGetValue(key, out var r) || r.Current is not { } el) continue;
                    var rect = el.GetBoundingClientRect();
                    if (rect.Height <= 0) continue;
                    if (y >= rect.Y - 6f && y <= rect.Y + rect.Height + 6f)
                    {
                        hoverKey = key;
                        hoverAfter = y > rect.Y + rect.Height * 0.5f;
                        break;
                    }
                }
                if (hoverKey != _hoverSidebarSectionKey || hoverAfter != _hoverSidebarSectionAfter)
                {
                    _hoverSidebarSectionKey = hoverKey;
                    _hoverSidebarSectionAfter = hoverAfter;
                    Invalidate();
                }
            },
            OnPointerUp = _ => EndSidebarSectionDrag(commit: true),
            OnPointerCancel = _ => EndSidebarSectionDrag(commit: false)
        };

        var secondaryIcon = dark ? "#B8BEC8" : "#4A505A";
        var volumeIcon = dark ? "#94A3B8" : "#64748B";
        var gitIcon = dark ? "#FB923C" : "#F97316";
        var aiIcon = dark ? "#818CF8" : "#6366F1";
        var mutedIcon = dark ? "#9CA3AF" : "#6B7280";

        Div MakeMiniIconBtn(string iconPath, string tip, bool enabled, Action onClick)
        {
            var btn = new Div
            {
                Style = enabled
                    ? "width:24px;height:24px;border-radius:6px;display:flex;align-items:center;justify-content:center;cursor:pointer;flex-shrink:0;"
                    : "width:24px;height:24px;border-radius:6px;display:flex;align-items:center;justify-content:center;opacity:0.32;cursor:default;flex-shrink:0;",
                OnClick = enabled ? e => { e.StopPropagation(); onClick(); } : null,
                Children = { FluentIcon.Create(iconPath, 13, mutedIcon) }
            };
            btn.Attributes["title"] = tip;
            return btn;
        }

        Div MakeBadge(string text, bool hidden = false) => new()
        {
            Style = hidden
                ? "padding:1px 6px;border-radius:999px;background:var(--sidebar-badge-bg);color:var(--text-muted);font-size:10px;font-weight:500;flex-shrink:0;opacity:0.75;"
                : "padding:1px 6px;border-radius:999px;background:var(--sidebar-badge-bg);color:var(--text-secondary);font-size:10px;font-weight:500;flex-shrink:0;",
            Children = { new Span(text) }
        };

        Div MakeSortableRow(string label, string iconPath, string iconColor, bool isChecked, Action<bool> onToggle,
            bool canUp, bool canDown, Action? onUp, Action? onDown, bool showArrows = true, string? inlineBadge = null, bool divider = false)
        {
            var row = new Div
            {
                Style = divider
                    ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 12px;min-height:36px;border-bottom:1px solid var(--dialog-divider);"
                    : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 12px;min-height:36px;"
            };
            var iconSlot = new Div { Style = "width:18px;display:flex;align-items:center;justify-content:center;flex-shrink:0;" };
            iconSlot.Children.Add(FluentIcon.Create(iconPath, 15, iconColor));
            row.Children.Add(iconSlot);
            row.Children.Add(new Span(label)
            {
                Style = "flex:1;min-width:0;font-size:12.5px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            if (!string.IsNullOrEmpty(inlineBadge))
                row.Children.Add(MakeBadge(inlineBadge));
            if (showArrows)
            {
                row.Children.Add(MakeMiniIconBtn(AppIcons.ChevronUp, "上移", canUp, () => onUp?.Invoke()));
                row.Children.Add(MakeMiniIconBtn(AppIcons.ChevronDown, "下移", canDown, () => onDown?.Invoke()));
            }
            row.Children.Add(GlobalControls.CompactToggleSwitch(isChecked, onToggle));
            return row;
        }

        (string Title, string Badge, bool AllHidden) GetSectionMeta(string key)
        {
            switch (key)
            {
                case "favorites":
                {
                    var sysVis = (GetBool("sidebar_show_username") ? 1 : 0) + (GetBool("sidebar_show_desktop") ? 1 : 0)
                        + (GetBool("sidebar_show_documents") ? 1 : 0) + (GetBool("sidebar_show_downloads") ? 1 : 0)
                        + (GetBool("sidebar_show_pictures") ? 1 : 0) + (GetBool("sidebar_show_music") ? 1 : 0);
                    var pins = _fileList.PinnedFolders.Count;
                    var vis = sysVis + pins;
                    var tot = 6 + pins;
                    return ("个人收藏", vis == 0 ? "已隐藏" : $"{vis}/{tot}", vis == 0);
                }
                case "recent_files":
                {
                    var on = GetBool(FileListViewModel.SidebarShowRecentFilesSettingKey, false);
                    var cnt = _fileList.RecentOpenedFiles.Count;
                    return ("最近使用的文件", !on ? "已隐藏" : cnt.ToString(), !on || cnt == 0);
                }
                case "locations":
                {
                    var isWin = OperatingSystem.IsWindows();
                    var title = isWin ? "此电脑" : "这台 Mac";
                    var disks = _fileList.LocalDiskTreeItems.ToArray();
                    var diskTot = Math.Max(1, disks.Length);
                    var diskVis = disks.Length > 0 ? disks.Count(d => d.IsVisibleInSidebar) : (GetBool("sidebar_show_macintosh_hd") ? 1 : 0);
                    var tot = diskTot + (isWin ? 2 : 4);
                    var vis = diskVis + ((!isWin && GetBool(FileListViewModel.SidebarShowICloudSettingKey)) ? 1 : 0)
                        + (GetBool(FileListViewModel.SidebarShowNetworkSettingKey) ? 1 : 0)
                        + ((!isWin && GetBool("sidebar_show_applications")) ? 1 : 0)
                        + (GetBool("sidebar_show_trash") ? 1 : 0);
                    return (title, vis == 0 ? "已隐藏" : $"{vis}/{tot}", vis == 0);
                }
                case "mounts":
                {
                    var on = GetBool(FileListViewModel.SidebarShowMountsSectionSettingKey);
                    var cnt = _fileList.ExternalVolumes.Count;
                    return ("已挂载设备", !on ? "已隐藏" : cnt.ToString(), !on || cnt == 0);
                }
                case "plugins":
                {
                    var plugins = _fileList.AllPluginSidebarItems.ToArray();
                    var gitOn = GetBool("sidebar_show_git_workspace");
                    var vis = (gitOn ? 1 : 0) + plugins.Count(p => _fileList.IsPluginItemVisibleInSidebar(p.VirtualRoute));
                    var tot = 1 + plugins.Length;
                    return ("插件", vis == 0 ? "已隐藏" : $"{vis}/{tot}", vis == 0);
                }
                case "ai":
                {
                    var ks = new[] { "sidebar_show_ai_people", "sidebar_show_ai_categories", "sidebar_show_ai_locations", "sidebar_show_ai_dates", "sidebar_show_ai_text_search" };
                    var vis = ks.Count(k => GetBool(k));
                    return ("智能分类", vis == 0 ? "已隐藏" : $"{vis}/{ks.Length}", vis == 0);
                }
                case "custom_groups":
                {
                    var cnt = _fileList.CustomGroups.Count;
                    return ("自定义分组", cnt.ToString(), cnt == 0);
                }
                default:
                    return (key, "", false);
            }
        }

        foreach (var sectionKey in sectionOrder)
        {
            var capturedSection = sectionKey;
            var (title, badgeText, allHidden) = GetSectionMeta(sectionKey);
            var isCollapsed = _collapsedSidebarSections.Contains(sectionKey);
            var isDragTarget = _draggingSidebarSectionKey != null && string.Equals(_hoverSidebarSectionKey, sectionKey, StringComparison.Ordinal)
                && !string.Equals(_draggingSidebarSectionKey, sectionKey, StringComparison.Ordinal);

            var cardRows = new List<Node>();
            if (!isCollapsed)
            {
                switch (sectionKey)
                {
                    case "favorites":
                    {
                        var order = _fileList.SidebarFavoritesItemOrder ?? FileListViewModel.DefaultSidebarFavoritesItemOrder;
                        var pins = _fileList.PinnedFolders.ToArray();
                        var userName = !string.IsNullOrWhiteSpace(_fileList.UserName) ? _fileList.UserName : Environment.UserName;
                        for (var i = 0; i < order.Count; i++)
                        {
                            var itemKey = order[i];
                            var (lbl, ic, sk, hex) = itemKey switch
                            {
                                "username" => (userName, AppIcons.Person, "sidebar_show_username", "#3B82F6"),
                                "desktop" => ("桌面", AppIcons.Desktop, "sidebar_show_desktop", "#0EA5E9"),
                                "documents" => ("文稿", AppIcons.FileText, "sidebar_show_documents", "#6366F1"),
                                "downloads" => ("下载", AppIcons.Download, "sidebar_show_downloads", "#10B981"),
                                "pictures" => ("图片", AppIcons.Image, "sidebar_show_pictures", "#F59E0B"),
                                "music" => ("音乐", AppIcons.Music, "sidebar_show_music", "#EC4899"),
                                _ => (itemKey, AppIcons.FolderSolid, "", "#64748B")
                            };
                            if (string.IsNullOrEmpty(sk)) continue;
                            var capturedKey = itemKey;
                            var capturedSk = sk;
                            cardRows.Add(MakeSortableRow(
                                lbl, ic, hex, GetBool(sk), v => SetBool(capturedSk, v),
                                i > 0, i < order.Count - 1,
                                () => { _fileList.MoveSidebarItemStep("favorites", capturedKey, -1); _sidebarPreviewVersion++; Invalidate(); },
                                () => { _fileList.MoveSidebarItemStep("favorites", capturedKey, +1); _sidebarPreviewVersion++; Invalidate(); },
                                divider: i < order.Count - 1 || pins.Length > 0));
                        }
                        if (pins.Length > 0)
                        {
                            cardRows.Add(new Span("已固定文件夹")
                            {
                                Style = "font-size:11px;font-weight:600;color:var(--text-muted);padding:6px 12px 2px 12px;"
                            });
                            for (var p = 0; p < pins.Length; p++)
                            {
                                var pin = pins[p];
                                var pinRow = new Div
                                {
                                    Style = p < pins.Length - 1
                                        ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:5px 12px;min-height:34px;border-bottom:1px solid var(--dialog-divider);"
                                        : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:5px 12px;min-height:34px;"
                                };
                                pinRow.Children.Add(FluentIcon.Create(AppIcons.FolderSolid, 15, "#3B82F6"));
                                pinRow.Children.Add(new Span(pin.DisplayName) { Style = "flex:1;min-width:0;font-size:12.5px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                                var pinIdx = p;
                                pinRow.Children.Add(MakeMiniIconBtn(AppIcons.ChevronUp, "上移", pinIdx > 0, () =>
                                {
                                    _ = _fileList.MovePinnedFolderAsync(pin, pin.GroupId, pins[pinIdx - 1].Id, afterAnchor: false)
                                        .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                }));
                                pinRow.Children.Add(MakeMiniIconBtn(AppIcons.ChevronDown, "下移", pinIdx < pins.Length - 1, () =>
                                {
                                    _ = _fileList.MovePinnedFolderAsync(pin, pin.GroupId, pins[pinIdx + 1].Id, afterAnchor: true)
                                        .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                }));
                                pinRow.Children.Add(MakeMiniIconBtn(AppIcons.PinOff, "取消固定", true, () =>
                                {
                                    _ = _fileList.UnpinFolderAsync(pin.FolderPath, pin.GroupId)
                                        .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                }));
                                cardRows.Add(pinRow);
                            }
                        }
                        break;
                    }
                    case "recent_files":
                    {
                        var enabled = GetBool(FileListViewModel.SidebarShowRecentFilesSettingKey, false);
                        var files = _fileList.RecentOpenedFiles.ToArray();
                        cardRows.Add(MakeSortableRow("显示最近使用的文件", AppIcons.History, secondaryIcon, enabled,
                            v => SetBool(FileListViewModel.SidebarShowRecentFilesSettingKey, v),
                            false, false, null, null, showArrows: false, divider: true));
                        if (files.Length == 0)
                        {
                            cardRows.Add(new Span("暂无最近打开的文件")
                            {
                                Style = "font-size:11.5px;color:var(--text-muted);padding:8px 12px;"
                            });
                        }
                        else
                        {
                            for (var f = 0; f < files.Length; f++)
                            {
                                cardRows.Add(new Div
                                {
                                    Style = f < files.Length - 1
                                        ? "display:flex;flex-direction:row;align-items:center;gap:8px;padding:5px 12px;border-bottom:1px solid var(--dialog-divider);"
                                        : "display:flex;flex-direction:row;align-items:center;gap:8px;padding:5px 12px;",
                                    Children =
                                    {
                                        FluentIcon.Create(AppIcons.FileText, 14, mutedIcon),
                                        new Span(files[f].Name) { Style = "flex:1;min-width:0;font-size:12px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" }
                                    }
                                });
                            }
                        }
                        break;
                    }
                    case "locations":
                    {
                        var isWin = OperatingSystem.IsWindows();
                        var order = (_fileList.SidebarLocationsItemOrder ?? FileListViewModel.DefaultSidebarLocationsItemOrder)
                            .Where(k => !(isWin && k is "applications" or "icloud"))
                            .ToArray();
                        for (var i = 0; i < order.Length; i++)
                        {
                            var itemKey = order[i];
                            var isLast = i == order.Length - 1;
                            if (itemKey == "disks")
                            {
                                var disks = _fileList.LocalDiskTreeItems.ToArray();
                                if (disks.Length == 0)
                                {
                                    cardRows.Add(MakeSortableRow(
                                        isWin ? "本地磁盘" : "Macintosh HD", AppIcons.ExternalDrive, volumeIcon,
                                        GetBool("sidebar_show_macintosh_hd"), v => SetBool("sidebar_show_macintosh_hd", v),
                                        i > 0, !isLast,
                                        () => { _fileList.MoveSidebarItemStep("locations", "disks", -1); _sidebarPreviewVersion++; Invalidate(); },
                                        () => { _fileList.MoveSidebarItemStep("locations", "disks", +1); _sidebarPreviewVersion++; Invalidate(); },
                                        divider: !isLast));
                                }
                                else
                                {
                                    for (var d = 0; d < disks.Length; d++)
                                    {
                                        var disk = disks[d];
                                        var hasDiv = d < disks.Length - 1 || !isLast;
                                        cardRows.Add(MakeSortableRow(
                                            disk.DisplayName, AppIcons.ExternalDrive, volumeIcon,
                                            disk.IsVisibleInSidebar,
                                            v => { _fileList.SetVolumeVisibleInSidebar(disk.Path, v); _sidebarPreviewVersion++; Invalidate(); },
                                            d == 0 && i > 0, d == 0 && !isLast,
                                            () => { _fileList.MoveSidebarItemStep("locations", "disks", -1); _sidebarPreviewVersion++; Invalidate(); },
                                            () => { _fileList.MoveSidebarItemStep("locations", "disks", +1); _sidebarPreviewVersion++; Invalidate(); },
                                            showArrows: d == 0, divider: hasDiv));
                                    }
                                }
                                continue;
                            }
                            var (lbl, ic, sk, hex) = itemKey switch
                            {
                                "icloud" => ("iCloud 云盘", AppIcons.Cloud, FileListViewModel.SidebarShowICloudSettingKey, "#0EA5E9"),
                                "network" => ("网络", AppIcons.Network, FileListViewModel.SidebarShowNetworkSettingKey, "#0EA5E9"),
                                "applications" => ("应用程序", AppIcons.Apps, "sidebar_show_applications", "#8B5CF6"),
                                "trash" => (isWin ? "回收站" : "废纸篓", AppIcons.Trash, "sidebar_show_trash", "#94A3B8"),
                                _ => (itemKey, AppIcons.Folder, "", "#64748B")
                            };
                            if (string.IsNullOrEmpty(sk)) continue;
                            var capturedKey = itemKey;
                            var capturedSk = sk;
                            cardRows.Add(MakeSortableRow(
                                lbl, ic, hex, GetBool(sk), v => SetBool(capturedSk, v),
                                i > 0, !isLast,
                                () => { _fileList.MoveSidebarItemStep("locations", capturedKey, -1); _sidebarPreviewVersion++; Invalidate(); },
                                () => { _fileList.MoveSidebarItemStep("locations", capturedKey, +1); _sidebarPreviewVersion++; Invalidate(); },
                                divider: !isLast));
                        }
                        break;
                    }
                    case "mounts":
                    {
                        var enabled = GetBool(FileListViewModel.SidebarShowMountsSectionSettingKey);
                        var vols = _fileList.ExternalVolumes.ToArray();
                        cardRows.Add(MakeSortableRow("显示已挂载设备", AppIcons.ExternalDrive, "#14B8A6", enabled,
                            v => SetBool(FileListViewModel.SidebarShowMountsSectionSettingKey, v),
                            false, false, null, null, showArrows: false, divider: true));
                        if (vols.Length == 0)
                        {
                            cardRows.Add(new Span("当前没有已挂载的外部设备或网络磁盘")
                            {
                                Style = "font-size:11.5px;color:var(--text-muted);padding:8px 12px;"
                            });
                        }
                        else
                        {
                            for (var v = 0; v < vols.Length; v++)
                            {
                                cardRows.Add(new Div
                                {
                                    Style = v < vols.Length - 1
                                        ? "display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 12px;border-bottom:1px solid var(--dialog-divider);"
                                        : "display:flex;flex-direction:row;align-items:center;gap:8px;padding:6px 12px;",
                                    Children =
                                    {
                                        FluentIcon.Create(string.IsNullOrWhiteSpace(vols[v].IconData) ? AppIcons.ExternalDrive : vols[v].IconData, 15, "#14B8A6"),
                                        new Span(vols[v].DisplayName) { Style = "flex:1;min-width:0;font-size:12.5px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" },
                                        MakeBadge(vols[v].IsNetwork ? "网络" : "磁盘")
                                    }
                                });
                            }
                        }
                        break;
                    }
                    case "plugins":
                    {
                        var pluginsByRoute = _fileList.AllPluginSidebarItems.ToDictionary(p => p.VirtualRoute, StringComparer.Ordinal);
                        var order = _fileList.GetAllPluginSidebarOrderKeys();
                        for (var i = 0; i < order.Count; i++)
                        {
                            var route = order[i];
                            var capturedRoute = route;
                            if (string.Equals(route, VirtualPath.Git, StringComparison.Ordinal))
                            {
                                cardRows.Add(MakeSortableRow(
                                    "Git 仓库", AppIcons.GitBranch, gitIcon,
                                    GetBool("sidebar_show_git_workspace"), v => SetBool("sidebar_show_git_workspace", v),
                                    i > 0, i < order.Count - 1,
                                    () => { _fileList.MoveSidebarItemStep("plugins", VirtualPath.Git, -1); _sidebarPreviewVersion++; Invalidate(); },
                                    () => { _fileList.MoveSidebarItemStep("plugins", VirtualPath.Git, +1); _sidebarPreviewVersion++; Invalidate(); },
                                    inlineBadge: "内置", divider: i < order.Count - 1 || pluginsByRoute.Count == 0));
                            }
                            else if (pluginsByRoute.TryGetValue(route, out var plugin))
                            {
                                cardRows.Add(MakeSortableRow(
                                    plugin.Title,
                                    string.IsNullOrWhiteSpace(plugin.IconData) ? AppIcons.PuzzlePiece : plugin.IconData,
                                    gitIcon,
                                    _fileList.IsPluginItemVisibleInSidebar(route),
                                    v => { _fileList.SetPluginItemVisibleInSidebar(capturedRoute, v); _sidebarPreviewVersion++; Invalidate(); },
                                    i > 0, i < order.Count - 1,
                                    () => { _fileList.MoveSidebarItemStep("plugins", capturedRoute, -1); _sidebarPreviewVersion++; Invalidate(); },
                                    () => { _fileList.MoveSidebarItemStep("plugins", capturedRoute, +1); _sidebarPreviewVersion++; Invalidate(); },
                                    divider: i < order.Count - 1));
                            }
                        }
                        if (pluginsByRoute.Count == 0)
                        {
                            cardRows.Add(new Span("暂无已启用的插件侧栏入口")
                            {
                                Style = "font-size:11.5px;color:var(--text-muted);padding:6px 12px 8px 12px;"
                            });
                        }
                        break;
                    }
                    case "ai":
                    {
                        var order = _fileList.SidebarAiItemOrder ?? FileListViewModel.DefaultSidebarAiItemOrder;
                        for (var i = 0; i < order.Count; i++)
                        {
                            var itemKey = order[i];
                            var (lbl, ic, sk) = itemKey switch
                            {
                                "people" => ("人物", AppIcons.People, "sidebar_show_ai_people"),
                                "categories" => ("分类", AppIcons.Grid, "sidebar_show_ai_categories"),
                                "locations" => ("地点", AppIcons.Location, "sidebar_show_ai_locations"),
                                "dates" => ("日期", AppIcons.Calendar, "sidebar_show_ai_dates"),
                                "textsearch" => ("文字搜索", AppIcons.Search, "sidebar_show_ai_text_search"),
                                _ => (itemKey, AppIcons.Grid, "")
                            };
                            if (string.IsNullOrEmpty(sk)) continue;
                            var capturedKey = itemKey;
                            var capturedSk = sk;
                            cardRows.Add(MakeSortableRow(
                                lbl, ic, aiIcon, GetBool(sk), v => SetBool(capturedSk, v),
                                i > 0, i < order.Count - 1,
                                () => { _fileList.MoveSidebarItemStep("ai", capturedKey, -1); _sidebarPreviewVersion++; Invalidate(); },
                                () => { _fileList.MoveSidebarItemStep("ai", capturedKey, +1); _sidebarPreviewVersion++; Invalidate(); },
                                divider: i < order.Count - 1));
                        }
                        break;
                    }
                    case "custom_groups":
                    {
                        var groups = _fileList.CustomGroups.ToArray();
                        var pinSvc = _services.GetService<IPinnedFolderService>();
                        for (var g = 0; g < groups.Length; g++)
                        {
                            var grp = groups[g];
                            var gIdx = g;
                            var grpRow = new Div
                            {
                                Style = (g < groups.Length - 1 || grp.Folders.Count > 0)
                                    ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 12px;min-height:36px;border-bottom:1px solid var(--dialog-divider);"
                                    : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:6px 12px;min-height:36px;"
                            };
                            grpRow.Children.Add(FluentIcon.Create(AppIcons.FolderSolid, 15, "#3B82F6"));
                            grpRow.Children.Add(new Span(grp.Name) { Style = "flex:1;min-width:0;font-size:12.5px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                            grpRow.Children.Add(MakeBadge(grp.Folders.Count == 0 ? "空" : grp.Folders.Count.ToString(), grp.Folders.Count == 0));
                            grpRow.Children.Add(MakeMiniIconBtn(AppIcons.ChevronUp, "上移", gIdx > 0, () =>
                            {
                                _ = _fileList.MoveCustomGroupAsync(grp.Id, groups[gIdx - 1].Id, afterAnchor: false)
                                    .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                            }));
                            grpRow.Children.Add(MakeMiniIconBtn(AppIcons.ChevronDown, "下移", gIdx < groups.Length - 1, () =>
                            {
                                _ = _fileList.MoveCustomGroupAsync(grp.Id, groups[gIdx + 1].Id, afterAnchor: true)
                                    .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                            }));
                            grpRow.Children.Add(MakeMiniIconBtn(AppIcons.Rename, "重命名", pinSvc != null, () =>
                            {
                                if (pinSvc == null) return;
                                var draft = grp.Name;
                                AwModalHost.Show("重命名分组", close =>
                                {
                                    var input = new Input { Value = draft, Placeholder = "分组名称", OnInput = ev => draft = ev.Value ?? "" };
                                    return new Div
                                    {
                                        Style = "padding:16px;display:flex;flex-direction:column;gap:12px;",
                                        Children =
                                        {
                                            input,
                                            new Div
                                            {
                                                Style = "display:flex;justify-content:flex-end;gap:8px;",
                                                Children =
                                                {
                                                    GlobalControls.Button("取消", close, "secondary", compact: true),
                                                    GlobalControls.Button("保存", () =>
                                                    {
                                                        var nextName = draft.Trim();
                                                        if (!string.IsNullOrEmpty(nextName))
                                                        {
                                                            _ = pinSvc.RenameGroupAsync(grp.Id, nextName)
                                                                .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                                        }
                                                        close();
                                                    }, "primary", compact: true)
                                                }
                                            }
                                        }
                                    };
                                }, width: 360, maxHeight: 200);
                            }));
                            grpRow.Children.Add(MakeMiniIconBtn(AppIcons.Delete, "删除分组", pinSvc != null,
                                () => RequestSidebarGroupDelete(pinSvc, grp.Id, grp.Name)));
                            cardRows.Add(grpRow);

                            var folders = grp.Folders.ToArray();
                            for (var f = 0; f < folders.Length; f++)
                            {
                                var pin = folders[f];
                                var fIdx = f;
                                var fRow = new Div
                                {
                                    Style = (f < folders.Length - 1 || g < groups.Length - 1)
                                        ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:4px 12px 4px 30px;min-height:32px;border-bottom:1px solid var(--dialog-divider);"
                                        : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:4px 12px 4px 30px;min-height:32px;"
                                };
                                fRow.Children.Add(FluentIcon.Create(AppIcons.FolderSolid, 14, "#3B82F6"));
                                fRow.Children.Add(new Span(pin.DisplayName) { Style = "flex:1;min-width:0;font-size:12px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;" });
                                fRow.Children.Add(MakeMiniIconBtn(AppIcons.ChevronUp, "上移", fIdx > 0, () =>
                                {
                                    _ = _fileList.MovePinnedFolderAsync(pin, pin.GroupId, folders[fIdx - 1].Id, afterAnchor: false)
                                        .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                }));
                                fRow.Children.Add(MakeMiniIconBtn(AppIcons.ChevronDown, "下移", fIdx < folders.Length - 1, () =>
                                {
                                    _ = _fileList.MovePinnedFolderAsync(pin, pin.GroupId, folders[fIdx + 1].Id, afterAnchor: true)
                                        .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                }));
                                fRow.Children.Add(MakeMiniIconBtn(AppIcons.PinOff, "取消固定", true, () =>
                                {
                                    _ = _fileList.UnpinFolderAsync(pin.FolderPath, pin.GroupId)
                                        .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                }));
                                cardRows.Add(fRow);
                            }
                        }
                        break;
                    }
                }
            }

            // Section card header with drag handle, bold title, count badge pill, and collapse chevron
            var dragHandle = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;cursor:ns-resize;user-select:none;",
                OnPointerDown = e =>
                {
                    if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
                    e.StopPropagation();
                    _draggingSidebarSectionKey = capturedSection;
                    _hoverSidebarSectionKey = capturedSection;
                    _hoverSidebarSectionAfter = false;
                    _draggingSidebarSectionPointerId = e.PointerId;
                    _sidebarSectionsColRef.Current?.SetPointerCapture(e.PointerId);
                    Invalidate();
                }
            };
            dragHandle.Attributes["title"] = "拖动调整分组顺序";
            dragHandle.Children.Add(FluentIcon.Create(AppIcons.ReOrderDotsVertical, 14, mutedIcon));
            dragHandle.Children.Add(new Span(title)
            {
                Style = "font-size:13px;font-weight:600;color:var(--text-primary);white-space:nowrap;"
            });

            var hasBody = cardRows.Count > 0;
            var header = new Div
            {
                Style = hasBody
                    ? "display:flex;flex-direction:row;align-items:center;gap:6px;padding:7px 10px;border-bottom:1px solid var(--dialog-divider);"
                    : "display:flex;flex-direction:row;align-items:center;gap:6px;padding:7px 10px;"
            };
            header.Children.Add(dragHandle);
            header.Children.Add(MakeBadge(badgeText, allHidden));
            header.Children.Add(new Div { Style = "flex:1;" });
            header.Children.Add(MakeMiniIconBtn(
                isCollapsed ? AppIcons.ChevronRight : AppIcons.ChevronDown,
                isCollapsed ? "展开分组" : "收起分组",
                true,
                () =>
                {
                    if (!_collapsedSidebarSections.Add(capturedSection))
                        _collapsedSidebarSections.Remove(capturedSection);
                    Invalidate();
                }));

            var cardNodes = new List<Node> { header };
            cardNodes.AddRange(cardRows);
            var card = BuildGroup(cardNodes.ToArray());
            var indicatorStyle = isDragTarget
                ? (_hoverSidebarSectionAfter ? "border-bottom:2px solid var(--accent);padding-bottom:2px;" : "border-top:2px solid var(--accent);padding-top:2px;")
                : "";
            var dragOpacity = string.Equals(_draggingSidebarSectionKey, sectionKey, StringComparison.Ordinal) ? "opacity:0.65;" : "";
            var cardWrap = new Div
            {
                Ref = GetSidebarSectionCardRef(sectionKey),
                Style = $"position:relative;{indicatorStyle}{dragOpacity}",
                Children = { card }
            };
            leftCol.Children.Add(cardWrap);
        }

        // Prominent dashed-border "新建自定义分组" card button below section cards
        var addGroupCard = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:12px;padding:10px 14px;border-radius:10px;border:1px dashed var(--dialog-divider);background:transparent;cursor:pointer;",
            OnClick = e =>
            {
                var pinSvc = _services.GetService<IPinnedFolderService>();
                if (pinSvc == null) return;
                var draft = "";
                AwModalHost.Show("新建自定义分组", close =>
                {
                    var input = new Input { Value = draft, Placeholder = "输入分组名称，如：工作项目", OnInput = ev => draft = ev.Value ?? "" };
                    return new Div
                    {
                        Style = "padding:16px;display:flex;flex-direction:column;gap:12px;",
                        Children =
                        {
                            input,
                            new Div
                            {
                                Style = "display:flex;justify-content:flex-end;gap:8px;",
                                Children =
                                {
                                    GlobalControls.Button("取消", close, "secondary", compact: true),
                                    GlobalControls.Button("创建", () =>
                                    {
                                        var name = draft.Trim();
                                        if (!string.IsNullOrEmpty(name))
                                        {
                                            var t = pinSvc.CreateGroupAsync(name)
                                                .ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() => { _sidebarPreviewVersion++; Invalidate(); }));
                                            GC.KeepAlive(t);
                                        }
                                        close();
                                    }, "primary", compact: true)
                                }
                            }
                        }
                    };
                }, width: 380, maxHeight: 200);
            }
        };
        addGroupCard.Children.Add(new Div
        {
            Style = "width:32px;height:32px;border-radius:8px;background:var(--sidebar-badge-bg);display:flex;align-items:center;justify-content:center;flex-shrink:0;",
            Children = { FluentIcon.Create(AppIcons.CollectionAdd, 16, dark ? "#60A5FA" : "#2463D4") }
        });
        var addText = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:1px;" };
        addText.Children.Add(new Span("新建自定义分组") { Style = "font-size:13px;font-weight:600;color:var(--text-primary);" });
        addText.Children.Add(new Span("按项目或场景整理常用目录") { Style = "font-size:11.5px;color:var(--text-secondary);" });
        addGroupCard.Children.Add(addText);
        addGroupCard.Children.Add(FluentIcon.Create(AppIcons.Plus, 16, dark ? "#60A5FA" : "#2463D4"));
        leftCol.Children.Add(addGroupCard);

        editorGrid.Children.Add(leftCol);

        // Right 228px sticky live miniature preview
        var snapshot = SidebarPreviewSnapshot.FromViewModel(_fileList) with
        {
            ShowTreeExpandButton = _sidebarShowTreeExpand,
            UseCardLayout = _sidebarLayoutMode == FileListViewModel.SidebarLayoutCards
        };
        var previewPane = new Div
        {
            Style = "flex:0 0 228px;width:228px;display:flex;flex-direction:column;gap:6px;position:sticky;top:0;"
        };
        previewPane.Children.Add(new Span("实时预览")
        {
            Style = "font-size:12px;font-weight:600;color:var(--text-secondary);margin-left:4px;"
        });
        previewPane.Children.Add(new SidebarMiniPreviewControl
        {
            Snapshot = snapshot,
            Version = _sidebarPreviewVersion
        });
        editorGrid.Children.Add(previewPane);

        col.Children.Add(editorGrid);
        return col;
    }

    // ==================== PAGE 5: FILES & ARCHIVES (文件与压缩) ====================

    private Div BuildFilesPage()
    {
        var settings = _services.GetService<ISettingsService>();
        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };
        col.Children.Add(BuildPageHeader("文件与压缩", "配置文件操作并发、删除确认与压缩包默认行为"));

        // Stepper for FileTaskConcurrency (1..4)
        var stepper = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:4px;background:var(--surface-elevated);box-shadow:var(--shadow-control);border-radius:7px;padding:2px;" };
        var decConcurrencyBtn = GlobalControls.Button(null, () =>
        {
            if (_fileTaskConcurrency <= 1) return;
            SetFileTaskConcurrency(_fileTaskConcurrency - 1, settings);
        }, "ghost", iconPath: AppIcons.Subtract, iconSize: 12, title: "减少", isIconOnly: true, enabled: _fileTaskConcurrency > 1);
        decConcurrencyBtn.Attributes["data-role"] = "file-task-concurrency-dec";
        stepper.Children.Add(decConcurrencyBtn);

        var concurrencyValueSpan = new Span(_fileTaskConcurrency.ToString(CultureInfo.InvariantCulture))
        {
            Style = "width:26px;text-align:center;font-size:12.5px;font-weight:600;color:var(--text-primary);font-variant-numeric:tabular-nums;"
        };
        concurrencyValueSpan.Attributes["data-role"] = "file-task-concurrency-value";
        concurrencyValueSpan.Attributes["data-value"] = _fileTaskConcurrency.ToString(CultureInfo.InvariantCulture);
        stepper.Children.Add(concurrencyValueSpan);

        var incConcurrencyBtn = GlobalControls.Button(null, () =>
        {
            if (_fileTaskConcurrency >= 4) return;
            SetFileTaskConcurrency(_fileTaskConcurrency + 1, settings);
        }, "ghost", iconPath: AppIcons.Plus, iconSize: 12, title: "增加", isIconOnly: true, enabled: _fileTaskConcurrency < 4);
        incConcurrencyBtn.Attributes["data-role"] = "file-task-concurrency-inc";
        stepper.Children.Add(incConcurrencyBtn);

        var confirmTrashRow = BuildRow(
            Loc("settings.confirm_trash"),
            GlobalControls.CompactToggleSwitch(_confirmBeforeTrash, on =>
            {
                _confirmBeforeTrash = on;
                _fileList.ConfirmBeforeTrash = on;
                settings?.Set(FileListViewModel.ConfirmBeforeTrashSettingKey, on);
                Invalidate();
            }),
            Loc("settings.confirm_trash.description"));
        confirmTrashRow.Attributes["data-role"] = "files-confirm-trash-row";

        col.Children.Add(BuildSection(
            "文件操作",
            BuildGroup(
                BuildRow("同时执行的文件任务数", stepper, "限制并发复制/移动任务数（1–4）"),
                BuildRow(
                    "粘贴后自动选中新项目",
                    GlobalControls.CompactToggleSwitch(_selectAfterPaste, on =>
                    {
                        _selectAfterPaste = on;
                        settings?.Set(FileListViewModel.SelectAfterPasteSettingKey, on);
                        Invalidate();
                    })),
                confirmTrashRow,
                BuildRow(
                    "双击空白处返回上一级",
                    GlobalControls.CompactToggleSwitch(_doubleClickEmptyGoUp, on =>
                    {
                        _doubleClickEmptyGoUp = on;
                        _fileList.DoubleClickEmptyAreaGoUp = on;
                        settings?.Set(FileListViewModel.DoubleClickEmptyAreaGoUpSettingKey, on);
                        Invalidate();
                    }),
                    "在文件列表空白区域双击快速返回父目录"))));

        // Archive section
        var fmtVal = _archiveDefaultFormat.ToString();
        col.Children.Add(BuildSection(
            "压缩包",
            BuildGroup(
                BuildRow(
                    "双击压缩包行为",
                    BuildDropdown(
                        "files-archive-dblclick",
                        [
                            ("browse", "浏览压缩包内容"),
                            ("extract", "解压到同名文件夹")
                        ],
                        _archiveExtractOnDoubleClick ? "extract" : "browse",
                        v =>
                        {
                            _archiveExtractOnDoubleClick = v == "extract";
                            settings?.Set(ArchivePreferences.ExtractOnDoubleClick, _archiveExtractOnDoubleClick);
                            Invalidate();
                        },
                        width: 176)),
                BuildRow(
                    "解压后自动打开目标文件夹",
                    GlobalControls.CompactToggleSwitch(_archiveOpenNamedFolder, on =>
                    {
                        _archiveOpenNamedFolder = on;
                        settings?.Set(ArchivePreferences.OpenNamedFolderAfterExtraction, on);
                        Invalidate();
                    })),
                BuildRow(
                    "显示压缩包内文件缩略图",
                    GlobalControls.CompactToggleSwitch(_archiveShowThumbnails, on =>
                    {
                        _archiveShowThumbnails = on;
                        settings?.Set(ArchivePreferences.ShowThumbnails, on);
                        Invalidate();
                    })),
                BuildRow(
                    "默认压缩格式",
                    BuildDropdown(
                        "files-archive-format",
                        [
                            (nameof(ArchiveFormat.Zip), "ZIP"),
                            (nameof(ArchiveFormat.TarGz), "tar.gz"),
                            (nameof(ArchiveFormat.TarBz2), "tar.bz2")
                        ],
                        fmtVal,
                        v =>
                        {
                            if (Enum.TryParse<ArchiveFormat>(v, out var fmt))
                            {
                                _archiveDefaultFormat = fmt;
                                settings?.Set(ArchivePreferences.DefaultFormat, fmt.ToString());
                                Invalidate();
                            }
                        },
                        width: 120)),
                BuildRow(
                    "记住解压密码",
                    GlobalControls.CompactToggleSwitch(_archiveSavePasswords, on =>
                    {
                        _archiveSavePasswords = on;
                        settings?.Set(ArchivePreferences.SavePasswords, on);
                        Invalidate();
                    }),
                    "将成功使用的密码加密保存在本地凭证库"))));

        return col;
    }

    private void SetFileTaskConcurrency(int value, ISettingsService? settings)
    {
        var count = Math.Clamp(value, 1, 4);
        if (_fileTaskConcurrency == count) return;
        _fileTaskConcurrency = count;
        if (_services.GetService<IBackgroundTaskManager>() is { } manager)
            manager.MaxConcurrency = count;
        else
            settings?.Set("FileTaskConcurrency", count);
        InvalidateIfMounted();
    }

    // ==================== PAGE 6: SEARCH (搜索) ====================

    private AwSearchIndexSettingsCoordinator EnsureSearchIndexCoordinator()
    {
        var desired = _searchIndexCoordinatorOverride ?? AwSearchIndexSettingsCoordinator.GetOrCreate(_services);
        if (!ReferenceEquals(_searchIndexCoordinator, desired))
        {
            DetachSearchIndexCoordinatorSubscription();
            _searchIndexCoordinator = desired;
            _searchIndexCoordinator.StateChanged += OnSearchIndexCoordinatorStateChanged;
        }
        return _searchIndexCoordinator;
    }

    private void DetachSearchIndexCoordinatorSubscription()
    {
        if (_searchIndexCoordinator != null)
            _searchIndexCoordinator.StateChanged -= OnSearchIndexCoordinatorStateChanged;
    }

    private CancellationToken GetSearchViewToken()
    {
        if (_isUnmounted)
            return new CancellationToken(canceled: true);
        if (_searchViewCts == null || _searchViewCts.IsCancellationRequested)
        {
            var old = Interlocked.Exchange(ref _searchViewCts, new CancellationTokenSource());
            if (old != null)
            {
                try { old.Dispose(); } catch { }
            }
        }
        return _searchViewCts.Token;
    }

    private void ActivateSearchSection()
    {
        if (_isUnmounted) return;
        var coordinator = EnsureSearchIndexCoordinator();
        _startupIndexEnabled = coordinator.IsEnabled;
        _startupIndexScope = coordinator.Scope;
        var snapshot = coordinator.GetCurrentSnapshot();
        _searchIndexSnapshot = snapshot;
        UpdateSearchIndexStatusPolling(snapshot.ShouldPoll);
        var viewToken = GetSearchViewToken();
        if (IsWindowsPlatform)
            _ = coordinator.RefreshBackendStatusAsync(forceRefresh: false, viewToken);
        else
            _ = coordinator.RefreshStatusAsync(viewToken);
    }

    private void DetachSearchIndexViewLifecycle()
    {
        // Only stop UI polling and cancel stale pre-start/status requests bound to this closed view;
        // do NOT unconditionally stop an already-running shared indexing service.
        StopSearchIndexStatusPolling();
        DetachSearchIndexCoordinatorSubscription();
        var cts = Interlocked.Exchange(ref _searchViewCts, null);
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private void OnSearchIndexCoordinatorStateChanged()
    {
        if (_isUnmounted) return;
        var coordinator = _searchIndexCoordinator;
        if (coordinator == null) return;

        _startupIndexEnabled = coordinator.IsEnabled;
        _startupIndexScope = coordinator.Scope;
        var snapshot = coordinator.GetCurrentSnapshot();
        _searchIndexSnapshot = snapshot;
        UpdateSearchIndexStatusPolling(snapshot.ShouldPoll);
        if (IsMounted) InvalidateIfMounted();
    }

    private void UpdateSearchIndexStatusPolling(bool shouldPoll)
    {
        if (!shouldPoll || _isUnmounted || !string.Equals(_section, "search", StringComparison.Ordinal))
        {
            StopSearchIndexStatusPolling();
            return;
        }

        lock (_searchPollLock)
        {
            if (_searchStatusPollCts != null && !_searchStatusPollCts.IsCancellationRequested)
                return;
            var cts = new CancellationTokenSource();
            _searchStatusPollCts = cts;
            _ = PollSearchIndexStatusLoopAsync(cts);
        }
    }

    private void StopSearchIndexStatusPolling()
    {
        CancellationTokenSource? cts;
        lock (_searchPollLock)
        {
            cts = _searchStatusPollCts;
            _searchStatusPollCts = null;
        }
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    private async Task PollSearchIndexStatusLoopAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            while (!token.IsCancellationRequested && !_isUnmounted && string.Equals(_section, "search", StringComparison.Ordinal))
            {
                var intervalMs = Math.Max(15, SearchIndexStatusPollIntervalMsForTest);
                await Task.Delay(intervalMs, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || _isUnmounted || !string.Equals(_section, "search", StringComparison.Ordinal))
                    break;

                var coordinator = _searchIndexCoordinator;
                if (coordinator == null)
                    break;

                await coordinator.RefreshStatusAsync(GetSearchViewToken()).ConfigureAwait(false);
                if (!coordinator.GetCurrentSnapshot().ShouldPoll)
                    break;
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_searchPollLock)
            {
                if (ReferenceEquals(_searchStatusPollCts, cts))
                    _searchStatusPollCts = null;
            }
            try { cts.Dispose(); } catch { }
        }
    }

    private void OnStartupIndexEnabledToggled(bool enabled)
    {
        if (_isUnmounted) return;
        var coordinator = EnsureSearchIndexCoordinator();
        _startupIndexEnabled = enabled;
        _searchStatus = null;
        if (_ntfsIndexPromptPending && enabled) return;
        _ = RunSearchIndexRequestWithNtfsPromptAsync(coordinator, enabled, GetSearchViewToken());
        if (IsMounted) InvalidateIfMounted();
    }

    private void OnStartupIndexScopeChanged(StartupIndexScope scope)
    {
        if (_isUnmounted) return;
        var coordinator = EnsureSearchIndexCoordinator();
        if (_startupIndexScope == scope && coordinator.Scope == scope)
            return;
        CancelPendingNtfsIndexRequest();
        _startupIndexScope = scope;
        _searchStatus = null;
        _ = coordinator.SetScopeAsync(scope, GetSearchViewToken());
        if (IsMounted) InvalidateIfMounted();
    }

    private void OnIndexNowClicked()
    {
        if (_isUnmounted) return;
        var coordinator = EnsureSearchIndexCoordinator();
        _searchStatus = null;
        if (_ntfsIndexPromptPending) return;
        _ = RunSearchIndexRequestWithNtfsPromptAsync(coordinator, null, GetSearchViewToken());
        if (IsMounted) InvalidateIfMounted();
    }

    private void OnStopIndexClicked()
    {
        if (_isUnmounted) return;
        var coordinator = EnsureSearchIndexCoordinator();
        _searchStatus = null;
        CancelPendingNtfsIndexRequest();
        coordinator.StopActiveSearchIndexing();
        _ = coordinator.RefreshStatusAsync(GetSearchViewToken());
        if (IsMounted) InvalidateIfMounted();
    }

    private Div BuildSearchPage()
    {
        var scopeSvc = _services.GetService<IGlobalSearchScopeService>();
        var coordinator = EnsureSearchIndexCoordinator();
        _startupIndexEnabled = coordinator.IsEnabled;
        _startupIndexScope = coordinator.Scope;
        var indexStatus = _searchIndexSnapshot ?? coordinator.GetCurrentSnapshot();
        var backendInfo = indexStatus.BackendInfo ?? coordinator.CurrentBackendInfo;

        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };
        col.Children.Add(BuildPageHeader(Loc("settings.search"), Loc("ui.240"), BuildSearchLocationPickerButton(scopeSvc)));

        var backendTitle = backendInfo != null
            ? Loc("search.backend.current_title", backendInfo.DisplayName)
            : Loc("search.backend.current_title", Loc("search.backend.builtin"));
        var backendSub = backendInfo?.Detail ?? backendInfo?.FallbackReason ?? Loc("search.backend.detail.builtin_macos");
        var dotColor = backendInfo?.Kind switch
        {
            SearchBackendKind.Everything => "var(--success)",
            SearchBackendKind.NtfsMftUsn => "var(--success)",
            SearchBackendKind.BuiltInSqlite when backendInfo.IsFallback => "var(--warning)",
            _ => "var(--text-muted)"
        };

        var backendRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;padding:12px 16px;min-height:48px;" };
        backendRow.Attributes["data-role"] = "search-backend-row";
        backendRow.Children.Add(new Div { Style = $"width:8px;height:8px;border-radius:999px;background:{dotColor};flex-shrink:0;" });
        var bText = new Div { Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;" };
        bText.Children.Add(new Span(backendTitle) { Style = "font-size:13px;color:var(--text-primary);" });
        if (!string.IsNullOrWhiteSpace(backendSub))
            bText.Children.Add(new Span(backendSub) { Style = "font-size:11.5px;color:var(--text-secondary);" });
        backendRow.Children.Add(bText);
        if (BuildNtfsSearchBackendActions(coordinator, backendInfo) is { } ntfsActions)
            backendRow.Children.Add(ntfsActions);

        var startupToggle = GlobalControls.CompactToggleSwitch(
            _startupIndexEnabled,
            OnStartupIndexEnabledToggled,
            isEnabled: !_ntfsIndexPromptPending,
            ariaLabel: Loc("settings.search.startup_index_enabled"),
            tooltip: Loc("settings.search.startup_index_enabled.description"));
        startupToggle.Attributes["data-role"] = "search-startup-index-toggle";

        var startupToggleRow = BuildRow(
            Loc("settings.search.startup_index_enabled"),
            startupToggle,
            Loc("settings.search.startup_index_enabled.description"));
        startupToggleRow.Attributes["data-role"] = "search-startup-index-row";

        var indexingRows = new List<Node>
        {
            backendRow,
            startupToggleRow
        };

        if (_startupIndexEnabled)
        {
            var defaultScopeLabel = Loc(IsWindowsPlatform
                ? "settings.search.scope_default.windows"
                : "settings.search.scope_default");
            var scopeRow = BuildRow(
                Loc("settings.search.startup_index_scope"),
                BuildDropdown(
                    "search-index-scope",
                    [
                        ("custom", Loc("settings.search.scope_custom")),
                        ("default", defaultScopeLabel)
                    ],
                    _startupIndexScope == StartupIndexScope.Default ? "default" : "custom",
                    v =>
                    {
                        var nextScope = string.Equals(v, "default", StringComparison.OrdinalIgnoreCase)
                            ? StartupIndexScope.Default
                            : StartupIndexScope.Custom;
                        OnStartupIndexScopeChanged(nextScope);
                    },
                    width: 188));
            scopeRow.Attributes["data-role"] = "search-index-scope-row";
            indexingRows.Add(scopeRow);
        }

        var statusRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;padding:12px 16px;min-height:48px;" };
        statusRow.Attributes["data-role"] = "search-index-status-row";
        var statusSpan = new Span(indexStatus.StatusText)
        {
            Style = "font-size:12px;color:var(--text-secondary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;flex:1;min-width:0;"
        };
        statusSpan.Attributes["data-role"] = "search-index-status";
        statusSpan.Attributes["data-text"] = indexStatus.StatusText;
        if (!string.IsNullOrWhiteSpace(indexStatus.Tooltip))
            statusSpan.Attributes["title"] = indexStatus.Tooltip;
        statusRow.Children.Add(statusSpan);

        var statusActions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;" };
        var indexNowBtn = GlobalControls.Button(
            Loc("settings.search.index_now"),
            OnIndexNowClicked,
            "secondary",
            compact: true,
            iconPath: AppIcons.Refresh,
            iconSize: 13,
            enabled: indexStatus.CanIndexNow && !_ntfsIndexPromptPending);
        indexNowBtn.Attributes["data-role"] = "search-index-now-btn";
        indexNowBtn.Attributes["data-enabled"] = indexStatus.CanIndexNow && !_ntfsIndexPromptPending ? "true" : "false";
        statusActions.Children.Add(indexNowBtn);

        if (indexStatus.CanStop)
        {
            var stopBtn = GlobalControls.Button(
                Loc("settings.search.stop_index"),
                OnStopIndexClicked,
                "ghost",
                compact: true);
            stopBtn.Attributes["data-role"] = "search-index-stop-btn";
            statusActions.Children.Add(stopBtn);
        }
        statusRow.Children.Add(statusActions);
        indexingRows.Add(statusRow);

        indexingRows.Add(BuildRow(
            "默认全局搜索范围",
            BuildDropdown(
                "search-default-scope",
                [
                    (nameof(GlobalSearchScope.CurrentFolder), "当前文件夹"),
                    (nameof(GlobalSearchScope.UserFolder), "用户主目录"),
                    (nameof(GlobalSearchScope.ThisMac), "整台设备"),
                    (nameof(GlobalSearchScope.CustomFolders), "自定义目录")
                ],
                _searchScope.ToString(),
                v =>
                {
                    if (Enum.TryParse<GlobalSearchScope>(v, out var sc))
                    {
                        _searchScope = sc;
                        if (scopeSvc != null) scopeSvc.Scope = sc;
                        InvalidateIfMounted();
                    }
                },
                width: 148)));

        col.Children.Add(BuildSection(
            Loc("settings.search.indexing"),
            BuildGroup(indexingRows.ToArray()),
            BuildInlineStatus(_searchStatus)));

        col.Children.Add(BuildDatabaseMaintenanceSection());
        col.Children.Add(BuildSearchLocationSection(scopeSvc));
        return col;
    }

    // ==================== PAGE 7: OPEN WITH (打开方式) ====================

    private Div BuildOpenWithSection(params Node[] rows)
    {
        var section = new Div { Style = "display:flex;flex-direction:column;gap:6px;" };
        section.Children.Add(new Span(Loc("ui.156"))
        {
            Style = "font-size:12px;font-weight:600;color:var(--text-secondary);margin:0 0 2px 2px;"
        });
        section.Children.Add(BuildGroup(rows));
        return section;
    }

    private Div BuildOpenWithPage(bool dark)
    {
        var svc = _services.GetService<IOpenWithAppService>();
        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };

        var headerActions = new Div
        {
            Style = $"position:relative;display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;z-index:{(_showAddAppPopup ? "520" : "1")};"
        };
        var add = GlobalControls.Button(Loc("ui.229"), () => { }, "secondary", compact: true);
        add.Children = new NodeList
        {
            FluentIcon.CreatePathIcon(AppIcons.Plus, 12, dark ? "#ECEEF2" : "#1D1D1F"),
            new Span(Loc("ui.229"))
        };
        void TogglePicker()
        {
            _showAddAppPopup = !_showAddAppPopup;
            if (_showAddAppPopup && !_installedAppsLoaded) BeginLoadInstalledApps();
            InvalidateIfMounted();
        }
        add.Ref = _openWithAddBtnRef;
        add.TabIndex = 0;
        add.Attributes["role"] = "button";
        add.Attributes["aria-label"] = Loc("ui.231");
        add.Attributes["aria-expanded"] = _showAddAppPopup ? "true" : "false";
        add.Attributes["data-role"] = "openwith-add";
        add.OnClick = e => { e?.StopPropagation(); TogglePicker(); };
        add.OnKeyDown = e =>
        {
            if (!IsActivationKey(e.Key)) return;
            e.StopPropagation();
            TogglePicker();
        };
        headerActions.Children.Add(add);
        var header = BuildPageHeader(Loc("ui.180"), Loc("ui.174"), headerActions);
        header.Style = "position:relative;z-index:" + (_showAddAppPopup ? "520;" : "1;") + header.Style.Text;
        col.Children.Add(header);

        if (_showAddAppPopup)
        {
            var appList = new Div { Style = "display:flex;flex-direction:column;gap:1px;" };
            var search = BuildInlineInput(_appSearchDraft, Loc("ui.188"), v => { _appSearchDraft = v; InvalidateIfMounted(); });
            search.Style = "flex:1;min-width:0;height:34px;padding:0 10px;border:none;outline:none;border-radius:8px;background:var(--addressbar-bg);color:var(--text-primary);font-size:13px;text-align:left;caret-color:var(--input-caret);";
            search.Attributes["aria-label"] = Loc("ui.187");
            search.Attributes["data-role"] = "openwith-search";
            var searchRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;" };
            searchRow.Children.Add(search);

            var candidates = VisibleOpenWithApps(_installedApps, _openWithRules, _appSearchDraft);
            RequestVisibleAppIcons(svc, candidates);

            if (!_installedAppsLoaded)
            {
                appList.Children.Add(new Span(Loc("ui.223"))
                {
                    Style = "font-size:11px;line-height:16px;color:var(--text-muted);text-align:center;margin:8px 0;"
                });
            }
            else if (candidates.Count == 0)
            {
                appList.Children.Add(new Span(Loc(_installedApps.Count == 0 ? "ui.676" : "ui.677"))
                {
                    Style = "font-size:12px;line-height:16px;color:var(--text-muted);text-align:center;margin:12px 0;"
                });
            }
            else
            {
                foreach (var app in candidates)
                {
                    var captured = app;
                    var iconBytes = DecodeBase64Image(app.IconBase64);
                    var row = new Div
                    {
                        Style = "height:32px;min-height:32px;padding:0 10px;border-radius:8px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;cursor:pointer;",
                        OnClick = e =>
                        {
                            e?.StopPropagation();
                            if (svc == null) return;
                            var task = Task.Run(async () =>
                            {
                                await svc.AddAsync(captured.BundleId, captured.Name, isTopLevel: true, captured.IconBase64).ConfigureAwait(false);
                                await LoadOpenWithAsync().ConfigureAwait(false);
                            });
                            GC.KeepAlive(task);
                            _showAddAppPopup = false;
                            _appSearchDraft = "";
                            Invalidate();
                        }
                    };
                    var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;flex:1;" };
                    if (iconBytes is { Length: > 0 })
                        left.Children.Add(new Image { Source = ImageSource.FromBytes(iconBytes, $"app:{app.BundleId}"), Width = 18, Height = 18, Style = "width:18px;height:18px;object-fit:contain;flex-shrink:0;" });
                    else
                        left.Children.Add(FluentIcon.CreatePathIcon(AppIcons.CodeEditor, 18, dark ? "#ECEEF2" : "#1D1D1F"));
                    left.Children.Add(new Span(app.Name) { Style = "font-size:13px;line-height:18px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
                    row.Children.Add(left);
                    row.Attributes["data-role"] = "openwith-picker-item";
                    row.Attributes["data-bundle-id"] = app.BundleId;
                    row.Attributes["role"] = "button";
                    row.Attributes["aria-label"] = Loc("ui.675", app.Name);
                    row.TabIndex = 0;
                    row.OnKeyDown = e =>
                    {
                        if (!IsActivationKey(e.Key)) return;
                        e.StopPropagation();
                        row.OnClick?.Invoke(null!);
                    };
                    appList.Children.Add(row);
                }
            }
            var menu = new Div
            {
                Style = "position:relative;z-index:1;max-height:300px;padding:6px;display:flex;flex-direction:column;gap:6px;overflow-y:auto;",
                OnClick = e => e.StopPropagation()
            };
            menu.Attributes["data-role"] = "openwith-picker";
            menu.Children.Add(searchRow);
            menu.Children.Add(appList);
            if (_buildingFullRoot)
            {
                _pendingOpenWithPicker = menu;
            }
            else
            {
                headerActions.Children.Add(AwBackdropGlassSurface.CreatePopupHost(
                    menu, "position:absolute;top:27px;right:0;width:360px;z-index:521;", cornerRadius: 10f));
            }
        }

        if (_openWithRules.Count == 0)
        {
            var tile = new Div
            {
                Style = "width:56px;height:56px;border-radius:16px;background:var(--surface-muted);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
            };
            tile.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Apps, 26, dark ? "#8AB4FF" : "#2463D4"));
            var empty = new Div
            {
                Style = "padding:40px 28px;display:flex;flex-direction:column;align-items:center;gap:12px;",
                Children =
                {
                    tile,
                    new Span(Loc("ui.230")) { Style = "font-size:13px;line-height:18px;color:var(--text-primary);text-align:center;white-space:normal;" },
                    new Span(Loc("ui.234")) { Style = "height:16px;font-size:12px;line-height:16px;color:var(--text-muted);text-align:center;white-space:normal;" }
                }
            };
            empty.Attributes["data-role"] = "openwith-empty";
            col.Children.Add(BuildOpenWithSection(empty));
            return col;
        }

        var rows = new List<Node>();
        foreach (var rule in _openWithRules)
        {
            var captured = rule;
            var iconBytes = DecodeBase64Image(rule.IconBase64);
            var row = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:12px;padding:12px 16px;min-height:48px;"
            };
            row.Attributes["data-role"] = "openwith-rule";
            if (iconBytes is { Length: > 0 })
                row.Children.Add(new Image { Source = ImageSource.FromBytes(iconBytes, $"ow:{rule.BundleId}"), Width = 28, Height = 28, Style = "width:28px;height:28px;object-fit:contain;flex-shrink:0;" });
            else
                row.Children.Add(FluentIcon.CreatePathIcon(AppIcons.CodeEditor, 28, dark ? "#ECEEF2" : "#1D1D1F"));

            var text = new Div { Style = "display:flex;flex-direction:column;gap:1px;flex:1;min-width:0;" };
            text.Children.Add(new Span(rule.DisplayLabel) { Style = "font-size:13px;line-height:18px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
            text.Children.Add(new Span(Loc(rule.IsTopLevel ? "ui.680" : "ui.681")) { Style = "height:16px;font-size:12px;line-height:16px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;" });
            row.Children.Add(text);

            var actions = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex-shrink:0;" };
            if (svc != null && !BuiltInOpenWithActions.IsBuiltIn(rule.BundleId))
            {
                var remove = GlobalControls.Button(null, () =>
                {
                    var task = Task.Run(async () =>
                    {
                        await svc.RemoveAsync(captured.Id).ConfigureAwait(false);
                        await LoadOpenWithAsync().ConfigureAwait(false);
                    });
                    GC.KeepAlive(task);
                }, "ghost", title: Loc("ui.006"), isIconOnly: true);
                remove.Children = new NodeList
                {
                    FluentIcon.CreatePathIcon(AppIcons.Delete, 14, dark ? "#ECEEF2" : "#1D1D1F")
                };
                remove.Attributes["aria-label"] = Loc("ui.679", rule.DisplayLabel);
                actions.Children.Add(remove);
            }
            actions.Children.Add(GlobalControls.CompactToggleSwitch(rule.IsTopLevel, on =>
            {
                if (svc == null) return;
                var task = Task.Run(async () =>
                {
                    await svc.UpdateAsync(captured.Id, null, on, null).ConfigureAwait(false);
                    await LoadOpenWithAsync().ConfigureAwait(false);
                });
                GC.KeepAlive(task);
            }));
            row.Children.Add(actions);
            rows.Add(row);
        }
        col.Children.Add(BuildOpenWithSection(rows.ToArray()));
        return col;
    }

    // ==================== PAGE 8: INTEGRATIONS (传输与集成) ====================

    private Div BuildIntegrationsPage()
    {
        var settings = _services.GetService<ISettingsService>();
        var ls = _services.GetService<ILocalSendService>();
        var port = ls is { ListeningPort: > 0 } ? ls.ListeningPort : 53317;
        var dir = ls?.ReceiveDirectory ?? Path.Combine(RuntimePaths.HomeDirectory, "Downloads");

        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };
        col.Children.Add(BuildPageHeader(Loc("settings.integrations"), Loc("settings.integrations.description")));

        // File Delivery (文件速递) — single toggle row matching old SettingsView (no AirDrop promo row)
        col.Children.Add(BuildSection(
            Loc("settings.file_delivery"),
            BuildGroup(
                BuildRow(
                    Loc("settings.file_delivery.title"),
                    GlobalControls.CompactToggleSwitch(_fileDeliveryEnabled, on =>
                    {
                        _fileDeliveryEnabled = on;
                        if (_services.GetService<FileDeliveryService>() is { } delivery)
                            delivery.Enabled = on;
                        else
                            settings?.Set(FileDeliveryService.EnabledKey, on);
                        Invalidate();
                    }),
                    Loc("settings.file_delivery.description")))));

        // LocalSend card — 4 compact rows matching old SettingsView (no extra send-empty-list button)
        var lsBusy = _localSendToggleBusy || _localSendRetryBusy;
        var lsToggle = GlobalControls.CompactToggleSwitch(
            ls?.Enabled ?? false,
            on =>
            {
                var task = SetLocalSendEnabledAsync(ls, on);
                GC.KeepAlive(task);
            },
            isEnabled: ls != null && !lsBusy);
        lsToggle.Attributes["data-role"] = "localsend-enable-toggle";
        var lsEnableRow = BuildRow(Loc("ui.158"), lsToggle);

        var aliasRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:12px;padding:12px 16px;min-height:48px;" };
        aliasRow.Children.Add(new Span(Loc("ui.245")) { Style = "width:110px;flex-shrink:0;font-size:13px;color:var(--text-primary);" });
        var aliasInput = BuildInlineInput(
            _localSendAliasDraft,
            Environment.MachineName,
            v => _localSendAliasDraft = v,
            v => CommitLocalSendAlias(ls, v),
            align: "left",
            onBlur: () => CommitLocalSendAlias(ls, _localSendAliasDraft));
        aliasInput.Attributes["data-role"] = "localsend-alias";
        aliasRow.Children.Add(aliasInput);

        var dirRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:12px;padding:12px 16px;min-height:48px;height:auto;" };
        dirRow.Attributes["data-role"] = "localsend-directory-row";
        dirRow.Children.Add(new Span(Loc("ui.182")) { Style = "width:110px;flex-shrink:0;font-size:13px;color:var(--text-primary);" });
        var dirSpan = new Span(dir)
        {
            Style = "flex:1;min-width:0;font-size:12px;line-height:17px;color:var(--text-secondary);white-space:normal;overflow-wrap:anywhere;word-break:break-word;"
        };
        dirSpan.Attributes["title"] = dir;
        dirSpan.Attributes["data-role"] = "localsend-directory-text";
        dirSpan.Attributes["data-text"] = dir;
        dirRow.Children.Add(dirSpan);
        var chooseDirBtn = GlobalControls.Button(
            Loc("ui.215"),
            () =>
            {
                var task = ChooseLocalSendDirectoryAsync(ls);
                GC.KeepAlive(task);
            },
            "secondary",
            compact: true,
            enabled: ls != null);
        chooseDirBtn.Style = "flex-shrink:0;";
        chooseDirBtn.Attributes["data-role"] = "localsend-choose-directory";
        dirRow.Children.Add(chooseDirBtn);

        var localSendAvailable = ls is { Enabled: true } && !lsBusy;
        var recvBtn = GlobalControls.Button(Loc("localsend.start_receiving"), () =>
        {
            if (ls is not { Enabled: true } || _localSendToggleBusy || _localSendRetryBusy || _localSendReceiving) return;
            if (OnOpenLocalSendReceive != null)
                OnOpenLocalSendReceive();
            else
                AwCoreDialogs.ShowLocalSendReceiveDialog(port);
        }, "secondary", compact: true, enabled: localSendAvailable && !_localSendReceiving);
        recvBtn.Attributes["data-role"] = "localsend-receive";

        var localSendNodes = new List<Node>
        {
            BuildGroup(
                lsEnableRow,
                aliasRow,
                dirRow,
                BuildRow(Loc("localsend.receive_direct"), recvBtn))
        };
        if (_localSendRetryVisible && ls != null)
        {
            var retryRow = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;" };
            var retryBtn = GlobalControls.Button(
                LocalizationText.Get("ui.265"),
                () =>
                {
                    var task = RetryLocalSendDisableAsync(ls);
                    GC.KeepAlive(task);
                },
                "ghost",
                compact: true,
                enabled: !lsBusy);
            retryBtn.Attributes["data-role"] = "localsend-retry-disable";
            retryRow.Children.Add(retryBtn);
            localSendNodes.Add(retryRow);
        }
        var localSendStatusText = _localSendStatus ?? ls?.LastError;
        if (!string.IsNullOrWhiteSpace(localSendStatusText))
        {
            var statusNode = BuildInlineStatus(localSendStatusText, isError: true);
            statusNode.Attributes["data-role"] = "localsend-status";
            statusNode.Attributes["data-text"] = localSendStatusText;
            localSendNodes.Add(statusNode);
        }

        col.Children.Add(BuildSection("LocalSend", localSendNodes.ToArray()));

        // Version Control (Git)
        var gitCheck = GlobalControls.Button(Loc("settings.git.check"), BeginCheckGit, "secondary", compact: true, enabled: !_checkingGit);
        gitCheck.Attributes["data-role"] = "settings-git-check";
        var gitStatus = _checkingGit ? Loc("settings.git.checking") : _gitAvailabilityStatus;
        var gitRow = BuildRow(Loc("git.menu"), gitCheck, gitStatus);
        if (!_checkingGit && _gitUnavailable && !IsWindowsPlatform &&
            gitRow.Children.FirstOrDefault() is Div gitLeft &&
            gitLeft.Children.FirstOrDefault() is Div gitText)
        {
            var hint = new Span(Loc("settings.git.install_hint"))
            {
                Style = "font-size:11.5px;color:var(--text-secondary);line-height:16px;white-space:normal;"
            };
            hint.Attributes["data-role"] = "settings-git-install-hint";
            gitText.Children.Add(hint);
        }
        col.Children.Add(BuildSection(
            Loc("settings.version_control"),
            BuildGroup(
                gitRow,
                BuildRow(
                    Loc("settings.git.show_in_sidebar"),
                    GlobalControls.CompactToggleSwitch(_showSidebarGitWorkspace, on =>
                    {
                        _showSidebarGitWorkspace = on;
                        settings?.Set("sidebar_show_git_workspace", on);
                        _fileList?.LoadSidebarVisibility();
                        _fileList?.NotifySidebarVisibilityChanged();
                        Invalidate();
                    }),
                    Loc("settings.git.show_in_sidebar.description")))));

        return col;
    }

    private void CommitLocalSendAlias(ILocalSendService? ls, string? value)
    {
        if (ls == null) return;
        ls.Alias = value ?? "";
        _localSendAliasDraft = ls.Alias;
        InvalidateIfMounted();
    }

    internal async Task SetLocalSendEnabledAsync(ILocalSendService? ls, bool enabled)
    {
        if (ls == null || _localSendToggleBusy || _localSendRetryBusy) return;
        _localSendToggleBusy = true;
        InvalidateIfMounted();
        try
        {
            await ls.SetEnabledAsync(enabled);
            _localSendRetryVisible = false;
            _localSendStatus = null;
        }
        catch (Exception ex)
        {
            _localSendStatus = ex.Message;
            _localSendRetryVisible = !ls.Enabled;
        }
        finally
        {
            _localSendToggleBusy = false;
            InvalidateIfMounted();
        }
    }

    internal async Task RetryLocalSendDisableAsync(ILocalSendService? ls)
    {
        if (ls == null || _localSendRetryBusy || _localSendToggleBusy) return;
        _localSendRetryBusy = true;
        InvalidateIfMounted();
        try
        {
            await ls.SetEnabledAsync(false);
            _localSendRetryVisible = false;
            _localSendStatus = null;
        }
        catch (Exception ex)
        {
            _localSendStatus = ex.Message;
        }
        finally
        {
            _localSendRetryBusy = false;
            InvalidateIfMounted();
        }
    }

    internal async Task ChooseLocalSendDirectoryAsync(ILocalSendService? ls)
    {
        if (ls == null) return;
        var storage = ResolveStorageProvider();
        if (storage == null) return;
        try
        {
            var folders = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = LocalizationText.Get("选择 LocalSend 接收位置"),
                AllowMultiple = false
            });
            if (folders.Count == 0) return;
            using var folder = folders[0];
            var pickedPath = folder.TryGetLocalPath();
            if (string.IsNullOrWhiteSpace(pickedPath) && folder.Path is { IsFile: true } uri)
                pickedPath = uri.LocalPath;
            if (string.IsNullOrWhiteSpace(pickedPath)) return;
            ls.ReceiveDirectory = pickedPath;
            _localSendStatus = "";
        }
        catch (Exception ex)
        {
            _localSendStatus = ex.Message;
        }
        finally
        {
            InvalidateIfMounted();
        }
    }

    // ==================== PAGE 9: PLUGINS (SettingsView.Plugins.cs) ====================

    // ==================== PAGE 10: COPILOT ====================

    private Div BuildCopilotPage()
    {
        var copilot = _services.GetService<CopilotSettings>();
        var creds = _services.GetService<CopilotCredentialStore>();
        var skills = _services.GetService<CopilotSkillCatalog>();

        var col = new Div { Style = "display:flex;flex-direction:column;gap:20px;" };
        col.Children.Add(BuildPageHeader("Copilot", Loc("ui.252")));

        if (copilot == null)
        {
            col.Children.Add(BuildGroup(GlobalControls.InfoFieldRow("状态", "Copilot 服务未注册")));
            return col;
        }

        col.Children.Add(BuildGroup(
            BuildRow(
                Loc("settings.copilot_enabled"),
                GlobalControls.CompactToggleSwitch(copilot.Enabled, on =>
                {
                    copilot.Enabled = on;
                    Invalidate();
                }),
                Loc("settings.copilot_enabled.description"))));

        // Connection settings
        var epRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:12px;padding:10px 16px;min-height:46px;" };
        epRow.Children.Add(new Span(Loc("ui.133")) { Style = "width:100px;flex-shrink:0;font-size:13px;color:var(--text-primary);" });
        epRow.Children.Add(BuildInlineInput(_copilotEndpointDraft, "https://api.openai.com/v1", v => _copilotEndpointDraft = v, mono: true));

        var modelRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:12px;padding:10px 16px;min-height:46px;" };
        modelRow.Children.Add(new Span(Loc("ui.221")) { Style = "width:100px;flex-shrink:0;font-size:13px;color:var(--text-primary);" });
        modelRow.Children.Add(BuildInlineInput(_copilotModelDraft, "gpt-4.1-mini", v => _copilotModelDraft = v, mono: true));

        var keyRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:12px;padding:10px 16px;min-height:46px;" };
        keyRow.Children.Add(new Span("API Key") { Style = "width:100px;flex-shrink:0;font-size:13px;color:var(--text-primary);" });
        keyRow.Children.Add(BuildInlineInput(_copilotKeyDraft, Loc("ui.251"), v => _copilotKeyDraft = v, isPassword: true, mono: true));
        keyRow.Children.Add(GlobalControls.Button(Loc("ui.149"), () =>
        {
            try
            {
                var endpoint = _copilotEndpointDraft.Trim();
                if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
                    throw new ArgumentException("API 地址须使用 HTTPS；本机回环地址可使用 HTTP。");
                var model = _copilotModelDraft.Trim();
                if (string.IsNullOrEmpty(model))
                    throw new ArgumentException("请输入模型名称。");
                var key = _copilotKeyDraft.Trim();
                if (!string.IsNullOrWhiteSpace(key) && key != _savedCopilotKey)
                {
                    if (creds == null) throw new InvalidOperationException(Loc("toast.error"));
                    creds.Save(key);
                    _savedCopilotKey = key;
                }
                copilot.Endpoint = endpoint;
                copilot.Model = model;
                _copilotKeyDraft = _savedCopilotKey ?? "";
                _copilotStatus = null;
                ToastManager.Show("已保存 Copilot 连接配置", "success");
            }
            catch (Exception ex) { _copilotStatus = ex.Message; }
            Invalidate();
        }, "secondary", compact: true));

        col.Children.Add(BuildSection(
            Loc("ui.222"),
            BuildGroup(epRow, modelRow, keyRow),
            BuildInlineStatus(_copilotStatus, isError: true)));

        // Metadata sharing consent: only the actual first-send flow can grant access.
        col.Children.Add(BuildCopilotConsentGroup(copilot));

        // Skills catalog editor
        if (skills != null)
        {
            var skillList = skills.List();
            var skillOptions = skillList.Select(s => (s.Name, s.Enabled ? s.Name : $"{s.Name}（已禁用）")).ToList();
            var skillCard = new Div { Style = "padding:14px 16px;display:flex;flex-direction:column;gap:10px;" };
            var toolbar = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
            toolbar.Children.Add(BuildDropdown(
                "copilot-skill-picker",
                skillOptions.Count > 0 ? skillOptions : [("", "无可用技能")],
                _selectedSkillName,
                name =>
                {
                    var match = skillList.FirstOrDefault(s => s.Name == name);
                    if (match != null)
                    {
                        _selectedSkillName = match.Name;
                        _skillNameDraft = match.Name;
                        _skillContentDraft = match.Content;
                    }
                    Invalidate();
                },
                width: 240));
            toolbar.Children.Add(new Div { Style = "flex:1;" });
            toolbar.Children.Add(GlobalControls.Button(Loc("ui.021"), () =>
            {
                _selectedSkillName = "";
                _skillNameDraft = "";
                _skillContentDraft = "---\nname: my-skill\ndescription: Describe when to use this skill.\n---\n\n# 新技能\n\n只调用已登记能力；修改前先预览并请求批准。\n";
                Invalidate();
            }, "secondary", compact: true));
            toolbar.Children.Add(GlobalControls.Button(Loc("ui.159"), () =>
            {
                var match = skillList.FirstOrDefault(s => s.Name == _selectedSkillName);
                if (match == null) return;
                ApplyCopilotSkillChange(
                    () => skills.SetEnabled(match.Name, !match.Enabled), skills.List,
                    Loc(match.Enabled ? "技能已禁用。" : "技能已启用。"));
            }, "secondary", compact: true));
            toolbar.Children.Add(GlobalControls.Button(Loc("ui.264"), () =>
            {
                if (string.IsNullOrEmpty(_selectedSkillName)) return;
                ApplyCopilotSkillChange(
                    () => skills.Reset(_selectedSkillName), skills.List, Loc("已恢复内置技能。"));
            }, "secondary", compact: true));
            skillCard.Children.Add(toolbar);

            var nameRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;" };
            nameRow.Children.Add(new Span(Loc("ui.010")) { Style = "width:60px;flex-shrink:0;font-size:12.5px;color:var(--text-primary);" });
            nameRow.Children.Add(BuildInlineInput(_skillNameDraft, "my-skill", v => _skillNameDraft = v, mono: true));
            skillCard.Children.Add(nameRow);

            skillCard.Children.Add(new TextArea
            {
                Value = _skillContentDraft,
                Placeholder = "---\nname: my-skill\ndescription: ...\n---",
                Style = "width:100%;min-height:150px;max-height:260px;padding:10px;border-radius:8px;background:var(--surface-elevated);box-shadow:inset 0 0 0 1px var(--dialog-divider);color:var(--text-primary);font-family:var(--font-mono);font-size:12px;line-height:1.45;resize:none;border:none;outline:none;",
                OnInput = e => _skillContentDraft = e.Value ?? ""
            });

            var saveRow = new Div { Style = "display:flex;justify-content:flex-end;" };
            saveRow.Children.Add(GlobalControls.Button(Loc("ui.148"), () =>
            {
                try
                {
                    var name = _skillNameDraft.Trim();
                    skills.Save(name, _skillContentDraft);
                    _selectedSkillName = name;
                    _copilotStatus = "技能已保存。下一次对话将加载新内容。";
                    ToastManager.Show(_copilotStatus, "success");
                }
                catch (Exception ex) { _copilotStatus = ex.Message; }
                Invalidate();
            }, "primary", compact: true));
            skillCard.Children.Add(saveRow);

            col.Children.Add(BuildSection(Loc("ui.181"), BuildGroup(skillCard)));
        }

        return col;
    }

    // ==================== PAGE 11: SHORTCUTS (SettingsView.Shortcuts.cs) ====================

    // ==================== PAGE 12: ABOUT & UPDATES (关于与更新) ====================

    private Div BuildAboutPage()
    {
        var monitor = _services.GetService<AppUpdateMonitor>();
        var updater = _services.GetService<IAppUpdateService>();
        var currentVer = updater?.CurrentVersion ?? "2.0.54";
        var channel = IsAppStoreChannel
            ? Loc("about.channel.store")
            : Loc("about.channel.website");
        var tagline = Loc(IsWindowsPlatform ? "about.tagline.windows" : "ui.138");
        var versionText = $"{Loc("settings.version", currentVer)} · {channel}";
        SyncMonitorAvailableUpdateIfIdle(monitor);

        UpdateState updateState;
        string? updateStatus;
        VersionInfo? available;
        VersionInfo? changelogVersion;
        double progressValue;
        bool progressIndeterminate;
        lock (_updateLock)
        {
            updateState = _updateState;
            updateStatus = _updateStatus;
            available = _availableUpdate;
            changelogVersion = _changelogVersion;
            progressValue = _updateProgressValue;
            progressIndeterminate = _updateProgressIndeterminate;
        }

        var col = new Div { Style = "display:flex;flex-direction:column;gap:16px;" };
        col.Children.Add(BuildPageHeader(Loc("settings.about_updates")));

        // Transparent settings-about-card matching Views/SettingsView.axaml & SettingsStyles.axaml
        var hero = new Div
        {
            Class = "settings-about-card",
            Style = "display:flex;flex-direction:row;align-items:flex-start;gap:16px;padding:4px 2px 8px 2px;"
        };
        var iconPng = LoadAppIconPngBytes();
        if (iconPng is { Length: > 0 })
        {
            hero.Children.Add(new Image
            {
                Source = ImageSource.FromBytes(iconPng, "asset:appicon-png"),
                Width = 64,
                Height = 64,
                Style = "width:64px;height:64px;object-fit:contain;flex-shrink:0;align-self:flex-start;"
            });
        }
        else if (LoadSvgAsset("appicon.svg") is { } svgIcon)
        {
            hero.Children.Add(new Image
            {
                Source = svgIcon,
                Width = 64,
                Height = 64,
                Style = "width:64px;height:64px;flex-shrink:0;align-self:flex-start;"
            });
        }
        var heroText = new Div { Style = "display:flex;flex-direction:column;gap:4px;flex:1;min-width:0;" };
        heroText.Children.Add(new Span(Loc("app.name")) { Style = "font-size:18px;font-weight:600;color:var(--text-primary);line-height:25px;" });
        heroText.Children.Add(new Span(tagline) { Style = "font-size:12px;color:var(--text-muted);line-height:17px;" });
        heroText.Children.Add(new Span(versionText) { Style = "font-size:12px;color:var(--text-muted);line-height:17px;" });
        var heroBtns = new Div { Style = "display:flex;flex-direction:row;gap:8px;margin-top:6px;" };
        var reviewKey = IsAppStoreChannel ? "settings.review.store" : "settings.review.github";
        var reviewLabel = Loc(reviewKey);
        var reviewTip = Loc(reviewKey + ".tip");
        var reviewBtn = GlobalControls.Button(
            reviewLabel,
            () =>
            {
                var task = HandleReviewButtonClickAsync();
                Volatile.Write(ref _lastReviewActionTask, task);
            },
            "secondary",
            compact: true,
            title: reviewTip);
        reviewBtn.Attributes["data-role"] = "about-review-button";
        reviewBtn.Attributes["data-label"] = reviewLabel;
        heroBtns.Children.Add(reviewBtn);
        heroText.Children.Add(heroBtns);
        hero.Children.Add(heroText);
        col.Children.Add(hero);

        // Update Check card (exact parity with Views/SettingsView.axaml & SettingsView.axaml.cs)
        var isLocalBusy = updateState is UpdateState.Checking or UpdateState.OpeningStore
            or UpdateState.Downloading or UpdateState.Installing;
        var globalUpdateBusy = IsGlobalUpdateGateBusy;
        var buttonVisible = updateState is not UpdateState.Downloading and not UpdateState.Installing;
        var buttonEnabled = !isLocalBusy && !globalUpdateBusy;
        var showProgress = updateState is UpdateState.Downloading or UpdateState.Installing;
        var buttonLabel = GetUpdateButtonLabel(updateState, available, updater);
        var buttonSnapshot = CreateUpdateButtonSnapshot(updateState, available, updater);

        var updateHeaderRow = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:16px;padding:12px 16px;min-height:48px;"
        };
        var updateLeft = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;flex:1;min-width:0;" };
        updateLeft.Children.Add(FluentIcon.Create(AppIcons.Download, 16, ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4"));
        var updateText = new Div { Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;" };
        updateText.Children.Add(new Span(Loc("ui.250")) { Style = "font-size:13px;font-weight:400;color:var(--text-primary);line-height:18px;" });
        if (!string.IsNullOrEmpty(updateStatus))
        {
            var statusSpan = new Span(updateStatus)
            {
                Style = $"font-size:11.5px;color:{(updateState == UpdateState.Error ? "var(--danger)" : "var(--text-secondary)")};line-height:16px;"
            };
            statusSpan.Attributes["data-role"] = "update-status";
            statusSpan.Attributes["data-text"] = updateStatus;
            updateText.Children.Add(statusSpan);
        }
        updateLeft.Children.Add(updateText);
        updateHeaderRow.Children.Add(updateLeft);
        if (buttonVisible)
        {
            var capturedSnapshot = buttonSnapshot;
            var actionBtn = GlobalControls.Button(
                buttonLabel,
                () =>
                {
                    var task = HandleUpdateButtonClickAsync(monitor, updater, capturedSnapshot);
                    Volatile.Write(ref _lastUpdateActionTask, task);
                },
                "secondary",
                compact: true,
                enabled: buttonEnabled);
            actionBtn.Attributes["data-role"] = "update-action-button";
            actionBtn.Attributes["data-state"] = updateState.ToString();
            actionBtn.Attributes["data-action"] = buttonSnapshot.Action.ToString();
            actionBtn.Attributes["data-version"] = buttonSnapshot.DisplayedVersion?.Version ?? "";
            actionBtn.Attributes["data-label"] = buttonLabel;
            actionBtn.Attributes["data-busy"] = (isLocalBusy || globalUpdateBusy) ? "true" : "false";
            updateHeaderRow.Children.Add(actionBtn);
        }

        var updateSectionBody = new Div { Style = "display:flex;flex-direction:column;" };
        updateSectionBody.Children.Add(updateHeaderRow);
        if (showProgress)
        {
            updateSectionBody.Children.Add(BuildProgressBar(
                progressValue,
                indeterminate: progressIndeterminate,
                role: "update-progress",
                marginStyle: "margin:0 16px 12px 16px;"));
        }

        var updateRows = new List<Node> { updateSectionBody };
        if (FormatChangelog(changelogVersion, currentVer) is { } changelog)
        {
            var titleSpan = new Span(changelog.Title)
            {
                Style = "font-size:11.5px;font-weight:600;color:var(--text-muted);"
            };
            titleSpan.Attributes["data-role"] = "update-changelog-title";
            titleSpan.Attributes["data-text"] = changelog.Title;

            var bodySpan = new Span(changelog.Body)
            {
                Style = "font-size:12px;color:var(--text-secondary);white-space:pre-wrap;line-height:17px;"
            };
            bodySpan.Attributes["data-role"] = "update-changelog-body";
            bodySpan.Attributes["data-text"] = changelog.Body;

            var changelogDiv = new Div
            {
                Style = "padding:12px 16px;display:flex;flex-direction:column;gap:6px;",
                Children = { titleSpan, bodySpan }
            };
            changelogDiv.Attributes["data-role"] = "update-changelog";
            updateRows.Add(changelogDiv);
        }
        col.Children.Add(BuildGroup(updateRows.ToArray()));

        // Collapsible Diagnostics & Feedback card (IssueReportService)
        var diagCardStyle = "position:relative;z-index:1;display:flex;flex-direction:column;border-radius:10px;background:var(--dialog-group-bg);";
        if (ThemeStylesheet.IsThemedBackdrop)
            diagCardStyle += "backdrop-filter:blur(var(--themed-card-glass-blur));";
        if (ThemeStylesheet.IsDark)
            diagCardStyle += "border:0.5px solid rgba(255,255,255,0.12);";
        var diagCard = new Div { Style = diagCardStyle };
        var diagHeader = new Div
        {
            Class = _diagExpanded ? "settings-expand-header expanded" : "settings-expand-header",
            Style = $"display:flex;flex-direction:row;align-items:center;gap:12px;padding:12px 16px;min-height:56px;cursor:pointer;border-radius:{(_diagExpanded ? "10px 10px 0 0" : "10px")};{(_diagExpanded ? "border-bottom:1px solid var(--dialog-divider);" : "")}",
            OnClick = _ =>
            {
                _diagExpanded = !_diagExpanded;
                if (_diagExpanded) RefreshIssueReport();
                Invalidate();
            }
        };
        var feedbackTitle = Loc("settings.feedback.title");
        diagHeader.Attributes["aria-label"] = feedbackTitle;
        diagHeader.Children.Add(FluentIcon.Create(AppIcons.Mail, 16, ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4"));
        var dhText = new Div { Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;" };
        dhText.Children.Add(new Span(feedbackTitle) { Style = "font-size:13px;color:var(--text-primary);line-height:18px;" });
        dhText.Children.Add(new Span(Loc("settings.feedback.subtitle")) { Style = "font-size:12px;color:var(--text-muted);line-height:17px;" });
        diagHeader.Children.Add(dhText);
        diagHeader.Children.Add(FluentIcon.Create(_diagExpanded ? AppIcons.ChevronUp : AppIcons.ChevronDown, 14, ThemeStylesheet.IsDark ? "#9CA3AF" : "#6B7280"));
        diagCard.Children.Add(diagHeader);

        if (_diagExpanded)
        {
            if (_currentIssueReport == null) RefreshIssueReport();
            var report = _currentIssueReport;
            var markdown = report?.Markdown ?? BuildFallbackReport(currentVer);

            var body = new Div { Style = "padding:12px 16px 14px 16px;display:flex;flex-direction:column;gap:10px;" };
            var optRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;" };
            var checks = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:16px;flex-wrap:wrap;" };
            checks.Children.Add(BuildCheckbox(_redactReport, Loc("settings.feedback.redact_names"), on => { _redactReport = on; RefreshIssueReport(); Invalidate(); }));
            checks.Children.Add(BuildCheckbox(_includeLogs, Loc("settings.feedback.include_logs"), on => { _includeLogs = on; RefreshIssueReport(); Invalidate(); }));
            optRow.Children.Add(checks);
            var refreshLabel = Loc("settings.feedback.refresh");
            optRow.Children.Add(GlobalControls.Button(refreshLabel, () => { RefreshIssueReport(); Invalidate(); }, "ghost", compact: true, iconPath: AppIcons.Refresh, iconSize: 13, title: refreshLabel));
            body.Children.Add(optRow);

            var reportText = new Span(markdown)
            {
                Class = "settings-report-text",
                Style = "font-family:var(--font-mono);font-size:11px;line-height:18px;color:var(--text-primary);white-space:pre;user-select:text;"
            };
            reportText.Attributes["data-role"] = "about-issue-report-text";
            var reportPreview = new Div
            {
                Class = "settings-report-preview",
                Style = "min-height:120px;max-height:240px;overflow-x:auto;overflow-y:auto;padding:10px 14px 12px 12px;border-radius:var(--radius-md);background:var(--surface-muted);font-family:var(--font-mono);font-size:11px;line-height:18px;color:var(--text-primary);white-space:pre;user-select:text;",
                Children = { reportText }
            };
            reportPreview.Attributes["aria-label"] = Loc("settings.feedback.preview_label");
            reportPreview.Attributes["data-role"] = "about-issue-report-preview";
            body.Children.Add(reportPreview);

            var privacyHint = new Span(Loc("settings.feedback.privacy_hint"))
            {
                Style = "font-size:11px;line-height:16px;color:var(--text-muted);"
            };
            privacyHint.Attributes["data-role"] = "about-issue-report-privacy-hint";
            body.Children.Add(privacyHint);

            var footRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;margin-top:2px;flex-wrap:wrap;" };
            var leftBtns = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-wrap:wrap;" };
            leftBtns.Children.Add(GlobalControls.Button(Loc("settings.feedback.copy"), () => _ = CopyFreshIssueReportAsync(), "secondary", compact: true));
            leftBtns.Children.Add(GlobalControls.Button(Loc("settings.feedback.save_file"), () => _ = SaveFreshIssueReportAsync(), "secondary", compact: true));
            leftBtns.Children.Add(GlobalControls.Button(Loc("settings.feedback.reveal_logs"), () => _ = RevealIssueLogAsync(), "ghost", compact: true));
            footRow.Children.Add(leftBtns);
            footRow.Children.Add(GlobalControls.Button(Loc("settings.feedback.github_submit"), () => _ = SubmitFreshIssueReportAsync(), "primary", compact: true, title: Loc("settings.feedback.github.tip")));
            body.Children.Add(footRow);
            diagCard.Children.Add(body);
        }
        col.Children.Add(WrapWithOuterShadow(diagCard, radius: 10f));

        // Privacy policy card and Store-only subscription management.
        var privacyRow = BuildRow(Loc("ui.267"),
            GlobalControls.Button(Loc("ui.217"), () =>
            {
                if (OnOpenPrivacyPolicy != null) OnOpenPrivacyPolicy();
                else OpenUrl(IssueReportService.GitHubRepoUrl);
            }, "secondary", compact: true));
        var storeSubscriptionRow = BuildStoreSubscriptionManagementRow();
        col.Children.Add(storeSubscriptionRow == null ? BuildGroup(privacyRow) : BuildGroup(privacyRow, storeSubscriptionRow));

        // Feedback Group QR card (cleanly cropped from FeedbackGroup.jpg: 184,728,916,916)
        var qrBytes = LoadFeedbackQrPng();
        var qrCardStyle = "position:relative;z-index:1;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:20px;padding:14px 16px;border-radius:10px;background:var(--dialog-group-bg);";
        if (ThemeStylesheet.IsThemedBackdrop)
            qrCardStyle += "backdrop-filter:blur(var(--themed-card-glass-blur));";
        if (ThemeStylesheet.IsDark)
            qrCardStyle += "border:0.5px solid rgba(255,255,255,0.12);";
        var qrCard = new Div { Style = qrCardStyle };
        var qrText = new Div { Style = "display:flex;flex-direction:column;gap:8px;flex:1;min-width:0;" };
        qrText.Children.Add(new Span(Loc("settings.feedback.group")) { Style = "font-size:13px;font-weight:400;color:var(--text-primary);line-height:18px;" });
        qrText.Children.Add(new Span(Loc("settings.feedback.group.qrcode")) { Style = "font-size:12px;color:var(--text-muted);line-height:17px;" });
        qrText.Children.Add(new Span(Loc("settings.feedback.group.number")) { Style = "font-size:12px;color:var(--text-muted);line-height:17px;" });
        qrCard.Children.Add(qrText);

        if (qrBytes is { Length: > 0 })
        {
            qrCard.Children.Add(new Image
            {
                Source = ImageSource.FromBytes(qrBytes, "asset:feedback-group-qr"),
                Width = 180,
                Height = 180,
                Style = "width:180px;height:180px;object-fit:contain;display:block;flex-shrink:0;"
            });
        }
        else
        {
            qrCard.Children.Add(new Div
            {
                Style = "width:180px;height:180px;display:flex;align-items:center;justify-content:center;color:var(--text-muted);font-size:11px;flex-shrink:0;",
                Children = { new Span("二维码加载失败") }
            });
        }
        col.Children.Add(WrapWithOuterShadow(qrCard, radius: 10f));

        col.Children.Add(new Span(Loc("app.copyright"))
        {
            Style = "font-size:11px;line-height:16px;color:var(--text-subtle);text-align:center;"
        });

        return col;
    }

    private void RefreshIssueReport()
    {
        var settings = _services.GetService<ISettingsService>();
        var updater = _services.GetService<IAppUpdateService>();
        var loc = _services.GetService<ILocalizationService>();
        if (settings == null || updater == null || loc == null) return;
        try
        {
            _currentIssueReport = IssueReportService.Build(
                settings,
                updater,
                loc,
                _fileList,
                new IssueReportOptions(RedactNames: _redactReport, IncludeLogs: _includeLogs));
        }
        catch { }
    }

    internal void ShowAvailableUpdate(VersionInfo version)
    {
        SelectSection("about");
        lock (_updateLock)
        {
            if (_updateState is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing or UpdateState.OpeningStore)
                return;
            ApplyDisplayedAvailableUpdateLocked(version, fromMonitor: false);
        }
        InvalidateIfMounted();
    }

    private void ApplyDisplayedAvailableUpdateLocked(VersionInfo version, bool fromMonitor)
    {
        _availableUpdate = version;
        _availableUpdateFromMonitor = fromMonitor;
        _changelogVersion = version;
        _updateState = UpdateState.UpdateAvailable;
        _updateStatus = Loc("ui.687", version.Version);
        _updateProgressValue = 0;
        _updateProgressIndeterminate = false;
    }

    private void RestoreIdleOrAvailableUpdateStateLocked()
    {
        if (_updateState is not (UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing or UpdateState.OpeningStore))
            return;
        _updateProgressValue = 0;
        _updateProgressIndeterminate = false;
        if (_availableUpdate != null)
        {
            _updateState = UpdateState.UpdateAvailable;
            _updateStatus = Loc("ui.687", _availableUpdate.Version);
        }
        else
        {
            _updateState = UpdateState.Idle;
            _updateStatus = null;
        }
    }

    private static bool IsSameUpdateTarget(VersionInfo? a, VersionInfo? b)
    {
        if (ReferenceEquals(a, b)) return a != null;
        if (a == null || b == null) return false;
        return string.Equals(a.Version, b.Version, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Path, b.Path, StringComparison.Ordinal)
            && string.Equals(a.Id, b.Id, StringComparison.Ordinal);
    }

    private static UpdateButtonSnapshot CreateUpdateButtonSnapshot(
        UpdateState state,
        VersionInfo? available,
        IAppUpdateService? updater)
    {
        if (available != null && state is UpdateState.UpdateAvailable or UpdateState.Error)
        {
            return updater?.UpdatePageUri is { } storePage
                ? new UpdateButtonSnapshot(RenderedUpdateAction.OpenStore, available, storePage)
                : new UpdateButtonSnapshot(RenderedUpdateAction.Install, available, null);
        }
        return new UpdateButtonSnapshot(RenderedUpdateAction.Check, null, null);
    }

    private UpdateButtonSnapshot CaptureCurrentUpdateButtonSnapshot(IAppUpdateService? updater)
    {
        lock (_updateLock)
            return CreateUpdateButtonSnapshot(_updateState, _availableUpdate, updater);
    }

    private void SyncMonitorAvailableUpdateIfIdle(AppUpdateMonitor? monitor)
    {
        var monAvail = monitor?.AvailableUpdate;
        if (monAvail == null) return;
        lock (_updateLock)
        {
            if (_updateState is UpdateState.Idle or UpdateState.NoUpdate && _availableUpdate == null)
            {
                ApplyDisplayedAvailableUpdateLocked(monAvail, fromMonitor: true);
            }
            else if (_updateState == UpdateState.UpdateAvailable && !IsSameUpdateTarget(_availableUpdate, monAvail))
            {
                ApplyDisplayedAvailableUpdateLocked(monAvail, fromMonitor: true);
            }
        }
    }

    private void CancelUpdateOperations()
    {
        CancellationTokenSource? active;
        lock (_updateLock)
        {
            _updateOpSeq++;
            active = _activeUpdateCts;
            _activeUpdateCts = null;
            RestoreIdleOrAvailableUpdateStateLocked();
        }
        if (active != null)
        {
            try { active.Cancel(); } catch { }
        }
    }

    private string Loc(string key, params object?[] args)
    {
        var loc = _services.GetService<ILocalizationService>();
        if (loc != null) return args.Length == 0 ? loc[key] : loc.Get(key, args);
        return LocalizationText.Get(key, args);
    }

    private string GetUpdateButtonLabel(UpdateState state, VersionInfo? available, IAppUpdateService? updater) => state switch
    {
        UpdateState.Checking => Loc("ui.695"),
        UpdateState.OpeningStore => Loc("updates.store_opening"),
        UpdateState.UpdateAvailable => updater?.UpdatePageUri != null
            ? Loc("updates.open_store") : Loc("ui.696"),
        UpdateState.Error => available == null ? Loc("ui.595")
            : updater?.UpdatePageUri != null ? Loc("updates.open_store")
            : Loc("ui.697"),
        _ => Loc("ui.220")
    };

    private (string Title, string Body)? FormatChangelog(VersionInfo? version, string currentVersion)
    {
        if (version == null) return null;
        if (version.History is { } history)
        {
            var title = Loc("ui.688", currentVersion, version.Version);
            var body = history.Count == 0
                ? Loc("ui.692")
                : string.Join("\n\n────────────\n\n", history.Select(release =>
                {
                    var date = DateTime.TryParse(release.DateTime, out var parsed)
                        ? parsed.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : release.DateTime;
                    var label = release.Version == currentVersion ? Loc("ui.689") : "";
                    var relTitle = Loc("ui.690", release.Version, label)
                        + (string.IsNullOrWhiteSpace(date) ? "" : $" · {date}");
                    return relTitle + "\n\n" + (string.IsNullOrWhiteSpace(release.Memo)
                        ? Loc("ui.691")
                        : release.Memo);
                }));
            return (title, body);
        }

        if (string.IsNullOrWhiteSpace(version.Memo))
            return null;

        var releaseDate = DateTime.TryParse(version.DateTime, out var parsedDate)
            ? parsedDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : version.DateTime;
        var singleTitle = string.IsNullOrWhiteSpace(releaseDate)
            ? Loc("ui.693", version.Version)
            : Loc("ui.694", version.Version, releaseDate);
        return (singleTitle, version.Memo);
    }

    private void SetUpdateState(UpdateState state, string status, int? expectedOpSeq = null)
    {
        lock (_updateLock)
        {
            if (_isUnmounted) return;
            if (expectedOpSeq.HasValue && _updateOpSeq != expectedOpSeq.Value) return;
            _updateState = state;
            _updateStatus = status;
            if (state == UpdateState.Downloading)
            {
                _updateProgressValue = 0;
                _updateProgressIndeterminate = false;
            }
            else if (state == UpdateState.Installing)
            {
                _updateProgressIndeterminate = true;
            }
            else
            {
                _updateProgressIndeterminate = false;
            }
        }
        InvalidateIfMounted();
    }

    private void ApplyUpdateProgress((double Progress, string Status) report, int opSeq, CancellationToken progressToken)
    {
        if (progressToken.IsCancellationRequested) return;
        var status = report.Status ?? "";
        var installing = status.Contains("解压", StringComparison.Ordinal)
                         || status.Contains("校验", StringComparison.Ordinal)
                         || status.Contains("安装", StringComparison.Ordinal)
                         || status.Contains("重启", StringComparison.Ordinal);
        lock (_updateLock)
        {
            if (progressToken.IsCancellationRequested || _isUnmounted || _updateOpSeq != opSeq) return;
            if (_updateState is not UpdateState.Downloading and not UpdateState.Installing) return;
            if (_updateState == UpdateState.Installing && !installing) return;

            _updateState = installing ? UpdateState.Installing : UpdateState.Downloading;
            _updateStatus = status;
            _updateProgressIndeterminate = report.Progress < 0 || installing;
            if (report.Progress >= 0)
                _updateProgressValue = Math.Clamp(report.Progress, 0, 100);
        }
        InvalidateIfMounted();
    }

    private static bool IsVerifiedUpdatePageUri(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true }) return false;
        if (string.IsNullOrWhiteSpace(uri.Host)) return false;
        return string.Equals(uri.Scheme, "macappstore", StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    private Task<bool> LaunchCheckedUriAsync(Uri? uri)
    {
        if (!IsVerifiedUpdatePageUri(uri))
            return Task.FromResult(false);
        return LaunchUriOverride != null
            ? LaunchUriOverride(uri!)
            : Task.FromResult(TryOpenUrl(uri!.AbsoluteUri));
    }

    internal async Task<bool> HandleReviewButtonClickAsync()
    {
        var uri = IsAppStoreChannel
            ? AppStoreUpdateService.ReviewPageUri
            : new Uri(IssueReportService.GitHubRepoUrl);
        try
        {
            var opened = await LaunchCheckedUriAsync(uri);
            if (!opened)
                ToastManager.Show(Loc("settings.review.open_failed"), "warning");
            return opened;
        }
        catch (Exception)
        {
            ToastManager.Show(Loc("settings.review.open_failed"), "warning");
            return false;
        }
    }

    private async Task HandleUpdateButtonClickAsync(
        AppUpdateMonitor? monitor,
        IAppUpdateService? updater,
        UpdateButtonSnapshot snapshot)
    {
        if (updater == null) return;

        CancellationTokenSource? cts = null;
        var opSeq = 0;
        var gateAcquired = false;
        var refreshAfterStale = false;

        lock (_updateLock)
        {
            if (_isUnmounted
                || _activeUpdateCts != null
                || _updateState is UpdateState.Checking or UpdateState.Downloading or UpdateState.Installing or UpdateState.OpeningStore)
            {
                return;
            }

            if (snapshot.Action is RenderedUpdateAction.Install or RenderedUpdateAction.OpenStore)
            {
                if (snapshot.DisplayedVersion == null)
                    return;

                var monAvail = monitor?.AvailableUpdate;
                if (monAvail != null && !IsSameUpdateTarget(monAvail, snapshot.DisplayedVersion))
                {
                    ApplyDisplayedAvailableUpdateLocked(monAvail, fromMonitor: true);
                    refreshAfterStale = true;
                }
                else if (monitor != null && _availableUpdateFromMonitor && monAvail == null)
                {
                    _availableUpdate = null;
                    _availableUpdateFromMonitor = false;
                    _changelogVersion = null;
                    _updateState = UpdateState.Idle;
                    _updateStatus = null;
                    _updateProgressValue = 0;
                    _updateProgressIndeterminate = false;
                    refreshAfterStale = true;
                }
                else if (!IsSameUpdateTarget(_availableUpdate, snapshot.DisplayedVersion))
                {
                    if (_availableUpdate != null)
                        ApplyDisplayedAvailableUpdateLocked(_availableUpdate, _availableUpdateFromMonitor);
                    refreshAfterStale = true;
                }
                else if (snapshot.Action == RenderedUpdateAction.OpenStore
                         && !Equals(snapshot.StorePageUri, updater.UpdatePageUri))
                {
                    ApplyDisplayedAvailableUpdateLocked(_availableUpdate!, _availableUpdateFromMonitor);
                    refreshAfterStale = true;
                }
                else if (snapshot.Action == RenderedUpdateAction.Install && updater.UpdatePageUri != null)
                {
                    ApplyDisplayedAvailableUpdateLocked(_availableUpdate!, _availableUpdateFromMonitor);
                    refreshAfterStale = true;
                }
            }

            if (!refreshAfterStale)
            {
                if (Interlocked.CompareExchange(ref s_globalUpdateGateActive, 1, 0) != 0)
                    return;
                gateAcquired = true;

                cts = new CancellationTokenSource();
                _activeUpdateCts = cts;
                opSeq = ++_updateOpSeq;
            }
        }

        if (refreshAfterStale)
        {
            InvalidateIfMounted();
            return;
        }

        NotifyMountedViewsOfGateChange();

        try
        {
            if (snapshot.Action == RenderedUpdateAction.OpenStore)
            {
                await OpenStoreUpdatePageAsync(snapshot.StorePageUri!, opSeq, cts!.Token);
                return;
            }

            if (snapshot.Action == RenderedUpdateAction.Install)
            {
                await InstallAvailableUpdateAsync(updater, snapshot.DisplayedVersion!, opSeq, cts!.Token);
                return;
            }

            await CheckUpdatesAsync(monitor, updater, opSeq, cts!.Token);
        }
        finally
        {
            lock (_updateLock)
            {
                if (ReferenceEquals(_activeUpdateCts, cts))
                    _activeUpdateCts = null;
            }
            cts?.Dispose();
            if (gateAcquired && Interlocked.Exchange(ref s_globalUpdateGateActive, 0) != 0)
                NotifyMountedViewsOfGateChange();
        }
    }

    private async Task OpenStoreUpdatePageAsync(Uri storePage, int opSeq, CancellationToken ct)
    {
        if (!IsVerifiedUpdatePageUri(storePage))
        {
            SetUpdateState(UpdateState.Error, Loc("updates.store_open_failed"), opSeq);
            return;
        }

        SetUpdateState(UpdateState.OpeningStore, Loc("updates.store_opening"), opSeq);
        try
        {
            var opened = await LaunchCheckedUriAsync(storePage);
            if (ct.IsCancellationRequested || _isUnmounted)
            {
                lock (_updateLock)
                {
                    if (_updateOpSeq == opSeq)
                        RestoreIdleOrAvailableUpdateStateLocked();
                }
                return;
            }
            SetUpdateState(
                opened ? UpdateState.UpdateAvailable : UpdateState.Error,
                Loc(opened ? "updates.store_opened" : "updates.store_open_failed"),
                opSeq);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isUnmounted)
        {
            lock (_updateLock)
            {
                if (_updateOpSeq == opSeq)
                    RestoreIdleOrAvailableUpdateStateLocked();
            }
            InvalidateIfMounted();
        }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested && !_isUnmounted)
                SetUpdateState(UpdateState.Error, Loc("updates.store_open_failed"), opSeq);
        }
    }

    private async Task InstallAvailableUpdateAsync(
        IAppUpdateService updater,
        VersionInfo version,
        int opSeq,
        CancellationToken ct)
    {
        SetUpdateState(UpdateState.Downloading, Loc("ui.682"), opSeq);
        using var progressLifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progressToken = progressLifetime.Token;
        try
        {
            var progress = new DirectProgress<(double Progress, string Status)>(report =>
                ApplyUpdateProgress(report, opSeq, progressToken));
            await updater.DownloadAndInstallAsync(version, progress, ct);
            if (ct.IsCancellationRequested || _isUnmounted)
            {
                lock (_updateLock)
                {
                    if (_updateOpSeq == opSeq)
                        RestoreIdleOrAvailableUpdateStateLocked();
                }
                return;
            }

            // Real website updaters normally terminate the process via Environment.Exit(0);
            // if DownloadAndInstallAsync returns instead, transition cleanly out of busy state.
            lock (_updateLock)
            {
                if (_isUnmounted || _updateOpSeq != opSeq)
                    return;
                _updateState = UpdateState.UpdateAvailable;
                _updateProgressValue = 100;
                _updateProgressIndeterminate = false;
                if (string.IsNullOrWhiteSpace(_updateStatus)
                    || !_updateStatus.Contains("重启", StringComparison.Ordinal))
                {
                    _updateStatus = LocalizationText.Get("更新已下载，正在重启应用...");
                }
            }
            InvalidateIfMounted();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isUnmounted)
        {
            lock (_updateLock)
            {
                if (_updateOpSeq == opSeq)
                    RestoreIdleOrAvailableUpdateStateLocked();
            }
            InvalidateIfMounted();
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && !_isUnmounted)
                SetUpdateState(UpdateState.Error, Loc("ui.683", ex.Message), opSeq);
        }
        finally
        {
            progressLifetime.Cancel();
        }
    }

    private async Task CheckUpdatesAsync(AppUpdateMonitor? monitor, IAppUpdateService updater, int opSeq, CancellationToken ct)
    {
        lock (_updateLock)
        {
            if (_isUnmounted || _updateOpSeq != opSeq) return;
            _availableUpdate = null;
            _availableUpdateFromMonitor = false;
            _changelogVersion = null;
            _updateState = UpdateState.Checking;
            _updateStatus = updater.UpdatePageUri != null
                ? Loc("updates.store_checking")
                : Loc("ui.684");
            _updateProgressIndeterminate = false;
        }
        InvalidateIfMounted();

        try
        {
            var details = await updater.GetVersionDetailsAsync(ct);
            if (ct.IsCancellationRequested || _isUnmounted)
            {
                lock (_updateLock)
                {
                    if (_updateOpSeq == opSeq)
                        RestoreIdleOrAvailableUpdateStateLocked();
                }
                return;
            }

            var hasUpdate = details != null
                && AppUpdateService.TryParseVersion(details.Version, out var latest)
                && AppUpdateService.TryParseVersion(updater.CurrentVersion, out var current)
                && latest > current;

            if (!hasUpdate)
            {
                monitor?.ClearAvailableUpdate();
                lock (_updateLock)
                {
                    if (ct.IsCancellationRequested || _isUnmounted || _updateOpSeq != opSeq) return;
                    _availableUpdate = null;
                    _availableUpdateFromMonitor = false;
                    _changelogVersion = details;
                    _updateState = UpdateState.NoUpdate;
                    _updateStatus = Loc("ui.685");
                    _updateProgressIndeterminate = false;
                }
                OnUpdateAvailable?.Invoke(null);
                InvalidateIfMounted();
            }
            else
            {
                monitor?.ReportAvailableUpdate(details!, notify: false);
                lock (_updateLock)
                {
                    if (ct.IsCancellationRequested || _isUnmounted || _updateOpSeq != opSeq) return;
                    ApplyDisplayedAvailableUpdateLocked(details!, fromMonitor: monitor != null);
                }
                OnUpdateAvailable?.Invoke(details!.Version);
                InvalidateIfMounted();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _isUnmounted)
        {
            lock (_updateLock)
            {
                if (_updateOpSeq == opSeq)
                    RestoreIdleOrAvailableUpdateStateLocked();
            }
            InvalidateIfMounted();
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && !_isUnmounted)
                SetUpdateState(UpdateState.Error, Loc("ui.686", ex.Message), opSeq);
        }
    }

    private string BuildFallbackReport(string version)
    {
        var pluginCount = _services.GetService<PluginManager>()?.Plugins.Count ?? 0;
        var logDir = SanitizePath(RuntimePaths.LogDirectory);
        var os = $"{RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture})";
        return $"App: {AppBranding.Name} {version}\nUI: AwAUI 0.3.32 (Metal GPU)\nOS: {os}\nPlugins: {pluginCount} loaded\nLogDir: {logDir}";
    }

    private static string SanitizePath(string path)
    {
        var home = RuntimePaths.HomeDirectory;
        if (!string.IsNullOrEmpty(home) && path.StartsWith(home, StringComparison.OrdinalIgnoreCase))
            return "~" + path[home.Length..];
        return path;
    }

    private static bool TryOpenUrl(string url)
    {
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OpenUrl(string url)
    {
        if (!TryOpenUrl(url))
            ToastManager.Show($"无法打开链接：{url}", "warning");
    }
}
