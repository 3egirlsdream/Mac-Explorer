using System;
using System.Linq;
using AwAUI.UI;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// 1:1 AwAUI port of Views/PaneLayoutPopupView.axaml:
/// 12 workspace pane layouts in a 4x3 grid with exact slot/weight previews (52x34px),
/// native GPU PopupGlass (18px/24px blur, #66FFFFFF/#CC30302F, 0.5px rim),
/// and outer-only cleared-interior <see cref="OuterShadowSurface"/> shadow (no smeared corners).
/// </summary>
public sealed class PaneLayoutPopupView : global::AwAUI.UI.Component
{
    public const float PopupWidth = 340f;

    public PaneLayoutMode ActiveLayout { get; set; } = PaneLayoutMode.Single;
    public PaneLayout? ActiveFullLayout { get; set; }
    public Action<PaneLayoutMode>? OnSelectLayout { get; set; }
    public Action<PaneLayout>? OnSelectFullLayout { get; set; }
    public Func<global::AwAUI.Point, bool>? OnTrySwitchTrigger { get; set; }
    public Action? OnDismiss { get; set; }
    public float Top { get; set; } = 46f;
    public float Right { get; set; } = 12f;

    private PaneLayout? _hoveredLayout;
    private readonly Action<bool> _themeChanged;

    // Exact 12 layouts and localization keys matching Views/PaneLayoutPopupView.axaml & Languages/zh-CN.json
    private static readonly (PaneLayout Full, PaneLayoutMode Fallback, string LocKey, string FallbackLabel)[] Layouts =
    [
        (PaneLayout.Single, PaneLayoutMode.Single, "ui.044", "单窗格"),
        (PaneLayout.TwoColumns, PaneLayoutMode.SplitHorizontal, "ui.059", "左右双窗格"),
        (PaneLayout.TwoRows, PaneLayoutMode.SplitVertical, "ui.037", "上下双窗格"),
        (PaneLayout.ThreeColumns, PaneLayoutMode.ThreePanes, "ui.035", "三列"),
        (PaneLayout.ThreeRows, PaneLayoutMode.ThreePanes, "ui.036", "三行"),
        (PaneLayout.MainLeftTwoRowsRight, PaneLayoutMode.ThreePanes, "ui.056", "左一右二"),
        (PaneLayout.MainRightTwoRowsLeft, PaneLayoutMode.ThreePanes, "ui.058", "左二右一"),
        (PaneLayout.FourGrid, PaneLayoutMode.Quad, "ui.050", "四宫格"),
        (PaneLayout.FourColumns, PaneLayoutMode.Quad, "ui.049", "四列"),
        (PaneLayout.FourRows, PaneLayoutMode.Quad, "ui.051", "四行"),
        (PaneLayout.MainLeftThreeRowsRight, PaneLayoutMode.Quad, "ui.055", "左一右三"),
        (PaneLayout.MainRightThreeRowsLeft, PaneLayoutMode.Quad, "ui.057", "左三右一")
    ];

