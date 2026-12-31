using AwAUI.UI;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

public static class GlobalControls
{
    public static Div Button(
        string? label,
        Action onClick,
        string variant = "secondary",
        bool compact = false,
        string? iconPath = null,
        float iconSize = 15,
        string? title = null,
        bool isIconOnly = false,
        bool enabled = true,
        string? extraClass = null)
    {
        var cls = isIconOnly
            ? $"btn {variant} icon-btn"
            : compact
                ? $"btn {variant} compact"
                : $"btn {variant}";
        if (!string.IsNullOrWhiteSpace(extraClass))
            cls = $"{cls} {extraClass.Trim()}";
        if (!enabled)
            cls = $"{cls} disabled";
        var el = new Div
        {
            Class = cls,
            OnClick = enabled ? _ => onClick() : null
        };
        if (title != null) el.Attributes["title"] = title;
        var iconColor = variant == "primary" || variant == "title-update-button"
            ? "#FFFFFF"
            : (ThemeStylesheet.IsDark ? "#D1D5DB" : "#4B5563");
        if (!string.IsNullOrEmpty(iconPath))
            el.Children.Add(FluentIcon.Create(iconPath, iconSize, iconColor));
        if (!string.IsNullOrEmpty(label))
            el.Children.Add(new Span(label));
        return el;
    }

    public static Div CompactToggleSwitch(bool isOn, Action<bool> onToggle)
        => CompactToggleSwitch(isOn, onToggle, isEnabled: true, ariaLabel: null);

    public static Div CompactToggleSwitch(
        bool isOn,
        Action<bool> onToggle,
        bool isEnabled,
        string? ariaLabel = null,
        string? tooltip = null)
    {
        var host = new Div { Class = "toggle-switch-host" };
        host.Children.Add(new CompactSwitchView
        {
            IsChecked = isOn,
            IsEnabled = isEnabled,
            AriaLabel = ariaLabel,
            Tooltip = tooltip,
            OnToggle = onToggle
        });
        return host;
    }

    public static Div OuterShadowCard(
        ShadowPreset preset,
        float cornerRadius,
        Node body,
        string? hostStyle = null,
        int paintVersion = 0)
    {
        var host = new Div
        {
            Style = $"position:relative;overflow:visible;border-radius:{cornerRadius:0.#}px;display:flex;flex-direction:column;{hostStyle}"
        };
        host.Children.Add(body);
        host.Children.Add(OuterShadowSurface.CreateLayer(preset, cornerRadius, paintVersion, zIndex: 2));
        return host;
    }

    public static Div SettingsGroup(params Node[] rows)
    {
        var group = new Div
        {
            Class = "settings-group",
            Style = ThemeStylesheet.IsThemedBackdrop
                ? "position:relative;z-index:1;box-shadow:none;background:transparent;"
                : "position:relative;z-index:1;box-shadow:none;"
        };
        foreach (var r in rows) group.Children.Add(r);

        if (ThemeStylesheet.IsThemedBackdrop)
        {
            return new Div
            {
                Style = "position:relative;overflow:visible;border-radius:10px;display:flex;flex-direction:column;",
                Children =
                {
                    new AwBackdropGlassSurface
                    {
                        CornerRadius = 10f,
                        OuterShadow = ShadowPreset.SettingsSurface,
                        RimThickness = 0.5f,
                        Child = group
                    }
                }
            };
        }

        return OuterShadowCard(ShadowPreset.SettingsSurface, 10f, group);
    }

    public static Div SettingsRow(string title, Node control, string? subtitle = null)
    {
        var row = new Div { Class = "settings-row" };
        var left = new Div { Style = "display:flex;flex-direction:column;gap:2px;flex:1;min-width:0;" };
        left.Children.Add(new Span(title) { Style = "color:var(--text-primary);font-size:13px;" });
        if (!string.IsNullOrEmpty(subtitle))
            left.Children.Add(new Span(subtitle) { Style = "color:var(--text-muted);font-size:11px;" });
        row.Children.Add(left);
        row.Children.Add(control);
        return row;
    }

    public static Div InfoFieldRow(string label, string value, string? sourceBadge = null)
    {
        var row = new Div { Class = "info-field-row" };
        row.Children.Add(new Span(label) { Class = "info-field-label" });
        var right = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:6px;min-width:0;max-width:65%;" };
        right.Children.Add(new Span(value) { Class = "info-field-value" });
        if (!string.IsNullOrEmpty(sourceBadge))
            right.Children.Add(new Span(sourceBadge) { Class = "info-source-badge" });
        row.Children.Add(right);
        return row;
    }

    public static Div SegmentedBar<T>(
        IReadOnlyList<(T Value, string? Label, string? IconPath, string? Tooltip)> items,
        T activeValue,
        Action<T> onSelect,
        string containerClass = "view-mode-segmented")
    {
        var bar = new Div { Class = containerClass };
        foreach (var item in items)
        {
            var active = EqualityComparer<T>.Default.Equals(item.Value, activeValue);
            var btn = new Div
            {
                Class = active ? "segment-btn active" : "segment-btn",
                OnClick = _ => onSelect(item.Value)
            };
            if (item.Tooltip != null) btn.Attributes["title"] = item.Tooltip;
            var iconColor = active
                ? (ThemeStylesheet.IsDark ? "#F3F4F6" : "#111827")
                : (ThemeStylesheet.IsDark ? "#9CA3AF" : "#6B7280");
            if (!string.IsNullOrEmpty(item.IconPath))
                btn.Children.Add(FluentIcon.Create(item.IconPath, 15, iconColor));
            if (!string.IsNullOrEmpty(item.Label))
                btn.Children.Add(new Span(item.Label));
            bar.Children.Add(btn);
        }
        return bar;
    }

    public static bool IsPointInElement(Element? el, global::AwAUI.Point windowPoint)
    {
        if (el == null) return false;
        var r = el.GetBoundingClientRect();
        return r.Width > 0.5f && r.Height > 0.5f
            && windowPoint.X >= r.X && windowPoint.X <= r.X + r.Width
            && windowPoint.Y >= r.Y && windowPoint.Y <= r.Y + r.Height;
    }
}
