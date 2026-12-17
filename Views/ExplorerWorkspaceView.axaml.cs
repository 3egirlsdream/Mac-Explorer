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
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LiquidGlassAvaloniaUI;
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

    public event Action<ExplorerTabViewModel>? WorkspaceActivated;
    internal event Action<ExplorerWorkspaceView>? TaskPanelRequested;
    internal event Action<bool>? SingleSidebarOpenChanged;
    internal AppButton StatusTaskButton => TaskButton;
    internal AnimatedProgressBar StatusTaskProgressBar => TaskProgressBar;

    public ExplorerWorkspaceView() : this(null) { }

    internal ExplorerWorkspaceView(ISettingsService? settings)
    {
        _settings = settings;
        _singleSidebarOpen = WorkspaceSidebarPreferences.IsOpen(_settings);
        _memoryLifetime = MemoryDiagnostics.Track(this, DiagnosticObjectKind.Workspace);
        InitializeComponent();
        SidebarSplitView.PropertyChanged += (_, change) =>
        {
            if (change.Property != SplitView.IsPaneOpenProperty) return;
            var open = SidebarSplitView.IsPaneOpen;
            if (!open) FinishSidebarResize();
            PseudoClasses.Set(":sidebar-rail", !open);
            SidebarControl.SetRailMode(!open);
        };
        SyncSidebarOpenState();
        SidebarControl.SidebarToggleRequested += ToggleSidebar;
        ThumbnailZoomSlider.ValueChanged += OnThumbnailZoomValueChanged;
        ThumbnailZoomSlider.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(ThumbnailZoomSlider).Properties.IsLeftButtonPressed) return;
            _zoomSliderPointer = e.Pointer;
        }, RoutingStrategies.Tunnel, handledEventsToo: true);
        ThumbnailZoomSlider.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (ReferenceEquals(_zoomSliderPointer, e.Pointer)) CompleteThumbnailZoomGesture();
        }, RoutingStrategies.Bubble, handledEventsToo: true);
        ThumbnailZoomSlider.AddHandler(Thumb.DragCompletedEvent, (_, _) => CompleteThumbnailZoomGesture(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        ThumbnailZoomSlider.AddHandler(KeyUpEvent, (_, _) => CommitThumbnailZoomSize(),
            RoutingStrategies.Bubble, handledEventsToo: true);
        ThumbnailZoomSlider.LostFocus += (_, _) => CommitThumbnailZoomSize();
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
        if (_settings == null || _disposed) return;
        _settings.SettingChanged += OnSidebarWidthSettingChanged;
        OnSidebarWidthSettingChanged(WorkspaceSidebarPreferences.WidthKey);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ThumbnailZoomPopup.IsOpen = false;
        if (_settings != null) _settings.SettingChanged -= OnSidebarWidthSettingChanged;
        FinishSidebarResize();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnSidebarWidthSettingChanged(string key)
    {
        if (key != WorkspaceSidebarPreferences.WidthKey) return;
        _sidebarWidth = WorkspaceSidebarPreferences.GetWidth(_settings);
        InvalidateMeasure();
    }

    private void ApplySidebarAppearance()
    {
        SidebarAppearance.Apply(SidebarSurface, ActualThemeVariant == ThemeVariant.Dark);
        SidebarSurface.Bind(LiquidGlassSurface.RefractionAmountProperty, this.GetResourceObservable("WorkspaceSidebarRefraction"));
        SidebarSurface.Bind(LiquidGlassSurface.RefractionHeightProperty, this.GetResourceObservable("WorkspaceSidebarRefractionHeight"));
    }

    public ExplorerTabViewModel? Tab => DataContext as ExplorerTabViewModel;
    public FileListView FileListView => FileListControl;
    private InfoPanelView? _infoPanel;
    private InfoPanelView InfoPanelControl
    {
        get
        {
            if (_infoPanel != null) return _infoPanel;
            _infoPanel = LoadPage<InfoPanelView>(InfoPanelHost, "InfoPanelControl");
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

    private SettingsView? _settingsView;
    private PluginSurfaceView? _pluginSurfaceView;
    private FileListViewModel? _pluginSurfaceFileList;
    private string? _activePluginRoute;
    private FileListViewModel? _pluginSurfaceLoadingFileList;
    private string? _pluginSurfaceLoadingRoute;
    private CancellationTokenSource? _pluginSurfaceLoadCts;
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
                InfoPanelResizeHandle.IsVisible = !expanded;
                InfoPanelPane.ColumnDefinitions[0].Width = new GridLength(expanded ? 0 : 6);
                _infoPanel?.RestorePreviewExpanded(expanded);
                _infoPanel?.SetExpandedChrome(expanded);
                if (Bounds.Width > 0)
                    InfoDrawer.SetCurrentValue(SplitView.OpenPaneLengthProperty,
                        expanded ? GetInfoPanelMaxWidth() : ClampInfoPanelWidth(_normalPreviewWidth));
            }

            _isPageSearchExpanded = _tab?.FileList.IsSearchMode == true;
            var query = _tab?.FileList.SearchQuery ?? string.Empty;
            if (!string.Equals(SearchBox.Text, query, StringComparison.Ordinal))
                SearchBox.SetCurrentValue(TextBox.TextProperty, query);
            SearchClearButton.IsVisible = !string.IsNullOrWhiteSpace(query);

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
        (_pluginSurfaceView as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
        (_settingsView as IWorkspaceTabChangeAware)?.OnTabChanging(oldTab, newTab);
    }

    internal void ReleaseBackdropBitmap(bool invalidate = true) => SidebarBackdropControl?.ReleaseBitmap(invalidate);
    internal void InvalidateBackdrop() => SidebarBackdropControl?.InvalidateVisual();

    internal int EvictDirectoryCache(string directoryPath) => FileListControl.EvictDirectoryCache(directoryPath);

    internal void SetWindowVisible(bool visible)
    {
        if (_windowVisible == visible) return;
        _windowVisible = visible;
        SyncWorkspaceVisibility();
    }

    internal void SyncWorkspaceVisibility()
    {
        var workspaceVisible = !_disposed && !IsDetaching && IsVisible && _windowVisible;
        var fileListVisible = workspaceVisible && FileListControl.IsVisible;
        FileListControl.SetWorkspaceVisible(fileListVisible);
        _tab?.FileList.SetWorkspaceVisible(fileListVisible);
        _pluginSurfaceView?.UpdateActivity(workspaceVisible && _tab?.FileList.IsPluginPage == true);
    }

    internal void ReleaseUnusedPages(
        bool keepHome,
        bool keepAi,
        bool keepNetwork,
        bool keepDisk,
        bool keepGit,
        bool keepSettings,
        IReadOnlySet<string>? keepPluginRoutes)
    {
        if (_disposed) return;
        if (!keepHome && HomeViewHost.Content != null)
        {
            (HomeViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(_tab, null);
            HomeViewHost.Content = null;
        }
        if (!keepAi && AiViewHost.Content != null)
        {
            (AiViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(_tab, null);
            AiViewHost.Content = null;
        }
        if (!keepNetwork && NetworkViewHost.Content != null)
        {
            (NetworkViewHost.Content as IWorkspaceTabChangeAware)?.OnTabChanging(_tab, null);
            NetworkViewHost.Content = null;
        }
        if (!keepDisk && _diskManagement != null)
        {
            DiskManagementViewHost.Content = null;
            _diskManagement.Dispose();
            _diskManagement = null;
        }
        if (!keepGit && _gitWorkspace != null)
        {
            GitWorkspaceViewHost.Content = null;
            _gitWorkspace.ViewModel.ActiveRepositoryNameChanged -= OnGitActiveRepositoryChanged;
            _gitWorkspace.Dispose();
            _gitWorkspace = null;
        }
        if (!keepSettings && _settingsView != null)
        {
            SettingsViewHost.Content = null;
            _settingsView.Dispose();
            _settingsView = null;
        }
        bool hasLoadingPlugin =
            _pluginSurfaceLoadCts != null ||
            _pluginSurfaceLoadingFileList != null ||
            _pluginSurfaceLoadingRoute != null;
        bool keepLoadingPlugin =
            hasLoadingPlugin &&
            _pluginSurfaceLoadingFileList?.IsDisposed == false &&
            _pluginSurfaceLoadingRoute != null &&
            keepPluginRoutes?.Contains(_pluginSurfaceLoadingRoute) == true;
        bool hasMountedPlugin =
            _pluginSurfaceView != null ||
            _pluginSurfaceFileList != null ||
            _activePluginRoute != null;
        bool keepMountedPlugin =
            hasMountedPlugin &&
            _pluginSurfaceFileList?.IsDisposed == false &&
            _activePluginRoute != null &&
            keepPluginRoutes?.Contains(_activePluginRoute) == true;

        if (hasLoadingPlugin && !keepLoadingPlugin)
            DisposePluginSurfaceView();
        else if (hasMountedPlugin && !keepMountedPlugin)
            DisposeMountedPluginSurfaceView();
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
        FileListControl.IsVisible = fileList != null && !isCustomPage;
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
        var showPluginPage = fileList?.IsPluginPage == true;
        PluginPageHost.IsVisible = showPluginPage;
        if (showPluginPage && fileList != null)
        {
            if (_pluginSurfaceView != null &&
                (!ReferenceEquals(_pluginSurfaceFileList, fileList) ||
                 !string.Equals(_activePluginRoute, fileList.CurrentPath, StringComparison.Ordinal)))
            {
                DisposePluginSurfaceView();
            }
            EnsurePluginSurfaceMounted(fileList);
        }
        else if (!showPluginPage &&
                 (_pluginSurfaceView != null ||
                  _pluginSurfaceLoadCts != null ||
                  _pluginSurfaceFileList != null ||
                  _pluginSurfaceLoadingFileList != null))
        {
            DisposePluginSurfaceView();
        }
        if (_pluginSurfaceView != null) _pluginSurfaceView.IsVisible = showPluginPage;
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
        ToolbarSurface.IsVisible = fileList != null && !isCustomPage;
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
        ThumbnailZoomHost.IsVisible = FileListControl.IsVisible && _tab?.FileList.ViewMode == ViewMode.Grid;
        if (!ThumbnailZoomHost.IsVisible) ThumbnailZoomPopup.IsOpen = false;
        if (_tab is not { FileList: var fileList }) return;
        _syncingThumbnailZoom = true;
        try
        {
            if (_zoomSliderPointer == null)
                ThumbnailZoomSlider.Value = fileList.GridThumbnailSize;
            UpdateThumbnailZoomDisplay(CurrentThumbnailZoomSize);
            UpdateGridDisplayOptionStates(fileList);
        }
        finally
        {
            _syncingThumbnailZoom = false;
        }
    }

    private int CurrentThumbnailZoomSize => Math.Clamp(
        (int)Math.Round(ThumbnailZoomSlider.Value, MidpointRounding.AwayFromZero),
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
            FileListControl.PreviewGridThumbnailSize(size);
            fileList.PreviewGridThumbnailSize(size);
        }
        else
        {
            FileListControl.CommitGridThumbnailSize();
            fileList.CommitGridThumbnailSize(size);
        }
    }

    private void UpdateThumbnailZoomDisplay(int size)
    {
        ThumbnailZoomValueLabel.Text = Services.Impl.LocalizationText.Get("file_gallery.zoom_value", size);
        ThumbnailZoomDecreaseButton.IsEnabled = size > FileThumbnailSizing.MinGridSize;
        ThumbnailZoomIncreaseButton.IsEnabled = size < FileThumbnailSizing.MaxGridSize;
    }

    private void UpdateGridDisplayOptionStates(FileListViewModel fileList)
    {
        var style = fileList.GridLayoutStyle;
        GridLayoutStandardButton.Classes.Set("active", style == GridLayoutStyle.Standard);
        GridLayoutCompactButton.Classes.Set("active", style == GridLayoutStyle.CompactGrid);
        GridLayoutWaterfallButton.Classes.Set("active", style == GridLayoutStyle.Waterfall);
        var densityEnabled = style != GridLayoutStyle.Standard;
        GridDensitySection.IsEnabled = densityEnabled;
        GridDensitySection.Opacity = densityEnabled ? 1.0 : 0.42;
        ToolTip.SetTip(GridDensitySection, densityEnabled
            ? null
            : Services.Impl.LocalizationText.Get("file_grid.density.disabled_hint"));

        var density = fileList.GridDensity;
        GridDensityUltraCompactButton.Classes.Set("active", density == GridDensity.UltraCompact);
        GridDensityCompactButton.Classes.Set("active", density == GridDensity.Compact);
        GridDensityComfortableButton.Classes.Set("active", density == GridDensity.Comfortable);
    }

    private void CompleteThumbnailZoomGesture()
    {
        if (_zoomSliderPointer == null) return;
        var size = CurrentThumbnailZoomSize;
        _zoomSliderPointer = null;
        _syncingThumbnailZoom = true;
        try { ThumbnailZoomSlider.Value = size; }
        finally { _syncingThumbnailZoom = false; }
        UpdateThumbnailZoomDisplay(size);
        FileListControl.CommitGridThumbnailSize();
        _tab?.FileList.CommitGridThumbnailSize(size);
    }

    private void CommitThumbnailZoomSize()
    {
        if (_syncingThumbnailZoom || _zoomSliderPointer != null) return;
        FileListControl.CommitGridThumbnailSize();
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
        FileListControl.CommitGridThumbnailSize();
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
        FileListControl.CommitGridThumbnailSize();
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
        FileListControl.KeepThumbnailZoomFocus = true;
        SyncThumbnailZoomSlider();
        ThumbnailZoomSlider.Focus();
    }

    private void OnThumbnailZoomPopupClosed(object? sender, EventArgs e)
    {
        FileListControl.KeepThumbnailZoomFocus = false;
        _zoomSliderPointer = null;
        FileListControl.CommitGridThumbnailSize();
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
        if (shouldOpen) _ = InfoPanelControl;
        InfoDrawer.IsPaneOpen = shouldOpen;
        if (shouldOpen && !wasOpen)
            ViewMotion.AnimateEnter(InfoPanelPane, fromX: 20, fromOpacity: 0, durationMs: ViewMotion.StandardDurationMs);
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
            BreadcrumbControl.FocusPathInput();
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
        if (!IsCompact)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            return;
        }

        _isPageSearchExpanded = !_isPageSearchExpanded;
        UpdatePageSearchPresentation();
        if (_isPageSearchExpanded)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }
    }

    private void OnTogglePageSearch(object? sender, RoutedEventArgs e)
    {
        TogglePageSearch();
        e.Handled = true;
    }

    private void UpdatePageSearchPresentation()
    {
        var isCustomPage = _tab?.FileList.IsCustomWorkspacePage == true;
        if (isCustomPage)
        {
            SearchToggleButton.IsVisible = SearchHost.IsVisible = false;
            BreadcrumbControl.IsVisible = false;
            return;
        }
        var expanded = IsCompact && _isPageSearchExpanded;
        Grid.SetColumn(SearchControls, expanded ? 1 : 2);
        Grid.SetColumnSpan(SearchControls, expanded ? 2 : 1);
        SearchHost.Classes.Set("expanded", expanded);
        SearchToggleButton.IsVisible = IsCompact && !_isPageSearchExpanded;
        SearchHost.IsVisible = !IsCompact || _isPageSearchExpanded;
        BreadcrumbControl.IsVisible = !IsCompact || !_isPageSearchExpanded;
    }

    public bool HasOpenToolbarPopup => ToolbarControl.IsAnyDropdownOpen;

    public void ToggleToolbarMenu(ToolbarMenuKind kind) => ToolbarControl.ToggleMenu(kind);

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
        FileListControl.DismissContextMenu();
        ToolbarControl.CloseDropdownsFromPointerSource(source);
        BreadcrumbControl.CloseTransientUiFromPointerSource(source);
    }

    public void DeactivateTransientUi()
    {
        FinishSidebarResize();
        SidebarControl.CancelPinDrag();
        SidebarControl.CancelGroupDrag();
        CloseTransientUi(null);
        FileListControl.DeactivateTabInteraction();
    }

    public bool TryHandleEscape()
    {
        if (TryCloseThumbnailZoomPopup()) return true;
        if (SidebarControl.CancelPinDrag() || SidebarControl.CancelGroupDrag()) return true;
        if (FileListControl.TryDismissContextMenu())
            return true;
        if (BreadcrumbControl.TryCloseTransientUi())
        {
            FileListControl.RequestFileListFocus();
            return true;
        }
        if (ToolbarControl.TryCloseDropdown())
        {
            FileListControl.RequestFileListFocus();
            return true;
        }
        if (_isPageSearchExpanded && !SearchBox.IsKeyboardFocusWithin)
        {
            _isPageSearchExpanded = false;
            UpdatePageSearchPresentation();
            FileListControl.RequestFileListFocus();
            return true;
        }
        if (FileListControl.TryExitGallery()) return true;
        if (IsCompact && InfoDrawer.IsPaneOpen && _tab?.FileList != null)
        {
            _tab.FileList.IsInfoPanelVisible = false;
            FileListControl.RequestFileListFocus();
            return true;
        }
        return false;
    }

    public bool TryHandleFileShortcut(KeyEventArgs e)
    {
        if (FileListControl.IsVisible)
            return FileListControl.TryHandleFileShortcut(e);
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
        InactivePreviewPlaceholder.IsVisible = !enabled;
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
        InfoPanelResizeHandle.IsVisible = !expanded;
        InfoPanelPane.ColumnDefinitions[0].Width = new GridLength(expanded ? 0 : 6);
        InfoPanelControl.SetExpandedChrome(expanded);
        var targetWidth = expanded
            ? GetInfoPanelMaxWidth()
            : ClampInfoPanelWidth(_normalPreviewWidth);
        InfoDrawer.SetCurrentValue(SplitView.OpenPaneLengthProperty, targetWidth);
        if (!expanded)
            _tab.InfoPanelWidth = targetWidth;
        ViewMotion.AnimateEnter(InfoPanelHost, fromOpacity: 0.4, durationMs: ViewMotion.FastDurationMs);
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
        if (e.Key == Key.Enter && !string.IsNullOrWhiteSpace(SearchBox.Text))
        {
            await _tab.FileList.SearchCommand.ExecuteAsync(SearchBox.Text);
            SearchClearButton.IsVisible = true;
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            SearchBox.Text = string.Empty;
            if (IsCompact)
            {
                _isPageSearchExpanded = false;
                UpdatePageSearchPresentation();
            }
            FileListControl.RequestFileListFocus();
            await RestoreSearchOriginAsync();
        }
    }

    private async void OnSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        var currentText = SearchBox.Text ?? string.Empty;
        var hasQuery = !string.IsNullOrWhiteSpace(currentText);
        SearchClearButton.IsVisible = hasQuery;
        if (_isSwitchingTab) return;
        if (!hasQuery && _tab?.FileList.IsSearchMode == true
            && !string.Equals(currentText, _tab.FileList.SearchQuery ?? string.Empty, StringComparison.Ordinal))
            await RestoreSearchOriginAsync();
    }

    private async void ClearSearch(object? sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchClearButton.IsVisible = false;
        FileListControl.RequestFileListFocus();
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
        InfoPanelHost.Content = null;
        HomeViewHost.Content = null;
        AiViewHost.Content = null;
        NetworkViewHost.Content = null;
        DiskManagementViewHost.Content = null;
        GitWorkspaceViewHost.Content = null;
        PluginPageHost.Content = null;
        SettingsViewHost.Content = null;
        ReleaseBackdropBitmap();
        DisposePluginSurfaceView();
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
        ToolbarControl.CloseDropdowns();
        BreadcrumbControl.CloseTransientUi();
        FileListControl.DismissContextMenu();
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
        if (!forceReload && pending == null && _pluginSurfaceView != null && string.Equals(_activePluginRoute, route, StringComparison.Ordinal))
            return;
        if (!forceReload && pending == null && _pluginSurfaceView == null &&
            ReferenceEquals(_pluginSurfaceLoadingFileList, fileList) &&
            string.Equals(_pluginSurfaceLoadingRoute, route, StringComparison.Ordinal))
            return;

        if (pending?.ExistingSession != null && pending.ExistingInvocation != null && pending.InitialSchema != null)
        {
            var session = pending.ExistingSession;
            bool transferred = false;
            try
            {
                MountPluginSurfaceView(fileList, route, session, pending.ExistingInvocation, pending.InitialSchema);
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

        // If already mounted for same plugin+surface and only a payload jump arrived, forward as external event!
        if (pending?.Payload != null && _pluginSurfaceView != null && string.Equals(_activePluginRoute, route, StringComparison.Ordinal))
        {
            _ = _pluginSurfaceView.DispatchExternalEventAsync("select_target", pending.Payload);
            return;
        }

        _ = LoadPluginSurfaceAsync(fileList, route, pluginId, surfaceId, pending?.Payload);
    }

    private async Task LoadPluginSurfaceAsync(
        FileListViewModel fileList,
        string route,
        string pluginId,
        string surfaceId,
        Dictionary<string, System.Text.Json.JsonElement>? initialPayload)
    {
        _pluginSurfaceLoadCts?.Cancel();
        var cts = _pluginSurfaceLoadCts = new CancellationTokenSource();
        _pluginSurfaceLoadingFileList = fileList;
        _pluginSurfaceLoadingRoute = route;
        PluginSession? session = null;
        bool transferred = false;

        try
        {
            var manager = fileList.PluginManagerInstance ?? App.Services?.GetService(typeof(Services.Plugins.PluginManager)) as Services.Plugins.PluginManager;
            if (manager == null) return;
            session = await manager.OpenSurfaceSessionAsync(pluginId, [], cts.Token);
            var language = LocalizationService.Current?.Culture.Name ?? "zh-CN";
            var invocation = new PluginSdk.PluginInvocation(Guid.NewGuid().ToString("N"), surfaceId, [], session.WorkDirectory) { Culture = language };
            var schema = await session.OpenSurfaceAsync(surfaceId, invocation, initialPayload, null, TimeSpan.FromSeconds(30), cts.Token);
            if (_disposed || cts.IsCancellationRequested) return;
            transferred = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_disposed || cts.IsCancellationRequested || _tab?.FileList != fileList || !string.Equals(fileList.CurrentPath, route, StringComparison.Ordinal))
                    return false;
                MountPluginSurfaceView(fileList, route, session, invocation, schema);
                return true;
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || !string.Equals(fileList.CurrentPath, route, StringComparison.Ordinal)) return;
                PluginPageHost.Content = new TextBlock
                {
                    Text = ex.Message,
                    Classes = { "settings-description" },
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap,
                    Margin = new Thickness(24)
                };
            });
        }
        finally
        {
            if (session != null && !transferred)
                await session.DisposeAsync();
            if (ReferenceEquals(_pluginSurfaceLoadCts, cts))
            {
                _pluginSurfaceLoadCts = null;
                _pluginSurfaceLoadingFileList = null;
                _pluginSurfaceLoadingRoute = null;
            }
            cts.Dispose();
        }
    }

    private void MountPluginSurfaceView(
        FileListViewModel fileList,
        string route,
        Services.Plugins.PluginSession session,
        PluginSdk.PluginInvocation invocation,
        PluginSdk.PluginSurfaceSchema schema)
    {
        DisposePluginSurfaceView();
        var view = new PluginSurfaceView(session, invocation, schema, ownsSession: true, showEmbeddedHeader: true, CancellationToken.None);
        view.HeaderChanged += (title, subtitle) => _tab?.FileList.UpdatePluginPageHeader(title, subtitle, view.CurrentIcon);
        view.OpenDirectoryRequested += path =>
        {
            if (TopLevel.GetTopLevel(this) is MainWindow window) _ = window.OpenNewTabAsync(path);
            else _ = _tab?.FileList.NavigateToAsync(path);
        };
        view.NavigateSurfaceRequested += (targetPluginId, targetSurfaceId, payload) =>
            _ = _tab?.FileList.OpenPluginSurfaceTabAsync(targetPluginId, targetSurfaceId, payload);
        view.DirectoryChangedRequested += root =>
        {
            var contributions = _tab?.FileList.PluginContributions;
            contributions?.InvalidateDecorations(root);
            _ = contributions?.RefreshSidebarBadgesAsync();
        };
        _pluginSurfaceView = view;
        _pluginSurfaceFileList = fileList;
        _activePluginRoute = route;
        PluginPageHost.Content = view;
        fileList.UpdatePluginPageHeader(view.CurrentTitle, schema.Subtitle, view.CurrentIcon);
    }

    private void DisposePluginSurfaceView()
    {
        _pluginSurfaceLoadCts?.Cancel();
        _pluginSurfaceLoadCts = null;
        _pluginSurfaceLoadingFileList = null;
        _pluginSurfaceLoadingRoute = null;
        DisposeMountedPluginSurfaceView();
    }

    private void DisposeMountedPluginSurfaceView()
    {
        if (_pluginSurfaceView != null)
        {
            PluginPageHost.Content = null;
            _pluginSurfaceView.Dispose();
            _pluginSurfaceView = null;
        }
        _pluginSurfaceFileList = null;
        _activePluginRoute = null;
    }
}
