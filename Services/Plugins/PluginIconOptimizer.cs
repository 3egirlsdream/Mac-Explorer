using Avalonia.Media.Imaging;
using MacExplorer.Services.Impl;
using SkiaSharp;

namespace MacExplorer.Services.Plugins;

/// <summary>
/// Ensures plugin icons stay at or under 10 KB on install/download and provides
/// a lightweight, file-timestamp-cached bitmap loader for top-level context menus.
/// </summary>
public static class PluginIconOptimizer
{
    public const int MaxMenuIconBytes = 10 * 1024;
    public const long MaxMenuIconPixels = 1_000_000;
    public const long MaxInputIconPixels = 16_000_000;
    private static readonly int[] CandidateEdges = [128, 96, 72, 64, 56, 48, 40, 36, 32, 24];
    private static readonly WeakBitmapCache MenuIconCache = new(8L * 1024 * 1024, maxEntries: 128);

    /// <summary>
    /// If an installed plugin's icon exceeds <see cref="MaxMenuIconBytes"/>, downsamples it
    /// in place so right-click menus and plugin lists always read a compact (&lt;= 10 KB) image.
    /// </summary>
    public static void NormalizeInstalledIcon(string pluginDirectory, string? iconFile)
    {
        var iconPath = PluginPackage.TryResolveIconPath(pluginDirectory, iconFile);
        if (iconPath == null) return;
        try
        {
            var info = new FileInfo(iconPath);
            if (!info.Exists || info.Length <= 0 || info.Length <= MaxMenuIconBytes) return;

            var source = File.ReadAllBytes(iconPath);
            if (!TryDownsampleToLimit(source, MaxMenuIconBytes, out var optimized, info.Extension))
                return;

            var tempPath = iconPath + ".opt-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllBytes(tempPath, optimized);
                File.Move(tempPath, iconPath, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }
        catch
        {
            // Never block plugin installation or load on non-critical icon optimization failures.
        }
    }

    public static bool TryDownsampleToLimit(
        byte[] sourceBytes,
        int maxBytes,
        out byte[] optimizedBytes,
        string? preferredExtension = null)
    {
        optimizedBytes = Array.Empty<byte>();
        if (sourceBytes == null || sourceBytes.Length == 0 || maxBytes <= 0)
            return false;
        if (sourceBytes.Length <= maxBytes)
        {
            optimizedBytes = sourceBytes;
            return true;
        }

        using var encoded = SKData.CreateCopy(sourceBytes);
        using var codec = SKCodec.Create(encoded);
        if (codec == null || (long)codec.Info.Width * codec.Info.Height > MaxInputIconPixels)
            return false;
        using var decoded = SKBitmap.Decode(codec);
        if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            return false;

        var ext = (preferredExtension ?? ".png").ToLowerInvariant();
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

        foreach (var maxEdge in CandidateEdges)
        {
            var (w, h) = FitWithin(decoded.Width, decoded.Height, maxEdge);
            using var resized = (w == decoded.Width && h == decoded.Height)
                ? decoded.Copy()
                : decoded.Resize(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul), sampling);
            if (resized == null) continue;

            using var image = SKImage.FromBitmap(resized);
            if (image == null) continue;

            if (ext is ".jpg" or ".jpeg")
            {
                foreach (var q in new[] { 85, 75, 65, 55 })
                {
                    using var data = image.Encode(SKEncodedImageFormat.Jpeg, q);
                    if (data != null && data.Size > 0 && data.Size <= maxBytes)
                    {
                        optimizedBytes = data.ToArray();
                        return true;
                    }
                }
            }
            else if (ext == ".webp")
            {
                foreach (var q in new[] { 85, 75, 65, 55 })
                {
                    using var data = image.Encode(SKEncodedImageFormat.Webp, q);
                    if (data != null && data.Size > 0 && data.Size <= maxBytes)
                    {
                        optimizedBytes = data.ToArray();
                        return true;
                    }
                }
            }
            else
            {
                using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                if (data != null && data.Size > 0 && data.Size <= maxBytes)
                {
                    optimizedBytes = data.ToArray();
                    return true;
                }
            }
        }

        // Last-resort ultra-compact 24px PNG/WebP fallback
        using var tiny = decoded.Resize(new SKImageInfo(24, 24, SKColorType.Rgba8888, SKAlphaType.Premul), sampling);
        if (tiny != null)
        {
            using var img = SKImage.FromBitmap(tiny);
            using var png = img?.Encode(SKEncodedImageFormat.Png, 100);
            if (png != null && png.Size > 0 && png.Size <= maxBytes)
            {
                optimizedBytes = png.ToArray();
                return true;
            }
            using var webp = img?.Encode(SKEncodedImageFormat.Webp, 75);
            if (webp != null && webp.Size > 0 && webp.Size <= maxBytes)
            {
                optimizedBytes = webp.ToArray();
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Loads a plugin's icon for the top-level right-click menu, guaranteeing the decoded payload
    /// is at most <see cref="MaxMenuIconBytes"/> even if an already-installed file was larger.
    /// </summary>
    public static Bitmap? TryLoadMenuIcon(string? iconPath)
    {
        if (string.IsNullOrWhiteSpace(iconPath)) return null;
        try
        {
            var info = new FileInfo(iconPath);
            if (!info.Exists || info.Length <= 0 || info.Length >= 512 * 1024)
                return null;

            var cacheKey = $"{iconPath}|{info.LastWriteTimeUtc.Ticks}|{info.Length}";
            if (MenuIconCache.TryGet(cacheKey, out var cached))
                return cached;

            var bytes = File.ReadAllBytes(iconPath);
            if (bytes.Length > MaxMenuIconBytes &&
                TryDownsampleToLimit(bytes, MaxMenuIconBytes, out var compact, info.Extension))
            {
                bytes = compact;
            }

            using var ms = new MemoryStream(bytes);
            using var encoded = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(encoded);
            if (codec == null || (long)codec.Info.Width * codec.Info.Height > MaxInputIconPixels)
                return null;
            var bmp = new Bitmap(ms);
            if ((long)bmp.PixelSize.Width * bmp.PixelSize.Height > MaxMenuIconPixels)
            {
                bmp.Dispose();
                return null;
            }
            MenuIconCache.Add(cacheKey, bmp);
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static (int Width, int Height) FitWithin(int width, int height, int maxEdge)
    {
        int longest = Math.Max(width, height);
        if (longest <= maxEdge) return (width, height);
        double scale = (double)maxEdge / longest;
        return (Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)));
    }
}
