using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Styles;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.AwAUI.Controls.PluginUi;

public sealed partial class PluginSurfaceRenderer
{
    private static readonly string[] DefaultPaletteSwatches =
    [
        "#FFFFFF", "#F5F5F7", "#18181B", "#007AFF", "#34C759", "#FF9F0A",
        "#FF3B30", "#AF52DE", "#5856D6", "#00C7BE", "#64748B", "#000000"
    ];

    // ── Display & Feedback Primitives ────────────────────────────────────────

    private Span BuildText(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "tone", scope);
        SubscribeIfBound(node, "color", scope);

        var text = ResolveString(node, "text", bindingScope) ?? GetString(node, "value", "");
        var variant = GetString(node, "variant", "body").ToLowerInvariant();
        var wrap = GetBool(node, "wrap", false);
        var selectable = GetBool(node, "selectable", false);
        var maxLines = TryGetInt(node, "maxLines", out var ml) && ml > 0 ? ml : 0;

        var baseCss = variant switch
        {
            "title" => "font-size:14px;font-weight:600;color:var(--text-primary);",
            "section" => "font-size:13px;font-weight:600;color:var(--text-secondary);",
            "muted" => "font-size:12px;color:var(--text-muted);",
            "caption" => "font-size:11px;color:var(--text-muted);",
            "mono" => "font-family:var(--font-mono);font-size:11.5px;color:var(--text-primary);",
            "danger" or "error" => "font-size:12px;color:var(--danger);",
            "success" => "font-size:12px;color:var(--success);",
            "warning" => "font-size:12px;color:var(--warning);",
            _ => "font-size:13px;color:var(--text-primary);"
        };

        var sb = new StringBuilder();
        sb.Append(baseCss).Append("min-width:0;line-height:1.4;");
        if (maxLines > 0)
            sb.Append($"display:-webkit-box;-webkit-line-clamp:{maxLines};-webkit-box-orient:vertical;overflow:hidden;text-overflow:ellipsis;white-space:normal;");
        else if (wrap)
            sb.Append("white-space:normal;word-break:break-word;");
        else
            sb.Append("white-space:nowrap;overflow:hidden;text-overflow:ellipsis;");

        if (selectable) sb.Append("user-select:text;");
        if (TryGetDouble(node, "fontSize", out var pfs) && pfs > 0)
            sb.Append("font-size:").Append(FmtPx(Math.Clamp(pfs, 8, 96))).Append(';');
        if (GetBool(node, "bold", false))
            sb.Append("font-weight:600;");
        if (GetBool(node, "monospace", false))
            sb.Append("font-family:var(--font-mono);");

        var textAlign = node.Style?.TextAlign ?? GetString(node, "textAlign", "");
        if (!string.IsNullOrEmpty(textAlign))
            sb.Append("text-align:").Append(MapTextAlignCss(textAlign)).Append(';');

        var tone = ResolveString(node, "tone", bindingScope);
        if (!string.IsNullOrEmpty(tone))
            sb.Append("color:").Append(ResolveToneCssVar(tone)).Append(';');
        var color = ResolveString(node, "color", bindingScope);
        if (!string.IsNullOrEmpty(color))
            sb.Append("color:").Append(ResolveColorCss(color)).Append(';');

        // Zoom and opacity labels change during pointer movement. Update just the text.
        if (!TryGetBinding(node, "text", out var binding) || binding == null)
            return new Span(text) { Style = sb.ToString() };

