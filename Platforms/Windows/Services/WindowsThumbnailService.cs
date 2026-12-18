using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using SkiaSharp;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows thumbnail service combining fast in-process Skia/SVG decoding for standard images
/// with Win32 Shell IShellItemImageFactory for HEIC/RAW/TIFF/video/PDF/Office thumbnails & app icons.
/// </summary>
public sealed class WindowsThumbnailService : IThumbnailService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".ico", ".svg", ".svgz",
        ".tif", ".tiff", ".heic", ".heif", ".avif", ".psd",
        ".cr2", ".cr3", ".nef", ".arw", ".dng", ".orf", ".rw2", ".raf"
    };

    private static readonly HashSet<string> ShellThumbnailExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".ts", ".flv",
        ".pdf", ".docx", ".xlsx", ".pptx", ".exe", ".lnk"
    };

    private static readonly HashSet<string> SkiaDecodableExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".ico"
    };

    private readonly string _cacheDir = Path.Combine(RuntimePaths.CacheDirectory, "thumbnails");
    private readonly ConcurrentDictionary<string, HashSet<string>> _cachedFilesBySource = new(StringComparer.OrdinalIgnoreCase);

    public bool IsImageFile(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return false;
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        return ImageExtensions.Contains(ext);
    }

    public async Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        => (await GetThumbnailResultAsync(filePath, maxPixelSize, ct).ConfigureAwait(false))?.Bytes;

    public async Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var ext = Path.GetExtension(filePath);
        var isImage = ImageExtensions.Contains(ext);
        var isShellType = ShellThumbnailExtensions.Contains(ext);
        if (!isImage && !isShellType)
            return null;

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(filePath);
                if (info.Length == 0)
                    return null;

                var cachePath = GetCachePath(filePath, info.LastWriteTimeUtc.Ticks, info.Length, maxPixelSize);
                if (File.Exists(cachePath))
                    return new ThumbnailResult(File.ReadAllBytes(cachePath), cachePath);

                byte[]? pngBytes = null;
                if (SvgThumbnailRenderer.Supports(ext) && info.Length <= 16 * 1024 * 1024)
                {
                    pngBytes = SvgThumbnailRenderer.RenderFileAsync(
                        filePath,
                        ext.Equals(".svgz", StringComparison.OrdinalIgnoreCase),
                        maxPixelSize,
                        ct).GetAwaiter().GetResult();
                }
                else if (SkiaDecodableExtensions.Contains(ext) && info.Length <= 32 * 1024 * 1024)
                {
                    var raw = File.ReadAllBytes(filePath);
                    pngBytes = BoundedImageDecoder.DecodePng(raw, maxPixelSize, ct);
                }

                // Fallback or non-Skia formats (HEIC, TIFF, RAW, video, PDF, Office, EXE): use in-process IShellItemImageFactory
                if (pngBytes is not { Length: > 0 })
                {
                    var isExeOrLink = ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                        || ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
                    pngBytes = WindowsShellNative.TryExtractThumbnailOrIconPng(
                        filePath,
                        maxPixelSize,
                        iconOnly: isExeOrLink,
                        thumbnailOnly: !isExeOrLink);
                }

                if (pngBytes is not { Length: > 0 })
                    return null;

                Directory.CreateDirectory(_cacheDir);
                File.WriteAllBytes(cachePath, pngBytes);
                TrackCachePath(filePath, cachePath);
                return new ThumbnailResult(pngBytes, cachePath);
            }
            catch
            {
                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath) || bw <= 0 || bh <= 0)
            return Task.FromResult<byte[]?>(null);

        return Task.Run<byte[]?>(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var source = SKBitmap.Decode(filePath);
                if (source == null || source.Width <= 0 || source.Height <= 0)
                    return null;

                var left = Math.Clamp((int)MathF.Floor(bx * source.Width), 0, source.Width - 1);
                var top = Math.Clamp((int)MathF.Floor(by * source.Height), 0, source.Height - 1);
                var width = Math.Clamp((int)MathF.Ceiling(bw * source.Width), 1, source.Width - left);
                var height = Math.Clamp((int)MathF.Ceiling(bh * source.Height), 1, source.Height - top);

                var scale = Math.Min(1f, (float)maxPixelSize / Math.Max(width, height));
                var outW = Math.Max(1, (int)MathF.Round(width * scale));
                var outH = Math.Max(1, (int)MathF.Round(height * scale));

                using var target = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
                using (var canvas = new SKCanvas(target))
                {
                    canvas.Clear(SKColors.Transparent);
                    using var paint = new SKPaint { IsAntialias = true };
                    canvas.DrawBitmap(
                        source,
                        new SKRect(left, top, left + width, top + height),
                        new SKRect(0, 0, outW, outH),
                        paint);
                }

                using var image = SKImage.FromBitmap(target);
                using var data = image.Encode(SKEncodedImageFormat.Png, 90);
                return data?.ToArray();
            }
            catch
            {
                return null;
            }
        }, ct);
    }

    public void EvictFromCache(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        if (_cachedFilesBySource.TryRemove(filePath, out var cachePaths))
        {
            lock (cachePaths)
            {
                foreach (var path in cachePaths)
                {
                    try { if (File.Exists(path)) File.Delete(path); }
                    catch { }
                }
            }
        }
    }

    private void TrackCachePath(string sourcePath, string cachePath)
    {
        var set = _cachedFilesBySource.GetOrAdd(sourcePath, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        lock (set)
        {
            set.Add(cachePath);
        }
    }

    private string GetCachePath(string filePath, long ticks, long length, int maxPixelSize)
    {
        var key = $"{filePath}|{ticks}|{length}|{maxPixelSize}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(_cacheDir, hash + ".png");
    }
}
