namespace MacExplorer.Services.Preview;

internal static class PdfContinuousLayout
{
    internal const double DefaultPageAspectRatio = 792.0 / 612.0;
    internal const double MaxPageWidth = 820;
    internal const double PageCornerRadius = 10;
    internal const double HorizontalPageMargin = 24;
    internal const double VerticalPageGap = 16;
    internal const double VerticalInset = 18;
    internal const double MinimumPageAspectRatio = 0.01;

    internal static double NormalizeAspectRatio(double aspectRatio)
        => double.IsFinite(aspectRatio) && aspectRatio > MinimumPageAspectRatio
            ? aspectRatio
            : DefaultPageAspectRatio;

    internal static double PageWidth(double viewportWidth)
        => Math.Clamp(viewportWidth - HorizontalPageMargin * 2, 1, MaxPageWidth);

    internal static double PageHeight(double viewportWidth, double aspectRatio)
        => PageWidth(viewportWidth) * NormalizeAspectRatio(aspectRatio);

    internal static double PageTop(IReadOnlyList<double> aspectRatios, double viewportWidth, int pageIndex)
    {
        var count = Math.Clamp(pageIndex, 0, aspectRatios.Count);
        var y = VerticalInset;
        for (var index = 0; index < count; index++)
            y += PageHeight(viewportWidth, aspectRatios[index]) + VerticalPageGap;
        return y;
    }

    internal static (int First, int LastExclusive) VisibleRange(
        IReadOnlyList<double> aspectRatios,
        double viewportWidth,
        double offsetY,
        double viewportHeight,
        int overscan = 0)
    {
        if (aspectRatios.Count == 0 || viewportWidth <= 0 || viewportHeight <= 0)
            return (0, 0);

        offsetY = double.IsFinite(offsetY) ? Math.Max(0, offsetY) : 0;
        var viewportBottom = offsetY + viewportHeight;
        var y = VerticalInset;
        var first = -1;
        var lastExclusive = 0;

        for (var index = 0; index < aspectRatios.Count; index++)
        {
            if (y > viewportBottom)
                break;

            var bottom = y + PageHeight(viewportWidth, aspectRatios[index]);
            if (bottom >= offsetY)
            {
                if (first < 0)
                    first = index;
                lastExclusive = index + 1;
            }
            y = bottom + VerticalPageGap;
        }

        if (first < 0)
            return (aspectRatios.Count - 1, aspectRatios.Count);

        overscan = Math.Clamp(overscan, 0, aspectRatios.Count);
        return (Math.Max(0, first - overscan), Math.Min(aspectRatios.Count, lastExclusive + overscan));
    }
}
