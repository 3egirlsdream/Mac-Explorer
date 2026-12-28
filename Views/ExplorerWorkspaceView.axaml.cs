using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class ExplorerWorkspaceView : UserControl, ILivePreviewWorkspace, IDisposable
{
    private readonly MemoryDiagnosticLifetime? _memoryLifetime;
    private readonly ISettingsService? _settings;
    public static readonly StyledProperty<bool> ForceCompactProperty =
        AvaloniaProperty.Register<ExplorerWorkspaceView, bool>(nameof(ForceCompact));

    public static readonly DirectProperty<ExplorerWorkspaceView, bool> IsCompactProperty =
        AvaloniaProperty.RegisterDirect<ExplorerWorkspaceView, bool>(
            nameof(IsCompact),
            view => view.IsCompact);

    public static readonly StyledProperty<bool> IsLivePreviewEnabledProperty =
        AvaloniaProperty.Register<ExplorerWorkspaceView, bool>(nameof(IsLivePreviewEnabled));

    private ExplorerTabViewModel? _tab;
    private bool _isCompact;
    private bool _isPageSearchExpanded;
    private bool _isRestoringSearch;
    private bool _isSwitchingTab;
    private int _infoDrawerSnapGeneration;
    private bool _resizingPreview;
    private double _normalPreviewWidth = 380;
    private double _pendingPreviewWidth;
    private bool _previewResizeFramePending;
    private bool _disposed;
    private bool _windowVisible = true;
    private long _activationGeneration;
    private IPointer? _zoomSliderPointer;
    private IPointer? _sidebarResizePointer;
    private double _sidebarResizeStartX;
    private double _sidebarResizeStartWidth;
    private int _sidebarWidth;
    private int? _sidebarDragWidth;
    private bool _singleSidebarOpen;
    private bool _appliedForceCompact;
    private bool _hasVisibleTaskButton;
    private WindowBackgroundTheme? _backgroundThemeController;

    private bool _toolbarChromeLoaded;
    private Grid? _navigationRow;
    private BreadcrumbBar? _breadcrumbControl;
    private Grid? _searchControls;
    private AppButton? _searchToggleButton;
    private Grid? _searchHost;
    private TextBox? _searchBox;
    private AppButton? _searchClearButton;
    private Border? _toolbarSurface;
    private FinderToolbar? _toolbarControl;

    private bool _infoPanelPaneLoaded;
    private Grid? _infoPanelPane;
    private Border? _infoPanelResizeHandle;
    private ContentControl? _infoPanelHost;
    private Border? _inactivePreviewPlaceholder;

    private Slider? _thumbnailZoomSlider;
    private TextBlock? _thumbnailZoomValueLabel;
    private AppButton? _thumbnailZoomDecreaseButton;
    private AppButton? _thumbnailZoomIncreaseButton;
    private Button? _gridLayoutStandardButton;
    private Button? _gridLayoutCompactButton;
    private Button? _gridLayoutWaterfallButton;
    private StackPanel? _gridDensitySection;
    private Button? _gridDensityUltraCompactButton;
    private Button? _gridDensityCompactButton;
    private Button? _gridDensityComfortableButton;

    public event Action<ExplorerTabViewModel>? WorkspaceActivated;
    internal event Action<ExplorerWorkspaceView>? TaskPanelRequested;
    internal event Action<bool>? SingleSidebarOpenChanged;
    internal event Action? ToolbarPopupStateChanged;
    internal AppButton StatusTaskButton => TaskButton;
    internal AnimatedProgressBar StatusTaskProgressBar => TaskProgressBar;

    public ExplorerWorkspaceView() : this(null) { }

    internal ExplorerWorkspaceView(ISettingsService? settings)
    {
        _settings = settings;
        _singleSidebarOpen = WorkspaceSidebarPreferences.IsOpen(_settings);
        _memoryLifetime = MemoryDiagnostics.Track(this, DiagnosticObjectKind.Workspace);
        InitializeComponent();
        InfoDrawer.TemplateApplied += (_, e) =>
        {
            if (e.NameScope.Find<Panel>("PART_PaneRoot") is { } paneRoot)
                paneRoot.ClipToBounds = false;
        };
        SidebarSplitView.PropertyChanged += (_, change) =>
        {
            if (change.Property != SplitView.IsPaneOpenProperty) return;
            var open = SidebarSplitView.IsPaneOpen;
            if (!open) FinishSidebarResize();
            PseudoClasses.Set(":sidebar-rail", !open);
            SidebarControl.SetRailMode(!open);
            SyncFileListCardMargins();
        };
        SyncSidebarOpenState();
        SidebarControl.SidebarToggleRequested += ToggleSidebar;
        ThumbnailZoomPopup.ContentLoaded += OnThumbnailZoomPopupLoaded;
        ApplySidebarAppearance();
        ActualThemeVariantChanged += (_, _) => ApplySidebarAppearance();
        AddHandler(PointerPressedEvent, OnWorkspacePointerPressed,
            RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(GotFocusEvent, OnWorkspaceGotFocus,
            RoutingStrategies.Bubble, handledEventsToo: true);
        SizeChanged += OnWorkspaceSizeChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_disposed) return;
        _backgroundThemeController = WindowBackgroundTheme.GetController(this);
        if (_backgroundThemeController != null)
            _backgroundThemeController.FrameChanged += OnBackgroundThemeFrameChanged;
        ApplySidebarAppearance();
        if (_settings == null) return;
        _settings.SettingChanged += OnSidebarWidthSettingChanged;
        OnSidebarWidthSettingChanged(WorkspaceSidebarPreferences.WidthKey);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_backgroundThemeController != null)
        {
            _backgroundThemeController.FrameChanged -= OnBackgroundThemeFrameChanged;
            _backgroundThemeController = null;
        }
        ThumbnailZoomPopup.IsOpen = false;
        if (_settings != null) _settings.SettingChanged -= OnSidebarWidthSettingChanged;
        FinishSidebarResize();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnBackgroundThemeFrameChanged() => ApplySidebarAppearance();

    private void OnSidebarWidthSettingChanged(string key)
    {
        if (key != WorkspaceSidebarPreferences.WidthKey) return;
        _sidebarWidth = WorkspaceSidebarPreferences.GetWidth(_settings);
        InvalidateMeasure();
    }

    private void ApplySidebarAppearance()
    {
        var useLiveBackdropBlur = _backgroundThemeController?.IsActive == true;
        SidebarAppearance.Apply(SidebarSurface, ActualThemeVariant == ThemeVariant.Dark, useLiveBackdropBlur);
    }

    private void EnsureToolbarChrome()
    {
        if (_toolbarChromeLoaded || _disposed) return;
        if (!Resources.TryGetResource("ToolbarChromeTemplate", ActualThemeVariant, out var raw)
            || raw is not Avalonia.Controls.Templates.IControlTemplate template)
            return;

        _toolbarChromeLoaded = true;
        var built = template.Build(ToolbarChromeHost);
        if (built == null) return;

        var scope = built.NameScope;
        _navigationRow = scope.Find<Grid>("NavigationRow");
        _breadcrumbControl = scope.Find<BreadcrumbBar>("BreadcrumbControl");
        _searchControls = scope.Find<Grid>("SearchControls");
        _searchToggleButton = scope.Find<AppButton>("SearchToggleButton");
        _searchHost = scope.Find<Grid>("SearchHost");
        _searchBox = scope.Find<TextBox>("SearchBox");
        _searchClearButton = scope.Find<AppButton>("SearchClearButton");
        _toolbarSurface = scope.Find<Border>("ToolbarSurface");
        _toolbarControl = scope.Find<FinderToolbar>("ToolbarControl");
        if (_toolbarControl != null)
            _toolbarControl.DropdownStateChanged += OnToolbarDropdownStateChanged;

        MutableOverlayNameScope.Register(this, "NavigationRow", _navigationRow);
        MutableOverlayNameScope.Register(this, "BreadcrumbControl", _breadcrumbControl);
        MutableOverlayNameScope.Register(this, "SearchControls", _searchControls);
        MutableOverlayNameScope.Register(this, "SearchToggleButton", _searchToggleButton);
        MutableOverlayNameScope.Register(this, "SearchHost", _searchHost);
        MutableOverlayNameScope.Register(this, "SearchBox", _searchBox);
        MutableOverlayNameScope.Register(this, "SearchClearButton", _searchClearButton);
        MutableOverlayNameScope.Register(this, "ToolbarSurface", _toolbarSurface);
        MutableOverlayNameScope.Register(this, "ToolbarControl", _toolbarControl);

        ToolbarChromeHost.Content = built.Result;
        var query = _tab?.FileList.SearchQuery ?? string.Empty;
        if (_searchBox != null && !string.Equals(_searchBox.Text, query, StringComparison.Ordinal))
            _searchBox.SetCurrentValue(TextBox.TextProperty, query);
        if (_searchClearButton != null)
            _searchClearButton.IsVisible = !string.IsNullOrWhiteSpace(query);
    }

    private void OnThumbnailZoomPopupLoaded()
    {
        _thumbnailZoomSlider = ThumbnailZoomPopup.FindContentControl<Slider>("ThumbnailZoomSlider");
        _thumbnailZoomValueLabel = ThumbnailZoomPopup.FindContentControl<TextBlock>("ThumbnailZoomValueLabel");
        _thumbnailZoomDecreaseButton = ThumbnailZoomPopup.FindContentControl<AppButton>("ThumbnailZoomDecreaseButton");
        _thumbnailZoomIncreaseButton = ThumbnailZoomPopup.FindContentControl<AppButton>("ThumbnailZoomIncreaseButton");
        _gridLayoutStandardButton = ThumbnailZoomPopup.FindContentControl<Button>("GridLayoutStandardButton");
        _gridLayoutCompactButton = ThumbnailZoomPopup.FindContentControl<Button>("GridLayoutCompactButton");
        _gridLayoutWaterfallButton = ThumbnailZoomPopup.FindContentControl<Button>("GridLayoutWaterfallButton");
        _gridDensitySection = ThumbnailZoomPopup.FindContentControl<StackPanel>("GridDensitySection");
        _gridDensityUltraCompactButton = ThumbnailZoomPopup.FindContentControl<Button>("GridDensityUltraCompactButton");
        _gridDensityCompactButton = ThumbnailZoomPopup.FindContentControl<Button>("GridDensityCompactButton");
        _gridDensityComfortableButton = ThumbnailZoomPopup.FindContentControl<Button>("GridDensityComfortableButton");

        if (_thumbnailZoomSlider is { } slider)
        {
            slider.ValueChanged += OnThumbnailZoomValueChanged;
            slider.AddHandler(PointerPressedEvent, (_, e) =>
            {
                if (!e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) return;
                _zoomSliderPointer = e.Pointer;
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            slider.AddHandler(PointerReleasedEvent, (_, e) =>
            {
                if (ReferenceEquals(_zoomSliderPointer, e.Pointer)) CompleteThumbnailZoomGesture();
            }, RoutingStrategies.Bubble, handledEventsToo: true);
            slider.AddHandler(Thumb.DragCompletedEvent, (_, _) => CompleteThumbnailZoomGesture(),
                RoutingStrategies.Bubble, handledEventsToo: true);
            slider.AddHandler(KeyUpEvent, (_, _) => CommitThumbnailZoomSize(),
                RoutingStrategies.Bubble, handledEventsToo: true);
            slider.LostFocus += (_, _) => CommitThumbnailZoomSize();
        }

        MutableOverlayNameScope.Register(this, "ThumbnailZoomSlider", _thumbnailZoomSlider);
        MutableOverlayNameScope.Register(this, "ThumbnailZoomValueLabel", _thumbnailZoomValueLabel);
        MutableOverlayNameScope.Register(this, "ThumbnailZoomDecreaseButton", _thumbnailZoomDecreaseButton);
        MutableOverlayNameScope.Register(this, "ThumbnailZoomIncreaseButton", _thumbnailZoomIncreaseButton);
        MutableOverlayNameScope.Register(this, "GridLayoutStandardButton", _gridLayoutStandardButton);
        MutableOverlayNameScope.Register(this, "GridLayoutCompactButton", _gridLayoutCompactButton);
        MutableOverlayNameScope.Register(this, "GridLayoutWaterfallButton", _gridLayoutWaterfallButton);
        MutableOverlayNameScope.Register(this, "GridDensitySection", _gridDensitySection);
        MutableOverlayNameScope.Register(this, "GridDensityUltraCompactButton", _gridDensityUltraCompactButton);
        MutableOverlayNameScope.Register(this, "GridDensityCompactButton", _gridDensityCompactButton);
        MutableOverlayNameScope.Register(this, "GridDensityComfortableButton", _gridDensityComfortableButton);

        SyncThumbnailZoomSlider();
    }

    public ExplorerTabViewModel? Tab => DataContext as ExplorerTabViewModel;
    private FileListView? _fileListView;
    internal bool IsFileListLoaded => _fileListView != null;
    internal bool IsFileListVisible => _fileListView?.IsVisible == true;
    public FileListView FileListView
    {
        get
        {
            if (_fileListView != null) return _fileListView;
            _fileListView = LoadPage<FileListView>(FileListHost, "FileListControl");
            SyncFileListCardMargins();
            return _fileListView;
        }
    }

    private void SyncFileListCardMargins()
    {
        _fileListView?.SetCardMargins(
            sidebarOpen: SidebarSplitView.IsPaneOpen && !IsCompact,
            infoPanelOpen: InfoDrawer.IsPaneOpen);
    }

    internal void SaveTabViewStateIfLoaded(ExplorerTabViewModel tab) => _fileListView?.SaveTabViewState(tab);
    internal void RestoreTabViewStateIfNeeded(ExplorerTabViewModel tab)
    {
        if (_fileListView != null || !tab.FileList.IsCustomWorkspacePage)
            FileListView.RestoreTabViewState(tab);
    }
    internal void SetFileListWorkspaceVisibleIfLoaded(bool visible) => _fileListView?.SetWorkspaceVisible(visible);
    internal void ReleaseHiddenCachesIfLoaded() => _fileListView?.ReleaseHiddenCaches();
    private void EnsureInfoPanelPane()
    {
        if (_infoPanelPaneLoaded || _disposed) return;
        if (!Resources.TryGetResource("InfoPanelPaneTemplate", ActualThemeVariant, out var raw)
            || raw is not Avalonia.Controls.Templates.IControlTemplate template)
            return;

        _infoPanelPaneLoaded = true;
        var built = template.Build(InfoPanelPaneHost);
        if (built == null) return;

        var scope = built.NameScope;
        _infoPanelPane = scope.Find<Grid>("InfoPanelPane");
        _infoPanelResizeHandle = scope.Find<Border>("InfoPanelResizeHandle");
        _infoPanelHost = scope.Find<ContentControl>("InfoPanelHost");
        _inactivePreviewPlaceholder = scope.Find<Border>("InactivePreviewPlaceholder");

        MutableOverlayNameScope.Register(this, "InfoPanelPane", _infoPanelPane);
        MutableOverlayNameScope.Register(this, "InfoPanelResizeHandle", _infoPanelResizeHandle);
        MutableOverlayNameScope.Register(this, "InfoPanelHost", _infoPanelHost);
        MutableOverlayNameScope.Register(this, "InactivePreviewPlaceholder", _inactivePreviewPlaceholder);

        InfoPanelPaneHost.Content = built.Result;
        if (_tab != null && _infoPanelPane != null && _infoPanelResizeHandle != null)
        {
            var expanded = _tab.IsPreviewExpanded;
            _infoPanelResizeHandle.IsVisible = !expanded;
            _infoPanelPane.ColumnDefinitions[0].Width = new GridLength(expanded ? 0 : 6);
        }
        if (_inactivePreviewPlaceholder != null)
            _inactivePreviewPlaceholder.IsVisible = !IsLivePreviewEnabled;
    }

    private InfoPanelView? _infoPanel;
    private InfoPanelView InfoPanelControl
    {
        get
        {
            if (_infoPanel != null) return _infoPanel;
            EnsureInfoPanelPane();
            _infoPanel = LoadPage<InfoPanelView>(_infoPanelHost!, "InfoPanelControl");
            _infoPanel.PreviewExpandedChanged += OnPreviewExpandedChanged;
            _infoPanel.RestorePreviewExpanded(_tab?.IsPreviewExpanded == true);
            if (IsLivePreviewEnabled) _ = _infoPanel.SetLivePreviewStateAsync(true, _activationGeneration);
            return _infoPanel;
        }
    }
    private HomeView HomeViewControl => LoadPage<HomeView>(HomeViewHost, "HomeViewControl");
    private AiView AiViewControl => LoadPage<AiView>(AiViewHost, "AiViewControl");
    private NetworkView NetworkViewControl => LoadPage<NetworkView>(NetworkViewHost, "NetworkViewControl");
    private DiskManagementView? _diskManagement;
    private DiskManagementView DiskManagementControl
    {
        get
        {
            if (_diskManagement != null) return _diskManagement;
            _diskManagement = LoadPage<DiskManagementView>(DiskManagementViewHost, "DiskManagementControl");
            _diskManagement.OpenDirectory = path => TopLevel.GetTopLevel(this) is MainWindow window
                ? window.OpenNewTabAsync(path) : _tab?.FileList.NavigateToAsync(path) ?? Task.CompletedTask;
            return _diskManagement;
        }
    }

    private GitWorkspaceView? _gitWorkspace;
    private GitWorkspaceView GitWorkspaceControl
    {
        get
        {
            if (_gitWorkspace != null) return _gitWorkspace;
            _gitWorkspace = LoadPage<GitWorkspaceView>(GitWorkspaceViewHost, "GitWorkspaceControl");
            _gitWorkspace.OpenDirectory = path => TopLevel.GetTopLevel(this) is MainWindow window
                ? window.OpenNewTabAsync(path) : _tab?.FileList.NavigateToAsync(path) ?? Task.CompletedTask;
            _gitWorkspace.ViewModel.ActiveRepositoryNameChanged += OnGitActiveRepositoryChanged;
            return _gitWorkspace;
        }
    }

    internal sealed class PluginTabSurfaceSlot
    {
        public required FileListViewModel FileList { get; init; }
        public required string Route { get; set; }
        public required string PluginId { get; init; }
        public required string SurfaceId { get; init; }
        public PluginSurfaceView? View { get; set; }
        public Control? Placeholder { get; set; }
        public CancellationTokenSource? LoadCts { get; set; }
        public DateTime LastActiveUtc { get; set; } = DateTime.UtcNow;
        public Action<string, string?>? HeaderHandler { get; set; }
        public Action<string>? OpenDirectoryHandler { get; set; }
        public Action<string, string, Dictionary<string, System.Text.Json.JsonElement>?>? NavigateSurfaceHandler { get; set; }
        public Action<string?>? DirectoryChangedHandler { get; set; }
    }

    private const int MaxRetainedBackgroundPluginSurfaces = 4;
    private SettingsView? _settingsView;
    private readonly Dictionary<FileListViewModel, PluginTabSurfaceSlot> _pluginSurfaces = new();
    internal int RetainedPluginSurfaceCount => _pluginSurfaces.Count;
    internal int PluginSurfaceLoadTriggerCount { get; private set; }
    private SettingsView SettingsViewControl
    {
        get
        {
            if (_settingsView != null) return _settingsView;
            _settingsView = LoadPage<SettingsView>(SettingsViewHost, "SettingsViewControl");
            _settingsView.OpenDirectory = path => TopLevel.GetTopLevel(this) is MainWindow window
                ? window.OpenNewTabAsync(path) : _tab?.FileList.NavigateToAsync(path) ?? Task.CompletedTask;
            return _settingsView;
        }
    }

    private static T LoadPage<T>(ContentControl host, string name) where T : Control, new()
    {
        if (host.Content is T page) return page;
        var created = new T { Name = name };
        host.Content = created;
        return created;
    }
    public bool IsDetaching { get; private set; }
    internal bool IsDisposed => _disposed;

    public bool ForceCompact
    {
        get => GetValue(ForceCompactProperty);
        set => SetValue(ForceCompactProperty, value);
    }

    public bool IsCompact
    {
        get => _isCompact;
        private set => SetAndRaise(IsCompactProperty, ref _isCompact, value);
    }

    public bool IsLivePreviewEnabled
    {
        get => GetValue(IsLivePreviewEnabledProperty);
        private set => SetValue(IsLivePreviewEnabledProperty, value);
    }

    bool ILivePreviewWorkspace.CanActivateLivePreview
        => !_disposed && !IsDetaching && IsEffectivelyVisible && VisualRoot != null && Tab != null;

    object? ILivePreviewWorkspace.LivePreviewIdentity => _tab;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ForceCompactProperty)
        {
            WorkspaceSurface.Classes.Set("split", ForceCompact);
            ApplyResponsiveLayout(Bounds.Width);
        }
        else if (change.Property == IsVisibleProperty)
        {
            SyncWorkspaceVisibility();
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        ThumbnailZoomPopup.IsOpen = false;
        var oldTab = _tab;
        _isSwitchingTab = true;
        try
        {
            if (_tab != null)
            {
                _tab.PropertyChanged -= OnTabPropertyChanged;
                _tab.FileList.PropertyChanged -= OnFileListPropertyChanged;
                _tab.FileList.DiskManagementRefreshRequested -= OnRefreshDisks;
                _tab.FileList.GitWorkspaceRefreshRequested -= OnRefreshGitWorkspace;
                _tab.FileList.SettingsTargetRequested -= OnSettingsTargetRequested;
                _tab.FileList.PluginSurfaceLaunchRequested -= OnPluginSurfaceLaunchRequested;
            }

            NotifyLoadedPagesTabChanging(oldTab, Tab);
            base.OnDataContextChanged(e);
            _tab = Tab;
            if (oldTab != null && !ReferenceEquals(oldTab, _tab) && !IsDetaching && !oldTab.FileList.IsDisposed)
                oldTab.FileList.SetWorkspaceVisible(false);
            if (ForceCompact)
                SyncSidebarOpenState();
            _memoryLifetime?.Link(_tab?.DiagnosticId ?? 0);
            if (_tab != null)
            {
                _tab.PropertyChanged += OnTabPropertyChanged;
                _tab.FileList.PropertyChanged += OnFileListPropertyChanged;
                _tab.FileList.DiskManagementRefreshRequested += OnRefreshDisks;
                _tab.FileList.GitWorkspaceRefreshRequested += OnRefreshGitWorkspace;
                _tab.FileList.SettingsTargetRequested += OnSettingsTargetRequested;
                _tab.FileList.PluginSurfaceLaunchRequested += OnPluginSurfaceLaunchRequested;
                _normalPreviewWidth = _tab.InfoPanelWidth;
                var expanded = _tab.IsPreviewExpanded;
                if (_infoPanelResizeHandle != null) _infoPanelResizeHandle.IsVisible = !expanded;
                if (_infoPanelPane != null) _infoPanelPane.ColumnDefinitions[0].Width = new GridLength(expanded ? 0 : 6);
                _infoPanel?.RestorePreviewExpanded(expanded);
                _infoPanel?.SetExpandedChrome(expanded);
                if (Bounds.Width > 0)
                    InfoDrawer.SetCurrentValue(SplitView.OpenPaneLengthProperty,
                        expanded ? GetInfoPanelMaxWidth() : ClampInfoPanelWidth(_normalPreviewWidth));
            }

            _isPageSearchExpanded = _tab?.FileList.IsSearchMode == true;
            var query = _tab?.FileList.SearchQuery ?? string.Empty;
            if (_searchBox != null && !string.Equals(_searchBox.Text, query, StringComparison.Ordinal))
                _searchBox.SetCurrentValue(TextBox.TextProperty, query);
            if (_searchClearButton != null)
                _searchClearButton.IsVisible = !string.IsNullOrWhiteSpace(query);

            RefreshState();
        }
        finally
        {
            _isSwitchingTab = false;
        }
    }

    private void NotifyLoadedPagesTabChanging(ExplorerTabViewModel? oldTab, ExplorerTabViewModel? newTab)
    {
        if (ReferenceEquals(oldTab, newTab)) return;
        (_infoPanel as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        (HomeViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        (AiViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        (NetworkViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        (_diskManagement as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        (_gitWorkspace as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        foreach (var slot in _pluginSurfaces.Values)
            (slot.View as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        (_settingsView as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
    }

    internal void ReleaseBackdropBitmap(bool invalidate = true) => SidebarBackdropControl?.ReleaseBitmap(invalidate);
    internal void InvalidateBackdrop() => SidebarBackdropControl?.InvalidateVisual();

    internal int EvictDirectoryCache(string directoryPath) => _fileListView?.EvictDirectoryCache(directoryPath) ?? 0;

    internal void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible) return;
        _windowVisible = visible;
        SyncWorkspaceVisibility();
    }

    internal void SyncWorkspaceVisibility()
    {
        var workspaceVisible = !_disposed && !IsDetaching && IsVisible && _windowVisible;
        var fileListVisible = workspaceVisible && FileListHost.IsVisible;
        _fileListView?.SetWorkspaceVisible(fileListVisible);
        _tab?.FileList.SetWorkspaceVisible(fileListVisible);
        (HomeViewHost.Content as HomeView)?.SetWindowVisible(workspaceVisible && HomeViewHost.IsVisible);
        SyncPluginSurfacesActivity(workspaceVisible);
    }

    private void SyncPluginSurfacesActivity(bool workspaceVisible)
    {
        var activeFileList = _tab?.FileList;
        var showActivePlugin = workspaceVisible && activeFileList?.IsPluginPage == true;
        foreach (var slot in _pluginSurfaces.Values)
        {
            var isCurrent = showActivePlugin &&
                ReferenceEquals(slot.FileList, activeFileList) &&
                string.Equals(slot.Route, activeFileList!.CurrentPath, StringComparison.Ordinal);
            slot.View?.UpdateActivity(isCurrent);
        }
    }

    private static void ReleaseHostedContent(ContentControl? host)
    {
        if (host == null) return;
        var previous = host.Content as Visual;
        var previousVisual = previous != null ? ElementComposition.GetElementVisual(previous) : null;
        host.Content = null;
        DetachChildCompositionVisual(host.Presenter, previousVisual);
        DetachChildCompositionVisual(host, previousVisual);
    }

    private static void DetachChildCompositionVisual(Visual? parent, CompositionVisual? childVisual)
    {
        if (parent == null || childVisual == null) return;
        if (ElementComposition.GetElementVisual(parent) is CompositionContainerVisual container)
            container.Children.Remove(childVisual);
    }

    internal void ReleaseUnusedPages(
        bool keepHome,
        bool keepAi,
        bool keepNetwork,
        bool keepDisk,
        bool keepGit,
        bool keepSettings,
        IReadOnlySet<string>? keepPluginRoutes,
        IReadOnlySet<FileListViewModel>? keepPluginFileLists = null)
    {
        if (_disposed) return;
        if (!keepHome && HomeViewHost.Content != null)
        {
            (HomeViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(_tab, null);
            ReleaseHostedContent(HomeViewHost);
        }
        if (!keepAi && AiViewHost.Content != null)
        {
            (AiViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(_tab, null);
            ReleaseHostedContent(AiViewHost);
        }
        if (!keepNetwork && NetworkViewHost.Content != null)
        {
            (NetworkViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(_tab, null);
            ReleaseHostedContent(NetworkViewHost);
        }
        if (!keepDisk && _diskManagement != null)
        {
            ReleaseHostedContent(DiskManagementViewHost);
            _diskManagement.Dispose();
            _diskManagement = null;
        }
        if (!keepGit && _gitWorkspace != null)
        {
            ReleaseHostedContent(GitWorkspaceViewHost);
            _gitWorkspace.ViewModel.ActiveRepositoryNameChanged -= OnGitActiveRepositoryChanged;
            _gitWorkspace.Dispose();
            _gitWorkspace = null;
        }
        if (!keepSettings && _settingsView != null)
        {
            ReleaseHostedContent(SettingsViewHost);
            _settingsView.Dispose();
            _settingsView = null;
        }
        foreach (var (fl, slot) in _pluginSurfaces.ToArray())
        {
            bool stillOnSameRoute = !fl.IsDisposed &&
                fl.IsPluginPage &&
                string.Equals(slot.Route, fl.CurrentPath, StringComparison.Ordinal);
            bool keep = stillOnSameRoute && (keepPluginFileLists != null
                ? keepPluginFileLists.Contains(fl)
                : keepPluginRoutes?.Contains(slot.Route) == true);
            if (!keep)
                DisposePluginSurfaceSlot(fl);
        }
    }

    internal void DisposePluginSurfacesForPlugin(string pluginId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(pluginId)) return;
        foreach (var slot in _pluginSurfaces.Values.ToArray())
        {
            if (string.Equals(slot.PluginId, pluginId, StringComparison.Ordinal))
                DisposePluginSurfaceSlot(slot.FileList);
        }
    }

    internal void DisposePluginSurfacesExceptEnabled(IReadOnlySet<string> enabledPluginIds)
    {
        if (_disposed) return;
        foreach (var slot in _pluginSurfaces.Values.ToArray())
        {
            if (!enabledPluginIds.Contains(slot.PluginId))
                DisposePluginSurfaceSlot(slot.FileList);
        }
    }

    internal bool TryTakePluginSurfaceSlot(FileListViewModel fileList, out PluginTabSurfaceSlot? slot)
    {
        slot = null;
        if (_disposed || !_pluginSurfaces.TryGetValue(fileList, out var existing))
            return false;
        if (existing.LoadCts != null || existing.View == null)
        {
            DisposePluginSurfaceSlot(fileList);
            return false;
        }
        _pluginSurfaces.Remove(fileList);
        UnwirePluginSurfaceView(existing);
        existing.View.UpdateActivity(false);
        existing.View.IsVisible = false;
        PluginPageHost.Children.Remove(existing.View);
        if (existing.Placeholder != null)
        {
            existing.Placeholder.IsVisible = false;
            PluginPageHost.Children.Remove(existing.Placeholder);
        }
        slot = existing;
        return true;
    }

    internal void AttachPluginSurfaceSlot(PluginTabSurfaceSlot slot)
    {
        if (_disposed)
        {
            DisposeDetachedPluginSurfaceSlot(slot);
            return;
        }
        if (_pluginSurfaces.ContainsKey(slot.FileList))
            DisposePluginSurfaceSlot(slot.FileList);
        _pluginSurfaces[slot.FileList] = slot;
        if (slot.View != null)
        {
            WirePluginSurfaceView(slot, slot.View);
            if (!PluginPageHost.Children.Contains(slot.View))
                PluginPageHost.Children.Add(slot.View);
        }
        if (slot.Placeholder != null && !PluginPageHost.Children.Contains(slot.Placeholder))
            PluginPageHost.Children.Add(slot.Placeholder);
        SyncPluginSlotsVisualState();
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ExplorerTabViewModel.IsActive))
            UpdateActiveState();
    }

    private void OnFileListPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(FileListViewModel.IsHomePage)
            or nameof(FileListViewModel.IsAiView)
            or nameof(FileListViewModel.IsAiTextSearchPage)
            or nameof(FileListViewModel.IsNetworkPage)
            or nameof(FileListViewModel.IsDiskManagementPage)
            or nameof(FileListViewModel.IsGitWorkspacePage)
            or nameof(FileListViewModel.IsPluginPage)
            or nameof(FileListViewModel.IsSettingsPage)
            or nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.AiViewMode))
        {
            UpdateContentVisibility();
            UpdateInfoPanelVisibility();
        }
        else if (e.PropertyName is nameof(FileListViewModel.IsPreviewPaneVisible)
                 or nameof(FileListViewModel.IsMetadataPanelVisible)
                 or nameof(FileListViewModel.IsInfoPanelVisible)
                 or nameof(FileListViewModel.ViewMode))
        {
            UpdateInfoPanelVisibility();
        }
        if (e.PropertyName is nameof(FileListViewModel.ViewMode)
            or nameof(FileListViewModel.GridThumbnailSize)
            or nameof(FileListViewModel.ThumbnailZoomLevel)
            or nameof(FileListViewModel.GridLayoutStyle)
            or nameof(FileListViewModel.GridDensity))
            SyncThumbnailZoomSlider();
    }

    public void RefreshState()
    {
        UpdateActiveState();
        UpdateContentVisibility();
        UpdateInfoPanelVisibility();
    }

    private void UpdateActiveState()
        => WorkspaceSurface.Classes.Set("active", _tab?.IsActive == true);

    private void UpdateContentVisibility()
    {
        var fileList = _tab?.FileList;
        var showAiSearch = fileList?.IsAiTextSearchPage == true;
        var isCustomPage = fileList?.IsCustomWorkspacePage == true;
        var showFileList = fileList != null && !isCustomPage;
        FileListHost.IsVisible = showFileList;
        if (showFileList) _ = FileListView;
        if (_fileListView != null) _fileListView.IsVisible = showFileList;
        HomeViewHost.IsVisible = fileList?.IsHomePage == true;
        if (HomeViewHost.IsVisible) _ = HomeViewControl;
        if (HomeViewHost.Content is Control home) home.IsVisible = HomeViewHost.IsVisible;
        WorkspaceSurface.Classes.Set("home", fileList?.IsHomePage == true);
        AiViewHost.IsVisible = showAiSearch;
        if (AiViewHost.IsVisible) _ = AiViewControl;
        if (AiViewHost.Content is Control ai) ai.IsVisible = AiViewHost.IsVisible;
        NetworkViewHost.IsVisible = fileList?.IsNetworkPage == true;
        if (NetworkViewHost.IsVisible) _ = NetworkViewControl;
        if (NetworkViewHost.Content is Control network) network.IsVisible = NetworkViewHost.IsVisible;
        DiskManagementViewHost.IsVisible = fileList?.IsDiskManagementPage == true;
        if (DiskManagementViewHost.IsVisible) _ = DiskManagementControl;
        if (_diskManagement != null)
        {
            _diskManagement.IsVisible = DiskManagementViewHost.IsVisible;
            _diskManagement.UpdateActivity();
        }
        GitWorkspaceViewHost.IsVisible = fileList?.IsGitWorkspacePage == true;
        if (GitWorkspaceViewHost.IsVisible)
        {
            var view = GitWorkspaceControl;
            var request = fileList!.ConsumeGitWorkspaceRequest();
            if (request != null) _ = view.SelectTargetAsync(request);
            fileList.UpdateGitWorkspaceBreadcrumb(view.ViewModel.SelectedRepository?.Name);
        }
        if (_gitWorkspace != null)
        {
            _gitWorkspace.IsVisible = GitWorkspaceViewHost.IsVisible;
            _gitWorkspace.UpdateActivity();
        }
        if (fileList != null &&
            _pluginSurfaces.TryGetValue(fileList, out var ownPluginSlot) &&
            (!fileList.IsPluginPage || !string.Equals(ownPluginSlot.Route, fileList.CurrentPath, StringComparison.Ordinal)))
        {
            DisposePluginSurfaceSlot(fileList);
        }
        var showPluginPage = fileList?.IsPluginPage == true;
        PluginPageHost.IsVisible = showPluginPage;
        if (showPluginPage && fileList != null)
            EnsurePluginSurfaceMounted(fileList);
        SyncPluginSlotsVisualState();
        TrimBackgroundPluginSurfaces(keepActive: fileList);
        var showSettings = fileList?.IsSettingsPage == true;
        SidebarSplitView.IsVisible = !showSettings;
        SettingsViewHost.IsVisible = showSettings;
        if (showSettings)
        {
            var view = SettingsViewControl;
            ApplyPendingSettingsRequest(view, fileList!);
        }
        if (_settingsView != null) _settingsView.IsVisible = showSettings;
        UpdateStatusBarVisibility();
        var showToolbar = fileList != null && !isCustomPage;
        if (showToolbar) EnsureToolbarChrome();
        if (_toolbarSurface != null) _toolbarSurface.IsVisible = showToolbar;
        SyncThumbnailZoomSlider();
        UpdatePageSearchPresentation();
        SyncWorkspaceVisibility();
    }

    private void UpdateStatusBarVisibility()
    {
        var fileList = _tab?.FileList;
        var showSettings = fileList?.IsSettingsPage == true;
        var showFileStatus = fileList != null
            && !fileList.IsHomePage
            && !fileList.IsNetworkPage
            && !fileList.IsDiskManagementPage
            && !fileList.IsGitWorkspacePage
            && !fileList.IsPluginPage
            && !showSettings;

        StatusSummaryTextBlock.IsVisible = showFileStatus;
        LocationStatusSlot.IsVisible = showFileStatus;
        StatusDetailSlot.IsVisible = showFileStatus;
        StatusBar.IsVisible = !showSettings && (showFileStatus || _hasVisibleTaskButton);
    }

    internal void UpdateTaskSummary(TaskProgressSummary summary, string description, bool isHost, bool panelOpen)
    {
        var showButton = isHost && summary.TaskCount > 0;
        var isCompleted = showButton && summary.ActiveCount == 0 && summary.Appearance == TaskProgressAppearance.Completed;
        var isDanger = summary.Appearance is TaskProgressAppearance.Attention or TaskProgressAppearance.Failed;

        _hasVisibleTaskButton = showButton;
        TaskButton.IsVisible = showButton;
        TaskButton.Classes.Set("completed", isCompleted);
        TaskButton.Classes.Set("panel-open", showButton && panelOpen);

        TaskProgressBar.IsVisible = showButton && !isCompleted;
        TaskProgressBar.Value = summary.Value;
        TaskProgressBar.IsIndeterminate = summary.IsIndeterminate;
        TaskProgressBar.IsAnimating = showButton && !isCompleted && summary.IsAnimating;
        TaskProgressBar.Classes.Set("muted", summary.Appearance == TaskProgressAppearance.Muted);
        TaskProgressBar.Classes.Set("attention", summary.Appearance == TaskProgressAppearance.Attention);
        TaskProgressBar.Classes.Set("failed", summary.Appearance == TaskProgressAppearance.Failed);
        TaskProgressBar.Classes.Set("completed", summary.Appearance == TaskProgressAppearance.Completed);

        TaskCompletedIcon.IsVisible = isCompleted;

        string label;
        if (!showButton)
        {
            label = string.Empty;
        }
        else if (isCompleted)
        {
            label = LocalizationText.Get("tasks.button.completed");
        }
        else if (summary.Appearance == TaskProgressAppearance.Failed)
        {
            label = LocalizationText.Get("失败");
        }
        else if (summary.Appearance == TaskProgressAppearance.Attention)
        {
            label = LocalizationText.Get("需要处理");
        }
        else if (summary.ActiveCount > 0)
        {
            if (summary.Appearance == TaskProgressAppearance.Running)
                label = summary.IsIndeterminate ? string.Empty : $"{summary.Value:0}%";
            else
                label = summary.PausedCount > 0 ? LocalizationText.Get("已暂停") : LocalizationText.Get("等待开始");
        }
        else
        {
            label = LocalizationText.Get("已取消");
        }

        TaskStatusLabel.Text = label;
        TaskStatusLabel.IsVisible = !string.IsNullOrEmpty(label);
        TaskStatusLabel.Classes.Set("completed", isCompleted);
        TaskStatusLabel.Classes.Set("danger", isDanger);

        ToolTip.SetTip(TaskButton, description);
        Avalonia.Automation.AutomationProperties.SetName(TaskButton, description);

        UpdateStatusBarVisibility();
    }

    private void OnTaskButtonClick(object? sender, RoutedEventArgs e)
        => TaskPanelRequested?.Invoke(this);

    private bool _syncingThumbnailZoom;

    private void SyncThumbnailZoomSlider()
    {
        ThumbnailZoomHost.IsVisible = FileListHost.IsVisible && _tab?.FileList.ViewMode == ViewMode.Grid;
        if (!ThumbnailZoomHost.IsVisible) ThumbnailZoomPopup.IsOpen = false;
        if (!ThumbnailZoomPopup.IsContentLoaded || _tab is not { FileList: var fileList }) return;
        _syncingThumbnailZoom = true;
        try
        {
            if (_zoomSliderPointer == null && _thumbnailZoomSlider != null)
                _thumbnailZoomSlider.Value = fileList.GridThumbnailSize;
            UpdateThumbnailZoomDisplay(CurrentThumbnailZoomSize);
            UpdateGridDisplayOptionStates(fileList);
        }
        finally
        {
            _syncingThumbnailZoom = false;
        }
    }

    private int CurrentThumbnailZoomSize => _thumbnailZoomSlider == null
        ? (_tab?.FileList.GridThumbnailSize ?? FileThumbnailSizing.MinGridSize)
        : Math.Clamp(
            (int)Math.Round(_thumbnailZoomSlider.Value, MidpointRounding.AwayFromZero),
            FileThumbnailSizing.MinGridSize,
            FileThumbnailSizing.MaxGridSize);

    private void OnThumbnailZoomValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_syncingThumbnailZoom) return;
        var size = CurrentThumbnailZoomSize;
        UpdateThumbnailZoomDisplay(size);
        if (_tab is not { FileList: var fileList }) return;
        if (_zoomSliderPointer != null)
        {
            _fileListView?.PreviewGridThumbnailSize(size);
            fileList.PreviewGridThumbnailSize(size);
        }
        else
        {
            _fileListView?.CommitGridThumbnailSize();
            fileList.CommitGridThumbnailSize(size);
        }
    }

    private void UpdateThumbnailZoomDisplay(int size)
    {
        if (_thumbnailZoomValueLabel != null)
            _thumbnailZoomValueLabel.Text = Services.Impl.LocalizationText.Get("file_gallery.zoom_value", size);
        if (_thumbnailZoomDecreaseButton != null)
            _thumbnailZoomDecreaseButton.IsEnabled = size > FileThumbnailSizing.MinGridSize;
        if (_thumbnailZoomIncreaseButton != null)
            _thumbnailZoomIncreaseButton.IsEnabled = size < FileThumbnailSizing.MaxGridSize;
    }

    private void UpdateGridDisplayOptionStates(FileListViewModel fileList)
    {
        if (!ThumbnailZoomPopup.IsContentLoaded) return;
        var style = fileList.GridLayoutStyle;
        _gridLayoutStandardButton?.Classes.Set("active", style == GridLayoutStyle.Standard);
        _gridLayoutCompactButton?.Classes.Set("active", style == GridLayoutStyle.CompactGrid);
        _gridLayoutWaterfallButton?.Classes.Set("active", style == GridLayoutStyle.Waterfall);
        var densityEnabled = style != GridLayoutStyle.Standard;
        if (_gridDensitySection != null)
        {
            _gridDensitySection.IsEnabled = densityEnabled;
            _gridDensitySection.Opacity = densityEnabled ? 1.0 : 0.42;
            ToolTip.SetTip(_gridDensitySection, densityEnabled
                ? null
                : Services.Impl.LocalizationText.Get("file_grid.density.disabled_hint"));
        }

        var density = fileList.GridDensity;
        _gridDensityUltraCompactButton?.Classes.Set("active", density == GridDensity.UltraCompact);
        _gridDensityCompactButton?.Classes.Set("active", density == GridDensity.Compact);
        _gridDensityComfortableButton?.Classes.Set("active", density == GridDensity.Comfortable);
    }

    private void CompleteThumbnailZoomGesture()
    {
        if (_zoomSliderPointer == null) return;
        var size = CurrentThumbnailZoomSize;
        _zoomSliderPointer = null;
        _syncingThumbnailZoom = true;
        try { if (_thumbnailZoomSlider != null) _thumbnailZoomSlider.Value = size; }
        finally { _syncingThumbnailZoom = false; }
        UpdateThumbnailZoomDisplay(size);
        _fileListView?.CommitGridThumbnailSize();
        _tab?.FileList.CommitGridThumbnailSize(size);
    }

    private void CommitThumbnailZoomSize()
    {
        if (_syncingThumbnailZoom || _zoomSliderPointer != null) return;
        _fileListView?.CommitGridThumbnailSize();
        _tab?.FileList.CommitGridThumbnailSize(CurrentThumbnailZoomSize);
    }

    private void OnThumbnailZoomDecreaseClick(object? sender, RoutedEventArgs e)
        => StepThumbnailZoom(-FileThumbnailSizing.ZoomStep);

    private void OnThumbnailZoomIncreaseClick(object? sender, RoutedEventArgs e)
        => StepThumbnailZoom(FileThumbnailSizing.ZoomStep);

    private void StepThumbnailZoom(int delta)
    {
        if (_tab is not { FileList: var fileList }) return;
        var next = Math.Clamp(fileList.GridThumbnailSize + delta, FileThumbnailSizing.MinGridSize, FileThumbnailSizing.MaxGridSize);
        _fileListView?.CommitGridThumbnailSize();
        fileList.CommitGridThumbnailSize(next);
        SyncThumbnailZoomSlider();
    }

    private void OnGridLayoutStandardClick(object? sender, RoutedEventArgs e)
        => ApplyGridLayoutStyle(GridLayoutStyle.Standard);

    private void OnGridLayoutCompactClick(object? sender, RoutedEventArgs e)
        => ApplyGridLayoutStyle(GridLayoutStyle.CompactGrid);

    private void OnGridLayoutWaterfallClick(object? sender, RoutedEventArgs e)
        => ApplyGridLayoutStyle(GridLayoutStyle.Waterfall);

    private void ApplyGridLayoutStyle(GridLayoutStyle style)
    {
        if (_tab is not { FileList: var fileList }) return;
        _fileListView?.CommitGridThumbnailSize();
        fileList.SetGridLayoutStyle(style);
        UpdateGridDisplayOptionStates(fileList);
    }

    private void OnGridDensityUltraCompactClick(object? sender, RoutedEventArgs e)
        => ApplyGridDensity(GridDensity.UltraCompact);

    private void OnGridDensityCompactClick(object? sender, RoutedEventArgs e)
        => ApplyGridDensity(GridDensity.Compact);

    private void OnGridDensityComfortableClick(object? sender, RoutedEventArgs e)
        => ApplyGridDensity(GridDensity.Comfortable);

    private void ApplyGridDensity(GridDensity density)
    {
        if (_tab is not { FileList: var fileList }) return;
        fileList.SetGridDensity(density);
        UpdateGridDisplayOptionStates(fileList);
    }

    private void ToggleThumbnailZoomPopup(object? sender, RoutedEventArgs e)
        => ThumbnailZoomPopup.IsOpen = !ThumbnailZoomPopup.IsOpen;

    private void OnThumbnailZoomPopupOpened(object? sender, EventArgs e)
    {
        if (_fileListView != null) _fileListView.KeepThumbnailZoomFocus = true;
        SyncThumbnailZoomSlider();
        _thumbnailZoomSlider?.Focus();
    }

    private void OnThumbnailZoomPopupClosed(object? sender, EventArgs e)
    {
        if (_fileListView != null) _fileListView.KeepThumbnailZoomFocus = false;
        _zoomSliderPointer = null;
        _fileListView?.CommitGridThumbnailSize();
        if (_tab is { FileList: var fileList })
            fileList.CommitGridThumbnailSize(fileList.GridThumbnailSize);
        SyncThumbnailZoomSlider();
    }

    private void OnThumbnailZoomKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) e.Handled = TryCloseThumbnailZoomPopup();
    }

    private bool TryCloseThumbnailZoomPopup()
    {
        if (!ThumbnailZoomPopup.IsOpen) return false;
        ThumbnailZoomPopup.IsOpen = false;
        ThumbnailZoomButton.Focus();
        return true;
    }

    private void UpdateInfoPanelVisibility()
    {
        var fileList = _tab?.FileList;
        var canShow = fileList != null && fileList.ViewMode != ViewMode.Column
            && !fileList.IsHomePage && !fileList.IsAiView && !fileList.IsNetworkPage
            && !fileList.IsDiskManagementPage && !fileList.IsGitWorkspacePage && !fileList.IsSettingsPage;
        var shouldOpen = canShow && fileList!.IsInfoPanelVisible;
        var wasOpen = InfoDrawer.IsPaneOpen;
        InfoDrawer.Classes.Set("reduced-motion", ViewMotion.PrefersReducedMotion);
        if (_isSwitchingTab && shouldOpen != wasOpen)
        {
            InfoDrawer.Classes.Set("tab-switching", true);
            var generation = ++_infoDrawerSnapGeneration;
            Dispatcher.UIThread.Post(() =>
            {
                if (generation == _infoDrawerSnapGeneration)
                    InfoDrawer.Classes.Set("tab-switching", false);
            }, DispatcherPriority.Background);
        }
        if (shouldOpen) _ = InfoPanelControl;
        InfoDrawer.IsPaneOpen = shouldOpen;
        SyncFileListCardMargins();
        if (shouldOpen && !wasOpen && _infoPanelPane != null && !_isSwitchingTab)
            ViewMotion.AnimateEnter(_infoPanelPane, fromX: 20, fromOpacity: 0, durationMs: ViewMotion.StandardDurationMs);
    }

    private void OnWorkspacePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ActivateWorkspace();
    }

    private void OnWorkspaceGotFocus(object? sender, RoutedEventArgs e)
        => ActivateWorkspace();

    private void OnInactivePreviewPressed(object? sender, PointerPressedEventArgs e)
    {
        ActivateWorkspace();
        e.Handled = true;
    }

    private void ActivateWorkspace()
    {
        if (!IsDetaching && _tab != null && !_tab.IsActive)
            WorkspaceActivated?.Invoke(_tab);
    }

    public Task OpenGitWorkspaceAsync() => _tab?.FileList.NavigateToAsync(VirtualPath.Git) ?? Task.CompletedTask;

    public void FocusPathInput()
    {
        if (_tab?.FileList.IsHomePage == true)
            HomeViewControl.FocusOmnibox();
        else if (_tab?.FileList.IsAiTextSearchPage == true)
            AiViewControl.FocusSearchBox();
        else if (_tab?.FileList.IsCustomWorkspacePage != true)
        {
            EnsureToolbarChrome();
            _breadcrumbControl?.FocusPathInput();
        }
    }

    internal bool SingleSidebarOpen => _singleSidebarOpen;

    private bool DesiredSidebarOpen => ForceCompact
        ? _tab?.IsSplitSidebarOpen == true
        : _singleSidebarOpen;

    internal void SetSingleSidebarOpen(bool open)
    {
        _singleSidebarOpen = open;
        if (!ForceCompact)
            SyncSidebarOpenState();
    }

    internal void SyncSidebarOpenState()
    {
        var desired = DesiredSidebarOpen;
        if (SidebarSplitView.IsPaneOpen != desired)
            SidebarSplitView.IsPaneOpen = desired;
    }

    public void ToggleSidebar()
    {
        var open = !SidebarSplitView.IsPaneOpen;
        if (ForceCompact)
        {
            if (_tab != null)
                _tab.IsSplitSidebarOpen = open;
        }
        else
        {
            _singleSidebarOpen = open;
            WorkspaceSidebarPreferences.SetOpen(_settings, open);
            SingleSidebarOpenChanged?.Invoke(open);
        }
        SidebarSplitView.IsPaneOpen = open;
    }

    public void TogglePageSearch()
    {
        if (_tab?.FileList.IsHomePage == true)
        {
            HomeViewControl.FocusOmnibox();
            return;
        }
        if (_tab?.FileList.IsAiTextSearchPage == true)
        {
            AiViewControl.FocusSearchBox();
            return;
        }
        if (_tab?.FileList.IsCustomWorkspacePage == true)
            return;
        EnsureToolbarChrome();
        if (!IsCompact)
        {
            _searchBox?.Focus();
            _searchBox?.SelectAll();
            return;
        }

        _isPageSearchExpanded = !_isPageSearchExpanded;
        UpdatePageSearchPresentation();
        if (_isPageSearchExpanded)
        {
            _searchBox?.Focus();
            _searchBox?.SelectAll();
        }
    }

    private void OnTogglePageSearch(object? sender, RoutedEventArgs e)
    {
        TogglePageSearch();
        e.Handled = true;
    }

    private void UpdatePageSearchPresentation()
    {
        if (!_toolbarChromeLoaded) return;
        var isCustomPage = _tab?.FileList.IsCustomWorkspacePage == true;
        if (isCustomPage)
        {
            if (_searchToggleButton != null) _searchToggleButton.IsVisible = false;
            if (_searchHost != null) _searchHost.IsVisible = false;
            if (_breadcrumbControl != null) _breadcrumbControl.IsVisible = false;
            return;
        }
        var expanded = IsCompact && _isPageSearchExpanded;
        if (_searchControls != null)
        {
            Grid.SetColumn(_searchControls, expanded ? 1 : 2);
            Grid.SetColumnSpan(_searchControls, expanded ? 2 : 1);
        }
        _searchHost?.Classes.Set("expanded", expanded);
        if (_searchToggleButton != null) _searchToggleButton.IsVisible = IsCompact && !_isPageSearchExpanded;
        if (_searchHost != null) _searchHost.IsVisible = !IsCompact || _isPageSearchExpanded;
        if (_breadcrumbControl != null) _breadcrumbControl.IsVisible = !IsCompact || !_isPageSearchExpanded;
    }

    public bool HasOpenToolbarPopup => _toolbarControl?.IsAnyDropdownOpen == true;

    private void OnToolbarDropdownStateChanged() => ToolbarPopupStateChanged?.Invoke();

    public void ToggleToolbarMenu(ToolbarMenuKind kind)
    {
        if (_tab?.FileList.IsCustomWorkspacePage == true) return;
        EnsureToolbarChrome();
        _toolbarControl?.ToggleMenu(kind);
    }

    public void ToggleInfoPanel()
    {
        _tab?.FileList?.ToggleInfoPanel();
    }

    public void CloseTransientUi(object? source)
    {
        // Avalonia's internal dismiss layer must forward the click before we remove it.
        if (source?.GetType().FullName == "Avalonia.Controls.Primitives.LightDismissOverlayLayer")
            return;
        if (source == null) ThumbnailZoomPopup.IsOpen = false;
        _fileListView?.DismissContextMenu();
        _toolbarControl?.CloseDropdownsFromPointerSource(source);
        _breadcrumbControl?.CloseTransientUiFromPointerSource(source);
    }

    public void DeactivateTransientUi()
    {
        FinishSidebarResize();
        SidebarControl.CancelPinDrag();
        SidebarControl.CancelGroupDrag();
        CloseTransientUi(null);
        _fileListView?.DeactivateTabInteraction();
    }

    public bool TryHandleEscape()
    {
        if (TryCloseThumbnailZoomPopup()) return true;
        if (SidebarControl.CancelPinDrag() || SidebarControl.CancelGroupDrag()) return true;
        if (_fileListView?.TryDismissContextMenu() == true)
            return true;
        if (_breadcrumbControl?.TryCloseTransientUi() == true)
        {
            _fileListView?.RequestFileListFocus();
            return true;
        }
        if (_toolbarControl?.TryCloseDropdown() == true)
        {
            _fileListView?.RequestFileListFocus();
            return true;
        }
        if (_isPageSearchExpanded && _searchBox?.IsKeyboardFocusWithin != true)
        {
            _isPageSearchExpanded = false;
            UpdatePageSearchPresentation();
            _fileListView?.RequestFileListFocus();
            return true;
        }
        if (_fileListView?.TryExitGallery() == true) return true;
        if (IsCompact && InfoDrawer.IsPaneOpen && _tab?.FileList != null)
        {
            _tab.FileList.IsInfoPanelVisible = false;
            _fileListView?.RequestFileListFocus();
            return true;
        }
        return false;
    }

    public bool TryHandleFileShortcut(KeyEventArgs e)
    {
        if (_fileListView is { IsVisible: true } fileListView)
            return fileListView.TryHandleFileShortcut(e);
        if (e.Handled || _tab?.FileList is not { } fileList)
            return false;
        var shortcuts = ShortcutService.Resolve();
        if (shortcuts.IsRecording || IsInsideTextInput(e.Source as Visual))
            return false;
        if (shortcuts.Matches(ShortcutIds.Back, e))
        {
            e.Handled = true;
            if (fileList.CanGoBack) _ = fileList.NavigateBackAsync();
            return true;
        }
        if (shortcuts.Matches(ShortcutIds.Forward, e))
        {
            e.Handled = true;
            if (fileList.CanGoForward) _ = fileList.NavigateForwardAsync();
            return true;
        }
        if (!fileList.IsHomePage && !fileList.IsGitWorkspacePage && shortcuts.Matches(ShortcutIds.Refresh, e))
        {
            e.Handled = true;
            _ = fileList.RefreshAsync();
            return true;
        }
        return false;
    }

    private static bool IsInsideTextInput(Visual? visual)
    {
        for (; visual != null; visual = visual.GetVisualParent())
            if (visual is TextBox) return true;
        return false;
    }

    public void MarkDetaching()
    {
        IsDetaching = true;
        DeactivateTransientUi();
        SyncWorkspaceVisibility();
    }

    async Task ILivePreviewWorkspace.SetLivePreviewStateAsync(bool enabled, long activationGeneration)
        => await SetLivePreviewStateAsync(enabled, activationGeneration);

    internal async Task SetLivePreviewStateAsync(bool enabled, long activationGeneration)
    {
        _activationGeneration = activationGeneration;
        IsLivePreviewEnabled = enabled;
        if (_inactivePreviewPlaceholder != null) _inactivePreviewPlaceholder.IsVisible = !enabled;
        if (_infoPanel == null && _tab?.FileList.IsInfoPanelVisible != true) return;
        await InfoPanelControl.SetLivePreviewStateAsync(enabled, activationGeneration);
    }

    private void OnWorkspaceSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
        if (_tab?.IsPreviewExpanded == true && InfoDrawer.Bounds.Width > 0)
            InfoDrawer.SetCurrentValue(SplitView.OpenPaneLengthProperty, GetInfoPanelMaxWidth());
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Choose the initial mode before measuring the sidebar/template. Bounds
        // is still zero here for a new tab and is not a compact window size.
        if (double.IsFinite(availableSize.Width))
            ApplyResponsiveLayout(availableSize.Width);
        return base.MeasureOverride(availableSize);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0 && !ForceCompact)
            return;

        var layout = ResponsiveWorkspaceLayout.Resolve(width, ForceCompact, _sidebarDragWidth ?? _sidebarWidth);
        var forceCompactChanged = ForceCompact != _appliedForceCompact;
        var sidebarModeChanged = IsCompact != layout.IsCompact || forceCompactChanged;
        if (IsCompact != layout.IsCompact)
        {
            IsCompact = layout.IsCompact;
            PseudoClasses.Set(":compact", IsCompact);
            _isPageSearchExpanded = false;
            UpdatePageSearchPresentation();
        }

        if (sidebarModeChanged)
        {
            FinishSidebarResize();
            SidebarSplitView.DisplayMode = layout.SidebarDisplayMode;
            _appliedForceCompact = ForceCompact;
        }
        if (forceCompactChanged)
            SyncSidebarOpenState();
        SidebarSplitView.OpenPaneLength = layout.SidebarOpenPaneLength;
        SidebarSplitView.CompactPaneLength = layout.SidebarCompactPaneLength;
        InfoDrawer.DisplayMode = layout.InfoPanelDisplayMode;
        SyncFileListCardMargins();
        if (Bounds.Width > 0)
            InfoDrawer.SetCurrentValue(SplitView.OpenPaneLengthProperty, ClampInfoPanelWidth(
                _tab?.InfoPanelWidth ?? InfoDrawer.OpenPaneLength));
    }

    private void OnSidebarResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_sidebarResizePointer != null ||
            e.GetCurrentPoint(SidebarSplitView).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        _sidebarResizePointer = e.Pointer;
        _sidebarResizeStartX = e.GetPosition(SidebarSplitView).X;
        _sidebarResizeStartWidth = SidebarSplitView.OpenPaneLength;
        SidebarSplitView.Classes.Add("resizing");
        e.Pointer.Capture(SidebarResizeHandle);
        e.Handled = true;
    }

    private void OnSidebarResizeMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _sidebarResizePointer) return;
        ResizeSidebarTo(e.GetPosition(SidebarSplitView).X);
        e.Handled = true;
    }

    private void OnSidebarResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _sidebarResizePointer ||
            e.GetCurrentPoint(SidebarSplitView).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased)
            return;
        ResizeSidebarTo(e.GetPosition(SidebarSplitView).X);
        FinishSidebarResize();
        e.Handled = true;
    }

    private void OnSidebarResizeCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (e.Pointer == _sidebarResizePointer) FinishSidebarResize();
    }

    private void ResizeSidebarTo(double x)
    {
        _sidebarDragWidth = Math.Max(1, (int)Math.Round(_sidebarResizeStartWidth + x - _sidebarResizeStartX));
        SidebarSplitView.OpenPaneLength = ResponsiveWorkspaceLayout.Resolve(Bounds.Width, ForceCompact,
            _sidebarDragWidth.Value).SidebarOpenPaneLength;
    }

    private void FinishSidebarResize()
    {
        if (_sidebarResizePointer is not { } pointer) return;
        _sidebarResizePointer = null;
        _sidebarDragWidth = null;
        var width = SidebarSplitView.OpenPaneLength;
        if (width != _sidebarResizeStartWidth)
        {
            _sidebarWidth = (int)width;
            WorkspaceSidebarPreferences.SetWidthDeferred(_settings, _sidebarWidth);
        }
        if (pointer.Captured == SidebarResizeHandle) pointer.Capture(null);
        SidebarSplitView.Classes.Remove("resizing");
        InvalidateMeasure();
    }

    private double GetInfoPanelMaxWidth()
    {
        var availableWidth = InfoDrawer.Bounds.Width > 0 ? InfoDrawer.Bounds.Width : Bounds.Width;
        return IsCompact
            ? Math.Max(0, availableWidth - 48)
            : Math.Max(0, availableWidth * 0.5);
    }

    private double ClampInfoPanelWidth(double requestedWidth)
    {
        var maximum = GetInfoPanelMaxWidth();
        var minimum = Math.Min(280, maximum);
        return Math.Clamp(requestedWidth, minimum, maximum);
    }

    private void OnInfoPanelResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (_tab?.IsPreviewExpanded == true)
            return;
        if (sender is not Control handle || !e.GetCurrentPoint(handle).Properties.IsLeftButtonPressed)
            return;
        _resizingPreview = true;
        InfoDrawer.Classes.Add("resizing");
        e.Pointer.Capture(handle);
        e.Handled = true;
    }

    private void OnInfoPanelResizeMoved(object? sender, PointerEventArgs e)
    {
        if (!_resizingPreview || sender is not Control handle || e.Pointer.Captured != handle)
            return;
        _pendingPreviewWidth = ClampInfoPanelWidth(
            InfoDrawer.Bounds.Width - e.GetPosition(InfoDrawer).X);
        if (!_previewResizeFramePending)
        {
            _previewResizeFramePending = true;
            Dispatcher.UIThread.Post(() =>
            {
                _previewResizeFramePending = false;
                if (!_resizingPreview)
                    return;
                InfoDrawer.SetCurrentValue(SplitView.OpenPaneLengthProperty, _pendingPreviewWidth);
                if (_tab != null)
                    _tab.InfoPanelWidth = _pendingPreviewWidth;
            }, DispatcherPriority.Render);
        }
        e.Handled = true;
    }

    private void OnInfoPanelResizeReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_resizingPreview)
            return;
        _resizingPreview = false;
        InfoDrawer.Classes.Remove("resizing");
        e.Pointer.Capture(null);
        if (_tab != null)
            _tab.InfoPanelWidth = InfoDrawer.OpenPaneLength;
        e.Handled = true;
    }

    private void OnPreviewExpandedChanged(object? sender, bool expanded)
    {
        if (_tab == null)
            return;
        if (expanded)
            _normalPreviewWidth = _tab.InfoPanelWidth;
        _tab.IsPreviewExpanded = expanded;
        if (_infoPanelResizeHandle != null) _infoPanelResizeHandle.IsVisible = !expanded;
        if (_infoPanelPane != null) _infoPanelPane.ColumnDefinitions[0].Width = new GridLength(expanded ? 0 : 6);
        InfoPanelControl.SetExpandedChrome(expanded);
        var targetWidth = expanded
            ? GetInfoPanelMaxWidth()
            : ClampInfoPanelWidth(_normalPreviewWidth);
        InfoDrawer.SetCurrentValue(SplitView.OpenPaneLengthProperty, targetWidth);
        if (!expanded)
            _tab.InfoPanelWidth = targetWidth;
        if (_infoPanelHost != null) ViewMotion.AnimateEnter(_infoPanelHost, fromOpacity: 0.4, durationMs: ViewMotion.FastDurationMs);
        InfoPanelControl.CompletePreviewTransition(expanded);
    }

    private async void NavigateBack(object? sender, RoutedEventArgs e)
    {
        if (_tab?.FileList.CanGoBack == true)
            await _tab.FileList.NavigateBackAsync();
    }

    private async void NavigateForward(object? sender, RoutedEventArgs e)
    {
        if (_tab?.FileList.CanGoForward == true)
            await _tab.FileList.NavigateForwardAsync();
    }

    private async void NavigateUp(object? sender, RoutedEventArgs e)
    {
        if (_tab?.FileList != null)
            await _tab.FileList.NavigateUpAsync();
    }

    private async void RefreshView(object? sender, RoutedEventArgs e)
    {
        if (_tab?.FileList != null)
            await _tab.FileList.RefreshCommand.ExecuteAsync(null);
    }

    private void OnRefreshDisks()
    {
        if (_diskManagement != null) _ = _diskManagement.RefreshAsync();
    }

    private void OnRefreshGitWorkspace()
    {
        if (_gitWorkspace != null) _ = _gitWorkspace.RefreshAsync(showProgress: true);
    }

    private void OnSettingsTargetRequested()
    {
        if (_tab?.FileList is { IsSettingsPage: true } fileList)
            ApplyPendingSettingsRequest(SettingsViewControl, fileList);
    }

    private static void ApplyPendingSettingsRequest(SettingsView view, FileListViewModel fileList)
    {
        var request = fileList.ConsumeSettingsRequest();
        if (request == null) return;
        view.PrepareForDisplay();
        if (request.AvailableVersion != null)
            view.ShowAvailableUpdate(request.AvailableVersion);
        else if (!string.IsNullOrWhiteSpace(request.MarketKeyword))
            view.OpenPluginMarketSearch(request.MarketKeyword);
        else if (!string.IsNullOrWhiteSpace(request.PageKey))
            view.SelectPage(request.PageKey);
    }

    private void OnGitActiveRepositoryChanged(string? repoName)
    {
        _tab?.FileList.UpdateGitWorkspaceBreadcrumb(repoName);
    }

    private async void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_tab?.FileList == null)
            return;
        if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(_searchBox?.Text))
        {
            await _tab.FileList.SearchCommand.ExecuteAsync(_searchBox.Text);
            if (_searchClearButton != null) _searchClearButton.IsVisible = true;
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_searchBox != null) _searchBox.Text = string.Empty;
            if (IsCompact)
            {
                _isPageSearchExpanded = false;
                UpdatePageSearchPresentation();
            }
            _fileListView?.RequestFileListFocus();
            await RestoreSearchOriginAsync();
        }
    }

    private async void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        var currentText = _searchBox?.Text ?? string.Empty;
        var hasQuery = !string.IsNullOrWhiteSpace(currentText);
        if (_searchClearButton != null) _searchClearButton.IsVisible = hasQuery;
        if (_isSwitchingTab) return;
        if (!hasQuery && _tab?.FileList.IsSearchMode == true
            && !string.Equals(currentText, _tab.FileList.SearchQuery ?? string.Empty, StringComparison.Ordinal))
            await RestoreSearchOriginAsync();
    }

    private async void ClearSearch(object? sender, RoutedEventArgs e)
    {
        if (_searchBox != null) _searchBox.Text = string.Empty;
        if (_searchClearButton != null) _searchClearButton.IsVisible = false;
        _fileListView?.RequestFileListFocus();
        await RestoreSearchOriginAsync();
    }

    private async Task RestoreSearchOriginAsync()
    {
        if (_isRestoringSearch || _tab?.FileList.IsSearchMode != true)
            return;
        _isRestoringSearch = true;
        try
        {
            await _tab.FileList.ExitSearchAsync();
        }
        finally
        {
            _isRestoringSearch = false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ThumbnailZoomPopup.IsOpen = false;
        if (_settings != null) _settings.SettingChanged -= OnSidebarWidthSettingChanged;
        FinishSidebarResize();
        _memoryLifetime?.SetState(DiagnosticObjectState.Disposed);
        _infoPanel?.ReleaseDiagnosticLifetime();
        ReleaseHostedContent(_infoPanelHost);
        ReleaseHostedContent(FileListHost);
        ReleaseHostedContent(HomeViewHost);
        ReleaseHostedContent(AiViewHost);
        ReleaseHostedContent(NetworkViewHost);
        ReleaseHostedContent(DiskManagementViewHost);
        ReleaseHostedContent(GitWorkspaceViewHost);
        foreach (var child in PluginPageHost.Children.ToArray())
        {
            var childVisual = ElementComposition.GetElementVisual(child);
            PluginPageHost.Children.Remove(child);
            DetachChildCompositionVisual(PluginPageHost, childVisual);
        }
        ReleaseHostedContent(SettingsViewHost);
        ReleaseBackdropBitmap();
        DisposeAllPluginSurfaceSlots();
        _diskManagement?.Dispose();
        _diskManagement = null;
        if (_gitWorkspace != null)
        {
            _gitWorkspace.ViewModel.ActiveRepositoryNameChanged -= OnGitActiveRepositoryChanged;
            _gitWorkspace.Dispose();
            _gitWorkspace = null;
        }
        _settingsView?.Dispose();
        _settingsView = null;
        SizeChanged -= OnWorkspaceSizeChanged;
        if (_infoPanel != null) _infoPanel.PreviewExpandedChanged -= OnPreviewExpandedChanged;
        if (_tab != null)
        {
            _tab.PropertyChanged -= OnTabPropertyChanged;
            _tab.FileList.PropertyChanged -= OnFileListPropertyChanged;
            _tab.FileList.DiskManagementRefreshRequested -= OnRefreshDisks;
            _tab.FileList.GitWorkspaceRefreshRequested -= OnRefreshGitWorkspace;
            _tab.FileList.SettingsTargetRequested -= OnSettingsTargetRequested;
            _tab.FileList.PluginSurfaceLaunchRequested -= OnPluginSurfaceLaunchRequested;
        }
        if (_toolbarControl != null)
        {
            _toolbarControl.DropdownStateChanged -= OnToolbarDropdownStateChanged;
            _toolbarControl.CloseDropdowns();
        }
        _breadcrumbControl?.CloseTransientUi();
        _fileListView?.DismissContextMenu();
        _fileListView = null;
        _tab = null;
    }

    private void OnPluginSurfaceLaunchRequested()
    {
        if (_tab?.FileList is { IsPluginPage: true } fileList)
            EnsurePluginSurfaceMounted(fileList, forceReload: true);
    }

    private void EnsurePluginSurfaceMounted(FileListViewModel fileList, bool forceReload = false)
    {
        var route = fileList.CurrentPath;
        var pending = fileList.ConsumePendingPluginSurface();

        if (_pluginSurfaces.TryGetValue(fileList, out var existing))
        {
            if (!string.Equals(existing.Route, route, StringComparison.Ordinal))
            {
                DisposePluginSurfaceSlot(fileList);
                existing = null;
            }
            else if (!forceReload && pending == null && (existing.View != null || existing.LoadCts != null || existing.Placeholder != null))
            {
                existing.LastActiveUtc = DateTime.UtcNow;
                SyncPluginSlotsVisualState();
                return;
            }
            else if (pending?.Payload != null &&
                     pending.ExistingSession == null &&
                     existing.View is { HasLiveSession: true } liveView)
            {
                existing.LastActiveUtc = DateTime.UtcNow;
                SyncPluginSlotsVisualState();
                _ = liveView.DispatchExternalEventAsync("select_target", pending.Payload);
                return;
            }
        }

        if (pending?.ExistingSession != null && pending.ExistingInvocation != null && (pending.InitialSchemaV2 != null || pending.InitialSchema != null))
        {
            var session = pending.ExistingSession;
            bool transferred = false;
            try
            {
                PluginSurfaceLoadTriggerCount++;
                if (pending.InitialSchemaV2 is { } schemaV2)
                    MountLivePluginSurfaceV2View(fileList, route, pending.PluginId, pending.SurfaceId, session, pending.ExistingInvocation, schemaV2);
                else
                    MountLivePluginSurfaceView(fileList, route, pending.PluginId, pending.SurfaceId, session, pending.ExistingInvocation, pending.InitialSchema!);
                transferred = true;
            }
            finally
            {
                if (!transferred) _ = session.DisposeAsync();
            }
            return;
        }
        if (pending?.ExistingSession != null)
            _ = pending.ExistingSession.DisposeAsync();

        if (!VirtualPath.TryParsePluginPath(route, out var pluginId, out var surfaceId))
            return;

        PluginSurfaceLoadTriggerCount++;
        _ = LoadPluginSurfaceAsync(fileList, route, pluginId, surfaceId, pending?.Payload);
    }

    private async Task LoadPluginSurfaceAsync(
        FileListViewModel fileList,
        string route,
        string pluginId,
        string surfaceId,
        Dictionary<string, System.Text.Json.JsonElement>? initialPayload)
    {
        DisposePluginSurfaceSlot(fileList);
        var cts = new CancellationTokenSource();
        var slot = new PluginTabSurfaceSlot
        {
            FileList = fileList,
            Route = route,
            PluginId = pluginId,
            SurfaceId = surfaceId,
            LoadCts = cts,
            LastActiveUtc = DateTime.UtcNow
        };
        _pluginSurfaces[fileList] = slot;

        var manager = fileList.PluginManagerInstance ?? App.Services?.GetService(typeof(Services.Plugins.PluginManager)) as Services.Plugins.PluginManager;
        var language = LocalizationService.Current?.Culture.Name ?? "zh-CN";

        // Instant first paint from bounded Schema snapshot when opening default surface (stale-while-revalidate).
        if (initialPayload == null &&
            manager != null &&
            manager.TryGetEnabledPluginSha256(pluginId, out var pluginSha256) &&
            manager.SurfaceSnapshots.TryGetV2(pluginId, surfaceId, language, pluginSha256, out var snapshot) &&
            snapshot != null)
        {
            var hydratingView = PluginSurfaceView.CreateHydrating(
                pluginId,
                fileList.ResolvePluginRouteTitle(route),
                fileList.ResolvePluginRouteIcon(route),
                snapshot,
                showEmbeddedHeader: true,
                CancellationToken.None);
            AttachViewToSlot(slot, hydratingView);
            if (ReferenceEquals(_tab?.FileList, fileList))
                fileList.UpdatePluginPageHeader(hydratingView.CurrentTitle, snapshot.Subtitle, hydratingView.CurrentIcon);
        }
        else
        {
            var placeholder = BuildPluginLoadingPlaceholder(fileList, route);
            slot.Placeholder = placeholder;
            PluginPageHost.Children.Add(placeholder);
        }
        SyncPluginSlotsVisualState();

        PluginSession? session = null;
        bool transferred = false;

        try
        {
            if (manager == null) return;
            session = await manager.OpenSurfaceSessionAsync(pluginId, [], cts.Token);
            var invocation = new PluginSdk.PluginInvocation(Guid.NewGuid().ToString("N"), surfaceId, [], session.WorkDirectory) { Culture = language };
            var schema = await session.OpenSurfaceV2Async(surfaceId, invocation, initialPayload, null, TimeSpan.FromSeconds(30), cts.Token);
            if (_disposed || cts.IsCancellationRequested || fileList.IsDisposed) return;

            if (initialPayload == null && manager.TryGetEnabledPluginSha256(pluginId, out var liveSha))
                manager.SurfaceSnapshots.SaveV2(pluginId, surfaceId, language, liveSha, schema);

            transferred = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed ||
                    cts.IsCancellationRequested ||
                    fileList.IsDisposed ||
                    !string.Equals(fileList.CurrentPath, route, StringComparison.Ordinal) ||
                    !_pluginSurfaces.TryGetValue(fileList, out var currentSlot) ||
                    !ReferenceEquals(currentSlot.LoadCts, cts))
                {
                    return false;
                }

                if (currentSlot.View is { IsHydrating: true } hydrating)
                {
                    hydrating.AttachLiveSession(session, invocation, schema, ownsSession: true);
                    if (ReferenceEquals(_tab?.FileList, fileList))
                        fileList.UpdatePluginPageHeader(hydrating.CurrentTitle, schema.Subtitle, hydrating.CurrentIcon);
                }
                else
                {
                    RemoveSlotPlaceholder(currentSlot);
                    var liveView = new PluginSurfaceView(session, invocation, schema, ownsSession: true, showEmbeddedHeader: true, CancellationToken.None);
                    AttachViewToSlot(currentSlot, liveView);
                    if (ReferenceEquals(_tab?.FileList, fileList))
                        fileList.UpdatePluginPageHeader(liveView.CurrentTitle, schema.Subtitle, liveView.CurrentIcon);
                }

                SyncPluginSlotsVisualState();
                return true;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed ||
                    cts.IsCancellationRequested ||
                    fileList.IsDisposed ||
                    !string.Equals(fileList.CurrentPath, route, StringComparison.Ordinal) ||
                    !_pluginSurfaces.TryGetValue(fileList, out var currentSlot) ||
                    !ReferenceEquals(currentSlot.LoadCts, cts))
                {
                    return;
                }

                if (currentSlot.View is { IsHydrating: true } hydrating)
                {
                    hydrating.ShowHydrationError(ex.Message);
                    return;
                }

                RemoveSlotPlaceholder(currentSlot);
                var errorView = new TextBlock
                {
                    Text = ex.Message,
                    Classes = { "settings-description" },
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin = new Thickness(24)
                };
                currentSlot.Placeholder = errorView;
                PluginPageHost.Children.Add(errorView);
                SyncPluginSlotsVisualState();
            });
        }
        finally
        {
            if (session != null && !transferred)
                await session.DisposeAsync();
            if (_pluginSurfaces.TryGetValue(fileList, out var currentSlot) && ReferenceEquals(currentSlot.LoadCts, cts))
                currentSlot.LoadCts = null;
            cts.Dispose();
        }
    }

    private void MountLivePluginSurfaceView(
        FileListViewModel fileList,
        string route,
        string pluginId,
        string surfaceId,
        Services.Plugins.PluginSession session,
        PluginSdk.PluginInvocation invocation,
        PluginSdk.PluginSurfaceSchema schema)
        => MountLivePluginSurfaceV2View(fileList, route, pluginId, surfaceId, session, invocation, PluginSdk.SurfaceV1ToV2Adapter.ConvertSchema(schema));

    private void MountLivePluginSurfaceV2View(
        FileListViewModel fileList,
        string route,
        string pluginId,
        string surfaceId,
        Services.Plugins.PluginSession session,
        PluginSdk.PluginInvocation invocation,
        PluginSdk.PluginSurfaceV2Schema schema)
    {
        DisposePluginSurfaceSlot(fileList);
        var slot = new PluginTabSurfaceSlot
        {
            FileList = fileList,
            Route = route,
            PluginId = pluginId,
            SurfaceId = surfaceId,
            LastActiveUtc = DateTime.UtcNow
        };
        _pluginSurfaces[fileList] = slot;
        var view = new PluginSurfaceView(session, invocation, schema, ownsSession: true, showEmbeddedHeader: true, CancellationToken.None);
        AttachViewToSlot(slot, view);
        SyncPluginSlotsVisualState();
        if (ReferenceEquals(_tab?.FileList, fileList))
            fileList.UpdatePluginPageHeader(view.CurrentTitle, schema.Subtitle, view.CurrentIcon);
    }

    private void AttachViewToSlot(PluginTabSurfaceSlot slot, PluginSurfaceView view)
    {
        RemoveSlotPlaceholder(slot);
        if (slot.View != null)
        {
            UnwirePluginSurfaceView(slot);
            PluginPageHost.Children.Remove(slot.View);
            slot.View.Dispose();
        }
        slot.View = view;
        WirePluginSurfaceView(slot, view);
        PluginPageHost.Children.Add(view);
    }

    private void WirePluginSurfaceView(PluginTabSurfaceSlot slot, PluginSurfaceView view)
    {
        UnwirePluginSurfaceView(slot);
        slot.HeaderHandler = (title, subtitle) =>
        {
            if (ReferenceEquals(_tab?.FileList, slot.FileList))
                slot.FileList.UpdatePluginPageHeader(title, subtitle, view.CurrentIcon);
        };
        slot.OpenDirectoryHandler = path =>
        {
            if (TopLevel.GetTopLevel(this) is MainWindow window) _ = window.OpenNewTabAsync(path);
            else _ = slot.FileList.NavigateToAsync(path);
        };
        slot.NavigateSurfaceHandler = (targetPluginId, targetSurfaceId, payload) =>
            _ = slot.FileList.OpenPluginSurfaceTabAsync(targetPluginId, targetSurfaceId, payload);
        slot.DirectoryChangedHandler = root =>
        {
            var contributions = slot.FileList.PluginContributions;
            contributions?.InvalidateDecorations(root);
            _ = contributions?.RefreshSidebarBadgesAsync();
        };

        view.HeaderChanged += slot.HeaderHandler;
        view.OpenDirectoryRequested += slot.OpenDirectoryHandler;
        view.NavigateSurfaceRequested += slot.NavigateSurfaceHandler;
        view.DirectoryChangedRequested += slot.DirectoryChangedHandler;
    }

    private static void UnwirePluginSurfaceView(PluginTabSurfaceSlot slot)
    {
        if (slot.View == null) return;
        if (slot.HeaderHandler != null) slot.View.HeaderChanged -= slot.HeaderHandler;
        if (slot.OpenDirectoryHandler != null) slot.View.OpenDirectoryRequested -= slot.OpenDirectoryHandler;
        if (slot.NavigateSurfaceHandler != null) slot.View.NavigateSurfaceRequested -= slot.NavigateSurfaceHandler;
        if (slot.DirectoryChangedHandler != null) slot.View.DirectoryChangedRequested -= slot.DirectoryChangedHandler;
        slot.HeaderHandler = null;
        slot.OpenDirectoryHandler = null;
        slot.NavigateSurfaceHandler = null;
        slot.DirectoryChangedHandler = null;
    }

    private Control BuildPluginLoadingPlaceholder(FileListViewModel fileList, string route)
    {
        var title = fileList.ResolvePluginRouteTitle(route);
        var iconData = fileList.ResolvePluginRouteIcon(route);

        var icon = new PathIcon
        {
            Width = 22,
            Height = 22,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        try { icon.Data = Avalonia.Media.Geometry.Parse(iconData); } catch { }
        icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable("TextMutedBrush"));

        var titleText = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = Avalonia.Media.FontWeight.Medium,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };
        titleText.Bind(TextBlock.ForegroundProperty, titleText.GetResourceObservable("TextSecondaryBrush"));

        var progress = new ProgressBar
        {
            Width = 120,
            Height = 2.5,
            IsIndeterminate = true,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center
        };

        var stack = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children = { icon, titleText, progress }
        };

        var host = new Border { Child = stack };
        host.Bind(Border.BackgroundProperty, host.GetResourceObservable("WorkspaceContentBrush"));
        return host;
    }

    private void SyncPluginSlotsVisualState()
    {
        var activeFileList = _tab?.FileList;
        var showActivePlugin = activeFileList?.IsPluginPage == true;
        var workspaceVisible = !_disposed && !IsDetaching && IsVisible && _windowVisible;

        foreach (var slot in _pluginSurfaces.Values)
        {
            var isCurrent = showActivePlugin &&
                ReferenceEquals(slot.FileList, activeFileList) &&
                string.Equals(slot.Route, activeFileList!.CurrentPath, StringComparison.Ordinal);
            if (isCurrent)
                slot.LastActiveUtc = DateTime.UtcNow;

            if (slot.View != null)
            {
                slot.View.IsVisible = isCurrent;
                slot.View.UpdateActivity(isCurrent && workspaceVisible);
            }
            if (slot.Placeholder != null)
                slot.Placeholder.IsVisible = isCurrent && slot.View == null;
        }
    }

    private void TrimBackgroundPluginSurfaces(FileListViewModel? keepActive)
    {
        var background = _pluginSurfaces.Values
            .Where(s => !ReferenceEquals(s.FileList, keepActive))
            .OrderBy(s => s.LastActiveUtc)
            .ToArray();
        var overflow = background.Length - MaxRetainedBackgroundPluginSurfaces;
        for (int i = 0; i < overflow; i++)
            DisposePluginSurfaceSlot(background[i].FileList);
    }

    private void RemoveSlotPlaceholder(PluginTabSurfaceSlot slot)
    {
        if (slot.Placeholder == null) return;
        PluginPageHost.Children.Remove(slot.Placeholder);
        slot.Placeholder = null;
    }

    private void DisposePluginSurfaceSlot(FileListViewModel fileList)
    {
        if (!_pluginSurfaces.Remove(fileList, out var slot))
            return;
        if (slot.View != null)
        {
            var viewVisual = ElementComposition.GetElementVisual(slot.View);
            PluginPageHost.Children.Remove(slot.View);
            DetachChildCompositionVisual(PluginPageHost, viewVisual);
        }
        if (slot.Placeholder != null)
        {
            var placeholderVisual = ElementComposition.GetElementVisual(slot.Placeholder);
            PluginPageHost.Children.Remove(slot.Placeholder);
            DetachChildCompositionVisual(PluginPageHost, placeholderVisual);
        }
        DisposeDetachedPluginSurfaceSlot(slot);
    }

    private static void DisposeDetachedPluginSurfaceSlot(PluginTabSurfaceSlot slot)
    {
        try { slot.LoadCts?.Cancel(); } catch { }
        slot.LoadCts = null;
        if (slot.View != null)
        {
            UnwirePluginSurfaceView(slot);
            slot.View.Dispose();
            slot.View = null;
        }
        slot.Placeholder = null;
    }

    private void DisposeAllPluginSurfaceSlots()
    {
        foreach (var fl in _pluginSurfaces.Keys.ToArray())
            DisposePluginSurfaceSlot(fl);
    }
}
