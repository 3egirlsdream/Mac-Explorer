using MacExplorer.Copilot;
using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public enum ToolbarMenuKind
{
    New,
    Sort,
    More
}

public partial class FinderToolbar : UserControl
{
    private FileListViewModel? _subscribedViewModel;
    private FileListColumnLayoutService? _columnLayoutService;
    private int _lastViewModeIndex = -1;
    private readonly TranslateTransform _viewModeThumbTransform = new();
    private readonly Border[] _inlineActionHosts;
    private Button?[]? _overflowActionButtons;
    private int _inlineActionCount = 5;
    private bool _hasOverflowActions;
    private bool _showTagsInMore;
    private bool _showInfoInMore;
    private bool _showSortInMore;
    private bool _showViewModeInMore;
    private double _viewModeNaturalWidth;
    private double _sortNaturalWidth;
    private double _infoNaturalWidth;

    private StackPanel? _overflowActionsSection;
    private UniformGrid? _overflowActions;
    private Button? _cutOverflowButton;
    private Button? _copyOverflowButton;
    private Button? _pasteOverflowButton;
    private Button? _deleteOverflowButton;
    private Button? _homeOverflowButton;
    private StackPanel? _viewModeOverflowSection;
    private ToggleButton? _gridOverflowToggle;
    private ToggleButton? _listOverflowToggle;
    private ToggleButton? _treeOverflowToggle;
    private ToggleButton? _columnOverflowToggle;
    private ToggleButton? _galleryOverflowToggle;
    private Grid? _overflowChipsRow;
    private Button? _sortOverflowButton;
    private ToggleButton? _infoOverflowButton;
    private StackPanel? _columnsSection;
    private ToggleButton? _showModifiedColumn;
    private ToggleButton? _showSizeColumn;
    private ToggleButton? _showTypeColumn;
    private ToggleButton? _showCreatedColumn;
    private ToggleButton? _showExtensionColumn;
    private Button? _tagsOverflowButton;
    private Button? _manageCollectionsButton;
    private Button? _batchRenameButton;
    private Button? _connectServerButton;
    private PathIcon? _connectServerChevron;

    public bool IsAnyDropdownOpen => NewDropdown.IsOpen || SortDropdown.IsOpen || MoreDropdown.IsOpen || ToolbarTags.IsDropdownOpen;
    public event Action? DropdownStateChanged;

    // Callback to open settings dialog via MainWindow
    public Action? OpenSettingsCallback { get; set; }

