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
    private readonly (Border Host, Button InMore)[] _fileActions;
    private double _viewModeNaturalWidth;
    private double _sortNaturalWidth;
    private double _infoNaturalWidth;

    public bool IsAnyDropdownOpen => NewDropdown.IsOpen || SortDropdown.IsOpen || MoreDropdown.IsOpen || ToolbarTags.IsDropdownOpen;

    // Callback to open settings dialog via MainWindow
    public Action? OpenSettingsCallback { get; set; }

    public FinderToolbar()
    {
        InitializeComponent();
        _fileActions =
        [
            (CutButtonHost, CutOverflowButton),
            (CopyButtonHost, CopyOverflowButton),
            (PasteButtonHost, PasteOverflowButton),
            (DeleteButtonHost, DeleteOverflowButton),
            (HomeButtonHost, HomeOverflowButton)
        ];
        ViewModeSliderThumb.RenderTransform = _viewModeThumbTransform;
        ToolbarTags.PropertyChanged += (_, change) =>
        {
            if (change.Property == IsVisibleProperty)
                InvalidateMeasure();
        };
        ToolbarTags.Opening += CloseDropdowns;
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

    private FileListViewModel? ViewModel => DataContext as FileListViewModel;
    private async void ShowRemoteEdits(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is Window owner && App.Services?.GetService<IRemoteFileEditService>() is { } edits)
            await new RemoteEditDialog(edits).ShowDialog(owner);
    }
    private async void ResetDirectoryPreferences(object? sender, RoutedEventArgs e)
    { CloseDropdowns(); if (ViewModel != null) await ViewModel.ResetDirectoryPreferencesAsync(); }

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
        foreach (var (host, _) in _fileActions)
        {
            widthWithFileActions += InlineActions.Spacing + Width(host.Child!);
            if (widthWithFileActions > availableSize.Width)
                break;
            inlineActionCount++;
        }
        var hasOverflowActions = inlineActionCount < _fileActions.Length;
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

        if (!showTagsInMore && TagsOverflowButton.IsFocused)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
        }
        if (showInfoInline && InfoOverflowButton.IsFocused)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
        }
        if (showSortInline && SortOverflowButton.IsFocused)
        {
            MoreDropdown.IsOpen = false;
            MoreBtn.Focus();
        }
        if (showViewModeInline && ViewModeOverflowSection.IsKeyboardFocusWithin)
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

        for (var index = 0; index < _fileActions.Length; index++)
        {
            var (host, inMore) = _fileActions[index];
            var showInline = index < inlineActionCount;
            if (showInline && inMore.IsFocused)
            {
                MoreDropdown.IsOpen = false;
                MoreBtn.Focus();
            }
            if (!showInline && host.IsKeyboardFocusWithin)
                MoreBtn.Focus();

            host.IsVisible = showInline;
            inMore.IsVisible = !showInline;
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
        OverflowActionsSection.IsVisible = hasOverflowActions;
        InlineTagsHost.IsVisible = showTagsInline;
        TagsOverflowButton.IsVisible = showTagsInMore;

        InfoButton.IsVisible = showInfoInline;
        SortButton.IsVisible = showSortInline;
        ViewModeControls.IsVisible = showViewModeInline;

        ViewModeOverflowSection.IsVisible = showViewModeInMore;
        SortOverflowButton.IsVisible = showSortInMore;
        InfoOverflowButton.IsVisible = showInfoInMore;
        OverflowChipsRow.IsVisible = showSortInMore || showInfoInMore;
        if (showSortInMore && showInfoInMore)
        {
            Grid.SetColumn(SortOverflowButton, 0);
            Grid.SetColumnSpan(SortOverflowButton, 1);
            Grid.SetColumn(InfoOverflowButton, 1);
            Grid.SetColumnSpan(InfoOverflowButton, 1);
        }
        else if (showSortInMore)
        {
            Grid.SetColumn(SortOverflowButton, 0);
            Grid.SetColumnSpan(SortOverflowButton, 2);
        }
        else if (showInfoInMore)
        {
            Grid.SetColumn(InfoOverflowButton, 0);
            Grid.SetColumnSpan(InfoOverflowButton, 2);
        }

        UpdateToolsGridLayout(showTagsInMore);
        return base.MeasureOverride(availableSize);
    }

    private void UpdateToolsGridLayout(bool showTagsInMore)
    {
        if (showTagsInMore)
        {
            Grid.SetRow(TagsOverflowButton, 0);
            Grid.SetColumn(TagsOverflowButton, 0);
            Grid.SetRow(ManageCollectionsButton, 0);
            Grid.SetColumn(ManageCollectionsButton, 1);
            Grid.SetRow(BatchRenameButton, 1);
            Grid.SetColumn(BatchRenameButton, 0);
            Grid.SetRow(ConnectServerButton, 1);
            Grid.SetColumn(ConnectServerButton, 1);
            Grid.SetColumnSpan(ConnectServerButton, 1);
            ConnectServerChevron.IsVisible = false;
        }
        else
        {
            Grid.SetRow(ManageCollectionsButton, 0);
            Grid.SetColumn(ManageCollectionsButton, 0);
            Grid.SetRow(BatchRenameButton, 0);
            Grid.SetColumn(BatchRenameButton, 1);
            Grid.SetRow(ConnectServerButton, 1);
            Grid.SetColumn(ConnectServerButton, 0);
            Grid.SetColumnSpan(ConnectServerButton, 2);
            ConnectServerChevron.IsVisible = true;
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
        if (ReferenceEquals(sender, CutOverflowButton)) MoreDropdown.IsOpen = false;
        ViewModel?.CutSelected();
    }

    private void CopySelected(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, CopyOverflowButton)) MoreDropdown.IsOpen = false;
        ViewModel?.CopySelected();
    }

    private async void PasteItems(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, PasteOverflowButton)) MoreDropdown.IsOpen = false;
        if (ViewModel != null) await ViewModel.PasteAsync();
    }

    private void DeleteSelected(object? sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, DeleteOverflowButton)) MoreDropdown.IsOpen = false;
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
            or nameof(FileListViewModel.SortPriority) or nameof(FileListViewModel.GroupField)
            or nameof(FileListViewModel.GlobalFoldersFirstEnabled))
            Dispatcher.UIThread.Post(SyncSortMenu);
        if (e.PropertyName is nameof(FileListViewModel.StatusSummaryText) or nameof(FileListViewModel.CutPaths)
            or nameof(FileListViewModel.IsHomePage) or nameof(FileListViewModel.CurrentPath)
            or nameof(FileListViewModel.CanModifyArchive) or nameof(FileListViewModel.HasPasteableContent))
            Dispatcher.UIThread.Post(UpdateActionAvailability);
    }

    private void SyncColumnToggles()
    {
        var showColumns = ViewModel is { ViewMode: ViewMode.List or ViewMode.Tree };
        ColumnsSection.IsVisible = showColumns;
        var hidden = (_columnLayoutService ?? ViewModel?.ColumnLayoutService)?.HiddenColumns ?? FileListColumns.None;
        ShowModifiedColumn.IsChecked = (hidden & FileListColumns.Modified) == 0;
        ShowSizeColumn.IsChecked = (hidden & FileListColumns.Size) == 0;
        ShowTypeColumn.IsChecked = (hidden & FileListColumns.Type) == 0;
    }

    private void SyncInfoToggle()
        => InfoOverflowButton.IsChecked = ViewModel is { ViewMode: ViewMode.Column } vm
            ? vm.IsColumnInlinePreviewVisible
            : ViewModel?.IsInfoPanelVisible == true;

    private void OnListColumnToggled(object? sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton { Tag: string tag } toggle && Enum.TryParse<FileListColumn>(tag, out var column))
            (_columnLayoutService ?? ViewModel?.ColumnLayoutService)?.SetVisible(column, toggle.IsChecked == true);
    }

    private void SyncViewModeToggles() => SyncViewModeToggles(animate: true);

    private void SyncViewModeToggles(bool animate)
    {
        var viewMode = ViewModel?.ViewMode;
        GridViewToggle.IsChecked = GridOverflowToggle.IsChecked = viewMode == ViewMode.Grid;
        ListViewToggle.IsChecked = ListOverflowToggle.IsChecked = viewMode == ViewMode.List;
        TreeViewToggle.IsChecked = TreeOverflowToggle.IsChecked = viewMode == ViewMode.Tree;
        ColumnViewToggle.IsChecked = ColumnOverflowToggle.IsChecked = viewMode == ViewMode.Column;
        GalleryViewToggle.IsChecked = GalleryOverflowToggle.IsChecked = viewMode == ViewMode.Gallery;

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
        BatchRenameButton.IsEnabled = ViewModel?.CanBatchRename == true;
        var archive = ViewModel?.IsArchiveView == true;
        var canModify = !archive || ViewModel?.CanModifyArchive == true;
        CutButton.IsEnabled = CutOverflowButton.IsEnabled = hasSelection && !archive;
        CopyButton.IsEnabled = CopyOverflowButton.IsEnabled = ViewModel?.CanCopySelection == true;
        DeleteButton.IsEnabled = DeleteOverflowButton.IsEnabled = hasSelection && canModify;
        PasteButton.IsEnabled = PasteOverflowButton.IsEnabled = canModify && ViewModel?.HasPasteableContent == true;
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
        if (ViewModel is not { } viewModel) return;
        var directionTag = viewModel.SortAscending ? "Ascending" : "Descending";
        foreach (var button in SortDropdown.Child!.GetLogicalDescendants().OfType<Button>())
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
        var globalButton = SortDropdown.Child!.GetLogicalDescendants().OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("sort-global-folders"));
        if (globalButton != null)
        {
            globalButton.Classes.Set("selected", viewModel.GlobalFoldersFirstEnabled);
            globalButton.Classes.Set("active", viewModel.GlobalFoldersFirstEnabled);
        }
    }

    private void ToggleGlobalFoldersFirst(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } viewModel) return;
        viewModel.SetGlobalFoldersFirst(!viewModel.GlobalFoldersFirstEnabled);
        SyncSortMenu();
    }

    private async void SelectPriorityField(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value } && Enum.TryParse<SortPriority>(value, out var priority)
            && ViewModel is { } viewModel)
        {
            if (priority != SortPriority.Folders && viewModel.GlobalFoldersFirstEnabled)
                viewModel.SetGlobalFoldersFirst(false);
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
        if (ReferenceEquals(sender, HomeOverflowButton)) MoreDropdown.IsOpen = false;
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
    }

    private void FocusInitialMorePanelControl()
    {
        Control? target = null;
        if (OverflowActionsSection.IsVisible)
            target = OverflowActions.Children.OfType<Button>().FirstOrDefault(b => b.IsVisible && b.IsEffectivelyEnabled);
        if (target == null && ViewModeOverflowSection.IsVisible)
            target = ViewModeOverflowSection.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault(b => b.IsChecked == true && b.IsEffectivelyEnabled)
                ?? ViewModeOverflowSection.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault(b => b.IsEffectivelyVisible && b.IsEffectivelyEnabled);
        if (target == null && OverflowChipsRow.IsVisible)
            target = OverflowChipsRow.Children.OfType<Button>().FirstOrDefault(b => b.IsVisible && b.IsEffectivelyEnabled);
        if (target == null && TagsOverflowButton.IsVisible && TagsOverflowButton.IsEffectivelyEnabled)
            target = TagsOverflowButton;
        if (target == null && ColumnsSection.IsVisible)
            target = ShowModifiedColumn;
        target ??= ManageCollectionsButton;
        target.Focus();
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
