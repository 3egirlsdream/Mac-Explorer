using MacExplorer.ViewModels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using MacExplorer.Assets;
using MacExplorer.Models;

namespace MacExplorer.Views;

public partial class FileListView
{
    private SortField _openFilterColumn;
    private Button? _filterAnchor;
    private bool _updatingFilterOptions;

    private void UpdateSortHeaders()
    {
        UpdateHeader(SortField.Name, MacExplorer.Services.Impl.LocalizationText.Get("名称"), NameSortButton, NameSortIcon, NameFilterButton, NameFilterIcon);
        UpdateHeader(SortField.Modified, MacExplorer.Services.Impl.LocalizationText.Get("修改日期"), ModifiedSortButton, ModifiedSortIcon, ModifiedFilterButton, ModifiedFilterIcon);
        UpdateHeader(SortField.Size, MacExplorer.Services.Impl.LocalizationText.Get("大小"), SizeSortButton, SizeSortIcon, SizeFilterButton, SizeFilterIcon);
        UpdateHeader(SortField.Type, MacExplorer.Services.Impl.LocalizationText.Get("类型"), TypeSortButton, TypeSortIcon, TypeFilterButton, TypeFilterIcon);
        UpdateHeader(SortField.Created, MacExplorer.Services.Impl.LocalizationText.Get("创建日期"), CreatedSortButton, CreatedSortIcon, null, null);
        UpdateHeader(SortField.Extension, MacExplorer.Services.Impl.LocalizationText.Get("扩展名"), ExtensionSortButton, ExtensionSortIcon, null, null);
    }

    private void UpdateHeader(SortField field, string label, Button sort, PathIcon direction, Button? filter, PathIcon? filterIcon)
    {
        var active = ViewModel?.SortField == field;
        var ascending = ViewModel?.SortAscending != false;
        sort.Classes.Set("sorted", active);
        direction.Data = active ? ascending ? FileListHeaderIcons.SortUp : FileListHeaderIcons.SortDown : FileListHeaderIcons.Sort;
        var sortTip = active ? $"{label} · {(ascending ? MacExplorer.Services.Impl.LocalizationText.Get("正序") : MacExplorer.Services.Impl.LocalizationText.Get("倒序"))}，{MacExplorer.Services.Impl.LocalizationText.Get("点击切换")}" : MacExplorer.Services.Impl.LocalizationText.Get("按{0}正序排列", label);
        ToolTip.SetTip(sort, sortTip);
        AutomationProperties.SetName(sort, sortTip);

        if (filter == null || filterIcon == null) return;
        var count = ViewModel?.ColumnFilters.Selection(field).Count ?? 0;
        var hasName = field == SortField.Name && !string.IsNullOrWhiteSpace(ViewModel?.FileNameFilter);
        var filtered = count > 0 || hasName;
        filter.Classes.Set("filtered", filtered);
        filterIcon.Data = filtered ? FileListHeaderIcons.Filter : FileListHeaderIcons.ChevronDown;
        var tip = filtered ? $"筛选{label} · 已选 {count} 项{(hasName ? "，含文件名条件" : "")}" : $"筛选{label}";
        ToolTip.SetTip(filter, tip);
        AutomationProperties.SetName(filter, tip);
    }

