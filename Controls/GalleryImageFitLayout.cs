using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

public readonly record struct GalleryImagePixelSize(int Width, int Height)
{
    public bool IsValid => Width > 0 && Height > 0;
}

public readonly record struct GalleryImageFitResult(
    double DisplayWidth,
    double DisplayHeight,
    double BitmapWidth,
    double BitmapHeight,
    double Scale,
    double CornerRadius,
    int NormalizedRotation,
    bool IsZoomed);

/// <summary>
/// Pure geometry, metadata formatting, and header-only dimension probing for
/// <see cref="FileGalleryView"/> image staging, matching legacy
/// <c>Controls/GalleryImageCanvas.cs:74-90</c>, <c>Views/FileListView.Gallery.cs:864-873</c>,
/// and <c>Views/SuperPreviewView.Toolbar.cs:301-318</c>.
/// </summary>
internal static class GalleryImageFitLayout
{
    internal const double DefaultInnerMargin = 14.0;
    internal const double DefaultCornerRadius = 8.0;
    internal const int TinyImageEdgeThreshold = 64;
    internal const double TinyImageMaxScale = 4.0;
    internal const double ZoomMultiplier = 2.0;

    // Matches Views/FileGalleryView.axaml GalleryPreviewHost Margin="16,14,16,68".
    internal const float StagePaddingLeft = 16f;
    internal const float StagePaddingRight = 16f;
    internal const float StagePaddingTop = 14f;
    internal const float StagePaddingBottom = 68f;

    internal static int NormalizeRotation(int degrees)
    {
        var normalized = ((degrees % 360) + 360) % 360;
        return normalized switch
        {
            90 or 180 or 270 => normalized,
            _ => 0
        };
    }

    internal static GalleryImageFitResult? Calculate(
        int pixelWidth,
        int pixelHeight,
        double viewportWidth,
        double viewportHeight,
        int rotationDegrees = 0,
        bool zoomed = false,
        double innerMargin = DefaultInnerMargin,
        double cornerRadius = DefaultCornerRadius)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0)
            return null;
        if (!double.IsFinite(viewportWidth) || !double.IsFinite(viewportHeight)
            || viewportWidth <= 1.0 || viewportHeight <= 1.0)
            return null;

        var srcW = (double)pixelWidth;
        var srcH = (double)pixelHeight;
        var rot = NormalizeRotation(rotationDegrees);
        var swapped = rot is 90 or 270;
        var effW = swapped ? srcH : srcW;
        var effH = swapped ? srcW : srcH;

        double scale;
        if (zoomed)
        {
            scale = ZoomMultiplier * Math.Min(viewportWidth / effW, viewportHeight / effH);
        }
        else
        {
            var margin = Math.Max(0.0, double.IsFinite(innerMargin) ? innerMargin : DefaultInnerMargin);
            var availW = Math.Max(1.0, viewportWidth - margin * 2.0);
            var availH = Math.Max(1.0, viewportHeight - margin * 2.0);
            scale = Math.Min(availW / effW, availH / effH);
        }

        if (Math.Max(effW, effH) < TinyImageEdgeThreshold)
            scale = Math.Min(scale, TinyImageMaxScale);

        if (!double.IsFinite(scale) || scale <= 0.0)
            return null;

        var displayW = Math.Max(1.0, effW * scale);
        var displayH = Math.Max(1.0, effH * scale);
        var bitmapW = Math.Max(1.0, srcW * scale);
        var bitmapH = Math.Max(1.0, srcH * scale);
        var baseRadius = double.IsFinite(cornerRadius) ? cornerRadius : DefaultCornerRadius;
        var clampedRadius = Math.Clamp(baseRadius, 0.0, Math.Min(displayW, displayH) / 6.0);

        return new GalleryImageFitResult(
            DisplayWidth: displayW,
            DisplayHeight: displayH,
            BitmapWidth: bitmapW,
            BitmapHeight: bitmapH,
            Scale: scale,
            CornerRadius: clampedRadius,
            NormalizedRotation: rot,
            IsZoomed: zoomed);
    }

    internal static string BuildImageMetaText(
        GalleryImagePixelSize? pixelSize,
        string? formattedSize,
        int rotationDegrees,
        string? kindTextFallback,
        string? modifiedTextFallback = null)
    {
        var rot = NormalizeRotation(rotationDegrees);
        var parts = new List<string>(3);

        if (pixelSize is { IsValid: true } px)
        {
            parts.Add($"{px.Width} × {px.Height}");
            if (!string.IsNullOrWhiteSpace(formattedSize))
                parts.Add(formattedSize);
            if (rot != 0)
                parts.Add($"{rot}°");
            return string.Join(" · ", parts);
        }

        if (!string.IsNullOrWhiteSpace(kindTextFallback))
            parts.Add(kindTextFallback);
        if (!string.IsNullOrWhiteSpace(formattedSize))
            parts.Add(formattedSize);
        if (rot != 0)
            parts.Add($"{rot}°");
        if (parts.Count == 0 && !string.IsNullOrWhiteSpace(modifiedTextFallback))
            parts.Add(modifiedTextFallback);
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// Reads EXIF-oriented pixel dimensions from the encoded file header without decoding image pixels.
    /// Intended for background thread execution only.
    /// </summary>
    internal static GalleryImagePixelSize? TryReadHeaderPixelSize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 4096);
            if (stream.Length <= 0)
                return null;
            using var codec = SKCodec.Create(stream);
            if (codec == null || codec.EncodedFormat == SKEncodedImageFormat.Dng)
                return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0)
                return null;
            var swaps = codec.EncodedOrigin is SKEncodedOrigin.LeftTop
                or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom
                or SKEncodedOrigin.LeftBottom;
            var width = swaps ? info.Height : info.Width;
            var height = swaps ? info.Width : info.Height;
            return width > 0 && height > 0 ? new GalleryImagePixelSize(width, height) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    internal static string FormatPx(double value)
        => value.ToString("0.##", CultureInfo.InvariantCulture);
}
