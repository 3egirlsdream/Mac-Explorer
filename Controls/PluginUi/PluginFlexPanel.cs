using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Lightweight native Avalonia Flexbox-style panel for A2UI v2.
/// Supports direction, wrap, justify-content, align-items, gap, flex-grow, flex-shrink, flex-basis, and align-self.
/// </summary>
public sealed class PluginFlexPanel : Panel
{
    public static readonly StyledProperty<Orientation> OrientationProperty =
        AvaloniaProperty.Register<PluginFlexPanel, Orientation>(nameof(Orientation), Orientation.Horizontal);
    public static readonly StyledProperty<bool> ReverseProperty =
        AvaloniaProperty.Register<PluginFlexPanel, bool>(nameof(Reverse));
    public static readonly StyledProperty<bool> WrapProperty =
        AvaloniaProperty.Register<PluginFlexPanel, bool>(nameof(Wrap));
    public static readonly StyledProperty<string> JustifyProperty =
        AvaloniaProperty.Register<PluginFlexPanel, string>(nameof(Justify), "start");
    public static readonly StyledProperty<string> AlignItemsProperty =
        AvaloniaProperty.Register<PluginFlexPanel, string>(nameof(AlignItems), "stretch");
    public static readonly StyledProperty<double> ColumnGapProperty =
        AvaloniaProperty.Register<PluginFlexPanel, double>(nameof(ColumnGap));
    public static readonly StyledProperty<double> RowGapProperty =
        AvaloniaProperty.Register<PluginFlexPanel, double>(nameof(RowGap));

    public static readonly AttachedProperty<double> FlexGrowProperty =
        AvaloniaProperty.RegisterAttached<PluginFlexPanel, Control, double>("FlexGrow", 0);
    public static readonly AttachedProperty<double> FlexShrinkProperty =
        AvaloniaProperty.RegisterAttached<PluginFlexPanel, Control, double>("FlexShrink", 1);
    public static readonly AttachedProperty<double> FlexBasisProperty =
        AvaloniaProperty.RegisterAttached<PluginFlexPanel, Control, double>("FlexBasis", double.NaN);
    public static readonly AttachedProperty<string?> AlignSelfProperty =
        AvaloniaProperty.RegisterAttached<PluginFlexPanel, Control, string?>("AlignSelf", null);

    static PluginFlexPanel()
    {
        AffectsMeasure<PluginFlexPanel>(
            OrientationProperty, ReverseProperty, WrapProperty,
            JustifyProperty, AlignItemsProperty, ColumnGapProperty, RowGapProperty);
        AffectsParentMeasure<PluginFlexPanel>(
            FlexGrowProperty, FlexShrinkProperty, FlexBasisProperty, AlignSelfProperty);
    }

    public Orientation Orientation { get => GetValue(OrientationProperty); set => SetValue(OrientationProperty, value); }
    public bool Reverse { get => GetValue(ReverseProperty); set => SetValue(ReverseProperty, value); }
    public bool Wrap { get => GetValue(WrapProperty); set => SetValue(WrapProperty, value); }
    public string Justify { get => GetValue(JustifyProperty); set => SetValue(JustifyProperty, value); }
    public string AlignItems { get => GetValue(AlignItemsProperty); set => SetValue(AlignItemsProperty, value); }
    public double ColumnGap { get => GetValue(ColumnGapProperty); set => SetValue(ColumnGapProperty, value); }
    public double RowGap { get => GetValue(RowGapProperty); set => SetValue(RowGapProperty, value); }

    public static double GetFlexGrow(Control c) => c.GetValue(FlexGrowProperty);
    public static void SetFlexGrow(Control c, double v) => c.SetValue(FlexGrowProperty, Math.Max(0, v));
    public static double GetFlexShrink(Control c) => c.GetValue(FlexShrinkProperty);
    public static void SetFlexShrink(Control c, double v) => c.SetValue(FlexShrinkProperty, Math.Max(0, v));
    public static double GetFlexBasis(Control c) => c.GetValue(FlexBasisProperty);
    public static void SetFlexBasis(Control c, double v) => c.SetValue(FlexBasisProperty, v);
    public static string? GetAlignSelf(Control c) => c.GetValue(AlignSelfProperty);
    public static void SetAlignSelf(Control c, string? v) => c.SetValue(AlignSelfProperty, v);

    private readonly record struct FlexItem(Control Control, double Main, double Cross, double Grow, double Shrink);
    private List<FlexItem> _naturalItems = [];
    private double _lastAvailCross = double.PositiveInfinity;

    protected override Size MeasureOverride(Size availableSize)
    {
        bool isRow = Orientation == Orientation.Horizontal;
        double mainGap = Math.Max(0, isRow ? ColumnGap : RowGap);
        double crossGap = Math.Max(0, isRow ? RowGap : ColumnGap);
        double availMain = isRow ? availableSize.Width : availableSize.Height;
        double availCross = isRow ? availableSize.Height : availableSize.Width;
        _lastAvailCross = availCross;

        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0)
        {
            _naturalItems = [];
            return default;
        }