    public FinderToolbar()
    {
        InitializeComponent();
        _inlineActionHosts =
        [
            CutButtonHost,
            CopyButtonHost,
            PasteButtonHost,
            DeleteButtonHost,
            HomeButtonHost
        ];
        MoreDropdown.ContentLoaded += OnMoreDropdownLoaded;
        SortDropdown.ContentLoaded += SyncSortMenu;
        ViewModeSliderThumb.RenderTransform = _viewModeThumbTransform;
        ToolbarTags.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty)
                InvalidateMeasure();
        };
        ToolbarTags.Opening += CloseDropdowns;
        ToolbarTags.DropdownStateChanged += OnToolbarTagsDropdownStateChanged;
        ToolbarTags.ManageTagsRequested += () => _ = OpenCollectionManagerAsync();
        ToolbarTags.RenameTagRequested += tag => _ = OpenCollectionManagerAsync(target: tag, startRename: true);
        ToolbarTags.CreateChildRequested += tag => _ = OpenCollectionManagerAsync(startCreate: true, createParent: tag);
        DataContextChanged += OnDataContextChanged;
        SubscribeToViewModel(ViewModel);
        SyncViewModeToggles();
        PointerEntered += (_, _) => UpdateActionAvailability();
        GotFocus += (_, _) => UpdateActionAvailability();
        AttachedToVisualTree += (_, _) =>
        {
            if (Services.Impl.LocalizationService.Current is { } language)
                language.LanguageChanged += OnLanguageChanged;
            SubscribeToViewModel(ViewModel);
            _ = ViewModel?.LoadNewItemActionsAsync();
            SyncViewModeToggles(animate: false);
            SyncColumnToggles();
            SyncInfoToggle();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            if (Services.Impl.LocalizationService.Current is { } language)
                language.LanguageChanged -= OnLanguageChanged;
            SubscribeToViewModel(null);
        };
    }

    private void OnMoreDropdownLoaded()
    {
        _overflowActionsSection = MoreDropdown.FindContentControl<StackPanel>("OverflowActionsSection");
        _overflowActions = MoreDropdown.FindContentControl<UniformGrid>("OverflowActions");
        _cutOverflowButton = MoreDropdown.FindContentControl<Button>("CutOverflowButton");
        _copyOverflowButton = MoreDropdown.FindContentControl<Button>("CopyOverflowButton");
        _pasteOverflowButton = MoreDropdown.FindContentControl<Button>("PasteOverflowButton");
        _deleteOverflowButton = MoreDropdown.FindContentControl<Button>("DeleteOverflowButton");
        _homeOverflowButton = MoreDropdown.FindContentControl<Button>("HomeOverflowButton");
        _viewModeOverflowSection = MoreDropdown.FindContentControl<StackPanel>("ViewModeOverflowSection");
        _gridOverflowToggle = MoreDropdown.FindContentControl<ToggleButton>("GridOverflowToggle");
        _listOverflowToggle = MoreDropdown.FindContentControl<ToggleButton>("ListOverflowToggle");
        _treeOverflowToggle = MoreDropdown.FindContentControl<ToggleButton>("TreeOverflowToggle");
        _columnOverflowToggle = MoreDropdown.FindContentControl<ToggleButton>("ColumnOverflowToggle");
        _galleryOverflowToggle = MoreDropdown.FindContentControl<ToggleButton>("GalleryOverflowToggle");
        _overflowChipsRow = MoreDropdown.FindContentControl<Grid>("OverflowChipsRow");
        _sortOverflowButton = MoreDropdown.FindContentControl<Button>("SortOverflowButton");
        _infoOverflowButton = MoreDropdown.FindContentControl<ToggleButton>("InfoOverflowButton");
        _columnsSection = MoreDropdown.FindContentControl<StackPanel>("ColumnsSection");
        _showModifiedColumn = MoreDropdown.FindContentControl<ToggleButton>("ShowModifiedColumn");
        _showSizeColumn = MoreDropdown.FindContentControl<ToggleButton>("ShowSizeColumn");
        _showTypeColumn = MoreDropdown.FindContentControl<ToggleButton>("ShowTypeColumn");
        _showCreatedColumn = MoreDropdown.FindContentControl<ToggleButton>("ShowCreatedColumn");
        _showExtensionColumn = MoreDropdown.FindContentControl<ToggleButton>("ShowExtensionColumn");
        _tagsOverflowButton = MoreDropdown.FindContentControl<Button>("TagsOverflowButton");
        _manageCollectionsButton = MoreDropdown.FindContentControl<Button>("ManageCollectionsButton");
        _batchRenameButton = MoreDropdown.FindContentControl<Button>("BatchRenameButton");
        _connectServerButton = MoreDropdown.FindContentControl<Button>("ConnectServerButton");
        _connectServerChevron = MoreDropdown.FindContentControl<PathIcon>("ConnectServerChevron");
        _overflowActionButtons =
        [
            _cutOverflowButton,
            _copyOverflowButton,
            _pasteOverflowButton,
            _deleteOverflowButton,
            _homeOverflowButton
        ];

        MutableOverlayNameScope.Register(this, "CutOverflowButton", _cutOverflowButton);
        MutableOverlayNameScope.Register(this, "CopyOverflowButton", _copyOverflowButton);
        MutableOverlayNameScope.Register(this, "PasteOverflowButton", _pasteOverflowButton);
        MutableOverlayNameScope.Register(this, "DeleteOverflowButton", _deleteOverflowButton);
        MutableOverlayNameScope.Register(this, "HomeOverflowButton", _homeOverflowButton);
        MutableOverlayNameScope.Register(this, "ShowModifiedColumn", _showModifiedColumn);
        MutableOverlayNameScope.Register(this, "ShowSizeColumn", _showSizeColumn);
        MutableOverlayNameScope.Register(this, "ShowTypeColumn", _showTypeColumn);
        MutableOverlayNameScope.Register(this, "ShowCreatedColumn", _showCreatedColumn);
        MutableOverlayNameScope.Register(this, "ShowExtensionColumn", _showExtensionColumn);
        MutableOverlayNameScope.Register(this, "TagsOverflowButton", _tagsOverflowButton);
        MutableOverlayNameScope.Register(this, "ManageCollectionsButton", _manageCollectionsButton);
        MutableOverlayNameScope.Register(this, "BatchRenameButton", _batchRenameButton);
        MutableOverlayNameScope.Register(this, "ConnectServerButton", _connectServerButton);
        MutableOverlayNameScope.Register(this, "SortOverflowButton", _sortOverflowButton);
        MutableOverlayNameScope.Register(this, "InfoOverflowButton", _infoOverflowButton);
        MutableOverlayNameScope.Register(this, "OverflowActionsSection", _overflowActionsSection);
        MutableOverlayNameScope.Register(this, "ViewModeOverflowSection", _viewModeOverflowSection);
        MutableOverlayNameScope.Register(this, "ColumnsSection", _columnsSection);
        MutableOverlayNameScope.Register(this, "GridOverflowToggle", _gridOverflowToggle);
        MutableOverlayNameScope.Register(this, "ListOverflowToggle", _listOverflowToggle);
        MutableOverlayNameScope.Register(this, "TreeOverflowToggle", _treeOverflowToggle);
        MutableOverlayNameScope.Register(this, "ColumnOverflowToggle", _columnOverflowToggle);
        MutableOverlayNameScope.Register(this, "GalleryOverflowToggle", _galleryOverflowToggle);

        SyncMoreDropdownLayout();
        SyncViewModeToggles(animate: false);
        SyncColumnToggles();
        SyncInfoToggle();
        UpdateActionAvailability();
    }

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;
    private async void ShowRemoteEdits(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner && App.Services?.GetService<IRemoteFileEditService>() is { } edits)
            await new RemoteEditDialog(edits).ShowDialog(owner);
    }

    private void OnLanguageChanged()
    {
        _sortNaturalWidth = 0;
        SyncSortMenu();
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var naturalSize = new Size(double.PositiveInfinity, availableSize.Height);
        double Width(Control control)
        {
            control.Measure(naturalSize);
            return control.DesiredSize.Width;
        }
        double CachedWidth(Control control, ref double cache, double fallback)
        {
            if (control.IsVisible)
            {
                var measured = Width(control);
                if (measured > 0) cache = measured;
            }
            return cache > 0 ? cache : fallback;
        }

        var viewModeWidth = CachedWidth(ViewModeControls, ref _viewModeNaturalWidth, 164);
        var sortWidth = CachedWidth(SortButton, ref _sortNaturalWidth, 60);
        var infoWidth = CachedWidth(InfoButton, ref _infoNaturalWidth, 36);
        var newWidth = Width(NewBtn);
        var moreWidth = Width(MoreBtn);
        var remoteWidth = Width(RemoteEditButton);

        // The hosts can be hidden while their children still report their natural widths.
        var padding = ToolbarChrome.Padding;
        var baseColumnGaps = (ToolbarLayout.ColumnDefinitions.Count - 1) * ToolbarLayout.ColumnSpacing;
        var widthWithFileActions = padding.Left + padding.Right + baseColumnGaps
            + newWidth + viewModeWidth + sortWidth + infoWidth + moreWidth + remoteWidth;
        widthWithFileActions += LeadingActions.Spacing + Width(InlineActionsDivider) + Width(ActionDivider);
        var inlineActionCount = 0;
        foreach (var host in _inlineActionHosts)
        {
            widthWithFileActions += InlineActions.Spacing + Width(host.Child!);
            if (widthWithFileActions > availableSize.Width)
                break;
            inlineActionCount++;
        }
        var hasOverflowActions = inlineActionCount < _inlineActionHosts.Length;
        var hasTags = ToolbarTags.IsVisible && ViewModel?.IsArchiveView != true;
        var showTagsInline = hasTags && !hasOverflowActions && availableSize.Width - widthWithFileActions
            >= Width(TagsDivider) + InlineTagsHost.ColumnSpacing + TagToolbar.OverflowWidth;
        var showTagsInMore = hasTags && !showTagsInline;

        var showInfoInline = true;
        var showSortInline = true;
        var showViewModeInline = true;
        if (inlineActionCount == 0 && double.IsFinite(availableSize.Width))
        {
            var essentialWidth = padding.Left + padding.Right + baseColumnGaps + newWidth + moreWidth + remoteWidth;
            if (essentialWidth + viewModeWidth + sortWidth + infoWidth > availableSize.Width)
            {
                showInfoInline = false;
                if (essentialWidth + viewModeWidth + sortWidth > availableSize.Width)
                {
                    showSortInline = false;
                    if (essentialWidth + viewModeWidth > availableSize.Width)
                        showViewModeInline = false;
                }
            }
        }

        var showInfoInMore = !showInfoInline;
        var showSortInMore = !showSortInline;
        var showViewModeInMore = !showViewModeInline;

        _inlineActionCount = inlineActionCount;
        _hasOverflowActions = hasOverflowActions;
        _showTagsInMore = showTagsInMore;
        _showInfoInMore = showInfoInMore;
        _showSortInMore = showSortInMore;
        _showViewModeInMore = showViewModeInMore;

        if (!showTagsInMore && _tagsOverflowButton?.IsFocused == true)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
        }
        if (showInfoInline && _infoOverflowButton?.IsFocused == true)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
        }
        if (showSortInline && _sortOverflowButton?.IsFocused == true)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
        }
        if (showViewModeInline && _viewModeOverflowSection?.IsKeyboardFocusWithin == true)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
        }
        if (!showInfoInline && InfoButton.IsFocused)
            MoreBtn.Focus();
        if (!showSortInline && SortButton.IsFocused)
            MoreBtn.Focus();
        if (!showViewModeInline && ViewModeControls.IsKeyboardFocusWithin)
            MoreBtn.Focus();

        for (var index = 0; index < _inlineActionHosts.Length; index++)
        {
            var host = _inlineActionHosts[index];
            var showInline = index < inlineActionCount;
            if (showInline && _overflowActionButtons?[index]?.IsFocused == true)
            {
                MoreDropdown.IsOpen = false;
                MoreBtn.Focus();
            }
            if (!showInline && host.IsKeyboardFocusWithin)
                MoreBtn.Focus();

            host.IsVisible = showInline;
        }
        if (!showTagsInline && InlineTagsHost.IsVisible)
        {
            var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Visual;
            var restoreFocus = ToolbarTags.ContainsSource(focused);
            ToolbarTags.CloseDropdown();
            if (restoreFocus)
                MoreBtn.Focus();
        }

        InlineActionsHost.IsVisible = ActionDividerHost.IsVisible = inlineActionCount > 0;
        InlineTagsHost.IsVisible = showTagsInline;

        InfoButton.IsVisible = showInfoInline;
        SortButton.IsVisible = showSortInline;
        ViewModeControls.IsVisible = showViewModeInline;

        if (MoreDropdown.IsContentLoaded)
            SyncMoreDropdownLayout();
        return base.MeasureOverride(availableSize);
    }

    private void SyncMoreDropdownLayout()
    {
        if (!MoreDropdown.IsContentLoaded)
            return;

        if (_overflowActionButtons != null)
        {
            for (var index = 0; index < _overflowActionButtons.Length; index++)
            {
                if (_overflowActionButtons[index] is { } inMore)
                    inMore.IsVisible = index >= _inlineActionCount;
            }
        }
        if (_overflowActionsSection != null) _overflowActionsSection.IsVisible = _hasOverflowActions;
        if (_tagsOverflowButton != null) _tagsOverflowButton.IsVisible = _showTagsInMore;
        if (_viewModeOverflowSection != null) _viewModeOverflowSection.IsVisible = _showViewModeInMore;
        if (_sortOverflowButton != null) _sortOverflowButton.IsVisible = _showSortInMore;
        if (_infoOverflowButton != null) _infoOverflowButton.IsVisible = _showInfoInMore;
        if (_overflowChipsRow != null) _overflowChipsRow.IsVisible = _showSortInMore || _showInfoInMore;
        if (_showSortInMore && _showInfoInMore)
        {
            if (_sortOverflowButton != null) { Grid.SetColumn(_sortOverflowButton, 0); Grid.SetColumnSpan(_sortOverflowButton, 1); }
            if (_infoOverflowButton != null) { Grid.SetColumn(_infoOverflowButton, 1); Grid.SetColumnSpan(_infoOverflowButton, 1); }
        }
        else if (_showSortInMore && _sortOverflowButton != null)
        {
            Grid.SetColumn(_sortOverflowButton, 0);
            Grid.SetColumnSpan(_sortOverflowButton, 2);
        }
        else if (_showInfoInMore && _infoOverflowButton != null)
        {
            Grid.SetColumn(_infoOverflowButton, 0);
            Grid.SetColumnSpan(_infoOverflowButton, 2);
        }

        UpdateToolsGridLayout(_showTagsInMore);
    }

    private void UpdateToolsGridLayout(bool showTagsInMore)
    {
        if (_tagsOverflowButton == null || _manageCollectionsButton == null || _batchRenameButton == null
            || _connectServerButton == null || _connectServerChevron == null)
            return;
        if (showTagsInMore)
        {
            Grid.SetRow(_tagsOverflowButton, 0);
            Grid.SetColumn(_tagsOverflowButton, 0);
            Grid.SetRow(_manageCollectionsButton, 0);
            Grid.SetColumn(_manageCollectionsButton, 1);
            Grid.SetRow(_batchRenameButton, 1);
            Grid.SetColumn(_batchRenameButton, 0);
            Grid.SetRow(_connectServerButton, 1);
            Grid.SetColumn(_connectServerButton, 1);
            Grid.SetColumnSpan(_connectServerButton, 1);
            _connectServerChevron.IsVisible = false;
        }
        else
        {
            Grid.SetRow(_manageCollectionsButton, 0);
            Grid.SetColumn(_manageCollectionsButton, 0);
            Grid.SetRow(_batchRenameButton, 0);
            Grid.SetColumn(_batchRenameButton, 1);
            Grid.SetRow(_connectServerButton, 1);
            Grid.SetColumn(_connectServerButton, 0);
            Grid.SetColumnSpan(_connectServerButton, 2);
            _connectServerChevron.IsVisible = true;
        }
    }

    private void ToggleNewDropdown(object? sender, RoutedEventArgs e)
    {
        var shouldOpen = !NewDropdown.IsOpen;
        CloseDropdowns();
        NewDropdown.IsOpen = shouldOpen;
    }

    private async void CreateNewItem(object? sender, RoutedEventArgs e)
    {
        NewDropdown.IsOpen = false;
        if (sender is Button { DataContext: ContextMenuAction { Execute: { } execute } })
            await execute();
    }

    private void CutSelected(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _cutOverflowButton)) MoreDropdown.IsOpen = false;
        ViewModel?.CutSelected();
    }

    private void CopySelected(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _copyOverflowButton)) MoreDropdown.IsOpen = false;
        ViewModel?.CopySelected();
    }

    private async void PasteItems(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _pasteOverflowButton)) MoreDropdown.IsOpen = false;
        if (ViewModel != null) await ViewModel.PasteAsync();
    }

    private void DeleteSelected(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _deleteOverflowButton)) MoreDropdown.IsOpen = false;
        ViewModel?.ShowDeleteConfirmDialog();
    }

    private async void ToggleGridView(object? sender, RoutedEventArgs e)
    {
        await InvokeUiCapabilityAsync("ui.view-mode", new ViewModeArguments(nameof(ViewMode.Grid)));
        SyncViewModeToggles();
    }

    private async void ToggleListView(object? sender, RoutedEventArgs e)
    {
        await InvokeUiCapabilityAsync("ui.view-mode", new ViewModeArguments(nameof(ViewMode.List)));
        SyncViewModeToggles();
    }

    private async void ToggleColumnView(object? sender, RoutedEventArgs e)
    {
        await InvokeUiCapabilityAsync("ui.view-mode", new ViewModeArguments(nameof(ViewMode.Column)));
        SyncViewModeToggles();
    }

    private async void ToggleGalleryView(object? sender, RoutedEventArgs e)
    {
        await InvokeUiCapabilityAsync("ui.view-mode", new ViewModeArguments(nameof(ViewMode.Gallery)));
        SyncViewModeToggles();
    }

    private async void ToggleTreeView(object? sender, RoutedEventArgs e)
    {
        await InvokeUiCapabilityAsync("ui.view-mode", new ViewModeArguments(nameof(ViewMode.Tree)));
        SyncViewModeToggles();
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        SubscribeToViewModel(ViewModel);
        InvalidateMeasure();
        _ = ViewModel?.LoadNewItemActionsAsync();
        SyncViewModeToggles(animate: false);
        SyncColumnToggles();
        SyncInfoToggle();
    }

    private void SubscribeToViewModel(FileListViewModel? viewModel)
    {
        if (ReferenceEquals(_subscribedViewModel, viewModel)) return;

        if (_subscribedViewModel != null)
            _subscribedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        if (_columnLayoutService != null)
        {
            _columnLayoutService.LayoutChanged -= OnColumnLayoutChanged;
            _columnLayoutService = null;
        }

        _subscribedViewModel = viewModel;

        if (_subscribedViewModel != null)
        {
            _subscribedViewModel.PropertyChanged += OnViewModelPropertyChanged;
            _columnLayoutService = _subscribedViewModel.ColumnLayoutService;
            _columnLayoutService.LayoutChanged += OnColumnLayoutChanged;
        }
    }

    private void OnColumnLayoutChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(SyncColumnToggles);

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or "" or nameof(FileListViewModel.IsArchiveView))
            InvalidateMeasure();
        if (string.IsNullOrEmpty(e.PropertyName) || e.PropertyName == nameof(FileListViewModel.ViewMode))
        {
            Dispatcher.UIThread.Post(SyncViewModeToggles);
            Dispatcher.UIThread.Post(SyncColumnToggles);
        }
        if (string.IsNullOrEmpty(e.PropertyName)
            || e.PropertyName is nameof(FileListViewModel.IsInfoPanelVisible) or nameof(FileListViewModel.IsColumnInlinePreviewVisible) or nameof(FileListViewModel.ViewMode))
            Dispatcher.UIThread.Post(SyncInfoToggle);
        if (e.PropertyName is nameof(FileListViewModel.SortField) or nameof(FileListViewModel.SortAscending)
            or nameof(FileListViewModel.SortPriority) or nameof(FileListViewModel.GroupField))
            Dispatcher.UIThread.Post(SyncSortMenu);
        if (e.PropertyName is nameof(FileListViewModel.StatusSummaryText) or nameof(FileListViewModel.CutPaths)
            or nameof(FileListViewModel.IsHomePage) or nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.CanModifyArchive) or nameof(FileListViewModel.HasPasteableContent))
            Dispatcher.UIThread.Post(UpdateActionAvailability);
    }

    private void SyncColumnToggles()
    {
        if (!MoreDropdown.IsContentLoaded)
            return;
        var showColumns = ViewModel is { ViewMode: ViewMode.List or ViewMode.Tree };
        if (_columnsSection != null) _columnsSection.IsVisible = showColumns;
        var visible = (_columnLayoutService ?? ViewModel?.ColumnLayoutService)?.VisibleColumns ?? FileListColumns.DefaultVisible;
        if (_showModifiedColumn != null) _showModifiedColumn.IsChecked = (visible & FileListColumns.Modified) != 0;
        if (_showSizeColumn != null) _showSizeColumn.IsChecked = (visible & FileListColumns.Size) != 0;
        if (_showTypeColumn != null) _showTypeColumn.IsChecked = (visible & FileListColumns.Type) != 0;
        if (_showCreatedColumn != null) _showCreatedColumn.IsChecked = (visible & FileListColumns.Created) != 0;
        if (_showExtensionColumn != null) _showExtensionColumn.IsChecked = (visible & FileListColumns.Extension) != 0;
    }

    private void SyncInfoToggle()
    {
        if (_infoOverflowButton == null)
            return;
        _infoOverflowButton.IsChecked = ViewModel is { ViewMode: ViewMode.Column } vm
            ? vm.IsColumnInlinePreviewVisible
            : ViewModel?.IsInfoPanelVisible == true;
    }

    private void OnListColumnToggled(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } toggle && Enum.TryParse<FileListColumn>(tag, out var column))
            (_columnLayoutService ?? ViewModel?.ColumnLayoutService)?.SetVisible(column, toggle.IsChecked == true);
    }

    private void SyncViewModeToggles() => SyncViewModeToggles(animate: true);

    private void SyncViewModeToggles(bool animate)
    {
        var viewMode = ViewModel?.ViewMode;
        GridViewToggle.IsChecked = viewMode == ViewMode.Grid;
        ListViewToggle.IsChecked = viewMode == ViewMode.List;
        TreeViewToggle.IsChecked = viewMode == ViewMode.Tree;
        ColumnViewToggle.IsChecked = viewMode == ViewMode.Column;
        GalleryViewToggle.IsChecked = viewMode == ViewMode.Gallery;
        if (_gridOverflowToggle != null) _gridOverflowToggle.IsChecked = viewMode == ViewMode.Grid;
        if (_listOverflowToggle != null) _listOverflowToggle.IsChecked = viewMode == ViewMode.List;
        if (_treeOverflowToggle != null) _treeOverflowToggle.IsChecked = viewMode == ViewMode.Tree;
        if (_columnOverflowToggle != null) _columnOverflowToggle.IsChecked = viewMode == ViewMode.Column;
        if (_galleryOverflowToggle != null) _galleryOverflowToggle.IsChecked = viewMode == ViewMode.Gallery;

        var nextIndex = viewMode switch
        {
            ViewMode.Grid => 0,
            ViewMode.List => 1,
            ViewMode.Tree => 2,
            ViewMode.Column => 3,
            ViewMode.Gallery => 4,
            _ => -1
        };
        ViewModeSliderThumb.IsVisible = nextIndex >= 0;
        if (nextIndex >= 0)
        {
            const double segmentWidth = 32;
            var targetX = nextIndex * segmentWidth;
            if (_lastViewModeIndex != nextIndex)
            {
                var previousIndex = _lastViewModeIndex;
                _lastViewModeIndex = nextIndex;
                _viewModeThumbTransform.X = targetX;
                if (animate && previousIndex >= 0)
                    ViewMotion.AnimateEnter(ViewModeSliderThumb, fromX: (previousIndex - nextIndex) * segmentWidth, fromOpacity: 1, durationMs: 180);
                else
                    ViewMotion.Reset(ViewModeSliderThumb);
            }
            else if (!animate)
            {
                _viewModeThumbTransform.X = targetX;
            }
        }
        else
        {
            _lastViewModeIndex = -1;
        }

        UpdateActionAvailability();
        SyncColumnToggles();
        if (!animate) SyncSortMenu();
    }

    private void UpdateActionAvailability()
    {
        var hasSelection = ViewModel?.SelectedEntries.Count > 0;
        var archive = ViewModel?.IsArchiveView == true;
        var canModify = !archive || ViewModel?.CanModifyArchive == true;
        var canCut = hasSelection && !archive;
        var canCopy = ViewModel?.CanCopySelection == true;
        var canDelete = hasSelection && canModify;
        var canPaste = canModify && ViewModel?.HasPasteableContent == true;
        CutButton.IsEnabled = canCut;
        CopyButton.IsEnabled = canCopy;
        DeleteButton.IsEnabled = canDelete;
        PasteButton.IsEnabled = canPaste;
        if (_batchRenameButton != null) _batchRenameButton.IsEnabled = ViewModel?.CanBatchRename == true;
        if (_cutOverflowButton != null) _cutOverflowButton.IsEnabled = canCut;
        if (_copyOverflowButton != null) _copyOverflowButton.IsEnabled = canCopy;
        if (_deleteOverflowButton != null) _deleteOverflowButton.IsEnabled = canDelete;
        if (_pasteOverflowButton != null) _pasteOverflowButton.IsEnabled = canPaste;
    }

    private void OnSortPopoverKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SortDropdown.IsOpen = false;
            SortButton.Focus();
            e.Handled = true;
        }
    }

    private async void SelectSortDirection(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value } && ViewModel is { } viewModel)
        {
            var ascending = value == "Ascending";
            if (viewModel.SortAscending != ascending)
                await InvokeUiCapabilityAsync("ui.sort", new SortArguments(viewModel.SortField.ToString(), ascending));
            SyncSortMenu();
        }
    }

    private void ToggleSortDropdown(object? sender, RoutedEventArgs e)
    {
        var shouldOpen = !SortDropdown.IsOpen;
        CloseDropdowns();
        if (shouldOpen) OpenSortDropdown(anchorToMore: !SortButton.IsVisible);
    }

    private void OpenSortFromMore(object? sender, RoutedEventArgs e)
    {
        CloseDropdowns();
        OpenSortDropdown(anchorToMore: true);
    }

    private void OpenSortDropdown(bool anchorToMore)
    {
        SortDropdown.PlacementTarget = anchorToMore ? MoreBtn : SortButton;
        SortDropdown.Placement = PlacementMode.BottomEdgeAlignedRight;
        SortDropdown.IsOpen = true;
        SyncSortMenu();
    }

    private void SyncSortMenu()
    {
        if (ViewModel is not { } viewModel || !SortDropdown.IsContentLoaded || SortDropdown.Child == null) return;
        var directionTag = viewModel.SortAscending ? "Ascending" : "Descending";
        foreach (var button in SortDropdown.Child.GetLogicalDescendants().OfType<Button>())
        {
            var selected = button.Classes.Contains("sort-field") ? viewModel.SortField.ToString()
                : button.Classes.Contains("sort-group") ? viewModel.GroupField.ToString()
                : button.Classes.Contains("sort-priority") ? viewModel.SortPriority.ToString()
                : button.Classes.Contains("sort-direction") ? directionTag : null;
            if (selected == null) continue;
            var isSelected = button.Tag as string == selected;
            button.Classes.Set("selected", isSelected);
            if (button.Classes.Contains("segment-btn"))
                button.Classes.Set("active", isSelected);
            button.SetValue(Avalonia.Automation.AutomationProperties.HelpTextProperty,
                isSelected ? Services.Impl.LocalizationText.Get("已选中") : "");
        }
    }

    private async void SelectPriorityField(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value } && Enum.TryParse<SortPriority>(value, out var priority)
            && ViewModel is { } viewModel)
        {
            await InvokeUiCapabilityAsync("ui.sort", new SortArguments(viewModel.SortField.ToString(), viewModel.SortAscending, priority.ToString()));
            SyncSortMenu();
        }
    }

    private async void SelectSortField(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value } && Enum.TryParse<SortField>(value, out var field)
            && ViewModel is { } viewModel)
        {
            await InvokeUiCapabilityAsync("ui.sort", new SortArguments(field.ToString(), viewModel.SortAscending));
            SyncSortMenu();
        }
    }

    private async void SelectGroupField(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value } && Enum.TryParse<GroupField>(value, out var field) && ViewModel != null)
        {
            await InvokeUiCapabilityAsync("ui.group", new SortArguments(field.ToString()));
            SyncSortMenu();
        }
    }

    private async void GoHome(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, _homeOverflowButton)) MoreDropdown.IsOpen = false;
        await InvokeUiCapabilityAsync("ui.home");
    }

    private async void TogglePreviewPane(object? sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
            await InvokeUiCapabilityAsync("ui.preview-pane", new VisibilityArguments(!ViewModel.IsPreviewPaneVisible));
    }

    private async void ToggleMetadataPanel(object? sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
            await InvokeUiCapabilityAsync("ui.metadata-panel", new VisibilityArguments(!ViewModel.IsMetadataPanelVisible));
    }

    private async void ToggleInfoPanel(object? sender, RoutedEventArgs e)
    {
        if (ViewModel != null)
        {
            var nextVisible = ViewModel.ViewMode == ViewMode.Column
                ? !ViewModel.IsColumnInlinePreviewVisible
                : !ViewModel.IsInfoPanelVisible;
            await InvokeUiCapabilityAsync("ui.info-panel", new VisibilityArguments(nextVisible));
            SyncInfoToggle();
        }
    }

    private async Task InvokeUiCapabilityAsync(string id, object? arguments = null)
    {
        var viewModel = ViewModel;
        if (viewModel == null) return;
        try
        {
            var json = arguments == null ? "{}" : System.Text.Json.JsonSerializer.Serialize(arguments, arguments.GetType(), CopilotJsonContext.Default);
            var result = await App.Services.GetRequiredService<MacExplorer.Copilot.IAppCapabilityRegistry>()
                .ExecuteUiAsync(id, json, viewModel);
            if (!result.Success) viewModel.StatusText = result.Message;
        }
        catch (Exception ex) { viewModel.StatusText = ex.Message; }
    }

    private void ToggleMoreDropdown(object? sender, RoutedEventArgs e)
    {
        var shouldOpen = !MoreDropdown.IsOpen;
        CloseDropdowns();
        if (shouldOpen)
        {
            ViewModel?.NotifyTransientInteractionStarted();
            SyncColumnToggles();
            SyncInfoToggle();
            UpdateActionAvailability();
        }
        MoreDropdown.IsOpen = shouldOpen;
    }

    private void OnMorePanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && MoreDropdown.IsOpen)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
            e.Handled = true;
        }
    }

    private void OpenTagsFromMore(object? sender, RoutedEventArgs e)
    {
        MoreDropdown.IsOpen = false;
        MoreBtn.Focus();
        ToolbarTags.OpenAllTags(MoreBtn);
    }

    public void CloseDropdowns()
    {
        NewDropdown.IsOpen = false;
        SortDropdown.IsOpen = false;
        MoreDropdown.IsOpen = false;
        ToolbarTags.CloseDropdown();
    }

    public void ToggleMenu(ToolbarMenuKind kind)
    {
        if (kind == ToolbarMenuKind.Sort)
        {
            var shouldOpenSort = !SortDropdown.IsOpen;
            CloseDropdowns();
            if (shouldOpenSort) OpenSortDropdown(anchorToMore: !SortButton.IsVisible);
            return;
        }
        var popup = kind switch
        {
            ToolbarMenuKind.New => NewDropdown,
            ToolbarMenuKind.More => MoreDropdown,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };
        var shouldOpen = !popup.IsOpen;
        CloseDropdowns();
        if (shouldOpen && kind == ToolbarMenuKind.More)
        {
            ViewModel?.NotifyTransientInteractionStarted();
            SyncColumnToggles();
            SyncInfoToggle();
            UpdateActionAvailability();
        }
        popup.IsOpen = shouldOpen;
    }

    internal CollectionManagerDialog? ActiveCollectionManager { get; private set; }
    internal Func<CollectionManagerDialog, Window, Task>? PresentCollectionManagerAsync { get; set; }

    private void OnManageCollections(object? sender, RoutedEventArgs e) =>
        _ = OpenCollectionManagerAsync();

    internal async Task OpenCollectionManagerAsync(FileTag? target = null, bool startCreate = false, FileTag? createParent = null, bool startRename = false)
    {
        CloseDropdowns();
        if (ViewModel?.FileTagService is not { } service) return;
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner == null) return;
        var dialog = new CollectionManagerDialog(
            service,
            initialTarget: target ?? (!startCreate ? ViewModel.CurrentTag : null),
            startCreate: startCreate,
            createParent: createParent,
            startRename: startRename,
            navigateAsync: tag => ViewModel.NavigateToTagAsync(tag));
        ActiveCollectionManager = dialog;
        try
        {
            if (PresentCollectionManagerAsync != null)
            {
                await PresentCollectionManagerAsync(dialog, owner);
            }
            else
            {
                using var modalBlock = owner is MainWindow mainWindow
                    ? mainWindow.BlockModalParentInteraction()
                    : null;
                await dialog.ShowDialog(owner);
            }
        }
        finally
        {
            if (ReferenceEquals(ActiveCollectionManager, dialog))
                ActiveCollectionManager = null;
        }
    }

    public bool TryCloseDropdown()
    {
        if (ToolbarTags.IsDropdownOpen)
        {
            ToolbarTags.CloseDropdown(); MoreBtn.Focus(); return true;
        }
        if (MoreDropdown.IsOpen)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
            return true;
        }

        if (SortDropdown.IsOpen)
        {
            SortDropdown.IsOpen = false;
            SortButton.Focus();
            return true;
        }

        if (NewDropdown.IsOpen)
        {
            NewDropdown.IsOpen = false;
            NewBtn.Focus();
            return true;
        }

        return false;
    }

    public void CloseDropdownsFromPointerSource(object? source)
    {
        var visual = source as Visual;
        if (ToolbarTags.ContainsSource(visual)
            || IsInsideVisual(visual, NewBtn)
            || IsInsideVisual(visual, SortButton)
            || IsInsideVisual(visual, MoreBtn)
            || IsInsideVisual(visual, NewDropdown.Child as Visual)
            || IsInsideVisual(visual, SortDropdown.Child as Visual)
            || IsInsideVisual(visual, MoreDropdown.Child as Visual))
            return;

        CloseDropdowns();
    }

    private static bool IsInsideVisual(Visual? visual, Visual? target)
    {
        if (target == null) return false;
        for (; visual != null; visual = visual.GetVisualParent())
            if (ReferenceEquals(visual, target))
                return true;
        return false;
    }

    private void OnDropdownStateChanged(object? sender, EventArgs e)
    {
        NewBtn.Classes.Set("dropdown-open", NewDropdown.IsOpen);
        SortButton.Classes.Set("dropdown-open", SortDropdown.IsOpen);
        if (SortDropdown.IsOpen) SyncSortMenu();
        MoreBtn.Classes.Set("dropdown-open", MoreDropdown.IsOpen);
        if (ReferenceEquals(sender, MoreDropdown) && MoreDropdown.IsOpen)
        {
            SyncColumnToggles();
            SyncInfoToggle();
            UpdateActionAvailability();
            if (MoreBtn.IsFocused)
                FocusInitialMorePanelControl();
        }
        DropdownStateChanged?.Invoke();
    }

    private void OnToolbarTagsDropdownStateChanged() => DropdownStateChanged?.Invoke();

    private void FocusInitialMorePanelControl()
    {
        Control? target = null;
        if (_overflowActionsSection?.IsVisible == true && _overflowActions != null)
            target = _overflowActions.Children.OfType<Button>().FirstOrDefault(b => b.IsVisible && b.IsEffectivelyEnabled);
        if (target == null && _viewModeOverflowSection?.IsVisible == true)
            target = _viewModeOverflowSection.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault(b => b.IsChecked == true && b.IsEffectivelyEnabled)
                ?? _viewModeOverflowSection.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        if (target == null && _overflowChipsRow?.IsVisible == true)
            target = _overflowChipsRow.Children.OfType<Button>().FirstOrDefault(b => b.IsVisible && b.IsEffectivelyEnabled);
        if (target == null && _tagsOverflowButton is { IsVisible: true, IsEffectivelyEnabled: true })
            target = _tagsOverflowButton;
        if (target == null && _columnsSection?.IsVisible == true)
            target = _showModifiedColumn;
        target ??= _manageCollectionsButton;
        target?.Focus();
    }

    private async void OnConnectRemoteServer(object? sender, RoutedEventArgs e)
    {
        MoreDropdown.IsOpen = false;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not Window window) return;

        var dialog = new RemoteConnectionDialog();
        using var modalBlock = window is MainWindow mainWindow
            ? mainWindow.BlockModalParentInteraction()
            : null;
        var result = await dialog.ShowDialog<RemoteServerInfo?>(window);
        if (result != null && dialog.Connected && ViewModel != null)
        {
            if (dialog.NavigationPath != null) await ViewModel.NavigateToAsync(dialog.NavigationPath);
            else await ViewModel.ConnectToServerAsync(result);
        }
    }

    private async void OnBatchRename(object? sender, RoutedEventArgs e)
    {
        MoreDropdown.IsOpen = false;

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not Window window || ViewModel?.CanBatchRename != true) return;

        var dialog = new BatchRenameDialog();
        using var modalBlock = window is MainWindow mainWindow
            ? mainWindow.BlockModalParentInteraction()
            : null;
        await dialog.ShowDialogAsync(window, ViewModel);
    }
}
