using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Preview;
using MacExplorer.Views;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Event callback raised by rendered A2UI controls when an interactive node triggers an action.
/// </summary>
public delegate void PluginSurfaceActionCallback(
    string actionId,
    string? nodeId,
    string eventType,
    Dictionary<string, JsonElement>? payload);

/// <summary>
/// AOT-safe native Avalonia renderer for A2UI Plugin Surfaces.
/// Renders composable catalog nodes using MacExplorer's compact macOS styles and binds
/// properties reactively to <see cref="PluginDataModel"/> for 120fps host-local updates.
/// </summary>
public sealed class PluginSurfaceRenderer : IDisposable
{
    private readonly PluginDataModel _model;
    private readonly Func<string?, string?> _resolveImagePath;
    private readonly PluginSurfaceActionCallback _onAction;
    private readonly List<IDisposable> _subscriptions = [];
    private const int MaxSurfaceImageEdge = 2048;
    private readonly PluginBitmapCache _bitmapCache = new(96L * 1024 * 1024, maxEntries: 256, shareGlobalBudget: true);
    private readonly SemaphoreSlim _imageLoadGate = new(2, 2);
    private readonly List<DispatcherTimer> _timers = [];
    private readonly List<(Action Suspend, Action Resume)> _imageLifecycle = [];
    private readonly CancellationTokenSource _disposeCts = new();
    private bool _active;
    private bool _disposed;

    public PluginSurfaceRenderer(
        PluginDataModel model,
        Func<string?, string?> resolveImagePath,
        PluginSurfaceActionCallback onAction,
        bool active = true)
    {
        _model = model;
        _resolveImagePath = resolveImagePath;
        _onAction = onAction;
        _active = active;
    }

    internal void SetActive(bool active)
    {
        if (_disposed || _active == active) return;
        _active = active;
        if (active)
        {
            foreach (var item in _imageLifecycle) item.Resume();
            return;
        }

        foreach (var item in _imageLifecycle) item.Suspend();
        _bitmapCache.TrimMemory(DateTime.UtcNow.AddTicks(1));
    }

    public Control Render(PluginUiNode node)
    {
        var control = BuildNode(node);
        ApplyCommonLayoutAndBindings(control, node);
        AttachContextMenu(control, node);
        return control;
    }

    private Control BuildNode(PluginUiNode node) => (node.Type ?? "column").ToLowerInvariant() switch
    {
        "row" => BuildStack(node, Orientation.Horizontal),
        "column" => BuildStack(node, Orientation.Vertical),
        "grid" => BuildGrid(node),
        "split_pane" => BuildSplitPane(node),
        "overlay" => BuildOverlay(node),
        "card" => BuildCard(node),
        "pane" => BuildPane(node),
        "pane_header" => BuildPaneBand(node, bottomBorder: true),
        "pane_footer" => BuildPaneBand(node, bottomBorder: false),
        "scroll" => BuildScroll(node),
        "divider" => BuildDivider(node),
        "spacer" => new Border { Background = Brushes.Transparent, MinWidth = GetDouble(node, "width", 0), MinHeight = GetDouble(node, "height", 0) },
        "empty_state" => BuildEmptyState(node),
        "text" => BuildText(node),
        "badge" => BuildBadge(node),
        "banner" => BuildBanner(node),
        "button" => BuildButton(node),
        "segmented" => BuildSegmented(node),
        "slider" => BuildSlider(node),
        "toggle" => BuildToggle(node),
        "text_input" => BuildTextInput(node),
        "select" => BuildSelect(node),
        "image" => BuildImage(node),
        "zoom_viewport" => BuildZoomViewport(node),
        "compare_slider" => BuildCompareSlider(node),
        "diff_viewer" => BuildDiffViewer(node),
        "list" => BuildList(node),
        _ => BuildStack(node, Orientation.Vertical)
    };

    // ── Layout Primitives ────────────────────────────────────────────────────

