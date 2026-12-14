namespace MacExplorer.Services;

public static class FileThumbnailSizing
{
    internal const int DefaultGridLevel = 1;
    internal const int LargestGridLevel = 3;
    internal const int GalleryLevel = 4;
    internal const int MinGridSize = 32;
    internal const int DefaultGridSize = 56;
    internal const int MaxGridSize = 280;
    internal const int ZoomStep = 16;
    internal const int StripSize = 48;

    internal static int GetGridSize(int level) => level switch
    {
        0 => MinGridSize,
        2 => 96,
        LargestGridLevel => 128,
        _ => DefaultGridSize
    };

    internal static int NormalizeGridSize(int value)
        => value is >= 0 and <= LargestGridLevel
            ? GetGridSize(value)
            : Math.Clamp(value, MinGridSize, MaxGridSize);

    internal static int NearestGridLevel(int size) => size switch
    {
        <= 44 => 0,
        <= 76 => 1,
        <= 112 => 2,
        _ => LargestGridLevel
    };

    /// <summary>Physical pixels, rounded to cache-friendly buckets; no filesystem lookup.</summary>
    public static int GetPixelSize(double logicalSize, double renderScaling)
    {
        if (!double.IsFinite(logicalSize) || logicalSize <= 0) logicalSize = DefaultGridSize;
        if (!double.IsFinite(renderScaling) || renderScaling <= 0) renderScaling = 1;
        // Clamp before converting to int (including extreme/overflowing input).
        var physical = Math.Clamp(logicalSize * renderScaling, 32, 256);
        return (int)Math.Ceiling(physical / 32) * 32;
    }

    /// <summary>High-DPI thumbnail pixel bucket for cover-filled card grid and justified waterfall tiles.</summary>
    internal static int GetGridThumbnailPixelSize(double logicalSize, double renderScaling, bool isCardGrid)
    {
        if (!double.IsFinite(logicalSize) || logicalSize <= 0) logicalSize = DefaultGridSize;
        if (!double.IsFinite(renderScaling) || renderScaling <= 0) renderScaling = 1;
        // Cover-filled square cards and wide waterfall tiles stretch the shorter/wider axis;
        // request 1.6x along the longest edge (at least 256px on Retina) so thumbnails stay razor sharp.
        var factor = isCardGrid ? 1.6 : 1.0;
        var minCardPixels = isCardGrid ? (renderScaling >= 1.5 ? 256.0 : 160.0) : 32.0;
        var physical = Math.Clamp(Math.Max(minCardPixels, logicalSize * factor * renderScaling), 32, 640);
        if (physical <= 64) return 64;
        if (physical <= 96) return 96;
        if (physical <= 128) return 128;
        if (physical <= 192) return 192;
        if (physical <= 256) return 256;
        if (physical <= 384) return 384;
        return physical <= 512 ? 512 : 640;
    }
}
