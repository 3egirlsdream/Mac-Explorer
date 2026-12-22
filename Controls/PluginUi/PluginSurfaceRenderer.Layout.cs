using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;

namespace MacExplorer.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    private Control BuildFlex(
        PluginUiV2Node node,
        PluginRenderScope scope,
        PluginBindingScope? bindingScope,
        Orientation defaultOrientation,
        bool defaultWrap)
    {
        var dir = GetString(node, "direction", defaultOrientation == Orientation.Vertical ? "column" : "row").ToLowerInvariant();
        bool isCol = dir.StartsWith("column", StringComparison.Ordinal);
        bool reverse = dir.EndsWith("reverse", StringComparison.Ordinal);
        double gap = node.Style?.Gap ?? GetDouble(node, "gap", GetDouble(node, "spacing", 8));
        var flex = new PluginFlexPanel
        {
            Orientation = isCol ? Orientation.Vertical : Orientation.Horizontal,
            Reverse = reverse,
            Wrap = GetBool(node, "wrap", defaultWrap),
            Justify = GetString(node, "justify", "start"),
            AlignItems = GetString(node, "alignItems", isCol ? "stretch" : "center"),
            ColumnGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap),
            RowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap)
        };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                flex.Children.Add(RenderNode(child, scope, bindingScope, flex));
        }
        return WrapOptionalContainer(flex, node, scope, bindingScope);
    }

    private Control BuildStack(
        PluginUiV2Node node,
        Orientation orientation,
        PluginRenderScope scope,
        PluginBindingScope? bindingScope)
    {
        var panel = new StackPanel
        {
            Orientation = orientation,
            Spacing = node.Style?.Gap ?? GetDouble(node, "spacing", 8)
        };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                panel.Children.Add(RenderNode(child, scope, bindingScope, panel));
        }
        return WrapOptionalContainer(panel, node, scope, bindingScope);
    }

    private Control BuildGrid(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var grid = new Grid
        {
            ColumnSpacing = node.Style?.ColumnGap ?? GetDouble(node, "columnSpacing", node.Style?.Gap ?? GetDouble(node, "spacing", 8)),
            RowSpacing = node.Style?.RowGap ?? GetDouble(node, "rowSpacing", node.Style?.Gap ?? GetDouble(node, "spacing", 8))
        };
        var cols = GetString(node, "columns");
        if (!string.IsNullOrWhiteSpace(cols)) grid.ColumnDefinitions = new ColumnDefinitions(cols);
        var rows = GetString(node, "rows");
        if (!string.IsNullOrWhiteSpace(rows)) grid.RowDefinitions = new RowDefinitions(rows);

        if (node.Children != null)
        {
            foreach (var child in node.Children)
                grid.Children.Add(RenderNode(child, scope, bindingScope, grid));
        }
        return WrapOptionalContainer(grid, node, scope, bindingScope);
    }

    private Control BuildResponsiveGrid(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        double gap = node.Style?.Gap ?? GetDouble(node, "gap", GetDouble(node, "spacing", 10));
        var grid = new PluginResponsiveGrid
        {
            MinItemWidth = GetDouble(node, "minItemWidth", 180),
            MinColumns = TryGetInt(node, "minColumns", out var minC) ? minC : 1,
            MaxColumns = TryGetInt(node, "maxColumns", out var maxC) ? maxC : 8,
            FixedColumns = TryGetInt(node, "columns", out var fc) ? fc : 0,
            ColumnGap = node.Style?.ColumnGap ?? GetDouble(node, "columnGap", gap),
            RowGap = node.Style?.RowGap ?? GetDouble(node, "rowGap", gap),
            ItemAspectRatio = GetDouble(node, "itemAspectRatio", 0)
        };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                grid.Children.Add(RenderNode(child, scope, bindingScope, grid));
        }
        return WrapOptionalContainer(grid, node, scope, bindingScope);
    }

    private Control BuildDock(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var dock = new DockPanel
        {
            LastChildFill = GetBool(node, "lastChildFill", true)
        };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                dock.Children.Add(RenderNode(child, scope, bindingScope, dock));
        }
        return WrapOptionalContainer(dock, node, scope, bindingScope);
    }

    private Control BuildSplitPane(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var children = node.Children ?? [];
        var orientation = GetString(node, "orientation", "horizontal");
        bool vertical = string.Equals(orientation, "vertical", StringComparison.OrdinalIgnoreCase);
        bool workspaceStyle = string.Equals(GetString(node, "variant", "workspace"), "workspace", StringComparison.OrdinalIgnoreCase);
        var sizes = GetStringArray(node, "sizes");
        var minSizes = GetDoubleArray(node, "minSizes");
        double splitterSize = GetDouble(node, "splitterSize", 6);

        var grid = new Grid();
        if (workspaceStyle)
            scope.Add(grid.Bind(Panel.BackgroundProperty, grid.GetResourceObservable("WorkspaceContentBrush")));

        for (int i = 0; i < children.Length; i++)
        {
            var lenSpec = i < sizes.Length ? sizes[i] : "*";
            double minSize = i < minSizes.Length ? minSizes[i] : 160;
            if (!vertical) grid.ColumnDefinitions.Add(ParseColumnDef(lenSpec, minSize));
            else grid.RowDefinitions.Add(ParseRowDef(lenSpec, minSize));

            var childCtrl = RenderNode(children[i], scope, bindingScope, grid);
            if (!vertical) Grid.SetColumn(childCtrl, i * 2);
            else Grid.SetRow(childCtrl, i * 2);
            grid.Children.Add(childCtrl);

            if (i < children.Length - 1)
            {
                if (!vertical) grid.ColumnDefinitions.Add(new ColumnDefinition(splitterSize, GridUnitType.Pixel));
                else grid.RowDefinitions.Add(new RowDefinition(splitterSize, GridUnitType.Pixel));

                var splitter = new GridSplitter
                {
                    ResizeDirection = vertical ? GridResizeDirection.Rows : GridResizeDirection.Columns,
                    ResizeBehavior = GridResizeBehavior.PreviousAndNext,
                    Background = Brushes.Transparent,
                    Cursor = new Cursor(vertical ? StandardCursorType.SizeNorthSouth : StandardCursorType.SizeWestEast)
                };
                if (workspaceStyle)
                {
                    var isVert = vertical;
                    splitter.Template = new FuncControlTemplate<GridSplitter>((_, _) =>
                    {
                        var hairline = new Border
                        {
                            Width = isVert ? double.NaN : 1,
                            Height = isVert ? 1 : double.NaN,
                            HorizontalAlignment = isVert ? HorizontalAlignment.Stretch : HorizontalAlignment.Center,
                            VerticalAlignment = isVert ? VerticalAlignment.Center : VerticalAlignment.Stretch
                        };
                        hairline.Bind(Border.BackgroundProperty, hairline.GetResourceObservable("WorkspaceDividerBrush"));
                        return new Border { Background = Brushes.Transparent, Child = hairline };
                    });
                }
                if (!vertical) Grid.SetColumn(splitter, i * 2 + 1);
                else Grid.SetRow(splitter, i * 2 + 1);
                grid.Children.Add(splitter);
            }
        }
        return WrapOptionalContainer(grid, node, scope, bindingScope);
    }

    private Control BuildOverlay(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var panel = new Panel { ClipToBounds = node.Style?.ClipToBounds ?? GetBool(node, "clipToBounds", true) };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                panel.Children.Add(RenderNode(child, scope, bindingScope, panel));
        }
        return WrapOptionalContainer(panel, node, scope, bindingScope);
    }

    private Control BuildBox(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var border = new Border
        {
            Padding = node.Style?.Padding != null
                ? ParseThicknessString(node.Style.Padding, default)
                : ParseThickness(node, "padding", default),
            CornerRadius = new CornerRadius(Math.Clamp(node.Style?.CornerRadius ?? GetDouble(node, "cornerRadius", 0), 0, 999)),
            ClipToBounds = node.Style?.ClipToBounds ?? GetBool(node, "clipToBounds", false)
        };
        ApplyBorderStyle(border, node.Style, node, scope, bindingScope);

        if (node.Children is { Length: 1 })
            border.Child = RenderNode(node.Children[0], scope, bindingScope, border);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = node.Style?.Gap ?? GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children)
                stack.Children.Add(RenderNode(c, scope, bindingScope, stack));
            border.Child = stack;
        }

        if (TryGetAction(node, "click", out _) || (node.LocalOn != null && node.LocalOn.ContainsKey("click")))
        {
            border.Cursor = new Cursor(StandardCursorType.Hand);
            border.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(border).Properties.IsLeftButtonPressed) return;
                FireEvent(node, "click", bindingScope: bindingScope);
            };
        }

        var hoverBg = GetString(node, "hoverBackground");
        if (!string.IsNullOrEmpty(hoverBg))
        {
            IBrush? normalBg = border.Background;
            border.PointerEntered += (_, _) =>
            {
                normalBg = border.Background;
                if (TryParseBrush(hoverBg, out var hb)) border.Background = hb;
                else if (Application.Current?.TryFindResource(hoverBg, border.ActualThemeVariant, out var res) == true && res is IBrush rb)
                    border.Background = rb;
            };
            border.PointerExited += (_, _) => border.Background = normalBg;
        }

        if (GetString(node, "tooltip") is { Length: > 0 } tip && !HasBinding(node, "tooltip"))
            ToolTip.SetTip(border, tip);

        return border;
    }

    private Control BuildCard(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var border = new Border
        {
            Classes = { "settings-group" },
            Padding = node.Style?.Padding != null
                ? ParseThicknessString(node.Style.Padding, new Thickness(12))
                : ParseThickness(node, "padding", new Thickness(12)),
            ClipToBounds = node.Style?.ClipToBounds ?? GetBool(node, "clipToBounds", false)
        };
        if (node.Children is { Length: 1 })
            border.Child = RenderNode(node.Children[0], scope, bindingScope, border);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = node.Style?.Gap ?? GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children)
                stack.Children.Add(RenderNode(c, scope, bindingScope, stack));
            border.Child = stack;
        }
        return border;
    }

    private Control BuildPane(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var border = new Border
        {
            Padding = node.Style?.Padding != null
                ? ParseThicknessString(node.Style.Padding, default)
                : ParseThickness(node, "padding", default),
            ClipToBounds = true
        };
        scope.Add(border.Bind(Border.BackgroundProperty, border.GetResourceObservable("WorkspaceContentBrush")));
        if (node.Children is { Length: 1 })
            border.Child = RenderNode(node.Children[0], scope, bindingScope, border);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = node.Style?.Gap ?? GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children)
                stack.Children.Add(RenderNode(c, scope, bindingScope, stack));
            border.Child = stack;
        }
        return border;
    }

    private Control BuildPaneBand(PluginUiV2Node node, bool bottomBorder, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        bool hasBorder = GetBool(node, "border", true);
        var defaultPad = bottomBorder ? new Thickness(12, 10) : new Thickness(10);
        var border = new Border
        {
            Padding = node.Style?.Padding != null
                ? ParseThicknessString(node.Style.Padding, defaultPad)
                : ParseThickness(node, "padding", defaultPad),
            BorderThickness = !hasBorder
                ? new Thickness(0)
                : (bottomBorder ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0))
        };
        scope.Add(border.Bind(Border.BackgroundProperty, border.GetResourceObservable("WorkspaceContentBrush")));
        scope.Add(border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("WorkspaceDividerBrush")));
        if (node.Children is { Length: 1 })
            border.Child = RenderNode(node.Children[0], scope, bindingScope, border);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = node.Style?.Gap ?? GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children)
                stack.Children.Add(RenderNode(c, scope, bindingScope, stack));
            border.Child = stack;
        }
        return border;
    }

    private Control BuildTabs(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var children = node.Children ?? [];
        var boundKey = GetBindingPath(node, "value") ?? GetBindingPath(node, "activeTab");
        var tabItems = new List<(string Id, string Label, string? Icon, Control Content, AppButton Button)>();

        string initial = boundKey != null
            ? (_model.Get(boundKey, bindingScope)?.GetString() ?? GetString(node, "value", ""))
            : GetString(node, "value", "");
        if (string.IsNullOrEmpty(initial) && children.Length > 0)
            initial = GetString(children[0], "tabId", children[0].Id is { Length: > 0 } id ? id : "0");

        var headerTrack = new Border
        {
            Classes = { "settings-pill-track" },
            CornerRadius = new CornerRadius(8.5),
            Padding = new Thickness(2.5),
            HorizontalAlignment = GetBool(node, "stretch", false) ? HorizontalAlignment.Stretch : HorizontalAlignment.Left
        };
        var tabBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        headerTrack.Child = tabBar;

        var contentHost = new Panel();
        string current = initial;

        void SyncTabs(string activeId)
        {
            current = activeId;
            foreach (var item in tabItems)
            {
                bool active = string.Equals(item.Id, activeId, StringComparison.Ordinal);
                item.Button.Classes.Set("active", active);
                item.Content.IsVisible = active;
            }
        }

        for (int i = 0; i < children.Length; i++)
        {
            var child = children[i];
            var tabId = GetString(child, "tabId", child.Id is { Length: > 0 } id ? id : i.ToString());
            var label = GetString(child, "tabTitle", GetString(child, "label", $"Tab {i + 1}"));
            var iconKey = GetString(child, "tabIcon", GetString(child, "icon"));

            object btnContent;
            var tb = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
            if (!string.IsNullOrEmpty(iconKey))
            {
                var ic = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)), Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
                btnContent = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Children = { ic, tb } };
            }
            else
            {
                btnContent = tb;
            }

            var btn = new AppButton
            {
                Classes = { "settings-pill-item" },
                Content = btnContent,
                Height = 26,
                MinHeight = 26,
                CornerRadius = new CornerRadius(6.5),
                Padding = new Thickness(12, 0)
            };
            var captured = tabId;
            btn.Click += (_, _) =>
            {
                if (string.Equals(current, captured, StringComparison.Ordinal)) return;
                SyncTabs(captured);
                var valEl = JsonSerializer.SerializeToElement(captured, PluginJsonContext.Default.String);
                if (boundKey != null) _model.TrySetString(boundKey, captured);
                FireEvent(node, "change", valEl, bindingScope: bindingScope);
            };
            tabBar.Children.Add(btn);

            var content = RenderNode(child, scope, bindingScope, contentHost);
            contentHost.Children.Add(content);
            tabItems.Add((tabId, label, iconKey, content, btn));
        }

        SyncTabs(current);
        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                if (el is { ValueKind: JsonValueKind.String } s)
                    RunOnUi(() => SyncTabs(s.GetString() ?? ""));
            }));
        }

        var headerWrap = new Border
        {
            Padding = ParseThickness(node, "headerPadding", new Thickness(0, 0, 0, 8)),
            Child = headerTrack
        };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        Grid.SetRow(headerWrap, 0);
        Grid.SetRow(contentHost, 1);
        layout.Children.Add(headerWrap);
        layout.Children.Add(contentHost);
        return WrapOptionalContainer(layout, node, scope, bindingScope);
    }

    private Control BuildExpander(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var title = GetString(node, "title", "");
        var boundKey = GetBindingPath(node, "expanded");
        bool expanded = boundKey != null
            ? _model.EvaluateV2Bool(node.Bindings!["expanded"], bindingScope)
            : GetBool(node, "expanded", true);

        var bodyHost = new Border { IsVisible = expanded, Padding = new Thickness(0, 6, 0, 0) };
        if (node.Children is { Length: 1 })
            bodyHost.Child = RenderNode(node.Children[0], scope, bindingScope, bodyHost);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = node.Style?.Gap ?? GetDouble(node, "spacing", 6) };
            foreach (var c in node.Children)
                stack.Children.Add(RenderNode(c, scope, bindingScope, stack));
            bodyHost.Child = stack;
        }

        var chev = new PathIcon
        {
            Data = expanded ? MacExplorer.Assets.Icons.ChevronDownGeometry : MacExplorer.Assets.Icons.ChevronRightGeometry,
            Width = 10,
            Height = 10,
            VerticalAlignment = VerticalAlignment.Center
        };
        scope.Add(chev.Bind(PathIcon.ForegroundProperty, chev.GetResourceObservable("TextMutedBrush")));

        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        scope.Add(titleBlock.Bind(TextBlock.ForegroundProperty, titleBlock.GetResourceObservable("TextPrimaryBrush")));
        BindTextProperty(titleBlock, node, "title", scope, bindingScope);

        var headerBtn = new AppButton
        {
            Classes = { "ghost", "compact" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(4, 2),
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children = { chev, titleBlock }
            }
        };

        void ApplyExpanded(bool isExp)
        {
            expanded = isExp;
            bodyHost.IsVisible = isExp;
            chev.Data = isExp ? MacExplorer.Assets.Icons.ChevronDownGeometry : MacExplorer.Assets.Icons.ChevronRightGeometry;
        }

        headerBtn.Click += (_, _) =>
        {
            bool next = !expanded;
            ApplyExpanded(next);
            var valEl = JsonSerializer.SerializeToElement(next, PluginJsonContext.Default.Boolean);
            if (boundKey != null) _model.TrySetBool(boundKey, next);
            FireEvent(node, "change", valEl, bindingScope: bindingScope);
        };

        if (boundKey != null)
        {
            BindBool(node, "expanded", scope, bindingScope, ApplyExpanded);
        }

        var stackRoot = new StackPanel { Children = { headerBtn, bodyHost } };
        return WrapOptionalContainer(stackRoot, node, scope, bindingScope);
    }

    private Control BuildScroll(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = GetBool(node, "horizontal", false)
                ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            Padding = node.Style?.Padding != null
                ? ParseThicknessString(node.Style.Padding, default)
                : ParseThickness(node, "padding", default)
        };
        if (node.Children is { Length: 1 })
            sv.Content = RenderNode(node.Children[0], scope, bindingScope, sv);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = node.Style?.Gap ?? GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children)
                stack.Children.Add(RenderNode(c, scope, bindingScope, stack));
            sv.Content = stack;
        }

        if (TryGetAction(node, "load_more", out _))
        {
            double threshold = Math.Max(24, GetDouble(node, "loadMoreThreshold", 96));
            bool triggered = false;
            sv.ScrollChanged += (_, e) =>
            {
                if (sv.Extent.Height <= sv.Viewport.Height + 1) return;
                double remaining = sv.Extent.Height - (sv.Offset.Y + sv.Viewport.Height);
                if (remaining > threshold + 48) { triggered = false; return; }
                if (e.OffsetDelta.Y <= 0 || triggered) return;
                if (remaining <= threshold)
                {
                    triggered = true;
                    FireEvent(node, "load_more", bindingScope: bindingScope);
                }
            };
        }

        return sv;
    }

    private Control BuildDivider(PluginUiV2Node node)
    {
        bool vertical = string.Equals(GetString(node, "orientation"), "vertical", StringComparison.OrdinalIgnoreCase);
        var b = new Border
        {
            Width = vertical ? 1 : double.NaN,
            Height = vertical ? double.NaN : 1,
            Margin = ParseThickness(node, "margin", vertical ? new Thickness(4, 2) : new Thickness(0, 4))
        };
        b.Bind(Border.BackgroundProperty, b.GetResourceObservable("WorkspaceDividerBrush"));
        return b;
    }

    private Control BuildEmptyState(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8,
            Margin = new Thickness(GetDouble(node, "padding", 24))
        };
        var iconKey = GetString(node, "icon");
        if (!string.IsNullOrEmpty(iconKey))
        {
            double iconSize = GetDouble(node, "iconSize", 22);
            double boxSize = GetDouble(node, "iconBoxSize", 48);
            var icon = new PathIcon
            {
                Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)),
                Width = iconSize,
                Height = iconSize,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            scope.Add(icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable(GetBrushKey(GetString(node, "tone"), "AccentBrush"))));
            var iconBox = new Border
            {
                Width = boxSize,
                Height = boxSize,
                CornerRadius = new CornerRadius(12),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2),
                Child = icon
            };
            scope.Add(iconBox.Bind(Border.BackgroundProperty, iconBox.GetResourceObservable("SurfaceMutedBrush")));
            stack.Children.Add(iconBox);
        }
        var title = new TextBlock
        {
            Text = GetString(node, "title", ""),
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        scope.Add(title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("TextPrimaryBrush")));
        BindTextProperty(title, node, "title", scope, bindingScope);
        stack.Children.Add(title);

        var desc = new TextBlock
        {
            Text = GetString(node, "description", ""),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = GetDouble(node, "maxDescriptionWidth", 340)
        };
        scope.Add(desc.Bind(TextBlock.ForegroundProperty, desc.GetResourceObservable("TextMutedBrush")));
        BindTextProperty(desc, node, "description", scope, bindingScope);
        desc.IsVisible = !string.IsNullOrEmpty(desc.Text) || HasBinding(node, "description");
        stack.Children.Add(desc);

        if (node.Children is { Length: > 0 })
        {
            var actions = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 6, 0, 0)
            };
            foreach (var c in node.Children)
                actions.Children.Add(RenderNode(c, scope, bindingScope, actions));
            stack.Children.Add(actions);
        }
        return stack;
    }

    private Control BuildDropZone(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var acceptExts = GetStringArray(node, "acceptExtensions")
            .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool allowMultiple = GetBool(node, "allowMultiple", true);
        bool allowDirs = GetBool(node, "allowDirectories", true);

        var border = new Border
        {
            CornerRadius = new CornerRadius(Math.Clamp(node.Style?.CornerRadius ?? GetDouble(node, "cornerRadius", 10), 0, 999)),
            Padding = node.Style?.Padding != null
                ? ParseThicknessString(node.Style.Padding, new Thickness(16))
                : ParseThickness(node, "padding", new Thickness(16)),
            BorderThickness = new Thickness(node.Style?.BorderWidth ?? 1.5),
            ClipToBounds = true
        };
        scope.Add(border.Bind(Border.BackgroundProperty, border.GetResourceObservable("SurfaceMutedBrush")));
        scope.Add(border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("WorkspaceDividerBrush")));

        if (node.Children is { Length: 1 })
            border.Child = RenderNode(node.Children[0], scope, bindingScope, border);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            foreach (var c in node.Children)
                stack.Children.Add(RenderNode(c, scope, bindingScope, stack));
            border.Child = stack;
        }
        else
        {
            border.Child = new TextBlock
            {
                Text = GetString(node, "placeholder", "拖入文件或文件夹到这里"),
                Classes = { "settings-description" },
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        DragDrop.SetAllowDrop(border, true);

        void SetDraggingVisual(bool dragging)
        {
            if (dragging)
            {
                border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("AccentBrush"));
                border.Bind(Border.BackgroundProperty, border.GetResourceObservable("InteractionSelectedBrush"));
            }
            else
            {
                border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("WorkspaceDividerBrush"));
                border.Bind(Border.BackgroundProperty, border.GetResourceObservable("SurfaceMutedBrush"));
            }
        }

        border.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            if (e.DataTransfer.Contains(DataFormat.File))
            {
                e.DragEffects = DragDropEffects.Copy;
                SetDraggingVisual(true);
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
            }
            e.Handled = true;
        });

        border.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDraggingVisual(false));

        border.AddHandler(DragDrop.DropEvent, (_, e) =>
        {
            SetDraggingVisual(false);
            var files = e.DataTransfer.TryGetFiles();
            if (files == null) return;

            var accepted = new List<string>();
            foreach (var f in files)
            {
                var local = f.TryGetLocalPath();
                if (string.IsNullOrWhiteSpace(local)) continue;
                bool isDir = Directory.Exists(local);
                if (isDir && !allowDirs) continue;
                if (!isDir && acceptExts.Count > 0 && !acceptExts.Contains(Path.GetExtension(local))) continue;
                accepted.Add(local);
                if (!allowMultiple) break;
            }
            if (accepted.Count == 0) return;

            _onDropPaths?.Invoke(accepted.ToArray());

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartArray();
                foreach (var p in accepted)
                {
                    bool isDir = Directory.Exists(p);
                    long size = 0;
                    if (!isDir) { try { size = new FileInfo(p).Length; } catch { } }
                    w.WriteStartObject();
                    w.WriteString("path", p);
                    w.WriteString("name", Path.GetFileName(p));
                    w.WriteBoolean("isDirectory", isDir);
                    w.WriteNumber("size", size);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            using var doc = JsonDocument.Parse(ms.ToArray());
            var filesEl = doc.RootElement.Clone();

            var extra = new Dictionary<string, JsonElement>(StringComparer.Ordinal) { ["files"] = filesEl };
            FireEvent(node, "drop", filesEl, extra, bindingScope);
            e.Handled = true;
        });

        return border;
    }

    private Control WrapOptionalContainer(Control inner, PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var style = node.Style;
        var pad = style?.Padding != null ? ParseThicknessString(style.Padding, default) : ParseThickness(node, "padding", default);
        var bg = style?.Background ?? GetString(node, "background");
        var borderColor = style?.BorderColor ?? GetString(node, "borderColor");
        var borderWidth = style?.BorderWidth ?? (TryGetDouble(node, "borderWidth", out var bw) ? bw : 0);
        var radius = style?.CornerRadius ?? GetDouble(node, "cornerRadius", 0);
        var shadow = style?.Shadow;
        if (pad == default && string.IsNullOrEmpty(bg) && string.IsNullOrEmpty(borderColor) && borderWidth <= 0 && radius <= 0 && string.IsNullOrEmpty(shadow))
            return inner;

        var border = new Border
        {
            Padding = pad,
            CornerRadius = new CornerRadius(Math.Clamp(radius, 0, 999)),
            ClipToBounds = style?.ClipToBounds ?? (radius > 0 && string.IsNullOrEmpty(shadow)),
            Child = inner
        };
        if (!string.IsNullOrEmpty(bg))
        {
            if (TryParseBrush(bg, out var b)) border.Background = b;
            else scope.Add(border.Bind(Border.BackgroundProperty, border.GetResourceObservable(bg)));
        }
        if (borderWidth > 0) border.BorderThickness = new Thickness(Math.Clamp(borderWidth, 0, 24));
        if (!string.IsNullOrEmpty(borderColor))
        {
            if (TryParseBrush(borderColor, out var bb)) border.BorderBrush = bb;
            else scope.Add(border.Bind(Border.BorderBrushProperty, border.GetResourceObservable(borderColor)));
        }
        if (!string.IsNullOrEmpty(shadow))
            ApplyShadow(border, shadow, scope);
        return border;
    }
}
