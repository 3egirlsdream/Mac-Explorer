using MacExplorer.Copilot;
using MacExplorer.Services.Subscriptions;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Converters;
using MacExplorer.Platforms.MacOS;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class MainWindow : AppWindow
{
    // The native visual effect is the continuous window-level material. Primary content
    // surfaces stay transparent; the window frame receives its own translucent tint below.
    private static readonly string[] VibrancyTransparentResourceKeys =
    [
        "WindowBackgroundBrush",
        "SurfaceBackgroundBrush",
        "TitleBarBackgroundBrush",
        "ColorBgPrimary",
        "ColorBgSidebar",
        "ColorBgToolbar",
        "ColorBgContent"
    ];

    // Only cards receive the themed translucent tint; the window frame remains clear
    // so the native material can show through.
    private static readonly (string SurfaceKey, string TintKey)[] VibrancyTintResourceKeys =
    [
        ("SurfaceBrush", "GlassSurfaceTint"),
        ("SurfaceElevatedBrush", "GlassElevatedTint")
    ];

    private DatabaseOptimizationDialog? _storageOptimizationDialog;
    private WindowNotificationManager? _notifications;
    private MainWindowViewModel? _vm;
    private FileListViewModel? _activeFileList;
    private readonly Dictionary<ExplorerTabViewModel, IServiceScope?> _tabScopes = [];
    private readonly List<ExplorerWorkspaceView> _paneSlots = [];
    private readonly Dictionary<ExplorerWorkspaceView, Task> _workspaceDetachTasks = [];
    internal WorkspaceDisposals DeferredDisposals { get; private set; } = new();
    private const int PaneShrinkPreviewTimeoutMs = 2000;
    private readonly TabHibernationCoordinator _hibernation = new();
    private readonly DispatcherTimer _hibernationTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly LivePreviewCoordinator _livePreviewCoordinator;
    private readonly IDragDropBridge _dragDropBridge;
    private readonly IBackgroundTaskManager _taskManager;
    private readonly ILocalizationService? _taskLocalization;
    private Services.Plugins.PluginManager? _pluginManager;
    private bool _deferredHooksStarted;
    private readonly IGlobalSearchScopeService _globalSearchScopeService;
    private bool _changingGlobalSearchScope;
    private bool _dialogSyncRunning;
    private readonly Queue<FileListViewModel> _pendingDialogSources = new();
    private long _fileListFocusRequest;
    private bool _restoreFileListOnActivation;
    private bool _initialized;
    private bool _singleSidebarOpen = true;
    private int _modalBlockDepth;
    private IServiceScope? _scope;

    // Global quick-search state. The backing providers query the app-wide file index
    // and never start a new recursive scan while the user is typing.
    private GlobalSearchOverlayView? _globalSearchView;
    private long _globalQueryVersion;
    private long _globalResultsVersion;
    private string _globalQueryText = "";
    private Task _globalQueryTask = Task.CompletedTask;
    private bool IsCurrentGlobalResult(OmniboxSuggestion suggestion)
        => IsGlobalSearchOpen && _globalQueryVersion == _globalResultsVersion
           && string.Equals(GlobalSearchBox.Text?.Trim() ?? "", _globalQueryText, StringComparison.Ordinal)
           && _globalSearchSuggestions.Any(item => ReferenceEquals(item, suggestion));

    private IReadOnlyList<OmniboxSuggestion> _globalSearchSuggestions = [];
    private CancellationTokenSource? _globalSearchCts;
    private CancellationTokenSource? _globalSearchPreviewCts;
    private string? _globalSearchPreviewPath;
    private bool _suppressGlobalSearchPreview;
    private SuperPreviewView? _globalSearchPreview;
    private IDisposable? _globalSearchDismissGhost;
    private IDisposable? _globalSearchMemoryLease;
    private Services.Search.MxiFileIndexStore? _observedMxiStore;

    // Task overlay panel opens only on an explicit user action.
    private TaskOverlayPanelView? _taskOverlayView;
    private bool _isTaskPanelAnimating;
    private TaskPanelMotion? _taskPanelMotion;
    private ExplorerWorkspaceView? _taskPanelAnchorWorkspace;
    private const double TaskPanelMaxWidth = 360;
    private static readonly TaskProgressSummary EmptyTaskSummary = TaskProgressSummary.FromTasks([]);

    private SuperPreviewView? _superPreviewControl;
    private bool _suppressSpaceKeyUp;
    private PaneLayoutPopupView? _paneLayoutPopupView;
    private Popup? _paneLayoutPopup => _paneLayoutPopupView?.PopupControl;

    internal AppButton? StatusTaskButton => ResolveTaskHostWorkspace()?.StatusTaskButton;
    internal AnimatedProgressBar? StatusTaskProgressBar => ResolveTaskHostWorkspace()?.StatusTaskProgressBar;

    private bool IsGlobalSearchOpen => _globalSearchView?.Overlay.IsVisible == true;
    private bool IsSuperPreviewOpen => _superPreviewControl?.IsVisible == true;
    private bool IsTaskOverlayOpen => _taskPanelMotion?.TargetOpen ?? (_taskOverlayView?.OverlayPanel.IsVisible == true);
    private bool IsPaneLayoutPopupOpen => _paneLayoutPopup?.IsOpen == true;
    internal bool IsInfoPanelPreviewOccluded =>
        IsModalInteractionBlocked || IsUpgradeOpen || IsSuperPreviewOpen || IsMarkdownEditorOpen || IsTaskOverlayOpen || IsGlobalSearchOpen || IsPaneLayoutPopupOpen || ActiveWorkspace?.HasOpenToolbarPopup == true || _windowOccluded;
    internal event Action? InfoPanelPreviewOcclusionChanged;
    internal void NotifyInfoPanelPreviewOcclusionChanged() => InfoPanelPreviewOcclusionChanged?.Invoke();

    internal SuperPreviewView EnsureSuperPreviewForTesting() => EnsureSuperPreview();
    internal TaskOverlayPanelView EnsureTaskOverlayForTesting() => EnsureTaskOverlayPanel();
    internal GlobalSearchOverlayView EnsureGlobalSearchOverlayForTesting() => EnsureGlobalSearchOverlay();
    internal Popup EnsurePaneLayoutPopupForTesting() => EnsurePaneLayoutPopup();

    private void RegisterHostNames(params (string Name, Control Control)[] entries)
    {
        foreach (var (name, control) in entries)
            MutableOverlayNameScope.Register(this, name, control);
    }

    private static void AttachLazyHost(ContentControl host, Control content)
    {
        host.Content = content;
        host.IsVisible = true;
        host.ApplyTemplate();
        host.UpdateLayout();
        content.ApplyTemplate();
    }

    private SuperPreviewView EnsureSuperPreview()
    {
        if (_superPreviewControl != null)
            return _superPreviewControl;

        var preview = new SuperPreviewView
        {
            Name = "SuperPreviewControl",
            IsVisible = false
        };
        preview.RequestClose += OnSuperPreviewClosed;
        preview.PropertyChanged += OnSuperPreviewPropertyChanged;
        _superPreviewControl = preview;
        AttachLazyHost(SuperPreviewHost, preview);
        RegisterHostNames(("SuperPreviewControl", preview));
        return preview;
    }

    private void OnSuperPreviewPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) NotifyInfoPanelPreviewOcclusionChanged();
    }

    private void ReleaseSuperPreviewControl()
    {
        var preview = _superPreviewControl;
        if (preview == null) return;
        _superPreviewControl = null;
        preview.RequestClose -= OnSuperPreviewClosed;
        preview.PropertyChanged -= OnSuperPreviewPropertyChanged;
        preview.PasswordPrompt = null;
        preview.ExtractToNamedFolder = null;
        preview.AttachFileListContext(null);
        preview.ReleaseDiagnosticLifetime();
        SuperPreviewHost.Content = null;
        SuperPreviewHost.IsVisible = false;
        MutableOverlayNameScope.Unregister(this, "SuperPreviewControl");
    }

    private Popup EnsurePaneLayoutPopup()
    {
        if (_paneLayoutPopupView != null)
            return _paneLayoutPopupView.PopupControl;

        var view = new PaneLayoutPopupView();
        view.LayoutChosen += ChoosePaneLayout;
        var popup = view.PopupControl;
        popup.PlacementTarget = _isVerticalTabsEnabled && _verticalTabBarControl != null
            ? _verticalTabBarControl.PaneLayoutButton
            : PaneLayoutButton;
        popup.Placement = _isVerticalTabsEnabled
            ? PlacementMode.RightEdgeAlignedBottom
            : GetHorizontalWindowActionPlacement(OperatingSystem.IsWindows());
        popup.Opened += (_, _) => NotifyInfoPanelPreviewOcclusionChanged();
        popup.Closed += (_, _) =>
        {
            _verticalTabBarControl?.CollapseHoverIfPointerOutside();
            NotifyInfoPanelPreviewOcclusionChanged();
        };

        _paneLayoutPopupView = view;
        AttachLazyHost(PaneLayoutPopupHost, view);
        RegisterHostNames(("PaneLayoutPopup", popup));
        return popup;
    }

    private void ClosePaneLayoutPopup()
    {
        if (_paneLayoutPopup != null)
            _paneLayoutPopup.IsOpen = false;
    }

    private TaskOverlayPanelView EnsureTaskOverlayPanel()
    {
        if (_taskOverlayView != null)
            return _taskOverlayView;

        var view = new TaskOverlayPanelView();
        view.ClearAllRequested += ClearAllPanelTasks;
        view.ClearCompletedRequested += ClearCompletedPanel;
        view.CloseRequested += CloseTaskPanel;
        _taskOverlayView = view;
        _taskPanelMotion = new TaskPanelMotion(view.OverlayPanel, view.MotionHost);
        AttachLazyHost(TaskOverlayHost, view);
        RegisterHostNames(
            ("TaskOverlayPanel", view.OverlayPanel),
            ("TaskPanelMotionHost", view.MotionHost),
            ("TaskPanelTitle", view.TitleBlock),
            ("TaskRunningCountText", view.RunningCountBlock),
            ("ClearCompletedButton", view.ClearCompletedBtn),
            ("ClosePanelButton", view.CloseBtn),
            ("TaskListScrollViewer", view.ListScrollViewer),
            ("TaskItemsPanel", view.ItemsStack));
        return view;
    }

    private GlobalSearchOverlayView EnsureGlobalSearchOverlay()
    {
        if (_globalSearchView != null)
            return _globalSearchView;

        var view = new GlobalSearchOverlayView();
        view.Results.ItemsSource = _globalSearchSuggestions;
        view.BackdropPointerPressed += CloseGlobalSearchFromBackdrop;
        view.ScopeSelectionChanged += OnGlobalSearchScopeChanged;
        view.AddFolderRequested += OnAddGlobalSearchFolder;
        view.SearchTextChanged += OnGlobalSearchTextChanged;
        view.SearchKeyDown += OnGlobalSearchKeyDown;
        view.ResultsSelectionChanged += OnGlobalSearchSelectionChanged;
        view.ResultDoubleTapped += OnGlobalSearchResultDoubleTapped;
        view.LocateResultRequested += OnLocateGlobalSearchResult;
        view.OpenFullPreviewRequested += OnOpenGlobalSearchFullPreview;
        view.BackendBadgeClicked += (_, _) =>
        {
            CloseGlobalSearch();
            _ = OpenSettingsPageAsync("search");
        };

        _globalSearchView = view;
        AttachLazyHost(GlobalSearchHost, view);
        RegisterHostNames(
            ("GlobalSearchOverlay", view.Overlay),
            ("GlobalSearchPanel", view.Panel),
            ("GlobalSearchScopeCombo", view.ScopeCombo),
            ("GlobalSearchAddFolderButton", view.AddFolderButton),
            ("GlobalSearchBox", view.SearchBox),
            ("GlobalSearchEmptyHint", view.EmptyHint),
            ("GlobalSearchResults", view.Results),
            ("GlobalSearchPreviewPanel", view.PreviewPanel),
            ("GlobalSearchPreviewHeader", view.PreviewHeader),
            ("GlobalSearchPreviewHost", view.PreviewHost),
            ("GlobalSearchResultCount", view.ResultCount));
        return view;
    }

    private Border GlobalSearchOverlay => EnsureGlobalSearchOverlay().Overlay;
    private Border GlobalSearchPanel => EnsureGlobalSearchOverlay().Panel;
    private AppComboBox GlobalSearchScopeCombo => EnsureGlobalSearchOverlay().ScopeCombo;
    private AppButton GlobalSearchAddFolderButton => EnsureGlobalSearchOverlay().AddFolderButton;
    private TextBox GlobalSearchBox => EnsureGlobalSearchOverlay().SearchBox;
    private TextBlock GlobalSearchEmptyHint => EnsureGlobalSearchOverlay().EmptyHint;
    private ListBox GlobalSearchResults => EnsureGlobalSearchOverlay().Results;
    private ContentControl GlobalSearchPreviewHost => EnsureGlobalSearchOverlay().PreviewHost;
    private TextBlock GlobalSearchResultCount => EnsureGlobalSearchOverlay().ResultCount;

    private Border TaskOverlayPanel => EnsureTaskOverlayPanel().OverlayPanel;
    private TextBlock TaskPanelTitle => EnsureTaskOverlayPanel().TitleBlock;
    private TextBlock TaskRunningCountText => EnsureTaskOverlayPanel().RunningCountBlock;
    private MenuItem CancelAllTasksMenuItem => EnsureTaskOverlayPanel().CancelAllMenuItem;
    private MenuItem ClearFinishedTasksMenuItem => EnsureTaskOverlayPanel().ClearFinishedMenuItem;
    private AppButton ClearCompletedButton => EnsureTaskOverlayPanel().ClearCompletedBtn;
    private StackPanel TaskItemsPanel => EnsureTaskOverlayPanel().ItemsStack;

    private static int s_occludedWindowCount;
    internal static bool HasOccludedWindows => Volatile.Read(ref s_occludedWindowCount) > 0;

    private long _paneLayoutGeneration;
    private bool _shutdownStarted;
    private bool _shutdownCompleted;
    private bool _windowOccluded;
    private bool _hidingForTray;
    private CancellationTokenSource? _trayResidentCleanupCts;
    private CancellationTokenSource? _occlusionReleaseCts;
    private Task? _trayWorkspaceResetTask;
    private IDisposable? _occlusionObserver;
    private readonly CancellationTokenSource _hibernationCts = new();
    private FeatureAccessService? _subscribedFeatureAccess;
    private Services.Impl.AppUpdateMonitor? _updateMonitor;
    private VersionInfo? _availableUpdateVersion;

    internal static TimeSpan TrayResidentResetDebounce { get; set; } = TimeSpan.FromSeconds(2);
    internal bool IsHiddenForTrayResident { get; private set; }
    internal bool IsSingleCleanHomeTab =>
        _vm is { Tabs.Count: 1, PaneLayout: PaneLayout.Single, Groups.Count: 0 }
        && _vm.SelectedTab?.FileList.IsHomePage == true;
    internal Task WaitForTrayResetAsync() => _trayWorkspaceResetTask ?? Task.CompletedTask;

    internal IReadOnlyList<ExplorerWorkspaceView> PaneSlots => _paneSlots;
    internal TabHibernationCoordinator Hibernation => _hibernation;
    internal int PaneLayoutRebuildCount { get; private set; }
    internal bool IsBusyForMemoryCompaction =>
        IsModalInteractionBlocked
        || IsSuperPreviewOpen
        || IsMarkdownEditorOpen
        || IsTaskOverlayOpen
        || IsGlobalSearchOpen
        || _closingTabs;

    internal bool IsWorkspaceContentVisible()
        => !_shutdownStarted
           && IsVisible
           && WindowState != WindowState.Minimized
           && !_windowOccluded;

    private void SyncAllWorkspaceVisibility()
    {
        var windowVisible = IsWorkspaceContentVisible();
        foreach (var workspace in _paneSlots)
            workspace.SetWindowVisible(windowVisible);
    }

    private void SetWindowOccluded(bool occluded)
    {
        if (_windowOccluded == occluded) return;
        _windowOccluded = occluded;
        if (occluded) Interlocked.Increment(ref s_occludedWindowCount);
        else Interlocked.Decrement(ref s_occludedWindowCount);
    }

    internal void RestoreVisibleGraphicsIfNeeded()
    {
        CancelOcclusionRelease();
        if (!_windowOccluded || _shutdownStarted || !IsVisible || WindowState == WindowState.Minimized)
            return;
        SetWindowOccluded(false);
        SyncAllWorkspaceVisibility();
        foreach (var workspace in _paneSlots)
            workspace.InvalidateBackdrop();
    }

    private void CancelOcclusionRelease()
    {
        var cts = Interlocked.Exchange(ref _occlusionReleaseCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private void ScheduleOccludedGraphicsRelease()
    {
        CancelOcclusionRelease();
        if (_shutdownStarted) return;
        var cts = new CancellationTokenSource();
        _occlusionReleaseCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _shutdownStarted || IsActive || !_windowOccluded)
                        return;
                    if (!Platforms.MacOS.MacWindowOcclusion.IsWindowOccluded(this))
                        return;
                    ReleaseHiddenGraphicsCaches();
                }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);

                if (token.IsCancellationRequested || _shutdownStarted) return;
                await MemoryCacheMaintenance.PurgeGpuCachesAsync(full: true).ConfigureAwait(false);
                if (token.IsCancellationRequested || _shutdownStarted) return;
                await MemoryPressureRelief.Current.TryIdleCompactionAsync().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (Interlocked.CompareExchange(ref _occlusionReleaseCts, null, cts) == cts)
                    cts.Dispose();
            }
        }, CancellationToken.None);
    }

    internal void ReleaseHiddenGraphicsCaches()
    {
        SetWindowOccluded(true);
        SyncAllWorkspaceVisibility();
        WindowBackgroundTheme.GetController(this)?.TrimMemory(DateTime.UtcNow.AddMinutes(1));
        foreach (var workspace in _paneSlots)
        {
            workspace.ReleaseBackdropBitmap(invalidate: false);
            workspace.ReleaseHiddenCachesIfLoaded();
        }
    }

    private ExplorerWorkspaceView? FindWorkspace(ExplorerTabViewModel? tab)
    {
        if (tab == null) return null;
        for (var i = 0; i < _paneSlots.Count; i++)
            if (ReferenceEquals(_paneSlots[i].Tab, tab)) return _paneSlots[i];
        return null;
    }

    private ExplorerWorkspaceView? ActiveWorkspace => FindWorkspace(_vm?.SelectedTab);

    public string? InitialNavigationPath { get; init; }
    public bool InitialRevealInParent { get; init; }
    internal bool RestoreFolderTabsOnOpen { get; init; }
    internal FolderTabSession? InitialFolderTabSession { get; init; }
    internal bool IsClosingForSession { get; private set; }

    internal TabGroupStripMotion TabGroupMotion => _tabInteraction.GroupMotion;

    public MainWindow()
    {
        InitializeComponent();
        MacExplorer.Services.Impl.StartupProfiler.Mark("mw_xaml_loaded", once: true);
        if (App.Services.GetService<Services.Impl.BackgroundThemeService>() is { } backgroundTheme)
            _ = new WindowBackgroundTheme(this, backgroundTheme);
        _singleSidebarOpen = WorkspaceSidebarPreferences.IsOpen(App.Services.GetService<ISettingsService>());
        WindowDecorationProperties.SetElementRole(TitleBarDragArea,
            OperatingSystem.IsMacOS() ? WindowDecorationsElementRole.User : WindowDecorationsElementRole.TitleBar);
        ApplyPlatformTitleBarLayout(OperatingSystem.IsWindows(), WindowLayoutActions, WindowLayoutDivider, GroupPresetsButton, PaneLayoutButton);
        TabSurface.TabStrip = TabList;
        _tabInteraction = new TabStripInteraction(TabList, TabStripAvailableArea, TabStripContent, NewTabButton, TabSurface,
            () => _vm != null && !IsModalInteractionBlocked && !_shutdownStarted && !IsGlobalSearchOpen,
            (item, anchor, after, ungroup) => _vm?.MoveStripItem(item, anchor, after, ungroup), ShowTabContextMenu,
            group => _vm?.ToggleGroup(group), ShowGroupContextMenu);
        InitializeVerticalTabBar();
        Deactivated += (_, _) =>
        {
            _tabInteraction.FinishGroupMotion();
            _tabInteraction.Cancel();
            _verticalTabInteraction?.Cancel();
            _verticalTabBarControl?.ForceCollapseHover();
        };
        Closed += (_, _) => { _tabContextMenu?.Close(); _tabInteraction.Dispose(); DisposeVerticalTabBar(); };
        _dragDropBridge = App.Services.GetRequiredService<IDragDropBridge>();
        _hibernationTimer.Tick += OnHibernationTimerTick;
        _taskManager = App.Services.GetRequiredService<IBackgroundTaskManager>();
        _globalSearchScopeService = App.Services.GetRequiredService<IGlobalSearchScopeService>();
        _livePreviewCoordinator = new LivePreviewCoordinator(workspace =>
            workspace is ExplorerWorkspaceView view
            && ReferenceEquals(view, ActiveWorkspace)
            && !IsMarkdownEditorOpen
            && view.Tab != null
            && _vm?.VisiblePanes.Contains(view.Tab) == true);
        DataContextChanged += OnDataContextChanged;
        Opened += OnOpened;
        Opened += (_, _) => AttachFeatureAccessChanged();
        Activated += (_, _) => OnFeatureAccessChanged();
        Closed += (_, _) => DetachFeatureAccessChanged();
        RootLayout.SizeChanged += (_, e) =>
        {
            UpdateCopilotPanelMaxSize(e.NewSize);
            UpdateTaskPanelWidth();
        };
        Activated += OnActivated;
        Closing += OnClosing;
        Closed += OnClosed;
        Application.Current?.ActualThemeVariantChanged += OnActualThemeVariantChanged;
        _taskManager.TasksChanged += OnTasksChanged;
        _taskLocalization = App.Services.GetService<ILocalizationService>();
        if (_taskLocalization != null)
        {
            _taskLocalization.LanguageChanged += OnTasksChanged;
            _taskLocalization.LanguageChanged += OnUpdateBadgeLanguageChanged;
        }
        UpdateTaskButton();
        App.Services.GetRequiredService<ISettingsService>().SettingChanged += OnCopilotSettingChanged;
        ApplyCopilotEnabled();
        ApplyAppearanceSettings();
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerWheelChangedEvent, OnWindowPointerWheelChanged, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyUpEvent, OnWindowKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);

        Activated += (_, _) =>
        {
            RestoreVisibleGraphicsIfNeeded();
            if (IsSuperPreviewOpen)
            {
                if (FocusManager?.GetFocusedElement() is not Control { IsEffectivelyVisible: true } previewFocus
                    || !IsInsideVisual(previewFocus, _superPreviewControl))
                    _superPreviewControl?.Focus();
                return;
            }
            if (_restoreFileListOnActivation || FocusManager?.GetFocusedElement() is not Control { IsEffectivelyVisible: true } focused
                || ReferenceEquals(focused, this))
                RequestFileListFocus();
        };
        PositionChanged += (_, _) => ActiveWorkspace?.CloseTransientUi(null);
        PointerEntered += (_, _) => RestoreVisibleGraphicsIfNeeded();
        Deactivated += (_, _) =>
        {
            ActiveWorkspace?.CloseTransientUi(null);
            ClosePaneLayoutPopup();
            if (Platforms.MacOS.MacWindowOcclusion.IsWindowOccluded(this))
            {
                SetWindowOccluded(true);
                SyncAllWorkspaceVisibility();
            }
        };
        MacExplorer.Services.Impl.StartupProfiler.Mark("mw_ctor_done", once: true);
    }

    private void StartDeferredWindowHooks()
    {
        if (_deferredHooksStarted || _shutdownStarted)
            return;
        _deferredHooksStarted = true;
        _hibernationTimer.Start();
        _updateMonitor = App.Services.GetService<Services.Impl.AppUpdateMonitor>();
        if (_updateMonitor != null)
        {
            _updateMonitor.AvailableUpdateChanged += OnAvailableUpdateChanged;
            ApplyAvailableUpdate(_updateMonitor.AvailableUpdate);
        }
        _pluginManager = App.Services.GetService<Services.Plugins.PluginManager>();
        if (_pluginManager != null)
            _pluginManager.Changed += OnPluginsChanged;
        _occlusionObserver = Platforms.MacOS.MacWindowOcclusion.Observe(this, occluded =>
        {
            if (!occluded)
            {
                RestoreVisibleGraphicsIfNeeded();
            }
            else if (!IsActive && !_shutdownStarted)
            {
                SetWindowOccluded(true);
                SyncAllWorkspaceVisibility();
                ScheduleOccludedGraphicsRelease();
            }
        });
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty || change.Property == IsVisibleProperty)
        {
            if (IsVisible && WindowState != WindowState.Minimized)
                SetWindowOccluded(false);
            SyncAllWorkspaceVisibility();
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        MemoryCacheMaintenance.AttachGpuPurgeHook(context);
    }

    private void OnWindowPointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        MemoryPressureRelief.Current.NotifyUserActivity();
        RestoreVisibleGraphicsIfNeeded();
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        MemoryPressureRelief.Current.NotifyUserActivity();
        RestoreVisibleGraphicsIfNeeded();
        if (IsUpgradeOpen) return;
        if (IsMarkdownEditorOpen && !IsModalInteractionBlocked)
            return;

        if (IsModalInteractionBlocked)
        {
            if (!IsInsideVisual(e.Source as Visual, DialogHost))
                e.Handled = true;
            return;
        }

        var properties = e.GetCurrentPoint(this).Properties;
        if (properties.PointerUpdateKind == PointerUpdateKind.XButton1Pressed
            || (properties.PointerUpdateKind == PointerUpdateKind.Other && properties.IsXButton1Pressed))
        {
            e.Handled = true;
            if (_vm?.FileList.CanGoBack == true)
                _ = _vm.FileList.NavigateBackAsync();
            return;
        }

        if (properties.PointerUpdateKind == PointerUpdateKind.XButton2Pressed
            || (properties.PointerUpdateKind == PointerUpdateKind.Other && properties.IsXButton2Pressed))
        {
            e.Handled = true;
            if (_vm?.FileList.CanGoForward == true)
                _ = _vm.FileList.NavigateForwardAsync();
            return;
        }

        ActiveWorkspace?.CloseTransientUi(e.Source);
        var sourceVisual = e.Source as Visual;
        if (_isVerticalTabsEnabled)
        {
            var popup = _paneLayoutPopup;
            if (popup is { IsOpen: true }
                && !IsInsideVisual(sourceVisual, popup.Child as Visual)
                && !IsInsideVisual(sourceVisual, _verticalTabBarControl?.PaneLayoutButton))
                popup.IsOpen = false;

            if (!_isVerticalTabsPinned && _verticalTabBarControl is { IsHoverExpanded: true } vBar
                && !IsInsideVisual(sourceVisual, vBar)
                && !IsInsideVisual(sourceVisual, popup?.Child as Visual))
                vBar.ForceCollapseHover();
        }
        else if (_paneLayoutPopup is { IsOpen: true } popup)
        {
            // Keep the layout picker open during native title-bar dragging. Popup light-dismiss
            // closes on window movement, so dismiss outside clicks in the window instead.
            var isTitleBarPress = e.GetPosition(this).Y < (RootLayout.TranslatePoint(default, this)?.Y ?? 0);
            if (IsInsideVisual(sourceVisual, TabScrollViewer)
                || (!isTitleBarPress && !IsInsideVisual(sourceVisual, popup.Child as Visual)))
                popup.IsOpen = false;
        }
        ClearTextInputFocusFromPointerSource(e.Source);
    }

    internal bool CanBeginBackgroundFileDragAt(Point windowPoint)
    {
        if (IsUpgradeOpen || IsModalInteractionBlocked || IsMarkdownEditorOpen)
            return false;

        if (this.InputHitTest(windowPoint) is not Control hit)
            return false;

        if (hit is not FastFileList && hit is not FastColumnList)
            return false;

        if (hit.FindAncestorOfType<FileListView>() is not { } fileListView)
            return false;

        return this.TranslatePoint(windowPoint, hit) is { } localPoint
            && fileListView.CanBeginBackgroundFileDragAt(hit, localPoint);
    }

    private void OnTitleBarBlankPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (!OperatingSystem.IsMacOS())
        {
            if (sender is VerticalTabBar)
            {
                e.Handled = true;
                if (e.ClickCount >= 2)
                    ToggleMaximize("titlebar-double-click");
                else
                    BeginMoveDrag(e);
            }
            return;
        }

        e.Handled = true;
        // Avalonia counts consecutive downs even after a drag; AppKit resets its click count.
        if (MacWindowChrome.IsCurrentMouseDoubleClick())
        {
            ToggleMaximize("titlebar-double-click");
        }
        else
        {
            BeginMoveDrag(e);
        }
    }

    private void ClearTextInputFocusFromPointerSource(object? source)
    {
        if (IsInsideTextInput(source as Visual))
            return;

        if (FocusManager?.GetFocusedElement() is TextBox textBox)
        {
            textBox.ClearSelection();
            RequestFileListFocus();
        }
    }

    private static bool IsInsideTextInput(Visual? visual)
    {
        for (; visual != null; visual = visual.GetVisualParent())
        {
            if (visual is TextBox or ComboBox or NumericUpDown)
                return true;
        }

        return false;
    }

    private static bool IsInsideVisual(Visual? visual, Visual? target)
    {
        if (target == null) return false;
        for (; visual != null; visual = visual.GetVisualParent())
            if (ReferenceEquals(visual, target))
                return true;
        return false;
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && _suppressSpaceKeyUp)
        {
            _suppressSpaceKeyUp = false;
            e.Handled = true;
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        MemoryPressureRelief.Current.NotifyUserActivity();
        RestoreVisibleGraphicsIfNeeded();
        if (IsUpgradeOpen) return;
        if (e.Key == Key.Escape && (_tabInteraction.IsPointerDown || _verticalTabInteraction?.IsPointerDown == true))
        {
            _tabInteraction.Cancel();
            _verticalTabInteraction?.Cancel();
            e.Handled = true;
            return;
        }

        if (e.Handled || Shortcuts.IsRecording) return;
        var textInputFocused = IsInsideTextInput(e.Source as Visual);
        var isBareTextKey = IsBareTextKey(e);
        var isGlobalSearchCloseShortcut = IsGlobalSearchOpen
            && !(textInputFocused && isBareTextKey)
            && Shortcuts.Matches(ShortcutIds.GlobalSearch, e);
        if (!isGlobalSearchCloseShortcut && textInputFocused
            && Services.Impl.ShortcutService.IsTextEditingGesture(e)) return;
        if (_homeFolderTransition != null)
        {
            if (e.Key == Key.Escape) { _homeFolderTransition.Close(); e.Handled = true; }
            return;
        }
        if (IsMarkdownEditorOpen && !IsModalInteractionBlocked)
        {
            _markdownEditor!.HandleWindowKeyDown(e);
            return;
        }

        if (IsModalInteractionBlocked)
        {
            if (!IsInsideVisual(e.Source as Visual, DialogHost))
                e.Handled = true;
            return;
        }

        if (IsCopilotOpen && IsInsideVisual(e.Source as Visual, _copilotPanelView!.Input))
        {
            CopilotInputKeyDown(sender, e);
            if (e.Handled) return;
        }

        if (e.Key == Key.Escape && IsPaneLayoutPopupOpen)
        {
            ClosePaneLayoutPopup();
            RequestFileListFocus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && IsSuperPreviewOpen)
        {
            e.Handled = true;
            if (!_superPreviewControl!.TryCloseMindMapSheetPicker())
                _superPreviewControl.Close();
            return;
        }

        if (IsGlobalSearchOpen)
        {
            if (isGlobalSearchCloseShortcut || e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseGlobalSearch();
            }
            else if (e.Key is Key.Down or Key.Up)
            {
                e.Handled = true;
                MoveGlobalSearchSelection(e.Key == Key.Down ? 1 : -1);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                _ = ExecuteGlobalSearchInputAsync();
            }
            return;
        }

        // Space strictly toggles the preview window when not editing text,
        // even if a toolbar button or child control currently holds focus.
        if (IsSuperPreviewOpen)
        {
            if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && !textInputFocused)
            {
                _suppressSpaceKeyUp = true;
                e.Handled = true;
                if (!_superPreviewControl!.TryCloseMindMapSheetPicker())
                    _superPreviewControl.Close();
            }
            return;
        }

        if (ActiveWorkspace?.HasOpenToolbarPopup == true)
            return;

        // A Markdown preview can also have focus inside the gallery.
        if (MarkdownPreviewView.OwnsCopyGesture(e))
            return;

        if (Shortcuts.Matches(ShortcutIds.Preview, e)
            && !textInputFocused
            && ActiveWorkspace?.IsFileListVisible == true
            && _vm?.FileList.SelectedEntries.Count == 1)
        {
            _suppressSpaceKeyUp = true;
            e.Handled = true;
            _ = OpenSuperPreviewAsync(_vm.FileList.SelectedEntries[0]);
            return;
        }

        var allowWindowShortcut = !(textInputFocused && isBareTextKey);

        if (allowWindowShortcut && Shortcuts.Matches(ShortcutIds.PageSearch, e))
        {
            e.Handled = true;
            ActiveWorkspace?.TogglePageSearch();
            return;
        }

        if (e.Key == Key.Escape && ActiveWorkspace?.TryHandleEscape() == true)
        {
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && IsTaskOverlayOpen)
        {
            e.Handled = true;
            _ = SlideTaskPanelAsync(show: false);
            return;
        }

        // Conventional shortcuts for global quick search.
        if (allowWindowShortcut && Shortcuts.Matches(ShortcutIds.GlobalSearch, e))
        {
            e.Handled = true;
            OpenGlobalSearch();
            return;
        }

        // Finder/browser tab shortcuts. Handle these before the file list so
        // ⌘W closes the current tab instead of the whole window when possible.
        if (allowWindowShortcut && Shortcuts.Matches(ShortcutIds.NewTab, e))
        {
            e.Handled = true;
            _ = AddTabAsync();
            return;
        }

        if (allowWindowShortcut && Shortcuts.Matches(ShortcutIds.CloseTab, e) && _vm?.SelectedTab != null)
        {
            e.Handled = true;
            if (_vm.Tabs.Count == 1)
                Close();
            else
                _ = CloseTabCoreAsync(_vm.SelectedTab);
            return;
        }

        if (allowWindowShortcut && _vm != null && (Shortcuts.Matches(ShortcutIds.NextTab, e) || Shortcuts.Matches(ShortcutIds.PreviousTab, e)))
        {
            e.Handled = true;
            _vm.SelectRelativeTab(Shortcuts.Matches(ShortcutIds.PreviousTab, e) ? -1 : 1);
            return;
        }

        // ⌘Z: undo last file operation
        if (!textInputFocused && Shortcuts.Matches(ShortcutIds.Undo, e))
        {
            e.Handled = true;
            _ = UndoLastOperationAsync();
            return;
        }

        if (allowWindowShortcut && Shortcuts.Matches(ShortcutIds.PathInput, e))
        {
            e.Handled = true;
            ActiveWorkspace?.FocusPathInput();
            return;
        }

        if (allowWindowShortcut && Shortcuts.Matches(ShortcutIds.GitWorkspace, e))
        {
            e.Handled = true;
            _ = ActiveWorkspace?.OpenGitWorkspaceAsync();
            return;
        }

        ActiveWorkspace?.TryHandleFileShortcut(e);
    }

    private static bool IsBareTextKey(KeyEventArgs e)
        => (e.KeyModifiers & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt)) == 0
           && e.Key is not (>= Key.F1 and <= Key.F12 or Key.Tab or Key.Escape or Key.Up or Key.Down
               or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown);

    public IDisposable BlockModalParentInteraction()
    {
        _modalBlockDepth++;
        UpdateModalInteractionBlock();
        return new ModalInteractionScope(this);
    }

    private void ReleaseModalParentInteraction()
    {
        if (_modalBlockDepth > 0)
            _modalBlockDepth--;
        UpdateModalInteractionBlock();
        if (_modalBlockDepth == 0) RequestFileListFocus();
    }

    internal void RequestFileListFocus(FileListView? source = null)
    {
        if (_shutdownStarted || source != null && !ReferenceEquals(source, ActiveWorkspace?.IsFileListLoaded == true ? ActiveWorkspace.FileListView : null))
            return;
        var request = ++_fileListFocusRequest;
        var previousFocus = FocusManager?.GetFocusedElement();
        Dispatcher.UIThread.Post(() =>
        {
            if (request != _fileListFocusRequest || _shutdownStarted)
                return;
            if (IsModalInteractionBlocked || IsUpgradeOpen || IsMarkdownEditorOpen || IsSuperPreviewOpen
                || IsGlobalSearchOpen || IsPaneLayoutPopupOpen || _homeFolderTransition != null)
                return;
            if (ActiveWorkspace is not { IsFileListLoaded: true } activeWorkspace)
                return;
            var list = activeWorkspace.FileListView;
            if (list == null || source != null && !ReferenceEquals(list, source))
                return;
            if (!IsActive)
            {
                _restoreFileListOnActivation = true;
                return;
            }
            _restoreFileListOnActivation = false;
            if (FocusManager?.GetFocusedElement() is Control { IsEffectivelyVisible: true } focused
                && !ReferenceEquals(focused, previousFocus) && IsInsideTextInput(focused))
                return;
            list.TryFocusFileItems();
        }, DispatcherPriority.Input);
    }

    private void UpdateModalInteractionBlock()
    {
        var blocked = _modalBlockDepth > 0;
        IsModalInteractionBlocked = blocked;
        ModalInteractionOverlay.IsVisible = blocked;
        ModalInteractionOverlay.IsHitTestVisible = blocked;

        if (blocked)
        {
            ActiveWorkspace?.CloseTransientUi(null);
            ClosePaneLayoutPopup();
            _verticalTabBarControl?.ForceCollapseHover();
        }
    }

    private sealed class ModalInteractionScope : IDisposable
    {
        private MainWindow? _window;

        public ModalInteractionScope(MainWindow window)
        {
            _window = window;
        }

        public void Dispose()
        {
            var window = _window;
            if (window == null) return;

            _window = null;
            window.ReleaseModalParentInteraction();
        }
    }

    public void AttachScope(IServiceScope scope)
    {
        _scope = scope;
        if (_vm?.SelectedTab != null)
            _tabScopes.TryAdd(_vm.SelectedTab, null);
    }

    public async Task NavigateToPathAsync(string path)
    {
        if (_vm?.FileList == null) return;
        if (Directory.Exists(path))
            await _vm.FileList.NavigateToAsync(path);
        else if (File.Exists(path))
            await RevealPathAsync(path);
    }

    public async Task RevealPathAsync(string path)
    {
        if (_vm?.FileList == null || string.IsNullOrWhiteSpace(path)) return;
        var fullPath = Path.GetFullPath(path);
        var isDir = Directory.Exists(fullPath);
        if (!isDir && !File.Exists(fullPath)) return;

        // If the current tab is Settings or another non-file virtual page, switch or open a regular tab first.
        if (_vm.FileList.IsSettingsPage)
        {
            var parentDir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(parentDir) && Directory.Exists(parentDir))
                await OpenNewTabAsync(parentDir);
        }

        await _vm.FileList.RevealEntryInParentAsync(new FileSystemEntry
        {
            FullPath = fullPath,
            Name = Path.GetFileName(fullPath),
            IsDirectory = isDir
        });
    }

    public void ApplyAppearanceSettings()
    {
        var settings = App.Services.GetRequiredService<ISettingsService>();
        var enabled = settings.Get("vibrancy_enabled", false);
        var opacity = Math.Clamp(settings.Get("vibrancy_alpha", 0.30), 0, 1);

        ApplyVibrancySurfaceResources(enabled);
        WindowBackgroundTheme.GetController(this)?.RestoreAppearanceResources();
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        TransparencyBackgroundFallback = Brushes.Transparent;
        Background = Brushes.Transparent;
        MacWindowChrome.SetVibrancy(this, enabled, opacity);
    }

    private void ApplyVibrancySurfaceResources(bool enabled)
    {
        foreach (var resourceKey in VibrancyTransparentResourceKeys)
        {
            if (!enabled)
            {
                Resources.Remove(resourceKey);
                continue;
            }

            Resources[resourceKey] = Brushes.Transparent;
        }

        foreach (var (surfaceKey, tintKey) in VibrancyTintResourceKeys)
        {
            if (!enabled)
            {
                Resources.Remove(surfaceKey);
                continue;
            }

            Resources[surfaceKey] = GetThemeBrush(tintKey);
        }
    }

    private static SolidColorBrush GetThemeBrush(string resourceKey)
    {
        var application = Application.Current
            ?? throw new InvalidOperationException("Application resources are unavailable while applying vibrancy.");
        var theme = application.ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Dark : ThemeVariant.Light;

        if (application.TryGetResource(resourceKey, theme, out var value) && value is ISolidColorBrush brush)
            return new SolidColorBrush(brush.Color);

        throw new InvalidOperationException($"Missing vibrancy tint resource '{resourceKey}'.");
    }

    public MainWindow(MainWindowViewModel viewModel) : this()
    {
        DataContext = viewModel;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null)
        {
            _vm.PropertyChanged -= OnMainWindowViewModelPropertyChanged;
            _vm.VisiblePanes.CollectionChanged -= OnVisiblePanesChanged;
            _vm.PaneLayoutUpdateCompleted -= SchedulePaneLayoutRebuild;
            DeactivateFileList();
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _vm = vm;
            vm.PropertyChanged += OnMainWindowViewModelPropertyChanged;
            vm.VisiblePanes.CollectionChanged += OnVisiblePanesChanged;
            vm.PaneLayoutUpdateCompleted += SchedulePaneLayoutRebuild;
            ActivateFileList(vm.FileList);
            SchedulePaneLayoutRebuild();
        }
        else
        {
            _vm = null;
        }
    }

    private void OnMainWindowViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_vm == null)
            return;

        if (e.PropertyName == nameof(MainWindowViewModel.FileList))
            ActivateFileList(_vm.FileList);
        else if (e.PropertyName == nameof(MainWindowViewModel.PaneLayout))
            SchedulePaneLayoutRebuild();
        else if (e.PropertyName is nameof(MainWindowViewModel.SelectedTab)
                 or nameof(MainWindowViewModel.ActivePaneSlotIndex))
        {
            if (e.PropertyName == nameof(MainWindowViewModel.SelectedTab))
            {
                if (_vm.SelectedTab != null)
                    _vm.SelectedTab.LastActiveUtc = DateTime.UtcNow;
                MemoryDiagnostics.Operation(DiagnosticAction.TabSelected, DiagnosticId, _vm.SelectedTab?.DiagnosticId ?? 0);
                var focused = FocusManager?.GetFocusedElement() as Visual;
                var targetWorkspace = FindWorkspace(_vm.SelectedTab);
                if (!IsInsideTextInput(focused)
                    || (IsInsideVisual(focused, PaneLayoutRoot) && (targetWorkspace == null || !IsInsideVisual(focused, targetWorkspace))))
                    RequestFileListFocus();
            }
            CloseHomeFolderImmediately();
            _ = ActivateSelectedWorkspaceAsync();
        }
    }

    private void OnVisiblePanesChanged(object? sender, NotifyCollectionChangedEventArgs e)
        => SchedulePaneLayoutRebuild();

    private void ActivateFileList(FileListViewModel fileList)
    {
        if (ReferenceEquals(_activeFileList, fileList))
            return;

        DeactivateFileList();
        _activeFileList = fileList;
        fileList.PropertyChanged += OnFileListPropertyChanged;
        RegisterViewModel(fileList);
        UpdateTaskButton();
        WireCommandPaletteEvents(fileList);
        _dragDropBridge.SetActive(fileList);
        QueuePendingDialogs(fileList);
#if WINDOWS
        App.NotifyWindowsShellWindowNavigated(this, fileList.CurrentPath);
#endif
    }

    private void DeactivateFileList()
    {
        if (_activeFileList == null)
            return;

        _activeFileList.PropertyChanged -= OnFileListPropertyChanged;
        UnregisterViewModel(_activeFileList);
        _activeFileList = null;
    }

    private void OnFileListPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is FileListViewModel vm)
        {
            if (e.PropertyName is nameof(FileListViewModel.IsDeleteConfirmDialogVisible)
                or nameof(FileListViewModel.IsTagDeleteConfirmDialogVisible)
                or nameof(FileListViewModel.IsCompressDialogVisible))
            {
                Dispatcher.UIThread.Post(() => QueuePendingDialogs(vm));
            }
#if WINDOWS
            else if (e.PropertyName == nameof(FileListViewModel.CurrentPath))
            {
                App.NotifyWindowsShellWindowNavigated(this, vm.CurrentPath);
            }
#endif
        }
    }

    private void RegisterViewModel(FileListViewModel vm)
    {
        vm.SetOwnerWindow(this);
        _dragDropBridge.Register(vm);
    }

    private void UnregisterViewModel(FileListViewModel vm)
    {
        vm.SetOwnerWindow(null);
        _dragDropBridge.Unregister(vm);
        vm.RequestBatchRename -= OnRequestBatchRename;
        vm.RequestRemoteConnection -= OnRequestRemoteConnection;
        vm.RequestShowTaskPanel -= OnRequestShowTaskPanel;
    }

    private void WireCommandPaletteEvents(FileListViewModel vm)
    {
        vm.RequestBatchRename += OnRequestBatchRename;
        vm.RequestRemoteConnection += OnRequestRemoteConnection;
        vm.RequestShowTaskPanel += OnRequestShowTaskPanel;
    }

    private void OnRequestBatchRename()
    {
        _ = OpenBatchRenameDialogAsync();
    }

    private void OnRequestRemoteConnection()
    {
        _ = OpenRemoteConnectionDialogAsync();
    }

    private void OnRequestShowTaskPanel()
    {
        if (!IsTaskOverlayOpen)
            ToggleTaskPanel();
    }

    private async Task OpenBatchRenameDialogAsync()
    {
        if (_vm?.FileList == null) return;
        var dialog = new Views.Dialogs.BatchRenameDialog();
        using var modalBlock = BlockModalParentInteraction();
        await dialog.ShowDialogAsync(this, _vm.FileList, _vm.FileList.TakeBatchRenameRequest());
    }

    private async Task OpenRemoteConnectionDialogAsync()
    {
        if (_vm?.FileList == null) return;

        var dialog = new RemoteConnectionDialog();
        using var modalBlock = BlockModalParentInteraction();
        var result = await dialog.ShowDialog<RemoteServerInfo?>(this);
        if (result != null && dialog.Connected)
            if (dialog.NavigationPath != null) await _vm.FileList.NavigateToAsync(dialog.NavigationPath);
            else await _vm.FileList.ConnectToServerAsync(result);
    }

    private async Task UndoLastOperationAsync()
    {
        var historyService = App.Services.GetService<IFileOperationHistoryService>();
        if (historyService == null) return;
        var undone = await historyService.UndoLastAsync();
        if (undone && _vm?.FileList != null)
        {
            _vm.FileList.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("已撤销");
            await _vm.FileList.RefreshAsync();
        }
        else if (!undone && _vm?.FileList != null)
        {
            _vm.FileList.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("没有可撤销的操作");
        }
    }

    private async void OnOpened(object? sender, EventArgs e)
    {
        MacExplorer.Services.Impl.StartupProfiler.Mark("window_opened", once: true);
        _ = WaitForInitialFrameAsync();
        Dispatcher.UIThread.Post(StartDeferredWindowHooks, DispatcherPriority.Background);
        StartBenchIpcIfEnabled();
        EnsureTaskHistorySubscribed();
        ApplyAppearanceSettings();
        if (_initialized || _vm == null) return;
        _initialized = true;

        if (_preparedFolderTabs is { } folderTabs)
        {
            var windows = _initialFolderWindows;
            _preparedFolderTabs = null;
            _initialFolderWindows = null;
            var restore = LoadRestoredFolderTabsAsync(folderTabs);
            if (windows != null) App.ShowRestoredFolderWindows(windows);
            await restore;
            return;
        }

        if (_prefetchedInitialLoad is { } prefetched)
        {
            _prefetchedInitialLoad = null;
            SchedulePaneLayoutRebuild();
            await prefetched;
            SchedulePaneLayoutRebuild();
            _ = TryShowSidebarOnboardingAsync();
            return;
        }

        var restoreEnabled = App.Services?.GetService<ISettingsService>()?.Get(FolderTabSession.EnabledKey, false) == true;
        var path = string.IsNullOrEmpty(InitialNavigationPath)
            ? (restoreEnabled ? _vm.FileList.GetRestorableDirectoryPath() : null)
            : InitialNavigationPath;
        if (VirtualPath.IsHomePath(path))
        {
            // A fresh Quick Access window must not clear the saved directory used by ordinary windows.
            SchedulePaneLayoutRebuild();
            ActiveWorkspace?.FocusPathInput();
            return;
        }
        if (!string.IsNullOrEmpty(path))
        {
            SchedulePaneLayoutRebuild();
            if (InitialRevealInParent || File.Exists(path))
                await RevealPathAsync(path);
            else
            {
#if WINDOWS
                if (Directory.Exists(path))
                    App.NotifyWindowsShellWindowNavigated(this, path);
#endif
                await _vm.FileList.NavigateToAsync(path);
                MacExplorer.Services.Impl.StartupProfiler.Mark("initial_dir_loaded", once: true);
            }
        }
        SchedulePaneLayoutRebuild();
        _ = TryShowSidebarOnboardingAsync();
    }

    private async Task TryShowSidebarOnboardingAsync()
    {
        try
        {
            if (_shutdownStarted || _vm == null || App.Services == null) return;
            var settings = App.Services.GetService<ISettingsService>();
            if (settings == null) return;
            var dbState = App.Services.GetService<MacExplorer.Services.Impl.StartupDatabaseState>();
            var dbExisted = dbState?.ExistedBeforeStartup ?? true;
            var count = settings is MacExplorer.Services.Impl.SettingsService concrete ? concrete.InitialKeyCount : 0;
            if (!MacExplorer.Services.Impl.SidebarOnboardingService.ShouldShowOnStartup(dbExisted, count, settings))
                return;

            await WaitForInitialFrameAsync();
            if (_shutdownStarted || !IsVisible) return;
            var dialog = new MacExplorer.Views.Dialogs.SidebarOnboardingDialog(settings, _vm.FileList);
            using var modalBlock = BlockModalParentInteraction();
            var openSidebarSettings = await dialog.ShowDialog<bool>(this);
            if (openSidebarSettings && !_shutdownStarted)
                await OpenSettingsPageAsync("sidebar");
        }
        catch { }
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        MemoryDiagnostics.SetPlatformLowPriority(false);
        SetWindowOccluded(false);
        SyncAllWorkspaceVisibility();
        if (_vm == null) return;
        App.RecordActiveMainWindow(this);
        _dragDropBridge.SetActive(_vm.FileList);
        _ = ActivateSelectedWorkspaceAsync();
    }

    private void OnWakingFromTrayResident()
    {
        if (!IsHiddenForTrayResident && _trayResidentCleanupCts == null)
            return;
        CancelTrayResidentCleanup();
        IsHiddenForTrayResident = false;
        MemoryDiagnostics.SetPlatformLowPriority(false);
    }

    private void CancelTrayResidentCleanup()
    {
        var cts = _trayResidentCleanupCts;
        _trayResidentCleanupCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    private async Task HideForTrayResidentAsync()
    {
        if (_hidingForTray || _shutdownStarted)
            return;
        _hidingForTray = true;
        try
        {
            if (!await CloseMarkdownEditorForShutdownAsync())
                return;
            if (_shutdownStarted || !App.ShouldHideInsteadOfClose(this))
                return;

            App.SaveLastWindowFolderTabs(this);
            CloseHomeFolderImmediately();
            ActiveWorkspace?.CloseTransientUi(null);
            ClosePaneLayoutPopup();
            CloseGlobalSearch(animate: false);
            _superPreviewControl?.Close();
            if (_storageOptimizationDialog?.IsVisible == true)
            {
                try { _storageOptimizationDialog.Close(); } catch { }
            }

            IsHiddenForTrayResident = true;
            SetWindowOccluded(true);
            SyncAllWorkspaceVisibility();
            Hide();

            ScheduleTrayResidentCleanup();
        }
        finally
        {
            _hidingForTray = false;
        }
    }

    private void ScheduleTrayResidentCleanup()
    {
        CancelTrayResidentCleanup();
        var cts = new CancellationTokenSource();
        _trayResidentCleanupCts = cts;
        _ = RunTrayResidentCleanupAsync(cts);
    }

    private async Task RunTrayResidentCleanupAsync(CancellationTokenSource cts)
    {
        var token = cts.Token;
        try
        {
            var delay = TrayResidentResetDebounce;
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, token);

            if (token.IsCancellationRequested || _shutdownStarted || !IsHiddenForTrayResident || IsVisible)
                return;

            var resetTask = ResetWorkspaceToCleanHomeAsync();
            _trayWorkspaceResetTask = resetTask;
            try
            {
                await resetTask;
            }
            finally
            {
                if (ReferenceEquals(_trayWorkspaceResetTask, resetTask))
                    _trayWorkspaceResetTask = null;
            }

            if (token.IsCancellationRequested || _shutdownStarted || !IsHiddenForTrayResident || IsVisible)
                return;

            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (token.IsCancellationRequested || _shutdownStarted || !IsHiddenForTrayResident || IsVisible)
                return;

            await MemoryPressureRelief.Current.NotifyEnteredTrayResidentAsync(token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Debug.WriteLine($"Tray resident cleanup failed: {ex}");
        }
        finally
        {
            if (ReferenceEquals(_trayResidentCleanupCts, cts))
            {
                _trayResidentCleanupCts = null;
                cts.Dispose();
            }
        }
    }

    internal async Task ResetWorkspaceToCleanHomeAsync()
    {
        if (_shutdownStarted)
            return;

        StopRestoringFolderTabs();
        _preparedFolderTabs = null;
        _initialFolderWindows = null;
        _prefetchedInitialLoad = null;
        _pendingDialogSources.Clear();
        _restoreFileListOnActivation = false;
        _hibernationTimer.Stop();
        _hibernation.ClearAll();

        _tabContextMenu?.Close();
        _tabContextMenu = null;
        _tabInteraction.Cancel();
        _verticalTabInteraction?.Cancel();
        _verticalTabBarControl?.ForceCollapseHover();
        CloseHomeFolderImmediately();

        var resetCleanup = Task.WhenAll(
            ResetCopilotForTrayAsync(),
            TearDownWorkspaceSlotsAndTabsAsync("tray-resident-reset", disposeCoordinator: false));
        await AwaitCloseCleanupAsync(resetCleanup, TimeSpan.FromSeconds(3));

        ReleaseTransientOverlaysForReset();
        PaneLayoutRoot.Reset();
        PaneLayoutHost.Classes.Set("split", false);
        _initialFrameCommit = null;

        if (_shutdownStarted)
            return;

        _singleSidebarOpen = WorkspaceSidebarPreferences.IsOpen(App.Services?.GetService<ISettingsService>());
        var newScope = App.Services?.CreateScope();
        var newVm = newScope?.ServiceProvider.GetService<MainWindowViewModel>();
        if (newScope != null && newVm != null)
        {
            DataContext = newVm;
            AttachScope(newScope);
            SyncAllWorkspaceVisibility();
        }
        else
        {
            newScope?.Dispose();
            DataContext = null;
        }

        if (_deferredHooksStarted && !_shutdownStarted)
            _hibernationTimer.Start();
    }

    private void ReleaseTransientOverlaysForReset()
    {
        _taskRefreshTimer?.Dispose();
        _taskRefreshTimer = null;
        Interlocked.Exchange(ref _taskRefreshPending, 0);
        _taskPanelMotion?.Dispose();
        _taskPanelMotion = null;
        _isTaskPanelAnimating = false;
        _taskPanelAnchorWorkspace = null;
        _fileTaskPresenter = null;
        if (_taskOverlayView != null)
        {
            TaskOverlayHost.Content = null;
            TaskOverlayHost.IsVisible = false;
            _taskOverlayView = null;
            MutableOverlayNameScope.Unregister(this,
                "TaskOverlayPanel",
                "TaskPanelMotionHost",
                "TaskPanelTitle",
                "TaskRunningCountText",
                "ClearCompletedButton",
                "ClosePanelButton",
                "TaskListScrollViewer",
                "TaskItemsPanel");
        }

        _globalQueryVersion++;
        _globalQueryText = "";
        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        _globalSearchCts = null;
        _globalSearchDismissGhost?.Dispose();
        _globalSearchDismissGhost = null;
        _globalSearchMemoryLease?.Dispose();
        _globalSearchMemoryLease = null;
        DetachGlobalSearchProgress();
        CloseGlobalSearchPreview();
        _globalSearchPreview?.ReleaseDiagnosticLifetime();
        _globalSearchPreview = null;
        _globalSearchSuggestions = [];
        if (_globalSearchView != null)
        {
            _globalSearchView.PreviewHost.Content = null;
            GlobalSearchHost.Content = null;
            GlobalSearchHost.IsVisible = false;
            _globalSearchView = null;
            MutableOverlayNameScope.Unregister(this,
                "GlobalSearchOverlay",
                "GlobalSearchPanel",
                "GlobalSearchScopeCombo",
                "GlobalSearchAddFolderButton",
                "GlobalSearchBox",
                "GlobalSearchEmptyHint",
                "GlobalSearchResults",
                "GlobalSearchPreviewPanel",
                "GlobalSearchPreviewHeader",
                "GlobalSearchPreviewHost",
                "GlobalSearchResultCount");
        }

        if (_paneLayoutPopupView != null)
        {
            _paneLayoutPopupView.PopupControl.IsOpen = false;
            PaneLayoutPopupHost.Content = null;
            PaneLayoutPopupHost.IsVisible = false;
            _paneLayoutPopupView = null;
            MutableOverlayNameScope.Unregister(this, "PaneLayoutPopup");
        }

        DisposeMarkdownEditor();
        if (_superPreviewControl != null)
        {
            _superPreviewControl.Close();
            ReleaseSuperPreviewControl();
        }
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownCompleted)
            return;

        if (!_shutdownStarted
            && e.CloseReason == WindowCloseReason.WindowClosing
            && App.ShouldHideInsteadOfClose(this))
        {
            e.Cancel = true;
            await HideForTrayResidentAsync();
            return;
        }

        e.Cancel = true;
        if (_shutdownStarted)
            return;
        _shutdownStarted = true;
        CancelTrayResidentCleanup();
        _globalSearchMemoryLease?.Dispose();
        _globalSearchMemoryLease = null;
        DetachGlobalSearchProgress();
        // Ask before entering the existing shutdown finally block, which always closes the window.
        if (!await CloseMarkdownEditorForShutdownAsync())
        {
            _shutdownStarted = false;
            return;
        }
        try
        {
            IsClosingForSession = true;
            if (!IsHiddenForTrayResident)
                App.SaveLastWindowFolderTabs(this);
            StopRestoringFolderTabs();
            if (_trayWorkspaceResetTask is { IsCompleted: false } pendingReset)
                await AwaitCloseCleanupAsync(pendingReset, TimeSpan.FromSeconds(3));
            var closeCleanup = Task.WhenAll(CloseCopilotAsync(), ShutdownWorkspaceStateAsync());
            await AwaitCloseCleanupAsync(closeCleanup, TimeSpan.FromSeconds(3));
            if (OperatingSystem.IsMacOS()
                && !App.IsShuttingDown
                && !IsHiddenForTrayResident
                && !App.HasOtherMainWindows(this))
            {
                await AwaitCloseCleanupAsync(
                    MemoryCacheMaintenance.PurgeGpuCachesAsync(full: true),
                    TimeSpan.FromMilliseconds(500));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed while shutting down workspace state: {ex}");
        }
        finally
        {
            _shutdownCompleted = true;
            Close();
        }
    }

    internal static async Task AwaitCloseCleanupAsync(
        Task cleanup,
        TimeSpan timeout,
        Action<Exception>? observeLateFailure = null)
    {
        using var delayCancellation = new CancellationTokenSource();
        var delay = Task.Delay(timeout, delayCancellation.Token);
        var completed = await Task.WhenAny(cleanup, delay).ConfigureAwait(false);
        if (ReferenceEquals(completed, cleanup))
        {
            delayCancellation.Cancel();
            await cleanup.ConfigureAwait(false);
            return;
        }

        _ = cleanup.ContinueWith(
            t =>
            {
                var error = t.Exception?.GetBaseException()
                    ?? new InvalidOperationException("Workspace cleanup failed.");
                if (observeLateFailure != null)
                    observeLateFailure(error);
                else
                    Debug.WriteLine($"Late workspace shutdown error: {error.Message}");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private Task ShutdownWorkspaceStateAsync()
    {
        _hibernationTimer.Stop();
        _hibernationTimer.Tick -= OnHibernationTimerTick;
        try { _hibernationCts.Cancel(); } catch { }
        _hibernation.Dispose();
        return TearDownWorkspaceSlotsAndTabsAsync("window-closing", disposeCoordinator: true);
    }

    private async Task TearDownWorkspaceSlotsAndTabsAsync(string reason, bool disposeCoordinator)
    {
        var vm = _vm;
        if (vm != null)
        {
            vm.PropertyChanged -= OnMainWindowViewModelPropertyChanged;
            vm.VisiblePanes.CollectionChanged -= OnVisiblePanesChanged;
            vm.PaneLayoutUpdateCompleted -= SchedulePaneLayoutRebuild;
        }

        // A tray reset can time out and attach a new VM while preview release is
        // still pending. Detach all old slots and take ownership before yielding.
        DeactivateFileList();
        var oldScope = _scope;
        _scope = null;
        var oldTabScopes = _tabScopes.Values.ToArray();
        _tabScopes.Clear();
        var oldTabs = vm?.Tabs.ToArray() ?? [];
        try
        {
            var pending = new List<Task>(_workspaceDetachTasks.Values);
            foreach (var workspace in _paneSlots.ToArray())
            {
                try { pending.Add(DetachWorkspaceSlotAsync(workspace, reason)); }
                catch (Exception ex) { Debug.WriteLine($"Failed to detach workspace during {reason}: {ex}"); }
            }
            // An in-flight pane shrink can still register a deferred release. Its
            // callback belongs to this group even if the next home is already open.
            var oldDisposals = DeferredDisposals;
            DeferredDisposals = new();
            try { await Task.WhenAll(pending); }
            catch (Exception ex) { Debug.WriteLine($"Failed to release workspace during {reason}: {ex}"); }
            await oldDisposals.WaitAsync();

            if (disposeCoordinator)
            {
                try
                {
                    await _livePreviewCoordinator.DisposeAsync();
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to dispose live preview coordinator: {ex}");
                }
            }
        }
        finally
        {
            foreach (var tab in oldTabs)
            {
                tab.Dispose();
                tab.FileList.Dispose();
            }
            foreach (var scope in oldTabScopes)
                scope?.Dispose();
            oldScope?.Dispose();
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        CancelTrayResidentCleanup();
        CancelOcclusionRelease();
        IsHiddenForTrayResident = false;
        _occlusionObserver?.Dispose();
        _occlusionObserver = null;
        SetWindowOccluded(false);
        try { _hibernationCts.Cancel(); } catch { }
        _hibernationCts.Dispose();
        if (_pluginManager != null)
            _pluginManager.Changed -= OnPluginsChanged;
        App.Services.GetRequiredService<ISettingsService>().SettingChanged -= OnCopilotSettingChanged;
        _copilot?.Dispose();
        _copilot = null;
        CloseHomeFolderImmediately();
        if (Application.Current != null)
            Application.Current.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        ReleaseCopilotHost();
        ReleaseTransientOverlaysForReset();
        _taskManager.TasksChanged -= OnTasksChanged;
        if (_taskLocalization != null)
        {
            _taskLocalization.LanguageChanged -= OnTasksChanged;
            _taskLocalization.LanguageChanged -= OnUpdateBadgeLanguageChanged;
        }
        if (_updateMonitor != null)
        {
            _updateMonitor.AvailableUpdateChanged -= OnAvailableUpdateChanged;
            _updateMonitor = null;
        }
        if (_taskHistory != null) _taskHistory.HistoryChanged -= OnTasksChanged;
        App.ReleaseAvaloniaEditFocusedElement(this);
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => ApplyAppearanceSettings();

    internal Task OpenSuperPreviewForEntryAsync(FileSystemEntry entry) => OpenSuperPreviewAsync(entry);

    private async Task OpenSuperPreviewAsync(FileSystemEntry entry)
    {
        if (IsMarkdownEditorOpen || IsSuperPreviewOpen)
            return;

        try
        {
            var preview = EnsureSuperPreview();
            var fileList = _vm?.FileList;
            if (fileList != null)
            {
                preview.PasswordPrompt = fileList.RequestArchivePasswordAsync;
                preview.ExtractToNamedFolder = fileList.ExtractToNamedFolder;
                preview.AttachFileListContext(fileList);
            }
            await preview.OpenAsync(entry, fileList?.GetSelectableEntries());
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"OpenSuperPreviewAsync failed: {ex}");
            ClearSuperPreviewContext();
            if (_superPreviewControl != null)
                _superPreviewControl.IsVisible = false;
            if (!_shutdownStarted)
                AppToast.ShowError(this, Services.Impl.LocalizationText.Get("preview.unavailable"));
        }
    }

    private void OnSuperPreviewClosed(object? sender, EventArgs e)
    {
        if (IsSuperPreviewOpen)
            return;
        ReleaseSuperPreviewControl();
        RequestFileListFocus();
    }

    private void ClearSuperPreviewContext()
    {
        if (_superPreviewControl == null)
            return;
        _superPreviewControl.PasswordPrompt = null;
        _superPreviewControl.ExtractToNamedFolder = null;
        _superPreviewControl.AttachFileListContext(null);
    }

    private void QueuePendingDialogs(FileListViewModel vm)
    {
        if (_shutdownStarted || !(vm.IsDeleteConfirmDialogVisible || vm.IsTagDeleteConfirmDialogVisible || vm.IsCompressDialogVisible))
            return;
        if (!_pendingDialogSources.Contains(vm)) _pendingDialogSources.Enqueue(vm);
        _ = SyncDialogsAsync();
    }

    private async Task SyncDialogsAsync()
    {
        if (_dialogSyncRunning || _vm == null) return;
        _dialogSyncRunning = true;
        try
        {
            while (!_shutdownStarted && _pendingDialogSources.TryDequeue(out var vm))
            {
                if (_vm?.Tabs.Any(tab => ReferenceEquals(tab.FileList, vm)) != true) continue;
                if (vm.IsDeleteConfirmDialogVisible)
                {
                    var label = vm.DeleteConfirmItemCount == 1
                        ? Services.Impl.LocalizationText.Get("confirm.item_quote", vm.DeleteConfirmFirstItemName)
                        : Services.Impl.LocalizationText.Get("confirm.selected_items", vm.DeleteConfirmItemCount);
                    var message = vm.DeleteConfirmIncludesArchiveEntries
                        ? Services.Impl.LocalizationText.Get("archive.delete_entries_confirm", label)
                        : vm.DeleteConfirmIncludesRemoteFiles
                        ? Services.Impl.LocalizationText.Get("confirm.trash_remote_message", label)
                        : Services.Impl.LocalizationText.Get("confirm.trash_message", label);
                    var confirmed = await ShowConfirmationAsync("ui.374", message, "ui.006", isDanger: true);
                    if (confirmed) await vm.ConfirmDeleteSelectedAsync();
                    else vm.CancelDeleteConfirmDialog();
                }
                if (vm.IsTagDeleteConfirmDialogVisible)
                {
                    var confirmed = await ShowConfirmationAsync("confirm.delete_tag_title", vm.TagDeleteConfirmation, "ui.006", isDanger: true);
                    if (confirmed) await vm.ConfirmDeleteTagAsync();
                    else vm.CancelTagDeleteConfirmDialog();
                }
                if (vm.IsCompressDialogVisible && vm.PendingCompressOptions != null)
                {
                    var dialog = new CompressDialog();
                    using var modalBlock = BlockModalParentInteraction();
                    var result = await dialog.ShowDialogAsync(this, vm.PendingCompressOptions);
                    if (result != null) vm.ConfirmCompress(result);
                    else vm.CancelCompressDialog();
                }
            }
        }
        finally
        {
            _dialogSyncRunning = false;
        }
    }

    private async Task<bool> ShowConfirmationAsync(string title, string message, string confirmText, bool isDanger = false)
    {
        using var modalBlock = BlockModalParentInteraction();
        var dialog = new ConfirmDialog(title, message, confirmText, isDanger: isDanger);
        return await dialog.ShowDialog<bool>(this);
    }

    private FileTaskPanelPresenter? _fileTaskPresenter;
    private IFileOperationHistoryService? _taskHistory;
    private void EnsureTaskHistorySubscribed()
    {
        if (_taskHistory != null || _shutdownStarted) return;
        _taskHistory = App.Services?.GetService<IFileOperationHistoryService>();
        if (_taskHistory != null) _taskHistory.HistoryChanged += OnTasksChanged;
    }
    private int _taskRefreshPending;
    private IDisposable? _taskRefreshTimer;

    private void OnTasksChanged()
    {
        if (Interlocked.Exchange(ref _taskRefreshPending, 1) != 0) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_shutdownStarted) return;
            _taskRefreshTimer = DispatcherTimer.RunOnce(RefreshTaskUi, TimeSpan.FromMilliseconds(50), DispatcherPriority.Background);
        }, DispatcherPriority.Background);
    }

    private void RefreshTaskUi()
    {
        _taskRefreshTimer = null;
        Interlocked.Exchange(ref _taskRefreshPending, 0);
        if (_shutdownStarted) return;
        var tasks = _taskManager.PanelTasks.ToList();
        UpdateTaskButton(tasks);
        if (IsTaskOverlayOpen && !_isTaskPanelAnimating)
            RebuildTaskPanelItems(tasks);
    }

    private ExplorerWorkspaceView? ResolveTaskHostWorkspace()
    {
        if (_taskPanelAnchorWorkspace is { IsVisible: true, IsDetaching: false } anchor
            && anchor.StatusTaskButton.IsVisible)
            return anchor;

        if (ActiveWorkspace is { IsVisible: true, IsDetaching: false } active
            && active.StatusTaskButton.IsVisible)
            return active;

        foreach (var workspace in _paneSlots)
        {
            if (workspace.IsVisible && !workspace.IsDetaching && workspace.StatusTaskButton.IsVisible)
                return workspace;
        }

        return ResolveDefaultTaskHostWorkspace();
    }

    private ExplorerWorkspaceView? ResolveDefaultTaskHostWorkspace()
    {
        if (ActiveWorkspace is { IsVisible: true, IsDetaching: false } active
            && active.Tab?.FileList.IsSettingsPage != true)
            return active;

        ExplorerWorkspaceView? best = null;
        var bestBottom = -1;
        var bestRight = -1;
        foreach (var workspace in _paneSlots)
        {
            if (!workspace.IsVisible || workspace.IsDetaching) continue;
            if (workspace.Tab?.FileList.IsSettingsPage == true) continue;
            var bottom = Grid.GetRow(workspace) + Grid.GetRowSpan(workspace);
            var right = Grid.GetColumn(workspace) + Grid.GetColumnSpan(workspace);
            if (best == null || bottom > bestBottom || (bottom == bestBottom && right > bestRight))
            {
                best = workspace;
                bestBottom = bottom;
                bestRight = right;
            }
        }
        return best ?? ActiveWorkspace;
    }

    private static ExplorerWorkspaceView? ResolveTaskWorkspace(
        BackgroundTaskInfo task,
        IReadOnlyList<ExplorerWorkspaceView> visibleWorkspaces,
        ExplorerWorkspaceView? fallback)
    {
        if (visibleWorkspaces.Count == 0) return fallback;
        if (visibleWorkspaces.Count == 1) return visibleWorkspaces[0];

        if (task.OriginId is { } originId)
        {
            foreach (var workspace in visibleWorkspaces)
            {
                if (workspace.Tab?.FileList is { IsSettingsPage: false } fileList
                    && fileList.TaskOriginId == originId)
                    return workspace;
            }
        }

        if (task.Request is { } request)
        {
            if (MatchWorkspaceByDirectory(visibleWorkspaces, request.Destination) is { } destinationMatch)
                return destinationMatch;

            foreach (var source in request.Sources)
            {
                if (MatchWorkspaceByDirectory(visibleWorkspaces, GetParentDirectoryPath(source)) is { } sourceMatch)
                    return sourceMatch;
            }
        }

        return fallback;
    }

    private static ExplorerWorkspaceView? MatchWorkspaceByDirectory(
        IReadOnlyList<ExplorerWorkspaceView> workspaces, string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var normalized = NormalizeWorkspacePath(directory);
        if (string.IsNullOrEmpty(normalized)) return null;

        ExplorerWorkspaceView? match = null;
        foreach (var workspace in workspaces)
        {
            if (workspace.Tab?.FileList is not { IsSettingsPage: false } fileList) continue;
            if (!string.Equals(NormalizeWorkspacePath(fileList.CurrentPath), normalized, StringComparison.Ordinal))
                continue;
            if (match != null) return null;
            match = workspace;
        }
        return match;
    }

    private static string? GetParentDirectoryPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.TrimEnd('/', '\\');
        if (string.IsNullOrEmpty(trimmed)) return null;
        return Path.GetDirectoryName(trimmed);
    }

    private static string NormalizeWorkspacePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var trimmed = path.TrimEnd('/', '\\');
        return trimmed.Length == 0 && (path.StartsWith('/') || path.StartsWith('\\')) ? "/" : trimmed;
    }

    private void UpdateTaskButton(IReadOnlyList<BackgroundTaskInfo>? tasks = null)
    {
        var panelTasks = tasks ?? _taskManager.PanelTasks;
        var visibleWorkspaces = new List<ExplorerWorkspaceView>(_paneSlots.Count);
        foreach (var workspace in _paneSlots)
        {
            if (workspace.IsVisible && !workspace.IsDetaching)
                visibleWorkspaces.Add(workspace);
        }

        var fallback = ResolveDefaultTaskHostWorkspace();
        var grouped = new Dictionary<ExplorerWorkspaceView, List<BackgroundTaskInfo>>();
        foreach (var task in panelTasks)
        {
            var host = ResolveTaskWorkspace(task, visibleWorkspaces, fallback);
            if (host == null) continue;
            if (!grouped.TryGetValue(host, out var list))
            {
                list = [];
                grouped[host] = list;
            }
            list.Add(task);
        }

        var panelOpen = IsTaskOverlayOpen;
        if (_taskPanelAnchorWorkspace != null
            && (!visibleWorkspaces.Contains(_taskPanelAnchorWorkspace) || !grouped.ContainsKey(_taskPanelAnchorWorkspace)))
        {
            _taskPanelAnchorWorkspace = ActiveWorkspace != null && grouped.ContainsKey(ActiveWorkspace)
                ? ActiveWorkspace
                : grouped.Keys.FirstOrDefault();
        }

        var activeAnchor = _taskPanelAnchorWorkspace
            ?? (ActiveWorkspace != null && grouped.ContainsKey(ActiveWorkspace)
                ? ActiveWorkspace
                : grouped.Keys.FirstOrDefault());

        foreach (var workspace in _paneSlots)
        {
            if (grouped.TryGetValue(workspace, out var paneTasks))
            {
                var summary = TaskProgressSummary.FromTasks(paneTasks);
                var description = Services.Impl.TaskProgressText.Format(summary);
                var isAnchor = panelOpen && ReferenceEquals(workspace, activeAnchor);
                workspace.UpdateTaskSummary(summary, description, isHost: true, panelOpen: isAnchor);
            }
            else
            {
                workspace.UpdateTaskSummary(EmptyTaskSummary, string.Empty, isHost: false, panelOpen: false);
            }
        }

        if (panelOpen)
            UpdateTaskPanelPlacement();
    }

    // ──────────────────────────────────────────────
    //  Task Overlay Panel
    // ──────────────────────────────────────────────

    private void OnWorkspaceTaskPanelRequested(ExplorerWorkspaceView sourceWorkspace)
        => ToggleTaskPanel(sourceWorkspace);

    private void ToggleTaskPanel(object? sender, RoutedEventArgs e) => ToggleTaskPanel(null);

    private void ToggleTaskPanel(ExplorerWorkspaceView? sourceWorkspace = null)
    {
        var isOpen = IsTaskOverlayOpen;
        if (isOpen && sourceWorkspace != null && _taskPanelAnchorWorkspace != null
            && !ReferenceEquals(sourceWorkspace, _taskPanelAnchorWorkspace))
        {
            _taskPanelAnchorWorkspace = sourceWorkspace;
            UpdateTaskPanelPlacement();
            UpdateTaskButton();
            return;
        }

        if (!isOpen)
            _taskPanelAnchorWorkspace = sourceWorkspace ?? ResolveTaskHostWorkspace();

        _ = SlideTaskPanelAsync(show: !isOpen);
    }

    private void CloseTaskPanel(object? sender, RoutedEventArgs e)
    {
        if (!IsTaskOverlayOpen) return;
        _ = SlideTaskPanelAsync(show: false);
    }

    private async Task SlideTaskPanelAsync(bool show)
    {
        if (_shutdownStarted) return;
        if (!show && _taskPanelMotion == null) return;
        if (show) EnsureTaskOverlayPanel();
        if (_taskPanelMotion == null) return;
        _isTaskPanelAnimating = true;
        try
        {
            var transition = _taskPanelMotion.TransitionAsync(show, () =>
            {
                UpdateTaskPanelWidth();
                RebuildTaskPanelItems(_taskManager.PanelTasks);
            });
            NotifyInfoPanelPreviewOcclusionChanged();
            UpdateTaskButton();
            await transition;
        }
        finally
        {
            _isTaskPanelAnimating = _taskPanelMotion?.IsAnimating == true;
            NotifyInfoPanelPreviewOcclusionChanged();
            if (!_isTaskPanelAnimating && !_shutdownStarted)
            {
                UpdateTaskButton();
                if (IsTaskOverlayOpen)
                    RebuildTaskPanelItems(_taskManager.PanelTasks);
            }
        }
    }

    private void RebuildTaskPanelItems(IReadOnlyList<BackgroundTaskInfo> tasks)
    {
        TaskPanelTitle.Text = Services.Impl.LocalizationText.Get("tasks.transfers");
        var running = tasks.Count(t => t.State is BackgroundTaskState.Running or BackgroundTaskState.Pausing);
        TaskRunningCountText.Text = running > 0 ? Services.Impl.LocalizationText.Get("{0} 项进行中", running) : "";
        var hasTerminal = tasks.Any(t => t.IsTerminal);
        CancelAllTasksMenuItem.IsEnabled = tasks.Any(t => t.IsActive && t.CanCancel);
        ClearFinishedTasksMenuItem.IsEnabled = hasTerminal;
        ClearCompletedButton.IsVisible = hasTerminal;
        if (_fileTaskPresenter == null)
        {
            EnsureTaskHistorySubscribed();
            _fileTaskPresenter = new FileTaskPanelPresenter(_taskManager, _taskHistory, async path =>
            {
                if (_vm == null) return;
                if (IsTaskOverlayOpen) await SlideTaskPanelAsync(show: false);
                await _vm.FileList.RevealFileAsync(new FileSystemEntry
                {
                    FullPath = path, Name = Path.GetFileName(path), IsDirectory = Directory.Exists(path)
                });
            }, compact: true);
            TaskItemsPanel.Children.Clear(); TaskItemsPanel.Children.Add(_fileTaskPresenter.View);
        }
        else _fileTaskPresenter.Refresh();
    }

    private void UpdateTaskPanelWidth()
    {
        if (_taskOverlayView is not { } view) return;
        view.OverlayPanel.Width = Math.Min(TaskPanelMaxWidth, Math.Max(280, Bounds.Width - 32));
        UpdateTaskPanelPlacement();
    }

    private void UpdateTaskPanelPlacement()
    {
        if (_taskOverlayView is not { } view) return;
        var panel = view.OverlayPanel;
        var defaultMargin = new Thickness(0, 0, 6, 34);
        if (_vm?.IsMultiPane != true)
        {
            panel.Margin = defaultMargin;
            return;
        }

        var anchor = _taskPanelAnchorWorkspace is { IsVisible: true, IsDetaching: false } preferred
            && preferred.StatusTaskButton.IsVisible
            ? preferred
            : ResolveTaskHostWorkspace();
        Control container = MainShellGrid;
        if (anchor == null || container.Bounds.Width <= 0 || container.Bounds.Height <= 0)
        {
            panel.Margin = defaultMargin;
            return;
        }

        Control anchorControl = anchor.StatusTaskButton.IsVisible && anchor.StatusTaskButton.Bounds.Width > 0
            ? anchor.StatusTaskButton
            : anchor;
        var anchorPoint = ReferenceEquals(anchorControl, anchor)
            ? new Point(anchor.Bounds.Width - 10, anchor.Bounds.Height - 30)
            : new Point(anchorControl.Bounds.Width, 0);
        if (anchorControl.TranslatePoint(anchorPoint, container) is not { } position)
        {
            panel.Margin = defaultMargin;
            return;
        }

        var panelWidth = double.IsNaN(panel.Width) ? TaskPanelMaxWidth : panel.Width;
        var maxRight = Math.Max(6, container.Bounds.Width - panelWidth - 6);
        var right = Math.Clamp(container.Bounds.Width - position.X - 10, 6, maxRight);
        var maxBottom = Math.Max(34, container.Bounds.Height - 120);
        var bottom = Math.Clamp(container.Bounds.Height - position.Y - 4, 34, maxBottom);
        panel.Margin = new Thickness(0, 0, right, bottom);
    }

    private void ClearAllPanelTasks(object? sender, RoutedEventArgs e)
    {
        foreach (var task in _taskManager.PanelTasks.Where(t => t.IsActive && t.CanCancel))
            _taskManager.CancelTask(task.Id);
    }

    private void ClearCompletedPanel(object? sender, RoutedEventArgs e)
    {
        foreach (var task in _taskManager.PanelTasks.Where(t => t.IsTerminal)) _taskManager.RemoveTask(task.Id);
    }

    private void OnTabFileDragOver(object? sender, DragEventArgs e)
        => FileTabDragNavigation.DragOver(TabList, e,
            !IsModalInteractionBlocked && !_shutdownStarted && !IsGlobalSearchOpen);

    private void OnTabFileDrop(object? sender, DragEventArgs e)
        => FileTabDragNavigation.Drop(e);

    private async void AddTab(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await ExecuteWindowCapabilityAsync("ui.new-tab", "{}");
    }

    private async Task<ExplorerTabViewModel?> AddTabAsync(bool select = true, string? directoryPath = null, int? insertIndex = null, bool loadDirectory = true,
        TabGroupViewModel? group = null, bool inheritGroup = false, PendingPluginSurfaceLaunch? pluginLaunch = null)
    {
        if (_vm == null)
        {
            if (pluginLaunch?.ExistingSession is { } abandonedBeforeCreate)
                await abandonedBeforeCreate.DisposeAsync();
            return null;
        }

        _tabInteraction.Cancel();
        _verticalTabInteraction?.Cancel();
        var sourcePath = directoryPath ?? _vm.FileList.CurrentPath;
        var navigate = directoryPath != null || (!string.IsNullOrWhiteSpace(sourcePath)
            && Path.IsPathFullyQualified(sourcePath) && await Task.Run(() => Directory.Exists(sourcePath)));
        if (_shutdownStarted || _vm == null)
        {
            if (pluginLaunch?.ExistingSession is { } abandonedShutdown)
                await abandonedShutdown.DisposeAsync();
            return null;
        }
        var scope = App.Services.CreateScope();
        ExplorerTabViewModel? tab = null;
        bool launchStaged = false;
        try
        {
            var fileList = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
            if (navigate && loadDirectory && (sourcePath is VirtualPath.Disks or VirtualPath.Settings || VirtualPath.IsPluginPath(sourcePath)))
            {
                fileList.PrepareInitialDirectoryView();
                await fileList.NavigateToAsync(sourcePath);
            }
            if (navigate && !string.IsNullOrWhiteSpace(sourcePath) && Path.IsPathFullyQualified(sourcePath))
                fileList.PrepareInitialDirectoryView();
            if (navigate && !loadDirectory)
                await fileList.PrepareRestoredDirectoryViewAsync(sourcePath);
            if (pluginLaunch != null)
            {
                fileList.StagePendingPluginSurfaceLaunch(pluginLaunch);
                launchStaged = true;
            }
            tab = _vm.AddTab(fileList, select, insertIndex, group, inheritGroup);
            _tabScopes[tab] = scope;

            // Finder opens a new tab at the current ordinary folder. Special
            // views start at Home because their virtual state cannot be safely
            // reconstructed from a filesystem path alone.
            if (navigate && loadDirectory && sourcePath is not VirtualPath.Disks and not VirtualPath.Settings && !VirtualPath.IsPluginPath(sourcePath))
                await fileList.NavigateToAsync(sourcePath);
            return tab;
        }
        catch (Exception ex)
        {
            if (!launchStaged && pluginLaunch?.ExistingSession is { } failedSession)
                _ = failedSession.DisposeAsync();
            if (tab != null)
            {
                _vm.RemoveTab(tab);
                tab.Dispose();
                _tabScopes.Remove(tab);
            }
            scope.Dispose();
            if (_vm?.FileList != null)
                _vm.FileList.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("无法新建标签页：{0}", ex.Message);
            return null;
        }
    }

    public async Task OpenNewTabAsync(string? directoryPath = null)
    {
        var before = _vm?.Tabs.Count ?? 0;
        await AddTabAsync(directoryPath: directoryPath);
        if (_vm == null || _vm.Tabs.Count <= before)
            throw new InvalidOperationException(_vm?.FileList.StatusText ?? "无法新建标签页。");
    }

    internal async Task OpenDiskManagementAsync()
    {
        if (_vm == null) return;
        var group = _vm.SelectedTab?.Group;
        var existing = _vm.Tabs.FirstOrDefault(tab => tab.Group == group && tab.FileList.IsDiskManagementPage);
        if (existing != null) _vm.SelectedTab = existing;
        else await AddTabAsync(directoryPath: VirtualPath.Disks, group: group);
    }

    public async Task SetPaneLayoutAsync(PaneLayout layout)
    {
        await ApplyPaneLayoutAsync(layout);
        if (_vm?.PaneLayout != layout)
            throw new InvalidOperationException(_vm?.FileList.StatusText ?? "无法切换窗格布局。");
    }

    private async void CloseTab(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { DataContext: ExplorerTabViewModel tab })
            await CloseTabCoreAsync(tab);
    }

    private async Task CloseTabCoreAsync(ExplorerTabViewModel tab)
    {
        if (_vm == null || _vm.Tabs.Count <= 1 || !_vm.Tabs.Contains(tab))
            return;

        StopRestoringFolderTab(tab);
        _hibernation.DiscardTab(tab);
        var closedPath = tab.FileList.CurrentPath;
        _tabInteraction.Cancel();
        _verticalTabInteraction?.Cancel();
        var activeTabList = _isVerticalTabsEnabled && _verticalTabBarControl != null ? _verticalTabBarControl.TabList : TabList;
        var header = activeTabList.ContainerFromItem(tab);
        tab.FileList.StopDirectoryWork();
        if (_vm.RemoveTab(tab) != true)
            return;
        if (header is ContentControl content) content.Content = null;
        if (header != null) header.DataContext = null;

        // If any slot is still bound to the closed tab (e.g. layout rebuild suppressed), detach it.
        if (FindWorkspace(tab) is { } residualSlot)
            await DetachWorkspaceSlotAsync(residualSlot, "tab-close");
        await _livePreviewCoordinator.DeactivateIfIdentityAsync(tab);
        await Task.WhenAll(_workspaceDetachTasks.Where(pair => ReferenceEquals(pair.Key.Tab, tab))
            .Select(pair => pair.Value).ToArray());

        tab.Dispose();
        tab.FileList.Dispose();
        if (_tabScopes.Remove(tab, out var scope))
            scope?.Dispose();
        ReleaseUnusedWorkspacePages();
        EvictClosedTabDirectoryCache(closedPath);
        MemoryPressureRelief.Current.NotifyTabClosed(closedTabs: 1, reclaimedSlots: 0);
    }

    private void EvictClosedTabDirectoryCache(string? closedPath)
    {
        if (_vm == null || string.IsNullOrWhiteSpace(closedPath) || !Path.IsPathFullyQualified(closedPath))
            return;
        var normalized = NormalizeWorkspacePath(closedPath);
        var prefix = normalized == "/" ? "/" : normalized + "/";
        foreach (var remaining in _vm.Tabs)
        {
            var remainingPath = NormalizeWorkspacePath(remaining.FileList.CurrentPath);
            if (string.Equals(remainingPath, normalized, StringComparison.Ordinal)
                || remainingPath.StartsWith(prefix, StringComparison.Ordinal))
                return;
        }
        foreach (var workspace in _paneSlots)
            workspace.EvictDirectoryCache(closedPath);
    }

    internal static void ApplyPlatformTitleBarLayout(
        bool isWindows,
        Control actionsPanel,
        Control divider,
        Button groupPresetsButton,
        Button paneLayoutButton)
    {
        Grid.SetColumn(actionsPanel, isWindows ? 0 : 2);
        divider.IsVisible = isWindows;
        groupPresetsButton.Classes.Set("win-caption-action", isWindows);
        paneLayoutButton.Classes.Set("win-caption-action", isWindows);
    }

    internal static PlacementMode GetHorizontalWindowActionPlacement(bool isWindows)
        => isWindows ? PlacementMode.BottomEdgeAlignedLeft : PlacementMode.BottomEdgeAlignedRight;

    private void TogglePaneLayoutPopup(object? sender, RoutedEventArgs e)
    {
        TogglePaneLayoutPopupForControl(sender as Control ?? PaneLayoutButton);
        e.Handled = true;
    }

    private void TogglePaneLayoutPopupForControl(Control target)
    {
        _tabContextMenu?.Close();
        var popup = EnsurePaneLayoutPopup();
        popup.PlacementTarget = target;
        popup.Placement = _verticalTabBarControl != null && ReferenceEquals(target, _verticalTabBarControl.PaneLayoutButton)
            ? PlacementMode.RightEdgeAlignedBottom
            : GetHorizontalWindowActionPlacement(OperatingSystem.IsWindows());
        popup.IsOpen = !popup.IsOpen;
        if (popup.IsOpen)
            Dispatcher.UIThread.Post(UpdatePaneLayoutPickerSelection);
    }

    private void UpdatePaneLayoutPickerSelection()
    {
        if (_vm == null || _paneLayoutPopup?.Child is not Control popupContent)
            return;

        foreach (var button in popupContent.GetVisualDescendants().OfType<Button>()
                     .Where(button => button.Classes.Contains("layout-choice")))
        {
            var selected = button.Tag is string value
                           && Enum.TryParse<PaneLayout>(value, out var layout)
                           && layout == _vm.PaneLayout;
            button.Classes.Set("selected", selected);
            if (selected)
                button.Focus(NavigationMethod.Pointer);
        }
    }

    private async void ChoosePaneLayout(object? sender, RoutedEventArgs e)
    {
        ClosePaneLayoutPopup();
        if (sender is not Button { Tag: string value }
            || !Enum.TryParse<PaneLayout>(value, out var layout))
            return;

        await ExecuteWindowCapabilityAsync("ui.pane-layout",
            System.Text.Json.JsonSerializer.Serialize(new PaneLayoutArguments(layout.ToString()), CopilotJsonContext.Default.PaneLayoutArguments));
        e.Handled = true;
    }

    private async Task ExecuteWindowCapabilityAsync(string id, string argumentsJson)
    {
        if (_activeFileList == null) return;
        try
        {
            await App.Services.GetRequiredService<MacExplorer.Copilot.IAppCapabilityRegistry>()
                .ExecuteUiAsync(id, argumentsJson, _activeFileList);
        }
        catch (Exception ex)
        {
            _activeFileList.StatusText = ex.Message;
        }
    }

    private async Task ApplyPaneLayoutAsync(PaneLayout layout)
    {
        if (_vm == null)
            return;

        var required = MainWindowViewModel.GetPaneCount(layout);
        if (required > 1 && !FeatureAccess.TryUse(PremiumFeature.SplitView)) return;
        var model = _vm;
        var selected = model.SelectedTab;
        if (selected == null) return;
        var candidates = model.GetSplitCandidates(required).ToList();
        var created = new List<ExplorerTabViewModel>();
        while (candidates.Count < required)
        {
            var added = await AddTabAsync(select: false, directoryPath: selected.FileList.CurrentPath,
                insertIndex: model.Tabs.IndexOf(candidates[^1]) + 1, group: selected.Group, inheritGroup: false);
            if (added == null || _shutdownStarted || _vm != model || model.SelectedTab != selected
                || required > 1 && !FeatureAccess.CanUse(PremiumFeature.SplitView))
            {
                if (added != null) created.Add(added);
                foreach (var tab in created) await CloseTabCoreAsync(tab);
                return;
            }
            created.Add(added);
            candidates.Add(added);
        }
        model.SetPaneLayout(layout);
    }

    private async void OnWorkspaceActivated(ExplorerTabViewModel tab)
    {
        if (_vm == null || !_vm.VisiblePanes.Contains(tab))
            return;

        _vm.ActivatePane(tab);
        await ActivateSelectedWorkspaceAsync();
    }

    private void OnWorkspaceSingleSidebarOpenChanged(bool open)
    {
        _singleSidebarOpen = open;
        foreach (var workspace in _paneSlots)
            workspace.SetSingleSidebarOpen(open);
    }

    private void ApplyRestoredSingleSidebarOpen(bool open)
    {
        _singleSidebarOpen = open;
        foreach (var workspace in _paneSlots)
            workspace.SetSingleSidebarOpen(open);
    }

    private void SchedulePaneLayoutRebuild()
    {
        if (_shutdownStarted || _vm?.IsUpdatingPaneLayout == true) return;
        Interlocked.Increment(ref _paneLayoutGeneration);
        RebuildPaneLayout();
    }

    private void RebuildPaneLayout()
    {
        if (_vm == null || _shutdownStarted) return;
        PaneLayoutRebuildCount++;
        var definition = MainWindowViewModel.GetPaneLayoutDefinition(_vm.PaneLayout);
        var visible = _vm.VisiblePanes.Take(Math.Min(_vm.PaneCount, definition.Slots.Count)).ToArray();
        var layoutChanged = PaneLayoutRoot.RenderedLayout != _vm.PaneLayout;
        Dictionary<ExplorerTabViewModel, Rect>? previousPaneRects = null;
        if (layoutChanged && ViewMotion.ShouldAnimate(PaneLayoutRoot))
        {
            foreach (var workspace in _paneSlots)
            {
                if (!workspace.IsVisible || workspace.Tab is not { } currentTab
                    || workspace.Bounds.Width <= 1 || workspace.Bounds.Height <= 1) continue;
                var origin = workspace.TranslatePoint(default, PaneLayoutRoot);
                if (origin.HasValue)
                {
                    previousPaneRects ??= new Dictionary<ExplorerTabViewModel, Rect>();
                    previousPaneRects[currentTab] = new Rect(origin.Value, workspace.Bounds.Size);
                }
            }
        }

        // Preserve slot affinity for tabs that remain visible across layout or split transitions.
        var assigned = new ExplorerWorkspaceView?[visible.Length];
        var reusable = new List<ExplorerWorkspaceView>();
        foreach (var workspace in _paneSlots)
        {
            var matchedIndex = -1;
            if (workspace.Tab is { } currentTab)
            {
                for (var i = 0; i < visible.Length; i++)
                {
                    if (assigned[i] == null && ReferenceEquals(visible[i], currentTab))
                    {
                        matchedIndex = i;
                        break;
                    }
                }
            }

            if (matchedIndex >= 0)
            {
                assigned[matchedIndex] = workspace;
                continue;
            }

            if (workspace.Tab is { } leavingTab)
            {
                leavingTab.LastActiveUtc = DateTime.UtcNow;
                if (workspace.IsVisible && !leavingTab.IsHibernated && !leavingTab.FileList.IsWakingFromHibernation)
                    workspace.SaveTabViewStateIfLoaded(leavingTab);
                workspace.DeactivateTransientUi();
                workspace.SetFileListWorkspaceVisibleIfLoaded(false);
                leavingTab.FileList.SetWorkspaceVisible(false);
            }
            reusable.Add(workspace);
        }

        var needed = 0;
        for (var i = 0; i < assigned.Length; i++)
            if (assigned[i] == null) needed++;

        // Immediately dispose surplus slots when shrinking from split view to fewer panes.
        var shrunkSlots = 0;
        while (reusable.Count > needed)
        {
            var surplus = reusable[^1];
            reusable.RemoveAt(reusable.Count - 1);
            _ = DetachWorkspaceSlotAsync(surplus, "pane-shrink", PaneShrinkPreviewTimeoutMs);
            shrunkSlots++;
        }
        if (shrunkSlots > 0)
            MemoryPressureRelief.Current.NotifyTabClosed(closedTabs: 0, reclaimedSlots: shrunkSlots);

        // Reset Grid placements on remaining slots before shrinking column/row definitions.
        foreach (var workspace in _paneSlots)
        {
            Grid.SetRow(workspace, 0);
            Grid.SetColumn(workspace, 0);
            Grid.SetRowSpan(workspace, 1);
            Grid.SetColumnSpan(workspace, 1);
        }

        PaneLayoutHost.Classes.Set("split", _vm.IsMultiPane);
        PaneLayoutRoot.ApplyLayout(_vm.PaneLayout, definition, _vm.SelectedTab?.Group);

        for (var index = 0; index < visible.Length; index++)
        {
            var tab = visible[index];
            var workspace = assigned[index];
            var wasSameTabVisible = workspace is { IsVisible: true };

            if (workspace == null)
            {
                if (reusable.Count > 0)
                {
                    workspace = reusable[0];
                    reusable.RemoveAt(0);
                    TransferRetainedPluginSurfaceIfNeeded(tab.FileList, workspace);
                    workspace.DataContext = tab;
                }
                else
                {
                    workspace = new ExplorerWorkspaceView(App.Services.GetRequiredService<ISettingsService>())
                        { IsVisible = false };
                    TransferRetainedPluginSurfaceIfNeeded(tab.FileList, workspace);
                    workspace.DataContext = tab;
                    workspace.SetSingleSidebarOpen(_singleSidebarOpen);
                    workspace.WorkspaceActivated += OnWorkspaceActivated;
                    workspace.TaskPanelRequested += OnWorkspaceTaskPanelRequested;
                    workspace.SingleSidebarOpenChanged += OnWorkspaceSingleSidebarOpenChanged;
                    workspace.ToolbarPopupStateChanged += NotifyInfoPanelPreviewOcclusionChanged;
                    _paneSlots.Add(workspace);
                    PaneLayoutRoot.Children.Add(workspace);
                }
            }

            var slot = definition.Slots[index];
            workspace.ForceCompact = _vm.IsMultiPane;
            workspace.SyncSidebarOpenState();
            workspace.Classes.Set("flush-bottom", !_vm.IsMultiPane);
            Grid.SetRow(workspace, slot.Row);
            Grid.SetColumn(workspace, slot.Column);
            Grid.SetRowSpan(workspace, slot.RowSpan);
            Grid.SetColumnSpan(workspace, slot.ColumnSpan);
            workspace.IsVisible = true;
            workspace.SetWindowVisible(IsWorkspaceContentVisible());
            workspace.SyncWorkspaceVisibility();
            tab.LastActiveUtc = DateTime.UtcNow;
            if (tab.IsHibernated)
                _ = WakeHibernatedTabAsync(tab);
            else
            {
                if (!string.IsNullOrEmpty(tab.HibernationSnapshotPath))
                    _hibernation.DiscardTab(tab);
                if (!wasSameTabVisible)
                    workspace.RestoreTabViewStateIfNeeded(tab);
            }
        }

        if (previousPaneRects is { Count: > 0 })
        {
            var capturedRects = previousPaneRects;
            var expectedGeneration = Volatile.Read(ref _paneLayoutGeneration);
            var animatingTabs = visible.ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                if (_shutdownStarted || expectedGeneration != Volatile.Read(ref _paneLayoutGeneration)) return;
                foreach (var tab in animatingTabs)
                {
                    if (FindWorkspace(tab) is not { IsVisible: true } workspace) continue;
                    var origin = workspace.TranslatePoint(default, PaneLayoutRoot);
                    if (capturedRects.TryGetValue(tab, out var fromRect) && origin.HasValue)
                        ViewMotion.AnimateFromRect(workspace, fromRect, new Rect(origin.Value, workspace.Bounds.Size), 220);
                    else
                        ViewMotion.AnimateEnter(workspace, fromOpacity: 0, durationMs: 220);
                }
            }, DispatcherPriority.Render);
        }

        UpdateTaskButton();
        _ = ActivateSelectedWorkspaceAsync();
    }

    private async void OnHibernationTimerTick(object? sender, EventArgs e)
    {
        if (_shutdownStarted || _vm == null || _vm.Tabs.Count <= _vm.PaneCount + TabHibernationCoordinator.DefaultHotBackgroundTabLimit)
            return;
        try
        {
            await _hibernation.SweepAsync(_vm.Tabs, _vm.VisiblePanes, cancellationToken: _hibernationCts.Token);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Tab hibernation sweep failed: {ex}");
        }
    }

    private async Task WakeHibernatedTabAsync(ExplorerTabViewModel tab)
    {
        if (_shutdownStarted || _vm?.Tabs.Contains(tab) != true) return;
        try
        {
            await _hibernation.WakeTabAsync(tab, restored =>
            {
                if (!_shutdownStarted && FindWorkspace(restored) is { IsVisible: true } workspace)
                {
                    workspace.SyncSidebarOpenState();
                    workspace.RestoreTabViewStateIfNeeded(restored);
                }
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to wake hibernated tab: {ex}");
        }
    }

    private void TransferRetainedPluginSurfaceIfNeeded(FileListViewModel fileList, ExplorerWorkspaceView targetWorkspace)
    {
        if (!fileList.IsPluginPage) return;
        foreach (var candidate in _paneSlots)
        {
            if (ReferenceEquals(candidate, targetWorkspace)) continue;
            if (candidate.TryTakePluginSurfaceSlot(fileList, out var slot) && slot != null)
            {
                targetWorkspace.AttachPluginSurfaceSlot(slot);
                return;
            }
        }
    }

    private void OnPluginsChanged()
    {
        if (_shutdownStarted || _pluginManager == null) return;
        var enabledIds = new HashSet<string>(
            _pluginManager.Plugins.Where(p => p.Enabled).Select(p => p.Manifest.Id),
            StringComparer.Ordinal);
        Dispatcher.UIThread.Post(() =>
        {
            if (_shutdownStarted) return;
            foreach (var workspace in _paneSlots)
                workspace.DisposePluginSurfacesExceptEnabled(enabledIds);
        });
    }

    private void ReleaseUnusedWorkspacePages()
    {
        if (_vm == null || _paneSlots.Count == 0) return;
        bool keepHome = false, keepAi = false, keepNetwork = false, keepDisk = false, keepGit = false, keepSettings = false;
        var keepPluginRoutes = new HashSet<string>(StringComparer.Ordinal);
        var keepPluginFileLists = new HashSet<FileListViewModel>();
        foreach (var openTab in _vm.Tabs)
        {
            var fl = openTab.FileList;
            if (fl.IsHomePage) keepHome = true;
            if (fl.IsAiTextSearchPage) keepAi = true;
            if (fl.IsNetworkPage) keepNetwork = true;
            if (fl.IsDiskManagementPage) keepDisk = true;
            if (fl.IsGitWorkspacePage) keepGit = true;
            if (fl.IsSettingsPage) keepSettings = true;
            if (fl.IsPluginPage)
            {
                keepPluginRoutes.Add(fl.CurrentPath);
                keepPluginFileLists.Add(fl);
            }
        }
        foreach (var workspace in _paneSlots)
            workspace.ReleaseUnusedPages(keepHome, keepAi, keepNetwork, keepDisk, keepGit, keepSettings, keepPluginRoutes, keepPluginFileLists);
    }

    private async Task ActivateSelectedWorkspaceAsync()
    {
        // Let layout/render show the cached list before touching native preview resources.
        var generation = Volatile.Read(ref _paneLayoutGeneration);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (_shutdownStarted || generation != Volatile.Read(ref _paneLayoutGeneration)
            || _vm?.SelectedTab == null
            || FindWorkspace(_vm.SelectedTab) is not { IsVisible: true, IsDetaching: false } workspace)
            return;

        foreach (var inactive in _paneSlots.Where(candidate => !ReferenceEquals(candidate, workspace)))
            inactive.DeactivateTransientUi();

        _dragDropBridge.SetActive(_vm.FileList);
        try
        {
            await _livePreviewCoordinator.ActivateAsync(workspace);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to activate workspace preview: {ex}");
        }
    }

    private Task DetachWorkspaceSlotAsync(ExplorerWorkspaceView workspace, string reason, int? previewReleaseTimeoutMs = null)
    {
        if (!_paneSlots.Remove(workspace))
            return Task.CompletedTask;

        if (workspace.Tab is { } tab)
        {
            if (workspace.IsVisible) workspace.SaveTabViewStateIfLoaded(tab);
            tab.FileList.SetWorkspaceVisible(false);
        }
        workspace.MarkDetaching();
        workspace.IsVisible = false;
        workspace.SetFileListWorkspaceVisibleIfLoaded(false);
        PaneLayoutRoot.Children.Remove(workspace);
        workspace.WorkspaceActivated -= OnWorkspaceActivated;
        workspace.TaskPanelRequested -= OnWorkspaceTaskPanelRequested;
        workspace.SingleSidebarOpenChanged -= OnWorkspaceSingleSidebarOpenChanged;
        workspace.ToolbarPopupStateChanged -= NotifyInfoPanelPreviewOcclusionChanged;
        if (ReferenceEquals(_taskPanelAnchorWorkspace, workspace))
            _taskPanelAnchorWorkspace = null;
        var task = DetachWorkspaceCoreAsync(workspace, reason, previewReleaseTimeoutMs);
        _workspaceDetachTasks.Add(workspace, task);
        _ = RemoveDetachTaskWhenCompleteAsync(workspace, task);
        return task;
    }

    private Task DetachWorkspaceCoreAsync(ExplorerWorkspaceView workspace, string reason, int? previewReleaseTimeoutMs)
        => DetachWorkspaceWithTimeoutAsync(
            () => _livePreviewCoordinator.DeactivateAndReleaseAsync(workspace),
            () =>
            {
                workspace.DataContext = null;
                workspace.Dispose();
            },
            previewReleaseTimeoutMs,
            reason,
            DeferredDisposals.Track);

    internal static async Task DetachWorkspaceWithTimeoutAsync(
        Func<Task> releaseAction,
        Action disposeOnUi,
        int? previewReleaseTimeoutMs,
        string reason,
        Action<Task>? onDeferredDisposal = null)
    {
        Task releaseTask;
        try
        {
            releaseTask = releaseAction();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to start releasing workspace preview during {reason}: {ex}");
            disposeOnUi();
            return;
        }

        if (previewReleaseTimeoutMs is int timeoutMs && timeoutMs > 0)
        {
            using var timeoutCts = new CancellationTokenSource();
            var delayTask = Task.Delay(timeoutMs, timeoutCts.Token);
            var completed = await Task.WhenAny(releaseTask, delayTask);
            if (!ReferenceEquals(completed, releaseTask))
            {
                Debug.WriteLine($"Timed out waiting {timeoutMs}ms to release workspace preview during {reason}.");
                var deferred = ObserveAndDisposeAfterReleaseAsync(releaseTask, disposeOnUi, reason);
                onDeferredDisposal?.Invoke(deferred);
                return;
            }
            timeoutCts.Cancel();
        }

        try
        {
            await releaseTask;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to release workspace preview during {reason}: {ex}");
        }
        finally
        {
            disposeOnUi();
        }
    }

    private static async Task ObserveAndDisposeAfterReleaseAsync(Task releaseTask, Action disposeOnUi, string reason)
    {
        try
        {
            await releaseTask;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to release workspace preview after timeout during {reason}: {ex}");
        }
        finally
        {
            try
            {
                if (Dispatcher.UIThread.CheckAccess() || Application.Current == null)
                    disposeOnUi();
                else
                    await Dispatcher.UIThread.InvokeAsync(disposeOnUi);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to dispose workspace after timeout during {reason}: {ex}");
            }
        }
    }

    internal sealed class WorkspaceDisposals
    {
        private readonly HashSet<Task> _tasks = [];

        internal void Track(Task task)
        {
            lock (_tasks) _tasks.Add(task);
            _ = RemoveWhenCompleteAsync(task);
        }

        internal Task WaitAsync()
        {
            lock (_tasks) return Task.WhenAll(_tasks);
        }

        private async Task RemoveWhenCompleteAsync(Task task)
        {
            try { await task; }
            finally { lock (_tasks) _tasks.Remove(task); }
        }
    }

    private async Task RemoveDetachTaskWhenCompleteAsync(ExplorerWorkspaceView workspace, Task task)
    {
        try { await task; }
        finally { _workspaceDetachTasks.Remove(workspace); }
    }

    private void AttachFeatureAccessChanged()
    {
        var access = FeatureAccess.Current;
        if (ReferenceEquals(_subscribedFeatureAccess, access))
            return;
        DetachFeatureAccessChanged();
        if (access == null)
            return;
        access.Changed += OnFeatureAccessChanged;
        _subscribedFeatureAccess = access;
    }

    private void DetachFeatureAccessChanged()
    {
        if (_subscribedFeatureAccess == null)
            return;
        _subscribedFeatureAccess.Changed -= OnFeatureAccessChanged;
        _subscribedFeatureAccess = null;
    }

    private void OnFeatureAccessChanged() => Dispatcher.UIThread.Post(async () =>
    {
        if (_vm == null) return;
        _vm.RefreshSplitAccess();
        if (!FeatureAccess.CanUse(PremiumFeature.GlobalSearch) && IsGlobalSearchOpen) CloseGlobalSearch();
        if (!FeatureAccess.CanUse(PremiumFeature.Copilot) && !_copilotBusy && _copilotPanelView != null) _copilotPanelView.Panel.IsVisible = false;
        foreach (var tab in _vm.Tabs)
        {
            if (FeatureAccess.ForPath(tab.FileList.CurrentPath) is var feature && !FeatureAccess.CanUse(feature))
                tab.FileList.GoHome();
        }
        if (!IsActive || FeatureAccess.Current is not { } access
            || Services.Subscriptions.SubscriptionAccess.Current?.Snapshot.State == SubscriptionState.Checking) return;
        var notice = await Task.Run(access.TakeNotice);
        if (notice != null && IsVisible)
            AppToast.For(this).Show(new Avalonia.Controls.Notifications.Notification(
                Services.Impl.LocalizationText.Get("access.notice_title"), Services.Impl.LocalizationText.Get("access.notice." + notice),
                notice == TrialNotice.StorageError ? Avalonia.Controls.Notifications.NotificationType.Warning
                    : Avalonia.Controls.Notifications.NotificationType.Information, TimeSpan.FromSeconds(12)));
    });

    private void OpenGlobalSearch()
    {
        if (!FeatureAccess.TryUse(PremiumFeature.GlobalSearch)) return;
        if (_vm?.FileList == null || IsModalInteractionBlocked)
            return;

        ActiveWorkspace?.CloseTransientUi(null);
        _globalSearchDismissGhost?.Dispose();
        _globalSearchDismissGhost = null;
        GlobalSearchOverlay.IsVisible = true;
        NotifyInfoPanelPreviewOcclusionChanged();
        GlobalSearchOverlay.UpdateLayout();
        ViewMotion.AnimateEnter(GlobalSearchOverlay, fromOpacity: 0, durationMs: 150);
        ViewMotion.AnimateEnter(GlobalSearchPanel, fromY: -12, fromScale: 0.97, fromOpacity: 0, durationMs: 170);
        _changingGlobalSearchScope = true;
        try
        {
            GlobalSearchScopeCombo.SelectedIndex = GetGlobalSearchScopeIndex(_globalSearchScopeService.Scope);
        }
        finally
        {
            _changingGlobalSearchScope = false;
        }
        UpdateGlobalSearchCustomFolderButton();
        _globalSearchMemoryLease?.Dispose();
        _globalSearchMemoryLease = App.Services?.GetService<Services.Search.SearchMemoryCoordinator>()
            ?.AcquireSession(GetGlobalSearchPrewarmRoots(), prewarm: true);
        AttachGlobalSearchProgress();
        _globalQueryText = "";
        GlobalSearchBox.Text = string.Empty;
        _globalSearchView?.SetHighlightQuery(null);
        SetGlobalSearchSuggestions([]);
        GlobalSearchResults.IsVisible = false;
        _globalSearchView?.SetHasActiveResults(false);
        GlobalSearchEmptyHint.IsVisible = true;
        CloseGlobalSearchPreview();
        GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("范围：{0}", GetGlobalSearchScopeDisplay());
        UpdateGlobalSearchBackendBadge();
        if (OperatingSystem.IsWindows() && App.Services?.GetService<Services.Search.ISearchBackendStatusProvider>() is { } status)
            _ = RefreshGlobalSearchBadgeAsync(status);
        Dispatcher.UIThread.Post(() =>
        {
            if (!_shutdownStarted && IsGlobalSearchOpen) GlobalSearchBox.Focus();
        });
    }

    private void CloseGlobalSearch(bool animate = true)
    {
        _globalQueryVersion++;
        if (_globalSearchView == null)
        {
            _globalSearchCts?.Cancel();
            _globalSearchCts?.Dispose();
            _globalSearchCts = null;
            CloseGlobalSearchPreview();
            return;
        }
        var wasVisible = IsGlobalSearchOpen;
        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        _globalSearchCts = null;
        CloseGlobalSearchPreview();
        if (_globalSearchPreview != null)
        {
            GlobalSearchPreviewHost.Content = null;
            _globalSearchPreview.ReleaseDiagnosticLifetime();
            _globalSearchPreview = null;
        }
        if (wasVisible && animate)
        {
            _globalSearchDismissGhost?.Dispose();
            _globalSearchDismissGhost = ViewMotion.PlayDismissGhost(MainShellGrid, GlobalSearchPanel, toY: -10, toScale: 0.97, durationMs: 140);
        }
        GlobalSearchOverlay.IsVisible = false;
        NotifyInfoPanelPreviewOcclusionChanged();
        _globalSearchView?.SetHighlightQuery(null);
        _globalSearchView?.SetHasActiveResults(false);
        SetGlobalSearchSuggestions([]);
        _globalSearchMemoryLease?.Dispose();
        _globalSearchMemoryLease = null;
        DetachGlobalSearchProgress();
        if (wasVisible && animate) RequestFileListFocus();
    }

    private void OnGlobalSearchTextChanged(object? sender, TextChangedEventArgs e)
    {
        // Enter may already have started this query before the posted TextChanged event.
        if (!string.Equals(GlobalSearchBox.Text?.Trim() ?? "", _globalQueryText, StringComparison.Ordinal))
            _ = RefreshGlobalSearchAsync();
    }

    private Task RefreshGlobalSearchAsync()
        => _globalQueryTask = RunGlobalSearchAsync(++_globalQueryVersion);

    private async Task RunGlobalSearchAsync(long version)
    {
        if (_shutdownStarted || !IsGlobalSearchOpen || _vm?.FileList == null)
            return;

        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        _globalSearchCts = new CancellationTokenSource();
        var cancellationToken = _globalSearchCts.Token;
        var query = _globalQueryText = GlobalSearchBox.Text?.Trim() ?? string.Empty;

        if (query.Length == 0)
        {
            _globalSearchView?.SetHighlightQuery(null);
            CloseGlobalSearchPreview();
            SetGlobalSearchSuggestions([]);
            GlobalSearchResults.IsVisible = false;
            _globalSearchView?.SetHasActiveResults(false);
            GlobalSearchEmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("输入内容即可搜索已索引的本地文件、常用位置和最近位置");
            GlobalSearchEmptyHint.IsVisible = true;
            GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("范围：{0}", GetGlobalSearchScopeDisplay());
            UpdateGlobalSearchBackendBadge();
            return;
        }

        // Keep existing results visible while typing/debouncing to prevent layout reflow,
        // highlight rebuilds on dying rows, and preview teardown flicker on every keystroke.
        if (_globalSearchSuggestions.Count == 0)
        {
            GlobalSearchEmptyHint.Text = FormatGlobalSearchBusyHint();
            GlobalSearchEmptyHint.IsVisible = true;
            GlobalSearchResults.IsVisible = false;
        }
        if (App.Services?.GetService<Services.Search.MxiFileIndexStore>() is { IsBuildingAny: true } activeMxi)
        {
            var (_, scanned, _) = activeMxi.GetBuildProgress();
            GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("search.building.count", scanned.ToString("N0"));
        }

        try
        {
            // Fast providers (exact paths, commands) respond immediately with zero
            // debounce; only slow index queries wait a typing/IME composition debounce.
            await foreach (var suggestions in OmniboxService.GetSuggestionsProgressiveAsync(
                _vm.FileList, query, cancellationToken, TimeSpan.FromMilliseconds(180)))
            {
                if (cancellationToken.IsCancellationRequested || _shutdownStarted || !IsGlobalSearchOpen)
                    return;

                var nextItems = suggestions.Take(40).ToArray();
                if (version != _globalQueryVersion) return;
                _globalSearchView?.SetHighlightQuery(query);
                ReplaceGlobalSearchResults(nextItems);
                GlobalSearchEmptyHint.IsVisible = nextItems.Length == 0;
                if (nextItems.Length == 0)
                {
                    CloseGlobalSearchPreview();
                    GlobalSearchEmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("没有找到匹配项");
                }

                var indexingSuffix = IsActiveGlobalSearchIndexing()
                    ? " · " + MacExplorer.Services.Impl.LocalizationText.Get("search.indexing-updating")
                    : string.Empty;
                GlobalSearchResultCount.Text = nextItems.Length == 0
                    ? MacExplorer.Services.Impl.LocalizationText.Get("可换用更短的文件名或路径片段") + indexingSuffix
                    : MacExplorer.Services.Impl.LocalizationText.Get("找到 {0} 项（范围：{1}）", nextItems.Length, GetGlobalSearchScopeDisplay()) + indexingSuffix;
            }
        }
        catch (OperationCanceledException)
        {
            // A newer keystroke replaced this request.
        }
        catch
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                CloseGlobalSearchPreview();
                SetGlobalSearchSuggestions([]);
                GlobalSearchResults.IsVisible = false;
                GlobalSearchEmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("搜索暂时不可用");
                GlobalSearchEmptyHint.IsVisible = true;
                GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("请稍后重试");
            }
        }
    }

    private async Task RefreshGlobalSearchBadgeAsync(Services.Search.ISearchBackendStatusProvider status)
    {
        try { await Task.Run(() => status.Resolve()); }
        catch { return; }
        if (!_shutdownStarted && IsGlobalSearchOpen) UpdateGlobalSearchBackendBadge();
    }

    private void UpdateGlobalSearchBackendBadge()
    {
        if (_globalSearchView == null) return;
        var provider = App.Services?.GetService<MacExplorer.Services.Search.ISearchBackendStatusProvider>();
        var info = provider?.Current;
        if (info == null)
        {
            _globalSearchView.BackendBadge.IsVisible = false;
            return;
        }
        _globalSearchView.BackendBadge.IsVisible = true;
        _globalSearchView.BackendLabel.Text = info.IsFallback
            ? MacExplorer.Services.Impl.LocalizationText.Get("search.scope.backend_fallback", info.ShortLabel)
            : info.ShortLabel;
        var tip = info.FallbackReason ?? info.Detail ?? info.DisplayName;
        ToolTip.SetTip(_globalSearchView.BackendBadge, tip);
        var brushKey = info.Kind switch
        {
            MacExplorer.Services.Search.SearchBackendKind.Everything => "SuccessBrush",
            MacExplorer.Services.Search.SearchBackendKind.NtfsMftUsn => "SuccessBrush",
            MacExplorer.Services.Search.SearchBackendKind.BuiltInSqlite when info.IsFallback => "WarningBrush",
            _ => "TextMutedBrush"
        };
        if (this.TryFindResource(brushKey, ActualThemeVariant, out var res) && res is Avalonia.Media.IBrush brush)
            _globalSearchView.BackendDot.Background = brush;
    }

    private async void OnGlobalSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseGlobalSearch();
            return;
        }

        if (e.Key is Key.Down or Key.Up)
        {
            MoveGlobalSearchSelection(e.Key == Key.Down ? 1 : -1);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ExecuteGlobalSearchInputAsync();
        }
    }

    private async Task ExecuteGlobalSearchInputAsync()
    {
        if (_vm?.FileList == null)
            return;

        if (!string.Equals(GlobalSearchBox.Text?.Trim() ?? "", _globalQueryText, StringComparison.Ordinal))
            _ = RefreshGlobalSearchAsync();
        var version = _globalQueryVersion;
        if (_globalResultsVersion != version || _globalSearchSuggestions.Count == 0) await _globalQueryTask;
        if (version != _globalQueryVersion || !IsGlobalSearchOpen || _globalResultsVersion != version) return;
        var suggestion = GlobalSearchResults.SelectedItem as OmniboxSuggestion
                         ?? _globalSearchSuggestions.FirstOrDefault();
        if (suggestion != null)
        {
            await OpenGlobalSearchSuggestionAsync(suggestion);
            return;
        }

        var input = GlobalSearchBox.Text?.Trim() ?? string.Empty;
        if (!OmniboxService.IsNavigablePath(OmniboxService.NormalizePath(input)))
            return;

        CloseGlobalSearch();
        try
        {
            await OmniboxService.ExecuteInputAsync(_vm.FileList, input);
        }
        catch (Exception ex)
        {
            _vm.FileList.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("打开位置失败: {0}", ex.Message);
        }
    }

    private void MoveGlobalSearchSelection(int delta)
    {
        var count = _globalSearchSuggestions.Count;
        if (count == 0)
            return;

        var next = GlobalSearchResults.SelectedIndex < 0
            ? (delta > 0 ? 0 : count - 1)
            : (GlobalSearchResults.SelectedIndex + delta + count) % count;
        GlobalSearchResults.SelectedIndex = next;
        GlobalSearchResults.ScrollIntoView(_globalSearchSuggestions[next]);
    }

    private async void OnGlobalSearchScopeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_changingGlobalSearchScope)
            return;

        if (GlobalSearchScopeCombo.SelectedItem is not ComboBoxItem { Tag: string value }
            || !Enum.TryParse<GlobalSearchScope>(value, out var scope))
            return;

        if (scope == GlobalSearchScope.CustomFolders)
        {
            // The list is maintained in Settings → Locations. Only open the
            // picker for an older profile that has no locations yet; selecting
            // this scope should otherwise be immediate and predictable.
            if (_globalSearchScopeService.CustomFolders.Count == 0)
            {
                var selectedPaths = await PickGlobalSearchFoldersAsync("选择搜索文件夹");
                if (_shutdownStarted || _globalSearchView == null)
                    return;
                if (selectedPaths.Count == 0)
                {
                    RestoreGlobalSearchScopeSelection();
                    return;
                }

                _globalSearchScopeService.SetCustomFolders(selectedPaths);
                if (_globalSearchScopeService.CustomFolders.Count == 0)
                {
                    RestoreGlobalSearchScopeSelection();
                    return;
                }
            }
        }

        _globalSearchScopeService.Scope = scope;
        UpdateGlobalSearchCustomFolderButton();
        _ = RefreshGlobalSearchAsync();
    }

    private async void OnAddGlobalSearchFolder(object? sender, RoutedEventArgs e)
    {
        if (_globalSearchScopeService.Scope != GlobalSearchScope.CustomFolders)
            return;

        var selectedPaths = await PickGlobalSearchFoldersAsync("添加搜索文件夹");
        if (_shutdownStarted || _globalSearchView == null || selectedPaths.Count == 0)
            return;

        _globalSearchScopeService.SetCustomFolders(
            _globalSearchScopeService.CustomFolders.Concat(selectedPaths));
        UpdateGlobalSearchCustomFolderButton();
        _ = RefreshGlobalSearchAsync();
    }

    private async Task<IReadOnlyList<string>> PickGlobalSearchFoldersAsync(string title)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage == null)
            return [];

        var folders = await storage.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = true
        });

        return folders
            .Select(folder => folder.Path.LocalPath)
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void UpdateGlobalSearchCustomFolderButton()
    {
        GlobalSearchAddFolderButton.IsVisible =
            _globalSearchScopeService.Scope == GlobalSearchScope.CustomFolders;
    }

    private void RestoreGlobalSearchScopeSelection()
    {
        _changingGlobalSearchScope = true;
        try
        {
            GlobalSearchScopeCombo.SelectedIndex = GetGlobalSearchScopeIndex(_globalSearchScopeService.Scope);
        }
        finally
        {
            _changingGlobalSearchScope = false;
        }
    }

    private static int GetGlobalSearchScopeIndex(GlobalSearchScope scope) => scope switch
    {
        GlobalSearchScope.CurrentFolder => 0,
        GlobalSearchScope.CustomFolders => 2,
        _ => 1
    };

    private string GetGlobalSearchScopeDisplay() => _globalSearchScopeService.Scope switch
    {
        GlobalSearchScope.CurrentFolder => MacExplorer.Services.Impl.LocalizationText.Get("ui.661"),
        GlobalSearchScope.UserFolder => "用户文件夹",
        GlobalSearchScope.CustomFolders => _globalSearchScopeService.CustomFolders.Count == 1
            ? $"自定义：{Path.GetFileName(_globalSearchScopeService.CustomFolders[0].TrimEnd(Path.DirectorySeparatorChar))}"
            : $"自定义位置（{_globalSearchScopeService.CustomFolders.Count} 个）",
        _ => MacExplorer.Services.Impl.LocalizationText.Get(OperatingSystem.IsWindows() ? "ui.662.windows" : "ui.662")
    };

    private IReadOnlyList<string> GetGlobalSearchPrewarmRoots()
    {
        if (_vm?.FileList == null)
            return [];
        return _globalSearchScopeService.Scope switch
        {
            GlobalSearchScope.CurrentFolder => [_vm.FileList.CurrentPath],
            GlobalSearchScope.UserFolder => [_vm.FileList.HomeDirectory],
            GlobalSearchScope.CustomFolders => _globalSearchScopeService.CustomFolders,
            _ => App.Services?.GetService<Services.Search.ISearchBackendStatusProvider>()?.Current.Kind
                 is Services.Search.SearchBackendKind.Everything or Services.Search.SearchBackendKind.NtfsMftUsn
                ? [Path.GetPathRoot(_vm.FileList.CurrentPath) ?? Path.DirectorySeparatorChar.ToString()]
                : RuntimePaths.StartupIndexRoots
        };
    }

    private void AttachGlobalSearchProgress()
    {
        var store = App.Services?.GetService<Services.Search.MxiFileIndexStore>();
        if (store == null || ReferenceEquals(_observedMxiStore, store))
            return;
        DetachGlobalSearchProgress();
        _observedMxiStore = store;
        store.ProgressChanged += OnMxiBuildProgressChanged;
    }

    private void DetachGlobalSearchProgress()
    {
        if (_observedMxiStore == null) return;
        _observedMxiStore.ProgressChanged -= OnMxiBuildProgressChanged;
        _observedMxiStore = null;
    }

    private void OnMxiBuildProgressChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_shutdownStarted || !IsGlobalSearchOpen || _observedMxiStore == null)
                return;
            var (busy, scanned, currentPath) = _observedMxiStore.GetBuildProgress();
            if (busy <= 0)
                return;
            if (!GlobalSearchResults.IsVisible)
            {
                var folder = string.IsNullOrEmpty(currentPath)
                    ? string.Empty
                    : (Path.GetFileName(currentPath) is { Length: > 0 } name ? name : currentPath);
                GlobalSearchEmptyHint.Text = folder.Length > 0
                    ? MacExplorer.Services.Impl.LocalizationText.Get("search.building.hint_item", scanned.ToString("N0"), folder)
                    : MacExplorer.Services.Impl.LocalizationText.Get("search.building.hint", scanned.ToString("N0"));
                GlobalSearchEmptyHint.IsVisible = true;
            }
            GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("search.building.count", scanned.ToString("N0"));
        });
    }

    private string FormatGlobalSearchBusyHint()
    {
        var store = App.Services?.GetService<Services.Search.MxiFileIndexStore>();
        if (store is { IsBuildingAny: true })
        {
            var (_, scanned, currentPath) = store.GetBuildProgress();
            var folder = string.IsNullOrEmpty(currentPath)
                ? string.Empty
                : (Path.GetFileName(currentPath) is { Length: > 0 } name ? name : currentPath);
            return folder.Length > 0
                ? MacExplorer.Services.Impl.LocalizationText.Get("search.building.hint_item", scanned.ToString("N0"), folder)
                : MacExplorer.Services.Impl.LocalizationText.Get("search.building.hint", scanned.ToString("N0"));
        }
        return MacExplorer.Services.Impl.LocalizationText.Get("正在搜索…");
    }

    private bool IsActiveGlobalSearchIndexing()
    {
        if (App.Services?.GetService<Services.Search.MxiFileIndexStore>() is { IsBuildingAny: true })
            return true;
        if (!App.IsSearchIndexerInitialized)
            return false;
        var indexer = App.Services?.GetService<Services.Search.SearchIndexer>();
        if (indexer == null || _vm?.FileList == null)
            return false;

        IEnumerable<string> roots = _globalSearchScopeService.Scope switch
        {
            GlobalSearchScope.CurrentFolder => [_vm.FileList.CurrentPath],
            GlobalSearchScope.UserFolder => [_vm.FileList.HomeDirectory],
            GlobalSearchScope.CustomFolders => _globalSearchScopeService.CustomFolders,
            _ => [Path.GetPathRoot(_vm.FileList.CurrentPath) ?? Path.DirectorySeparatorChar.ToString()]
        };

        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
                continue;
            try
            {
                var resolved = RuntimePaths.ResolveSearchRoot(root);
                if (indexer.Observe(resolved).Status.IsBusy)
                    return true;
            }
            catch { }
        }
        return false;
    }

    internal void ReplaceGlobalSearchResults(IReadOnlyList<OmniboxSuggestion> items)
    {
        _globalResultsVersion = _globalQueryVersion;
        SetGlobalSearchSuggestions(items);
        GlobalSearchResults.IsVisible = items.Count > 0;
        _globalSearchView?.SetHasActiveResults(items.Count > 0);
        GlobalSearchEmptyHint.IsVisible = items.Count == 0;
        ScheduleGlobalSearchPreview(GlobalSearchResults.SelectedItem as OmniboxSuggestion);
    }

    private void SetGlobalSearchSuggestions(IReadOnlyList<OmniboxSuggestion> items)
    {
        _suppressGlobalSearchPreview = true;
        try
        {
            _globalSearchSuggestions = items;
            if (_globalSearchView != null)
            {
                GlobalSearchResults.ItemsSource = items;
                GlobalSearchResults.SelectedIndex = items.Count > 0 ? 0 : -1;
            }
        }
        finally
        {
            _suppressGlobalSearchPreview = false;
        }
    }

    private void OnGlobalSearchSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressGlobalSearchPreview || !ReferenceEquals(e.Source, GlobalSearchResults))
            return;
        ScheduleGlobalSearchPreview(GlobalSearchResults.SelectedItem as OmniboxSuggestion);
    }

    private void ScheduleGlobalSearchPreview(OmniboxSuggestion? suggestion)
    {
        _globalSearchPreviewCts?.Cancel();
        _globalSearchPreviewCts?.Dispose();
        _globalSearchPreviewCts = null;

        if (!GlobalSearchOverlay.IsVisible
            || suggestion == null || !IsCurrentGlobalResult(suggestion)
            || GetGlobalSearchPreviewEntry(suggestion) is not { } entry)
        {
            CloseGlobalSearchPreview();
            return;
        }

        if (string.Equals(_globalSearchPreviewPath, entry.FullPath, StringComparison.Ordinal))
            return;

        var cts = new CancellationTokenSource();
        _globalSearchPreviewCts = cts;
        _ = OpenGlobalSearchPreviewDebouncedAsync(entry, cts.Token);
    }

    private async Task OpenGlobalSearchPreviewDebouncedAsync(FileSystemEntry entry, CancellationToken token)
    {
        try
        {
            await Task.Delay(140, token);
            if (token.IsCancellationRequested || _shutdownStarted || !GlobalSearchOverlay.IsVisible)
                return;
            if (string.Equals(_globalSearchPreviewPath, entry.FullPath, StringComparison.Ordinal))
                return;

            _globalSearchPreviewPath = entry.FullPath;
            _globalSearchPreview ??= new SuperPreviewView(isCompactPreview: true);
            _globalSearchView?.UpdatePreviewHeader(entry);
            GlobalSearchPreviewHost.Content = _globalSearchPreview;
            ViewMotion.AnimateEnter(GlobalSearchPreviewHost, fromOpacity: 0.25, durationMs: 130);
            await _globalSearchPreview.OpenAsync(entry);
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer keystroke or selection change.
        }
    }

    private void OnOpenGlobalSearchFullPreview(object? sender, RoutedEventArgs e)
    {
        if (GlobalSearchResults.SelectedItem is not OmniboxSuggestion suggestion || !IsCurrentGlobalResult(suggestion)
            || GetGlobalSearchPreviewEntry(suggestion) is not { } entry)
            return;

        CloseGlobalSearch();
        _ = OpenSuperPreviewAsync(entry);
    }

    private static FileSystemEntry? GetGlobalSearchPreviewEntry(OmniboxSuggestion suggestion)
    {
        if (suggestion.Entry is { IsVirtual: false } entry)
            return entry;
        if (suggestion.Kind is not (OmniboxSuggestionKind.Path or OmniboxSuggestionKind.RecentDirectory))
            return null;

        var path = OmniboxService.NormalizePath(suggestion.Value);
        var isDirectory = Directory.Exists(path);
        if (!isDirectory && !File.Exists(path))
            return null;
        return new FileSystemEntry
        {
            FullPath = path,
            Name = suggestion.Title,
            IsDirectory = isDirectory,
            Extension = Path.GetExtension(path)
        };
    }

    private void CloseGlobalSearchPreview()
    {
        _globalSearchPreviewCts?.Cancel();
        _globalSearchPreviewCts?.Dispose();
        _globalSearchPreviewCts = null;
        _globalSearchPreviewPath = null;
        _globalSearchView?.UpdatePreviewHeader(null);
        _globalSearchPreview?.Close();
    }

    private async void OnLocateGlobalSearchResult(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.DataContext is not OmniboxSuggestion { CanLocate: true } suggestion || !IsCurrentGlobalResult(suggestion)
            || _vm?.FileList == null)
            return;

        CloseGlobalSearch();
        try
        {
            if (suggestion.Entry is { IsVirtual: false } entry)
                await _vm.FileList.RevealFileAsync(entry);
            else
                await OmniboxService.ExecuteInputAsync(_vm.FileList, suggestion.Value);
        }
        catch (Exception ex)
        {
            _vm.FileList.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("定位文件失败: {0}", ex.Message);
        }
    }

    private async void OnGlobalSearchResultDoubleTapped(object? sender, TappedEventArgs e)
    {
        if ((sender as Control)?.DataContext is OmniboxSuggestion suggestion)
        {
            e.Handled = true;
            await OpenGlobalSearchSuggestionAsync(suggestion);
        }
    }

    private async Task OpenGlobalSearchSuggestionAsync(OmniboxSuggestion suggestion)
    {
        if (_vm?.FileList == null || !IsCurrentGlobalResult(suggestion))
            return;

        CloseGlobalSearch();
        // Search results represent concrete files/folders. Open them through
        // the same command used by the file list so PDFs and other documents
        // are handed to the platform launcher instead of merely being revealed.
        try
        {
            if (suggestion.Entry != null)
            {
                await _vm.FileList.OpenEntryAsync(suggestion.Entry);
                return;
            }

            await OmniboxService.ExecuteAsync(_vm.FileList, suggestion);
        }
        catch (Exception ex)
        {
            _vm.FileList.StatusText = MacExplorer.Services.Impl.LocalizationText.Get("打开文件失败: {0}", ex.Message);
        }
    }

    private void CloseGlobalSearchFromBackdrop(object? sender, PointerPressedEventArgs e)
    {
        if (!IsInsideVisual(e.Source as Visual, GlobalSearchPanel))
        {
            e.Handled = true;
            CloseGlobalSearch();
        }
    }

    public void OpenSettings()
    {
        _ = OpenSettingsAsync();
    }

    internal void ShowUpdateAvailableToast(VersionInfo version)
    {
        ApplyAvailableUpdate(version);
        _notifications = MacExplorer.Controls.AppToast.For(this);
        _notifications.Show(new Notification(
            MacExplorer.Services.Impl.LocalizationText.Get("发现新版本 {0}", version.Version),
            MacExplorer.Services.Impl.LocalizationText.Get("updates.available_tip"),
            NotificationType.Information, TimeSpan.FromSeconds(15),
            onClick: () => _ = OpenSettingsAsync(version)));
    }

    private void OnAvailableUpdateChanged(VersionInfo? version)
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyAvailableUpdate(version);
        else
            Dispatcher.UIThread.Post(() => ApplyAvailableUpdate(version), DispatcherPriority.Background);
    }

    private void OnUpdateBadgeLanguageChanged()
    {
        if (Dispatcher.UIThread.CheckAccess())
            ApplyAvailableUpdate(_availableUpdateVersion);
        else
            Dispatcher.UIThread.Post(() => ApplyAvailableUpdate(_availableUpdateVersion), DispatcherPriority.Background);
    }

    internal void ApplyAvailableUpdate(VersionInfo? version)
    {
        _availableUpdateVersion = version;
        var hasUpdate = version != null && !string.IsNullOrWhiteSpace(version.Version);
        UpdateAvailableButton.IsVisible = hasUpdate;
        if (_verticalTabBarControl is { } verticalBar)
            SyncUpdateBadgeToVerticalTabBar(verticalBar, version);
        if (!hasUpdate)
            return;

        var label = MacExplorer.Services.Impl.LocalizationText.Get("updates.badge_button");
        var tip = MacExplorer.Services.Impl.LocalizationText.Get("updates.badge_tooltip", version!.Version);
        UpdateAvailableButtonText.Text = label;
        ToolTip.SetTip(UpdateAvailableButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(UpdateAvailableButton, tip);
    }

    private static void SyncUpdateBadgeToVerticalTabBar(VerticalTabBar verticalBar, VersionInfo? version)
    {
        var hasUpdate = version != null && !string.IsNullOrWhiteSpace(version.Version);
        verticalBar.UpdateAvailableButton.IsVisible = hasUpdate;
        if (!hasUpdate)
            return;

        var tip = MacExplorer.Services.Impl.LocalizationText.Get("updates.badge_tooltip", version!.Version);
        ToolTip.SetTip(verticalBar.UpdateAvailableButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(verticalBar.UpdateAvailableButton, tip);
    }

    private void OnUpdateAvailableClicked(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OpenAvailableUpdate();
    }

    private void OpenAvailableUpdate()
    {
        if (_availableUpdateVersion != null)
            _ = OpenSettingsAsync(_availableUpdateVersion);
        else
            _ = OpenSettingsAsync(showAbout: true);
    }

    internal void ShowStorageOptimizationToast(MacExplorer.Services.Impl.DatabaseStorageStatus status)
    {
        _notifications = MacExplorer.Controls.AppToast.For(this);
        var reclaimable = MacExplorer.Services.Impl.FileListStatusFormatter.FormatBytes(status.FreeBytes);
        _notifications.Show(new Notification(
            MacExplorer.Services.Impl.LocalizationText.Get("storage.optimize.toast_title", reclaimable),
            MacExplorer.Services.Impl.LocalizationText.Get("storage.optimize.toast_body"),
            NotificationType.Information, TimeSpan.FromSeconds(15),
            onClick: () => _ = OpenStorageOptimizationAsync(status)));
    }

    private async Task OpenStorageOptimizationAsync(MacExplorer.Services.Impl.DatabaseStorageStatus? initialStatus = null)
    {
        if (_storageOptimizationDialog?.IsVisible == true)
        {
            _storageOptimizationDialog.Activate();
            return;
        }
        var dialog = new DatabaseOptimizationDialog(initialStatus: initialStatus);
        _storageOptimizationDialog = dialog;
        dialog.Closed += (_, _) =>
        {
            if (ReferenceEquals(_storageOptimizationDialog, dialog))
                _storageOptimizationDialog = null;
        };
        using var modalBlock = BlockModalParentInteraction();
        try
        {
            await dialog.ShowDialog(this);
        }
        finally
        {
            if (ReferenceEquals(_storageOptimizationDialog, dialog))
                _storageOptimizationDialog = null;
        }
    }

    internal void ShowAbout() => _ = OpenSettingsAsync(showAbout: true);

    internal Task OpenSettingsPageAsync(string pageKey) => OpenSettingsAsync(targetPageKey: pageKey);

    internal async Task OpenSettingsAsync(
        VersionInfo? availableVersion = null,
        bool showAbout = false,
        string? targetPageKey = null,
        string? pluginSubTab = null,
        string? marketKeyword = null)
    {
        if (_vm == null) return;
        var targetPage = targetPageKey ?? (showAbout || availableVersion != null ? "about" : null);
        var group = _vm.SelectedTab?.Group;
        var existing = _vm.Tabs.FirstOrDefault(tab => tab.Group == group && tab.FileList.IsSettingsPage)
            ?? _vm.Tabs.FirstOrDefault(tab => tab.FileList.IsSettingsPage);
        ExplorerTabViewModel? settingsTab;
        if (existing != null)
        {
            if (existing.Group is { IsCollapsed: true } existingGroup)
                existingGroup.IsCollapsed = false;
            _vm.SelectedTab = existing;
            settingsTab = existing;
        }
        else
        {
            settingsTab = await AddTabAsync(directoryPath: VirtualPath.Settings, group: group);
        }

        if (settingsTab != null && (targetPage != null || availableVersion != null || !string.IsNullOrWhiteSpace(marketKeyword)))
            settingsTab.FileList.RequestSettingsTarget(targetPage, availableVersion, pluginSubTab, marketKeyword);
    }

    internal async Task OpenPluginSurfaceTabAsync(
        string pluginId,
        string surfaceId = "main",
        PendingPluginSurfaceLaunch? launch = null)
    {
        if (_vm == null)
        {
            if (launch?.ExistingSession is { } abandoned)
                await abandoned.DisposeAsync();
            return;
        }
        var route = VirtualPath.BuildPluginPath(pluginId, surfaceId);
        var group = _vm.SelectedTab?.Group;
        var existing = _vm.Tabs.FirstOrDefault(tab => tab.Group == group && string.Equals(tab.FileList.CurrentPath, route, StringComparison.Ordinal))
            ?? _vm.Tabs.FirstOrDefault(tab => string.Equals(tab.FileList.CurrentPath, route, StringComparison.Ordinal));
        if (existing != null)
        {
            if (existing.Group is { IsCollapsed: true } existingGroup)
                existingGroup.IsCollapsed = false;
            var wasSelected = ReferenceEquals(_vm.SelectedTab, existing);
            if (launch != null)
            {
                try
                {
                    if (wasSelected)
                    {
                        existing.FileList.ApplyPendingPluginSurfaceLaunch(launch);
                    }
                    else
                    {
                        existing.FileList.StagePendingPluginSurfaceLaunch(launch);
                        _vm.SelectedTab = existing;
                    }
                }
                catch
                {
                    if (launch.ExistingSession is { } failedSession)
                        await failedSession.DisposeAsync();
                    throw;
                }
            }
            else if (!wasSelected)
            {
                _vm.SelectedTab = existing;
            }
        }
        else
        {
            await AddTabAsync(directoryPath: route, group: group, pluginLaunch: launch);
        }
    }
}
