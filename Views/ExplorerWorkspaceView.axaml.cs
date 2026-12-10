using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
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
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class ExplorerWorkspaceView : UserControl, ILivePreviewWorkspace, IDisposable
{
    private const string SidebarWidthSetting = "workspace_sidebar_width";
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
    private bool _resizingPreview;
    private double _normalPreviewWidth = 380;
    private double _pendingPreviewWidth;
    private bool _previewResizeFramePending;
    private bool _disposed;
    private long _activationGeneration;
    private IPointer? _zoomSliderPointer;
    private IPointer? _sidebarResizePointer;
    private double _sidebarResizeStartX;
    private double _sidebarResizeStartWidth;
    private int _sidebarWidth;
    private int? _sidebarDragWidth;
    private bool _appliedForceCompact;

    public event Action<ExplorerTabViewModel>? WorkspaceActivated;

    public ExplorerWorkspaceView() : this(null) { }

    internal ExplorerWorkspaceView(ISettingsService? settings)
    {
        _settings = settings;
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
        OnSidebarWidthSettingChanged(SidebarWidthSetting);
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
        if (key != SidebarWidthSetting) return;
        _sidebarWidth = _settings!.Get(SidebarWidthSetting, 0);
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

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ForceCompactProperty)
        {
            WorkspaceSurface.Classes.Set("split", ForceCompact);
            ApplyResponsiveLayout(Bounds.Width);
        }
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        ThumbnailZoomPopup.IsOpen = false;
        if (_tab != null)
        {
            _tab.PropertyChanged -= OnTabPropertyChanged;
            _tab.FileList.PropertyChanged -= OnFileListPropertyChanged;
            _tab.FileList.DiskManagementRefreshRequested -= OnRefreshDisks;
            _tab.FileList.GitWorkspaceRefreshRequested -= OnRefreshGitWorkspace;
        }

        base.OnDataContextChanged(e);
        _tab = Tab;
        if (ForceCompact)
            SidebarSplitView.IsPaneOpen = _tab?.IsSplitSidebarOpen == true;
        _memoryLifetime?.Link(_tab?.DiagnosticId ?? 0);
        if (_tab != null)
        {
            _tab.PropertyChanged += OnTabPropertyChanged;
            _tab.FileList.PropertyChanged += OnFileListPropertyChanged;
            _tab.FileList.DiskManagementRefreshRequested += OnRefreshDisks;
            _tab.FileList.GitWorkspaceRefreshRequested += OnRefreshGitWorkspace;
            _normalPreviewWidth = _tab.InfoPanelWidth;
            _infoPanel?.RestorePreviewExpanded(_tab.IsPreviewExpanded);
        }

        RefreshState();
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
            or nameof(FileListViewModel.IsNetworkPage)
            or nameof(FileListViewModel.IsDiskManagementPage)
            or nameof(FileListViewModel.IsGitWorkspacePage)
            or nameof(FileListViewModel.AiViewMode))
        {
            UpdateContentVisibility();
            UpdateInfoPanelVisibility();
        }
        else if (e.PropertyName is nameof(FileListViewModel.IsPreviewPaneVisible)
                 or nameof(FileListViewModel.IsMetadataPanelVisible)
                 or nameof(FileListViewModel.IsInfoPanelVisible))
        {
            UpdateInfoPanelVisibility();
        }
        if (e.PropertyName is nameof(FileListViewModel.ViewMode) or nameof(FileListViewModel.ThumbnailZoomLevel))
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
        var showAiSearch = fileList?.IsAiView == true && fileList.AiViewMode == AiViewMode.TextSearch;
        FileListControl.IsVisible = fileList != null && !fileList.IsHomePage && !fileList.IsNetworkPage && !fileList.IsDiskManagementPage && !fileList.IsGitWorkspacePage && !showAiSearch;
        HomeViewHost.IsVisible = fileList?.IsHomePage == true;
        if (HomeViewHost.IsVisible) _ = HomeViewControl;
        if (HomeViewHost.Content is Control home) home.IsVisible = HomeViewHost.IsVisible;
        WorkspaceSurface.Classes.Set("home", fileList?.IsHomePage == true);
        AiViewHost.IsVisible = showAiSearch;
        if (AiViewHost.IsVisible) LoadPage<AiView>(AiViewHost, "AiViewControl");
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
        StatusBar.IsVisible = fileList != null && !fileList.IsHomePage && !fileList.IsNetworkPage && !fileList.IsDiskManagementPage && !fileList.IsGitWorkspacePage;
        ToolbarSurface.IsVisible = fileList != null && !fileList.IsHomePage && !fileList.IsNetworkPage && !fileList.IsDiskManagementPage && !fileList.IsGitWorkspacePage;
        SyncThumbnailZoomSlider();
        UpdatePageSearchPresentation();
    }

    private void SyncThumbnailZoomSlider()
    {
        ThumbnailZoomHost.IsVisible = FileListControl.IsVisible && _tab?.FileList.ViewMode == ViewMode.Grid;
        if (!ThumbnailZoomHost.IsVisible) ThumbnailZoomPopup.IsOpen = false;
        if (_zoomSliderPointer == null && _tab is { FileList: var fileList })
            ThumbnailZoomSlider.Value = fileList.ThumbnailZoomLevel;
    }

    private int NearestThumbnailZoomLevel => (int)Math.Round(ThumbnailZoomSlider.Value, MidpointRounding.AwayFromZero);

    private void OnThumbnailZoomValueChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (ThumbnailZoomPopup.IsOpen) UpdateThumbnailZoomSelection();
        if (_zoomSliderPointer == null)
            _tab?.FileList.SetThumbnailZoomLevel(NearestThumbnailZoomLevel);
    }

    private void UpdateThumbnailZoomSelection()
    {
        var selectedLevel = NearestThumbnailZoomLevel;
        for (var level = 0; level < ThumbnailZoomLabels.Children.Count; level++)
            ThumbnailZoomLabels.Children[level].Classes.Set("active", level == selectedLevel);
    }

    private void CompleteThumbnailZoomGesture()
    {
        if (_zoomSliderPointer == null) return;
        var level = NearestThumbnailZoomLevel;
        ThumbnailZoomSlider.Value = level;
        _zoomSliderPointer = null;
        _tab?.FileList.SetThumbnailZoomLevel(level);
    }

    private void ToggleThumbnailZoomPopup(object? sender, RoutedEventArgs e)
        => ThumbnailZoomPopup.IsOpen = !ThumbnailZoomPopup.IsOpen;

    private void OnThumbnailZoomPopupOpened(object? sender, EventArgs e)
    {
        FileListControl.KeepThumbnailZoomFocus = true;
        for (var level = 0; level < ThumbnailZoomLabels.Children.Count; level++)
        {
            ((TextBlock)ThumbnailZoomLabels.Children[level]).Text = level == FileThumbnailSizing.GalleryLevel
                ? Services.Impl.LocalizationText.Get("file_gallery.title")
                : Services.Impl.LocalizationText.Get("file_gallery.zoom_value", FileThumbnailSizing.GetGridSize(level));
        }
        UpdateThumbnailZoomSelection();
        ThumbnailZoomSlider.Focus();
    }

    private void OnThumbnailZoomPopupClosed(object? sender, EventArgs e)
    {
        FileListControl.KeepThumbnailZoomFocus = false;
        _zoomSliderPointer = null;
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
        var canShow = fileList != null && !fileList.IsHomePage && !fileList.IsAiView && !fileList.IsNetworkPage && !fileList.IsDiskManagementPage && !fileList.IsGitWorkspacePage;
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
        if (IsSidebarOverlayOpen && !IsInsideVisual(e.Source as Visual, SidebarPane))
        {
            SidebarSplitView.IsPaneOpen = false;
        }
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
        else
            BreadcrumbControl.FocusPathInput();
    }

    private bool IsSidebarOverlayOpen => SidebarSplitView.IsPaneOpen
        && SidebarSplitView.DisplayMode == SplitViewDisplayMode.CompactOverlay;

    public void ToggleSidebar()
    {
        var open = !SidebarSplitView.IsPaneOpen;
        if (ForceCompact && _tab != null)
            _tab.IsSplitSidebarOpen = open;
        SidebarSplitView.IsPaneOpen = open;
    }

    public void TogglePageSearch()
    {
        if (_tab?.FileList.IsHomePage == true)
        {
            HomeViewControl.FocusOmnibox();
            return;
        }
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
        var isHome = _tab?.FileList.IsHomePage == true;
        if (_tab?.FileList.IsNetworkPage == true || _tab?.FileList.IsDiskManagementPage == true || _tab?.FileList.IsGitWorkspacePage == true)
        {
            SearchToggleButton.IsVisible = SearchHost.IsVisible = false;
            BreadcrumbControl.IsVisible = true;
            return;
        }
        var expanded = !isHome && IsCompact && _isPageSearchExpanded;
        Grid.SetColumn(SearchControls, expanded ? 1 : 2);
        Grid.SetColumnSpan(SearchControls, expanded ? 2 : 1);
        SearchHost.Classes.Set("expanded", expanded);
        SearchToggleButton.IsVisible = !isHome && IsCompact && !_isPageSearchExpanded;
        SearchHost.IsVisible = !isHome && (!IsCompact || _isPageSearchExpanded);
        BreadcrumbControl.IsVisible = isHome || !IsCompact || !_isPageSearchExpanded;
    }

    public void ToggleToolbarMenu(ToolbarMenuKind kind) => ToolbarControl.ToggleMenu(kind);

    public void ToggleInfoPanel()
    {
        if (_tab?.FileList == null)
            return;
        _tab.FileList.IsInfoPanelVisible = !_tab.FileList.IsInfoPanelVisible;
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
        if (IsSidebarOverlayOpen)
            SidebarSplitView.IsPaneOpen = false;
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
        if (IsSidebarOverlayOpen)
        {
            SidebarSplitView.IsPaneOpen = false;
            SidebarControl.FocusSidebarToggle();
            return true;
        }
        if (IsCompact && InfoDrawer.IsPaneOpen && _tab?.FileList != null)
        {
            _tab.FileList.IsInfoPanelVisible = false;
            FileListControl.RequestFileListFocus();
            return true;
        }
        return false;
    }

    public bool TryHandleFileShortcut(KeyEventArgs e)
        => FileListControl.IsVisible && FileListControl.TryHandleFileShortcut(e);

    public void MarkDetaching()
    {
        IsDetaching = true;
        DeactivateTransientUi();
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
            InfoDrawer.OpenPaneLength = GetInfoPanelMaxWidth();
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
        var sidebarModeChanged = IsCompact != layout.IsCompact || ForceCompact != _appliedForceCompact;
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
            SidebarSplitView.IsPaneOpen = !IsCompact || (ForceCompact && _tab?.IsSplitSidebarOpen == true);
            _appliedForceCompact = ForceCompact;
        }
        SidebarSplitView.OpenPaneLength = layout.SidebarOpenPaneLength;
        SidebarSplitView.CompactPaneLength = layout.SidebarCompactPaneLength;
        InfoDrawer.DisplayMode = layout.InfoPanelDisplayMode;
        if (Bounds.Width > 0)
            InfoDrawer.OpenPaneLength = ClampInfoPanelWidth(
                _tab?.InfoPanelWidth ?? InfoDrawer.OpenPaneLength);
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
            _settings?.SetDeferred(SidebarWidthSetting, _sidebarWidth.ToString(CultureInfo.InvariantCulture));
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
                InfoDrawer.OpenPaneLength = _pendingPreviewWidth;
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
        InfoDrawer.OpenPaneLength = expanded
            ? GetInfoPanelMaxWidth()
            : ClampInfoPanelWidth(_normalPreviewWidth);
        if (!expanded)
            _tab.InfoPanelWidth = InfoDrawer.OpenPaneLength;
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

    private async void OnConnectNetworkServer(object? sender, RoutedEventArgs e)
    {
        ActivateWorkspace();
        await NetworkViewControl.ConnectServerAsync();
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

    private void OnGitActiveRepositoryChanged(string? repoName)
    {
        _tab?.FileList.UpdateGitWorkspaceBreadcrumb(repoName);
    }

    private async void OnGitPullAll(object? sender, RoutedEventArgs e) => await GitWorkspaceControl.PullAllAsync();
    private async void OnGitAddRepository(object? sender, RoutedEventArgs e) => await GitWorkspaceControl.ShowAddRepositoryAsync();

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
        var hasQuery = !string.IsNullOrWhiteSpace(SearchBox.Text);
        SearchClearButton.IsVisible = hasQuery;
        if (!hasQuery && _tab?.FileList.IsSearchMode == true)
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

    private static bool IsInsideVisual(Visual? visual, Visual? target)
    {
        if (target == null)
            return false;
        for (; visual != null; visual = visual.GetVisualParent())
            if (ReferenceEquals(visual, target))
                return true;
        return false;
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
        _diskManagement?.Dispose();
        if (_gitWorkspace != null)
        {
            _gitWorkspace.ViewModel.ActiveRepositoryNameChanged -= OnGitActiveRepositoryChanged;
            _gitWorkspace.Dispose();
        }
        SizeChanged -= OnWorkspaceSizeChanged;
        if (_infoPanel != null) _infoPanel.PreviewExpandedChanged -= OnPreviewExpandedChanged;
        if (_tab != null)
        {
            _tab.PropertyChanged -= OnTabPropertyChanged;
            _tab.FileList.PropertyChanged -= OnFileListPropertyChanged;
            _tab.FileList.DiskManagementRefreshRequested -= OnRefreshDisks;
            _tab.FileList.GitWorkspaceRefreshRequested -= OnRefreshGitWorkspace;
        }
        ToolbarControl.CloseDropdowns();
        BreadcrumbControl.CloseTransientUi();
        FileListControl.DismissContextMenu();
        _tab = null;
    }
}