    private void OnHeaderSortClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: SortField field }) ViewModel?.SetSort(field);
        e.Handled = true;
    }

    private void OnColumnFilterClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SortField field } anchor || ViewModel == null) return;
        if (ColumnFilterPopup.IsOpen && _filterAnchor == anchor)
        {
            ColumnFilterPopup.IsOpen = false;
            return;
        }

        CloseHeaderPopups();
        ViewModel.NotifyTransientInteractionStarted();
        _openFilterColumn = field;
        _filterAnchor = anchor;
        ColumnFilterTitle.Text = field switch
        {
            SortField.Name => MacExplorer.Services.Impl.LocalizationText.Get("名称 · 首字母范围"),SortField.Modified => MacExplorer.Services.Impl.LocalizationText.Get("修改日期 · 日期分组"),SortField.Size => MacExplorer.Services.Impl.LocalizationText.Get("大小 · 大小范围"),_ => MacExplorer.Services.Impl.LocalizationText.Get("类型 · 文件后缀")
        };
        RefreshColumnFilterOptions(rebuild: true);
        ColumnFilterPopup.PlacementTarget = anchor;
        ColumnFilterPopup.IsOpen = true;
        anchor.Classes.Set("filter-open", true);
        ColumnFilterOptions.Children.OfType<CheckBox>().FirstOrDefault()?.Focus();
        e.Handled = true;
    }

    private void RefreshColumnFilterOptions(bool rebuild = false)
    {
        if (ViewModel == null || !rebuild && !ColumnFilterPopup.IsOpen) return;
        var options = ViewModel.GetColumnFilterOptions(_openFilterColumn);
        _updatingFilterOptions = true;
        try
        {
            var checks = ColumnFilterOptions.Children.OfType<CheckBox>().ToArray();
            if (rebuild || !checks.Select(check => (string)check.Tag!).SequenceEqual(options.Select(option => option.Key)))
            {
                ColumnFilterOptions.Children.Clear();
                foreach (var option in options)
                {
                    var label = new TextBlock { Text = option.Label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                    var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Opacity = 0.6, Margin = new Thickness(12, 0, 0, 0) };
                    var content = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
                    content.Children.Add(label);
                    Grid.SetColumn(count, 1);
                    content.Children.Add(count);
                    var check = new CheckBox { Tag = option.Key, Content = content, IsChecked = option.IsSelected };
                    check.Classes.Add("file-filter-option");
                    check.IsCheckedChanged += OnColumnFilterOptionChanged;
                    ColumnFilterOptions.Children.Add(check);
                }
                checks = ColumnFilterOptions.Children.OfType<CheckBox>().ToArray();
            }
            for (var index = 0; index < options.Count; index++)
            {
                var option = options[index];
                var check = checks[index];
                check.IsChecked = option.IsSelected;
                ((TextBlock)((Grid)check.Content!).Children[1]).Text = option.Count.ToString("N0");
                AutomationProperties.SetName(check, MacExplorer.Services.Impl.LocalizationText.Get("{0}，{1} 项", option.Label, option.Count));
            }
            ColumnFilterResult.Text = MacExplorer.Services.Impl.LocalizationText.Get("显示 {0:N0} 项", ViewModel.Entries.Count);
        }
        finally { _updatingFilterOptions = false; }
    }

    private void OnColumnFilterOptionChanged(object? sender, RoutedEventArgs e)
    {
        if (!_updatingFilterOptions && sender is CheckBox { Tag: string key } check)
            ViewModel?.SetColumnFilter(_openFilterColumn, key, check.IsChecked == true);
    }

    private void OnClearColumnFilter(object? sender, RoutedEventArgs e) => ViewModel?.ClearColumnFilter(_openFilterColumn);
    private void OnClearAllColumnFilters(object? sender, RoutedEventArgs e) => ViewModel?.ClearFileListFilters();

    private void OnColumnFilterDone(object? sender, RoutedEventArgs e)
    {
        ColumnFilterPopup.IsOpen = false;
    }

    private void OnColumnFilterClosed(object? sender, EventArgs e)
    {
        _filterAnchor?.Classes.Set("filter-open", false);
        _filterAnchor = null;
        RequestFileListFocus();
    }

    private void OnColumnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ColumnFilterPopup.IsOpen = false;
        }
        // Keep file operations and FastList navigation out of the checkbox popup.
        e.Handled = e.Key != Key.Tab;
    }

    private MacExplorer.Services.Impl.FileListColumn? _dragPendingColumn;
    private MacExplorer.Services.Impl.FileListColumn? _draggingColumn;
    private Point _dragColumnStartPoint;
    private int _dragTargetInsertIndex = -1;
    private ContextMenu? _headerContextMenu;

    private void InitializeColumnHeaderInteractions()
    {
        ListHeaderGrid.AddHandler(PointerPressedEvent, OnHeaderDragPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        ListHeaderGrid.AddHandler(PointerMovedEvent, OnHeaderDragMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        ListHeaderGrid.AddHandler(PointerReleasedEvent, OnHeaderDragReleased, RoutingStrategies.Tunnel, handledEventsToo: true);
        ListHeaderGrid.AddHandler(PointerCaptureLostEvent, OnHeaderDragCaptureLost, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private MacExplorer.Services.Impl.FileListColumn? ColumnAtHeaderCell(Visual? source)
    {
        for (var visual = source; visual != null && !ReferenceEquals(visual, ListHeaderGrid); visual = visual.GetVisualParent())
        {
            for (var i = 0; i < _columnHeaders.Length; i++)
                if (ReferenceEquals(visual, _columnHeaders[i]))
                    return (MacExplorer.Services.Impl.FileListColumn)i;
            for (var i = 0; i < _columnResizeHandles.Length; i++)
                if (ReferenceEquals(visual, _columnResizeHandles[i]))
                    return (MacExplorer.Services.Impl.FileListColumn)i;
        }
        return null;
    }

    private bool IsWithinResizeOrFilter(Visual? source)
    {
        for (var visual = source; visual != null && !ReferenceEquals(visual, ListHeaderGrid); visual = visual.GetVisualParent())
        {
            if (_columnResizeHandles.Contains(visual)) return true;
            if (visual is Button button && button.Classes.Contains("file-header-filter")) return true;
        }
        return false;
    }

    private void OnHeaderDragPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(ListHeaderGrid).Properties.IsLeftButtonPressed || _resizingColumn != null)
            return;
        var source = e.Source as Visual;
        if (IsWithinResizeOrFilter(source)) return;
        if (ColumnAtHeaderCell(source) is not { } column) return;
        _dragPendingColumn = column;
        _draggingColumn = null;
        _dragTargetInsertIndex = -1;
        _dragColumnStartPoint = e.GetPosition(ListHeaderGrid);
    }

    private void OnHeaderDragMoved(object? sender, PointerEventArgs e)
    {
        if (_dragPendingColumn is not { } column) return;
        var current = e.GetPosition(ListHeaderGrid);
        if (_draggingColumn == null)
        {
            if (Math.Abs(current.X - _dragColumnStartPoint.X) < 6) return;
            _draggingColumn = column;
            _columnHeaders[(int)column].Opacity = 0.5;
            e.Pointer.Capture(ListHeaderGrid);
        }

        UpdateColumnDropIndicator(current.X);
        e.Handled = true;
    }

    private void UpdateColumnDropIndicator(double pointerX)
    {
        var service = _columnLayoutService;
        var order = service?.ColumnOrder ?? MacExplorer.Services.Impl.FileListColumnLayoutService.DefaultOrder;
        var x = 0d;
        var indicatorX = 0d;
        var insertIndex = order.Count;
        var found = false;
        for (var i = 0; i < order.Count; i++)
        {
            var col = order[i];
            var width = _effectiveColumnWidths[col];
            if (width <= 0) continue;
            var outerWidth = col == MacExplorer.Services.Impl.FileListColumn.Name ? width + MacExplorer.Controls.FastFileList.IconSlot : width;
            if (!found && pointerX < x + outerWidth / 2)
            {
                indicatorX = x;
                insertIndex = i;
                found = true;
            }
            x += outerWidth;
        }
        if (!found) indicatorX = x;
        _dragTargetInsertIndex = insertIndex;
        Canvas.SetLeft(ColumnDropIndicator, Math.Max(0, indicatorX + _headerScrollTransform.X - 1));
        ColumnDropIndicator.IsVisible = true;
    }

    private void OnHeaderDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggingColumn is { } dragged && _dragTargetInsertIndex >= 0)
        {
            var target = _dragTargetInsertIndex;
            CancelColumnReorder();
            if (e.Pointer.Captured == ListHeaderGrid)
                e.Pointer.Capture(null);
            _columnLayoutService?.MoveColumn(dragged, target);
            e.Handled = true;
            return;
        }
        CancelColumnReorder();
    }

    private void OnHeaderDragCaptureLost(object? sender, PointerCaptureLostEventArgs e) => CancelColumnReorder();

    private bool CancelColumnReorder()
    {
        var wasDragging = _draggingColumn != null;
        if (_draggingColumn is { } dragged)
            _columnHeaders[(int)dragged].Opacity = 1;
        _dragPendingColumn = null;
        _draggingColumn = null;
        _dragTargetInsertIndex = -1;
        ColumnDropIndicator.IsVisible = false;
        return wasDragging;
    }

    private void OnHeaderContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_columnLayoutService is not { } service) return;
        e.Handled = true;
        CloseHeaderPopups();
        DismissContextMenu();
        _headerContextMenu?.Close();

        var clickedColumn = ColumnAtHeaderCell(e.Source as Visual);
        var menu = new ContextMenu();
        foreach (var column in MacExplorer.Services.Impl.FileListColumnLayoutService.Columns)
        {
            var col = column;
            var item = new MenuItem
            {
                Header = GetColumnDisplayName(col),
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = service.IsVisible(col),
                IsEnabled = col != MacExplorer.Services.Impl.FileListColumn.Name
            };
            ContextMenuPopupStyler.Attach(item);
            item.Click += (_, _) => service.SetVisible(col, !service.IsVisible(col));
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        if (clickedColumn is { } targetColumn && service.IsVisible(targetColumn))
        {
            var fitOne = new MenuItem { Header = MacExplorer.Services.Impl.LocalizationText.Get("自动调整此列宽度") };
            ContextMenuPopupStyler.Attach(fitOne);
            fitOne.Click += (_, _) => AutoFitColumn(targetColumn);
            menu.Items.Add(fitOne);
        }

        var fitAll = new MenuItem { Header = MacExplorer.Services.Impl.LocalizationText.Get("自动调整所有列宽度") };
        ContextMenuPopupStyler.Attach(fitAll);
        fitAll.Click += (_, _) => AutoFitAllColumns();
        menu.Items.Add(fitAll);

        menu.Items.Add(new Separator());
        var resetAll = new MenuItem { Header = MacExplorer.Services.Impl.LocalizationText.Get("恢复默认列布局") };
        ContextMenuPopupStyler.Attach(resetAll);
        resetAll.Click += (_, _) => service.ResetAllLayout();
        menu.Items.Add(resetAll);

        _headerContextMenu = menu;
        menu.Closed += (_, _) => { if (ReferenceEquals(_headerContextMenu, menu)) _headerContextMenu = null; };
        menu.Open(ListHeaderPanel);
    }

    internal static string GetColumnDisplayName(MacExplorer.Services.Impl.FileListColumn column) => column switch
    {
        MacExplorer.Services.Impl.FileListColumn.Name => MacExplorer.Services.Impl.LocalizationText.Get("名称"),
        MacExplorer.Services.Impl.FileListColumn.Modified => MacExplorer.Services.Impl.LocalizationText.Get("修改日期"),
        MacExplorer.Services.Impl.FileListColumn.Size => MacExplorer.Services.Impl.LocalizationText.Get("大小"),
        MacExplorer.Services.Impl.FileListColumn.Type => MacExplorer.Services.Impl.LocalizationText.Get("种类"),
        MacExplorer.Services.Impl.FileListColumn.Created => MacExplorer.Services.Impl.LocalizationText.Get("创建日期"),
        MacExplorer.Services.Impl.FileListColumn.Extension => MacExplorer.Services.Impl.LocalizationText.Get("扩展名"),
        _ => column.ToString()
    };

    private double MeasureHeaderMinWidth(MacExplorer.Services.Impl.FileListColumn column)
    {
        var label = GetColumnDisplayName(column);
        var hasFilter = column is MacExplorer.Services.Impl.FileListColumn.Name
            or MacExplorer.Services.Impl.FileListColumn.Modified
            or MacExplorer.Services.Impl.FileListColumn.Size
            or MacExplorer.Services.Impl.FileListColumn.Type;
        using var layout = new Avalonia.Media.TextFormatting.TextLayout(
            label,
            new Typeface(FontFamily, weight: FontWeight.SemiBold),
            12,
            Brushes.Black,
            textWrapping: TextWrapping.NoWrap,
            maxWidth: double.PositiveInfinity,
            maxLines: 1);
        return Math.Ceiling(layout.WidthIncludingTrailingWhitespace) + (hasFilter ? 58 : 34);
    }

    private void AutoFitColumn(MacExplorer.Services.Impl.FileListColumn column)
    {
        if (_columnLayoutService is not { } service) return;
        var fitted = FastList.MeasureAutoFitColumnWidth(column, MeasureHeaderMinWidth(column));
        service.SetWidth(column, fitted);
    }

    private void AutoFitAllColumns()
    {
        if (_columnLayoutService is not { } service) return;
        foreach (var column in MacExplorer.Services.Impl.FileListColumnLayoutService.Columns)
        {
            if (!service.IsVisible(column)) continue;
            var fitted = FastList.MeasureAutoFitColumnWidth(column, MeasureHeaderMinWidth(column));
            service.SetWidth(column, fitted);
        }
    }
}