    private Control BuildStack(PluginUiNode node, Orientation orientation)
    {
        var panel = new StackPanel
        {
            Orientation = orientation,
            Spacing = GetDouble(node, "spacing", 8)
        };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                panel.Children.Add(Render(child));
        }
        return WrapOptionalContainer(panel, node);
    }

    private Control BuildGrid(PluginUiNode node)
    {
        var grid = new Grid
        {
            ColumnSpacing = GetDouble(node, "columnSpacing", GetDouble(node, "spacing", 8)),
            RowSpacing = GetDouble(node, "rowSpacing", GetDouble(node, "spacing", 8))
        };
        var cols = GetString(node, "columns");
        if (!string.IsNullOrWhiteSpace(cols)) grid.ColumnDefinitions = new ColumnDefinitions(cols);
        var rows = GetString(node, "rows");
        if (!string.IsNullOrWhiteSpace(rows)) grid.RowDefinitions = new RowDefinitions(rows);

        if (node.Children != null)
        {
            foreach (var child in node.Children)
            {
                var ctrl = Render(child);
                if (TryGetInt(child, "col", out var c)) Grid.SetColumn(ctrl, c);
                if (TryGetInt(child, "row", out var r)) Grid.SetRow(ctrl, r);
                if (TryGetInt(child, "colSpan", out var cs) && cs > 1) Grid.SetColumnSpan(ctrl, cs);
                if (TryGetInt(child, "rowSpan", out var rs) && rs > 1) Grid.SetRowSpan(ctrl, rs);
                grid.Children.Add(ctrl);
            }
        }
        return WrapOptionalContainer(grid, node);
    }

    private Control BuildSplitPane(PluginUiNode node)
    {
        var children = node.Children ?? [];
        var orientation = GetString(node, "orientation", "horizontal");
        bool vertical = string.Equals(orientation, "vertical", StringComparison.OrdinalIgnoreCase);
        bool workspaceStyle = string.Equals(GetString(node, "variant", "workspace"), "workspace", StringComparison.OrdinalIgnoreCase);
        var sizes = GetStringArray(node, "sizes");
        var minSizes = GetDoubleArray(node, "minSizes");

        var grid = new Grid();
        if (workspaceStyle)
            grid.Bind(Panel.BackgroundProperty, grid.GetResourceObservable("WorkspaceContentBrush"));

        for (int i = 0; i < children.Length; i++)
        {
            var lenSpec = i < sizes.Length ? sizes[i] : "*";
            double minSize = i < minSizes.Length ? minSizes[i] : 160;
            if (!vertical)
                grid.ColumnDefinitions.Add(ParseColumnDef(lenSpec, minSize));
            else
                grid.RowDefinitions.Add(ParseRowDef(lenSpec, minSize));

            var childCtrl = Render(children[i]);
            if (!vertical) Grid.SetColumn(childCtrl, i * 2);
            else Grid.SetRow(childCtrl, i * 2);
            grid.Children.Add(childCtrl);

            if (i < children.Length - 1)
            {
                if (!vertical)
                    grid.ColumnDefinitions.Add(new ColumnDefinition(6, GridUnitType.Pixel));
                else
                    grid.RowDefinitions.Add(new RowDefinition(6, GridUnitType.Pixel));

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
        return WrapOptionalContainer(grid, node);
    }

    private Control BuildPane(PluginUiNode node)
    {
        var border = new Border
        {
            Padding = ParseThickness(node, "padding", new Thickness(0)),
            ClipToBounds = true
        };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("WorkspaceContentBrush"));
        if (node.Children is { Length: 1 })
            border.Child = Render(node.Children[0]);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children) stack.Children.Add(Render(c));
            border.Child = stack;
        }
        return border;
    }

    private Control BuildPaneBand(PluginUiNode node, bool bottomBorder)
    {
        bool hasBorder = GetBool(node, "border", true);
        var border = new Border
        {
            Padding = ParseThickness(node, "padding", bottomBorder ? new Thickness(12, 10) : new Thickness(10)),
            BorderThickness = !hasBorder
                ? new Thickness(0)
                : (bottomBorder ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0))
        };
        border.Bind(Border.BackgroundProperty, border.GetResourceObservable("WorkspaceContentBrush"));
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("WorkspaceDividerBrush"));
        if (node.Children is { Length: 1 })
            border.Child = Render(node.Children[0]);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children) stack.Children.Add(Render(c));
            border.Child = stack;
        }
        return border;
    }

    private Control BuildOverlay(PluginUiNode node)
    {
        var panel = new Panel { ClipToBounds = GetBool(node, "clipToBounds", true) };
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                panel.Children.Add(Render(child));
        }
        return WrapOptionalContainer(panel, node);
    }

    private Control BuildCard(PluginUiNode node)
    {
        var border = new Border
        {
            Classes = { "settings-group" },
            Padding = ParseThickness(node, "padding", new Thickness(12)),
            ClipToBounds = GetBool(node, "clipToBounds", false)
        };
        if (node.Children is { Length: 1 })
            border.Child = Render(node.Children[0]);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children) stack.Children.Add(Render(c));
            border.Child = stack;
        }
        return border;
    }

    private Control BuildScroll(PluginUiNode node)
    {
        var sv = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = GetBool(node, "horizontal", false)
                ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        if (node.Children is { Length: 1 })
            sv.Content = Render(node.Children[0]);
        else if (node.Children is { Length: > 1 })
        {
            var stack = new StackPanel { Spacing = GetDouble(node, "spacing", 8) };
            foreach (var c in node.Children) stack.Children.Add(Render(c));
            sv.Content = stack;
        }
        return sv;
    }

    private Control BuildDivider(PluginUiNode node)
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

    private Control BuildEmptyState(PluginUiNode node)
    {
        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 8,
            Margin = new Thickness(24)
        };
        var iconKey = GetString(node, "icon");
        if (!string.IsNullOrEmpty(iconKey))
        {
            var icon = new PathIcon
            {
                Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)),
                Width = 22,
                Height = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable(GetBrushKey(GetString(node, "tone"), "AccentBrush")));
            var iconBox = new Border
            {
                Width = 48,
                Height = 48,
                CornerRadius = new CornerRadius(12),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 2),
                Child = icon
            };
            iconBox.Bind(Border.BackgroundProperty, iconBox.GetResourceObservable("SurfaceMutedBrush"));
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
        title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable("TextPrimaryBrush"));
        BindTextProperty(title, node, "title");
        stack.Children.Add(title);

        var desc = new TextBlock
        {
            Text = GetString(node, "description", ""),
            FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 340
        };
        desc.Bind(TextBlock.ForegroundProperty, desc.GetResourceObservable("TextMutedBrush"));
        BindTextProperty(desc, node, "description");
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
                actions.Children.Add(Render(c));
            stack.Children.Add(actions);
        }
        return stack;
    }

    // ── Display Primitives ───────────────────────────────────────────────────

    private Control BuildText(PluginUiNode node)
    {
        var variant = GetString(node, "variant", "body");
        bool selectable = GetBool(node, "selectable", false);
        TextBlock tb = selectable ? new SelectableTextBlock() : new TextBlock();
        tb.Text = GetString(node, "text", "");
        tb.TextWrapping = GetBool(node, "wrap", false) ? TextWrapping.Wrap : TextWrapping.NoWrap;
        tb.TextTrimming = GetBool(node, "wrap", false) ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        tb.VerticalAlignment = VerticalAlignment.Center;

        switch (variant)
        {
            case "title":
                tb.FontSize = 14;
                tb.FontWeight = FontWeight.SemiBold;
                break;
            case "section":
                tb.Classes.Add("settings-section-title");
                break;
            case "muted" or "caption":
                tb.Classes.Add("settings-description");
                if (variant == "caption") tb.FontSize = 11;
                break;
            case "mono":
                tb.FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace");
                tb.FontSize = 11.5;
                break;
            default:
                tb.Classes.Add("settings-label");
                break;
        }

        if (TryGetDouble(node, "fontSize", out var fs) && fs > 0) tb.FontSize = fs;
        if (GetBool(node, "bold", false)) tb.FontWeight = FontWeight.SemiBold;
        if (GetString(node, "tone") is { Length: > 0 } tone)
            tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable(GetBrushKey(tone, "TextPrimaryBrush")));
        else if (GetString(node, "color") is { Length: > 0 } hex && TryParseBrush(hex, out var brush))
            tb.Foreground = brush;

        BindTextProperty(tb, node, "text");
        return tb;
    }

    private Control BuildBadge(PluginUiNode node)
    {
        var variant = (GetString(node, "variant", "pill") ?? "pill").ToLowerInvariant();
        if (variant == "dot")
        {
            var dot = new Ellipse
            {
                Width = GetDouble(node, "size", 7),
                Height = GetDouble(node, "size", 7),
                Opacity = 0.85,
                VerticalAlignment = VerticalAlignment.Center
            };
            dot.Bind(Shape.FillProperty, dot.GetResourceObservable(GetBrushKey(GetString(node, "tone", "success"), "SuccessBrush")));
            return dot;
        }

        var label = new TextBlock
        {
            Text = GetString(node, "text", ""),
            FontSize = variant == "chip" ? 11.5 : 11,
            FontWeight = variant is "chip" or "overlay" ? FontWeight.Medium : FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (variant is "chip" or "status")
            label.FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace");
        BindTextProperty(label, node, "text");

        Control inner = label;
        var iconKey = GetString(node, "icon");
        if (!string.IsNullOrEmpty(iconKey))
        {
            var icon = new PathIcon
            {
                Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)),
                Width = 10,
                Height = 10,
                VerticalAlignment = VerticalAlignment.Center
            };
            icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable("TextMutedBrush"));
            inner = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { icon, label }
            };
        }

        var pill = new Border
        {
            CornerRadius = new CornerRadius(variant is "count" or "overlay" ? 999 : variant is "chip" or "status" ? 4 : 6),
            Padding = variant switch
            {
                "status" => new Thickness(0),
                "count" => new Thickness(6, 1),
                "overlay" => new Thickness(10, 4),
                _ => new Thickness(8, 2.5)
            },
            MinWidth = variant is "count" or "status" ? 18 : 0,
            Height = variant == "status" ? 18 : double.NaN,
            VerticalAlignment = VerticalAlignment.Center,
            Child = inner
        };
        if (GetString(node, "tooltip") is { Length: > 0 } tip)
            ToolTip.SetTip(pill, tip);
        if (HasBinding(node, "tooltip"))
            BindString(node, "tooltip", t => ToolTip.SetTip(pill, string.IsNullOrEmpty(t) ? null : t));

        void ApplyTone(string? tone, string? hex)
        {
            if (variant == "overlay")
            {
                bool isAccent = string.Equals(tone, "accent", StringComparison.OrdinalIgnoreCase);
                pill.Background = isAccent
                    ? new SolidColorBrush(Color.FromArgb(215, 0, 114, 245))
                    : new SolidColorBrush(Color.FromArgb(185, 24, 24, 28));
                pill.BoxShadow = new BoxShadows(new BoxShadow
                {
                    OffsetX = 0,
                    OffsetY = 1,
                    Blur = 6,
                    Color = Color.FromArgb(36, 0, 0, 0)
                });
                label.Foreground = Brushes.White;
                return;
            }
            if (!string.IsNullOrEmpty(hex) && TryParseBrush(hex, out var custom))
            {
                pill.Background = custom;
                label.Foreground = Brushes.White;
                return;
            }
            if (variant == "chip")
            {
                pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("SurfaceMutedBrush"));
                label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("TextSecondaryBrush"));
                return;
            }
            switch ((tone ?? "neutral").ToLowerInvariant())
            {
                case "accent":
                    pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("InteractionSelectedBrush"));
                    label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("AccentBrush"));
                    break;
                case "success":
                    pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("GitSuccessBgBrush"));
                    label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("SuccessBrush"));
                    break;
                case "warning":
                    pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("GitWarningBgBrush"));
                    label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("WarningBrush"));
                    break;
                case "danger":
                    pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("GitDangerBgBrush"));
                    label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("DangerBrush"));
                    break;
                default:
                    pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("SurfaceMutedBrush"));
                    label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("TextMutedBrush"));
                    break;
            }
        }

        ApplyTone(GetString(node, "tone"), GetString(node, "color"));
        BindString(node, "color", c => ApplyTone(GetString(node, "tone"), c));
        BindString(node, "tone", t => ApplyTone(t, GetString(node, "color")));
        return pill;
    }

    private Control BuildBanner(PluginUiNode node)
    {
        var severity = (GetString(node, "severity", "info") ?? "info").ToLowerInvariant();
        var (bg, iconKey, brushKey) = severity switch
        {
            "danger" or "error" => (Color.FromArgb(26, 255, 59, 48), "warning", "DangerBrush"),
            "warning" => (Color.FromArgb(28, 255, 159, 10), "warning", "WarningBrush"),
            "success" => (Color.FromArgb(24, 52, 199, 89), "check", "SuccessBrush"),
            _ => (Color.FromArgb(22, 0, 122, 255), "eye", "AccentBrush")
        };

        var stack = new StackPanel { Spacing = 5 };
        var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var icon = new PathIcon
        {
            Data = Geometry.Parse(PluginIconCatalog.Resolve(GetString(node, "icon") ?? iconKey)),
            Width = 13,
            Height = 13,
            VerticalAlignment = VerticalAlignment.Center
        };
        icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable(brushKey));
        var title = new TextBlock
        {
            Text = GetString(node, "title", ""),
            FontSize = 12,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable(brushKey));
        BindTextProperty(title, node, "title");
        head.Children.Add(icon);
        head.Children.Add(title);
        stack.Children.Add(head);

        var msg = new TextBlock
        {
            Text = GetString(node, "message", ""),
            Classes = { "settings-description" },
            TextWrapping = TextWrapping.Wrap
        };
        BindTextProperty(msg, node, "message");
        msg.IsVisible = !string.IsNullOrEmpty(msg.Text) || HasBinding(node, "message");
        stack.Children.Add(msg);

        if (node.Children is { Length: > 0 })
        {
            var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 0) };
            foreach (var c in node.Children) actionsRow.Children.Add(Render(c));
            stack.Children.Add(actionsRow);
        }

        return new Border
        {
            Background = new SolidColorBrush(bg),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 8),
            Child = stack
        };
    }

    // ── Input & Action Primitives ────────────────────────────────────────────

    private Control BuildButton(PluginUiNode node)
    {
        var style = GetString(node, "style", "secondary");
        var iconKey = GetString(node, "icon");
        var labelText = GetString(node, "label", "");
        bool iconOnly = string.IsNullOrEmpty(labelText) && !HasBinding(node, "label") && !string.IsNullOrEmpty(iconKey);

        var btn = new AppButton();
        if (style is "primary" or "secondary" or "ghost") btn.Classes.Add(style);
        else btn.Classes.Add("secondary");
        if (GetBool(node, "compact", true)) btn.Classes.Add("compact");
        if (iconOnly) { btn.Classes.Add("icon-action"); btn.Classes.Add("small"); }
        if (GetBool(node, "stretch", false))
        {
            btn.HorizontalAlignment = HorizontalAlignment.Stretch;
            btn.HorizontalContentAlignment = HorizontalAlignment.Center;
        }

        if (!string.IsNullOrEmpty(iconKey) && !iconOnly)
        {
            var inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            inner.Children.Add(new PathIcon
            {
                Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)),
                Width = 12,
                Height = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            var tb = new TextBlock { Text = labelText, VerticalAlignment = VerticalAlignment.Center };
            BindTextProperty(tb, node, "label");
            inner.Children.Add(tb);
            btn.Content = inner;
        }
        else if (!string.IsNullOrEmpty(iconKey))
        {
            btn.Content = new PathIcon
            {
                Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)),
                Width = 13,
                Height = 13
            };
        }
        else
        {
            var tb = new TextBlock { Text = labelText, VerticalAlignment = VerticalAlignment.Center };
            BindTextProperty(tb, node, "label");
            btn.Content = tb;
        }

        if (GetString(node, "tooltip") is { Length: > 0 } tip)
            ToolTip.SetTip(btn, tip);

        btn.Click += (_, _) =>
        {
            // Support direct host-local DataModel mutation if node specifies setKey / setValue!
            if (GetString(node, "setKey") is { Length: > 0 } setKey &&
                node.Props != null && node.Props.TryGetValue("setValue", out var setVal))
            {
                _model.TrySet(setKey, setVal);
            }
            if (TryGetAction(node, "click", out var actionId))
                _onAction(actionId, node.Id, "click", ExtractPayload(node));
        };
        return btn;
    }

    private Control BuildSegmented(PluginUiNode node)
    {
        var options = GetOptions(node);
        bool stretch = GetBool(node, "stretch", false);
        var container = new Border
        {
            Classes = { "settings-pill-track" },
            CornerRadius = new CornerRadius(8.5),
            Padding = new Thickness(2.5),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = stretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Left
        };

        Panel hostPanel;
        if (stretch)
        {
            var grid = new Grid { ColumnSpacing = 3 };
            for (int i = 0; i < Math.Max(1, options.Count); i++)
                grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
            hostPanel = grid;
        }
        else
        {
            hostPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        }
        var buttons = new List<(string Value, AppButton Button)>();

        string? boundKey = GetBindingPath(node, "value");
        string currentVal = boundKey != null
            ? (_model.Get(boundKey)?.GetString() ?? GetString(node, "value", ""))
            : GetString(node, "value", "");

        void SyncActive(string activeVal)
        {
            foreach (var (val, btn) in buttons)
                btn.Classes.Set("active", string.Equals(val, activeVal, StringComparison.Ordinal));
        }

        for (int idx = 0; idx < options.Count; idx++)
        {
            var opt = options[idx];
            var btn = new AppButton
            {
                Classes = { "settings-pill-item" },
                Content = new TextBlock
                {
                    Text = opt.Label,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                Height = 26,
                MinHeight = 26,
                CornerRadius = new CornerRadius(6.5),
                Padding = stretch ? new Thickness(8, 0) : new Thickness(12, 0),
                MinWidth = stretch ? 0 : 52
            };
            if (!string.IsNullOrEmpty(opt.Description)) ToolTip.SetTip(btn, opt.Description);
            var val = opt.Value;
            btn.Click += (_, _) =>
            {
                SyncActive(val);
                if (boundKey != null) _model.TrySetString(boundKey, val);
                if (TryGetAction(node, "change", out var actionId))
                {
                    var payload = ExtractPayload(node) ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    payload["value"] = JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.String);
                    _onAction(actionId, node.Id, "change", payload);
                }
            };
            if (hostPanel is Grid) Grid.SetColumn(btn, idx);
            buttons.Add((val, btn));
            hostPanel.Children.Add(btn);
        }

        SyncActive(currentVal);
        if (boundKey != null)
        {
            _subscriptions.Add(_model.Subscribe(boundKey, el =>
            {
                if (el is { ValueKind: JsonValueKind.String } s)
                    RunOnUi(() => SyncActive(s.GetString() ?? ""));
            }));
        }

        container.Child = hostPanel;
        return container;
    }

    private Control BuildSlider(PluginUiNode node)
    {
        double min = GetDouble(node, "min", 0);
        double max = GetDouble(node, "max", 100);
        double step = GetDouble(node, "step", 1);
        var boundKey = GetBindingPath(node, "value");
        double initial = boundKey != null
            ? _model.EvaluateDouble(node.Bindings!["value"], GetDouble(node, "value", min))
            : GetDouble(node, "value", min);

        var slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(initial, min, max),
            SmallChange = step,
            LargeChange = step * 10,
            TickFrequency = step,
            IsSnapToTickEnabled = GetBool(node, "snap", false),
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = GetDouble(node, "minWidth", 120)
        };

        bool updating = false;
        slider.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty || updating) return;
            double v = slider.Value;
            if (boundKey != null)
            {
                updating = true;
                try { _model.TrySetDouble(boundKey, v); }
                finally { updating = false; }
            }
            if (TryGetAction(node, "change", out var actionId))
            {
                var payload = ExtractPayload(node) ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                payload["value"] = JsonSerializer.SerializeToElement(v, PluginJsonContext.Default.Double);
                _onAction(actionId, node.Id, "change", payload);
            }
        };

        if (boundKey != null)
        {
            _subscriptions.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating) return;
                if (el is { ValueKind: JsonValueKind.Number } num && num.TryGetDouble(out var d))
                {
                    RunOnUi(() =>
                    {
                        updating = true;
                        try { slider.Value = Math.Clamp(d, min, max); }
                        finally { updating = false; }
                    });
                }
            }));
        }

        return slider;
    }

    private Control BuildToggle(PluginUiNode node)
    {
        var boundKey = GetBindingPath(node, "value");
        bool initial = boundKey != null
            ? _model.EvaluateBool(node.Bindings!["value"])
            : GetBool(node, "value", false);

        var sw = new ToggleSwitch
        {
            Classes = { "compact" },
            IsChecked = initial,
            OnContent = "",
            OffContent = "",
            VerticalAlignment = VerticalAlignment.Center
        };
        bool updating = false;
        sw.IsCheckedChanged += (_, _) =>
        {
            if (updating) return;
            bool val = sw.IsChecked == true;
            if (boundKey != null)
            {
                updating = true;
                try { _model.TrySetBool(boundKey, val); }
                finally { updating = false; }
            }
            if (TryGetAction(node, "change", out var actionId))
            {
                var payload = ExtractPayload(node) ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                payload["value"] = JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.Boolean);
                _onAction(actionId, node.Id, "change", payload);
            }
        };

        if (boundKey != null)
        {
            _subscriptions.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating) return;
                bool next = PluginDataModel.IsTruthy(el);
                RunOnUi(() =>
                {
                    updating = true;
                    try { sw.IsChecked = next; }
                    finally { updating = false; }
                });
            }));
        }

        var label = GetString(node, "label");
        if (string.IsNullOrEmpty(label)) return sw;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        row.Children.Add(sw);
        row.Children.Add(new TextBlock { Text = label, Classes = { "settings-label" }, VerticalAlignment = VerticalAlignment.Center });
        return row;
    }

    private Control BuildTextInput(PluginUiNode node)
    {
        var variant = (GetString(node, "variant", "default") ?? "default").ToLowerInvariant();
        bool multiline = GetBool(node, "multiline", variant == "commit");
        var boundKey = GetBindingPath(node, "value");
        string initial = boundKey != null
            ? _model.EvaluateString(node.Bindings!["value"], GetString(node, "value", ""))
            : GetString(node, "value", "");

        var tb = new TextBox
        {
            Text = initial,
            PlaceholderText = GetString(node, "placeholder", ""),
            AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center
        };

        if (variant == "search")
        {
            tb.Classes.Add("search-input");
            tb.Background = Brushes.Transparent;
            tb.BorderBrush = Brushes.Transparent;
            tb.BorderThickness = new Thickness(0);
            tb.FontSize = 12;
            tb.Padding = new Thickness(6, 0, 2, 0);
            tb.MinHeight = 26;
            tb.Height = 26;
        }
        else if (variant == "commit")
        {
            tb.Background = Brushes.Transparent;
            tb.BorderBrush = Brushes.Transparent;
            tb.BorderThickness = new Thickness(0);
            tb.CornerRadius = new CornerRadius(6);
            tb.Padding = new Thickness(7, 5);
            tb.FontSize = 12;
            tb.MinHeight = GetDouble(node, "minHeight", 62);
            tb.MaxHeight = GetDouble(node, "maxHeight", 120);
        }
        else
        {
            tb.Height = multiline ? double.NaN : 30;
            tb.MinHeight = multiline ? GetDouble(node, "minHeight", 64) : 30;
            tb.MaxHeight = multiline ? GetDouble(node, "maxHeight", 140) : 30;
            if (multiline) tb.Classes.Add("multiline");
        }

        AppButton? clearBtn = null;
        bool updating = false;
        int debounceMs = Math.Clamp((int)GetDouble(node, "debounceMs", 220), 0, 2000);
        DispatcherTimer? changeDebounce = null;
        string? immediateChangeAction = null;
        if (TryGetAction(node, "change", out var changeAction))
        {
            if (debounceMs == 0)
            {
                immediateChangeAction = changeAction;
            }
            else
            {
                changeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(debounceMs) };
                changeDebounce.Tick += (_, _) =>
                {
                    changeDebounce.Stop();
                    var payload = ExtractPayload(node) ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    payload["value"] = JsonSerializer.SerializeToElement(tb.Text ?? "", PluginJsonContext.Default.String);
                    _onAction(changeAction, node.Id, "change", payload);
                };
                _timers.Add(changeDebounce);
            }
        }

        tb.TextChanged += (_, _) =>
        {
            if (clearBtn != null) clearBtn.IsVisible = !string.IsNullOrEmpty(tb.Text);
            if (updating) return;
            var val = tb.Text ?? "";
            if (boundKey != null)
            {
                updating = true;
                try { _model.TrySetString(boundKey, val); }
                finally { updating = false; }
            }
            if (immediateChangeAction != null)
            {
                var payload = ExtractPayload(node) ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                payload["value"] = JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.String);
                _onAction(immediateChangeAction, node.Id, "change", payload);
            }
            else if (changeDebounce != null)
            {
                changeDebounce.Stop();
                changeDebounce.Start();
            }
        };

        tb.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (!multiline || e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control)))
            {
                if (TryGetAction(node, "submit", out var submitAction))
                {
                    var payload = ExtractPayload(node) ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    payload["value"] = JsonSerializer.SerializeToElement(tb.Text ?? "", PluginJsonContext.Default.String);
                    _onAction(submitAction, node.Id, "submit", payload);
                    e.Handled = true;
                }
            }
        };

        if (boundKey != null)
        {
            _subscriptions.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating) return;
                var next = el is { ValueKind: JsonValueKind.String } s ? (s.GetString() ?? "") : "";
                RunOnUi(() =>
                {
                    if (tb.Text == next) return;
                    updating = true;
                    try { tb.Text = next; }
                    finally { updating = false; }
                });
            }));
        }

        if (variant == "search")
        {
            var searchIcon = new PathIcon
            {
                Data = Geometry.Parse(PluginIconCatalog.Resolve("search")),
                Width = 12,
                Height = 12,
                VerticalAlignment = VerticalAlignment.Center
            };
            searchIcon.Bind(PathIcon.ForegroundProperty, searchIcon.GetResourceObservable("TextMutedBrush"));

            clearBtn = new AppButton
            {
                Classes = { "ghost", "compact", "icon-action", "small" },
                IsVisible = !string.IsNullOrEmpty(tb.Text),
                Width = 18,
                Height = 18,
                Padding = new Thickness(0),
                Content = new PathIcon
                {
                    Data = Geometry.Parse(PluginIconCatalog.Resolve("close")),
                    Width = 10,
                    Height = 10
                }
            };
            clearBtn.Click += (_, _) =>
            {
                tb.Text = "";
                tb.Focus();
            };

            var innerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(searchIcon, 0);
            Grid.SetColumn(tb, 1);
            Grid.SetColumn(clearBtn, 2);
            innerGrid.Children.Add(searchIcon);
            innerGrid.Children.Add(tb);
            innerGrid.Children.Add(clearBtn);

            var wrap = new Border
            {
                Height = 28,
                Padding = new Thickness(8, 0),
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                ClipToBounds = false,
                Child = innerGrid
            };
            wrap.Bind(Border.BackgroundProperty, wrap.GetResourceObservable("SurfaceMutedBrush"));
            wrap.Bind(Border.BoxShadowProperty, wrap.GetResourceObservable("SettingsSurfaceShadow"));
            return wrap;
        }

        if (variant == "commit")
        {
            var wrap = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2),
                ClipToBounds = false,
                Child = tb
            };
            wrap.Bind(Border.BackgroundProperty, wrap.GetResourceObservable("SurfaceMutedBrush"));
            wrap.Bind(Border.BoxShadowProperty, wrap.GetResourceObservable("SettingsSurfaceShadow"));
            return wrap;
        }

        return tb;
    }

    private Control BuildSelect(PluginUiNode node)
    {
        var options = GetOptions(node);
        var boundKey = GetBindingPath(node, "value");
        string initial = boundKey != null
            ? _model.EvaluateString(node.Bindings!["value"], GetString(node, "value", ""))
            : GetString(node, "value", "");

        var combo = new AppComboBox
        {
            Height = 30,
            VerticalAlignment = VerticalAlignment.Center
        };
        foreach (var opt in options)
            combo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Value });

        void SyncSelect(string val)
        {
            for (int i = 0; i < options.Count; i++)
            {
                if (string.Equals(options[i].Value, val, StringComparison.Ordinal))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }
        }

        bool updating = false;
        SyncSelect(initial);
        combo.SelectionChanged += (_, _) =>
        {
            if (updating || combo.SelectedItem is not ComboBoxItem item || item.Tag is not string val) return;
            if (boundKey != null)
            {
                updating = true;
                try { _model.TrySetString(boundKey, val); }
                finally { updating = false; }
            }
            if (TryGetAction(node, "change", out var actionId))
            {
                var payload = ExtractPayload(node) ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                payload["value"] = JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.String);
                _onAction(actionId, node.Id, "change", payload);
            }
        };

        if (boundKey != null)
        {
            _subscriptions.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating || el is not { ValueKind: JsonValueKind.String } s) return;
                RunOnUi(() =>
                {
                    updating = true;
                    try { SyncSelect(s.GetString() ?? ""); }
                    finally { updating = false; }
                });
            }));
        }

        return combo;
    }

    // ── Visual & Media Primitives ────────────────────────────────────────────

    private Control BuildImage(PluginUiNode node)
    {
        var visual = new PluginVisualImage
        {
            Stretch = GetString(node, "fit", "contain") switch
            {
                "cover" => Stretch.UniformToFill,
                "fill" => Stretch.Fill,
                "none" => Stretch.None,
                _ => Stretch.Uniform
            },
            ShowCheckerboard = GetBool(node, "checkerboard", false),
            CornerRadiusValue = GetDouble(node, "cornerRadius", 0),
            Opacity = Math.Clamp(GetDouble(node, "opacity", 1.0), 0.0, 1.0),
            ClipLeft = GetDouble(node, "clipLeft", 0.0),
            ClipRight = GetDouble(node, "clipRight", 1.0)
        };

        string? currentPath = GetString(node, "path");
        string? diffPath = GetString(node, "blendDifferencePath");
        int generation = 0;
        CancellationTokenSource? activeLoad = null;

        void CancelActiveLoad()
        {
            var cts = activeLoad;
            activeLoad = null;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        void ClearSource() => _bitmapCache.ClearVisual(visual);

        void ReloadSource()
        {
            if (_disposed) return;
            if (!_active)
            {
                CancelActiveLoad();
                ClearSource();
                return;
            }
            var nextGeneration = Interlocked.Increment(ref generation);
            CancelActiveLoad();
            if (!string.IsNullOrEmpty(diffPath) && !string.IsNullOrEmpty(currentPath))
            {
                var realA = _resolveImagePath(currentPath);
                var realB = _resolveImagePath(diffPath);
                if (realA != null && realB != null)
                {
                    var diffKey = $"diff::{FileCacheIdentity(realA)}::{FileCacheIdentity(realB)}";
                    if (_bitmapCache.TryBind(visual, diffKey)) return;
                    ClearSource();
                    var loadCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                    activeLoad = loadCts;
                    _ = LoadDifferenceAsync(nextGeneration, diffKey, realA, realB, loadCts);
                    return;
                }
            }
            if (string.IsNullOrWhiteSpace(currentPath))
            {
                ClearSource();
                return;
            }
            var resolved = _resolveImagePath(currentPath);
            if (resolved == null) { ClearSource(); return; }
            var key = "image::" + FileCacheIdentity(resolved);
            if (_bitmapCache.TryBind(visual, key)) return;
            ClearSource();
            var imageCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
            activeLoad = imageCts;
            _ = LoadImageAsync(nextGeneration, key, resolved, imageCts);
        }

        async Task LoadImageAsync(
            int expectedGeneration,
            string key,
            string resolved,
            CancellationTokenSource cts)
        {
            bool entered = false;
            try
            {
                await _imageLoadGate.WaitAsync(cts.Token);
                entered = true;
                var bytes = await BoundedImageDecoder.ReadSourceAsync(resolved, cts.Token);
                if (bytes == null) return;
                var bmp = await Task.Run(
                    () => BoundedImageDecoder.Decode(bytes, MaxSurfaceImageEdge, cts.Token),
                    cts.Token);
                if (bmp == null) return;
                if (_disposed || !_active || cts.IsCancellationRequested ||
                    expectedGeneration != Volatile.Read(ref generation))
                {
                    bmp.Dispose();
                    return;
                }
                _bitmapCache.BindOrAdd(visual, key, bmp);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (entered) _imageLoadGate.Release();
                if (ReferenceEquals(activeLoad, cts)) activeLoad = null;
                cts.Dispose();
            }
        }

        async Task LoadDifferenceAsync(
            int expectedGeneration,
            string key,
            string realA,
            string realB,
            CancellationTokenSource cts)
        {
            bool entered = false;
            try
            {
                await _imageLoadGate.WaitAsync(cts.Token);
                entered = true;
                var diffBmp = await PluginVisualImage.CreateDifferenceBitmapAsync(realA, realB, token: cts.Token);
                if (diffBmp == null) return;
                if (_disposed || !_active || cts.IsCancellationRequested ||
                    expectedGeneration != Volatile.Read(ref generation))
                {
                    diffBmp.Dispose();
                    return;
                }
                _bitmapCache.BindOrAdd(visual, key, diffBmp);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (entered) _imageLoadGate.Release();
                if (ReferenceEquals(activeLoad, cts)) activeLoad = null;
                cts.Dispose();
            }
        }

        void SuspendSource()
        {
            generation++;
            CancelActiveLoad();
            ClearSource();
        }

        _imageLifecycle.Add((SuspendSource, ReloadSource));
        ReloadSource();
        bool? explicitPercent = TryGetBool(node, "percent");
        bool opacityPercent = explicitPercent ?? false;
        bool clipLeftPercent = explicitPercent ?? false;
        bool clipRightPercent = explicitPercent ?? false;

        double ToFraction(double v, ref bool isPercent)
        {
            if (explicitPercent.HasValue)
                return Math.Clamp(explicitPercent.Value ? v / 100.0 : v, 0.0, 1.0);
            if (v > 1.0) isPercent = true;
            return Math.Clamp(isPercent ? v / 100.0 : v, 0.0, 1.0);
        }

        BindString(node, "path", p => { currentPath = p; ReloadSource(); });
        BindString(node, "blendDifferencePath", p => { diffPath = p; ReloadSource(); });
        BindDouble(node, "opacity", v => visual.Opacity = ToFraction(v, ref opacityPercent));
        BindDouble(node, "clipLeft", v => visual.ClipLeft = ToFraction(v, ref clipLeftPercent));
        BindDouble(node, "clipRight", v => visual.ClipRight = ToFraction(v, ref clipRightPercent));
        BindBool(node, "checkerboard", v => visual.ShowCheckerboard = v);

        // Optional flicker timer for rapid A/B blink comparison (host-local, 0 IPC)
        if (HasBinding(node, "flicker") || GetBool(node, "flicker", false))
        {
            int intervalMs = Math.Clamp((int)GetDouble(node, "flickerMs", 450), 150, 2000);
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
            bool phase = true;
            bool requested = false;
            timer.Tick += (_, _) =>
            {
                phase = !phase;
                visual.Opacity = phase ? 1.0 : 0.0;
            };
            _timers.Add(timer);

            void SetFlicker(bool active)
            {
                requested = active;
                if (active)
                {
                    phase = true;
                    visual.Opacity = 1.0;
                    if (_active) timer.Start();
                    else timer.Stop();
                }
                else
                {
                    timer.Stop();
                    if (HasBinding(node, "opacity"))
                    {
                        var op = _model.EvaluateDouble(node.Bindings!["opacity"], opacityPercent ? 100.0 : 1.0);
                        visual.Opacity = ToFraction(op, ref opacityPercent);
                    }
                    else
                    {
                        visual.Opacity = Math.Clamp(GetDouble(node, "opacity", 1.0), 0.0, 1.0);
                    }
                }
            }
            SetFlicker(HasBinding(node, "flicker") ? _model.EvaluateBool(node.Bindings!["flicker"]) : GetBool(node, "flicker", false));
            BindBool(node, "flicker", SetFlicker);
            _imageLifecycle.Add((
                () => timer.Stop(),
                () =>
                {
                    if (!requested) return;
                    phase = true;
                    visual.Opacity = 1.0;
                    timer.Start();
                }));
        }

        return visual;
    }

    private Control BuildZoomViewport(PluginUiNode node)
    {
        var vp = new PluginZoomViewport(GetDouble(node, "minZoom", 0.2), GetDouble(node, "maxZoom", 16.0));
        if (node.Children is { Length: 1 })
            vp.ViewportChild = Render(node.Children[0]);
        else if (node.Children is { Length: > 1 })
        {
            var overlay = new Panel();
            foreach (var c in node.Children) overlay.Children.Add(Render(c));
            vp.ViewportChild = overlay;
        }

        var zoomKey = GetBindingPath(node, "zoom");
        bool syncing = false;
        vp.ZoomChanged += z =>
        {
            if (syncing || zoomKey == null) return;
            syncing = true;
            try { _model.TrySetDouble(zoomKey, Math.Round(z * 100.0)); }
            finally { syncing = false; }
        };

        if (zoomKey != null)
        {
            BindDouble(node, "zoom", v =>
            {
                if (syncing) return;
                double factor = v > 16.0 ? v / 100.0 : v;
                vp.SetZoom(factor, resetOffsetIfOne: true);
            });
        }

        if (GetBindingPath(node, "resetSeq") is { } resetKey)
        {
            _subscriptions.Add(_model.Subscribe(resetKey, _ => RunOnUi(vp.ResetView)));
        }

        return vp;
    }

    private Control BuildCompareSlider(PluginUiNode node)
    {
        bool asPercent = GetBool(node, "percent", true);
        var handle = new PluginCurtainHandle
        {
            Vertical = !string.Equals(GetString(node, "orientation"), "horizontal", StringComparison.OrdinalIgnoreCase),
            Split = NormalizeFraction(GetDouble(node, "value", asPercent ? 50.0 : 0.5), asPercent)
        };

        var boundKey = GetBindingPath(node, "value");
        if (boundKey != null)
            handle.Split = NormalizeFraction(_model.EvaluateDouble(node.Bindings!["value"], asPercent ? 50.0 : 0.5), asPercent);

        bool syncing = false;
        handle.SplitChanged += frac =>
        {
            if (syncing || boundKey == null) return;
            syncing = true;
            try { _model.TrySetDouble(boundKey, asPercent ? Math.Round(frac * 1000.0) / 10.0 : frac); }
            finally { syncing = false; }
        };

        if (boundKey != null)
        {
            BindDouble(node, "value", v =>
            {
                if (syncing) return;
                handle.Split = NormalizeFraction(v, asPercent);
            });
        }

        return handle;
    }

    private Control BuildDiffViewer(PluginUiNode node)
    {
        var diffView = new DiffPreviewView();
        var emptyBlock = new TextBlock
        {
            Text = GetString(node, "emptyText", "选择一个变更文件以查看差异"),
            Classes = { "settings-description" },
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var host = new Panel();
        host.Children.Add(diffView);
        host.Children.Add(emptyBlock);

        string currentText = GetString(node, "text", "");
        bool unified = GetBool(node, "unified", false);
        if (HasBinding(node, "text")) currentText = _model.EvaluateString(node.Bindings!["text"], currentText);
        if (HasBinding(node, "unified")) unified = _model.EvaluateBool(node.Bindings!["unified"]);

        void UpdateDiff()
        {
            if (string.IsNullOrWhiteSpace(currentText))
            {
                diffView.IsVisible = false;
                emptyBlock.IsVisible = true;
                return;
            }
            diffView.IsVisible = true;
            emptyBlock.IsVisible = false;
            var doc = DiffPreviewDocument.Parse(currentText);
            diffView.SetGitDocument(doc, unified);
        }

        UpdateDiff();
        BindString(node, "text", t => { currentText = t; UpdateDiff(); });
        BindBool(node, "unified", u => { unified = u; UpdateDiff(); });
        return host;
    }

    // ── Rich Interactive List Primitive ──────────────────────────────────────

    private Control BuildList(PluginUiNode node)
    {
        var variant = (GetString(node, "variant", "default") ?? "default").ToLowerInvariant();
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
                "files" or "history" => new Thickness(6, 2),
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
        string? selectedId = selectedKey != null ? _model.Get(selectedKey)?.GetString() : GetString(node, "selectedId");

        JsonElement? currentItems = itemsKey != null
            ? _model.Get(itemsKey)
            : (node.Props != null && node.Props.TryGetValue("items", out var staticItems) ? staticItems : null);

        bool loadMoreTriggered = false;
        var rowSelectionUpdaters = new List<(string Id, Action<bool> SetSelected)>();
        var rowCache = new Dictionary<string, (JsonElement Item, Border Row, Action<bool> SetSelected)>(StringComparer.Ordinal);

        void ApplySelectionInPlace()
        {
            foreach (var (id, setSel) in rowSelectionUpdaters)
                setSel(!string.IsNullOrEmpty(id) && string.Equals(id, selectedId, StringComparison.Ordinal));
        }

        if (TryGetAction(node, "load_more", out var loadMoreAction))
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
                    _onAction(loadMoreAction, node.Id, "load_more", ExtractPayload(node));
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
                    if (!string.IsNullOrEmpty(g))
                        groupCounts[g] = groupCounts.GetValueOrDefault(g) + 1;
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
                        Width = 10,
                        Height = 10,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    chev.Bind(PathIcon.ForegroundProperty, chev.GetResourceObservable("TextMutedBrush"));
                    var groupText = new TextBlock
                    {
                        Text = $"{groupName} ({count})",
                        FontSize = 11.5,
                        FontWeight = FontWeight.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    groupText.Bind(TextBlock.ForegroundProperty, groupText.GetResourceObservable("TextMutedBrush"));
                    var headerBtn = new AppButton
                    {
                        Classes = { "ghost", "compact" },
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Padding = new Thickness(4, 2),
                        Margin = new Thickness(2, itemsStack.Children.Count == 0 ? 2 : 8, 0, 2),
                        Content = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 4,
                            Children = { chev, groupText }
                        }
                    };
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
                var rowKey = string.IsNullOrEmpty(itemId)
                    ? $"index:{currentIndex}"
                    : $"id:{itemId}:{occurrence}";
                if (rowCache.TryGetValue(rowKey, out var cachedRow) &&
                    PluginDataModel.JsonEquals(cachedRow.Item, item))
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
                {
                    var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 5 };
                    if (isPinned)
                    {
                        var pinIcon = new PathIcon
                        {
                            Data = Geometry.Parse(PluginIconCatalog.Resolve("pin")),
                            Width = 11,
                            Height = 11,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        pinIcon.Bind(PathIcon.ForegroundProperty, pinIcon.GetResourceObservable("AccentBrush"));
                        Grid.SetColumn(pinIcon, 0);
                        topGrid.Children.Add(pinIcon);
                    }
                    var nameTb = new TextBlock
                    {
                        Text = title,
                        FontSize = 13,
                        FontWeight = FontWeight.Medium,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    nameTb.Bind(TextBlock.ForegroundProperty, nameTb.GetResourceObservable("TextPrimaryBrush"));
                    Grid.SetColumn(nameTb, 1);
                    topGrid.Children.Add(nameTb);

                    var statusStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
                    if (!string.IsNullOrEmpty(countBadge))
                    {
                        var (bgKey, fgKey, _) = ResolveSoftBadgeKeys(countTone ?? "warning");
                        var cntLabel = new TextBlock
                        {
                            Text = countBadge,
                            FontSize = 10.5,
                            FontWeight = FontWeight.SemiBold,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        cntLabel.Bind(TextBlock.ForegroundProperty, cntLabel.GetResourceObservable(fgKey));
                        var cntPill = new Border
                        {
                            MinWidth = 18,
                            Height = 18,
                            Padding = new Thickness(6, 0),
                            CornerRadius = new CornerRadius(999),
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = cntLabel
                        };
                        cntPill.Bind(Border.BackgroundProperty, cntPill.GetResourceObservable(bgKey));
                        statusStack.Children.Add(cntPill);
                    }
                    else if (cleanDot)
                    {
                        var dot = new Ellipse
                        {
                            Width = 7,
                            Height = 7,
                            Opacity = 0.85,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 2, 0)
                        };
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

                    var vStack = new StackPanel { Spacing = 3 };
                    vStack.Children.Add(topGrid);

                    if (!string.IsNullOrEmpty(subtitle) || !string.IsNullOrEmpty(detail))
                    {
                        var subGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 4 };
                        var branchIcon = new PathIcon
                        {
                            Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey ?? "git")),
                            Width = 11,
                            Height = 11,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        branchIcon.Bind(PathIcon.ForegroundProperty, branchIcon.GetResourceObservable("TextMutedBrush"));
                        Grid.SetColumn(branchIcon, 0);
                        subGrid.Children.Add(branchIcon);

                        var subTb = new TextBlock
                        {
                            Text = subtitle ?? "",
                            FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"),
                            FontSize = 11.5,
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        subTb.Bind(TextBlock.ForegroundProperty, subTb.GetResourceObservable("TextMutedBrush"));
                        Grid.SetColumn(subTb, 1);
                        subGrid.Children.Add(subTb);

                        if (!string.IsNullOrEmpty(detail))
                        {
                            var detTb = new TextBlock
                            {
                                Text = detail,
                                FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"),
                                FontSize = 11,
                                VerticalAlignment = VerticalAlignment.Center
                            };
                            detTb.Bind(TextBlock.ForegroundProperty, detTb.GetResourceObservable("TextSubtleBrush"));
                            Grid.SetColumn(detTb, 2);
                            subGrid.Children.Add(detTb);
                        }
                        vStack.Children.Add(subGrid);
                    }
                    rowContent = vStack;
                }
                else if (variant == "history")
                {
                    var topGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                    var subjTb = new TextBlock
                    {
                        Text = title,
                        FontSize = 13,
                        FontWeight = FontWeight.Medium,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    subjTb.Bind(TextBlock.ForegroundProperty, subjTb.GetResourceObservable("TextPrimaryBrush"));
                    Grid.SetColumn(subjTb, 0);
                    topGrid.Children.Add(subjTb);

                    var revText = !string.IsNullOrEmpty(badge) ? badge : rightText;
                    if (!string.IsNullOrEmpty(revText))
                    {
                        var revTb = new TextBlock
                        {
                            Text = revText,
                            FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"),
                            FontSize = 11.5,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        revTb.Bind(TextBlock.ForegroundProperty, revTb.GetResourceObservable("TextSubtleBrush"));
                        Grid.SetColumn(revTb, 1);
                        topGrid.Children.Add(revTb);
                    }

                    var vStack = new StackPanel { Spacing = 3 };
                    vStack.Children.Add(topGrid);
                    if (!string.IsNullOrEmpty(subtitle))
                    {
                        var metaTb = new TextBlock
                        {
                            Text = subtitle,
                            FontSize = 11.5,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        };
                        metaTb.Bind(TextBlock.ForegroundProperty, metaTb.GetResourceObservable("TextMutedBrush"));
                        vStack.Children.Add(metaTb);
                    }
                    rowContent = vStack;
                }
                else
                {
                    bool isFiles = variant == "files";
                    var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"), ColumnSpacing = isFiles ? 6 : 7 };
                    int col = 0;

                    if (checkable)
                    {
                        var cb = new CheckBox
                        {
                            IsChecked = isChecked,
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, 2, 0)
                        };
                        var capturedId = itemId;
                        cb.IsCheckedChanged += (_, _) =>
                        {
                            if (TryGetAction(node, "check", out var checkAction))
                            {
                                var p = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                                {
                                    ["itemId"] = JsonSerializer.SerializeToElement(capturedId, PluginJsonContext.Default.String),
                                    ["checked"] = JsonSerializer.SerializeToElement(cb.IsChecked == true, PluginJsonContext.Default.Boolean)
                                };
                                _onAction(checkAction, node.Id, "check", p);
                            }
                        };
                        Grid.SetColumn(cb, col);
                        rowGrid.Children.Add(cb);
                    }
                    col++;

                    if (!string.IsNullOrEmpty(badge))
                    {
                        var badgeText = new TextBlock
                        {
                            Text = badge,
                            FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"),
                            FontSize = 10.5,
                            FontWeight = FontWeight.SemiBold,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        var badgeBorder = new Border
                        {
                            CornerRadius = new CornerRadius(4),
                            MinWidth = 18,
                            Height = 18,
                            Padding = new Thickness(isFiles ? 0 : 4, 0),
                            Width = isFiles && badge.Length <= 2 ? 18 : double.NaN,
                            VerticalAlignment = VerticalAlignment.Center,
                            Child = badgeText
                        };
                        if (!string.IsNullOrEmpty(badgeTone) || isFiles)
                        {
                            var (bgKey, fgKey, hasBorder) = ResolveSoftBadgeKeys(badgeTone);
                            badgeBorder.Bind(Border.BackgroundProperty, badgeBorder.GetResourceObservable(bgKey));
                            badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable(fgKey));
                            if (hasBorder)
                            {
                                badgeBorder.BorderThickness = new Thickness(1);
                                badgeBorder.Bind(Border.BorderBrushProperty, badgeBorder.GetResourceObservable("ColorBorderSubtle"));
                            }
                        }
                        else if (TryParseBrush(badgeColor, out var bb))
                        {
                            badgeBorder.Background = bb;
                            badgeText.Foreground = Brushes.White;
                        }
                        else
                        {
                            badgeBorder.Bind(Border.BackgroundProperty, badgeBorder.GetResourceObservable("SurfaceMutedBrush"));
                            badgeText.Bind(TextBlock.ForegroundProperty, badgeText.GetResourceObservable("TextMutedBrush"));
                        }
                        Grid.SetColumn(badgeBorder, col);
                        rowGrid.Children.Add(badgeBorder);
                    }
                    else if (!string.IsNullOrEmpty(iconKey))
                    {
                        var icon = new PathIcon
                        {
                            Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)),
                            Width = 13,
                            Height = 13,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable("TextMutedBrush"));
                        Grid.SetColumn(icon, col);
                        rowGrid.Children.Add(icon);
                    }
                    col++;

                    var textCol = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                    var titleRow = new DockPanel { LastChildFill = true };
                    var titleTb = new TextBlock
                    {
                        Text = title,
                        FontSize = 13,
                        FontWeight = (!isFiles && isSelected) ? FontWeight.SemiBold : FontWeight.Normal,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    titleTb.Bind(TextBlock.ForegroundProperty, titleTb.GetResourceObservable("TextPrimaryBrush"));
                    DockPanel.SetDock(titleTb, Dock.Left);
                    titleRow.Children.Add(titleTb);
                    if (!string.IsNullOrEmpty(detail))
                    {
                        var detTb = new TextBlock
                        {
                            Text = detail,
                            FontSize = 11.5,
                            Margin = new Thickness(6, 0, 0, 0),
                            TextTrimming = TextTrimming.CharacterEllipsis,
                            VerticalAlignment = VerticalAlignment.Center
                        };
                        detTb.Bind(TextBlock.ForegroundProperty, detTb.GetResourceObservable("TextSubtleBrush"));
                        titleRow.Children.Add(detTb);
                    }
                    textCol.Children.Add(titleRow);
                    if (!string.IsNullOrEmpty(subtitle))
                    {
                        var subTb = new TextBlock
                        {
                            Text = subtitle,
                            FontSize = 11.5,
                            TextTrimming = TextTrimming.CharacterEllipsis
                        };
                        subTb.Bind(TextBlock.ForegroundProperty, subTb.GetResourceObservable("TextMutedBrush"));
                        textCol.Children.Add(subTb);
                    }
                    Grid.SetColumn(textCol, col);
                    rowGrid.Children.Add(textCol);
                    col++;

                    var rightStack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                    if (!string.IsNullOrEmpty(rightText))
                    {
                        var rt = new Border
                        {
                            CornerRadius = new CornerRadius(5),
                            Padding = new Thickness(6, 1),
                            Child = new TextBlock { Text = rightText, FontSize = 10.5, Classes = { "settings-description" } }
                        };
                        rt.Bind(Border.BackgroundProperty, rt.GetResourceObservable("SurfaceMutedBrush"));
                        rightStack.Children.Add(rt);
                    }
                    if (item.TryGetProperty("actions", out var actsEl) && actsEl.ValueKind == JsonValueKind.Array)
                    {
                        var actWrap = new StackPanel
                        {
                            Orientation = Orientation.Horizontal,
                            Spacing = 2,
                            VerticalAlignment = VerticalAlignment.Center,
                            Opacity = isFiles && !isSelected ? 0 : 1
                        };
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
                                actBtn.Content = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(actIcon)), Width = 12, Height = 12 };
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
                    Grid.SetColumn(rightStack, col);
                    rowGrid.Children.Add(rightStack);
                    rowContent = rowGrid;
                }

                var rowBorder = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    MinHeight = variant == "files" ? 30 : 0,
                    Padding = variant switch
                    {
                        "repos" => new Thickness(10, 8),
                        "files" => new Thickness(6, 3),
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

                rowBorder.PointerEntered += (_, _) =>
                {
                    rowHovered = true;
                    RefreshRowVisual();
                };
                rowBorder.PointerExited += (_, _) =>
                {
                    rowHovered = false;
                    RefreshRowVisual();
                };

                var capturedRowId = itemId;
                rowBorder.PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(rowBorder).Properties.IsLeftButtonPressed) return;
                    if (string.Equals(selectedId, capturedRowId, StringComparison.Ordinal)) return;
                    selectedId = capturedRowId;
                    if (selectedKey != null) _model.TrySetString(selectedKey, capturedRowId);
                    ApplySelectionInPlace();
                    if (TryGetAction(node, "select", out var selAction))
                    {
                        var p = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
                        {
                            ["itemId"] = JsonSerializer.SerializeToElement(capturedRowId, PluginJsonContext.Default.String)
                        };
                        _onAction(selAction, node.Id, "select", p);
                    }
                };

                // Attach per-item context menu if list defines ContextMenu actions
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

        if (itemsKey != null)
        {
            _subscriptions.Add(_model.Subscribe(itemsKey, el =>
            {
                currentItems = el;
                RunOnUi(RebuildItems);
            }));
        }
        if (selectedKey != null)
        {
            _subscriptions.Add(_model.Subscribe(selectedKey, el =>
            {
                var next = el is { ValueKind: JsonValueKind.String } s ? s.GetString() : null;
                if (string.Equals(next, selectedId, StringComparison.Ordinal)) return;
                selectedId = next;
                RunOnUi(ApplySelectionInPlace);
            }));
        }

        return scroller;
    }

    // ── Common Properties, Bindings & Helpers ────────────────────────────────

    private Control WrapOptionalContainer(Control inner, PluginUiNode node)
    {
        var pad = ParseThickness(node, "padding", default);
        var bg = GetString(node, "background");
        var radius = GetDouble(node, "cornerRadius", 0);
        if (pad == default && string.IsNullOrEmpty(bg) && radius <= 0)
            return inner;

        var border = new Border
        {
            Padding = pad,
            CornerRadius = new CornerRadius(radius),
            ClipToBounds = radius > 0,
            Child = inner
        };
        if (!string.IsNullOrEmpty(bg))
        {
            if (TryParseBrush(bg, out var b)) border.Background = b;
            else border.Bind(Border.BackgroundProperty, border.GetResourceObservable(bg));
        }
        return border;
    }

    private void ApplyCommonLayoutAndBindings(Control control, PluginUiNode node)
    {
        if (TryGetDouble(node, "width", out var w) && w > 0) control.Width = w;
        if (TryGetDouble(node, "height", out var h) && h > 0) control.Height = h;
        if (TryGetDouble(node, "minWidth", out var mw) && mw > 0) control.MinWidth = mw;
        if (TryGetDouble(node, "minHeight", out var mh) && mh > 0) control.MinHeight = mh;
        if (TryGetDouble(node, "maxWidth", out var xw) && xw > 0) control.MaxWidth = xw;
        if (TryGetDouble(node, "maxHeight", out var xh) && xh > 0) control.MaxHeight = xh;
        var margin = ParseThickness(node, "margin", default);
        if (margin != default) control.Margin = margin;

        if (GetString(node, "horizontalAlignment") is { Length: > 0 } ha)
            control.HorizontalAlignment = ParseHAlign(ha);
        if (GetString(node, "verticalAlignment") is { Length: > 0 } va)
            control.VerticalAlignment = ParseVAlign(va);

        if (node.Visible is { } vis)
        {
            control.IsVisible = _model.EvaluateBool(vis);
            foreach (var path in CollectBindingPaths(vis))
            {
                _subscriptions.Add(_model.Subscribe(path, _ =>
                    RunOnUi(() => control.IsVisible = _model.EvaluateBool(vis))));
            }
        }

        if (node.Enabled is { } en)
        {
            control.IsEnabled = _model.EvaluateBool(en);
            foreach (var path in CollectBindingPaths(en))
            {
                _subscriptions.Add(_model.Subscribe(path, _ =>
                    RunOnUi(() => control.IsEnabled = _model.EvaluateBool(en))));
            }
        }
    }

    private static IEnumerable<string> CollectBindingPaths(PluginUiBinding binding)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(PluginUiBinding b)
        {
            if (!string.IsNullOrWhiteSpace(b.Path)) seen.Add(b.Path);
            if (b.All != null)
                foreach (var sub in b.All) Walk(sub);
        }
        Walk(binding);
        return seen;
    }

    private void AttachContextMenu(Control control, PluginUiNode node)
    {
        if (string.Equals(node.Type, "list", StringComparison.OrdinalIgnoreCase)) return; // attached per item
        if (node.ContextMenu is not { Length: > 0 }) return;
        var menu = new ContextMenu();
        foreach (var act in node.ContextMenu)
        {
            var mi = new MenuItem { Header = act.Label, IsEnabled = act.Enabled };
            var id = act.Id;
            var payload = act.Payload;
            mi.Click += (_, _) => _onAction(id, node.Id, "context_action", payload);
            menu.Items.Add(mi);
        }
        control.ContextMenu = menu;
    }

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private void BindTextProperty(TextBlock tb, PluginUiNode node, string propName)
    {
        if (!HasBinding(node, propName)) return;
        var binding = node.Bindings![propName];
        tb.Text = _model.EvaluateString(binding, tb.Text ?? "");
        _subscriptions.Add(_model.Subscribe(binding.Path, _ =>
            RunOnUi(() => tb.Text = _model.EvaluateString(binding, ""))));
    }

    private void BindString(PluginUiNode node, string propName, Action<string> apply)
    {
        if (!HasBinding(node, propName)) return;
        var binding = node.Bindings![propName];
        apply(_model.EvaluateString(binding, ""));
        _subscriptions.Add(_model.Subscribe(binding.Path, _ =>
            RunOnUi(() => apply(_model.EvaluateString(binding, "")))));
    }

    private void BindDouble(PluginUiNode node, string propName, Action<double> apply)
    {
        if (!HasBinding(node, propName)) return;
        var binding = node.Bindings![propName];
        apply(_model.EvaluateDouble(binding));
        _subscriptions.Add(_model.Subscribe(binding.Path, _ =>
            RunOnUi(() => apply(_model.EvaluateDouble(binding)))));
    }

    private void BindBool(PluginUiNode node, string propName, Action<bool> apply)
    {
        if (!HasBinding(node, propName)) return;
        var binding = node.Bindings![propName];
        apply(_model.EvaluateBool(binding));
        _subscriptions.Add(_model.Subscribe(binding.Path, _ =>
            RunOnUi(() => apply(_model.EvaluateBool(binding)))));
    }

    private static bool HasBinding(PluginUiNode node, string propName)
        => node.Bindings != null && node.Bindings.ContainsKey(propName);

    private static string? GetBindingPath(PluginUiNode node, string propName)
        => node.Bindings != null && node.Bindings.TryGetValue(propName, out var b) && !string.IsNullOrEmpty(b.Path) ? b.Path : null;

    private static string FileCacheIdentity(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch { return path; }
    }

    private static bool TryGetAction(PluginUiNode node, string eventName, out string actionId)
    {
        if (node.On != null && node.On.TryGetValue(eventName, out var a) && !string.IsNullOrWhiteSpace(a))
        {
            actionId = a;
            return true;
        }
        actionId = "";
        return false;
    }

    private static Dictionary<string, JsonElement>? ExtractPayload(PluginUiNode node)
    {
        if (node.Props == null || !node.Props.TryGetValue("payload", out var el) || el.ValueKind != JsonValueKind.Object)
            return null;
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in el.EnumerateObject()) dict[p.Name] = p.Value.Clone();
        return dict;
    }

    private static string GetString(PluginUiNode node, string key, string fallback = "")
        => node.Props != null && node.Props.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? fallback) : fallback;

    private static string? GetJsonString(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool? TryGetBool(PluginUiNode node, string key)
        => node.Props != null && node.Props.TryGetValue(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean() : null;

    private static bool GetBool(PluginUiNode node, string key, bool fallback)
        => node.Props != null && node.Props.TryGetValue(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean() : fallback;

    private static double GetDouble(PluginUiNode node, string key, double fallback)
        => TryGetDouble(node, key, out var d) ? d : fallback;

    private static bool TryGetDouble(PluginUiNode node, string key, out double value)
    {
        value = 0;
        return node.Props != null && node.Props.TryGetValue(key, out var el) &&
               el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value);
    }

    private static bool TryGetInt(PluginUiNode node, string key, out int value)
    {
        value = 0;
        return node.Props != null && node.Props.TryGetValue(key, out var el) &&
               el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    private static string[] GetStringArray(PluginUiNode node, string key)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        return el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray();
    }

    private static double[] GetDoubleArray(PluginUiNode node, string key)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<double>();
        foreach (var x in el.EnumerateArray())
            if (x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var d)) list.Add(d);
        return list.ToArray();
    }

    private static List<PluginSelectOption> GetOptions(PluginUiNode node)
    {
        var list = new List<PluginSelectOption>();
        if (node.Props == null || !node.Props.TryGetValue("options", out var el) || el.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            list.Add(new PluginSelectOption
            {
                Value = GetJsonString(item, "value") ?? "",
                Label = GetJsonString(item, "label") ?? "",
                Description = GetJsonString(item, "description")
            });
        }
        return list;
    }

    private static Thickness ParseThickness(PluginUiNode node, string key, Thickness fallback)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el)) return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var uniform)) return new Thickness(uniform);
        if (el.ValueKind == JsonValueKind.String)
        {
            var parts = (el.GetString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            double[] nums = parts.Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray();
            return nums.Length switch
            {
                1 => new Thickness(nums[0]),
                2 => new Thickness(nums[0], nums[1]),
                4 => new Thickness(nums[0], nums[1], nums[2], nums[3]),
                _ => fallback
            };
        }
        return fallback;
    }

    private static ColumnDefinition ParseColumnDef(string spec, double minWidth)
    {
        spec = spec.Trim();
        if (spec.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return new ColumnDefinition(GridLength.Auto);
        if (spec.EndsWith('*'))
        {
            var starText = spec[..^1];
            double weight = string.IsNullOrEmpty(starText) ? 1 : (double.TryParse(starText, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 1);
            return new ColumnDefinition(weight, GridUnitType.Star) { MinWidth = minWidth };
        }
        if (double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
            return new ColumnDefinition(px, GridUnitType.Pixel) { MinWidth = minWidth };
        return new ColumnDefinition(1, GridUnitType.Star) { MinWidth = minWidth };
    }

    private static RowDefinition ParseRowDef(string spec, double minHeight)
    {
        spec = spec.Trim();
        if (spec.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return new RowDefinition(GridLength.Auto);
        if (spec.EndsWith('*'))
        {
            var starText = spec[..^1];
            double weight = string.IsNullOrEmpty(starText) ? 1 : (double.TryParse(starText, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 1);
            return new RowDefinition(weight, GridUnitType.Star) { MinHeight = minHeight };
        }
        if (double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
            return new RowDefinition(px, GridUnitType.Pixel) { MinHeight = minHeight };
        return new RowDefinition(1, GridUnitType.Star) { MinHeight = minHeight };
    }

    private static HorizontalAlignment ParseHAlign(string v) => v.ToLowerInvariant() switch
    {
        "left" => HorizontalAlignment.Left,
        "center" => HorizontalAlignment.Center,
        "right" => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Stretch
    };

    private static VerticalAlignment ParseVAlign(string v) => v.ToLowerInvariant() switch
    {
        "top" => VerticalAlignment.Top,
        "center" => VerticalAlignment.Center,
        "bottom" => VerticalAlignment.Bottom,
        _ => VerticalAlignment.Stretch
    };

    private static double NormalizeFraction(double value, bool asPercent)
        => Math.Clamp(asPercent ? value / 100.0 : value, 0.0, 1.0);

    private static string GetBrushKey(string? tone, string fallback) => (tone ?? "").ToLowerInvariant() switch
    {
        "accent" => "AccentBrush",
        "success" => "SuccessBrush",
        "warning" => "WarningBrush",
        "danger" or "error" => "DangerBrush",
        "muted" => "TextMutedBrush",
        _ => fallback
    };

    private static bool TryParseBrush(string? hex, out IBrush brush)
    {
        brush = Brushes.Transparent;
        if (string.IsNullOrWhiteSpace(hex) || !hex.StartsWith('#')) return false;
        try { brush = Brush.Parse(hex); return true; }
        catch { return false; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { }
        foreach (var t in _timers) t.Stop();
        _timers.Clear();
        foreach (var s in _subscriptions) s.Dispose();
        _subscriptions.Clear();
        _imageLifecycle.Clear();
        _bitmapCache.Dispose();
        _disposeCts.Dispose();
    }
}