        // Measure unconstrained along main axis so natural intrinsic widths/heights are captured without premature shrinking.
        var items = new List<FlexItem>(visible.Count);
        foreach (var child in visible)
        {
            double basis = GetFlexBasis(child);
            double grow = GetFlexGrow(child);
            double shrink = GetFlexShrink(child);
            var constraint = Wrap || (!double.IsFinite(availMain)) || grow == 0
                ? (isRow ? new Size(double.PositiveInfinity, availCross) : new Size(availCross, double.PositiveInfinity))
                : availableSize;
            child.Measure(constraint);
            var desired = child.DesiredSize;
            double main = double.IsFinite(basis) && basis >= 0 ? basis : (isRow ? desired.Width : desired.Height);
            double cross = isRow ? desired.Height : desired.Width;
            items.Add(new FlexItem(child, main, cross, grow, shrink));
        }

        _naturalItems = items;
        var lines = BuildLines(items, availMain, mainGap);
        double maxLineMain = 0;
        double totalCross = 0;
        foreach (var line in lines)
        {
            double lineMain = line.Sum(i => i.Main) + mainGap * Math.Max(0, line.Count - 1);
            double lineCross = line.Count > 0 ? line.Max(i => i.Cross) : 0;
            maxLineMain = Math.Max(maxLineMain, lineMain);
            totalCross += lineCross;
        }
        totalCross += crossGap * Math.Max(0, lines.Count - 1);

        // If finite main axis and non-wrapping, re-measure growing/shrinking children with resolved main size.
        if (!Wrap && double.IsFinite(availMain) && lines.Count == 1)
        {
            var line = lines[0];
            var resolved = ResolveMainSizes(line, availMain, mainGap);
            double reCross = 0;
            for (int i = 0; i < line.Count; i++)
            {
                if (line[i].Grow > 0 || Math.Abs(resolved[i] - line[i].Main) > 0.5)
                {
                    var childConstraint = isRow
                        ? new Size(Math.Max(0, resolved[i]), availCross)
                        : new Size(availCross, Math.Max(0, resolved[i]));
                    line[i].Control.Measure(childConstraint);
                }
                var ds = line[i].Control.DesiredSize;
                reCross = Math.Max(reCross, isRow ? ds.Height : ds.Width);
            }
            totalCross = reCross;
            maxLineMain = Math.Max(0, Math.Min(availMain, resolved.Sum() + mainGap * Math.Max(0, resolved.Length - 1)));
        }

        return isRow ? new Size(maxLineMain, totalCross) : new Size(totalCross, maxLineMain);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        bool isRow = Orientation == Orientation.Horizontal;
        double mainGap = Math.Max(0, isRow ? ColumnGap : RowGap);
        double crossGap = Math.Max(0, isRow ? RowGap : ColumnGap);
        double totalMain = isRow ? finalSize.Width : finalSize.Height;
        double totalCross = isRow ? finalSize.Height : finalSize.Width;

        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return finalSize;
        if (Reverse) visible.Reverse();

        // Use natural sizes captured in MeasureOverride so re-measuring never double-shrinks siblings.
        var naturalByControl = new Dictionary<Control, FlexItem>(_naturalItems.Count);
        foreach (var nat in _naturalItems) naturalByControl[nat.Control] = nat;

        var items = new List<FlexItem>(visible.Count);
        foreach (var child in visible)
        {
            if (naturalByControl.TryGetValue(child, out var cached))
            {
                items.Add(cached);
                continue;
            }
            double basis = GetFlexBasis(child);
            var ds = child.DesiredSize;
            double main = double.IsFinite(basis) && basis >= 0 ? basis : (isRow ? ds.Width : ds.Height);
            double cross = isRow ? ds.Height : ds.Width;
            items.Add(new FlexItem(child, main, cross, GetFlexGrow(child), GetFlexShrink(child)));
        }

        var lines = BuildLines(items, totalMain, mainGap);
        double crossCursor = 0;

