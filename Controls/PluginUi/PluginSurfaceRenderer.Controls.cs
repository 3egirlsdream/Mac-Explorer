using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using Path = System.IO.Path;

namespace MacExplorer.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    private static readonly string[] DefaultPaletteSwatches =
    [
        "#FFFFFF", "#F5F5F7", "#18181B", "#007AFF", "#34C759", "#FF9F0A",
        "#FF3B30", "#AF52DE", "#5856D6", "#00C7BE", "#64748B", "#000000"
    ];

    // ── Display & Feedback Primitives ────────────────────────────────────────

    private Control BuildText(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var variant = GetString(node, "variant", "body");
        bool selectable = GetBool(node, "selectable", false);
        bool wrap = GetBool(node, "wrap", false);
        TextBlock tb = selectable ? new SelectableTextBlock() : new TextBlock();
        tb.Text = GetString(node, "text", "");
        tb.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        tb.TextTrimming = wrap ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        tb.VerticalAlignment = VerticalAlignment.Center;
        if (TryGetInt(node, "maxLines", out var maxLines) && maxLines > 0)
            tb.MaxLines = maxLines;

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

        if (node.Style?.FontSize is { } sfs && sfs > 0) tb.FontSize = Math.Clamp(sfs, 8, 96);
        else if (TryGetDouble(node, "fontSize", out var fs) && fs > 0) tb.FontSize = Math.Clamp(fs, 8, 96);

        if (node.Style?.FontWeight is { Length: > 0 } fw) tb.FontWeight = ParseFontWeight(fw);
        else if (GetBool(node, "bold", false)) tb.FontWeight = FontWeight.SemiBold;

        if (node.Style?.FontFamily is { Length: > 0 } ff) tb.FontFamily = new FontFamily(ff);
        else if (GetBool(node, "monospace", false)) tb.FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace");

        if ((node.Style?.TextAlign ?? GetString(node, "textAlign")) is { Length: > 0 } ta)
            tb.TextAlignment = ParseTextAlign(ta);

        void ApplyColor(string? tone, string? hex)
        {
            if (!string.IsNullOrEmpty(hex))
            {
                if (TryParseBrush(hex, out var b)) tb.Foreground = b;
                else scope.Add(tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable(hex)));
            }
            else if (!string.IsNullOrEmpty(tone))
            {
                scope.Add(tb.Bind(TextBlock.ForegroundProperty, tb.GetResourceObservable(GetBrushKey(tone, "TextPrimaryBrush"))));
            }
        }
        ApplyColor(GetString(node, "tone"), node.Style?.Color ?? GetString(node, "color"));
        BindString(node, "color", scope, bindingScope, c => ApplyColor(null, c));
        BindString(node, "tone", scope, bindingScope, t => ApplyColor(t, null));
        BindTextProperty(tb, node, "text", scope, bindingScope);
        return tb;
    }

    private Control BuildIcon(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        double size = Math.Clamp(node.Style?.Width ?? GetDouble(node, "size", 16), 8, 128);
        var icon = new PathIcon
        {
            Data = Geometry.Parse(PluginIconCatalog.Resolve(GetString(node, "icon", "apps"))),
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        void ApplyBrush(string? tone, string? color)
        {
            if (!string.IsNullOrEmpty(color))
            {
                if (TryParseBrush(color, out var b)) icon.Foreground = b;
                else scope.Add(icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable(color)));
            }
            else
            {
                scope.Add(icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable(GetBrushKey(tone, "TextPrimaryBrush"))));
            }
        }

        ApplyBrush(GetString(node, "tone"), node.Style?.Color ?? GetString(node, "color"));
        BindString(node, "icon", scope, bindingScope, k => icon.Data = Geometry.Parse(PluginIconCatalog.Resolve(k)));
        BindString(node, "tone", scope, bindingScope, t => ApplyBrush(t, null));
        BindString(node, "color", scope, bindingScope, c => ApplyBrush(null, c));
        return icon;
    }

    private Control BuildBadge(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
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
            scope.Add(dot.Bind(Shape.FillProperty, dot.GetResourceObservable(GetBrushKey(GetString(node, "tone", "success"), "SuccessBrush"))));
            BindString(node, "tone", scope, bindingScope, t => scope.Add(dot.Bind(Shape.FillProperty, dot.GetResourceObservable(GetBrushKey(t, "SuccessBrush")))));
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
        BindTextProperty(label, node, "text", scope, bindingScope);

        Control inner = label;
        var iconKey = GetString(node, "icon");
        if (!string.IsNullOrEmpty(iconKey))
        {
            var icon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)), Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
            scope.Add(icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable("TextMutedBrush")));
            inner = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Children = { icon, label } };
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
        if (GetString(node, "tooltip") is { Length: > 0 } tip) ToolTip.SetTip(pill, tip);

        void ApplyTone(string? tone, string? hex)
        {
            if (variant == "overlay")
            {
                bool isAccent = string.Equals(tone, "accent", StringComparison.OrdinalIgnoreCase);
                pill.Background = isAccent ? new SolidColorBrush(Color.FromArgb(215, 0, 114, 245)) : new SolidColorBrush(Color.FromArgb(185, 24, 24, 28));
                pill.BoxShadow = new BoxShadows(new BoxShadow { OffsetX = 0, OffsetY = 1, Blur = 6, Color = Color.FromArgb(36, 0, 0, 0) });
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
                scope.Add(pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("SurfaceMutedBrush")));
                scope.Add(label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("TextSecondaryBrush")));
                return;
            }
            switch ((tone ?? "neutral").ToLowerInvariant())
            {
                case "accent":
                    scope.Add(pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("InteractionSelectedBrush")));
                    scope.Add(label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("AccentBrush")));
                    break;
                case "success":
                    scope.Add(pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("GitSuccessBgBrush")));
                    scope.Add(label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("SuccessBrush")));
                    break;
                case "warning":
                    scope.Add(pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("GitWarningBgBrush")));
                    scope.Add(label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("WarningBrush")));
                    break;
                case "danger" or "error":
                    scope.Add(pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("GitDangerBgBrush")));
                    scope.Add(label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("DangerBrush")));
                    break;
                default:
                    scope.Add(pill.Bind(Border.BackgroundProperty, pill.GetResourceObservable("SurfaceMutedBrush")));
                    scope.Add(label.Bind(TextBlock.ForegroundProperty, label.GetResourceObservable("TextMutedBrush")));
                    break;
            }
        }

        string curTone = GetString(node, "tone");
        string curColor = GetString(node, "color");
        ApplyTone(curTone, curColor);
        BindString(node, "color", scope, bindingScope, c => { curColor = c; ApplyTone(curTone, curColor); });
        BindString(node, "tone", scope, bindingScope, t => { curTone = t; ApplyTone(curTone, curColor); });
        return pill;
    }

    private Control BuildChip(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        bool active = GetBool(node, "active", false);
        bool removable = GetBool(node, "removable", false);
        var labelText = GetString(node, "label", GetString(node, "text", ""));

        var tb = new TextBlock { Classes = { "tag-label" }, Text = labelText, VerticalAlignment = VerticalAlignment.Center };
        BindTextProperty(tb, node, "label", scope, bindingScope);
        BindTextProperty(tb, node, "text", scope, bindingScope);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        if (GetString(node, "icon") is { Length: > 0 } iconKey)
            row.Children.Add(new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)), Width = 11, Height = 11, VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(tb);

        if (GetString(node, "count") is { Length: > 0 } countText)
        {
            var cntTb = new TextBlock { Classes = { "tag-count-text" }, Text = countText };
            BindTextProperty(cntTb, node, "count", scope, bindingScope);
            row.Children.Add(new Border { Classes = { "tag-count" }, Child = cntTb });
        }

        if (removable)
        {
            var closeBtn = new AppButton
            {
                Classes = { "ghost", "compact", "icon-action", "small" },
                Width = 16, Height = 16, MinWidth = 16, MinHeight = 16, Padding = new Thickness(0),
                Content = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve("close")), Width = 9, Height = 9 }
            };
            closeBtn.Click += (_, e) => { e.Handled = true; FireEvent(node, "remove", bindingScope: bindingScope); };
            row.Children.Add(closeBtn);
        }

        var btn = new AppButton { Classes = { "tag-chip" }, Content = row, VerticalAlignment = VerticalAlignment.Center };
        btn.Classes.Set("active", active);
        BindBool(node, "active", scope, bindingScope, v => btn.Classes.Set("active", v));
        btn.Click += (_, _) => FireEvent(node, "click", bindingScope: bindingScope);
        if (GetString(node, "tooltip") is { Length: > 0 } tip && !HasBinding(node, "tooltip"))
            ToolTip.SetTip(btn, tip);
        return btn;
    }

    private Control BuildBanner(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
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
        var icon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(GetString(node, "icon") is { Length: > 0 } ic ? ic : iconKey)), Width = 13, Height = 13, VerticalAlignment = VerticalAlignment.Center };
        scope.Add(icon.Bind(PathIcon.ForegroundProperty, icon.GetResourceObservable(brushKey)));
        var title = new TextBlock { Text = GetString(node, "title", ""), FontSize = 12, FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        scope.Add(title.Bind(TextBlock.ForegroundProperty, title.GetResourceObservable(brushKey)));
        BindTextProperty(title, node, "title", scope, bindingScope);
        head.Children.Add(icon);
        head.Children.Add(title);
        stack.Children.Add(head);

        var msg = new TextBlock { Text = GetString(node, "message", ""), Classes = { "settings-description" }, TextWrapping = TextWrapping.Wrap };
        BindTextProperty(msg, node, "message", scope, bindingScope);
        msg.IsVisible = !string.IsNullOrEmpty(msg.Text) || HasBinding(node, "message");
        stack.Children.Add(msg);

        if (node.Children is { Length: > 0 })
        {
            var actionsRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 2, 0, 0) };
            foreach (var c in node.Children) actionsRow.Children.Add(RenderNode(c, scope, bindingScope, actionsRow));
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

    private Control BuildProgress(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var variant = GetString(node, "variant", "bar").ToLowerInvariant();
        bool indeterminate = GetBool(node, "indeterminate", false);
        double value = GetDouble(node, "value", GetDouble(node, "progress", 0));
        if (TryGetBinding(node, "indeterminate", out var indBind) && indBind != null)
            indeterminate = _model.EvaluateV2Bool(indBind, bindingScope);
        if (TryGetBinding(node, "value", out var valBind) && valBind != null)
            value = _model.EvaluateV2Double(valBind, value, bindingScope);
        else if (TryGetBinding(node, "progress", out var pBind) && pBind != null)
            value = _model.EvaluateV2Double(pBind, value, bindingScope);

        if (variant == "ring")
        {
            double size = Math.Clamp(GetDouble(node, "size", 18), 10, 96);
            var ring = new AnimatedProgressRing
            {
                Width = size,
                Height = size,
                StrokeThickness = Math.Clamp(GetDouble(node, "strokeThickness", 2), 1, 8),
                IsIndeterminate = indeterminate,
                Value = Math.Clamp(value, 0, 100),
                IsAnimating = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            scope.Add(ring.Bind(AnimatedProgressRing.TrackBrushProperty, ring.GetResourceObservable("SurfaceMutedBrush")));
            scope.Add(ring.Bind(AnimatedProgressRing.StartBrushProperty, ring.GetResourceObservable(GetBrushKey(GetString(node, "tone", "accent"), "AccentBrush"))));
            scope.Add(ring.Bind(AnimatedProgressRing.EndBrushProperty, ring.GetResourceObservable(GetBrushKey(GetString(node, "tone", "accent"), "AccentBrush"))));
            BindDouble(node, "value", scope, bindingScope, v => ring.Value = Math.Clamp(v, 0, 100));
            BindDouble(node, "progress", scope, bindingScope, v => ring.Value = Math.Clamp(v, 0, 100));
            BindBool(node, "indeterminate", scope, bindingScope, ind => ring.IsIndeterminate = ind);
            scope.AddLifecycle(() => ring.IsAnimating = false, () => ring.IsAnimating = true);
            return ring;
        }

        var bar = new AnimatedProgressBar
        {
            Height = Math.Clamp(GetDouble(node, "height", 5), 3, 18),
            IsIndeterminate = indeterminate,
            Value = Math.Clamp(value, 0, 100),
            IsAnimating = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        scope.Add(bar.Bind(AnimatedProgressBar.TrackBrushProperty, bar.GetResourceObservable("SurfaceMutedBrush")));
        scope.Add(bar.Bind(AnimatedProgressBar.StartBrushProperty, bar.GetResourceObservable(GetBrushKey(GetString(node, "tone", "accent"), "AccentBrush"))));
        scope.Add(bar.Bind(AnimatedProgressBar.EndBrushProperty, bar.GetResourceObservable(GetBrushKey(GetString(node, "tone", "accent"), "AccentBrush"))));
        BindDouble(node, "value", scope, bindingScope, v => bar.Value = Math.Clamp(v, 0, 100));
        BindDouble(node, "progress", scope, bindingScope, v => bar.Value = Math.Clamp(v, 0, 100));
        BindBool(node, "indeterminate", scope, bindingScope, ind => bar.IsIndeterminate = ind);
        scope.AddLifecycle(() => bar.IsAnimating = false, () => bar.IsAnimating = true);
        return bar;
    }

    // ── Input & Action Primitives ────────────────────────────────────────────

    private Control BuildButton(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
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
        if (node.Style?.CornerRadius is { } cr) btn.CornerRadius = new CornerRadius(Math.Clamp(cr, 0, 999));

        if (!string.IsNullOrEmpty(iconKey) && !iconOnly)
        {
            var ic = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)), Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
            BindString(node, "icon", scope, bindingScope, k => ic.Data = Geometry.Parse(PluginIconCatalog.Resolve(k)));
            var tb = new TextBlock { Text = labelText, VerticalAlignment = VerticalAlignment.Center };
            BindTextProperty(tb, node, "label", scope, bindingScope);
            btn.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center, Children = { ic, tb } };
        }
        else if (!string.IsNullOrEmpty(iconKey))
        {
            var ic = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve(iconKey)), Width = 13, Height = 13 };
            BindString(node, "icon", scope, bindingScope, k => ic.Data = Geometry.Parse(PluginIconCatalog.Resolve(k)));
            btn.Content = ic;
        }
        else
        {
            var tb = new TextBlock { Text = labelText, VerticalAlignment = VerticalAlignment.Center };
            BindTextProperty(tb, node, "label", scope, bindingScope);
            btn.Content = tb;
        }

        if (GetString(node, "tooltip") is { Length: > 0 } tip && !HasBinding(node, "tooltip"))
            ToolTip.SetTip(btn, tip);

        btn.Click += (_, _) =>
        {
            if (GetString(node, "setKey") is { Length: > 0 } setKey &&
                node.Props != null && node.Props.TryGetValue("setValue", out var setVal))
                _model.TrySet(setKey, setVal);

            var openUrl = GetString(node, "openUrl");
            if (!string.IsNullOrWhiteSpace(openUrl))
                _onOpenUrl?.Invoke(openUrl);

            if (GetString(node, "copyText") is { Length: > 0 } copyText)
                _onCopyText?.Invoke(copyText);

            FireEvent(node, "click", bindingScope: bindingScope);
        };
        return btn;
    }

    private Control BuildSegmented(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        bool stretch = GetBool(node, "stretch", false);
        var container = new Border
        {
            Classes = { "settings-pill-track" },
            CornerRadius = new CornerRadius(Math.Clamp(node.Style?.CornerRadius ?? 8.5, 0, 999)),
            Padding = new Thickness(2.5),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = stretch ? HorizontalAlignment.Stretch : HorizontalAlignment.Left
        };
        string? boundKey = GetBindingPath(node, "value");
        string currentVal = boundKey != null
            ? (_model.Get(boundKey, bindingScope)?.GetString() ?? GetString(node, "value", ""))
            : GetString(node, "value", "");

        var buttons = new List<(string Value, AppButton Button)>();
        void SyncActive(string activeVal)
        {
            foreach (var (val, b) in buttons)
                b.Classes.Set("active", string.Equals(val, activeVal, StringComparison.Ordinal));
        }

        void Populate(List<PluginSelectOption> options)
        {
            buttons.Clear();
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

            for (int idx = 0; idx < options.Count; idx++)
            {
                var opt = options[idx];
                var btn = new AppButton
                {
                    Classes = { "settings-pill-item" },
                    Content = new TextBlock { Text = opt.Label, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                    Height = node.Style?.Height is > 0 ? node.Style.Height.Value : 26,
                    MinHeight = 24,
                    CornerRadius = new CornerRadius(6.5),
                    Padding = stretch ? new Thickness(8, 0) : new Thickness(12, 0),
                    MinWidth = stretch ? 0 : 52
                };
                if (!string.IsNullOrEmpty(opt.Description)) ToolTip.SetTip(btn, opt.Description);
                var val = opt.Value;
                btn.Click += (_, _) =>
                {
                    currentVal = val;
                    SyncActive(val);
                    if (boundKey != null) _model.TrySetString(boundKey, val);
                    FireEvent(node, "change", JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.String), bindingScope: bindingScope);
                };
                if (hostPanel is Grid) Grid.SetColumn(btn, idx);
                buttons.Add((val, btn));
                hostPanel.Children.Add(btn);
            }
            SyncActive(currentVal);
            container.Child = hostPanel;
        }

        Populate(TryGetBinding(node, "options", out var optBind) && optBind != null
            ? ParseOptionsElement(_model.EvaluateV2Element(optBind, bindingScope))
            : GetOptions(node));

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                if (el is { ValueKind: JsonValueKind.String } s)
                {
                    currentVal = s.GetString() ?? "";
                    RunOnUi(() => SyncActive(currentVal));
                }
            }));
        }
        if (TryGetBinding(node, "options", out var ob) && ob != null)
            SubscribeBinding(ob, scope, () => Populate(ParseOptionsElement(_model.EvaluateV2Element(ob, bindingScope))));
        return container;
    }

    private Control BuildSlider(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        double min = GetDouble(node, "min", 0);
        double max = GetDouble(node, "max", 100);
        double step = GetDouble(node, "step", 1);
        var boundKey = GetBindingPath(node, "value");
        double initial = TryGetBinding(node, "value", out var vb) && vb != null
            ? _model.EvaluateV2Double(vb, GetDouble(node, "value", min), bindingScope)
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
            MinWidth = node.Style?.MinWidth ?? GetDouble(node, "minWidth", 120)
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
            FireEvent(node, "change", JsonSerializer.SerializeToElement(v, PluginJsonContext.Default.Double), bindingScope: bindingScope);
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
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

    private Control BuildToggle(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var boundKey = GetBindingPath(node, "value");
        bool initial = TryGetBinding(node, "value", out var vb) && vb != null
            ? _model.EvaluateV2Bool(vb, bindingScope)
            : GetBool(node, "value", false);

        var sw = new ToggleSwitch { Classes = { "compact" }, IsChecked = initial, OnContent = "", OffContent = "", VerticalAlignment = VerticalAlignment.Center };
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
            FireEvent(node, "change", JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.Boolean), bindingScope: bindingScope);
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating) return;
                bool next = PluginDataModel.IsTruthy(el);
                RunOnUi(() => { updating = true; try { sw.IsChecked = next; } finally { updating = false; } });
            }));
        }

        var label = GetString(node, "label");
        if (string.IsNullOrEmpty(label)) return sw;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
            Children = { sw, new TextBlock { Text = label, Classes = { "settings-label" }, VerticalAlignment = VerticalAlignment.Center } }
        };
    }

    private Control BuildCheckbox(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var boundKey = GetBindingPath(node, "value");
        bool initial = TryGetBinding(node, "value", out var vb) && vb != null
            ? _model.EvaluateV2Bool(vb, bindingScope)
            : GetBool(node, "value", false);

        var cb = new CheckBox
        {
            IsChecked = initial,
            Content = GetString(node, "label", ""),
            VerticalAlignment = VerticalAlignment.Center
        };
        if (string.IsNullOrEmpty(cb.Content?.ToString())) cb.Content = null;

        bool updating = false;
        cb.IsCheckedChanged += (_, _) =>
        {
            if (updating) return;
            bool val = cb.IsChecked == true;
            if (boundKey != null)
            {
                updating = true;
                try { _model.TrySetBool(boundKey, val); }
                finally { updating = false; }
            }
            FireEvent(node, "change", JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.Boolean), bindingScope: bindingScope);
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating) return;
                bool next = PluginDataModel.IsTruthy(el);
                RunOnUi(() => { updating = true; try { cb.IsChecked = next; } finally { updating = false; } });
            }));
        }
        return cb;
    }

    private Control BuildTextInput(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var variant = (GetString(node, "variant", "default") ?? "default").ToLowerInvariant();
        bool multiline = GetBool(node, "multiline", variant == "commit");
        bool isPassword = variant == "password" || GetBool(node, "secret", false);
        var boundKey = GetBindingPath(node, "value");
        string initial = TryGetBinding(node, "value", out var vb) && vb != null
            ? _model.EvaluateV2String(vb, GetString(node, "value", ""), bindingScope)
            : GetString(node, "value", "");

        var tb = new TextBox
        {
            Text = initial,
            PlaceholderText = GetString(node, "placeholder", ""),
            AcceptsReturn = multiline,
            IsReadOnly = GetBool(node, "readOnly", false),
            PasswordChar = isPassword ? '•' : '\0',
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalContentAlignment = multiline ? VerticalAlignment.Top : VerticalAlignment.Center
        };
        if (GetBool(node, "inline", false)) tb.Classes.Add("settings-inline-input");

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
            tb.MinHeight = node.Style?.MinHeight ?? GetDouble(node, "minHeight", 62);
            tb.MaxHeight = node.Style?.MaxHeight ?? GetDouble(node, "maxHeight", 120);
        }
        else
        {
            tb.Height = multiline ? double.NaN : (node.Style?.Height ?? 30);
            tb.MinHeight = multiline ? (node.Style?.MinHeight ?? GetDouble(node, "minHeight", 64)) : 30;
            tb.MaxHeight = multiline ? (node.Style?.MaxHeight ?? GetDouble(node, "maxHeight", 140)) : 30;
            if (multiline) tb.Classes.Add("multiline");
        }

        AppButton? clearBtn = null;
        bool updating = false;
        int debounceMs = Math.Clamp((int)GetDouble(node, "debounceMs", 220), 0, 2000);
        DispatcherTimer? changeDebounce = null;
        bool hasChangeHandler = TryGetAction(node, "change", out _) || (node.LocalOn != null && node.LocalOn.ContainsKey("change"));
        if (hasChangeHandler && debounceMs > 0)
        {
            changeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(debounceMs) };
            changeDebounce.Tick += (_, _) =>
            {
                changeDebounce.Stop();
                FireEvent(node, "change", JsonSerializer.SerializeToElement(tb.Text ?? "", PluginJsonContext.Default.String), bindingScope: bindingScope);
            };
            scope.Add(new DisposableAction(() => changeDebounce.Stop()));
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
            if (hasChangeHandler)
            {
                if (debounceMs == 0) FireEvent(node, "change", JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.String), bindingScope: bindingScope);
                else if (changeDebounce != null) { changeDebounce.Stop(); changeDebounce.Start(); }
            }
        };

        tb.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && (!multiline || e.KeyModifiers.HasFlag(KeyModifiers.Meta) || e.KeyModifiers.HasFlag(KeyModifiers.Control)))
            {
                if (TryGetAction(node, "submit", out var _submitAction) || (node.LocalOn != null && node.LocalOn.ContainsKey("submit")))
                {
                    FireEvent(node, "submit", JsonSerializer.SerializeToElement(tb.Text ?? "", PluginJsonContext.Default.String), bindingScope: bindingScope);
                    e.Handled = true;
                }
            }
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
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
            var searchIcon = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve("search")), Width = 12, Height = 12, VerticalAlignment = VerticalAlignment.Center };
            scope.Add(searchIcon.Bind(PathIcon.ForegroundProperty, searchIcon.GetResourceObservable("TextMutedBrush")));
            clearBtn = new AppButton
            {
                Classes = { "ghost", "compact", "icon-action", "small" },
                IsVisible = !string.IsNullOrEmpty(tb.Text),
                Width = 18, Height = 18, Padding = new Thickness(0),
                Content = new PathIcon { Data = Geometry.Parse(PluginIconCatalog.Resolve("close")), Width = 10, Height = 10 }
            };
            clearBtn.Click += (_, _) => { tb.Text = ""; tb.Focus(); };
            var innerGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(searchIcon, 0); Grid.SetColumn(tb, 1); Grid.SetColumn(clearBtn, 2);
            innerGrid.Children.Add(searchIcon); innerGrid.Children.Add(tb); innerGrid.Children.Add(clearBtn);
            var wrap = new Border { Height = 28, Padding = new Thickness(8, 0), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0), ClipToBounds = false, Child = innerGrid };
            scope.Add(wrap.Bind(Border.BackgroundProperty, wrap.GetResourceObservable("SurfaceMutedBrush")));
            scope.Add(wrap.Bind(Border.BoxShadowProperty, wrap.GetResourceObservable("SettingsSurfaceShadow")));
            return wrap;
        }
        if (variant == "commit")
        {
            var wrap = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(0), Padding = new Thickness(2), ClipToBounds = false, Child = tb };
            scope.Add(wrap.Bind(Border.BackgroundProperty, wrap.GetResourceObservable("SurfaceMutedBrush")));
            scope.Add(wrap.Bind(Border.BoxShadowProperty, wrap.GetResourceObservable("SettingsSurfaceShadow")));
            return wrap;
        }
        return tb;
    }

    private Control BuildNumberInput(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        double min = GetDouble(node, "min", -1_000_000);
        double max = GetDouble(node, "max", 1_000_000);
        double step = GetDouble(node, "step", 1);
        var boundKey = GetBindingPath(node, "value");
        double initial = TryGetBinding(node, "value", out var vb) && vb != null
            ? _model.EvaluateV2Double(vb, GetDouble(node, "value", min), bindingScope)
            : GetDouble(node, "value", min);

        double requestedWidth = node.Style?.Width ?? GetDouble(node, "width", 128);
        double minInputWidth = max >= 100 || step < 1 ? 116 : 96;
        var num = new NumericUpDown
        {
            Width = Math.Max(requestedWidth, minInputWidth),
            MinWidth = minInputWidth,
            Height = node.Style?.Height ?? 30,
            Minimum = (decimal)min,
            Maximum = (decimal)max,
            Increment = (decimal)Math.Max(0.0001, step),
            Value = (decimal)Math.Clamp(initial, min, max),
            IsEnabled = !GetBool(node, "readOnly", false),
            FormatString = step < 1 ? "0.##" : "0",
            VerticalContentAlignment = VerticalAlignment.Center
        };

        var aspectGroup = GetString(node, "aspectRatioGroup");
        double aspectInitial = initial;
        if (!string.IsNullOrWhiteSpace(aspectGroup) && aspectInitial > 0)
        {
            if (!_aspectGroups.TryGetValue(aspectGroup, out var list))
                _aspectGroups[aspectGroup] = list = [];
            list.Add((node.Id, num, aspectInitial));
        }

        bool updating = false;
        num.ValueChanged += (_, args) =>
        {
            if (updating) return;
            double v = (double)(args.NewValue ?? 0);
            if (!string.IsNullOrWhiteSpace(aspectGroup) && aspectInitial > 0)
                SyncAspectGroup(aspectGroup, node.Id, v, aspectInitial);
            if (boundKey != null)
            {
                updating = true;
                try
                {
                    if (step >= 1) _model.TrySet(boundKey, JsonSerializer.SerializeToElement((int)Math.Round(v), PluginJsonContext.Default.Int32));
                    else _model.TrySetDouble(boundKey, v);
                }
                finally { updating = false; }
            }
            FireEvent(node, "change", JsonSerializer.SerializeToElement(v, PluginJsonContext.Default.Double), bindingScope: bindingScope);
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating) return;
                if (el is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var d))
                {
                    RunOnUi(() => { updating = true; try { num.Value = (decimal)Math.Clamp(d, min, max); } finally { updating = false; } });
                }
            }));
        }

        var suffix = GetString(node, "suffix");
        if (string.IsNullOrWhiteSpace(suffix)) return num;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center,
            Children = { num, new TextBlock { Text = suffix, Classes = { "settings-description" }, VerticalAlignment = VerticalAlignment.Center } }
        };
    }

    private void SyncAspectGroup(string groupName, string changedId, double newValue, double changedInitial)
    {
        if (_syncingAspect || newValue <= 0 || changedInitial <= 0) return;
        if (!_aspectGroups.TryGetValue(groupName, out var list)) return;
        _syncingAspect = true;
        try
        {
            double ratio = newValue / changedInitial;
            foreach (var (id, input, initial) in list)
            {
                if (string.Equals(id, changedId, StringComparison.Ordinal)) continue;
                var target = Math.Round(initial * ratio);
                input.Value = (decimal)Math.Clamp(target, (double)input.Minimum, (double)input.Maximum);
            }
        }
        finally { _syncingAspect = false; }
    }

    private Control BuildSelect(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var boundKey = GetBindingPath(node, "value");
        string currentVal = TryGetBinding(node, "value", out var vb) && vb != null
            ? _model.EvaluateV2String(vb, GetString(node, "value", ""), bindingScope)
            : GetString(node, "value", "");

        var combo = new AppComboBox { Height = node.Style?.Height ?? 30, VerticalAlignment = VerticalAlignment.Center };
        var options = new List<PluginSelectOption>();
        bool updating = false;

        void Populate(List<PluginSelectOption> next)
        {
            options = next;
            updating = true;
            try
            {
                combo.Items.Clear();
                foreach (var opt in options)
                    combo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Value });
                int idx = options.FindIndex(o => string.Equals(o.Value, currentVal, StringComparison.Ordinal));
                combo.SelectedIndex = idx;
            }
            finally { updating = false; }
        }

        Populate(TryGetBinding(node, "options", out var optBind) && optBind != null
            ? ParseOptionsElement(_model.EvaluateV2Element(optBind, bindingScope))
            : GetOptions(node));

        combo.SelectionChanged += (_, _) =>
        {
            if (updating || combo.SelectedItem is not ComboBoxItem item || item.Tag is not string val) return;
            currentVal = val;
            if (boundKey != null)
            {
                updating = true;
                try { _model.TrySetString(boundKey, val); }
                finally { updating = false; }
            }
            FireEvent(node, "change", JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.String), bindingScope: bindingScope);
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                if (updating || el is not { ValueKind: JsonValueKind.String } s) return;
                currentVal = s.GetString() ?? "";
                RunOnUi(() =>
                {
                    updating = true;
                    try
                    {
                        int idx = options.FindIndex(o => string.Equals(o.Value, currentVal, StringComparison.Ordinal));
                        if (idx >= 0) combo.SelectedIndex = idx;
                    }
                    finally { updating = false; }
                });
            }));
        }
        if (TryGetBinding(node, "options", out var ob) && ob != null)
            SubscribeBinding(ob, scope, () => Populate(ParseOptionsElement(_model.EvaluateV2Element(ob, bindingScope))));
        return combo;
    }

    private Control BuildColorPicker(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var boundKey = GetBindingPath(node, "value");
        bool allowAlpha = GetBool(node, "allowAlpha", true);
        var presetColors = GetStringArray(node, "presets");
        if (presetColors.Length == 0) presetColors = DefaultPaletteSwatches;
        string current = TryGetBinding(node, "value", out var vb) && vb != null
            ? _model.EvaluateV2String(vb, GetString(node, "value", "#FFFFFF"), bindingScope)
            : GetString(node, "value", "#FFFFFF");
        if (string.IsNullOrWhiteSpace(current)) current = "#FFFFFF";

        var swatch = new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center
        };
        scope.Add(swatch.Bind(Border.BorderBrushProperty, swatch.GetResourceObservable("WorkspaceDividerBrush")));
        var hexLabel = new TextBlock { FontFamily = new FontFamily("Menlo, SF Mono, Consolas, monospace"), FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center };
        scope.Add(hexLabel.Bind(TextBlock.ForegroundProperty, hexLabel.GetResourceObservable("TextPrimaryBrush")));

        void ApplyColor(string hex)
        {
            current = hex;
            hexLabel.Text = hex;
            swatch.Background = TryParseBrush(hex, out var b) ? b : Brushes.White;
        }
        ApplyColor(current);

        var palette = new ColorPalette();
        palette.Configure(presetColors, current, GetString(node, "description"), allowAlpha);
        var flyout = new Flyout { Content = palette, Placement = PlacementMode.BottomEdgeAlignedLeft };

        palette.ColorChanged += next =>
        {
            ApplyColor(next);
            if (boundKey != null) _model.TrySetString(boundKey, next);
            FireEvent(node, "change", JsonSerializer.SerializeToElement(next, PluginJsonContext.Default.String), bindingScope: bindingScope);
        };
        palette.ResetRequested += () =>
        {
            var fallback = GetString(node, "default", "#FFFFFF");
            ApplyColor(fallback);
            palette.SetSelection(fallback);
            if (boundKey != null) _model.TrySetString(boundKey, fallback);
            FireEvent(node, "change", JsonSerializer.SerializeToElement(fallback, PluginJsonContext.Default.String), bindingScope: bindingScope);
        };

        var btn = new AppButton
        {
            Classes = { "secondary", "compact" },
            Flyout = flyout,
            Height = 30,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Children = { swatch, hexLabel } }
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                if (el is { ValueKind: JsonValueKind.String } s)
                {
                    var next = s.GetString() ?? "#FFFFFF";
                    RunOnUi(() => { ApplyColor(next); palette.SetSelection(next); });
                }
            }));
        }
        return btn;
    }

    private Control BuildFilePicker(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        var mode = GetString(node, "mode", "file").ToLowerInvariant();
        bool allowMultiple = GetBool(node, "allowMultiple", false);
        var extensions = GetStringArray(node, "extensions");
        var title = GetString(node, "title", mode == "directory" ? "选择文件夹" : mode == "save" ? "选择保存路径" : "选择文件");
        var buttonLabel = GetString(node, "buttonLabel", "选择…");
        var boundKey = GetBindingPath(node, "value");

        var pathTb = new TextBox
        {
            Text = TryGetBinding(node, "value", out var vb) && vb != null ? _model.EvaluateV2String(vb, "", bindingScope) : GetString(node, "value", ""),
            PlaceholderText = GetString(node, "placeholder", ""),
            IsReadOnly = true,
            Height = 30,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var pickBtn = new AppButton { Classes = { "secondary", "compact" }, Content = buttonLabel, Height = 30 };

        pickBtn.Click += async (_, _) =>
        {
            try
            {
                string? single = null;
                string[]? many = null;
                if (mode == "directory")
                {
                    single = _pickDirectory != null ? await _pickDirectory(title, _disposeCts.Token) : null;
                }
                else if (mode == "save")
                {
                    single = _saveFile != null ? await _saveFile(title, GetString(node, "suggestedName"), extensions.Length > 0 ? extensions : null, _disposeCts.Token) : null;
                }
                else
                {
                    many = _pickFiles != null ? await _pickFiles(title, allowMultiple, extensions.Length > 0 ? extensions : null, _disposeCts.Token) : [];
                    single = many.FirstOrDefault();
                }

                if (allowMultiple && many is { Length: > 0 })
                {
                    if (mode != "save" && mode != "directory") _onDropPaths?.Invoke(many);
                    var el = JsonSerializer.SerializeToElement(many, PluginJsonContext.Default.StringArray);
                    pathTb.Text = string.Join(", ", many.Select(Path.GetFileName));
                    if (boundKey != null) _model.TrySet(boundKey, el);
                    FireEvent(node, "change", el, bindingScope: bindingScope);
                }
                else if (!string.IsNullOrWhiteSpace(single))
                {
                    if (mode != "save" && mode != "directory") _onDropPaths?.Invoke([single]);
                    var el = JsonSerializer.SerializeToElement(single, PluginJsonContext.Default.String);
                    pathTb.Text = single;
                    if (boundKey != null) _model.TrySetString(boundKey, single);
                    FireEvent(node, "change", el, bindingScope: bindingScope);
                }
            }
            catch { }
        };

        if (boundKey != null)
        {
            scope.Add(_model.Subscribe(boundKey, el =>
            {
                RunOnUi(() =>
                {
                    if (el is { ValueKind: JsonValueKind.String } s) pathTb.Text = s.GetString() ?? "";
                    else if (el is { ValueKind: JsonValueKind.Array } a) pathTb.Text = string.Join(", ", a.EnumerateArray().Select(x => Path.GetFileName(x.GetString() ?? "")));
                    else pathTb.Text = "";
                });
            }));
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(pathTb, 0); Grid.SetColumn(pickBtn, 1);
        grid.Children.Add(pathTb); grid.Children.Add(pickBtn);
        return grid;
    }
}
