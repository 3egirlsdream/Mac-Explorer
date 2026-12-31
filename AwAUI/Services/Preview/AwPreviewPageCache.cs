using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Avalonia.Media.Imaging;
using MacExplorer.Services;
using MacExplorer.Services.Preview;
using SkiaSharp;

namespace MacExplorer.AwAUI.Services.Preview;

public readonly record struct AwPreviewPageCacheKey(int PageIndex, int WidthPx, int HeightPx);

/// <summary>
/// Per-host LRU cache for decoded preview page bitmaps (&lt;= 6 pages and &lt;= 32 MiB estimated RGBA).
/// Key deliberately excludes theme because host owns chrome and plugin output is theme-independent.
/// </summary>
public sealed class AwPreviewHostPageCache : IDisposable
{
    private readonly LinkedList<(AwPreviewPageCacheKey Key, Bitmap Bitmap, long Bytes)> _lru = new();
    private readonly Dictionary<AwPreviewPageCacheKey, LinkedListNode<(AwPreviewPageCacheKey Key, Bitmap Bitmap, long Bytes)>> _map = new();
    private readonly Action<long>? _trackBytes;
    private long _totalBytes;
    private bool _disposed;

    public AwPreviewHostPageCache(Action<long>? trackBytes = null)
        => _trackBytes = trackBytes;

    public int Count => _map.Count;
    public long TotalBytes => _totalBytes;

    public bool TryGet(AwPreviewPageCacheKey key, out Bitmap? bitmap)
    {
        if (!_disposed && _map.TryGetValue(key, out var node))
        {
            _lru.Remove(node);
            _lru.AddFirst(node);
            bitmap = node.Value.Bitmap;
            return true;
        }
        bitmap = null;
        return false;
    }

    public void Put(AwPreviewPageCacheKey key, Bitmap bitmap)
    {
        if (_disposed)
        {
            bitmap.Dispose();
            return;
        }
        var bytes = Math.Max(4L, (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4L);
        if (_map.TryGetValue(key, out var existing))
        {
            _lru.Remove(existing);
            _map.Remove(key);
            _totalBytes -= existing.Value.Bytes;
            _trackBytes?.Invoke(-existing.Value.Bytes);
            existing.Value.Bitmap.Dispose();
        }

        var node = _lru.AddFirst((key, bitmap, bytes));
        _map[key] = node;
        _totalBytes += bytes;
        _trackBytes?.Invoke(bytes);
        Trim();
    }

    public void Clear()
    {
        while (_lru.First is { } node)
        {
            _lru.RemoveFirst();
            _totalBytes -= node.Value.Bytes;
            _trackBytes?.Invoke(-node.Value.Bytes);
            node.Value.Bitmap.Dispose();
        }
        _map.Clear();
        _totalBytes = 0;
    }

    private void Trim()
    {
        while ((_lru.Count > PreviewLimits.MaxMemoryPagesPerHost || _totalBytes > PreviewLimits.MaxMemoryBitmapBytesPerHost)
               && _lru.Last is { } tail)
        {
            _lru.RemoveLast();
            _map.Remove(tail.Value.Key);
            _totalBytes -= tail.Value.Bytes;
            _trackBytes?.Invoke(-tail.Value.Bytes);
            tail.Value.Bitmap.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
    }
}

/// <summary>
/// Persistent disk cache for stateless WASM preview plugins (128 MiB / 7 days TTL).
/// Replaces the stub PreviewDiskCache in CoreBridges without colliding with it.
/// Temporary files extracted from archives are never persisted to disk.
/// </summary>
public sealed class AwPreviewDiskCache
{
    public static AwPreviewDiskCache Default { get; } = new(Path.Combine(RuntimePaths.CacheDirectory, "PreviewCache"));

    private readonly string _root;
    private readonly long _maxBytes;
    private readonly TimeSpan _ttl;
    private readonly object _gate = new();

    public AwPreviewDiskCache(string root, long maxBytes = PreviewLimits.MaxDiskCacheBytes, TimeSpan? ttl = null)
    {
        _root = Path.GetFullPath(root);
        _maxBytes = Math.Max(1024L * 1024L, maxBytes);
        _ttl = ttl ?? TimeSpan.FromDays(PreviewLimits.DiskCacheTtlDays);
    }

    public string RootDirectory => _root;

    public static int QuantizeDimension(int pixels)
        => Math.Clamp(((Math.Max(1, pixels) + 255) / 256) * 256, 256, 2048);

    public static bool IsTemporaryArchivePath(string path)
        => !string.IsNullOrWhiteSpace(path)
           && path.Contains("MacExplorer-archive-temp", StringComparison.OrdinalIgnoreCase);

    public static string ComputeDocumentKey(
        string pluginId,
        string pluginVersion,
        string normalizedPath,
        long fileSize,
        long lastWriteUtcTicks)
    {
        var raw = $"{pluginId}|{pluginVersion}|{normalizedPath}|{fileSize}|{lastWriteUtcTicks}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    public static string ComputePageKey(
        string pluginId,
        string pluginVersion,
        string normalizedPath,
        long fileSize,
        long lastWriteUtcTicks,
        int pageIndex,
        int quantizedWidthPx,
        int quantizedHeightPx)
    {
        var raw = $"{pluginId}|{pluginVersion}|{normalizedPath}|{fileSize}|{lastWriteUtcTicks}|{pageIndex}|{quantizedWidthPx}|{quantizedHeightPx}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)));
    }

    private string PluginDirectory(string pluginId)
    {
        var safe = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(pluginId)));
        return Path.Combine(_root, safe[..16]);
    }

