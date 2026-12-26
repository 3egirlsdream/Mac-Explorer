using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace MacExplorer.Controls;

/// <summary>Shared, centered edge separation for file thumbnails.</summary>
internal static class ThumbnailAppearance
{
    private static readonly ImmutablePen ScrollEdgeLight = new(new ImmutableSolidColorBrush(Color.FromArgb(36, 0, 0, 0)), 1);
    private static readonly ImmutablePen ScrollEdgeDark = new(new ImmutableSolidColorBrush(Color.FromArgb(88, 0, 0, 0)), 1);

    public static void DrawShadow(DrawingContext context, Rect bounds, BoxShadows shadow)
        => context.DrawRectangle(null, null, new RoundedRect(bounds, 0), shadow);

    /// <summary>Lightweight 1px hairline used during active scrolling to avoid per-thumbnail blur passes.</summary>
    public static void DrawScrollingEdge(DrawingContext context, Rect bounds, bool isDark)
        => context.DrawRectangle(null, isDark ? ScrollEdgeDark : ScrollEdgeLight, bounds);
}
