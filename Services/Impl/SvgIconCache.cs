using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using Avalonia.Media.Imaging;
using MacExplorer.Models;
using SkiaSharp;
using Svg.Skia;

namespace MacExplorer.Services.Impl;

/// <summary>
/// In-memory SVG-to-Bitmap cache for file/folder/AI icons.
/// Generates SVG strings via the existing FileIconRenderer (shared with the MAUI project),
/// renders them to Avalonia Bitmaps using Skia, and caches the results.
/// SVG rendering is in memory; macOS folder artwork is loaded once per cached size.
/// </summary>
public static class SvgIconCache
{
    private static readonly WeakBitmapCache Cache = new(8L * 1024 * 1024);
    private static int _folderStyle = (int)FolderPhotoCoverStyles.DefaultForPlatform;
    internal static FolderPhotoCoverStyle FolderStyle => (FolderPhotoCoverStyle)Volatile.Read(ref _folderStyle);
    internal static event Action? FolderStyleChanged;

    internal static void SetFolderStyle(FolderPhotoCoverStyle style)
    {
        if (Interlocked.Exchange(ref _folderStyle, (int)style) != (int)style)
            FolderStyleChanged?.Invoke();
    }

    /// <summary>Clear all cached bitmaps (e.g. on theme change).</summary>
    public static void Clear() => Cache.Clear();

    /// <summary>Get or render a file icon for the given icon-key and extension.</summary>
    public static Bitmap GetFileIcon(string iconKey, string? extension, int size)
    {
        var ext = FileIconRenderer.GetBadgeExtension(iconKey, extension);
        var key = $"file:{iconKey}:{ext}:{size}";
        return Cache.GetOrAdd(key, _ => RenderFileIcon(iconKey, ext, size));
    }

    /// <summary>Get or render a folder icon at the given size.</summary>
    public static Bitmap GetFolderIcon(int size) => GetFolderIcon(size, FolderStyle);

    public static Bitmap GetFolderIcon(int size, FolderPhotoCoverStyle style)
    {
        var key = $"folder:{style}:{size}";
        return Cache.GetOrAdd(key, _ => RenderFolderIcon(size, style));
    }

    /// <summary>Get or render an AI virtual-folder icon.</summary>
    public static Bitmap GetAiIcon(string iconKey, int size)
    {
        var key = $"ai:{iconKey}:{size}";
        return Cache.GetOrAdd(key, _ => RenderAiIcon(iconKey, size));
    }

    // ── internal render helpers ──

    internal static byte[] RenderFileIconPng(string iconKey, string? extension, int size)
        => RenderSvgToPng(FileIconRenderer.Render(iconKey, FileIconRenderer.GetBadgeExtension(iconKey, extension), size), size);

    private static Bitmap RenderFileIcon(string iconKey, string extension, int size)
    {
        var svg = FileIconRenderer.Render(iconKey, extension, size);
        return RenderSvgToBitmap(svg, size);
    }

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

#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            var winFolder = Platforms.Windows.Native.WindowsShellNative.TryExtractStockFolderIconPng(size);
            if (winFolder != null)
                return winFolder;

            var winSvg = $"<svg width=\"{size}\" height=\"{size}\" viewBox=\"0 0 24 24\" xmlns=\"http://www.w3.org/2000/svg\"><path d=\"{Icons.Folder}\" fill=\"#F6C343\"/></svg>";
            return RenderSvgToPng(winSvg, size);
        }
#endif

        // Non-macOS or unavailable native helper: reuse the shared Fluent folder outline.
        var svg = $"<svg width=\"{size}\" height=\"{size}\" viewBox=\"0 0 24 24\" xmlns=\"http://www.w3.org/2000/svg\"><path d=\"{Icons.Folder}\" fill=\"#39BCEB\"/></svg>";
        return RenderSvgToPng(svg, size);
    }

    private static byte[]? TryRenderFinderFolderIcon(int size)
    {
        if (!OperatingSystem.IsMacOS())
            return null;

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
        catch
        {
            return null;
        }
    }

    [DllImport("libMacExplorerNativeDrag.dylib")]
    private static extern IntPtr me_finder_folder_icon(int size);

    [DllImport("libMacExplorerNativeDrag.dylib")]
    private static extern void me_free_folder_icon(IntPtr value);

    private static Bitmap RenderAiIcon(string iconKey, int size)
    {
        var svg = FileIconRenderer.RenderAiIcon(iconKey, size);
        return RenderSvgToBitmap(svg, size);
    }

    private static Bitmap RenderSvgToBitmap(string svg, int size)
    {
        using var stream = new MemoryStream(RenderSvgToPng(svg, size));
        return new Bitmap(stream);
    }

    private static byte[] RenderSvgToPng(string svg, int size)
    {
        // Svg.Skia does not implement dominant-baseline="central" and falls
        // back to baseline alignment.  When y was authored for central
        // alignment, baseline places the text slightly *above* the intended
        // position (characters grow upward from the baseline).  We compensate
        // by removing the attribute and using a small positive dy to gently
        // nudge the text back down.
        svg = Regex.Replace(svg, @"\s*dominant-baseline=""central""\s*", " ");
        svg = Regex.Replace(svg, @"<text\b", "<text dy=\"0.30em\"");

        using var svgImage = new SKSvg();
        using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(svg));
        svgImage.Load(stream);

        if (svgImage.Picture is null)
            return CreateEmptyBitmap(size);

        var scale = size / svgImage.Picture.CullRect.Width;
        var width = (int)(svgImage.Picture.CullRect.Width * scale);
        var height = (int)(svgImage.Picture.CullRect.Height * scale);

        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(scale, scale);
        canvas.DrawPicture(svgImage.Picture);
        canvas.Flush();

        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] CreateEmptyBitmap(int size)
    {
        using var bmp = new SKBitmap(size, size);
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