        for (int lineIdx = 0; lineIdx < lines.Count; lineIdx++)
        {
            var line = lines[lineIdx];
            var sizes = ResolveMainSizes(line, totalMain, mainGap);
            // Re-measure any shrunk/grown children before reading their cross size for arrangement.
            if (!Wrap && lines.Count == 1)
            {
                for (int i = 0; i < line.Count; i++)
                {
                    if (line[i].Grow > 0 || Math.Abs(sizes[i] - line[i].Main) > 0.5)
                    {
                        var childConstraint = isRow
                            ? new Size(Math.Max(0, sizes[i]), double.IsFinite(_lastAvailCross) ? _lastAvailCross : totalCross)
                            : new Size(double.IsFinite(_lastAvailCross) ? _lastAvailCross : totalCross, Math.Max(0, sizes[i]));
                        line[i].Control.Measure(childConstraint);
                    }
                }
            }

            double lineCross = lines.Count == 1 && !Wrap
                ? totalCross
                : (line.Count > 0 ? line.Max(i => i.Cross) : 0);

            double usedMain = sizes.Sum() + mainGap * Math.Max(0, line.Count - 1);
            double freeMain = Math.Max(0, totalMain - usedMain);

            double mainCursor = 0;
            double stepGap = mainGap;
            switch ((Justify ?? "start").ToLowerInvariant())
            {
                case "center":
                    mainCursor = freeMain * 0.5;
                    break;
                case "end":
                    mainCursor = freeMain;
                    break;
                case "space-between":
                    if (line.Count > 1) stepGap = mainGap + freeMain / (line.Count - 1);
                    break;
                case "space-around":
                    if (line.Count > 0)
                    {
                        double extra = freeMain / line.Count;
                        mainCursor = extra * 0.5;
                        stepGap = mainGap + extra;
                    }
                    break;
                case "space-evenly":
                    if (line.Count > 0)
                    {
                        double extra = freeMain / (line.Count + 1);
                        mainCursor = extra;
                        stepGap = mainGap + extra;
                    }
                    break;
            }

            for (int i = 0; i < line.Count; i++)
            {
                var item = line[i];
                double childMain = Math.Max(0, sizes[i]);
                double measuredCross = isRow ? item.Control.DesiredSize.Height : item.Control.DesiredSize.Width;
                double effectiveCross = measuredCross > 0 ? measuredCross : item.Cross;
                var align = (GetAlignSelf(item.Control) ?? AlignItems ?? "stretch").ToLowerInvariant();
                double childCross = align == "stretch" ? lineCross : Math.Min(lineCross, effectiveCross);
                double childCrossOffset = align switch
                {
                    "center" => (lineCross - childCross) * 0.5,
                    "end" => lineCross - childCross,
                    _ => 0
                };

                var rect = isRow
                    ? new Rect(mainCursor, crossCursor + childCrossOffset, childMain, childCross)
                    : new Rect(crossCursor + childCrossOffset, mainCursor, childCross, childMain);
                item.Control.Arrange(rect);
                mainCursor += childMain + stepGap;
            }

            crossCursor += lineCross + crossGap;
        }

        return finalSize;
    }

    private List<List<FlexItem>> BuildLines(List<FlexItem> items, double availMain, double mainGap)
    {
        var lines = new List<List<FlexItem>>();
        if (!Wrap || !double.IsFinite(availMain))
        {
            lines.Add(items);
            return lines;
        }
        var current = new List<FlexItem>();
        double lineMain = 0;
        foreach (var item in items)
        {
            double next = current.Count == 0 ? item.Main : lineMain + mainGap + item.Main;
            if (current.Count > 0 && next > availMain + 0.5)
            {
                lines.Add(current);
                current = [];
                lineMain = 0;
                next = item.Main;
            }
            current.Add(item);
            lineMain = next;
        }
        if (current.Count > 0) lines.Add(current);
        return lines;
    }

    private static double[] ResolveMainSizes(List<FlexItem> line, double totalMain, double mainGap)
    {
        var sizes = line.Select(i => i.Main).ToArray();
        if (!double.IsFinite(totalMain) || line.Count == 0) return sizes;

        double baseUsed = sizes.Sum() + mainGap * Math.Max(0, line.Count - 1);
        double remaining = totalMain - baseUsed;

        if (remaining > 0.5)
        {
            double totalGrow = line.Sum(i => i.Grow);
            if (totalGrow > 0)
            {
                for (int i = 0; i < line.Count; i++)
                {
                    if (line[i].Grow > 0)
                        sizes[i] += remaining * (line[i].Grow / totalGrow);
                }
            }
        }
        else if (remaining < -0.5)
        {
            double deficit = -remaining;
            // First shrink flexible (grow > 0) items so trailing buttons/badges never collapse over labels.
            double growShrinkWeight = line.Where(i => i.Grow > 0 && i.Shrink > 0).Sum(i => Math.Max(0, i.Main * i.Shrink));
            if (growShrinkWeight > 0)
            {
                double taken = 0;
                for (int i = 0; i < line.Count; i++)
                {
                    if (line[i].Grow <= 0 || line[i].Shrink <= 0) continue;
                    double w = Math.Max(0, line[i].Main * line[i].Shrink);
                    double delta = Math.Min(sizes[i], deficit * (w / growShrinkWeight));
                    sizes[i] -= delta;
                    taken += delta;
                }
                deficit = Math.Max(0, deficit - taken);
            }
            if (deficit > 0.5)
            {
                double totalWeighted = 0;
                for (int i = 0; i < line.Count; i++)
                {
                    if (line[i].Shrink > 0)
                        totalWeighted += Math.Max(0, sizes[i] * line[i].Shrink);
                }
                if (totalWeighted > 0)
                {
                    for (int i = 0; i < line.Count; i++)
                    {
                        double w = line[i].Shrink > 0 ? Math.Max(0, sizes[i] * line[i].Shrink) : 0;
                        if (w > 0)
                            sizes[i] = Math.Max(0, sizes[i] - deficit * (w / totalWeighted));
                    }
                }
            }
        }
        return sizes;
    }
}
