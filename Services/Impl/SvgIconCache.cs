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
    private enum IconKind : byte { File, Folder, Ai }
    private readonly record struct IconCacheKey(IconKind Kind, string Key, string Extension, int Size, FolderPhotoCoverStyle Style);

    private sealed class StrongIconCache : IIdleMemoryCache, IMemoryDiagnosticSource
    {
        private sealed class CacheEntry(IconCacheKey key, Bitmap bitmap, long bytes)
        {
            public readonly IconCacheKey Key = key;
            public readonly Bitmap Bitmap = bitmap;
            public readonly long Bytes = bytes;
            public DateTime LastUsed = DateTime.UtcNow;
            public long LastTouchTick = Environment.TickCount64;
        }

        private readonly long _maxBytes;
        private readonly int _maxEntries;
        private readonly Dictionary<IconCacheKey, LinkedListNode<CacheEntry>> _entries = new();
        private readonly LinkedList<CacheEntry> _lru = new();
        private readonly object _sync = new();
        private long _bytes;
        private bool _registered;

        public StrongIconCache(long maxBytes, int maxEntries)
        {
            _maxBytes = maxBytes;
            _maxEntries = maxEntries;
        }

        public MemoryDiagnosticState GetMemoryState()
        {
            if (!Monitor.TryEnter(_sync)) return new("svg-icons", 0, Skipped: 1);
            try { return new("svg-icons", _entries.Count, _bytes); }
            finally { Monitor.Exit(_sync); }
        }

        public bool TryGet(IconCacheKey key, out Bitmap bitmap)
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    var tick = Environment.TickCount64;
                    if (unchecked(tick - existing.Value.LastTouchTick) >= 1000)
                    {
                        existing.Value.LastTouchTick = tick;
                        existing.Value.LastUsed = DateTime.UtcNow;
                        if (!ReferenceEquals(_lru.First, existing))
                        {
                            _lru.Remove(existing);
                            _lru.AddFirst(existing);
                        }
                    }
                    bitmap = existing.Value.Bitmap;
                    return true;
                }
            }
            bitmap = null!;
            return false;
        }

        public Bitmap GetOrAdd(IconCacheKey key, Func<IconCacheKey, Bitmap> factory)
        {
            lock (_sync)
            {
                if (_entries.TryGetValue(key, out var existing))
                {
                    var tick = Environment.TickCount64;
                    if (unchecked(tick - existing.Value.LastTouchTick) >= 1000)
                    {
                        existing.Value.LastTouchTick = tick;
                        existing.Value.LastUsed = DateTime.UtcNow;
                        if (!ReferenceEquals(_lru.First, existing))
                        {
                            _lru.Remove(existing);
                            _lru.AddFirst(existing);
                        }
                    }
                    return existing.Value.Bitmap;
                }
            }

            // Render outside lock so concurrent icon loads don't block cache reads.
            var created = factory(key);
            var bytes = Math.Max(1L, (long)created.PixelSize.Width * created.PixelSize.Height * 4L + 64L);
            lock (_sync)
            {
                if (!_registered)
                {
                    MemoryCacheMaintenance.Register(this);
                    MemoryDiagnostics.Register(this);
                    _registered = true;
                }

                if (_entries.TryGetValue(key, out var raced))
                    return raced.Value.Bitmap;

                _entries[key] = _lru.AddFirst(new CacheEntry(key, created, bytes));
                _bytes += bytes;
                while ((_bytes > _maxBytes || _entries.Count > _maxEntries) && _lru.Last is { } oldest)
                {
                    _entries.Remove(oldest.Value.Key);
                    _lru.RemoveLast();
                    _bytes -= oldest.Value.Bytes;
                }
                return created;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _entries.Clear();
                _lru.Clear();
                _bytes = 0;
            }
        }

        public void TrimMemory(DateTime unusedBefore)
        {
            lock (_sync)
            {
                var node = _lru.Last;
                while (node != null)
                {
                    var prev = node.Previous;
                    if (node.Value.LastUsed < unusedBefore)
                    {
                        _entries.Remove(node.Value.Key);
                        _lru.Remove(node);
                        _bytes -= node.Value.Bytes;
                    }
                    node = prev;
                }
            }
        }
    }

    private static readonly StrongIconCache Cache = new(12L * 1024 * 1024, maxEntries: 256);
    private static int _folderStyle = (int)FolderPhotoCoverStyles.DefaultForPlatform;
    internal static FolderPhotoCoverStyle FolderStyle => (FolderPhotoCoverStyle)Volatile.Read(ref _folderStyle);
    internal static event Action? FolderStyleChanged;

    internal static void SetFolderStyle(FolderPhotoCoverStyle style)
    {
        if (Interlocked.Exchange(ref _folderStyle, (int)style) != (int)style)
            FolderStyleChanged?.Invoke();
    }

    public static void Clear() => Cache.Clear();

    internal static bool TryGetCachedFileIcon(string iconKey, string? extension, int size, out Bitmap bitmap)
    {
        var ext = FileIconRenderer.GetBadgeExtension(iconKey, extension);
        var key = new IconCacheKey(IconKind.File, iconKey, ext, size, FolderPhotoCoverStyle.Default);
        return Cache.TryGet(key, out bitmap);
    }

    internal static bool TryGetCachedFolderIcon(int size, FolderPhotoCoverStyle style, out Bitmap bitmap)
    {
        var key = new IconCacheKey(IconKind.Folder, "", "", size, style);
        return Cache.TryGet(key, out bitmap);
    }

    internal static bool TryGetCachedAiIcon(string iconKey, int size, out Bitmap bitmap)
    {
        var key = new IconCacheKey(IconKind.Ai, iconKey, "", size, FolderPhotoCoverStyle.Default);
        return Cache.TryGet(key, out bitmap);
    }

    public static Bitmap GetFileIcon(string iconKey, string? extension, int size)
    {
        var ext = FileIconRenderer.GetBadgeExtension(iconKey, extension);
        var key = new IconCacheKey(IconKind.File, iconKey, ext, size, FolderPhotoCoverStyle.Default);
        return Cache.GetOrAdd(key, static k => RenderFileIcon(k.Key, k.Extension, k.Size));
    }

    public static Bitmap GetFolderIcon(int size) => GetFolderIcon(size, FolderStyle);

    public static Bitmap GetFolderIcon(int size, FolderPhotoCoverStyle style)
    {
        var key = new IconCacheKey(IconKind.Folder, "", "", size, style);
        return Cache.GetOrAdd(key, static k => RenderFolderIcon(k.Size, k.Style));
    }

    public static Bitmap GetAiIcon(string iconKey, int size)
    {
        var key = new IconCacheKey(IconKind.Ai, iconKey, "", size, FolderPhotoCoverStyle.Default);
        return Cache.GetOrAdd(key, static k => RenderAiIcon(k.Key, k.Size));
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
        // Fast path: vector-only icons contain no <text> elements and need no regex pass.
        if (!svg.Contains("<text", StringComparison.Ordinal))
            return svg;
        // Svg.Skia ignores dominant-baseline="central",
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
