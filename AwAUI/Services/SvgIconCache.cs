using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Models;
using SkiaSharp;
using Svg.Skia;

namespace MacExplorer.Services.Impl;

/// <summary>
/// AwAUI SVG-to-Bitmap cache reusing FileIconRenderer, FolderArtwork, and macOS native folder icons.
/// </summary>
public static partial class SvgIconCache
{
    [GeneratedRegex(@"\s*dominant-baseline=""central""\s*")]
    private static partial Regex DominantBaselineCentralRegex();

    [GeneratedRegex(@"<text\b")]
    private static partial Regex TextTagRegex();
    private static readonly WeakBitmapCache Cache = new(8L * 1024 * 1024);
    private static int _folderStyle = (int)FolderPhotoCoverStyles.DefaultForPlatform;
    internal static FolderPhotoCoverStyle FolderStyle => (FolderPhotoCoverStyle)Volatile.Read(ref _folderStyle);
    internal static event Action? FolderStyleChanged;

    internal static void SetFolderStyle(FolderPhotoCoverStyle style)
    {
        if (Interlocked.Exchange(ref _folderStyle, (int)style) != (int)style)
            FolderStyleChanged?.Invoke();
    }

    public static void Clear() => Cache.Clear();

    public static Bitmap GetFileIcon(string iconKey, string? extension, int size)
    {
        var ext = FileIconRenderer.GetBadgeExtension(iconKey, extension);
        var key = $"file:{iconKey}:{ext}:{size}";
        return Cache.GetOrAdd(key, _ => RenderFileIcon(iconKey, ext, size));
    }

    public static Bitmap GetFolderIcon(int size) => GetFolderIcon(size, FolderStyle);

    public static Bitmap GetFolderIcon(int size, FolderPhotoCoverStyle style)
    {
        var key = $"folder:{style}:{size}";
        return Cache.GetOrAdd(key, _ => RenderFolderIcon(size, style));
    }

    public static Bitmap GetAiIcon(string iconKey, int size)
    {
        var key = $"ai:{iconKey}:{size}";
        return Cache.GetOrAdd(key, _ => RenderAiIcon(iconKey, size));
    }

    internal static byte[] RenderFileIconPng(string iconKey, string? extension, int size)
        => RenderSvgToPng(FileIconRenderer.Render(iconKey, FileIconRenderer.GetBadgeExtension(iconKey, extension), size), size);

    private static Bitmap RenderFileIcon(string iconKey, string extension, int size)
        => RenderSvgToBitmap(FileIconRenderer.Render(iconKey, extension, size), size);

    private static Bitmap RenderFolderIcon(int size, FolderPhotoCoverStyle style)
    {
        using var stream = new MemoryStream(RenderFolderPng(size, style));
        return new Bitmap(stream);
    }

    internal static byte[] RenderFolderPng(int size, FolderPhotoCoverStyle style)
        => FolderPhotoCoverStyles.IsPortfolio(style)
            ? Controls.FrostedFolderControl.RenderIconPng(size, theme: FolderPhotoCoverStyles.ToFrostedTheme(style))
            : FolderArtwork.ReadIcon(size, style) ?? RenderFolderPng(size);

    internal static byte[] RenderFolderPng(int size)
    {
        var finderIcon = TryRenderFinderFolderIcon(size);
        if (finderIcon != null)
            return finderIcon;
        var svg = $"<svg width=\"{size}\" height=\"{size}\" viewBox=\"0 0 24 24\" xmlns=\"http://www.w3.org/2000/svg\"><path d=\"{AppIcons.Folder}\" fill=\"#39BCEB\"/></svg>";
        return RenderSvgToPng(svg, size);
    }

    private static byte[]? TryRenderFinderFolderIcon(int size)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        try
        {
            var pointer = me_finder_folder_icon(size);
            if (pointer == IntPtr.Zero) return null;
            try
            {
                var png = Marshal.PtrToStringUTF8(pointer)!;
                return Convert.FromBase64String(png);
            }
            finally { me_free_folder_icon(pointer); }
        }
        catch { return null; }
    }

    [DllImport("libMacExplorerNativeDrag.dylib", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr me_finder_folder_icon(int size);

    [DllImport("libMacExplorerNativeDrag.dylib", CallingConvention = CallingConvention.Cdecl)]
    private static extern void me_free_folder_icon(IntPtr ptr);

    private static Bitmap RenderAiIcon(string iconKey, int size)
        => RenderSvgToBitmap(FileIconRenderer.RenderAiIcon(iconKey, size), size);

    private static string NormalizeSvgForSkia(string svg)
    {
        // Match Services/Impl/SvgIconCache.cs: Svg.Skia ignores dominant-baseline="central",
        // so drop the attribute and nudge text down with dy="0.30em".
        svg = DominantBaselineCentralRegex().Replace(svg, " ");
        return TextTagRegex().Replace(svg, "<text dy=\"0.30em\"");
    }

    public static Bitmap RenderSvgToBitmap(string svg, int size)
    {
        using var skSvg = new SKSvg();
        skSvg.FromSvg(NormalizeSvgForSkia(svg));
        var picture = skSvg.Picture;
        var px = Math.Max(1, size);
        using var surface = SKSurface.Create(new SKImageInfo(px, px, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (picture != null && picture.CullRect.Width > 0 && picture.CullRect.Height > 0)
        {
            var sx = px / picture.CullRect.Width;
            var sy = px / picture.CullRect.Height;
            var s = Math.Min(sx, sy);
            canvas.Scale(s, s);
            canvas.DrawPicture(picture);
        }
        canvas.Flush();
        using var image = surface.Snapshot();
        using var bitmap = SKBitmap.FromImage(image);
        return Bitmap.FromSkBitmap(bitmap);
    }

    public static byte[] RenderSvgToPng(string svg, int size)
    {
        using var skSvg = new SKSvg();
        skSvg.FromSvg(NormalizeSvgForSkia(svg));
        var picture = skSvg.Picture;
        var px = Math.Max(1, size);
        using var surface = SKSurface.Create(new SKImageInfo(px, px, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        if (picture != null && picture.CullRect.Width > 0 && picture.CullRect.Height > 0)
        {
            var s = Math.Min(px / picture.CullRect.Width, px / picture.CullRect.Height);
            canvas.Scale(s, s);
            canvas.DrawPicture(picture);
        }
        canvas.Flush();
        using var image = surface.Snapshot();
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }
}
