using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Numerics;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Svg;
using AwAUI.UI;
using MacExplorer.Assets;
using MacExplorer.Styles;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Vector Fluent UI System Icon renderer backed by AwAUI.Svg and cached per (path, resolved color, size).
/// Uses fill-rule="evenodd" to match Avalonia Geometry.Parse winding semantics.
/// </summary>
public static class FluentIcon
{
    /// <summary>Unified disclosure chevron size (matches legacy FastFileList.cs 0.5x on 24x24 Fluent icons).</summary>
    public const float TreeChevronSize = 12f;
    public const string TreeChevronColorLightHex = "#94A0B0";
    public const string TreeChevronColorDarkHex = "#7C8494";
    public static readonly Color TreeChevronColorLight = Color.FromRgb(0x94, 0xA0, 0xB0);
    public static readonly Color TreeChevronColorDark = Color.FromRgb(0x7C, 0x84, 0x94);

    public static Color ResolveTreeChevronColor(bool isDark)
        => isDark ? TreeChevronColorDark : TreeChevronColorLight;

    public static string ResolveTreeChevronHex(bool isDark)
        => isDark ? TreeChevronColorDarkHex : TreeChevronColorLightHex;

    private static readonly ConcurrentDictionary<string, ImageSource> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, string> PathViewBoxCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, VectorPath> VectorPathCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Converts a 24x24 Fluent SVG path string into a cached GPU <see cref="VectorPath"/>.
    /// </summary>
    public static VectorPath GetVectorPath(string pathData)
        => VectorPathCache.GetOrAdd(pathData, static data =>
        {
            var pb = new PathBuilder();
            using var skPath = SKPath.ParseSvgPathData(data);
            if (skPath == null)
                return pb.ToPath();

            using var iterator = skPath.CreateIterator(forceClose: false);
            var pts = new SKPoint[4];
            SKPathVerb verb;
            while ((verb = iterator.Next(pts)) != SKPathVerb.Done)
            {
                switch (verb)
                {
                    case SKPathVerb.Move:
                        pb.MoveTo(new Point(pts[0].X, pts[0].Y));
                        break;
                    case SKPathVerb.Line:
                        pb.LineTo(new Point(pts[1].X, pts[1].Y));
                        break;
                    case SKPathVerb.Quad:
                        pb.QuadTo(new Point(pts[1].X, pts[1].Y), new Point(pts[2].X, pts[2].Y));
                        break;
                    case SKPathVerb.Conic:
                        var quads = SKPath.ConvertConicToQuads(pts[0], pts[1], pts[2], iterator.ConicWeight(), 2);
                        for (var i = 0; i + 4 < quads.Length; i += 4)
                            pb.QuadTo(new Point(quads[i + 1].X, quads[i + 1].Y), new Point(quads[i + 2].X, quads[i + 2].Y));
                        break;
                    case SKPathVerb.Cubic:
                        pb.CubicTo(
                            new Point(pts[1].X, pts[1].Y),
                            new Point(pts[2].X, pts[2].Y),
                            new Point(pts[3].X, pts[3].Y));
                        break;
                    case SKPathVerb.Close:
                        pb.Close();
                        break;
                }
            }
            return pb.ToPath();
        });

    /// <summary>
    /// Draws a crisp Retina-aware Fluent disclosure chevron directly onto a <see cref="DrawingContext"/>,
    /// centered at (<paramref name="centerX"/>, <paramref name="centerY"/>).
    /// </summary>
    public static void DrawChevron(
        DrawingContext dc,
        bool expanded,
        float centerX,
        float centerY,
        float size,
        Color color)
    {
        var path = GetVectorPath(expanded ? Icons.ChevronDown : Icons.ChevronRight);
        var scale = size / 24f;
        dc.Save();
        dc.Translate(centerX, centerY);
        var mat = Matrix3x2.CreateScale(scale);
        dc.Transform(in mat);
        dc.Translate(-12f, -12f);
        dc.FillPath(path, new Paint(color));
        dc.Restore();
    }

    public static Image Create(string pathData, float size = 16, string color = "currentColor", string? cssClass = null)
    {
        var fill = color == "currentColor" ? (ThemeStylesheet.IsDark ? "#B8BEC8" : "#4A505A") : color;
        var sizeStr = size.ToString("0.##", CultureInfo.InvariantCulture);
        var key = $"{sizeStr}|{fill}|{pathData}";
        var source = Cache.GetOrAdd(key, _ =>
        {
            var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{sizeStr}\" height=\"{sizeStr}\" viewBox=\"0 0 24 24\"><path d=\"{pathData}\" fill=\"{fill}\" fill-rule=\"evenodd\"/></svg>";
            return ImageSource.FromSvg(SvgDocument.Parse(svg));
        });

        var img = new Image
        {
            Source = source,
            Width = size,
            Height = size,
            Style = $"width:{sizeStr}px;height:{sizeStr}px;flex-shrink:0;"
        };
        if (!string.IsNullOrEmpty(cssClass))
            img.Class = cssClass;
        return img;
    }

