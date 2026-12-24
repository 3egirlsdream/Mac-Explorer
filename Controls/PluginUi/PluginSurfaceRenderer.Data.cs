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
using MacExplorer.Controls;
using MacExplorer.PluginSdk;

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

        var colDefs = new ColumnDefinitions(string.Join(",", columns.Select(c => c.WidthSpec)));
        var headerGrid = new Grid { ColumnDefinitions = colDefs, Margin = isExcel ? new Thickness(0) : new Thickness(8, 0) };
        var sortIndicators = new Dictionary<string, TextBlock>(StringComparer.Ordinal);
        var headerScopes = new List<PluginRenderScope>();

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
            headerGrid.ColumnDefinitions = colDefs;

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
                        Padding = new Thickness(isExcel ? 6 : 2, 0),
                        Height = 26,
                        MinHeight = 26,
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
                    headerCell = hdrBorder;
                }
                Grid.SetColumn(headerCell, i);
                headerGrid.Children.Add(headerCell);
            }
            UpdateSortIndicators();
        }
        RebuildHeader();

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
        var activeRowScopes = new List<PluginRenderScope>();

        JsonElement? GetRowsElement()
        {
            if (TryGetBinding(node, "items", out var b) && b != null)
                return _model.EvaluateV2Element(b, bindingScope);
            if (node.Props != null && node.Props.TryGetValue("items", out var s)) return s;
            return null;
        }

        string keyField = GetString(node, "keyField", "id");
        bool clientSort = GetBool(node, "clientSort", true);

        void RebuildRows()
        {
            foreach (var rs in activeRowScopes) rs.Dispose();
            activeRowScopes.Clear();
            var rows = new List<JsonElement>();
            if (GetRowsElement() is { ValueKind: JsonValueKind.Array } arr)
            {
                foreach (var it in arr.EnumerateArray())
                    if (it.ValueKind == JsonValueKind.Object) rows.Add(it.Clone());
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

            var controls = new List<ListBoxItem>(rows.Count);
            for (int r = 0; r < rows.Count; r++)
            {
                var rowEl = rows[r];
                var rowId = GetJsonString(rowEl, keyField) ?? "";
                var rowScope = scope.CreateChild();
                activeRowScopes.Add(rowScope);
                var dataScope = new PluginBindingScope(rowEl, r, rows.Count, bindingScope, rowId);

                var rowGrid = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions(colDefs.ToString()),
                    Margin = isExcel ? new Thickness(0) : new Thickness(8, 4),
                    MinHeight = isExcel ? 26 : 28
                };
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
                        TextBlock tb = selectableText && !isRowNumCol
                            ? new SelectableTextBlock
                            {
                                Text = val,
                                FontSize = 12,
                                FontWeight = isFirstHeaderDataRow ? FontWeight.SemiBold : FontWeight.Normal,
                                TextWrapping = TextWrapping.NoWrap,
                                TextTrimming = TextTrimming.CharacterEllipsis,
                                VerticalAlignment = VerticalAlignment.Center,
                                HorizontalAlignment = ParseHAlign(isFirstHeaderDataRow ? "left" : col.Align),
                                Margin = isExcel ? new Thickness(8, 0) : new Thickness(0)
                            }
                            : new TextBlock
                            {
                                Text = val,
                                FontSize = isRowNumCol ? 11 : 12,
                                FontWeight = isFirstHeaderDataRow ? FontWeight.SemiBold : FontWeight.Normal,
                                TextTrimming = TextTrimming.CharacterEllipsis,
                                VerticalAlignment = VerticalAlignment.Center,
                                HorizontalAlignment = ParseHAlign(isRowNumCol ? "center" : col.Align),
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
                            Child = cellCtrl
                        };
                        rowScope.Add(cellBorder.Bind(Border.BorderBrushProperty, cellBorder.GetResourceObservable("WorkspaceDividerBrush")));
                        if (isRowNumCol)
                            rowScope.Add(cellBorder.Bind(Border.BackgroundProperty, cellBorder.GetResourceObservable("SurfaceMutedBrush")));
                        else if (isFirstHeaderDataRow)
                            rowScope.Add(cellBorder.Bind(Border.BackgroundProperty, cellBorder.GetResourceObservable("InteractionSelectedBrush")));
                        cellCtrl = cellBorder;
                    }
                    Grid.SetColumn(cellCtrl, c);
                    rowGrid.Children.Add(cellCtrl);
                }

                var lbi = new ListBoxItem
                {
                    Content = rowGrid,
                    Padding = new Thickness(0),
                    Tag = rowId,
                    IsSelected = !string.IsNullOrEmpty(rowId) && string.Equals(rowId, selectedId, StringComparison.Ordinal)
                };
                controls.Add(lbi);
            }
            listBox.ItemsSource = controls;
        }

        listBox.SelectionChanged += (_, _) =>
        {
            if (listBox.SelectedItem is not ListBoxItem { Tag: string id }) return;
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
        }));

        RebuildRows();
        if (TryGetBinding(node, "columns", out var colsBind) && colsBind != null)
        {
            SubscribeBinding(colsBind, scope, () =>
            {
                if (_model.EvaluateV2Element(colsBind, bindingScope) is { ValueKind: JsonValueKind.Array } arr)
                {
                    columns = ParseTableColumnsFromElement(arr);
                    sortKey = "";
                    sortDir = "asc";
                    RebuildHeader();
                    RebuildRows();
                }
            });
        }
        if (TryGetBinding(node, "items", out var ib) && ib != null) SubscribeBinding(ib, scope, RebuildRows);
        if (sortKeyBound != null) scope.Add(_model.Subscribe(sortKeyBound, el => { sortKey = el?.GetString() ?? ""; RunOnUi(() => { UpdateSortIndicators(); RebuildRows(); }); }));
        if (sortDirBound != null) scope.Add(_model.Subscribe(sortDirBound, el => { sortDir = el?.GetString() ?? "asc"; RunOnUi(() => { UpdateSortIndicators(); RebuildRows(); }); }));

        var tableGrid = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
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
            hScroll.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width > 0)
                    tableGrid.MinWidth = e.NewSize.Width;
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
                        Height = isFilesVariant ? 20 : 28,
                        MinHeight = isFilesVariant ? 20 : 28,
                        Padding = new Thickness(4, isFilesVariant ? 0 : 2),
                        CornerRadius = new CornerRadius(isFilesVariant ? 4 : 6),
                        Margin = new Thickness(2, itemsStack.Children.Count == 0 ? (isFilesVariant ? 1 : 2) : (isFilesVariant ? 4 : 8), 0, isFilesVariant ? 1 : 2),
                        Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children = { chev, groupText } }
                    };
                    if (!isFilesVariant) headerBtn.Classes.Add("compact");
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
            count = list.Count;
            listBox.ItemsSource = list;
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
                    if (isFiles) { actBtn.Width = 22; actBtn.MinWidth = 22; actBtn.Height = 20; actBtn.MinHeight = 20; }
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

    private sealed class DisposableAction(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
