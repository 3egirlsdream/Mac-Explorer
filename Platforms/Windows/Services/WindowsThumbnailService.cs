using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services;
using Bitmap = Avalonia.Media.Imaging.Bitmap;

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

    private const long MaxDiskBytes = 256L * 1024 * 1024;
    private const long TargetDiskBytes = (long)(MaxDiskBytes * 0.8);
    private const int MaxTrackedSources = 2048;
    private static readonly TimeSpan TouchInterval = TimeSpan.FromMinutes(5);

    private readonly string _cacheDir = Path.Combine(RuntimePaths.CacheDirectory, "thumbnails");
    private readonly SemaphoreSlim[] _requestGates = Enumerable.Range(0, 64)
        .Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _trimGate = new(1, 1);
    private readonly object _trackingSync = new();
    private readonly Dictionary<string, LinkedListNode<(string Source, HashSet<string> Paths)>> _cachedFilesBySource = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Source, HashSet<string> Paths)> _trackedOrder = new();
    private long _diskBytes = -1;
    private long _lastKnownDirWriteTicks;

    public bool IsImageFile(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
            return false;
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        return ImageExtensions.Contains(ext);
    }

    public async Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        => (await GetThumbnailResultAsync(filePath, maxPixelSize, ct).ConfigureAwait(false))?.Bytes;

    public Task<string?> GetThumbnailCachePathAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        => GetCachePathAsync(filePath, maxPixelSize, ct, null);

    private async Task<string?> GetCachePathAsync(string filePath, int maxPixelSize, CancellationToken ct, Action<Bitmap>? receiveBitmap)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return null;

        var ext = Path.GetExtension(filePath);
        if (!ImageExtensions.Contains(ext) && !ShellThumbnailExtensions.Contains(ext))
            return null;

        return await EnsureCacheFileAsync(filePath, ext, maxPixelSize, ct, receiveBitmap).ConfigureAwait(false);
    }

    public Task<Bitmap?> GetThumbnailBitmapAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        => Task.Run(() => BoundedImageDecoder.LoadOrGenerateBitmapAsync(
            receive => GetCachePathAsync(filePath, maxPixelSize, ct, receive), maxPixelSize, ct, _cacheDir), ct);

    public async Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
    {
        var cachePath = await GetThumbnailCachePathAsync(filePath, maxPixelSize, ct).ConfigureAwait(false);
        if (string.IsNullOrEmpty(cachePath))
            return null;
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return File.Exists(cachePath) ? new ThumbnailResult(File.ReadAllBytes(cachePath), cachePath) : null;
            }
            catch
            {
                return null;
            }
        }, ct).ConfigureAwait(false);
    }

    private async Task<string?> EnsureCacheFileAsync(string filePath, string ext, int maxPixelSize, CancellationToken ct, Action<Bitmap>? receiveBitmap)
    {
        ct.ThrowIfCancellationRequested();
        FileInfo info;
        try
        {
            info = new FileInfo(filePath);
            if (info.Length == 0)
                return null;
        }
        catch
        {
            return null;
        }

        var cachePath = GetCachePath(filePath, info.LastWriteTimeUtc.Ticks, info.Length, maxPixelSize);
        if (TryTouchExisting(cachePath))
        {
            TrackCachePath(filePath, cachePath);
            return cachePath;
        }

        var gate = _requestGates[(StringComparer.OrdinalIgnoreCase.GetHashCode(cachePath) & int.MaxValue) % _requestGates.Length];
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryTouchExisting(cachePath))
            {
                TrackCachePath(filePath, cachePath);
                return cachePath;
            }

            return await Task.Run(() => GenerateAndPublishCacheFile(filePath, ext, info.Length, maxPixelSize, cachePath, ct, receiveBitmap), ct)
                .ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private string? GenerateAndPublishCacheFile(string filePath, string ext, long fileLength, int maxPixelSize, string cachePath, CancellationToken ct, Action<Bitmap>? receiveBitmap)
    {
        ct.ThrowIfCancellationRequested();
        string? tempPath = null;
        try
        {
            var staging = Directory.CreateDirectory(Path.Combine(_cacheDir, ".staging"));
            tempPath = Path.Combine(staging.FullName, $".tmp-{Guid.NewGuid():N}.png");
            var wrote = false;

            if (SvgThumbnailRenderer.Supports(ext) && fileLength <= 16 * 1024 * 1024)
            {
                using var svg = SvgThumbnailRenderer.RenderFile(
                    filePath,
                    ext.Equals(".svgz", StringComparison.OrdinalIgnoreCase),
                    maxPixelSize,
                    ct);
                if (svg is { Size: > 0 })
                {
                    using var output = File.Create(tempPath);
                    svg.SaveTo(output);
                    wrote = true;
                }
            }
            else if (SkiaDecodableExtensions.Contains(ext) && fileLength <= 32 * 1024 * 1024)
            {
                using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                wrote = BoundedImageDecoder.EncodePngFileToStream(filePath, maxPixelSize, fs, ct, receiveBitmap);
            }

            if (!wrote)
            {
                var isExeOrLink = ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".lnk", StringComparison.OrdinalIgnoreCase);
                using var data = WindowsShellNative.TryExtractThumbnailOrIconPngData(
                    filePath,
                    maxPixelSize,
                    iconOnly: isExeOrLink,
                    thumbnailOnly: !isExeOrLink);
                if (data != null && data.Size > 0)
                {
                    using var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024);
                    data.SaveTo(fs);
                    wrote = true;
                }
            }

            if (!wrote)
                return null;

            ct.ThrowIfCancellationRequested();
            // Serialize publication with accounting so a parallel scan cannot
            // count another writer's just-published PNG twice.
            _trimGate.Wait(ct);
            try
            {
                var preWriteTicks = GetDirectoryWriteTicks(_cacheDir);
                var addedBytes = TryGetFileLength(tempPath);
                if (!File.Exists(cachePath))
                {
                    try
                    {
                        File.Move(tempPath, cachePath, overwrite: false);
                        tempPath = null;
                        TouchCacheFile(cachePath);
                        TrimDiskCache(cachePath, preWriteTicks, addedBytes);
                    }
                    catch (IOException) when (File.Exists(cachePath))
                    {
                        // Another writer published this cache key first; reuse it without overwriting.
                    }
                }
            }
            finally { _trimGate.Release(); }
            TrackCachePath(filePath, cachePath);
            return cachePath;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (tempPath != null)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); }
                catch { }
            }
        }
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
                return BoundedImageDecoder.DecodeFaceCropPngFromFile(filePath, bx, by, bw, bh, maxPixelSize, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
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

        string[]? toDelete = null;
        lock (_trackingSync)
        {
            if (_cachedFilesBySource.Remove(filePath, out var node))
            {
                _trackedOrder.Remove(node);
                toDelete = node.Value.Paths.ToArray();
            }
        }

        if (toDelete == null) return;
        foreach (var path in toDelete)
        {
            try
            {
                if (File.Exists(path))
                {
                    var len = TryGetFileLength(path);
                    File.Delete(path);
                    if (_trimGate.Wait(0))
                    {
                        try
                        {
                            if (_diskBytes >= 0)
                                _diskBytes = Math.Max(0, _diskBytes - len);
                            _lastKnownDirWriteTicks = GetDirectoryWriteTicks(_cacheDir);
                        }
                        finally { _trimGate.Release(); }
                    }
                }
            }
            catch { }
        }
    }

    private void TrackCachePath(string sourcePath, string cachePath)
    {
        lock (_trackingSync)
        {
            if (_cachedFilesBySource.TryGetValue(sourcePath, out var node))
            {
                _trackedOrder.Remove(node);
                _trackedOrder.AddFirst(node);
                node.Value.Paths.Add(cachePath);
                return;
            }
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cachePath };
            _cachedFilesBySource[sourcePath] = _trackedOrder.AddFirst((sourcePath, set));
            while (_cachedFilesBySource.Count > MaxTrackedSources && _trackedOrder.Last is { } oldest)
            {
                _cachedFilesBySource.Remove(oldest.Value.Source);
                _trackedOrder.RemoveLast();
            }
        }
    }

    private void TrimDiskCache(string protectedPath, long preWriteTicks, long addedBytes)
    {
        try
        {
            if (_diskBytes >= 0 && preWriteTicks != 0 && preWriteTicks == _lastKnownDirWriteTicks
                && _diskBytes + addedBytes <= MaxDiskBytes)
            {
                _diskBytes = Math.Max(0, _diskBytes + addedBytes);
                _lastKnownDirWriteTicks = GetDirectoryWriteTicks(_cacheDir);
                return;
            }

            var files = new FileSystemEnumerable<(string FullName, long Length, DateTimeOffset Access)>(
                _cacheDir, static (ref FileSystemEntry entry) =>
                    (entry.ToFullPath(), entry.Length, entry.LastAccessTimeUtc),
                new EnumerationOptions { AttributesToSkip = 0 })
            {
                ShouldIncludePredicate = static (ref FileSystemEntry entry) =>
                    !entry.IsDirectory && (entry.Attributes & FileAttributes.ReparsePoint) == 0
                    && entry.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    && !entry.FileName.StartsWith(".tmp-", StringComparison.Ordinal)
            }.ToList();

            var totalBytes = files.Sum(f => f.Length);
            if (totalBytes <= MaxDiskBytes)
            {
                _diskBytes = totalBytes;
                _lastKnownDirWriteTicks = GetDirectoryWriteTicks(_cacheDir);
                return;
            }

            files.Sort(static (x, y) => x.Access.CompareTo(y.Access));
            foreach (var file in files)
            {
                if (totalBytes <= TargetDiskBytes) break;
                if (string.Equals(file.FullName, protectedPath, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Delete(file.FullName);
                    totalBytes -= file.Length;
                }
                catch { }
            }
            _diskBytes = Math.Max(0, totalBytes);
            _lastKnownDirWriteTicks = GetDirectoryWriteTicks(_cacheDir);
        }
        catch { }
    }

    private static long TryGetFileLength(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    private static long GetDirectoryWriteTicks(string path)
    {
        try { return Directory.GetLastWriteTimeUtc(path).Ticks; }
        catch { return 0; }
    }

    private static bool TryTouchExisting(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists) return false;
        try
        {
            var now = DateTime.UtcNow;
            if (now - file.LastAccessTimeUtc >= TouchInterval) file.LastAccessTimeUtc = now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return true;
    }

    private static void TouchCacheFile(string cachePath)
    {
        try
        {
            var now = DateTime.UtcNow;
            if (now - File.GetLastAccessTimeUtc(cachePath) < TouchInterval)
                return;
            File.SetLastAccessTimeUtc(cachePath, now);
        }
        catch { }
    }

    private string GetCachePath(string filePath, long ticks, long length, int maxPixelSize)
    {
        var key = $"{filePath}|{ticks}|{length}|{maxPixelSize}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return Path.Combine(_cacheDir, hash + ".png");
    }
}
