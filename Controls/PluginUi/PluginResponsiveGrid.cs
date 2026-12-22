using Avalonia;
using Avalonia.Controls;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Responsive equal-column grid panel that adapts column count dynamically to available width.
/// Ideal for image galleries, watermark template pickers, and card walls.
/// </summary>
public sealed class PluginResponsiveGrid : Panel
{
    public static readonly StyledProperty<double> MinItemWidthProperty =
        AvaloniaProperty.Register<PluginResponsiveGrid, double>(nameof(MinItemWidth), 180);
    public static readonly StyledProperty<int> MinColumnsProperty =
        AvaloniaProperty.Register<PluginResponsiveGrid, int>(nameof(MinColumns), 1);
    public static readonly StyledProperty<int> MaxColumnsProperty =
        AvaloniaProperty.Register<PluginResponsiveGrid, int>(nameof(MaxColumns), 8);
    public static readonly StyledProperty<int> FixedColumnsProperty =
        AvaloniaProperty.Register<PluginResponsiveGrid, int>(nameof(FixedColumns), 0);
    public static readonly StyledProperty<double> ColumnGapProperty =
        AvaloniaProperty.Register<PluginResponsiveGrid, double>(nameof(ColumnGap), 10);
    public static readonly StyledProperty<double> RowGapProperty =
        AvaloniaProperty.Register<PluginResponsiveGrid, double>(nameof(RowGap), 10);
    public static readonly StyledProperty<double> ItemAspectRatioProperty =
        AvaloniaProperty.Register<PluginResponsiveGrid, double>(nameof(ItemAspectRatio), 0);

    static PluginResponsiveGrid()
    {
        AffectsMeasure<PluginResponsiveGrid>(
            MinItemWidthProperty, MinColumnsProperty, MaxColumnsProperty,
            FixedColumnsProperty, ColumnGapProperty, RowGapProperty, ItemAspectRatioProperty);
    }

    public double MinItemWidth { get => GetValue(MinItemWidthProperty); set => SetValue(MinItemWidthProperty, value); }
    public int MinColumns { get => GetValue(MinColumnsProperty); set => SetValue(MinColumnsProperty, value); }
    public int MaxColumns { get => GetValue(MaxColumnsProperty); set => SetValue(MaxColumnsProperty, value); }
    public int FixedColumns { get => GetValue(FixedColumnsProperty); set => SetValue(FixedColumnsProperty, value); }
    public double ColumnGap { get => GetValue(ColumnGapProperty); set => SetValue(ColumnGapProperty, value); }
    public double RowGap { get => GetValue(RowGapProperty); set => SetValue(RowGapProperty, value); }
    public double ItemAspectRatio { get => GetValue(ItemAspectRatioProperty); set => SetValue(ItemAspectRatioProperty, value); }

    public int ComputeColumns(double availableWidth)
    {
        if (FixedColumns > 0) return Math.Clamp(FixedColumns, 1, 24);
        int min = Math.Max(1, MinColumns);
        int max = Math.Max(min, MaxColumns);
        if (!double.IsFinite(availableWidth) || availableWidth <= 0) return min;
        double minW = Math.Max(40, MinItemWidth);
        double gap = Math.Max(0, ColumnGap);
        int cols = (int)Math.Floor((availableWidth + gap) / (minW + gap));
        return Math.Clamp(cols, min, max);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return default;

        double colGap = Math.Max(0, ColumnGap);
        double rowGap = Math.Max(0, RowGap);
        int cols = ComputeColumns(availableSize.Width);
        double itemW = double.IsFinite(availableSize.Width)
            ? Math.Max(0, (availableSize.Width - colGap * (cols - 1)) / cols)
            : Math.Max(40, MinItemWidth);
        double fixedH = ItemAspectRatio > 0 ? itemW / ItemAspectRatio : double.PositiveInfinity;

        double totalH = 0;
        for (int i = 0; i < visible.Count; i += cols)
        {
            double rowH = 0;
            int end = Math.Min(visible.Count, i + cols);
            for (int j = i; j < end; j++)
            {
                visible[j].Measure(new Size(itemW, fixedH));
                rowH = Math.Max(rowH, double.IsFinite(fixedH) ? fixedH : visible[j].DesiredSize.Height);
            }
            if (i > 0) totalH += rowGap;
            totalH += rowH;
        }

        double totalW = double.IsFinite(availableSize.Width)
            ? availableSize.Width
            : itemW * cols + colGap * (cols - 1);
        return new Size(totalW, totalH);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var visible = Children.Where(c => c.IsVisible).ToList();
        if (visible.Count == 0) return finalSize;

        double colGap = Math.Max(0, ColumnGap);
        double rowGap = Math.Max(0, RowGap);
        int cols = ComputeColumns(finalSize.Width);
        double itemW = Math.Max(0, (finalSize.Width - colGap * (cols - 1)) / cols);
        double fixedH = ItemAspectRatio > 0 ? itemW / ItemAspectRatio : 0;

        double y = 0;
        for (int i = 0; i < visible.Count; i += cols)
        {
            double rowH = fixedH;
            int end = Math.Min(visible.Count, i + cols);
            if (rowH <= 0)
            {
                for (int j = i; j < end; j++)
                    rowH = Math.Max(rowH, visible[j].DesiredSize.Height);
            }
            for (int j = i; j < end; j++)
            {
                int col = j - i;
                visible[j].Arrange(new Rect(col * (itemW + colGap), y, itemW, rowH));
            }
            y += rowH + rowGap;
        }
        return finalSize;
    }
}