        var content = new State<string>(text);
        var span = new Span { Style = sb.ToString() };
        span.Children.Add(Text.Bind(() => content.Value));
        SubscribeBinding(binding, scope, () => RunOnUi(() =>
            content.Value = ResolveString(node, "text", bindingScope) ?? GetString(node, "value", "")));
        return span;
    }

    private Node BuildIcon(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "icon", scope);
        SubscribeIfBound(node, "tone", scope);
        SubscribeIfBound(node, "color", scope);

        var name = ResolveString(node, "icon", bindingScope);
        if (string.IsNullOrEmpty(name)) name = ResolveString(node, "name", bindingScope) ?? "apps";
        var size = (float)Math.Clamp(node.Style?.Width ?? GetDouble(node, "size", 16), 8, 128);
        var path = MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(name);
        var colorRaw = ResolveString(node, "color", bindingScope) ?? node.Style?.Color;
        var tone = ResolveString(node, "tone", bindingScope);
        var hex = !string.IsNullOrEmpty(colorRaw) ? ResolveColorHexFallback(colorRaw) : ResolveToneHex(tone);
        return FluentIcon.Create(path, size, hex);
    }

    private Node BuildBadge(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "text", scope);
        SubscribeIfBound(node, "tone", scope);
        SubscribeIfBound(node, "color", scope);

        var variant = GetString(node, "variant", "pill").ToLowerInvariant();
        if (variant == "dot")
        {
            var dotTone = ResolveString(node, "tone", bindingScope);
            if (string.IsNullOrEmpty(dotTone)) dotTone = "success";
            var sz = Math.Max(5, GetDouble(node, "size", 7));
            var dotColor = ResolveString(node, "color", bindingScope);
            var fill = !string.IsNullOrEmpty(dotColor) ? ResolveColorCss(dotColor) : ResolveToneCssVar(dotTone);
            return new Div { Style = $"width:{FmtPx(sz)};height:{FmtPx(sz)};border-radius:999px;background:{fill};opacity:0.85;flex-shrink:0;" };
        }

        var text = ResolveString(node, "text", bindingScope) ?? GetString(node, "label", "");
        var tone = ResolveString(node, "tone", bindingScope) ?? "neutral";
        var customColor = ResolveString(node, "color", bindingScope);
        var iconKey = ResolveString(node, "icon", bindingScope);

        string bg;
        string fg;
        if (!string.IsNullOrEmpty(customColor) && variant != "overlay")
        {
            bg = ResolveColorCss(customColor);
            fg = "#FFFFFF";
        }
        else
        {
            (bg, fg, _) = ResolveSoftBadgeColors(tone, variant);
        }

        var pad = variant switch { "status" => "0 5px", "count" => "1px 6px", "overlay" => "4px 10px", _ => "2.5px 8px" };
        var radius = variant is "count" or "overlay" ? "999px" : variant is "chip" or "status" ? "4px" : "6px";
        var font = variant is "chip" or "status" ? "font-family:var(--font-mono);font-size:11px;" : "font-size:11px;";
        var shadow = variant == "overlay" ? "box-shadow:0 1px 6px rgba(0,0,0,0.14);" : "";
        var el = new Div
        {
            Style = $"display:inline-flex;flex-direction:row;align-items:center;justify-content:center;gap:4px;padding:{pad};border-radius:{radius};background:{bg};color:{fg};{font}font-weight:{(variant is "chip" or "overlay" ? "500" : "600")};white-space:nowrap;flex-shrink:0;{shadow}{(variant is "count" or "status" ? "min-width:18px;height:18px;" : "")}"
        };
        if (!string.IsNullOrEmpty(iconKey))
            el.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(iconKey), 10, ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B"));
        el.Children.Add(new Span(text) { Style = $"color:{fg};white-space:nowrap;line-height:1.1;" });
        return el;
    }

    private Div BuildChip(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "label", scope);
        SubscribeIfBound(node, "text", scope);
        SubscribeIfBound(node, "active", scope);
        SubscribeIfBound(node, "count", scope);

        var active = ResolveBool(node, "active", bindingScope, false);
        var removable = GetBool(node, "removable", false);
        var label = ResolveString(node, "label", bindingScope);
        if (string.IsNullOrEmpty(label)) label = ResolveString(node, "text", bindingScope) ?? "";
        var countText = ResolveString(node, "count", bindingScope) ?? "";

        var chip = new Div
        {
            Class = active ? "tag-chip active" : "tag-chip",
            Style = "display:inline-flex;flex-direction:row;align-items:center;gap:5px;cursor:pointer;white-space:nowrap;flex-shrink:0;",
            OnClick = _ => FireEvent(node, "click", null, null, bindingScope)
        };
        var iconKey = ResolveString(node, "icon", bindingScope);
        if (!string.IsNullOrEmpty(iconKey))
            chip.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(iconKey), 11, ThemeStylesheet.IsDark ? "#D1D5DB" : "#4A505A"));
        chip.Children.Add(new Span(label) { Class = "tag-label", Style = "white-space:nowrap;" });
        if (!string.IsNullOrEmpty(countText))
            chip.Children.Add(new Span(countText) { Class = "tag-count" });
        if (removable)
        {
            var closeBtn = new Div
            {
                Class = "btn ghost compact icon-btn",
                Style = "width:16px;height:16px;min-width:16px;min-height:16px;padding:0;flex-shrink:0;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    FireEvent(node, "remove", null, null, bindingScope);
                }
            };
            closeBtn.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve("close"), 9, ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B"));
            chip.Children.Add(closeBtn);
        }
        return chip;
    }

    private Div BuildBanner(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "title", scope);
        SubscribeIfBound(node, "message", scope);
        var severity = GetString(node, "severity", "info").ToLowerInvariant();
        var (bg, fgVar, fgHex, iconFallback) = severity switch
        {
            "danger" or "error" => ("var(--git-danger-bg)", "var(--danger)", ThemeStylesheet.IsDark ? "#F87171" : "#BF3B43", "warning"),
            "warning" => ("var(--git-warning-bg)", "var(--warning)", ThemeStylesheet.IsDark ? "#FBBF24" : "#946200", "warning"),
            "success" => ("var(--git-success-bg)", "var(--success)", ThemeStylesheet.IsDark ? "#34D399" : "#23784D", "check"),
            _ => ("rgba(0,122,255,0.09)", "var(--accent)", ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4", "eye")
        };

        var box = new Div { Style = $"display:flex;flex-direction:column;gap:5px;padding:8px 10px;border-radius:10px;background:{bg};min-width:0;" };
        var title = ResolveString(node, "title", bindingScope) ?? "";
        var msg = ResolveString(node, "message", bindingScope);
        if (string.IsNullOrEmpty(msg)) msg = ResolveString(node, "text", bindingScope) ?? "";
        if (title.Length > 0)
        {
            var head = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;" };
            var iconKey = ResolveString(node, "icon", bindingScope);
            if (string.IsNullOrEmpty(iconKey)) iconKey = iconFallback;
            head.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(iconKey), 13, fgHex));
            head.Children.Add(new Span(title) { Style = $"font-size:12px;font-weight:600;color:{fgVar};min-width:0;line-height:1.35;" });
            box.Children.Add(head);
        }
        if (msg.Length > 0)
            box.Children.Add(new Span(msg) { Style = "font-size:12px;color:var(--text-secondary);line-height:1.4;white-space:normal;word-break:break-word;" });
        if (node.Children is { Length: > 0 })
        {
            var actions = new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;gap:6px;margin-top:2px;" };
            foreach (var c in node.Children)
                actions.Children.Add(RenderNode(c, scope, bindingScope, null));
            box.Children.Add(actions);
        }
        return box;
    }

    private Node BuildProgress(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        SubscribeIfBound(node, "value", scope);
        SubscribeIfBound(node, "progress", scope);
        SubscribeIfBound(node, "indeterminate", scope);

        var variant = GetString(node, "variant", "bar").ToLowerInvariant();
        var indeterminate = ResolveBool(node, "indeterminate", bindingScope, false);
        var val = ResolveDouble(node, "value", bindingScope, ResolveDouble(node, "progress", bindingScope, 0));
        var norm = Math.Clamp(val / 100.0, 0.0, 1.0);
        var tone = GetString(node, "tone", "accent").ToLowerInvariant();
        var toneColor = tone switch
        {
            "success" => "var(--success)",
            "warning" => "var(--warning)",
            "danger" or "error" => "var(--danger)",
            "muted" => "var(--text-muted)",
            _ => null
        };

        if (variant == "ring")
        {
            return new AwAnimatedProgressRing
            {
                Size = (float)Math.Clamp(GetDouble(node, "size", 18), 10, 96),
                StrokeWidth = (float)Math.Clamp(GetDouble(node, "strokeThickness", 2), 1, 8),
                IsIndeterminate = indeterminate && _active,
                Value = norm
            };
        }

        return new AwAnimatedProgressBar
        {
            Height = (float)Math.Clamp(GetDouble(node, "height", 5), 3, 18),
            IsIndeterminate = indeterminate && _active,
            IsWarning = tone == "warning",
            FillColor = toneColor,
            Value = norm
        };
    }

    // ── Input & Action Primitives ────────────────────────────────────────────

    private Div BuildButton(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "label", scope);
        SubscribeIfBound(node, "text", scope);
        SubscribeIfBound(node, "icon", scope);
        SubscribeIfBound(node, "tooltip", scope);

        var label = ResolveString(node, "label", bindingScope);
        if (string.IsNullOrEmpty(label)) label = ResolveString(node, "text", bindingScope);
        var iconName = ResolveString(node, "icon", bindingScope);
        var tooltip = ResolveString(node, "tooltip", bindingScope);
        var iconPath = !string.IsNullOrEmpty(iconName) ? MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve(iconName) : null;
        var isIconOnly = string.IsNullOrEmpty(label) && iconPath != null;

        var rawStyle = GetString(node, "style", GetString(node, "variant", "secondary")).ToLowerInvariant();
        var isDanger = rawStyle == "danger";
        var variant = rawStyle switch
        {
            "primary" => "primary",
            "ghost" => "ghost",
            "danger" => "secondary",
            _ => "secondary"
        };

        var btn = GlobalControls.Button(
            isIconOnly ? null : label,
            () =>
            {
                if (!enabled) return;
                if (GetString(node, "setKey", "") is { Length: > 0 } setKey &&
                    node.Props != null && node.Props.TryGetValue("setValue", out var setVal))
                {
                    _model.TrySet(setKey, setVal);
                }
                var openUrl = GetString(node, "openUrl", "");
                if (!string.IsNullOrWhiteSpace(openUrl))
                    _onOpenUrl?.Invoke(openUrl);
                var copyText = GetString(node, "copyText", "");
                if (!string.IsNullOrEmpty(copyText))
                    _onCopyText?.Invoke(copyText);
                FireEvent(node, "click", null, null, bindingScope);
            },
            variant,
            compact: GetBool(node, "compact", true),
            iconPath: iconPath,
            iconSize: isIconOnly ? 13 : 12,
            title: tooltip,
            isIconOnly: isIconOnly,
            enabled: enabled);

        var extra = "flex-shrink:0;white-space:nowrap;";
        if (isDanger) extra = AppendStyle(extra, "background:var(--danger);color:var(--btn-danger-fg);box-shadow:none;");
        if (GetBool(node, "stretch", false)) extra = AppendStyle(extra, "width:100%;justify-content:center;");
        if (node.Style?.CornerRadius is { } cr) extra = AppendStyle(extra, $"border-radius:{FmtPx(Math.Clamp(cr, 0, 999))};");
        btn.Style = AppendStyle(btn.Style, extra);
        return btn;
    }

    private Div BuildSegmented(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);
        SubscribeIfBound(node, "options", scope);

        var stretch = GetBool(node, "stretch", false);
        var options = ResolveOptions(node, bindingScope);
        var current = ResolveString(node, "value", bindingScope) ?? options.FirstOrDefault()?.Value ?? "";
        var itemH = node.Style?.Height is > 0 ? node.Style.Height.Value : 26;
        var radius = Math.Clamp(node.Style?.CornerRadius ?? 8.5, 0, 999);

        var track = new Div
        {
            Class = "settings-pill-track",
            Style = $"display:flex;flex-direction:row;flex-wrap:nowrap;max-width:100%;align-items:center;gap:3px;padding:2.5px;border-radius:{FmtPx(radius)};{(stretch ? "width:100%;" : "flex-shrink:0;")}"
        };
        var stretchPad = options.Count >= 3 ? "6px" : "8px";
        var compactPad = options.Count >= 4 ? "9px" : "10px";
        foreach (var opt in options)
        {
            var isActive = string.Equals(opt.Value, current, StringComparison.Ordinal);
            var captured = opt.Value;
            var item = new Div
            {
                Class = isActive ? "settings-pill-item active" : "settings-pill-item",
                Style = $"display:flex;flex-direction:row;align-items:center;justify-content:center;padding:0 {(stretch ? stretchPad : compactPad)};height:{FmtPx(itemH)};min-height:24px;border-radius:6.5px;cursor:{(enabled ? "pointer" : "default")};white-space:nowrap;font-size:12px;{(stretch ? "flex:1 1 auto;min-width:0;overflow:hidden;" : "min-width:0;flex-shrink:0;")}",
                OnClick = enabled
                    ? _ =>
                    {
                        if (string.Equals(current, captured, StringComparison.Ordinal)) return;
                        WriteBinding(node, "value", ToJsonElement(captured));
                        FireEvent(node, "change", ToJsonElement(captured), null, bindingScope);
                        TriggerRebuildImmediate();
                    }
                    : null
            };
            if (!string.IsNullOrEmpty(opt.Description)) item.Attributes["title"] = opt.Description;
            item.Children.Add(new Span(opt.Label)
            {
                Style = stretch
                    ? "white-space:nowrap;overflow:hidden;text-overflow:ellipsis;line-height:1.2;"
                    : "white-space:nowrap;flex-shrink:0;line-height:1.2;"
            });
            track.Children.Add(item);
        }
        return track;
    }

    private Div BuildSlider(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);

        var min = GetDouble(node, "min", 0);
        var max = GetDouble(node, "max", 100);
        if (max <= min) max = min + 1;
        var step = Math.Max(0.0001, GetDouble(node, "step", 1));
        var snap = GetBool(node, "snap", false);
        var boundKey = GetBindingPath(node, "value");
        var sliderKey = StableNodeKey(node, "slider", bindingScope);
        var current = boundKey != null
            ? Math.Clamp(ResolveDouble(node, "value", bindingScope, min), min, max)
            : (_localSliderValues.TryGetValue(sliderKey, out var cached) ? Math.Clamp(cached, min, max) : Math.Clamp(GetDouble(node, "value", min), min, max));
        var pct = Math.Clamp((current - min) / (max - min) * 100.0, 0.0, 100.0);
        var minW = node.Style?.MinWidth ?? GetDouble(node, "minWidth", 120);

        var trackRef = new Ref<Element>();
        var fillDiv = new Div { Style = $"height:100%;width:{pct:0.##}%;background:{(enabled ? "var(--slider-fill)" : "var(--slider-disabled-fill)")};border-radius:999px;pointer-events:none;" };
        var thumbDiv = new Div
        {
            Style = $"position:absolute;top:50%;left:{pct:0.##}%;width:14px;height:14px;margin-left:-7px;margin-top:-7px;border-radius:999px;background:{(enabled ? "var(--slider-thumb)" : "var(--slider-disabled-thumb)")};border:1px solid var(--slider-thumb-border);box-shadow:var(--switch-knob-shadow);pointer-events:none;"
        };
        var valueLabel = new Span(FormatSliderValue(current, step))
        {
            Style = "font-size:11px;font-family:var(--font-mono);color:var(--text-muted);min-width:34px;text-align:right;flex-shrink:0;"
        };

        var dragging = false;
        var dragPointerId = -1L;

        double ComputeValueFromWindowX(double windowX)
        {
            var r = trackRef.Current?.GetBoundingClientRect() ?? default;
            var w = Math.Max(1.0, r.Width);
            var ratio = Math.Clamp((windowX - r.X) / w, 0.0, 1.0);
            var raw = min + ratio * (max - min);
            if (snap || step >= 1)
                raw = min + Math.Round((raw - min) / step) * step;
            return Math.Clamp(Math.Round(raw, 4), min, max);
        }

        void CommitValue(double next, bool immediate)
        {
            current = next;
            if (boundKey != null) _model.TrySetDouble(boundKey, next);
            else _localSliderValues[sliderKey] = next;
            FireEvent(node, "change", ToJsonElement(next), null, bindingScope);
            if (immediate) TriggerRebuildImmediate();
            else ScheduleRebuild();
        }

        var trackWrap = new Div
        {
            Ref = trackRef,
            TabIndex = enabled ? 0 : -1,
            Style = $"position:relative;flex:1;min-width:{FmtPx(minW)};height:22px;display:flex;align-items:center;cursor:{(enabled ? "pointer" : "default")};",
            OnPointerDown = enabled
                ? e =>
                {
                    if (e.Button != PointerButtons.Left) return;
                    e.StopPropagation();
                    dragging = true;
                    dragPointerId = e.PointerId;
                    e.CurrentTarget?.SetPointerCapture(e.PointerId);
                    CommitValue(ComputeValueFromWindowX(e.Position.X), immediate: false);
                }
                : null,
            OnPointerMove = enabled
                ? e =>
                {
                    if (!dragging || e.PointerId != dragPointerId) return;
                    if ((e.Buttons & PointerButtons.Left) == 0)
                    {
                        dragging = false;
                        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                        dragPointerId = -1L;
                        return;
                    }
                    e.StopPropagation();
                    CommitValue(ComputeValueFromWindowX(e.Position.X), immediate: false);
                }
                : null,
            OnPointerUp = enabled
                ? e =>
                {
                    if (!dragging || e.PointerId != dragPointerId) return;
                    dragging = false;
                    e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                    dragPointerId = -1L;
                    e.StopPropagation();
                    TriggerRebuildImmediate();
                }
                : null,
            OnPointerCancel = e =>
            {
                if (!dragging || e.PointerId != dragPointerId) return;
                dragging = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                dragPointerId = -1L;
            },
            OnKeyDown = enabled
                ? ke =>
                {
                    var dir = ke.Key is "ArrowRight" or "ArrowUp" ? 1 : (ke.Key is "ArrowLeft" or "ArrowDown" ? -1 : 0);
                    if (dir == 0) return;
                    ke.StopPropagation();
                    CommitValue(Math.Clamp(current + dir * step, min, max), immediate: true);
                }
                : null
        };
        var rail = new Div { Style = "width:100%;height:5px;border-radius:999px;background:var(--slider-rail);overflow:hidden;pointer-events:none;" };
        rail.Children.Add(fillDiv);
        trackWrap.Children.Add(rail);
        trackWrap.Children.Add(thumbDiv);

        var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;width:100%;min-width:0;" };
        row.Children.Add(trackWrap);
        if (GetBool(node, "showValue", true))
            row.Children.Add(valueLabel);
        return row;
    }

    private static string FormatSliderValue(double v, double step)
        => step < 1 ? v.ToString("0.##", CultureInfo.InvariantCulture) : Math.Round(v).ToString("0", CultureInfo.InvariantCulture);

    private Div BuildToggle(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);
        var on = ResolveBool(node, "value", bindingScope, false);
        var label = ResolveString(node, "label", bindingScope) ?? "";

        var sw = GlobalControls.CompactToggleSwitch(on, next =>
        {
            if (!enabled) return;
            WriteBinding(node, "value", ToJsonElement(next));
            FireEvent(node, "change", ToJsonElement(next), null, bindingScope);
            TriggerRebuildImmediate();
        });
        sw.TabIndex = enabled ? 0 : -1;
        sw.OnKeyDown = enabled
            ? ke =>
            {
                if (ke.Key is " " or "Space" or "Enter")
                {
                    ke.StopPropagation();
                    var next = !on;
                    WriteBinding(node, "value", ToJsonElement(next));
                    FireEvent(node, "change", ToJsonElement(next), null, bindingScope);
                    TriggerRebuildImmediate();
                }
            }
            : null;

        if (label.Length == 0) return sw;
        var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;" };
        row.Children.Add(sw);
        row.Children.Add(new Span(label) { Style = "font-size:12px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;" });
        return row;
    }

    private Div BuildCheckbox(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);
        var on = ResolveBool(node, "value", bindingScope, false);
        var label = ResolveString(node, "label", bindingScope) ?? "";

        void Toggle()
        {
            if (!enabled) return;
            var next = !on;
            WriteBinding(node, "value", ToJsonElement(next));
            FireEvent(node, "change", ToJsonElement(next), null, bindingScope);
            TriggerRebuildImmediate();
        }

        var row = new Div
        {
            TabIndex = enabled ? 0 : -1,
            Style = $"display:flex;flex-direction:row;align-items:center;gap:8px;min-width:0;cursor:{(enabled ? "pointer" : "default")};",
            OnClick = enabled ? _ => Toggle() : null,
            OnKeyDown = enabled
                ? ke =>
                {
                    if (ke.Key is " " or "Space" or "Enter")
                    {
                        ke.StopPropagation();
                        Toggle();
                    }
                }
                : null
        };
        var box = new Div
        {
            Style = $"width:16px;height:16px;border-radius:4px;flex-shrink:0;display:flex;align-items:center;justify-content:center;{(on ? "background:var(--accent);color:#FFFFFF;" : "background:var(--checkbox-surface);")}"
        };
        if (on)
            box.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 11, "#FFFFFF"));
        row.Children.Add(box);
        if (label.Length > 0)
            row.Children.Add(new Span(label) { Style = "font-size:12px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;" });
        return row;
    }

    private Node BuildTextInput(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);
        var variant = GetString(node, "variant", "default").ToLowerInvariant();
        var multiline = GetBool(node, "multiline", variant == "commit");
        var isPassword = variant == "password" || GetBool(node, "secret", false);
        var isInline = GetBool(node, "inline", false);
        var value = ResolveString(node, "value", bindingScope) ?? "";
        var placeholder = GetString(node, "placeholder", "");
        var readOnly = GetBool(node, "readOnly", false);
        var debounceMs = Math.Clamp((int)GetDouble(node, "debounceMs", 220), 0, 2000);
        var inputKey = StableNodeKey(node, "input", bindingScope);
        var inputRef = new Ref<Element>();

        void EmitChange(string next)
        {
            if (!HasEvent(node, "change")) return;
            if (debounceMs <= 0)
            {
                FireEvent(node, "change", ToJsonElement(next), null, bindingScope);
                return;
            }
            var captured = next;
            var timer = ReplaceTimerTick(inputKey, debounceMs, () =>
            {
                FireEvent(node, "change", ToJsonElement(captured), null, bindingScope);
            });
            timer.Start();
        }

        void HandleInput(string next)
        {
            WriteBinding(node, "value", ToJsonElement(next));
            EmitChange(next);
        }

        void HandleKeyDown(KeyEvent ke, string currentVal)
        {
            if (ke.Key != "Enter") return;
            var isPrimary = ke.Modifiers.HasFlag(KeyModifiers.Meta) || ke.Modifiers.HasFlag(KeyModifiers.Control);
            if (multiline && !isPrimary) return;
            if (HasEvent(node, "submit"))
            {
                ke.StopPropagation();
                FireEvent(node, "submit", ToJsonElement(currentVal), null, bindingScope);
            }
        }

        if (variant == "search")
        {
            var wrap = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:6px;height:28px;padding:0 8px;border-radius:8px;background:var(--surface-muted);box-shadow:var(--shadow-settings);width:100%;min-width:0;"
            };
            wrap.Children.Add(FluentIcon.Create(MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve("search"), 12, ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B"));
            var searchText = value;
            var searchInput = new Input
            {
                Ref = inputRef,
                Class = isInline ? "search-input settings-inline-input" : "search-input",
                Style = "flex:1 1 0;min-width:0;background:transparent;border:none;font-size:12px;height:26px;padding:0;caret-color:var(--input-caret);",
                Value = value,
                Placeholder = placeholder,
                ReadOnly = readOnly,
                Disabled = !enabled,
                OnInput = e => { searchText = e.Value ?? ""; HandleInput(searchText); },
                OnKeyDown = ke => HandleKeyDown(ke, searchText)
            };
            wrap.Children.Add(searchInput);
            if (value.Length > 0 && enabled && !readOnly)
            {
                var clearBtn = GlobalControls.Button(null, () =>
                {
                    if (_inputDebounceTimers.TryGetValue(inputKey, out var t)) t.Stop();
                    WriteBinding(node, "value", ToJsonElement(""));
                    FireEvent(node, "change", ToJsonElement(""), null, bindingScope);
                    TriggerRebuildImmediate();
                    RunOnUi(() => inputRef.Current?.Focus());
                }, "ghost", compact: true, iconPath: MacExplorer.Controls.PluginUi.PluginIconCatalog.Resolve("close"), iconSize: 10, isIconOnly: true);
                clearBtn.Style = AppendStyle(clearBtn.Style, "width:18px;height:18px;min-width:18px;min-height:18px;padding:0;flex-shrink:0;");
                wrap.Children.Add(clearBtn);
            }
            return wrap;
        }

        if (multiline)
        {
            var minH = node.Style?.MinHeight ?? GetDouble(node, "minHeight", variant == "commit" ? 62 : 64);
            var maxH = node.Style?.MaxHeight ?? GetDouble(node, "maxHeight", variant == "commit" ? 120 : 140);
            var cur = value;
            var css = variant == "commit"
                ? $"width:100%;min-width:0;box-sizing:border-box;padding:7px 8px;border-radius:8px;background:var(--surface-muted);box-shadow:var(--shadow-settings);font-size:12px;line-height:1.4;min-height:{FmtPx(minH)};max-height:{FmtPx(maxH)};resize:none;caret-color:var(--input-caret);"
                : $"width:100%;min-width:0;box-sizing:border-box;padding:7px 8px;border-radius:7px;{(isInline ? "background:transparent;box-shadow:none;" : "background:var(--surface-elevated);box-shadow:var(--shadow-control);")}font-size:12px;line-height:1.4;min-height:{FmtPx(minH)};max-height:{FmtPx(maxH)};resize:none;caret-color:var(--input-caret);";
            return new TextArea
            {
                Ref = inputRef,
                Class = isInline ? "search-input settings-inline-input" : "search-input",
                Style = css,
                Value = value,
                Placeholder = placeholder,
                ReadOnly = readOnly,
                Disabled = !enabled,
                OnInput = e => { cur = e.Value ?? ""; HandleInput(cur); },
                OnKeyDown = ke => HandleKeyDown(ke, cur)
            };
        }

        var singleVal = value;
        var singleH = node.Style?.Height is > 0 ? node.Style.Height.Value : 30;
        var singleCss = $"width:100%;min-width:0;box-sizing:border-box;padding:0 8px;height:{FmtPx(singleH)};min-height:{FmtPx(singleH)};border-radius:7px;{(isInline ? "background:transparent;box-shadow:none;" : "background:var(--surface-elevated);box-shadow:var(--shadow-control);")}font-size:12px;caret-color:var(--input-caret);";
        return new Input
        {
            Ref = inputRef,
            Class = isInline ? "search-input settings-inline-input" : "search-input",
            Style = singleCss,
            Value = value,
            Placeholder = placeholder,
            InputType = isPassword ? "password" : "text",
            IsSensitive = isPassword,
            ReadOnly = readOnly,
            Disabled = !enabled,
            OnInput = e => { singleVal = e.Value ?? ""; HandleInput(singleVal); },
            OnKeyDown = ke => HandleKeyDown(ke, singleVal)
        };
    }

    private DispatcherTimer ReplaceTimerTick(string key, int ms, Action onTick)
    {
        if (_inputDebounceTimers.TryGetValue(key, out var old))
            old.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_disposed) onTick();
        };
        _inputDebounceTimers[key] = timer;
        return timer;
    }

    private Node BuildNumberInput(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);
        var min = GetDouble(node, "min", -1_000_000);
        var max = GetDouble(node, "max", 1_000_000);
        var step = Math.Max(0.0001, GetDouble(node, "step", 1));
        var readOnly = GetBool(node, "readOnly", false);
        var boundKey = GetBindingPath(node, "value");
        var initial = Math.Clamp(ResolveDouble(node, "value", bindingScope, min), min, max);
        var requestedW = node.Style?.Width ?? GetDouble(node, "width", 128);
        var minW = max >= 100 || step < 1 ? 116 : 96;
        var totalW = Math.Max(requestedW, minW);
        var h = node.Style?.Height is > 0 ? node.Style.Height.Value : 30;
        var fmt = step < 1 ? "0.##" : "0";
        var aspectGroup = GetString(node, "aspectRatioGroup", "");
        var aspectInitial = initial;

        string FormatNum(double v) => v.ToString(fmt, CultureInfo.InvariantCulture);

        var inputEl = new Input
        {
            Class = "search-input settings-inline-input",
            InputType = "text",
            Value = FormatNum(initial),
            ReadOnly = readOnly,
            Disabled = !enabled,
            Style = $"flex:1 1 0;min-width:44px;height:{FmtPx(h - 2)};padding:0 6px;border:none;background:transparent;text-align:center;font-family:var(--font-mono);font-size:12px;caret-color:var(--input-caret);"
        };

        void ApplyNumericValue(double raw, bool syncAspect, bool updateInputField)
        {
            var clamped = Math.Clamp(step >= 1 ? Math.Round(raw) : Math.Round(raw, 4), min, max);
            if (updateInputField) inputEl.Value = FormatNum(clamped);
            if (syncAspect && !string.IsNullOrWhiteSpace(aspectGroup) && aspectInitial > 0)
                SyncAspectGroup(aspectGroup, node.Id, clamped, aspectInitial);
            if (boundKey != null)
            {
                if (step >= 1) _model.TrySet(boundKey, ToJsonElement((int)Math.Round(clamped)));
                else _model.TrySetDouble(boundKey, clamped);
            }
            FireEvent(node, "change", ToJsonElement(clamped), null, bindingScope);
        }

        if (!string.IsNullOrWhiteSpace(aspectGroup) && aspectInitial > 0)
        {
            if (!_aspectGroups.TryGetValue(aspectGroup, out var list))
                _aspectGroups[aspectGroup] = list = [];
            list.Add(new AspectGroupEntry(node.Id, aspectInitial, min, max, v =>
            {
                inputEl.Value = FormatNum(v);
                if (boundKey != null)
                {
                    if (step >= 1) _model.TrySet(boundKey, ToJsonElement((int)Math.Round(v)));
                    else _model.TrySetDouble(boundKey, v);
                }
            }));
        }

        var current = initial;
        inputEl.OnInput = e =>
        {
            if (double.TryParse(e.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                current = Math.Clamp(parsed, min, max);
                ApplyNumericValue(parsed, syncAspect: true, updateInputField: false);
            }
        };
        inputEl.OnKeyDown = ke =>
        {
            if (ke.Key == "ArrowUp") { ke.StopPropagation(); current = Math.Clamp(current + step, min, max); ApplyNumericValue(current, true, true); TriggerRebuildImmediate(); }
            else if (ke.Key == "ArrowDown") { ke.StopPropagation(); current = Math.Clamp(current - step, min, max); ApplyNumericValue(current, true, true); TriggerRebuildImmediate(); }
        };

        var decBtn = new Div
        {
            Class = "btn ghost compact",
            Style = $"width:26px;height:{FmtPx(h)};padding:0;border-right:1px solid var(--dialog-divider);border-radius:0;display:flex;align-items:center;justify-content:center;flex-shrink:0;cursor:{(enabled && !readOnly ? "pointer" : "default")};",
            OnClick = enabled && !readOnly
                ? _ =>
                {
                    current = Math.Clamp(current - step, min, max);
                    ApplyNumericValue(current, syncAspect: true, updateInputField: true);
                    TriggerRebuildImmediate();
                }
                : null
        };
        decBtn.Children.Add(new Span("−") { Style = "font-size:13px;line-height:1;color:var(--text-secondary);" });

        var incBtn = new Div
        {
            Class = "btn ghost compact",
            Style = $"width:26px;height:{FmtPx(h)};padding:0;border-left:1px solid var(--dialog-divider);border-radius:0;display:flex;align-items:center;justify-content:center;flex-shrink:0;cursor:{(enabled && !readOnly ? "pointer" : "default")};",
            OnClick = enabled && !readOnly
                ? _ =>
                {
                    current = Math.Clamp(current + step, min, max);
                    ApplyNumericValue(current, syncAspect: true, updateInputField: true);
                    TriggerRebuildImmediate();
                }
                : null
        };
        incBtn.Children.Add(new Span("+") { Style = "font-size:13px;line-height:1;color:var(--text-secondary);" });

        var stepper = new Div
        {
            Style = $"display:flex;flex-direction:row;align-items:center;width:{FmtPx(totalW)};min-width:{FmtPx(minW)};height:{FmtPx(h)};border-radius:7px;background:var(--surface-elevated);box-shadow:var(--shadow-control);overflow:hidden;flex-shrink:0;"
        };
        stepper.Children.Add(decBtn);
        stepper.Children.Add(inputEl);
        stepper.Children.Add(incBtn);

        var suffix = GetString(node, "suffix", "");
        if (string.IsNullOrWhiteSpace(suffix)) return stepper;
        var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;" };
        row.Children.Add(stepper);
        row.Children.Add(new Span(suffix) { Style = "font-size:11px;color:var(--text-muted);flex-shrink:0;white-space:nowrap;" });
        return row;
    }

    private void SyncAspectGroup(string groupName, string changedId, double newValue, double changedInitial)
    {
        if (_syncingAspect || newValue <= 0 || changedInitial <= 0) return;
        if (!_aspectGroups.TryGetValue(groupName, out var list)) return;
        _syncingAspect = true;
        try
        {
            var ratio = newValue / changedInitial;
            foreach (var entry in list)
            {
                if (string.Equals(entry.Id, changedId, StringComparison.Ordinal)) continue;
                var target = Math.Clamp(Math.Round(entry.Initial * ratio), entry.Min, entry.Max);
                entry.UpdateValue(target);
            }
        }
        finally
        {
            _syncingAspect = false;
        }
    }

    private Div BuildSelect(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);
        SubscribeIfBound(node, "options", scope);

        var options = ResolveOptions(node, bindingScope);
        var display = GetString(node, "display", GetString(node, "variant", "")).ToLowerInvariant();
        if (options.Count <= 4 && display is "segmented" or "pills" or "chips")
            return BuildSegmented(node, scope, bindingScope, enabled);

        var current = ResolveString(node, "value", bindingScope) ?? "";
        var placeholder = GetString(node, "placeholder", "请选择…");
        var matchedIndex = options.FindIndex(o => string.Equals(o.Value, current, StringComparison.Ordinal));
        var hasMatch = matchedIndex >= 0;
        var selectedLabel = hasMatch ? options[matchedIndex].Label : placeholder;
        var height = node.Style?.Height is > 0 ? node.Style.Height.Value : 28;

        var boundKey = GetBindingPath(node, "value");
        var baseId = !string.IsNullOrEmpty(node.Id)
            ? node.Id
            : (!string.IsNullOrEmpty(boundKey)
                ? boundKey
                : $"__sel.{placeholder}.{string.Join('|', options.Select(o => o.Value))}");
        var selectKey = bindingScope?.ItemId is { Length: > 0 } iid ? $"{baseId}@{iid}" : baseId;
        var isOpen = string.Equals(_selectOpenKey, selectKey, StringComparison.Ordinal);

        var wrapper = new Div
        {
            Style = isOpen ? "position:relative;min-width:64px;z-index:600;" : "position:relative;min-width:64px;"
        };

        if (!_selectTriggerRefs.TryGetValue(selectKey, out var triggerRef))
        {
            triggerRef = new Ref<Element>();
            _selectTriggerRefs[selectKey] = triggerRef;
        }
        var trigger = new Div
        {
            Ref = triggerRef,
            Class = isOpen ? "plugin-select-trigger open" : "plugin-select-trigger",
            Style = $"height:{FmtPx(height)};min-height:{FmtPx(height)};width:100%;min-width:64px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:6px;padding:0 8px 0 10px;border-radius:7px;background:var(--surface-elevated);box-shadow:var(--control-surface-shadow);cursor:{(enabled ? "pointer" : "default")};box-sizing:border-box;",
            OnClick = enabled
                ? e =>
                {
                    e.StopPropagation();
                    _colorOpenKey = null;
                    _selectOpenKey = isOpen ? null : selectKey;
                    TriggerRebuildImmediate();
                }
                : null
        };
        trigger.Children.Add(new Span(selectedLabel)
        {
            Style = $"flex:1 1 0;min-width:0;font-size:12px;line-height:1.2;color:{(hasMatch ? "var(--text-primary)" : "var(--text-muted)")};white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        });
        trigger.Children.Add(FluentIcon.Create(
            AppIcons.ChevronDown,
            12,
            ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B"));
        wrapper.Children.Add(trigger);

        if (isOpen)
        {
            var backdrop = new Div
            {
                TabIndex = 0,
                Style = "position:fixed;inset:0;z-index:599;background:transparent;outline:none;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    foreach (var kv in _selectTriggerRefs)
                    {
                        if (GlobalControls.IsPointInElement(kv.Value.Current, e.Position))
                        {
                            _selectOpenKey = string.Equals(_selectOpenKey, kv.Key, StringComparison.Ordinal) ? null : kv.Key;
                            TriggerRebuildImmediate();
                            return;
                        }
                    }
                    _selectOpenKey = null;
                    TriggerRebuildImmediate();
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.StopPropagation();
                        _selectOpenKey = null;
                        TriggerRebuildImmediate();
                    }
                }
            };
            wrapper.Children.Add(backdrop);

            var alignRight = string.Equals(GetString(node, "popoverAlign", "right"), "right", StringComparison.OrdinalIgnoreCase);
            var anchorCss = alignRight ? "right:0;" : "left:0;";
            var menu = new Div
            {
                Class = "plugin-select-popover",
                Style = "position:relative;z-index:1;width:100%;max-height:220px;overflow-y:auto;overflow-x:hidden;border-radius:10px;background:transparent;backdrop-filter:none;border:none;padding:4px;display:flex;flex-direction:column;gap:1px;box-sizing:border-box;",
                OnClick = e => e.StopPropagation()
            };

            if (options.Count == 0)
            {
                menu.Children.Add(new Span("暂无选项") { Style = "padding:6px 10px;font-size:12px;color:var(--text-muted);white-space:nowrap;" });
            }
            else
            {
                var checkColor = ThemeStylesheet.IsDark ? "#8AB4FF" : "#2463D4";
                foreach (var opt in options)
                {
                    var isSelected = string.Equals(opt.Value, current, StringComparison.Ordinal);
                    var captured = opt.Value;
                    var row = new Div
                    {
                        Class = isSelected ? "plugin-select-option selected" : "plugin-select-option",
                        Style = $"height:26px;min-height:26px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:10px;padding:0 8px;border-radius:6px;cursor:pointer;flex-shrink:0;{(isSelected ? "background:var(--interaction-selected);font-weight:500;" : "font-weight:400;")}",
                        OnClick = e =>
                        {
                            e.StopPropagation();
                            _selectOpenKey = null;
                            if (!string.Equals(current, captured, StringComparison.Ordinal))
                            {
                                WriteBinding(node, "value", ToJsonElement(captured));
                                FireEvent(node, "change", ToJsonElement(captured), null, bindingScope);
                            }
                            TriggerRebuildImmediate();
                        }
                    };
                    if (!string.IsNullOrEmpty(opt.Description))
                        row.Attributes["title"] = opt.Description;
                    row.Children.Add(new Span(opt.Label)
                    {
                        Style = "font-size:12px;line-height:1.2;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;min-width:0;"
                    });
                    if (isSelected)
                        row.Children.Add(FluentIcon.Create(AppIcons.Checkmark, 12, checkColor));
                    menu.Children.Add(row);
                }
            }

            wrapper.Children.Add(AwBackdropGlassSurface.CreatePopupHost(
                menu,
                $"position:absolute;top:{FmtPx(height + 4)};{anchorCss}min-width:100%;width:max-content;max-width:260px;z-index:600;",
                cornerRadius: 10f));
        }

        return wrapper;
    }

    private Div BuildColorPicker(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);

        var allowAlpha = GetBool(node, "allowAlpha", true);
        var presets = GetStringArray(node, "presets");
        if (presets.Length == 0) presets = DefaultPaletteSwatches;
        var defaultHex = GetString(node, "default", "#FFFFFF");
        var current = ResolveString(node, "value", bindingScope) ?? defaultHex;
        if (string.IsNullOrWhiteSpace(current)) current = defaultHex;
        var pickerKey = StableNodeKey(node, "color", bindingScope);
        var isOpen = string.Equals(_colorOpenKey, pickerKey, StringComparison.Ordinal);

        if (!_colorTriggerRefs.TryGetValue(pickerKey, out var triggerRef))
        {
            triggerRef = new Ref<Element>();
            _colorTriggerRefs[pickerKey] = triggerRef;
        }

        void SetColor(string hex, bool close)
        {
            if (close) _colorOpenKey = null;
            WriteBinding(node, "value", ToJsonElement(hex));
            FireEvent(node, "change", ToJsonElement(hex), null, bindingScope);
            TriggerRebuildImmediate();
        }

        var wrapper = new Div { Style = isOpen ? "position:relative;flex-shrink:0;z-index:600;" : "position:relative;flex-shrink:0;" };
        var btn = new Div
        {
            Ref = triggerRef,
            Class = "btn secondary compact",
            Style = "height:30px;display:inline-flex;flex-direction:row;align-items:center;gap:7px;padding:0 10px;",
            OnClick = enabled
                ? e =>
                {
                    e.StopPropagation();
                    _selectOpenKey = null;
                    _colorOpenKey = isOpen ? null : pickerKey;
                    TriggerRebuildImmediate();
                }
                : null
        };
        btn.Children.Add(new Div
        {
            Style = $"width:18px;height:18px;border-radius:5px;background:{ResolveColorCss(current)};border:1px solid var(--workspace-divider);flex-shrink:0;"
        });
        btn.Children.Add(new Span(current) { Style = "font-family:var(--font-mono);font-size:11.5px;color:var(--text-primary);white-space:nowrap;" });
        wrapper.Children.Add(btn);

        if (isOpen)
        {
            var backdrop = new Div
            {
                TabIndex = 0,
                Style = "position:fixed;inset:0;z-index:599;background:transparent;outline:none;",
                OnClick = e =>
                {
                    e.StopPropagation();
                    if (GlobalControls.IsPointInElement(triggerRef.Current, e.Position))
                        _colorOpenKey = null;
                    else
                        _colorOpenKey = null;
                    TriggerRebuildImmediate();
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        ke.StopPropagation();
                        _colorOpenKey = null;
                        TriggerRebuildImmediate();
                    }
                }
            };
            wrapper.Children.Add(backdrop);

            var panel = new Div
            {
                Style = "position:relative;z-index:1;width:220px;padding:10px;display:flex;flex-direction:column;gap:8px;background:transparent;",
                OnClick = e => e.StopPropagation()
            };

            var desc = GetString(node, "description", "");
            if (!string.IsNullOrEmpty(desc))
                panel.Children.Add(new Span(desc) { Style = "font-size:11px;color:var(--text-muted);" });

            var swatchGrid = new Div { Style = "display:grid;grid-template-columns:repeat(6, 26px);gap:6px;" };
            foreach (var swatchHex in presets)
            {
                var captured = swatchHex;
                var selected = string.Equals(StripAlpha(swatchHex), StripAlpha(current), StringComparison.OrdinalIgnoreCase);
                var sw = new Div
                {
                    Style = $"width:26px;height:26px;border-radius:6px;background:{ResolveColorCss(swatchHex)};cursor:pointer;{(selected ? "box-shadow:0 0 0 2px var(--accent);" : "border:1px solid var(--workspace-divider);")}",
                    OnClick = e => { e.StopPropagation(); SetColor(captured, close: false); }
                };
                sw.Attributes["title"] = swatchHex;
                swatchGrid.Children.Add(sw);
            }
            panel.Children.Add(swatchGrid);

            var hexDraft = current;
            var hexInput = new Input
            {
                Class = "search-input",
                Value = current,
                Placeholder = "#RRGGBB",
                Style = "flex:1;height:26px;padding:0 8px;border-radius:6px;background:var(--surface-elevated);box-shadow:var(--shadow-control);font-family:var(--font-mono);font-size:11.5px;caret-color:var(--input-caret);",
                OnInput = e =>
                {
                    hexDraft = (e.Value ?? "").Trim();
                    if (IsValidHexColor(hexDraft))
                        SetColor(hexDraft, close: false);
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Enter" && IsValidHexColor(hexDraft))
                    {
                        ke.StopPropagation();
                        SetColor(hexDraft, close: true);
                    }
                }
            };
            var resetBtn = GlobalControls.Button("重置", () => SetColor(defaultHex, close: false), "ghost", compact: true);
            var hexRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
            hexRow.Children.Add(hexInput);
            hexRow.Children.Add(resetBtn);
            panel.Children.Add(hexRow);

            if (allowAlpha)
            {
                var (a, r, g, b) = ParseArgbOrDefault(current);
                var alphaPct = Math.Round(a / 255.0 * 100.0);
                var alphaTrackRef = new Ref<Element>();
                var alphaFill = new Div { Style = $"height:100%;width:{alphaPct:0}%;background:var(--slider-fill);border-radius:999px;pointer-events:none;" };
                var alphaRail = new Div { Style = "width:100%;height:5px;border-radius:999px;background:var(--slider-rail);overflow:hidden;pointer-events:none;" };
                alphaRail.Children.Add(alphaFill);
                var alphaRow = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;" };
                alphaRow.Children.Add(new Span("透明度") { Style = "font-size:11px;color:var(--text-muted);flex-shrink:0;" });
                var alphaHit = new Div
                {
                    Ref = alphaTrackRef,
                    Style = "flex:1;height:18px;display:flex;align-items:center;cursor:pointer;",
                    OnPointerDown = e =>
                    {
                        e.StopPropagation();
                        var rect = alphaTrackRef.Current?.GetBoundingClientRect() ?? default;
                        var frac = Math.Clamp((e.Position.X - rect.X) / Math.Max(1.0, rect.Width), 0.0, 1.0);
                        var na = (byte)Math.Round(frac * 255.0);
                        SetColor($"#{na:X2}{r:X2}{g:X2}{b:X2}", close: false);
                    }
                };
                alphaHit.Children.Add(alphaRail);
                alphaRow.Children.Add(alphaHit);
                alphaRow.Children.Add(new Span($"{alphaPct:0}%") { Style = "font-size:11px;font-family:var(--font-mono);color:var(--text-muted);min-width:32px;text-align:right;" });
                panel.Children.Add(alphaRow);
            }

            wrapper.Children.Add(AwBackdropGlassSurface.CreatePopupHost(
                panel,
                "position:absolute;top:34px;left:0;z-index:600;",
                cornerRadius: 10f));
        }

        return wrapper;
    }

    private static string StripAlpha(string hex)
        => hex.StartsWith('#') && hex.Length == 9 ? "#" + hex[3..] : hex;

    private static bool IsValidHexColor(string s)
        => s.StartsWith('#') && s.Length is 4 or 7 or 9 && s.AsSpan(1).ToString().All(c => Uri.IsHexDigit(c));

    private static (byte A, byte R, byte G, byte B) ParseArgbOrDefault(string hex)
    {
        if (hex.StartsWith('#') && hex.Length == 9 &&
            byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a) &&
            byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(hex.AsSpan(7, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            return (a, r, g, b);
        if (hex.StartsWith('#') && hex.Length == 7 &&
            byte.TryParse(hex.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r2) &&
            byte.TryParse(hex.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g2) &&
            byte.TryParse(hex.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b2))
            return (255, r2, g2, b2);
        return (255, 255, 255, 255);
    }

    private Div BuildFilePicker(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        SubscribeIfBound(node, "value", scope);

        var mode = GetString(node, "mode", "file").ToLowerInvariant();
        var allowMultiple = GetBool(node, "allowMultiple", false);
        var extensions = GetStringArray(node, "extensions");
        var title = GetString(node, "title", mode == "directory" ? "选择文件夹" : mode == "save" ? "选择保存路径" : "选择文件");
        var buttonLabel = GetString(node, "buttonLabel", "选择…");
        var boundKey = GetBindingPath(node, "value");

        var display = "";
        if (TryGetBinding(node, "value", out var vb) && vb != null)
        {
            var el = _model.EvaluateV2Element(vb, bindingScope);
            if (el is { ValueKind: JsonValueKind.String } s) display = s.GetString() ?? "";
            else if (el is { ValueKind: JsonValueKind.Array } a) display = string.Join(", ", a.EnumerateArray().Select(x => Path.GetFileName(x.GetString() ?? "")));
        }
        else
        {
            display = GetString(node, "value", "");
        }

        async Task PickAsync()
        {
            try
            {
                string? single = null;
                string[]? many = null;
                if (mode == "directory")
                    single = _pickDirectory != null ? await _pickDirectory(title, _disposeCts.Token) : null;
                else if (mode == "save")
                {
                    var suggested = GetString(node, "suggestedName", "");
                    single = _saveFile != null
                        ? await _saveFile(title, string.IsNullOrEmpty(suggested) ? null : suggested, extensions.Length > 0 ? extensions : null, _disposeCts.Token)
                        : null;
                }
                else
                {
                    many = _pickFiles != null ? await _pickFiles(title, allowMultiple, extensions.Length > 0 ? extensions : null, _disposeCts.Token) : [];
                    single = many.FirstOrDefault();
                }

                if (allowMultiple && many is { Length: > 0 })
                {
                    if (mode != "save" && mode != "directory") _onDropPaths?.Invoke(many);
                    var el = ToJsonElement(many);
                    if (boundKey != null) _model.TrySet(boundKey, el);
                    FireEvent(node, "change", el, null, bindingScope);
                    RunOnUi(TriggerRebuildImmediate);
                }
                else if (!string.IsNullOrWhiteSpace(single))
                {
                    if (mode != "save" && mode != "directory") _onDropPaths?.Invoke([single]);
                    var el = ToJsonElement(single);
                    if (boundKey != null) _model.TrySetString(boundKey, single);
                    FireEvent(node, "change", el, null, bindingScope);
                    RunOnUi(TriggerRebuildImmediate);
                }
            }
            catch { }
        }

        var pathBox = new Input
        {
            Class = "search-input",
            Value = display,
            Placeholder = GetString(node, "placeholder", ""),
            ReadOnly = true,
            Disabled = !enabled,
            Style = "flex:1 1 0;min-width:0;height:30px;padding:0 8px;border-radius:7px;background:var(--surface-elevated);box-shadow:var(--shadow-control);font-size:12px;"
        };
        var pickBtn = GlobalControls.Button(buttonLabel, () => { if (enabled) _ = PickAsync(); }, "secondary", compact: true, enabled: enabled);
        pickBtn.Style = AppendStyle(pickBtn.Style, "height:30px;flex-shrink:0;");

        var row = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:8px;width:100%;min-width:0;" };
        row.Children.Add(pathBox);
        row.Children.Add(pickBtn);
        return row;
    }
}