    internal Node BuildForTests() => Build();

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    public PaneLayoutPopupView()
    {
        _themeChanged = _ => Invalidate();
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is PaneLayoutPopupView;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not PaneLayoutPopupView o) return false;
        return ActiveLayout == o.ActiveLayout
            && ActiveFullLayout == o.ActiveFullLayout
            && MathF.Abs(Top - o.Top) < 0.01f
            && MathF.Abs(Right - o.Right) < 0.01f;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not PaneLayoutPopupView o) return;
        ActiveLayout = o.ActiveLayout;
        ActiveFullLayout = o.ActiveFullLayout;
        OnSelectLayout = o.OnSelectLayout;
        OnSelectFullLayout = o.OnSelectFullLayout;
        OnTrySwitchTrigger = o.OnTrySwitchTrigger;
        OnDismiss = o.OnDismiss;
        Top = o.Top;
        Right = o.Right;
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeChanged;
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeChanged;
        base.OnUnmount();
    }

    private PaneLayout ResolveActiveFullLayout()
        => WorkspacePaneGrid.ResolveLayout(ActiveFullLayout, ActiveLayout);

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var activeFull = ResolveActiveFullLayout();

        var backdrop = new Div
        {
            TabIndex = 0,
            Style = "position:fixed;inset:0;z-index:519;background:transparent;outline:none;",
            OnClick = e =>
            {
                if (e.Button == global::AwAUI.Platform.PointerButtons.Right) return;
                if (OnTrySwitchTrigger?.Invoke(e.Position) == true)
                    return;
                OnDismiss?.Invoke();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.StopPropagation();
                    OnDismiss?.Invoke();
                }
            }
        };

        var inner = new Div
        {
            Style = "width:320px;display:flex;flex-direction:column;gap:8px;",
            OnClick = e => e.StopPropagation()
        };

        // Header matching Views/PaneLayoutPopupView.axaml ui.071 ("窗格布局")
        inner.Children.Add(new Span(Loc("ui.071", "窗格布局"))
        {
            Style = "margin:2px 0 0 5px;font-size:12px;font-weight:600;color:var(--text-primary);"
        });

        // 4x3 UniformGrid matching Views/PaneLayoutPopupView.axaml & Button.layout-choice
        var grid = new Div
        {
            Style = "display:grid;grid-template-columns:repeat(4, minmax(0, 1fr));gap:0;"
        };

        foreach (var (full, fallback, locKey, fallbackLabel) in Layouts)
        {
            var currentFull = full;
            var currentFallback = fallback;
            var label = Loc(locKey, fallbackLabel);
            var isSelected = activeFull == currentFull;
            var isHovered = _hoveredLayout == currentFull;

            var bg = isSelected
                ? (isHovered ? "var(--interaction-selected-hover)" : "var(--interaction-selected)")
                : (isHovered ? "var(--interaction-hover)" : "transparent");
            var border = isSelected ? "1px solid var(--accent)" : "1px solid transparent";
            var labelColor = isSelected ? "var(--accent)" : "var(--text-secondary)";

            var btn = new Div
            {
                Key = $"layout-choice:{currentFull}",
                Class = isSelected ? "layout-choice selected" : "layout-choice",
                Style = $"height:64px;margin:2px;padding:5px 4px;border-radius:7px;border:{border};background:{bg};display:flex;flex-direction:column;align-items:center;justify-content:center;gap:5px;cursor:pointer;transition:background-color 110ms ease;",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    if (OnSelectFullLayout != null)
                        OnSelectFullLayout.Invoke(currentFull);
                    else
                        OnSelectLayout?.Invoke(currentFallback);
                    OnDismiss?.Invoke();
                },
                OnPointerEnter = _ =>
                {
                    if (_hoveredLayout != currentFull)
                    {
                        _hoveredLayout = currentFull;
                        Invalidate();
                    }
                },
                OnPointerLeave = _ =>
                {
                    if (_hoveredLayout == currentFull)
                    {
                        _hoveredLayout = null;
                        Invalidate();
                    }
                }
            };
            btn.Attributes["title"] = label;
            btn.Attributes["data-pane-layout"] = currentFull.ToString();
            btn.Attributes["data-selected"] = isSelected ? "true" : "false";
            btn.Children.Add(CreatePreviewIcon(currentFull, isSelected, dark, width: 52, height: 34));
            btn.Children.Add(new Span(label)
            {
                Style = $"font-size:11px;font-weight:{(isSelected ? "500" : "400")};color:{labelColor};white-space:nowrap;"
            });
            grid.Children.Add(btn);
        }

        inner.Children.Add(grid);

        // Omit opacity/transform entrance animation so DrawBackdrop samples the live main target on frame 1.
        var popupHost = new Div
        {
            Style = $"position:fixed;top:{Top:0.#}px;right:{Right:0.#}px;width:{PopupWidth:0.#}px;overflow:visible;z-index:520;",
            OnClick = e => e.StopPropagation(),
            Children =
            {
                new AwBackdropGlassSurface
                {
                    CornerRadius = 12f,
                    IsPopupGlass = true,
                    ForceLiveBlur = true,
                    OuterShadow = ShadowPreset.PopupGlass,
                    RimThickness = 0.5f,
                    ContentStyle = "padding:10px;",
                    Child = inner
                }
            }
        };

        backdrop.Children.Add(popupHost);
        return backdrop;
    }

    /// <summary>
    /// Renders an exact miniature pane layout preview matching Controls/PaneLayoutIcon.cs
    /// using <see cref="MainWindowViewModel.GetPaneLayoutDefinition"/> and ThemeTokens brushes.
    /// </summary>
    public static Node CreatePreviewIcon(
        PaneLayout layout,
        bool isSelected,
        bool isDark,
        float width = 52f,
        float height = 34f)
    {
        var fill = isSelected ? "var(--pane-preview-selected-fill)" : "var(--pane-preview-fill)";
        var border = isSelected ? "var(--pane-preview-selected-border)" : "var(--pane-preview-border)";
        var def = MainWindowViewModel.GetPaneLayoutDefinition(layout);

        var areaW = Math.Max(2f, width - 2f);
        var areaH = Math.Max(2f, height - 2f);
        var gap = MathF.Min(2f, MathF.Min(areaW / def.Columns, areaH / def.Rows) / 3f);
        var totalColWeight = def.ColumnWeights?.Sum() ?? def.Columns;
        var totalRowWeight = def.RowWeights?.Sum() ?? def.Rows;
        var unitW = (areaW - gap * (def.Columns - 1)) / (float)totalColWeight;
        var unitH = (areaH - gap * (def.Rows - 1)) / (float)totalRowWeight;

        var host = new Div
        {
            Style = $"position:relative;width:{width:0.#}px;height:{height:0.#}px;flex-shrink:0;"
        };

        foreach (var slot in def.Slots)
        {
            var preCols = def.ColumnWeights?.Take(slot.Column).Sum() ?? slot.Column;
            var preRows = def.RowWeights?.Take(slot.Row).Sum() ?? slot.Row;
            var colW = def.ColumnWeights?.Skip(slot.Column).Take(slot.ColumnSpan).Sum() ?? slot.ColumnSpan;
            var rowH = def.RowWeights?.Skip(slot.Row).Take(slot.RowSpan).Sum() ?? slot.RowSpan;

            var x = 1f + (float)preCols * unitW + slot.Column * gap;
            var y = 1f + (float)preRows * unitH + slot.Row * gap;
            var w = (float)colW * unitW + (slot.ColumnSpan - 1) * gap;
            var h = (float)rowH * unitH + (slot.RowSpan - 1) * gap;

            host.Children.Add(new Div
            {
                Style = $"position:absolute;left:{x:0.##}px;top:{y:0.##}px;width:{w:0.##}px;height:{h:0.##}px;border-radius:1.5px;background:{fill};border:0.75px solid {border};box-sizing:border-box;"
            });
        }

        _ = isDark;
        return host;
    }

    public static Node CreatePreviewIcon(
        PaneLayoutMode layout,
        bool isSelected,
        bool isDark,
        float width = 38f,
        float height = 24f)
    {
        var full = layout switch
        {
            PaneLayoutMode.Single => PaneLayout.Single,
            PaneLayoutMode.SplitHorizontal => PaneLayout.TwoColumns,
            PaneLayoutMode.SplitVertical => PaneLayout.TwoRows,
            PaneLayoutMode.ThreePanes => PaneLayout.MainLeftTwoRowsRight,
            PaneLayoutMode.Quad => PaneLayout.FourGrid,
            _ => PaneLayout.Single
        };
        return CreatePreviewIcon(full, isSelected, isDark, width, height);
    }
}
