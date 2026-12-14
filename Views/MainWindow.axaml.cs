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
using Avalonia.Input;
using Avalonia.Interactivity;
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
    private readonly Dictionary<ExplorerTabViewModel, ExplorerWorkspaceView> _workspaceViews = [];
    private readonly Dictionary<ExplorerWorkspaceView, Task> _workspaceDetachTasks = [];
    private readonly LinkedList<ExplorerTabViewModel> _workspaceRecency = [];
    private const int BackgroundWorkspaceLimit = 3;
    private readonly LivePreviewCoordinator _livePreviewCoordinator;
    private readonly IDragDropBridge _dragDropBridge;
    private readonly IBackgroundTaskManager _taskManager;
    private readonly ILocalizationService? _taskLocalization;
    private readonly IGlobalSearchScopeService _globalSearchScopeService;
    private bool _changingGlobalSearchScope;
    private bool _dialogSyncRunning;
    private readonly Queue<FileListViewModel> _pendingDialogSources = new();
    private long _fileListFocusRequest;
    private bool _restoreFileListOnActivation;
    private bool _initialized;
    private int _modalBlockDepth;
    private IServiceScope? _scope;

    // Global quick-search state. The backing providers query the app-wide file index
    // and never start a new recursive scan while the user is typing.
    private readonly ObservableCollection<OmniboxSuggestion> _globalSearchSuggestions = [];
    private CancellationTokenSource? _globalSearchCts;
    private SuperPreviewView? _globalSearchPreview;
    private IDisposable? _globalSearchDismissGhost;

    // Task overlay panel opens only on an explicit user action.
    private bool _isTaskPanelAnimating;
    private TaskPanelMotion? _taskPanelMotion;
    private ExplorerWorkspaceView? _taskPanelAnchorWorkspace;
    private const double TaskPanelMaxWidth = 360;
    private static readonly TaskProgressSummary EmptyTaskSummary = TaskProgressSummary.FromTasks([]);

    internal AppButton? StatusTaskButton => ResolveTaskHostWorkspace()?.StatusTaskButton;
    internal AnimatedProgressBar? StatusTaskProgressBar => ResolveTaskHostWorkspace()?.StatusTaskProgressBar;

    private long _paneLayoutGeneration;
    private bool _shutdownStarted;
    private bool _shutdownCompleted;
    private FeatureAccessService? _subscribedFeatureAccess;
    private Services.Impl.AppUpdateMonitor? _updateMonitor;
    private VersionInfo? _availableUpdateVersion;

    private ExplorerWorkspaceView? ActiveWorkspace
        => _vm?.SelectedTab != null && _workspaceViews.TryGetValue(_vm.SelectedTab, out var workspace)
            ? workspace
            : null;

    public string? InitialNavigationPath { get; init; }
    internal bool RestoreFolderTabsOnOpen { get; init; }
    internal FolderTabSession? InitialFolderTabSession { get; init; }
    internal bool IsClosingForSession { get; private set; }

    internal TabGroupStripMotion TabGroupMotion => _tabInteraction.GroupMotion;

    public MainWindow()
    {
        InitializeComponent();
        if (App.Services.GetService<Services.Impl.BackgroundThemeService>() is { } backgroundTheme)
            _ = new WindowBackgroundTheme(this, backgroundTheme);
        WindowDecorationProperties.SetElementRole(TitleBarDragArea,
            OperatingSystem.IsMacOS() ? WindowDecorationsElementRole.User : WindowDecorationsElementRole.TitleBar);
        TabSurface.TabStrip = TabList;
        _tabInteraction = new TabStripInteraction(TabList, TabStripAvailableArea, TabStripContent, NewTabButton, TabSurface,
            () => _vm != null && !IsModalInteractionBlocked && !_shutdownStarted && !GlobalSearchOverlay.IsVisible,
            (item, anchor, after, ungroup) => _vm?.MoveStripItem(item, anchor, after, ungroup), ShowTabContextMenu,
            group => _vm?.ToggleGroup(group), ShowGroupContextMenu);
        InitializeVerticalTabBar();
        Deactivated += (_, _) =>
        {
            _tabInteraction.FinishGroupMotion();
            _tabInteraction.Cancel();
            _verticalTabInteraction.Cancel();
            VerticalTabBarControl.ForceCollapseHover();
        };
        Closed += (_, _) => { _tabContextMenu?.Close(); _tabInteraction.Dispose(); DisposeVerticalTabBar(); };
        _dragDropBridge = App.Services.GetRequiredService<IDragDropBridge>();
        _taskManager = App.Services.GetRequiredService<IBackgroundTaskManager>();
        _taskPanelMotion = new TaskPanelMotion(TaskOverlayPanel, TaskPanelMotionHost);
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
            CopilotPanel.MaxWidth = Math.Max(0, e.NewSize.Width - CopilotPanel.Margin.Left - CopilotPanel.Margin.Right);
            CopilotPanel.MaxHeight = Math.Max(0, e.NewSize.Height - CopilotPanel.Margin.Top - CopilotPanel.Margin.Bottom);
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
        _updateMonitor = App.Services.GetService<Services.Impl.AppUpdateMonitor>();
        if (_updateMonitor != null)
            _updateMonitor.AvailableUpdateChanged += OnAvailableUpdateChanged;
        ApplyAvailableUpdate(_updateMonitor?.AvailableUpdate);
        _taskHistory = App.Services.GetService<IFileOperationHistoryService>();
        if (_taskHistory != null) _taskHistory.HistoryChanged += OnTasksChanged;
        App.Services.GetRequiredService<ISettingsService>().SettingChanged += OnCopilotSettingChanged;
        ApplyCopilotEnabled();
        ApplyAppearanceSettings();
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);

        SuperPreviewControl.RequestClose += OnSuperPreviewClosed;
        CopilotPanel.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty && !CopilotPanel.IsVisible) RequestFileListFocus();
        };
        Activated += (_, _) =>
        {
            if (_restoreFileListOnActivation || FocusManager?.GetFocusedElement() is not Control { IsEffectivelyVisible: true } focused
                || ReferenceEquals(focused, this))
                RequestFileListFocus();
        };
        PositionChanged += (_, _) => ActiveWorkspace?.CloseTransientUi(null);
        Deactivated += (_, _) =>
        {
            ActiveWorkspace?.CloseTransientUi(null);
            PaneLayoutPopup.IsOpen = false;
        };
        GlobalSearchResults.ItemsSource = _globalSearchSuggestions;
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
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
            if (!IsInsideVisual(sourceVisual, PaneLayoutPopup.Child as Visual)
                && !IsInsideVisual(sourceVisual, VerticalTabBarControl.PaneLayoutButton))
                PaneLayoutPopup.IsOpen = false;

            if (!_isVerticalTabsPinned && VerticalTabBarControl.IsHoverExpanded
                && !IsInsideVisual(sourceVisual, VerticalTabBarControl)
                && !IsInsideVisual(sourceVisual, PaneLayoutPopup.Child as Visual))
                VerticalTabBarControl.ForceCollapseHover();
        }
        else
        {
            // Keep the layout picker open during native title-bar dragging. Popup light-dismiss
            // closes on window movement, so dismiss outside clicks in the window instead.
            var isTitleBarPress = e.GetPosition(this).Y < (RootLayout.TranslatePoint(default, this)?.Y ?? 0);
            if (IsInsideVisual(sourceVisual, TabScrollViewer)
                || (!isTitleBarPress && !IsInsideVisual(sourceVisual, PaneLayoutPopup.Child as Visual)))
                PaneLayoutPopup.IsOpen = false;
        }
        ClearTextInputFocusFromPointerSource(e.Source);
    }

    private void OnTitleBarBlankPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!OperatingSystem.IsMacOS() || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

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

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (IsUpgradeOpen) return;
        if (e.Key == Key.Escape && (_tabInteraction.IsPointerDown || _verticalTabInteraction.IsPointerDown))
        {
            _tabInteraction.Cancel();
            _verticalTabInteraction.Cancel();
            e.Handled = true;
            return;
        }

        if (e.Handled || Shortcuts.IsRecording) return;
        var isGlobalSearchCloseShortcut = GlobalSearchOverlay.IsVisible && Shortcuts.Matches(ShortcutIds.GlobalSearch, e);
        if (!isGlobalSearchCloseShortcut && IsInsideTextInput(e.Source as Visual)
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

        if (CopilotPanel.IsVisible && IsInsideVisual(e.Source as Visual, CopilotInput))
        {
            CopilotInputKeyDown(sender, e);
            if (e.Handled) return;
        }

        if (e.Key == Key.Escape && PaneLayoutPopup.IsOpen)
        {
            PaneLayoutPopup.IsOpen = false;
            RequestFileListFocus();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape && SuperPreviewControl.IsVisible)
        {
            e.Handled = true;
            if (!SuperPreviewControl.TryCloseMindMapSheetPicker())
                SuperPreviewControl.Close();
            return;
        }

        if (GlobalSearchOverlay.IsVisible)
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

        // Space opens the in-window super preview for the active pane. The
        // preview owns the rest of the keyboard interaction until it closes,
        // so normal file commands cannot leak through the overlay.
        if (SuperPreviewControl.IsVisible)
            return;

        if (ActiveWorkspace?.HasOpenToolbarPopup == true)
            return;

        // A Markdown preview can also have focus inside the gallery.
        if (MarkdownPreviewView.OwnsCopyGesture(e))
            return;

        if (e.Key == Key.Space
            && e.KeyModifiers == KeyModifiers.None
            && !IsInsideTextInput(e.Source as Visual)
            && ActiveWorkspace?.FileListView.IsVisible == true
            && _vm?.FileList.SelectedEntries.Count == 1)
        {
            e.Handled = true;
            _ = OpenSuperPreviewAsync(_vm.FileList.SelectedEntries[0]);
            return;
        }

        if (Shortcuts.Matches(ShortcutIds.PageSearch, e))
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

        if (e.Key == Key.Escape && (_taskPanelMotion?.TargetOpen ?? TaskOverlayPanel.IsVisible))
        {
            e.Handled = true;
            _ = SlideTaskPanelAsync(show: false);
            return;
        }

        // Conventional shortcuts for global quick search.
        if (Shortcuts.Matches(ShortcutIds.GlobalSearch, e))
        {
            e.Handled = true;
            OpenGlobalSearch();
            return;
        }

        // Finder/browser tab shortcuts. Handle these before the file list so
        // ⌘W closes the current tab instead of the whole window when possible.
        if (Shortcuts.Matches(ShortcutIds.NewTab, e))
        {
            e.Handled = true;
            _ = AddTabAsync();
            return;
        }

        if (Shortcuts.Matches(ShortcutIds.CloseTab, e) && _vm?.SelectedTab != null)
        {
            e.Handled = true;
            if (_vm.Tabs.Count == 1)
                Close();
            else
                _ = CloseTabCoreAsync(_vm.SelectedTab);
            return;
        }

        if (_vm != null && (Shortcuts.Matches(ShortcutIds.NextTab, e) || Shortcuts.Matches(ShortcutIds.PreviousTab, e)))
        {
            e.Handled = true;
            _vm.SelectRelativeTab(Shortcuts.Matches(ShortcutIds.PreviousTab, e) ? -1 : 1);
            return;
        }

        // ⌘Z: undo last file operation
        if (!IsInsideTextInput(e.Source as Visual) && Shortcuts.Matches(ShortcutIds.Undo, e))
        {
            e.Handled = true;
            _ = UndoLastOperationAsync();
            return;
        }

        if (Shortcuts.Matches(ShortcutIds.PathInput, e))
        {
            e.Handled = true;
            ActiveWorkspace?.FocusPathInput();
            return;
        }

        if (Shortcuts.Matches(ShortcutIds.GitWorkspace, e))
        {
            e.Handled = true;
            _ = ActiveWorkspace?.OpenGitWorkspaceAsync();
            return;
        }

        ActiveWorkspace?.TryHandleFileShortcut(e);
    }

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
        if (_shutdownStarted || source != null && !ReferenceEquals(source, ActiveWorkspace?.FileListView))
            return;
        var request = ++_fileListFocusRequest;
        var previousFocus = FocusManager?.GetFocusedElement();
        Dispatcher.UIThread.Post(() =>
        {
            if (request != _fileListFocusRequest || _shutdownStarted)
                return;
            if (IsModalInteractionBlocked || IsUpgradeOpen || IsMarkdownEditorOpen || SuperPreviewControl.IsVisible
                || GlobalSearchOverlay.IsVisible || PaneLayoutPopup.IsOpen || _homeFolderTransition != null)
                return;
            var list = ActiveWorkspace?.FileListView;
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
            PaneLayoutPopup.IsOpen = false;
            VerticalTabBarControl.ForceCollapseHover();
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
            await _vm.FileList.RevealFileAsync(new FileSystemEntry
            {
                FullPath = Path.GetFullPath(path),
                Name = Path.GetFileName(path)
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
            DeactivateFileList();
        }

        if (DataContext is MainWindowViewModel vm)
        {
            _vm = vm;
            vm.PropertyChanged += OnMainWindowViewModelPropertyChanged;
            vm.VisiblePanes.CollectionChanged += OnVisiblePanesChanged;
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
        else if (e.PropertyName is nameof(MainWindowViewModel.PaneLayout)
                 or nameof(MainWindowViewModel.PaneCount)
                 or nameof(MainWindowViewModel.IsMultiPane))
            SchedulePaneLayoutRebuild();
        else if (e.PropertyName is nameof(MainWindowViewModel.SelectedTab)
                 or nameof(MainWindowViewModel.ActivePaneSlotIndex))
        {
            if (e.PropertyName == nameof(MainWindowViewModel.SelectedTab))
            {
                MemoryDiagnostics.Operation(DiagnosticAction.TabSelected, DiagnosticId, _vm.SelectedTab?.DiagnosticId ?? 0);
                var focused = FocusManager?.GetFocusedElement() as Visual;
                if (!IsInsideTextInput(focused) || !IsInsideVisual(focused, ActiveWorkspace))
                    RequestFileListFocus();
            }
            CloseHomeFolderImmediately();
            TouchSelectedWorkspace();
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
        if (sender is FileListViewModel vm
            && e.PropertyName is nameof(FileListViewModel.IsDeleteConfirmDialogVisible)
                or nameof(FileListViewModel.IsTagDeleteConfirmDialogVisible)
                or nameof(FileListViewModel.IsCompressDialogVisible))
        {
            Dispatcher.UIThread.Post(() => QueuePendingDialogs(vm));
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
        if (!TaskOverlayPanel.IsVisible)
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
        ApplyAppearanceSettings();
        if (_initialized || _vm == null) return;
        _initialized = true;

        if (_preparedFolderTabs is { } folderTabs)
        {
            var windows = _initialFolderWindows;
            _preparedFolderTabs = null;
            _initialFolderWindows = null;
            await WaitForInitialFrameAsync();
            if (_shutdownStarted) return;
            var restore = LoadRestoredFolderTabsAsync(folderTabs);
            if (windows != null) App.ShowRestoredFolderWindows(windows);
            await restore;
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
            if (File.Exists(path))
                await NavigateToPathAsync(path);
            else
                await _vm.FileList.NavigateToAsync(path);
        }
        SchedulePaneLayoutRebuild();
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        if (_vm == null) return;
        App.RecordActiveMainWindow(this);
        _dragDropBridge.SetActive(_vm.FileList);
        _ = ActivateSelectedWorkspaceAsync();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownCompleted)
            return;

        e.Cancel = true;
        if (_shutdownStarted)
            return;
        _shutdownStarted = true;
        // Ask before entering the existing shutdown finally block, which always closes the window.
        if (!await CloseMarkdownEditorForShutdownAsync())
        {
            _shutdownStarted = false;
            return;
        }
        try
        {
            IsClosingForSession = true;
            App.SaveLastWindowFolderTabs(this);
            StopRestoringFolderTabs();
            await CloseCopilotAsync();
            await ShutdownWorkspaceStateAsync();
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

    private async Task ShutdownWorkspaceStateAsync()
    {
        if (_vm != null)
        {
            _vm.PropertyChanged -= OnMainWindowViewModelPropertyChanged;
            _vm.VisiblePanes.CollectionChanged -= OnVisiblePanesChanged;
        }

        try
        {
            foreach (var tab in _workspaceViews.Keys.ToArray())
            {
                try
                {
                    await DetachWorkspaceAsync(tab, "window-closing");
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"Failed to detach workspace while closing: {ex}");
                }
            }

            await Task.WhenAll(_workspaceDetachTasks.Values.ToArray());

            try
            {
                await _livePreviewCoordinator.DisposeAsync();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Failed to dispose live preview coordinator: {ex}");
            }
        }
        finally
        {
            DeactivateFileList();
            foreach (var tab in _vm?.Tabs ?? [])
                tab.Dispose();
            foreach (var scope in _tabScopes.Values)
                scope?.Dispose();
            _tabScopes.Clear();
            _scope?.Dispose();
            _scope = null;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        App.Services.GetRequiredService<ISettingsService>().SettingChanged -= OnCopilotSettingChanged;
        _copilot?.Dispose();
        _copilot = null;
        CloseHomeFolderImmediately();
        if (Application.Current != null)
            Application.Current.ActualThemeVariantChanged -= OnActualThemeVariantChanged;
        _taskPanelMotion?.Dispose();
        _taskPanelMotion = null;
        _taskRefreshTimer?.Dispose();
        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        _globalSearchCts = null;
        _globalSearchDismissGhost?.Dispose();
        _globalSearchDismissGhost = null;
        _copilotWidthAnim?.Dispose();
        _copilotWidthAnim = null;
        _copilotDismissGhost?.Dispose();
        _copilotDismissGhost = null;
        CloseGlobalSearchPreview();
        _globalSearchPreview?.ReleaseDiagnosticLifetime();
        _globalSearchPreview = null;
        GlobalSearchPreviewHost.Content = null;
        DisposeMarkdownEditor();
        SuperPreviewControl.Close();
        SuperPreviewControl.RequestClose -= OnSuperPreviewClosed;
        ClearSuperPreviewContext();
        SuperPreviewControl.ReleaseDiagnosticLifetime();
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
    }

    private void OnActualThemeVariantChanged(object? sender, EventArgs e) => ApplyAppearanceSettings();

    internal Task OpenSuperPreviewForEntryAsync(FileSystemEntry entry) => OpenSuperPreviewAsync(entry);

    private async Task OpenSuperPreviewAsync(FileSystemEntry entry)
    {
        if (IsMarkdownEditorOpen || SuperPreviewControl.IsVisible)
            return;

        var fileList = _vm?.FileList;
        if (fileList != null)
        {
            SuperPreviewControl.PasswordPrompt = fileList.RequestArchivePasswordAsync;
            SuperPreviewControl.ExtractToNamedFolder = fileList.ExtractToNamedFolder;
            SuperPreviewControl.AttachFileListContext(fileList);
        }
        await SuperPreviewControl.OpenAsync(entry, fileList?.GetSelectableEntries());
    }

    private void OnSuperPreviewClosed(object? sender, EventArgs e)
    {
        if (SuperPreviewControl.IsVisible)
            return;
        ClearSuperPreviewContext();
        RequestFileListFocus();
    }

    private void ClearSuperPreviewContext()
    {
        SuperPreviewControl.PasswordPrompt = null;
        SuperPreviewControl.ExtractToNamedFolder = null;
        SuperPreviewControl.AttachFileListContext(null);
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
        if (TaskOverlayPanel.IsVisible && !_isTaskPanelAnimating)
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

        foreach (var workspace in _workspaceViews.Values)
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
        foreach (var workspace in _workspaceViews.Values)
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
        var visibleWorkspaces = new List<ExplorerWorkspaceView>(_workspaceViews.Count);
        foreach (var workspace in _workspaceViews.Values)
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

        var panelOpen = _taskPanelMotion?.TargetOpen ?? TaskOverlayPanel.IsVisible;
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

        foreach (var workspace in _workspaceViews.Values)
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
        var isOpen = _taskPanelMotion?.TargetOpen ?? TaskOverlayPanel.IsVisible;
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
        if (!(_taskPanelMotion?.TargetOpen ?? TaskOverlayPanel.IsVisible)) return;
        _ = SlideTaskPanelAsync(show: false);
    }

    private async Task SlideTaskPanelAsync(bool show)
    {
        if (_shutdownStarted || _taskPanelMotion == null) return;
        _isTaskPanelAnimating = true;
        try
        {
            var transition = _taskPanelMotion.TransitionAsync(show, () =>
            {
                UpdateTaskPanelWidth();
                RebuildTaskPanelItems(_taskManager.PanelTasks);
            });
            UpdateTaskButton();
            await transition;
        }
        finally
        {
            _isTaskPanelAnimating = _taskPanelMotion?.IsAnimating == true;
            if (!_isTaskPanelAnimating && !_shutdownStarted)
            {
                UpdateTaskButton();
                if (TaskOverlayPanel.IsVisible)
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
            _fileTaskPresenter = new FileTaskPanelPresenter(_taskManager, _taskHistory, async path =>
            {
                if (_vm == null) return;
                if (TaskOverlayPanel.IsVisible) await SlideTaskPanelAsync(show: false);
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
        TaskOverlayPanel.Width = Math.Min(TaskPanelMaxWidth, Math.Max(280, Bounds.Width - 32));
        UpdateTaskPanelPlacement();
    }

    private void UpdateTaskPanelPlacement()
    {
        var defaultMargin = new Thickness(0, 0, 6, 34);
        if (_vm?.IsMultiPane != true)
        {
            TaskOverlayPanel.Margin = defaultMargin;
            return;
        }

        var anchor = _taskPanelAnchorWorkspace is { IsVisible: true, IsDetaching: false } preferred
            && preferred.StatusTaskButton.IsVisible
            ? preferred
            : ResolveTaskHostWorkspace();
        if (anchor == null || TaskOverlayPanel.Parent is not Control container
            || container.Bounds.Width <= 0 || container.Bounds.Height <= 0)
        {
            TaskOverlayPanel.Margin = defaultMargin;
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
            TaskOverlayPanel.Margin = defaultMargin;
            return;
        }

        var panelWidth = double.IsNaN(TaskOverlayPanel.Width) ? TaskPanelMaxWidth : TaskOverlayPanel.Width;
        var maxRight = Math.Max(6, container.Bounds.Width - panelWidth - 6);
        var right = Math.Clamp(container.Bounds.Width - position.X - 10, 6, maxRight);
        var maxBottom = Math.Max(34, container.Bounds.Height - 120);
        var bottom = Math.Clamp(container.Bounds.Height - position.Y - 4, 34, maxBottom);
        TaskOverlayPanel.Margin = new Thickness(0, 0, right, bottom);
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
            !IsModalInteractionBlocked && !_shutdownStarted && !GlobalSearchOverlay.IsVisible);

    private void OnTabFileDrop(object? sender, DragEventArgs e)
        => FileTabDragNavigation.Drop(e);

    private async void AddTab(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        await ExecuteWindowCapabilityAsync("ui.new-tab", "{}");
    }

    private async Task<ExplorerTabViewModel?> AddTabAsync(bool select = true, string? directoryPath = null, int? insertIndex = null, bool loadDirectory = true,
        TabGroupViewModel? group = null, bool inheritGroup = false)
    {
        if (_vm == null)
            return null;

        _tabInteraction.Cancel();
        _verticalTabInteraction.Cancel();
        var sourcePath = directoryPath ?? _vm.FileList.CurrentPath;
        var navigate = directoryPath != null || (!string.IsNullOrWhiteSpace(sourcePath)
            && Path.IsPathFullyQualified(sourcePath) && await Task.Run(() => Directory.Exists(sourcePath)));
        if (_shutdownStarted || _vm == null) return null;
        var scope = App.Services.CreateScope();
        ExplorerTabViewModel? tab = null;
        try
        {
            var fileList = scope.ServiceProvider.GetRequiredService<FileListViewModel>();
            if (navigate && loadDirectory && sourcePath is VirtualPath.Disks or VirtualPath.Settings)
            {
                fileList.PrepareInitialDirectoryView();
                await fileList.NavigateToAsync(sourcePath);
            }
            if (navigate && !string.IsNullOrWhiteSpace(sourcePath) && Path.IsPathFullyQualified(sourcePath))
                fileList.PrepareInitialDirectoryView();
            if (navigate && !loadDirectory)
                await fileList.PrepareRestoredDirectoryViewAsync(sourcePath);
            tab = _vm.AddTab(fileList, select, insertIndex, group, inheritGroup);
            _tabScopes[tab] = scope;

            // Finder opens a new tab at the current ordinary folder. Special
            // views start at Home because their virtual state cannot be safely
            // reconstructed from a filesystem path alone.
            if (navigate && loadDirectory && sourcePath is not VirtualPath.Disks and not VirtualPath.Settings)
                await fileList.NavigateToAsync(sourcePath);
            return tab;
        }
        catch (Exception ex)
        {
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
        _tabInteraction.Cancel();
        _verticalTabInteraction.Cancel();
        var activeTabList = _isVerticalTabsEnabled ? VerticalTabBarControl.TabList : TabList;
        var header = activeTabList.ContainerFromItem(tab);
        var releaseHeader = Platforms.MacOS.MacAutomationLifetime.Capture(header, tab);
        var release = DetachWorkspaceAsync(tab, "tab-close");
        if (_vm.RemoveTab(tab) != true)
            return;
        if (header is ContentControl content) content.Content = null;
        if (header != null) header.DataContext = null;
        releaseHeader?.Invoke();
        await release;
        await Task.WhenAll(_workspaceDetachTasks.Where(pair => ReferenceEquals(pair.Key.Tab, tab))
            .Select(pair => pair.Value).ToArray());

        tab.Dispose();
        tab.FileList.Dispose();
        if (_tabScopes.Remove(tab, out var scope))
            scope?.Dispose();
        await Dispatcher.UIThread.InvokeAsync(Platforms.MacOS.MacAutomationLifetime.ReleaseDetached,
            DispatcherPriority.Background);
    }

    private void TogglePaneLayoutPopup(object? sender, RoutedEventArgs e)
    {
        TogglePaneLayoutPopupForControl(sender as Control ?? PaneLayoutButton);
        e.Handled = true;
    }

    private void TogglePaneLayoutPopupForControl(Control target)
    {
        _tabContextMenu?.Close();
        PaneLayoutPopup.PlacementTarget = target;
        PaneLayoutPopup.Placement = ReferenceEquals(target, VerticalTabBarControl.PaneLayoutButton)
            ? PlacementMode.RightEdgeAlignedBottom
            : PlacementMode.BottomEdgeAlignedRight;
        PaneLayoutPopup.IsOpen = !PaneLayoutPopup.IsOpen;
        if (PaneLayoutPopup.IsOpen)
            Dispatcher.UIThread.Post(UpdatePaneLayoutPickerSelection);
    }

    private void UpdatePaneLayoutPickerSelection()
    {
        if (_vm == null || PaneLayoutPopup.Child is not Control popupContent)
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
        PaneLayoutPopup.IsOpen = false;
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

    private void SchedulePaneLayoutRebuild()
    {
        if (_shutdownStarted) return;
        Interlocked.Increment(ref _paneLayoutGeneration);
        RebuildPaneLayout();
    }

    private void RebuildPaneLayout()
    {
        if (_vm == null || _shutdownStarted) return;
        var visible = _vm.VisiblePanes.Take(_vm.PaneCount).ToArray();
        var visibleSet = visible.ToHashSet();
        foreach (var (tab, workspace) in _workspaceViews)
        {
            if (!visibleSet.Contains(tab))
            {
                if (workspace.IsVisible)
                {
                    workspace.FileListView.SaveTabViewState(tab);
                    workspace.DeactivateTransientUi();
                    workspace.IsVisible = false;
                    tab.FileList.SetWorkspaceVisible(false);
                }
                // Hidden cached children still belong to Grid. Clear old placements before
                // shrinking its definitions so its cell cache cannot reference removed slots.
                Grid.SetRow(workspace, 0);
                Grid.SetColumn(workspace, 0);
                Grid.SetRowSpan(workspace, 1);
                Grid.SetColumnSpan(workspace, 1);
            }
        }

        var definition = MainWindowViewModel.GetPaneLayoutDefinition(_vm.PaneLayout);
        var layoutChanged = PaneLayoutRoot.RenderedLayout != _vm.PaneLayout;
        Dictionary<ExplorerTabViewModel, Rect>? previousPaneRects = null;
        if (layoutChanged && ViewMotion.ShouldAnimate(PaneLayoutRoot))
        {
            foreach (var (tab, workspace) in _workspaceViews)
            {
                if (!workspace.IsVisible || workspace.Bounds.Width <= 1 || workspace.Bounds.Height <= 1) continue;
                var origin = workspace.TranslatePoint(default, PaneLayoutRoot);
                if (origin.HasValue)
                {
                    previousPaneRects ??= new Dictionary<ExplorerTabViewModel, Rect>();
                    previousPaneRects[tab] = new Rect(origin.Value, workspace.Bounds.Size);
                }
            }
        }
        PaneLayoutHost.Classes.Set("split", _vm.IsMultiPane);
        PaneLayoutRoot.ApplyLayout(_vm.PaneLayout, definition, _vm.SelectedTab?.Group);

        for (var index = 0; index < Math.Min(visible.Length, definition.Slots.Count); index++)
        {
            var tab = visible[index];
            if (!_workspaceViews.TryGetValue(tab, out var workspace))
            {
                workspace = new ExplorerWorkspaceView(App.Services.GetRequiredService<ISettingsService>())
                    { DataContext = tab, IsVisible = false };
                workspace.WorkspaceActivated += OnWorkspaceActivated;
                workspace.TaskPanelRequested += OnWorkspaceTaskPanelRequested;
                _workspaceViews.Add(tab, workspace);
                _workspaceRecency.AddLast(tab);
                PaneLayoutRoot.Children.Add(workspace);
            }
            var wasVisible = workspace.IsVisible;
            var slot = definition.Slots[index];
            workspace.ForceCompact = _vm.IsMultiPane;
            workspace.Classes.Set("flush-bottom", !_vm.IsMultiPane);
            Grid.SetRow(workspace, slot.Row);
            Grid.SetColumn(workspace, slot.Column);
            Grid.SetRowSpan(workspace, slot.RowSpan);
            Grid.SetColumnSpan(workspace, slot.ColumnSpan);
            workspace.IsVisible = true;
            tab.FileList.SetWorkspaceVisible(true);
            if (!wasVisible) workspace.FileListView.RestoreTabViewState(tab);
        }

        if (previousPaneRects is { Count: > 0 })
        {
            var capturedRects = previousPaneRects;
            var expectedGeneration = Volatile.Read(ref _paneLayoutGeneration);
            var animatingTabs = visible.Take(definition.Slots.Count).ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                if (_shutdownStarted || expectedGeneration != Volatile.Read(ref _paneLayoutGeneration)) return;
                foreach (var tab in animatingTabs)
                {
                    if (!_workspaceViews.TryGetValue(tab, out var workspace) || !workspace.IsVisible) continue;
                    var origin = workspace.TranslatePoint(default, PaneLayoutRoot);
                    if (capturedRects.TryGetValue(tab, out var fromRect) && origin.HasValue)
                        ViewMotion.AnimateFromRect(workspace, fromRect, new Rect(origin.Value, workspace.Bounds.Size), 220);
                    else
                        ViewMotion.AnimateEnter(workspace, fromScale: 0.96, fromOpacity: 0, durationMs: 220);
                }
            }, DispatcherPriority.Render);
        }

        TouchSelectedWorkspace();
        UpdateTaskButton();
        foreach (var tab in _workspaceRecency.Where(tab => !visibleSet.Contains(tab))
                     .Skip(BackgroundWorkspaceLimit).ToArray())
            _ = DetachWorkspaceAsync(tab, "cache-eviction");

        _ = ActivateSelectedWorkspaceAsync();
    }

    private void TouchSelectedWorkspace()
    {
        if (_vm?.SelectedTab is not { } tab || !_workspaceViews.ContainsKey(tab)) return;
        _workspaceRecency.Remove(tab);
        _workspaceRecency.AddFirst(tab);
    }

    private async Task ActivateSelectedWorkspaceAsync()
    {
        // Let layout/render show the cached list before touching native preview resources.
        var generation = Volatile.Read(ref _paneLayoutGeneration);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (_shutdownStarted || generation != Volatile.Read(ref _paneLayoutGeneration)
            || _vm?.SelectedTab == null
            || !_workspaceViews.TryGetValue(_vm.SelectedTab, out var workspace)
            || !workspace.IsVisible || workspace.IsDetaching)
            return;

        TouchSelectedWorkspace();
        foreach (var inactive in _workspaceViews.Values.Where(candidate => !ReferenceEquals(candidate, workspace)))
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

    private Task DetachWorkspaceAsync(ExplorerTabViewModel tab, string reason)
    {
        if (!_workspaceViews.Remove(tab, out var workspace))
            return Task.CompletedTask;

        var releaseNative = Platforms.MacOS.MacAutomationLifetime.Capture(workspace);
        _workspaceRecency.Remove(tab);
        if (workspace.IsVisible) workspace.FileListView.SaveTabViewState(tab);
        workspace.MarkDetaching();
        workspace.IsVisible = false;
        PaneLayoutRoot.Children.Remove(workspace);
        releaseNative?.Invoke();
        workspace.WorkspaceActivated -= OnWorkspaceActivated;
        workspace.TaskPanelRequested -= OnWorkspaceTaskPanelRequested;
        if (ReferenceEquals(_taskPanelAnchorWorkspace, workspace))
            _taskPanelAnchorWorkspace = null;
        var task = DetachWorkspaceCoreAsync(workspace, reason);
        _workspaceDetachTasks.Add(workspace, task);
        _ = RemoveDetachTaskWhenCompleteAsync(workspace, task);
        return task;
    }

    private async Task DetachWorkspaceCoreAsync(ExplorerWorkspaceView workspace, string reason)
    {
        try
        {
            await _livePreviewCoordinator.DeactivateAndReleaseAsync(workspace);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to release workspace preview during {reason}: {ex}");
        }
        finally
        {
            workspace.DataContext = null;
            workspace.Dispose();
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
        if (!FeatureAccess.CanUse(PremiumFeature.GlobalSearch) && GlobalSearchOverlay.IsVisible) CloseGlobalSearch();
        if (!FeatureAccess.CanUse(PremiumFeature.Copilot) && !_copilotBusy) CopilotPanel.IsVisible = false;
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
        GlobalSearchBox.Text = string.Empty;
        _globalSearchSuggestions.Clear();
        GlobalSearchResults.IsVisible = false;
        GlobalSearchEmptyHint.IsVisible = true;
        CloseGlobalSearchPreview();
        GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("范围：{0}", GetGlobalSearchScopeDisplay());
        Dispatcher.UIThread.Post(() =>
        {
            if (GlobalSearchOverlay.IsVisible) GlobalSearchBox.Focus();
        });
    }

    private void CloseGlobalSearch()
    {
        var wasVisible = GlobalSearchOverlay.IsVisible;
        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        _globalSearchCts = null;
        CloseGlobalSearchPreview();
        if (wasVisible)
        {
            _globalSearchDismissGhost?.Dispose();
            _globalSearchDismissGhost = ViewMotion.PlayDismissGhost(MainShellGrid, GlobalSearchPanel, toY: -10, toScale: 0.97, durationMs: 140);
        }
        GlobalSearchOverlay.IsVisible = false;
        _globalSearchSuggestions.Clear();
        GlobalSearchResults.SelectedIndex = -1;
        if (wasVisible) RequestFileListFocus();
    }

    private void OnGlobalSearchTextChanged(object? sender, TextChangedEventArgs e)
        => _ = RefreshGlobalSearchAsync();

    private async Task RefreshGlobalSearchAsync()
    {
        if (!GlobalSearchOverlay.IsVisible || _vm?.FileList == null)
            return;

        _globalSearchCts?.Cancel();
        _globalSearchCts?.Dispose();
        _globalSearchCts = new CancellationTokenSource();
        var cancellationToken = _globalSearchCts.Token;
        var query = GlobalSearchBox.Text?.Trim() ?? string.Empty;
        CloseGlobalSearchPreview();
        _globalSearchSuggestions.Clear();
        GlobalSearchResults.SelectedIndex = -1;

        if (query.Length == 0)
        {
            GlobalSearchResults.IsVisible = false;
            GlobalSearchEmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("输入内容即可搜索已索引的本地文件、常用位置和最近位置");
            GlobalSearchEmptyHint.IsVisible = true;
            GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("范围：{0}", GetGlobalSearchScopeDisplay());
            return;
        }

        GlobalSearchEmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("正在搜索…");
        GlobalSearchEmptyHint.IsVisible = true;
        GlobalSearchResults.IsVisible = false;

        try
        {
            // A short debounce makes results feel instant without issuing an index
            // query for every intermediate composition character.
            await Task.Delay(TimeSpan.FromMilliseconds(90), cancellationToken);
            var suggestions = await OmniboxService.GetSuggestionsAsync(
                _vm.FileList, query, cancellationToken);
            if (cancellationToken.IsCancellationRequested || !GlobalSearchOverlay.IsVisible)
                return;

            _globalSearchSuggestions.Clear();
            foreach (var suggestion in suggestions.Take(40))
                _globalSearchSuggestions.Add(suggestion);

            GlobalSearchResults.SelectedIndex = _globalSearchSuggestions.Count > 0 ? 0 : -1;
            GlobalSearchResults.IsVisible = _globalSearchSuggestions.Count > 0;
            GlobalSearchEmptyHint.IsVisible = _globalSearchSuggestions.Count == 0;
            if (_globalSearchSuggestions.Count == 0)
                GlobalSearchEmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("没有找到匹配项");
            GlobalSearchResultCount.Text = _globalSearchSuggestions.Count == 0
                ? MacExplorer.Services.Impl.LocalizationText.Get("可换用更短的文件名或路径片段")
                : MacExplorer.Services.Impl.LocalizationText.Get("找到 {0} 项（范围：{1}）", _globalSearchSuggestions.Count, GetGlobalSearchScopeDisplay());
        }
        catch (OperationCanceledException)
        {
            // A newer keystroke replaced this request.
        }
        catch
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _globalSearchSuggestions.Clear();
                GlobalSearchResults.IsVisible = false;
                GlobalSearchEmptyHint.Text = MacExplorer.Services.Impl.LocalizationText.Get("搜索暂时不可用");
                GlobalSearchEmptyHint.IsVisible = true;
                GlobalSearchResultCount.Text = MacExplorer.Services.Impl.LocalizationText.Get("请稍后重试");
            }
        }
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
        if (selectedPaths.Count == 0)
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
        GlobalSearchScope.CurrentFolder => "当前文件夹",
        GlobalSearchScope.UserFolder => "用户文件夹",
        GlobalSearchScope.CustomFolders => _globalSearchScopeService.CustomFolders.Count == 1
            ? $"自定义：{Path.GetFileName(_globalSearchScopeService.CustomFolders[0].TrimEnd(Path.DirectorySeparatorChar))}"
            : $"自定义位置（{_globalSearchScopeService.CustomFolders.Count} 个）",
        _ => "这台 Mac"
    };

    private void OnGlobalSearchSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, GlobalSearchResults))
            return;

        CloseGlobalSearchPreview();
        if (!GlobalSearchOverlay.IsVisible
            || GlobalSearchResults.SelectedItem is not OmniboxSuggestion suggestion
            || GetGlobalSearchPreviewEntry(suggestion) is not { } entry)
            return;

        _globalSearchPreview ??= new SuperPreviewView(isCompactPreview: true);
        GlobalSearchPreviewHost.Content = _globalSearchPreview;
        ViewMotion.AnimateEnter(GlobalSearchPreviewHost, fromOpacity: 0.25, durationMs: 130);
        _ = _globalSearchPreview.OpenAsync(entry);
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
        _globalSearchPreview?.Close();
    }

    private async void OnLocateGlobalSearchResult(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((sender as Control)?.DataContext is not OmniboxSuggestion { CanLocate: true } suggestion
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
        if (_vm?.FileList == null)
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
        VerticalTabBarControl.UpdateAvailableButton.IsVisible = hasUpdate;
        if (!hasUpdate)
            return;

        var label = MacExplorer.Services.Impl.LocalizationText.Get("updates.badge_button");
        var tip = MacExplorer.Services.Impl.LocalizationText.Get("updates.badge_tooltip", version!.Version);
        UpdateAvailableButtonText.Text = label;
        ToolTip.SetTip(UpdateAvailableButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(UpdateAvailableButton, tip);
        ToolTip.SetTip(VerticalTabBarControl.UpdateAvailableButton, tip);
        Avalonia.Automation.AutomationProperties.SetName(VerticalTabBarControl.UpdateAvailableButton, tip);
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

    internal async Task OpenSettingsAsync(VersionInfo? availableVersion = null, bool showAbout = false)
    {
        if (_vm == null) return;
        var targetPage = showAbout || availableVersion != null ? "about" : null;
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

        if (settingsTab != null && (targetPage != null || availableVersion != null))
            settingsTab.FileList.RequestSettingsTarget(targetPage, availableVersion);
    }
}