    /// <summary>
    /// Mirrors Avalonia &lt;PathIcon Width="size" Height="size" Data="..."/&gt; (Stretch="Uniform" on
    /// the tight bounding box with small anti-alias padding).
    /// </summary>
    public static Image CreatePathIcon(string pathData, float size = 12, string color = "currentColor", string? cssClass = null)
    {
        var fill = color == "currentColor" ? (ThemeStylesheet.IsDark ? "#B8BEC8" : "#4A505A") : color;
        var sizeStr = size.ToString("0.##", CultureInfo.InvariantCulture);
        var key = $"pi|{sizeStr}|{fill}|{pathData}";
        var source = Cache.GetOrAdd(key, _ =>
        {
            var vb = PathViewBoxCache.GetOrAdd(pathData, static data =>
            {
                using var skPath = SKPath.ParseSvgPathData(data);
                if (skPath == null)
                    return "0 0 24 24";
                var bounds = skPath.TightBounds;
                if (bounds.IsEmpty)
                    return "0 0 24 24";
                var side = MathF.Max(MathF.Max(bounds.Width, bounds.Height), 0.1f) + 0.5f;
                var x = bounds.MidX - side * 0.5f;
                var y = bounds.MidY - side * 0.5f;
                return string.Create(
                    CultureInfo.InvariantCulture,
                    $"{x:0.###} {y:0.###} {side:0.###} {side:0.###}");
            });
            var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{sizeStr}\" height=\"{sizeStr}\" viewBox=\"{vb}\"><path d=\"{pathData}\" fill=\"{fill}\" fill-rule=\"evenodd\"/></svg>";
            return ImageSource.FromSvg(SvgDocument.Parse(svg));
        });

        var img = new Image
        {
            Source = source,
            Width = size,
            Height = size,
            Style = $"width:{sizeStr}px;height:{sizeStr}px;flex-shrink:0;"
        };
        if (!string.IsNullOrEmpty(cssClass))
            img.Class = cssClass;
        return img;
    }

    public static Image CreateTwoTone(
        string primaryPath,
        string accentPath,
        float size = 16,
        string? primaryColor = null,
        string? accentColor = null,
        string? cssClass = null)
    {
        var isDark = ThemeStylesheet.IsDark;
        var resolvedPrimary = string.IsNullOrEmpty(primaryColor) || primaryColor == "currentColor"
            ? (isDark ? "#B8BEC8" : "#4A505A")
            : primaryColor;
        var resolvedAccent = string.IsNullOrEmpty(accentColor) || accentColor == "currentColor"
            ? (isDark ? "#59DBFE" : "#0284C7")
            : accentColor;

        var sizeStr = size.ToString("0.##", CultureInfo.InvariantCulture);
        var key = $"2t|{sizeStr}|{resolvedPrimary}|{resolvedAccent}|{primaryPath}|{accentPath}";
        var source = Cache.GetOrAdd(key, _ =>
        {
            var svg = $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{sizeStr}\" height=\"{sizeStr}\" viewBox=\"0 0 24 24\"><path d=\"{primaryPath}\" fill=\"{resolvedPrimary}\" fill-rule=\"evenodd\"/><path d=\"{accentPath}\" fill=\"{resolvedAccent}\" fill-rule=\"evenodd\"/></svg>";
            return ImageSource.FromSvg(SvgDocument.Parse(svg));
        });

        var img = new Image
        {
            Source = source,
            Width = size,
            Height = size,
            Style = $"width:{sizeStr}px;height:{sizeStr}px;flex-shrink:0;"
        };
        if (!string.IsNullOrEmpty(cssClass))
            img.Class = cssClass;
        return img;
    }

    public static Image CreateMenuIcon(
        string primaryPath,
        string? accentPath = null,
        float twoToneSize = 16,
        float monoSize = 14,
        string? primaryColor = null,
        string? accentColor = null,
        string? cssClass = null)
    {
        if (!string.IsNullOrEmpty(accentPath))
            return CreateTwoTone(primaryPath, accentPath, twoToneSize, primaryColor, accentColor, cssClass);
        if (MenuTwoToneIcons.Paths.TryGetValue(primaryPath, out var pair))
            return CreateTwoTone(pair.Primary, pair.Accent, twoToneSize, primaryColor, accentColor, cssClass);
        return CreatePathIcon(primaryPath, monoSize, primaryColor ?? "currentColor", cssClass);
    }

    public static Image CreateColored(string pathData, string lightHex, string darkHex, bool isDark, float size = 16)
        => Create(pathData, size, isDark ? darkHex : lightHex);
}