    public string? GetPagePath(string pluginId, string pageKey, string sourcePath)
    {
        if (IsTemporaryArchivePath(sourcePath)) return null;
        var filePath = Path.Combine(PluginDirectory(pluginId), $"page-{pageKey}.bin");
        lock (_gate)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) return null;
                if (DateTime.UtcNow - info.LastWriteTimeUtc > _ttl
                    || info.Length <= 0
                    || info.Length > PreviewLimits.MaxEncodedImageBytes)
                {
                    TryDelete(filePath);
                    return null;
                }
                try { File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow); } catch { }
                return filePath;
            }
            catch { return null; }
        }
    }

    public void PutPage(string pluginId, string pageKey, string sourcePath, SKData data)
    {
        if (IsTemporaryArchivePath(sourcePath) || data.Size <= 0 || data.Size > PreviewLimits.MaxEncodedImageBytes)
            return;
        var dir = PluginDirectory(pluginId);
        var target = Path.Combine(dir, $"page-{pageKey}.bin");
        var tmp = target + ".tmp-" + Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(dir);
                using (var output = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    data.SaveTo(output);
                File.Move(tmp, target, overwrite: true);
                EvictIfNeededLocked();
            }
            catch { TryDelete(tmp); }
        }
    }

    public bool TryGetMetadata<T>(string pluginId, string docKey, string sourcePath, JsonTypeInfo<T> typeInfo, out T? value)
    {
        value = default;
        if (IsTemporaryArchivePath(sourcePath)) return false;
        var filePath = Path.Combine(PluginDirectory(pluginId), $"meta-{docKey}.json");
        lock (_gate)
        {
            try
            {
                var info = new FileInfo(filePath);
                if (!info.Exists) return false;
                if (DateTime.UtcNow - info.LastWriteTimeUtc > _ttl)
                {
                    TryDelete(filePath);
                    return false;
                }
                var json = File.ReadAllText(filePath, Encoding.UTF8);
                value = JsonSerializer.Deserialize(json, typeInfo);
                if (value == null) return false;
                try { File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow); } catch { }
                return true;
            }
            catch
            {
                value = default;
                return false;
            }
        }
    }

    public void PutMetadata<T>(string pluginId, string docKey, string sourcePath, T value, JsonTypeInfo<T> typeInfo)
    {
        if (IsTemporaryArchivePath(sourcePath) || value == null) return;
        var dir = PluginDirectory(pluginId);
        var target = Path.Combine(dir, $"meta-{docKey}.json");
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var tmp = target + ".tmp-" + Guid.NewGuid().ToString("N");
                File.WriteAllText(tmp, JsonSerializer.Serialize(value, typeInfo), Encoding.UTF8);
                File.Move(tmp, target, overwrite: true);
                EvictIfNeededLocked();
            }
            catch { }
        }
    }

    public void PurgePlugin(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId)) return;
        var dir = PluginDirectory(pluginId);
        lock (_gate)
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }
    }

    private void EvictIfNeededLocked()
    {
        if (!Directory.Exists(_root)) return;
        var now = DateTime.UtcNow;
        var files = new List<(string Path, long Length, DateTime LastWriteUtc)>();
        long total = 0;

        foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            try
            {
                var info = new FileInfo(path);
                if (now - info.LastWriteTimeUtc > _ttl)
                {
                    TryDelete(path);
                    continue;
                }
                files.Add((path, info.Length, info.LastWriteTimeUtc));
                total += info.Length;
            }
            catch { }
        }

        if (total <= _maxBytes) return;
        foreach (var item in files.OrderBy(f => f.LastWriteUtc))
        {
            if (total <= _maxBytes) break;
            TryDelete(item.Path);
            total -= item.Length;
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
