using System.Collections;
using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    // ── Scoped Data Template Loop (`repeat`) ─────────────────────────────────

    private Control BuildRepeat(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var template = node.Template ?? (node.Children is { Length: > 0 } ? node.Children[0] : null);
        var layoutMode = GetString(node, "layout", "column").ToLowerInvariant();
        double gap = node.Style?.Gap ?? GetDouble(node, "gap", GetDouble(node, "spacing", 6));

        Panel hostPanel = layoutMode switch
        {
            "row" => new StackPanel { Orientation = Orientation.Horizontal, Spacing = gap },
            "flex" => new PluginFlexPanel
            {
                Orientation = string.Equals(GetString(node, "direction", "row"), "column", StringComparison.OrdinalIgnoreCase)
                    ? Orientation.Vertical : Orientation.Horizontal,
                Wrap = GetBool(node, "wrap", false),
                Justify = GetString(node, "justify", "start"),
                AlignItems = GetString(node, "alignItems", "stretch"),
                ColumnGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap),
                RowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap)
            },
            "wrap" => new PluginFlexPanel
            {
                Orientation = Orientation.Horizontal,
                Wrap = true,
                ColumnGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap),
                RowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap)
            },
            "responsive_grid" => new PluginResponsiveGrid
            {
                MinItemWidth = GetDouble(node, "minItemWidth", 180),
                MinColumns = TryGetInt(node, "minColumns", out var mc) ? mc : 1,
                MaxColumns = TryGetInt(node, "maxColumns", out var xc) ? xc : 8,
                FixedColumns = TryGetInt(node, "columns", out var fc) ? fc : 0,
                ColumnGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap),
                RowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap),
                ItemAspectRatio = GetDouble(node, "itemAspectRatio", 0)
            },
            _ => new StackPanel { Orientation = Orientation.Vertical, Spacing = gap }
        };

        string emptyText = GetString(node, "emptyText", "");
        var emptyBlock = new TextBlock
        {
            Text = emptyText,
            Classes = { "settings-description" },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(12, 16),
            IsVisible = false
        };

        var root = new Panel { Children = { hostPanel, emptyBlock } };
        string keyField = GetString(node, "keyField", "id");
        bool scrollable = GetBool(node, "scrollable", false);

        var itemsCache = new Dictionary<string, (JsonElement Item, int Index, int Count, Control Control, PluginRenderScope ItemScope)>(StringComparer.Ordinal);

        JsonElement? GetItemsElement()
        {
            if (TryGetBinding(node, "items", out var b) && b != null)
                return _model.EvaluateV2Element(b, bindingScope);
            if (node.Props != null && node.Props.TryGetValue("items", out var staticItems))
                return staticItems;
            return null;
        }

        void Rebuild()
        {
            var el = GetItemsElement();
            if (template == null || el is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() == 0)
            {
                foreach (var cached in itemsCache.Values) cached.ItemScope.Dispose();
                itemsCache.Clear();
                hostPanel.Children.Clear();
                emptyBlock.IsVisible = !string.IsNullOrEmpty(emptyText);
                return;
            }

            emptyBlock.IsVisible = false;
            var nextCache = new Dictionary<string, (JsonElement, int, int, Control, PluginRenderScope)>(StringComparer.Ordinal);
            var seenKeys = new Dictionary<string, int>(StringComparer.Ordinal);
            var ordered = new List<Control>(arr.GetArrayLength());
            int count = arr.GetArrayLength();
            int index = 0;

            foreach (var item in arr.EnumerateArray())
            {
                string? rawId = item.ValueKind == JsonValueKind.Object ? GetJsonString(item, keyField) : null;
                seenKeys.TryGetValue(rawId ?? "", out var occ);
                seenKeys[rawId ?? ""] = occ + 1;
                var cacheKey = string.IsNullOrEmpty(rawId) ? $"__idx:{index}" : $"k:{rawId}:{occ}";

                if (itemsCache.TryGetValue(cacheKey, out var cached)
                    && cached.Index == index
                    && cached.Count == count
                    && PluginDataModel.JsonEquals(cached.Item, item))
                {
                    nextCache[cacheKey] = cached;
                    itemsCache.Remove(cacheKey);
                    ordered.Add(cached.Control);
                }
                else
                {
                    var itemScope = scope.CreateChild();
                    var dataScope = new PluginBindingScope(item.Clone(), index, count, bindingScope, rawId);
                    var itemCtrl = RenderNode(template, itemScope, dataScope, hostPanel);
                    nextCache[cacheKey] = (item.Clone(), index, count, itemCtrl, itemScope);
                    ordered.Add(itemCtrl);
                }
                index++;
            }

            foreach (var stale in itemsCache.Values)
                stale.ItemScope.Dispose();
            itemsCache = nextCache;

            hostPanel.Children.Clear();
            foreach (var c in ordered)
                hostPanel.Children.Add(c);
        }

        scope.Add(new DisposableAction(() =>
        {
            foreach (var c in itemsCache.Values) c.ItemScope.Dispose();
            itemsCache.Clear();
        }));

        Rebuild();
        if (TryGetBinding(node, "items", out var itemsBinding) && itemsBinding != null)
            SubscribeBinding(itemsBinding, scope, Rebuild);

        Control result = scrollable
            ? new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = layoutMode is "row" ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
                Content = root
            }
            : root;
        return WrapOptionalContainer(result, node, scope, bindingScope);
    }

    // ── Data Table (`table`) ─────────────────────────────────────────────────

    private sealed record TableColumnSpec(
        string Key,
        string Title,
        string WidthSpec,
        bool Sortable,
        string Align,
        PluginUiV2Node? CellTemplate);

    private Control BuildTable(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var columns = ParseTableColumns(node);
        if (columns.Count == 0 && !TryGetBinding(node, "columns", out _))
            return new TextBlock { Text = GetString(node, "emptyText", ""), Classes = { "settings-description" } };

        string? sortKeyBound = GetBindingPath(node, "sortKey");
        string? sortDirBound = GetBindingPath(node, "sortDirection");
        string? selectedBound = GetBindingPath(node, "selectedId");
        string sortKey = sortKeyBound != null ? (_model.Get(sortKeyBound, bindingScope)?.GetString() ?? "") : GetString(node, "sortKey", "");
        string sortDir = sortDirBound != null ? (_model.Get(sortDirBound, bindingScope)?.GetString() ?? "asc") : GetString(node, "sortDirection", "asc");
        string selectedId = selectedBound != null ? (_model.Get(selectedBound, bindingScope)?.GetString() ?? "") : GetString(node, "selectedId", "");

        string variant = GetString(node, "variant", "");
        bool isExcel = string.Equals(variant, "excel", StringComparison.OrdinalIgnoreCase);
        bool selectableText = GetBool(node, "selectableText", isExcel);
        bool allowHScroll = string.Equals(GetString(node, "horizontalScroll", isExcel ? "auto" : "disabled"), "auto", StringComparison.OrdinalIgnoreCase);

        if (TryGetBinding(node, "columns", out var initColsBind) && initColsBind != null
            && _model.EvaluateV2Element(initColsBind, bindingScope) is { ValueKind: JsonValueKind.Array } initColsArr)
        {
            columns = ParseTableColumnsFromElement(initColsArr);
        }

        var colDefs = new ColumnDefinitions(columns.Count == 0 ? "*" : string.Join(",", columns.Select(c => c.WidthSpec)));
        var headerGrid = new Grid
        {
            ColumnDefinitions = colDefs,
            Margin = isExcel ? new Thickness(0) : new Thickness(8, 0),
            HorizontalAlignment = allowHScroll ? HorizontalAlignment.Left : HorizontalAlignment.Stretch
        };
        var tableGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        var activeRowGrids = new Dictionary<int, Grid>();
        double currentViewportWidth = 0;
        double currentScrollbarReserve = 0;
        double[] resolvedPixelWidths = [];
        double currentTotalColsWidth = 0;
        var customColumnWidths = new Dictionary<string, double>(StringComparer.Ordinal);
        string lastColumnsSignature = string.Join("|", columns.Select(c => c.Key));
        var currentRows = new List<JsonElement>();
        int minDataCol = (columns.Count > 0 && columns[0].Key == "_row") ? 1 : 0;
        (int Row, int Col)? selAnchor = null;
        (int Row, int Col)? selEnd = null;
        bool isDraggingCells = false;
        bool dragMoved = false;
        var excelCellMap = new Dictionary<(int Row, int Col), Border>();
        int contextRow = -1;
        (int MinR, int MaxR, int MinC, int MaxC)? previousBounds = null;
        var sortIndicators = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var headerScopes = new List<PluginRenderScope>();

        (int MinR, int MaxR, int MinC, int MaxC)? GetSelectionBounds()
        {
            if (!isExcel || selAnchor is not { } a || selEnd is not { } b) return null;
            if (currentRows.Count == 0 || columns.Count <= minDataCol) return null;
            int minR = Math.Clamp(Math.Min(a.Row, b.Row), 0, currentRows.Count - 1);
            int maxR = Math.Clamp(Math.Max(a.Row, b.Row), 0, currentRows.Count - 1);
            int minC = Math.Clamp(Math.Min(a.Col, b.Col), minDataCol, columns.Count - 1);
            int maxC = Math.Clamp(Math.Max(a.Col, b.Col), minDataCol, columns.Count - 1);
            return (minR, maxR, minC, maxC);
        }

        string GetCellText(int r, int c)
        {
            if (r < 0 || r >= currentRows.Count || c < 0 || c >= columns.Count) return "";
            var rowEl = currentRows[r];
            var colKey = columns[c].Key;
            return rowEl.TryGetProperty(colKey, out var ve)
                ? (ve.ValueKind == JsonValueKind.String ? ve.GetString() ?? "" : ve.ToString())
                : "";
        }

        string BuildSelectionTsv(int minR, int maxR, int minC, int maxC)
        {
            if (minR == maxR && minC == maxC)
                return GetCellText(minR, minC);
            var sb = new System.Text.StringBuilder();
            for (int r = minR; r <= maxR; r++)
            {
                if (r > minR) sb.Append('\n');
                for (int c = minC; c <= maxC; c++)
                {
                    if (c > minC) sb.Append('\t');
                    sb.Append(EscapeTsvCell(GetCellText(r, c)));
                }
            }
            return sb.ToString();
        }

        string BuildSelectionMarkdown(int minR, int maxR, int minC, int maxC)
        {
            var sb = new System.Text.StringBuilder();
            for (int r = minR; r <= maxR; r++)
            {
                sb.Append('|');
                for (int c = minC; c <= maxC; c++)
                {
                    var text = GetCellText(r, c).Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace("|", "\\|");
                    sb.Append(' ').Append(text).Append(" |");
                }
                sb.Append('\n');
                if (r == minR)
                {
                    sb.Append('|');
                    for (int c = minC; c <= maxC; c++) sb.Append(" --- |");
                    sb.Append('\n');
                }
            }
            return sb.ToString().TrimEnd();
        }

        void CopySelectionAsTsv()
        {
            if (GetSelectionBounds() is not { } b) return;
            var tsv = BuildSelectionTsv(b.MinR, b.MaxR, b.MinC, b.MaxC);
            _onCopyText?.Invoke(tsv);
        }

        IBrush? FindThemeBrush(string key)
            => Application.Current?.TryFindResource(key, tableGrid.ActualThemeVariant, out var res) == true && res is IBrush b ? b : null;

        IBrush? cachedDividerBrush = null;
        IBrush? cachedAccentBrush = null;
        IBrush? cachedSelectedBrush = null;
        void InvalidateExcelBrushes()
        {
            cachedDividerBrush = null;
            cachedAccentBrush = null;
            cachedSelectedBrush = null;
        }
        void EnsureExcelBrushes()
        {
            cachedDividerBrush ??= FindThemeBrush("WorkspaceDividerBrush") ?? Brushes.LightGray;
            cachedAccentBrush ??= FindThemeBrush("AccentBrush") ?? Brushes.DodgerBlue;
            cachedSelectedBrush ??= FindThemeBrush("InteractionSelectedBrush") ?? new SolidColorBrush(Color.FromArgb(40, 0, 122, 255));
        }

        void UpdateSelectionVisuals(int? realized = null, bool refreshAll = false)
        {
            if (!isExcel) return;
            var bounds = GetSelectionBounds();
            EnsureExcelBrushes();
            var dividerBrush = cachedDividerBrush!;
            var accentBrush = cachedAccentBrush!;
            var selectedBrush = cachedSelectedBrush!;
            bool highlightFirst = GetBool(node, "highlightFirstRow", true);

            void ApplyCell(int r, int c, Border border)
            {
                bool isFirstHeaderRow = r == 0 && highlightFirst;
                bool inSel = bounds is { } b && r >= b.MinR && r <= b.MaxR && c >= b.MinC && c <= b.MaxC;
                if (inSel && bounds is { } sb)
                {
                    border.Background = selectedBrush;
                    border.BorderBrush = accentBrush;
                    border.BorderThickness = new Thickness(
                        c == sb.MinC ? 1.5 : 0.5,
                        r == sb.MinR ? 1.5 : 0.5,
                        c == sb.MaxC ? 1.5 : 0,
                        r == sb.MaxR ? 1.5 : 0.5);
                }
                else
                {
                    border.Background = isFirstHeaderRow ? selectedBrush : Brushes.Transparent;
                    border.BorderBrush = dividerBrush;
                    border.BorderThickness = new Thickness(c == 0 ? 0 : 1, 0, 0, 1);
                }
            }

            if (realized.HasValue)
            {
                int r = realized.Value;
                for (int c = minDataCol; c < columns.Count; c++)
                {
                    if (excelCellMap.TryGetValue((r, c), out var border))
                        ApplyCell(r, c, border);
                }
                return;
            }

            foreach (var ((r, c), border) in excelCellMap)
            {
                if (!refreshAll)
                {
                    bool inSel = bounds is { } b && r >= b.MinR && r <= b.MaxR && c >= b.MinC && c <= b.MaxC;
                    bool inOld = previousBounds is { } old && r >= old.MinR && r <= old.MaxR && c >= old.MinC && c <= old.MaxC;
                    if (!inSel && !inOld) continue;
                }
                ApplyCell(r, c, border);
            }
            previousBounds = bounds;
        }

        ColumnDefinitions CreateSharedRowColumnDefinitions()
            => allowHScroll && resolvedPixelWidths.Length == columns.Count && columns.Count > 0
                ? BuildPixelColumnDefinitions(resolvedPixelWidths)
                : new ColumnDefinitions(colDefs.ToString());

        void ApplyColumnLayout(double viewportWidth, double scrollbarReserve)
        {
            if (!allowHScroll || columns.Count == 0) return;
            currentViewportWidth = Math.Max(0, viewportWidth);
            currentScrollbarReserve = Math.Max(0, scrollbarReserve);
            double horizMargin = isExcel ? 0 : 16;
            double available = Math.Max(0, currentViewportWidth - currentScrollbarReserve - horizMargin);
            resolvedPixelWidths = ResolveTableColumnPixelWidths(columns, available, isExcel ? 64 : 48, customColumnWidths);
            currentTotalColsWidth = 0;
            foreach (var w in resolvedPixelWidths) currentTotalColsWidth += w;

            headerGrid.ColumnDefinitions = BuildPixelColumnDefinitions(resolvedPixelWidths);
            headerGrid.Width = currentTotalColsWidth;
            headerGrid.Margin = isExcel
                ? new Thickness(0, 0, currentScrollbarReserve, 0)
                : new Thickness(8, 0, 8 + currentScrollbarReserve, 0);

            foreach (var rg in activeRowGrids.Values)
            {
                rg.ColumnDefinitions = BuildPixelColumnDefinitions(resolvedPixelWidths);
                rg.Width = currentTotalColsWidth;
                rg.HorizontalAlignment = HorizontalAlignment.Left;
            }

            double targetGridWidth = currentTotalColsWidth + horizMargin + currentScrollbarReserve;
            if (currentViewportWidth > 0)
                tableGrid.Width = Math.Max(currentViewportWidth, targetGridWidth);
        }

        double MeasureAutoFitWidth(int colIndex)
        {
            var col = columns[colIndex];
            bool isRowNumCol = isExcel && colIndex == 0 && col.Key == "_row";
            var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.SemiBold);
            double maxW = MeasureTextWidth(col.Title, typeface, 11.5);
            var bodyNormal = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Normal);
            bool highlightFirst = GetBool(node, "highlightFirstRow", true);
            int sampleRows = Math.Min(currentRows.Count, 200);
            for (int r = 0; r < sampleRows; r++)
            {
                var txt = GetCellText(r, colIndex);
                if (string.IsNullOrEmpty(txt)) continue;
                var tf = (r == 0 && highlightFirst) ? typeface : bodyNormal;
                maxW = Math.Max(maxW, MeasureTextWidth(txt, tf, isRowNumCol ? 11 : 12));
            }
            double minW = isRowNumCol ? 36 : 48;
            return Math.Clamp(Math.Ceiling(maxW) + (isRowNumCol ? 16 : 24), minW, 560);
        }

        bool clientSort = GetBool(node, "clientSort", true);

        void UpdateSortIndicators()
        {
            foreach (var (k, tb) in sortIndicators)
                tb.Text = string.Equals(k, sortKey, StringComparison.Ordinal) ? (sortDir == "desc" ? "↓" : "↑") : "";
        }

        void RebuildHeader()
        {
            foreach (var hs in headerScopes) hs.Dispose();
            headerScopes.Clear();
            sortIndicators.Clear();
            headerGrid.Children.Clear();
            colDefs = new ColumnDefinitions(columns.Count == 0 ? "*" : string.Join(",", columns.Select(c => c.WidthSpec)));
            headerGrid.ColumnDefinitions = allowHScroll && resolvedPixelWidths.Length == columns.Count && columns.Count > 0
                ? BuildPixelColumnDefinitions(resolvedPixelWidths)
                : colDefs;

            for (int i = 0; i < columns.Count; i++)
            {
                var col = columns[i];
                var hScope = scope.CreateChild();
                headerScopes.Add(hScope);
                var titleTb = new TextBlock
                {
                    Text = col.Title,
                    FontSize = 11.5,
                    FontWeight = FontWeight.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                hScope.Add(titleTb.Bind(TextBlock.ForegroundProperty, titleTb.GetResourceObservable("TextMutedBrush")));

                Control headerCell = titleTb;
                if (col.Sortable)
                {
                    var arrow = new TextBlock { FontSize = 10, VerticalAlignment = VerticalAlignment.Center };
                    hScope.Add(arrow.Bind(TextBlock.ForegroundProperty, arrow.GetResourceObservable("AccentBrush")));
                    sortIndicators[col.Key] = arrow;
                    var btn = new AppButton
                    {
                        Classes = { "ghost", "compact" },
                        HorizontalAlignment = isExcel ? HorizontalAlignment.Stretch : ParseHAlign(col.Align),
                        HorizontalContentAlignment = isExcel ? HorizontalAlignment.Center : ParseHAlign(col.Align),
                        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { titleTb, arrow } }
                    };
                    var capturedKey = col.Key;
                    btn.Click += (_, _) =>
                    {
                        string nextDir = string.Equals(sortKey, capturedKey, StringComparison.Ordinal) && sortDir == "asc" ? "desc" : "asc";
                        sortKey = capturedKey;
                        sortDir = nextDir;
                        if (sortKeyBound != null) _model.TrySetString(sortKeyBound, sortKey);
                        if (sortDirBound != null) _model.TrySetString(sortDirBound, sortDir);
                        UpdateSortIndicators();
                        if (clientSort && sortKeyBound == null && sortDirBound == null) RebuildRows();
                        var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        {
                            ["sortColumn"] = JsonSerializer.SerializeToElement(sortKey, PluginJsonContext.Default.String),
                            ["sortDirection"] = JsonSerializer.SerializeToElement(sortDir, PluginJsonContext.Default.String)
                        };
                        FireEvent(node, "sort", extraPayload: extra, bindingScope: bindingScope);
                    };
                    headerCell = btn;
                }
                else
                {
                    titleTb.HorizontalAlignment = isExcel ? HorizontalAlignment.Center : ParseHAlign(col.Align);
                }
                if (isExcel)
                {
                    var hdrBorder = new Border
                    {
                        BorderThickness = new Thickness(i == 0 ? 0 : 1, 0, 0, 0),
                        Padding = new Thickness(4, 0),
                        Child = headerCell
                    };
                    hScope.Add(hdrBorder.Bind(Border.BorderBrushProperty, hdrBorder.GetResourceObservable("WorkspaceDividerBrush")));

                    var resizeLine = new Border
                    {
                        Width = 2,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        Opacity = 0,
                        IsHitTestVisible = false
                    };
                    hScope.Add(resizeLine.Bind(Border.BackgroundProperty, resizeLine.GetResourceObservable("AccentBrush")));

                    var resizeHandle = new Border
                    {
                        Width = 7,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Stretch,
                        Background = Brushes.Transparent,
                        Cursor = new Cursor(StandardCursorType.SizeWestEast),
                        Child = resizeLine
                    };
                    int capturedColIdx = i;
                    string capturedColKey = col.Key;
                    bool resizing = false;
                    double dragStartX = 0;
                    double dragStartW = 0;
                    resizeHandle.PointerEntered += (_, _) => resizeLine.Opacity = 0.85;
                    resizeHandle.PointerExited += (_, _) => { if (!resizing) resizeLine.Opacity = 0; };
                    resizeHandle.PointerPressed += (_, e) =>
                    {
                        if (!e.GetCurrentPoint(resizeHandle).Properties.IsLeftButtonPressed) return;
                        e.Handled = true;
                        if (e.ClickCount >= 2)
                        {
                            customColumnWidths[capturedColKey] = MeasureAutoFitWidth(capturedColIdx);
                            ApplyColumnLayout(currentViewportWidth, currentScrollbarReserve);
                            return;
                        }
                        resizing = true;
                        resizeLine.Opacity = 1;
                        dragStartX = e.GetPosition(headerGrid).X;
                        dragStartW = capturedColIdx < resolvedPixelWidths.Length ? resolvedPixelWidths[capturedColIdx] : 100;
                        e.Pointer.Capture(resizeHandle);
                    };
                    resizeHandle.PointerMoved += (_, e) =>
                    {
                        if (!resizing) return;
                        e.Handled = true;
                        double dx = e.GetPosition(headerGrid).X - dragStartX;
                        double minW = (capturedColIdx == 0 && capturedColKey == "_row") ? 36 : 48;
                        customColumnWidths[capturedColKey] = Math.Clamp(Math.Round(dragStartW + dx), minW, 1200);
                        ApplyColumnLayout(currentViewportWidth, currentScrollbarReserve);
                    };
                    resizeHandle.PointerReleased += (_, e) =>
                    {
                        if (!resizing) return;
                        resizing = false;
                        resizeLine.Opacity = 0;
                        e.Pointer.Capture(null);
                        e.Handled = true;
                    };

                    var hdrWrap = new Grid { Children = { hdrBorder, resizeHandle } };
                    headerCell = hdrWrap;
                }
                Grid.SetColumn(headerCell, i);
                headerGrid.Children.Add(headerCell);
            }
            UpdateSortIndicators();
        }
        var headerBar = new Border
        {
            Height = isExcel ? 28 : 30,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerGrid
        };
        if (isExcel)
            scope.Add(headerBar.Bind(Border.BackgroundProperty, headerBar.GetResourceObservable("SurfaceMutedBrush")));
        scope.Add(headerBar.Bind(Border.BorderBrushProperty, headerBar.GetResourceObservable("WorkspaceDividerBrush")));

        var listBox = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0)
        };
        if (isExcel)
        {
            var zeroPad = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>());
            zeroPad.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(0)));
            zeroPad.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.MarginProperty, new Thickness(0)));
            zeroPad.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.MinHeightProperty, 0.0));
            zeroPad.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.CornerRadiusProperty, new CornerRadius(0)));
            zeroPad.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(zeroPad);
            var excelHover = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":pointerover"));
            excelHover.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(excelHover);
            var excelSel = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":selected"));
            excelSel.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(excelSel);
            var excelSelCp = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":selected").Template().OfType<ContentPresenter>());
            excelSelCp.Setters.Add(new Avalonia.Styling.Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(excelSelCp);
        }
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);
        ScrollViewer.SetVerticalScrollBarVisibility(listBox, ScrollBarVisibility.Auto);
        var activeRowScopes = new HashSet<PluginRenderScope>();
        var activeRowScopesByIndex = new Dictionary<int, PluginRenderScope>();
        string keyField = GetString(node, "keyField", "id");
        var rowTemplate = new FuncDataTemplate<int>((r, _) => BuildRow(r));
        listBox.ItemTemplate = rowTemplate;
        listBox.ContainerClearing += (_, e) =>
        {
            if (e.Container is not ContentControl cc) return;
            int r = cc.Content is int contentIdx ? contentIdx : (cc.DataContext is int dcIdx ? dcIdx : -1);
            if (r < 0) return;
            var clearedGrid = cc.Presenter?.Child as Grid;
            if (activeRowGrids.TryGetValue(r, out var registered) && (clearedGrid == null || ReferenceEquals(registered, clearedGrid)))
            {
                activeRowGrids.Remove(r);
                if (isExcel)
                {
                    for (int col = minDataCol; col < columns.Count; col++)
                        excelCellMap.Remove((r, col));
                }
                if (activeRowScopesByIndex.Remove(r, out var rs))
                {
                    activeRowScopes.Remove(rs);
                    rs.Dispose();
                }
            }
        };

        JsonElement? GetRowsElement()
        {
            if (TryGetBinding(node, "items", out var b) && b != null)
                return _model.EvaluateV2Element(b, bindingScope);
            if (node.Props != null && node.Props.TryGetValue("items", out var s)) return s;
            return null;
        }

        void RebuildRows()
        {
            foreach (var rs in activeRowScopes) rs.Dispose();
            activeRowScopes.Clear();
            activeRowScopesByIndex.Clear();
            activeRowGrids.Clear();
            excelCellMap.Clear();
            previousBounds = null;
            contextRow = -1;
            minDataCol = (columns.Count > 0 && columns[0].Key == "_row") ? 1 : 0;
            var rows = new List<JsonElement>();
            if (GetRowsElement() is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var it in arr.EnumerateArray())
                    if (it.ValueKind == JsonValueKind.Object) rows.Add(it);
            }

            if (clientSort && !string.IsNullOrEmpty(sortKey))
            {
                rows.Sort((a, b) =>
                {
                    var va = a.TryGetProperty(sortKey, out var ea) ? ea.ToString() : "";
                    var vb = b.TryGetProperty(sortKey, out var eb) ? eb.ToString() : "";
                    if (double.TryParse(va, out var da) && double.TryParse(vb, out var db))
                        return sortDir == "desc" ? db.CompareTo(da) : da.CompareTo(db);
                    int cmp = string.Compare(va, vb, StringComparison.OrdinalIgnoreCase);
                    return sortDir == "desc" ? -cmp : cmp;
                });
            }
            currentRows = rows;
            if (selAnchor is { } sa && sa.Row >= rows.Count) { selAnchor = null; selEnd = null; }

            listBox.ItemsSource = null;
            listBox.ItemsSource = new IndexRangeList(rows.Count);
            if (!string.IsNullOrEmpty(selectedId))
                listBox.SelectedIndex = rows.FindIndex(item => GetJsonString(item, keyField) == selectedId);
        }

        Grid BuildRow(int r)
        {
            var rows = currentRows;
            var rowEl = rows[r];
            var rowId = GetJsonString(rowEl, keyField) ?? "";
            var rowScope = scope.CreateChild();
            activeRowScopes.Add(rowScope);
            var dataScope = new PluginBindingScope(rowEl, r, rows.Count, bindingScope, rowId);

            var rowGrid = new Grid
            {
                ColumnDefinitions = CreateSharedRowColumnDefinitions(),
                Margin = isExcel ? new Thickness(0) : new Thickness(8, 4),
                MinHeight = isExcel ? 26 : 28,
                HorizontalAlignment = allowHScroll ? HorizontalAlignment.Left : HorizontalAlignment.Stretch
            };
            if (allowHScroll && currentTotalColsWidth > 0)
                rowGrid.Width = currentTotalColsWidth;
            if (activeRowScopesByIndex.Remove(r, out var staleScope))
            {
                activeRowScopes.Remove(staleScope);
                staleScope.Dispose();
            }
            activeRowGrids[r] = rowGrid;
            activeRowScopesByIndex[r] = rowScope;
            bool isFirstHeaderDataRow = isExcel && r == 0 && GetBool(node, "highlightFirstRow", true);
            for (int c = 0; c < columns.Count; c++)
            {
                var col = columns[c];
                Control cellCtrl;
                if (col.CellTemplate != null && !selectableText)
                {
                    cellCtrl = RenderNode(col.CellTemplate, rowScope, dataScope, rowGrid);
                }
                else
                {
                    var val = rowEl.TryGetProperty(col.Key, out var ve) ? (ve.ValueKind == JsonValueKind.String ? ve.GetString() ?? "" : ve.ToString()) : "";
                    bool isRowNumCol = isExcel && c == 0 && col.Key == "_row";
                    TextBlock tb = !isExcel && selectableText
                        ? new SelectableTextBlock
                        {
                            Text = val,
                            FontSize = 12,
                            FontWeight = FontWeight.Normal,
                            TextWrapping = TextWrapping.NoWrap,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            VerticalAlignment = VerticalAlignment.Center,
                            HorizontalAlignment = ParseHAlign(col.Align)
                        }
                        : new TextBlock
                        {
                            Text = val,
                            FontSize = isRowNumCol ? 11 : 12,
                            FontWeight = isFirstHeaderDataRow ? FontWeight.SemiBold : FontWeight.Normal,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            VerticalAlignment = VerticalAlignment.Center,
                            IsHitTestVisible = !isExcel,
                            HorizontalAlignment = ParseHAlign(isRowNumCol ? "center" : (isFirstHeaderDataRow ? "left" : col.Align)),
                            Margin = isExcel ? new Thickness(isRowNumCol ? 4 : 8, 0) : new Thickness(0)
                        };
                    rowScope.Add(tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable(isRowNumCol ? "TextMutedBrush" : "TextPrimaryBrush")));
                    if (!string.IsNullOrEmpty(val))
                        ToolTip.SetTip(tb, val);
                    cellCtrl = tb;
                }
                if (isExcel)
                {
                    bool isRowNumCol = c == 0 && col.Key == "_row";
                    var cellBorder = new Border
                    {
                        BorderThickness = new Thickness(c == 0 ? 0 : 1, 0, 0, 1),
                        MinHeight = 26,
                        Background = Brushes.Transparent,
                        ClipToBounds = true,
                        Child = cellCtrl
                    };
                    if (isRowNumCol)
                    {
                        rowScope.Add(cellBorder.Bind(Border.BorderBrushProperty, cellBorder.GetResourceObservable("WorkspaceDividerBrush")));
                        rowScope.Add(cellBorder.Bind(Border.BackgroundProperty, cellBorder.GetResourceObservable("SurfaceMutedBrush")));
                        int capturedRow = r;
                        cellBorder.Cursor = new Cursor(StandardCursorType.Hand);
                        cellBorder.PointerPressed += (_, e) =>
                        {
                            if (!e.GetCurrentPoint(cellBorder).Properties.IsLeftButtonPressed) return;
                            selAnchor = (capturedRow, minDataCol);
                            selEnd = (capturedRow, Math.Max(minDataCol, columns.Count - 1));
                            tableGrid.Focus();
                            UpdateSelectionVisuals();
                            e.Handled = true;
                        };
                    }
                    else
                    {
                        int capturedRow = r;
                        int capturedCol = c;
                        var rawVal = rowEl.TryGetProperty(col.Key, out var rve)
                            ? (rve.ValueKind == JsonValueKind.String ? rve.GetString() ?? "" : rve.ToString())
                            : "";
                        if (!string.IsNullOrEmpty(rawVal))
                            ToolTip.SetTip(cellBorder, rawVal);

                        cellBorder.PointerPressed += (_, e) =>
                        {
                            var pt = e.GetCurrentPoint(cellBorder).Properties;
                            if (pt.IsRightButtonPressed)
                            {
                                contextRow = capturedRow;
                                var b = GetSelectionBounds();
                                bool inside = b is { } sb && capturedRow >= sb.MinR && capturedRow <= sb.MaxR && capturedCol >= sb.MinC && capturedCol <= sb.MaxC;
                                if (!inside)
                                {
                                    selAnchor = (capturedRow, capturedCol);
                                    selEnd = (capturedRow, capturedCol);
                                    UpdateSelectionVisuals();
                                }
                                return;
                            }
                            if (!pt.IsLeftButtonPressed) return;
                            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift) && selAnchor != null)
                            {
                                selEnd = (capturedRow, capturedCol);
                                isDraggingCells = false;
                            }
                            else
                            {
                                selAnchor = (capturedRow, capturedCol);
                                selEnd = (capturedRow, capturedCol);
                                isDraggingCells = true;
                                dragMoved = false;
                                e.Pointer.Capture(tableGrid);
                            }
                            tableGrid.Focus();
                            UpdateSelectionVisuals();
                            e.Handled = true;
                        };

                        excelCellMap[(r, c)] = cellBorder;
                    }
                    cellCtrl = cellBorder;
                }
                Grid.SetColumn(cellCtrl, c);
                rowGrid.Children.Add(cellCtrl);
            }

            if (isExcel) UpdateSelectionVisuals(r);
            return rowGrid;
        }

        if (isExcel)
        {
            var menu = new ContextMenu();
            var copy = new MenuItem { Header = LocalizationText.Get("plugin.table.copy"),
                Icon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve("copy")), Width = 12, Height = 12 } };
            var markdown = new MenuItem { Header = LocalizationText.Get("plugin.table.markdown") };
            var row = new MenuItem { Header = LocalizationText.Get("plugin.table.row") };
            copy.Click += (_, _) => CopySelectionAsTsv();
            markdown.Click += (_, _) =>
            {
                if (GetSelectionBounds() is { } b)
                    _onCopyText?.Invoke(BuildSelectionMarkdown(b.MinR, b.MaxR, b.MinC, b.MaxC));
            };
            row.Click += (_, _) =>
            {
                if (contextRow >= 0 && contextRow < currentRows.Count && columns.Count > minDataCol)
                    _onCopyText?.Invoke(BuildSelectionTsv(contextRow, contextRow, minDataCol, columns.Count - 1));
            };
            menu.Items.Add(copy);
            menu.Items.Add(markdown);
            menu.Items.Add(row);
            menu.Opening += (_, e) =>
            {
                if (GetSelectionBounds() is not { } b) { e.Cancel = true; return; }
                if (contextRow < b.MinR || contextRow > b.MaxR) contextRow = b.MinR;
                markdown.IsVisible = b.MaxR > b.MinR || b.MaxC > b.MinC;
                copy.Header = markdown.IsVisible
                    ? LocalizationText.Get("plugin.table.cells", b.MaxR - b.MinR + 1, b.MaxC - b.MinC + 1)
                    : LocalizationText.Get("plugin.table.copy");
            };
            listBox.ContextMenu = menu;
        }

        listBox.SelectionChanged += (_, _) =>
        {
            if (listBox.SelectedItem is not int index || index >= currentRows.Count) return;
            var id = GetJsonString(currentRows[index], keyField) ?? "";
            if (string.Equals(selectedId, id, StringComparison.Ordinal)) return;
            selectedId = id;
            if (selectedBound != null) _model.TrySetString(selectedBound, id);
            FireEvent(node, "select", JsonSerializer.SerializeToElement(id, PluginJsonContext.Default.String),
                new Dictionary<string, JsonElement> { ["itemId"] = JsonSerializer.SerializeToElement(id, PluginJsonContext.Default.String) },
                bindingScope);
        };

        scope.Add(new DisposableAction(() =>
        {
            foreach (var hs in headerScopes) hs.Dispose();
            headerScopes.Clear();
            foreach (var rs in activeRowScopes) rs.Dispose();
            activeRowScopes.Clear();
            activeRowScopesByIndex.Clear();
            activeRowGrids.Clear();
            excelCellMap.Clear();
        }));

        RebuildHeader();
        ApplyColumnLayout(currentViewportWidth, currentScrollbarReserve);
        RebuildRows();
        if (TryGetBinding(node, "columns", out var colsBind) && colsBind != null)
        {
            SubscribeBinding(colsBind, scope, () =>
            {
                if (_model.EvaluateV2Element(colsBind, bindingScope) is { ValueKind: JsonValueKind.Array } arr)
                {
                    columns = ParseTableColumnsFromElement(arr);
                    var nextSig = string.Join("|", columns.Select(c => c.Key));
                    if (!string.Equals(nextSig, lastColumnsSignature, StringComparison.Ordinal))
                    {
                        lastColumnsSignature = nextSig;
                        customColumnWidths.Clear();
                        selAnchor = null;
                        selEnd = null;
                    }
                    sortKey = "";
                    sortDir = "asc";
                    RebuildHeader();
                    ApplyColumnLayout(currentViewportWidth, currentScrollbarReserve);
                    RebuildRows();
                }
            });
        }
        if (TryGetBinding(node, "items", out var ib) && ib != null) SubscribeBinding(ib, scope, RebuildRows);
        if (sortKeyBound != null) scope.Add(_model.Subscribe(sortKeyBound, el => { sortKey = el?.GetString() ?? ""; RunOnUi(() => { UpdateSortIndicators(); RebuildRows(); }); }));
        if (sortDirBound != null) scope.Add(_model.Subscribe(sortDirBound, el => { sortDir = el?.GetString() ?? "asc"; RunOnUi(() => { UpdateSortIndicators(); RebuildRows(); }); }));

        if (isExcel)
        {
            tableGrid.Focusable = true;
            tableGrid.ActualThemeVariantChanged += (_, _) =>
            {
                InvalidateExcelBrushes();
                UpdateSelectionVisuals(refreshAll: true);
            };
            tableGrid.PointerMoved += (_, e) =>
            {
                if (!isDraggingCells || activeRowGrids.Count == 0 || resolvedPixelWidths.Length == 0) return;
                double hx = e.GetPosition(headerGrid).X;
                int targetC = minDataCol;
                double accX = 0;
                for (int i = 0; i < resolvedPixelWidths.Length; i++)
                {
                    accX += resolvedPixelWidths[i];
                    if (i >= minDataCol)
                    {
                        targetC = i;
                        if (hx < accX) break;
                    }
                }
                double ly = e.GetPosition(listBox).Y;
                int targetR = selEnd?.Row ?? 0;
                double bestDist = double.MaxValue;
                bool matchedRow = false;
                foreach (var (r, rg) in activeRowGrids)
                {
                    var pt = rg.TranslatePoint(default, listBox);
                    if (pt is not { } p) continue;
                    double h = Math.Max(1, rg.Bounds.Height);
                    if (ly >= p.Y && ly <= p.Y + h)
                    {
                        targetR = r;
                        matchedRow = true;
                        break;
                    }
                    double dist = ly < p.Y ? p.Y - ly : ly - (p.Y + h);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        targetR = r;
                    }
                }
                if (!matchedRow && activeRowGrids.Count > 0 && bestDist == double.MaxValue)
                    return;
                var nextEnd = (Math.Clamp(targetR, 0, currentRows.Count - 1), Math.Clamp(targetC, minDataCol, columns.Count - 1));
                if (selEnd != nextEnd)
                {
                    dragMoved = true;
                    selEnd = nextEnd;
                    UpdateSelectionVisuals();
                }
            };
            tableGrid.PointerReleased += (_, e) =>
            {
                if (!isDraggingCells) return;
                isDraggingCells = false;
                e.Pointer.Capture(null);
                if (dragMoved && GetSelectionBounds() is { } b && (b.MaxR > b.MinR || b.MaxC > b.MinC))
                    CopySelectionAsTsv();
                e.Handled = true;
            };
            tableGrid.KeyDown += (_, e) =>
            {
                if (e.Key == Key.C && (e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta)))
                {
                    if (GetSelectionBounds() != null)
                    {
                        CopySelectionAsTsv();
                        e.Handled = true;
                    }
                }
            };
        }

        Grid.SetRow(headerBar, 0);
        Grid.SetRow(listBox, 1);
        tableGrid.Children.Add(headerBar);
        tableGrid.Children.Add(listBox);

        Control bodyControl = tableGrid;
        if (allowHScroll)
        {
            var hScroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = tableGrid
            };
            ScrollViewer? attachedInnerSv = null;
            void SyncScrollbarReserve()
            {
                if (attachedInnerSv == null) return;
                double reserve = attachedInnerSv.Bounds.Width > 0 &&
                                 attachedInnerSv.Viewport.Width > 0 &&
                                 attachedInnerSv.Extent.Height > attachedInnerSv.Viewport.Height + 0.5
                    ? Math.Max(0, attachedInnerSv.Bounds.Width - attachedInnerSv.Viewport.Width)
                    : 0;
                if (Math.Abs(reserve - currentScrollbarReserve) >= 0.5)
                    ApplyColumnLayout(hScroll.Bounds.Width > 0 ? hScroll.Bounds.Width : currentViewportWidth, reserve);
            }
            listBox.TemplateApplied += (_, _) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    var sv = listBox.Scroll as ScrollViewer ?? listBox.FindDescendantOfType<ScrollViewer>();
                    if (sv == null || ReferenceEquals(sv, attachedInnerSv)) return;
                    attachedInnerSv = sv;
                    sv.ScrollChanged += (_, _) => SyncScrollbarReserve();
                    sv.SizeChanged += (_, _) => SyncScrollbarReserve();
                    SyncScrollbarReserve();
                }, DispatcherPriority.Loaded);
            };
            hScroll.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width > 0)
                {
                    ApplyColumnLayout(e.NewSize.Width, currentScrollbarReserve);
                    Dispatcher.UIThread.Post(SyncScrollbarReserve, DispatcherPriority.Background);
                }
            };
            bodyControl = hScroll;
        }

        if (isExcel)
        {
            var excelWrap = new Border
            {
                ClipToBounds = true,
                Child = bodyControl
            };
            scope.Add(excelWrap.Bind(Border.BackgroundProperty, excelWrap.GetResourceObservable("WorkspaceContentBrush")));
            return excelWrap;
        }

        var wrapper = new Border
        {
            Classes = { "settings-group" },
            ClipToBounds = true,
            Child = bodyControl
        };
        return wrapper;
    }

    private static ColumnDefinitions BuildPixelColumnDefinitions(double[] widths)
    {
        var defs = new ColumnDefinitions();
        foreach (var w in widths)
            defs.Add(new ColumnDefinition(Math.Max(0, w), GridUnitType.Pixel));
        return defs;
    }

    private static string EscapeTsvCell(string text)
    {
        if (text.IndexOfAny(['\t', '\r', '\n', '"']) < 0)
            return text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    private static double MeasureTextWidth(string text, Typeface typeface, double fontSize)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var ft = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            fontSize,
            Brushes.Black);
        return ft.WidthIncludingTrailingWhitespace;
    }

    private static double[] ResolveTableColumnPixelWidths(
        IReadOnlyList<TableColumnSpec> columns,
        double availableWidth,
        double minStarWidth,
        IReadOnlyDictionary<string, double>? overrides = null)
    {
        var widths = new double[columns.Count];
        var starWeights = new double[columns.Count];
        double fixedSum = 0;
        double starSum = 0;
        int starCount = 0;

        for (int i = 0; i < columns.Count; i++)
        {
            if (overrides != null && overrides.TryGetValue(columns[i].Key, out var customW) && customW > 0)
            {
                widths[i] = Math.Clamp(customW, 36.0, 1200.0);
                fixedSum += widths[i];
                continue;
            }
            var spec = (columns[i].WidthSpec ?? "*").Trim();
            if (spec.EndsWith('*'))
            {
                var weightText = spec[..^1];
                double weight = string.IsNullOrEmpty(weightText)
                    ? 1.0
                    : (double.TryParse(weightText, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed > 0 ? parsed : 1.0);
                starWeights[i] = weight;
                starSum += weight;
                starCount++;
            }
            else if (double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var px) && px > 0)
            {
                widths[i] = Math.Max(24.0, px);
                fixedSum += widths[i];
            }
            else
            {
                widths[i] = 120.0;
                fixedSum += widths[i];
            }
        }

        if (starCount > 0 && starSum > 0)
        {
            double remaining = Math.Max(0, availableWidth - fixedSum);
            if (availableWidth <= 0)
            {
                for (int i = 0; i < columns.Count; i++)
                    if (starWeights[i] > 0)
                        widths[i] = Math.Max(minStarWidth, 120.0 * starWeights[i]);
            }
            else if (remaining >= starCount * minStarWidth)
            {
                double assigned = 0;
                for (int i = 0; i < columns.Count; i++)
                {
                    if (starWeights[i] <= 0) continue;
                    double w = Math.Floor(remaining * (starWeights[i] / starSum));
                    widths[i] = w;
                    assigned += w;
                }
                double leftover = Math.Floor(remaining - assigned);
                for (int i = 0; i < columns.Count && leftover >= 1; i++)
                {
                    if (starWeights[i] <= 0) continue;
                    widths[i] += 1;
                    leftover -= 1;
                }
            }
            else
            {
                for (int i = 0; i < columns.Count; i++)
                    if (starWeights[i] > 0)
                        widths[i] = Math.Max(minStarWidth, minStarWidth * starWeights[i]);
            }
        }

        return widths;
    }

    private static List<TableColumnSpec> ParseTableColumns(PluginUiV2Node node)
    {
        if (node.Props == null || !node.Props.TryGetValue("columns", out var el) || el.ValueKind != JsonValueKind.Array)
            return new List<TableColumnSpec>();
        return ParseTableColumnsFromElement(el);
    }

    private static List<TableColumnSpec> ParseTableColumnsFromElement(JsonElement el)
    {
        var result = new List<TableColumnSpec>();
        foreach (var col in el.EnumerateArray())
        {
            if (col.ValueKind != JsonValueKind.Object) continue;
            PluginUiV2Node? cellTemplate = null;
            if (col.TryGetProperty("template", out var tplEl) && tplEl.ValueKind == JsonValueKind.Object)
            {
                try { cellTemplate = tplEl.Deserialize(PluginJsonContext.Default.PluginUiV2Node); } catch { }
            }
            result.Add(new TableColumnSpec(
                Key: GetJsonString(col, "key") ?? "",
                Title: GetJsonString(col, "title") ?? "",
                WidthSpec: GetJsonString(col, "width") ?? "*",
                Sortable: col.TryGetProperty("sortable", out var s) && s.ValueKind == JsonValueKind.True,
                Align: GetJsonString(col, "align") ?? "left",
                CellTemplate: cellTemplate));
        }
        return result;
    }

    // ── Rich Interactive List Primitive (`list` — supports legacy variants & template + virtualization) ──

    private Control BuildList(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        // New A2UI v2 mode: custom template + optional virtualization delegates cleanly to repeat or virtualized ListBox.
        if (node.Template != null)
        {
            bool virtualize = GetBool(node, "virtualized", false);
            if (!virtualize)
                return BuildRepeat(node, scope, bindingScope);
            return BuildVirtualizedTemplateList(node, scope, bindingScope);
        }

        // Legacy compatible variants: "default", "repos", "files", "history"
        var variant = (GetString(node, "variant", "default") ?? "default").ToLowerInvariant();
        bool isFilesVariant = variant == "files";
        double defaultSpacing = variant switch
        {
            "repos" => 2,
            "files" => 1,
            "history" => 2,
            _ => 4
        };
        var itemsStack = new StackPanel { Spacing = GetDouble(node, "spacing", defaultSpacing) };
        var scroller = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = ParseThickness(node, "padding", variant switch
            {
                "repos" => new Thickness(6),
                "files" => new Thickness(6, 0),
                "history" => new Thickness(6, 2),
                _ => default
            }),
            Content = itemsStack
        };

        bool checkable = GetBool(node, "checkable", false);
        bool collapsibleGroups = GetBool(node, "collapsibleGroups", false);
        var collapsedGroups = new HashSet<string>(StringComparer.Ordinal);
        string emptyText = GetString(node, "emptyText", "");
        string? selectedKey = GetBindingPath(node, "selectedId");
        string? itemsKey = GetBindingPath(node, "items");
        string? selectedId = selectedKey != null ? _model.Get(selectedKey, bindingScope)?.GetString() : GetString(node, "selectedId");

        JsonElement? currentItems = TryGetBinding(node, "items", out var ib) && ib != null
            ? _model.EvaluateV2Element(ib, bindingScope)
            : (node.Props != null && node.Props.TryGetValue("items", out var staticItems) ? staticItems : null);

        bool loadMoreTriggered = false;
        var rowSelectionUpdaters = new List<(string Id, Action<bool> SetSelected)>();
        var rowCache = new Dictionary<string, (JsonElement Item, Border Row, Action<bool> SetSelected)>(StringComparer.Ordinal);

        void ApplySelectionInPlace()
        {
            foreach (var (id, setSel) in rowSelectionUpdaters)
                setSel(!string.IsNullOrEmpty(id) && string.Equals(id, selectedId, StringComparison.Ordinal));
        }

        if (TryGetAction(node, "load_more", out _))
        {
            scroller.ScrollChanged += (_, e) =>
            {
                if (e.OffsetDelta.Y <= 0) return;
                if (scroller.Extent.Height <= scroller.Viewport.Height + 1) return;
                double remaining = scroller.Extent.Height - (scroller.Offset.Y + scroller.Viewport.Height);
                if (remaining > 140) { loadMoreTriggered = false; return; }
                if (remaining <= 80 && !loadMoreTriggered)
                {
                    loadMoreTriggered = true;
                    FireEvent(node, "load_more", bindingScope: bindingScope);
                }
            };
        }

        static (string BgKey, string FgKey, bool HasBorder) ResolveSoftBadgeKeys(string? tone) => (tone ?? "").ToLowerInvariant() switch
        {
            "warning" => ("GitWarningBgBrush", "WarningBrush", false),
            "success" => ("GitSuccessBgBrush", "SuccessBrush", false),
            "danger" or "error" => ("GitDangerBgBrush", "DangerBrush", false),
            "accent" => ("InteractionSelectedBrush", "AccentBrush", false),
            _ => ("SurfaceMutedBrush", "TextMutedBrush", true)
        };

        void RebuildItems()
        {
            loadMoreTriggered = false;
            rowSelectionUpdaters.Clear();
            itemsStack.Children.Clear();
            var nextRowCache = new Dictionary<string, (JsonElement Item, Border Row, Action<bool> SetSelected)>(StringComparer.Ordinal);
            var seenIds = new Dictionary<string, int>(StringComparer.Ordinal);
            if (currentItems is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() == 0)
            {
                rowCache = nextRowCache;
                if (!string.IsNullOrEmpty(emptyText))
                {
                    itemsStack.Children.Add(new TextBlock
                    {
                        Text = emptyText,
                        Classes = { "settings-description" },
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(12, 20),
                        TextWrapping = TextWrapping.Wrap
                    });
                }
                return;
            }

            string? lastGroup = null;
            var groupCounts = collapsibleGroups ? new Dictionary<string, int>(StringComparer.Ordinal) : null;
            if (groupCounts != null)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    if (it.ValueKind != JsonValueKind.Object) continue;
                    var g = GetJsonString(it, "group");
                    if (!string.IsNullOrEmpty(g)) groupCounts[g] = groupCounts.GetValueOrDefault(g) + 1;
                }
            }

            int itemIndex = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                int currentIndex = itemIndex++;
                var groupName = collapsibleGroups ? GetJsonString(item, "group") : null;
                if (!string.IsNullOrEmpty(groupName) && !string.Equals(groupName, lastGroup, StringComparison.Ordinal))
                {
                    lastGroup = groupName;
                    bool isCollapsed = collapsedGroups.Contains(groupName);
                    var count = groupCounts!.GetValueOrDefault(groupName);
                    var chev = new PathIcon
                    {
                        Data = isCollapsed ? MacExplorer.Assets.Icons.ChevronRightGeometry : MacExplorer.Assets.Icons.ChevronDownGeometry,
                        Width = isFilesVariant ? 9 : 10,
                        Height = isFilesVariant ? 9 : 10,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    chev.Bind(PathIcon.ForegroundProperty, chev.GetResourceObservable("TextMutedBrush"));
                    var groupText = new TextBlock
                    {
                        Text = $"{groupName} ({count})",
                        FontSize = isFilesVariant ? 11 : 11.5,
                        FontWeight = FontWeight.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    groupText.Bind(TextBlock.ForegroundProperty, groupText.GetResourceObservable("TextMutedBrush"));
                    var headerBtn = new AppButton
                    {
                        Classes = { "ghost" },
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(2, itemsStack.Children.Count == 0 ? (isFilesVariant ? 1 : 2) : (isFilesVariant ? 4 : 8), 0, isFilesVariant ? 1 : 2),
                        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { chev, groupText } }
                    };
                    headerBtn.Classes.Add(isFilesVariant ? "small" : "compact");
                    var capturedGroup = groupName;
                    headerBtn.Click += (_, _) =>
                    {
                        if (!collapsedGroups.Add(capturedGroup)) collapsedGroups.Remove(capturedGroup);
                        RebuildItems();
                    };
                    itemsStack.Children.Add(headerBtn);
                }
                if (!string.IsNullOrEmpty(groupName) && collapsedGroups.Contains(groupName))
                    continue;

                var itemId = GetJsonString(item, "id") ?? "";
                seenIds.TryGetValue(itemId, out var occurrence);
                seenIds[itemId] = occurrence + 1;
                var rowKey = string.IsNullOrEmpty(itemId) ? $"index:{currentIndex}" : $"id:{itemId}:{occurrence}";
                if (rowCache.TryGetValue(rowKey, out var cachedRow) && PluginDataModel.JsonEquals(cachedRow.Item, item))
                {
                    nextRowCache[rowKey] = (item, cachedRow.Row, cachedRow.SetSelected);
                    rowSelectionUpdaters.Add((itemId, cachedRow.SetSelected));
                    itemsStack.Children.Add(cachedRow.Row);
                    continue;
                }

                var title = GetJsonString(item, "title") ?? "";
                var subtitle = GetJsonString(item, "subtitle");
                var detail = GetJsonString(item, "detail");
                var badge = GetJsonString(item, "badge");
                var badgeTone = GetJsonString(item, "badgeTone");
                var badgeColor = GetJsonString(item, "badgeColor");
                var rightText = GetJsonString(item, "rightText");
                var countBadge = GetJsonString(item, "countBadge");
                var countTone = GetJsonString(item, "countTone");
                var iconKey = GetJsonString(item, "icon");
                var tooltip = GetJsonString(item, "tooltip");
                bool isChecked = item.TryGetProperty("checked", out var chkEl) && chkEl.ValueKind == JsonValueKind.True;
                bool isPinned = item.TryGetProperty("pinned", out var pinEl) && pinEl.ValueKind == JsonValueKind.True;
                bool cleanDot = item.TryGetProperty("cleanDot", out var dotEl) && dotEl.ValueKind == JsonValueKind.True;
                bool isSelected = !string.IsNullOrEmpty(itemId) && string.Equals(itemId, selectedId, StringComparison.Ordinal);

                Control rowContent;
                StackPanel? hoverActions = null;

                if (variant == "repos")
                    rowContent = BuildReposRow(title, subtitle, detail, countBadge, countTone, rightText, iconKey, isPinned, cleanDot, ResolveSoftBadgeKeys);
                else if (variant == "history")
                    rowContent = BuildHistoryRow(title, subtitle, badge, rightText);
                else
                    (rowContent, hoverActions) = BuildDefaultOrFilesRow(node, item, itemId, title, subtitle, detail, badge, badgeTone, badgeColor, rightText, iconKey, checkable, isChecked, isSelected, isFilesVariant, ResolveSoftBadgeKeys, bindingScope);

                var rowBorder = new Border
                {
                    CornerRadius = new CornerRadius(isFilesVariant ? 6 : 8),
                    MinHeight = isFilesVariant ? 24 : 0,
                    Padding = variant switch
                    {
                        "repos" => new Thickness(10, 8),
                        "files" => new Thickness(6, 1),
                        "history" => new Thickness(9, 7),
                        _ => new Thickness(8, 6)
                    },
                    Cursor = new Cursor(StandardCursorType.Hand),
                    Child = rowContent
                };
                if (!string.IsNullOrEmpty(tooltip)) ToolTip.SetTip(rowBorder, tooltip);

                IDisposable? bgSub = null;
                bool rowSelected = isSelected;
                bool rowHovered = false;
                void RefreshRowVisual()
                {
                    bgSub?.Dispose();
                    bgSub = null;
                    if (rowSelected)
                        bgSub = rowBorder.Bind(Border.BackgroundProperty, rowBorder.GetResourceObservable("InteractionSelectedBrush"));
                    else if (rowHovered)
                        bgSub = rowBorder.Bind(Border.BackgroundProperty, rowBorder.GetResourceObservable("InteractionHoverBrush"));
                    else
                        rowBorder.Background = Brushes.Transparent;

                    if (hoverActions != null)
                        hoverActions.Opacity = (rowHovered || rowSelected) ? 1 : 0;
                }
                RefreshRowVisual();
                Action<bool> updateSelection = nextSel =>
                {
                    if (rowSelected == nextSel) return;
                    rowSelected = nextSel;
                    RefreshRowVisual();
                };
                rowSelectionUpdaters.Add((itemId, updateSelection));

                rowBorder.PointerEntered += (_, _) => { rowHovered = true; RefreshRowVisual(); };
                rowBorder.PointerExited += (_, _) => { rowHovered = false; RefreshRowVisual(); };

                var capturedRowId = itemId;
                rowBorder.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed) return;
                    if (string.Equals(selectedId, capturedRowId, StringComparison.Ordinal)) return;
                    selectedId = capturedRowId;
                    if (selectedKey != null) _model.TrySetString(selectedKey, capturedRowId);
                    ApplySelectionInPlace();
                    FireEvent(node, "select", JsonSerializer.SerializeToElement(capturedRowId, PluginJsonContext.Default.String),
                        new Dictionary<string, JsonElement> { ["itemId"] = JsonSerializer.SerializeToElement(capturedRowId, PluginJsonContext.Default.String) },
                        bindingScope);
                };

                if (node.ContextMenu is { Length: > 0 })
                {
                    var menu = new ContextMenu();
                    foreach (var cm in node.ContextMenu)
                    {
                        var mi = new MenuItem { Header = cm.Label, IsEnabled = cm.Enabled };
                        var cmAction = cm.Id;
                        var cmPayload = cm.Payload;
                        mi.Click += (_, _) =>
                        {
                            var p = cmPayload != null
                                ? new Dictionary<string, JsonElement>(cmPayload, StringComparer.Ordinal)
                                : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                            p["itemId"] = JsonSerializer.SerializeToElement(capturedRowId, PluginJsonContext.Default.String);
                            _onAction(cmAction, node.Id, "context_action", p);
                        };
                        menu.Items.Add(mi);
                    }
                    rowBorder.ContextMenu = menu;
                }

                nextRowCache[rowKey] = (item, rowBorder, updateSelection);
                itemsStack.Children.Add(rowBorder);
            }
            rowCache = nextRowCache;
        }

        RebuildItems();

        if (itemsKey != null && TryGetBinding(node, "items", out var itemsBind) && itemsBind != null)
        {
            SubscribeBinding(itemsBind, scope, () =>
            {
                currentItems = _model.EvaluateV2Element(itemsBind, bindingScope);
                RebuildItems();
            });
        }
        if (selectedKey != null)
        {
            scope.Add(_model.Subscribe(selectedKey, el =>
            {
                var next = el is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
                if (string.Equals(next, selectedId, StringComparison.Ordinal)) return;
                selectedId = next;
                RunOnUi(ApplySelectionInPlace);
            }));
        }

        return scroller;
    }

    private Control BuildVirtualizedTemplateList(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var template = node.Template!;
        string keyField = GetString(node, "keyField", "id");
        string? selectedKey = GetBindingPath(node, "selectedId");
        bool selectable = GetBool(node, "selectable", true);
        var listBox = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = ParseThickness(node, "padding", default),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel())
        };
        if (!selectable)
        {
            var plainItem = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>());
            plainItem.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Thickness(0)));
            plainItem.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.MarginProperty, new Thickness(0)));
            plainItem.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
            plainItem.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.FocusableProperty, false));
            listBox.Styles.Add(plainItem);
            var noHoverItem = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":pointerover"));
            noHoverItem.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(noHoverItem);
            var noSelItem = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":selected"));
            noSelItem.Setters.Add(new Avalonia.Styling.Setter(ListBoxItem.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(noSelItem);
            var noHover = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":pointerover").Template().OfType<ContentPresenter>());
            noHover.Setters.Add(new Avalonia.Styling.Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(noHover);
            var noSel = new Avalonia.Styling.Style(x => x.OfType<ListBoxItem>().Class(":selected").Template().OfType<ContentPresenter>());
            noSel.Setters.Add(new Avalonia.Styling.Setter(ContentPresenter.BackgroundProperty, Brushes.Transparent));
            listBox.Styles.Add(noSel);
        }
        ScrollViewer.SetHorizontalScrollBarVisibility(listBox, ScrollBarVisibility.Disabled);

        int count = 0;
        var currentItems = new List<JsonElement>();
        string? pendingScrollId = null;
        int scrollVersion = 0;

        void ScheduleScrollTo(string? targetId)
        {
            if (string.IsNullOrWhiteSpace(targetId)) return;
            pendingScrollId = targetId;
            int version = ++scrollVersion;
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || version != scrollVersion || !listBox.IsEffectivelyVisible) return;
                int idx = -1;
                for (int i = 0; i < currentItems.Count; i++)
                {
                    if (currentItems[i].ValueKind == JsonValueKind.Object &&
                        string.Equals(GetJsonString(currentItems[i], keyField), targetId, StringComparison.Ordinal))
                    {
                        idx = i;
                        break;
                    }
                }
                if (idx < 0) return;
                pendingScrollId = null;
                listBox.ScrollIntoView(idx);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || version != scrollVersion || !listBox.IsEffectivelyVisible) return;
                    var sv = listBox.Scroll as ScrollViewer ?? listBox.FindDescendantOfType<ScrollViewer>();
                    var container = listBox.ContainerFromIndex(idx);
                    if (sv?.Content is Visual contentVisual && container != null)
                    {
                        var pt = container.TranslatePoint(default, contentVisual);
                        if (pt.HasValue)
                        {
                            double maxY = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
                            sv.Offset = new Vector(sv.Offset.X, Math.Clamp(pt.Value.Y, 0, maxY));
                        }
                    }
                }, DispatcherPriority.Loaded);
            }, DispatcherPriority.Background);
        }

        listBox.ItemTemplate = new FuncDataTemplate<JsonElement>((item, _) =>
        {
            var id = item.ValueKind == JsonValueKind.Object ? GetJsonString(item, keyField) : null;
            var itemScope = scope.CreateChild();
            var dataScope = new PluginBindingScope(item, 0, count, bindingScope, id);
            var ctrl = RenderNode(template, itemScope, dataScope, listBox);
            ctrl.DetachedFromVisualTree += (_, _) => itemScope.Dispose();
            return ctrl;
        });

        void RefreshItems()
        {
            JsonElement? el = TryGetBinding(node, "items", out var b) && b != null
                ? _model.EvaluateV2Element(b, bindingScope)
                : (node.Props != null && node.Props.TryGetValue("items", out var s) ? s : null);
            var list = new List<JsonElement>();
            if (el is { ValueKind: JsonValueKind.Array } arr)
                foreach (var it in arr.EnumerateArray()) list.Add(it.Clone());
            currentItems = list;
            count = list.Count;
            listBox.ItemsSource = list;
            if (!string.IsNullOrWhiteSpace(pendingScrollId))
                ScheduleScrollTo(pendingScrollId);
        }

        if (selectable)
        {
            listBox.SelectionChanged += (_, _) =>
            {
                if (listBox.SelectedItem is not JsonElement el) return;
                var id = el.ValueKind == JsonValueKind.Object ? (GetJsonString(el, keyField) ?? "") : "";
                if (selectedKey != null) _model.TrySetString(selectedKey, id);
                FireEvent(node, "select", JsonSerializer.SerializeToElement(id, PluginJsonContext.Default.String),
                    new Dictionary<string, JsonElement> { ["itemId"] = JsonSerializer.SerializeToElement(id, PluginJsonContext.Default.String) },
                    bindingScope);
            };
        }

        RefreshItems();
        if (TryGetBinding(node, "items", out var ib) && ib != null) SubscribeBinding(ib, scope, RefreshItems);
        if (TryGetBinding(node, "scrollSeq", out var scrollSeqBind) && scrollSeqBind != null)
        {
            double lastSeq = _model.EvaluateV2Double(scrollSeqBind, 0, bindingScope);
            SubscribeBinding(scrollSeqBind, scope, () =>
            {
                double nextSeq = _model.EvaluateV2Double(scrollSeqBind, 0, bindingScope);
                if (Math.Abs(nextSeq - lastSeq) < 1e-6) return;
                lastSeq = nextSeq;
                var targetId = TryGetBinding(node, "scrollToId", out var tidBind) && tidBind != null
                    ? _model.EvaluateV2String(tidBind, "", bindingScope)
                    : pendingScrollId;
                ScheduleScrollTo(targetId);
            });
        }
        else if (TryGetBinding(node, "scrollToId", out var tidBind) && tidBind != null)
        {
            string lastTarget = _model.EvaluateV2String(tidBind, "", bindingScope);
            SubscribeBinding(tidBind, scope, () =>
            {
                string nextTarget = _model.EvaluateV2String(tidBind, "", bindingScope);
                if (string.IsNullOrWhiteSpace(nextTarget) || string.Equals(nextTarget, lastTarget, StringComparison.Ordinal))
                    return;
                lastTarget = nextTarget;
                ScheduleScrollTo(nextTarget);
            });
        }
        return listBox;
    }

    private static Control BuildReposRow(
        string title, string? subtitle, string? detail, string? countBadge, string? countTone, string? rightText,
        string? iconKey, bool isPinned, bool cleanDot, Func<string?, (string BgKey, string FgKey, bool HasBorder)> resolveSoft)
    {
        var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 5 };
        if (isPinned)
        {
            var pinIcon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve("pin")), Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center };
            pinIcon.Bind(PathIcon.ForegroundProperty, pinIcon.GetResourceObservable("AccentBrush"));
            Grid.SetColumn(pinIcon, 0);
            topGrid.Children.Add(pinIcon);
        }
        var nameTb = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        nameTb.Bind(TextBlock.ForegroundProperty, nameTb.GetResourceObservable("TextPrimaryBrush"));
        Grid.SetColumn(nameTb, 1);
        topGrid.Children.Add(nameTb);

        var statusStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(countBadge))
        {
            var (bgKey, fgKey, _) = resolveSoft(countTone ?? "warning");
            var cntLabel = new TextBlock { Text = countBadge, FontSize = 10.5, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            cntLabel.Bind(TextBlock.ForegroundProperty, cntLabel.GetResourceObservable(fgKey));
            var cntPill = new Border { MinWidth = 18, Height = 18, Padding = new Thickness(6, 0), CornerRadius = new CornerRadius(999), VerticalAlignment = VerticalAlignment.Center, Child = cntLabel };
            cntPill.Bind(Border.BackgroundProperty, cntPill.GetResourceObservable(bgKey));
            statusStack.Children.Add(cntPill);
        }
        else if (cleanDot)
        {
            var dot = new Ellipse { Width = 7, Height = 7, Opacity = 0.85, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
            dot.Bind(Shape.FillProperty, dot.GetResourceObservable("SuccessBrush"));
            statusStack.Children.Add(dot);
        }
        else if (!string.IsNullOrEmpty(rightText))
        {
            var rt = new TextBlock { Text = rightText, FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
            rt.Bind(TextBlock.ForegroundProperty, rt.GetResourceObservable("TextSubtleBrush"));
            statusStack.Children.Add(rt);
        }
        Grid.SetColumn(statusStack, 2);
        topGrid.Children.Add(statusStack);

        var vStack = new StackPanel { Spacing = 3, Children = { topGrid } };
        if (!string.IsNullOrEmpty(subtitle) || !string.IsNullOrEmpty(detail))
        {
            var subGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 4 };
            var branchIcon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey ?? "git")), Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center };
            branchIcon.Bind(PathIcon.ForegroundProperty, branchIcon.GetResourceObservable("TextMutedBrush"));
            Grid.SetColumn(branchIcon, 0);
            subGrid.Children.Add(branchIcon);
            var subTb = new TextBlock { Text = subtitle ?? "", FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            subTb.Bind(TextBlock.ForegroundProperty, subTb.GetResourceObservable("TextMutedBrush"));
            Grid.SetColumn(subTb, 1);
            subGrid.Children.Add(subTb);
            if (!string.IsNullOrEmpty(detail))
            {
                var detTb = new TextBlock { Text = detail, FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
                detTb.Bind(TextBlock.ForegroundProperty, detTb.GetResourceObservable("TextSubtleBrush"));
                Grid.SetColumn(detTb, 2);
                subGrid.Children.Add(detTb);
            }
            vStack.Children.Add(subGrid);
        }
        return vStack;
    }

    private static Control BuildHistoryRow(string title, string? subtitle, string? badge, string? rightText)
    {
        var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var subjTb = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeight.Medium, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        subjTb.Bind(TextBlock.ForegroundProperty, subjTb.GetResourceObservable("TextPrimaryBrush"));
        Grid.SetColumn(subjTb, 0);
        topGrid.Children.Add(subjTb);

        var revText = !string.IsNullOrEmpty(badge) ? badge : rightText;
        if (!string.IsNullOrEmpty(revText))
        {
            var revTb = new TextBlock { Text = revText, FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
            revTb.Bind(TextBlock.ForegroundProperty, revTb.GetResourceObservable("TextSubtleBrush"));
            Grid.SetColumn(revTb, 1);
            topGrid.Children.Add(revTb);
        }

        var vStack = new StackPanel { Spacing = 3, Children = { topGrid } };
        if (!string.IsNullOrEmpty(subtitle))
        {
            var metaTb = new TextBlock { Text = subtitle, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
            metaTb.Bind(TextBlock.ForegroundProperty, metaTb.GetResourceObservable("TextMutedBrush"));
            vStack.Children.Add(metaTb);
        }
        return vStack;
    }

    private (Control Row, StackPanel? HoverActions) BuildDefaultOrFilesRow(
        PluginUiV2Node node, JsonElement item, string itemId, string title, string? subtitle, string? detail,
        string? badge, string? badgeTone, string? badgeColor, string? rightText, string? iconKey,
        bool checkable, bool isChecked, bool isSelected, bool isFiles,
        Func<string?, (string BgKey, string FgKey, bool HasBorder)> resolveSoft, PluginBindingScope? bindingScope)
    {
        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = isFiles ? 5 : 7 };
        StackPanel? hoverActions = null;

        if (checkable)
        {
            var cb = new CheckBox { IsChecked = isChecked, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, isFiles ? 0 : 2, 0) };
            if (isFiles) cb.Classes.Add("compact");
            var capturedId = itemId;
            cb.IsCheckedChanged += (_, _) =>
            {
                var p = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                {
                    ["itemId"] = JsonSerializer.SerializeToElement(capturedId, PluginJsonContext.Default.String),
                    ["checked"] = JsonSerializer.SerializeToElement(cb.IsChecked == true, PluginJsonContext.Default.Boolean)
                };
                FireEvent(node, "check", extraPayload: p, bindingScope: bindingScope);
            };
            Grid.SetColumn(cb, 0);
            rowGrid.Children.Add(cb);
        }

        if (!string.IsNullOrEmpty(badge))
        {
            bool compactAsciiBadge = isFiles && badge.Length <= 2 && badge.All(c => c < 128);
            var badgeText = new TextBlock { Text = badge, FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"), FontSize = isFiles ? 10 : 10.5, FontWeight = FontWeight.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            var badgeBorder = new Border { CornerRadius = new CornerRadius(4), MinWidth = compactAsciiBadge ? 16 : (isFiles ? 20 : 18), Height = isFiles ? 16 : 18, Padding = new Thickness(compactAsciiBadge ? 0 : 5, 0), Width = compactAsciiBadge ? 16 : double.NaN, VerticalAlignment = VerticalAlignment.Center, Child = badgeText };
            if (!string.IsNullOrEmpty(badgeTone) || isFiles)
            {
                var (bgKey, fgKey, hasBorder) = resolveSoft(badgeTone);
                badgeBorder.Bind(Border.BackgroundProperty, badgeBorder.GetResourceObservable(bgKey));
                badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable(fgKey));
                if (hasBorder) { badgeBorder.BorderThickness = new Thickness(1); badgeBorder.Bind(Border.BorderBrushProperty, badgeBorder.GetResourceObservable("ColorBorderSubtle")); }
            }
            else if (TryParseBrush(badgeColor, out var bb)) { badgeBorder.Background = bb; badgeText.Foreground = Brushes.White; }
            else { badgeBorder.Bind(Border.BackgroundProperty, badgeBorder.GetResourceObservable("SurfaceMutedBrush")); badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable("TextMutedBrush")); }
            Grid.SetColumn(badgeBorder, 1);
            rowGrid.Children.Add(badgeBorder);
        }
        else if (!string.IsNullOrEmpty(iconKey))
        {
            var icon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)), Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center };
            icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable("TextMutedBrush"));
            Grid.SetColumn(icon, 1);
            rowGrid.Children.Add(icon);
        }

        var textCol = new StackPanel { Spacing = isFiles ? 1 : 2, VerticalAlignment = VerticalAlignment.Center };
        var titleRow = new DockPanel { LastChildFill = true };
        var titleTb = new TextBlock { Text = title, FontSize = isFiles ? 12.5 : 13, FontWeight = (!isFiles && isSelected) ? FontWeight.SemiBold : FontWeight.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        titleTb.Bind(TextBlock.ForegroundProperty, titleTb.GetResourceObservable("TextPrimaryBrush"));
        DockPanel.SetDock(titleTb, Dock.Left);
        titleRow.Children.Add(titleTb);
        if (!string.IsNullOrEmpty(detail))
        {
            var detTb = new TextBlock { Text = detail, FontSize = isFiles ? 11 : 11.5, Margin = new Thickness(isFiles ? 5 : 6, 0, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            detTb.Bind(TextBlock.ForegroundProperty, detTb.GetResourceObservable("TextSubtleBrush"));
            titleRow.Children.Add(detTb);
        }
        textCol.Children.Add(titleRow);
        if (!string.IsNullOrEmpty(subtitle))
        {
            var subTb = new TextBlock { Text = subtitle, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis };
            subTb.Bind(TextBlock.ForegroundProperty, subTb.GetResourceObservable("TextMutedBrush"));
            textCol.Children.Add(subTb);
        }
        Grid.SetColumn(textCol, 2);
        rowGrid.Children.Add(textCol);

        var rightStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        if (!string.IsNullOrEmpty(rightText))
        {
            var rt = new Border { CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 1), Child = new TextBlock { Text = rightText, FontSize = 10.5, Classes = { "settings-description" } } };
            rt.Bind(Border.BackgroundProperty, rt.GetResourceObservable("SurfaceMutedBrush"));
            rightStack.Children.Add(rt);
        }
        if (item.TryGetProperty("actions", out var actsEl) && actsEl.ValueKind == JsonValueKind.Array)
        {
            var actWrap = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center, Opacity = isFiles && !isSelected ? 0 : 1 };
            if (isFiles) hoverActions = actWrap;
            foreach (var act in actsEl.EnumerateArray())
            {
                if (act.ValueKind != JsonValueKind.Object) continue;
                var actId = GetJsonString(act, "id") ?? "";
                var actIcon = GetJsonString(act, "icon");
                var actLabel = GetJsonString(act, "label") ?? "";
                var actBtn = new AppButton { Classes = { "ghost", "compact" } };
                if (!string.IsNullOrEmpty(actIcon))
                {
                    actBtn.Classes.Add("icon-action");
                    actBtn.Classes.Add("small");
                    actBtn.Content = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(actIcon)), Width = isFiles ? 11 : 12, Height = isFiles ? 11 : 12 };
                    if (!string.IsNullOrEmpty(actLabel)) ToolTip.SetTip(actBtn, actLabel);
                }
                else
                {
                    actBtn.Content = actLabel;
                }
                var capturedItemId = itemId;
                actBtn.Click += (_, e) =>
                {
                    e.Handled = true;
                    var targetAction = TryGetAction(node, "item_action", out var ia) ? ia : actId;
                    var p = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                    {
                        ["itemId"] = JsonSerializer.SerializeToElement(capturedItemId, PluginJsonContext.Default.String),
                        ["actionId"] = JsonSerializer.SerializeToElement(actId, PluginJsonContext.Default.String)
                    };
                    _onAction(targetAction, node.Id, "item_action", p);
                };
                actWrap.Children.Add(actBtn);
            }
            rightStack.Children.Add(actWrap);
        }
        Grid.SetColumn(rightStack, 3);
        rowGrid.Children.Add(rightStack);
        return (rowGrid, hoverActions);
    }

    private sealed class IndexRangeList(int count) : IReadOnlyList<int>, IList
    {
        public int Count => count;
        public int this[int index] => (uint)index < (uint)count ? index : throw new ArgumentOutOfRangeException(nameof(index));
        object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
        bool IList.IsFixedSize => true;
        bool IList.IsReadOnly => true;
        bool ICollection.IsSynchronized => false;
        object ICollection.SyncRoot => this;
        int IList.Add(object? value) => throw new NotSupportedException();
        void IList.Clear() => throw new NotSupportedException();
        bool IList.Contains(object? value) => value is int i && (uint)i < (uint)count;
        int IList.IndexOf(object? value) => value is int i && (uint)i < (uint)count ? i : -1;
        void IList.Insert(int index, object? value) => throw new NotSupportedException();
        void IList.Remove(object? value) => throw new NotSupportedException();
        void IList.RemoveAt(int index) => throw new NotSupportedException();
        void ICollection.CopyTo(Array array, int index)
        {
            for (int i = 0; i < count; i++) array.SetValue(i, index + i);
        }
        public IEnumerator<int> GetEnumerator()
        {
            for (int i = 0; i < count; i++) yield return i;
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class DisposableAction(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
