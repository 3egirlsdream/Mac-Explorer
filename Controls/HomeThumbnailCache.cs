using Avalonia.Media.Imaging;
using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.Controls;

/// <summary>One dashboard's decoded thumbnails, shared with its folder sheet. UI-thread owned.</summary>
public sealed class HomeThumbnailCache : IDisposable, IIdleMemoryCache, IMemoryDiagnosticSource
{
    private const int MaxCachedEntries = 64;
    private const long MaxCachedBytes = 8L * 1024 * 1024;
    private static readonly SemaphoreSlim LoadGate = new(3);
    private readonly Dictionary<Key, Entry> _entries = [];
    private readonly LinkedList<Entry> _lru = [];
    private long _totalBytes;
    private bool _disposed;
    public HomeThumbnailCache() { MemoryCacheMaintenance.Register(this); MemoryDiagnostics.Register(this); }
    MemoryDiagnosticState IMemoryDiagnosticSource.GetMemoryState() => new("home-images", _entries.Count,
        _totalBytes,
        _entries.Values.Count(e => e.Loading?.IsCompleted == false));
    private readonly record struct Key(string Path, long Size, DateTime Modified, string? Source, int Pixels, string? ArchiveVersion)
    {
        public static Key For(FileSystemEntry entry, int pixels)
            => new(entry.FullPath, entry.Size, entry.LastModified,
                string.IsNullOrWhiteSpace(entry.ThumbnailUrl) ? entry.IconUrl : entry.ThumbnailUrl,
                pixels, entry.ArchiveThumbnailVersion);
    }
    private sealed class Entry(Key cacheKey)
    {
        public Key CacheKey { get; } = cacheKey;
        public LinkedListNode<Entry>? Node;
        public Bitmap? Bitmap;
        public long Bytes;
        public Task? Loading;
        public readonly CancellationTokenSource Cancellation = new();
        public int Users;
        public DateTime LastUsed = DateTime.UtcNow;
        public bool Removed;
    }
    public sealed class Lease : IDisposable
    {
        private Action? _release;
        public Bitmap? Bitmap { get; }
        internal Lease(Bitmap? bitmap, Action release) => (Bitmap, _release) = (bitmap, release);
        public void Dispose() { var release = _release; _release = null; release?.Invoke(); }
    }

    public Lease? TryAcquire(FileSystemEntry file, int pixels)
    {
        if (_disposed || !_entries.TryGetValue(Key.For(file, pixels), out var entry) || entry.Loading?.IsCompleted != true) return null;
        entry.Users++;
        Touch(entry);
        return new Lease(entry.Bitmap, () => Release(entry));
    }

    public async Task<Lease> AcquireAsync(FileSystemEntry file, int pixels,
        Func<FileSystemEntry, int, CancellationToken, Task<ThumbnailResult?>> provider, CancellationToken token,
        Func<FileSystemEntry, int, CancellationToken, Task<string?>>? pathProvider = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = Key.For(file, pixels);
        if (!_entries.TryGetValue(key, out var entry))
        {
            entry = new Entry(key);
            entry.Node = _lru.AddFirst(entry);
            _entries.Add(key, entry);
        }
        else
        {
            Touch(entry);
        }
        entry.Users++;
        entry.Loading ??= LoadAsync(entry, file, pixels, provider, pathProvider);
        try
        {
            await entry.Loading.WaitAsync(token);
            token.ThrowIfCancellationRequested();
            return new Lease(entry.Bitmap, () => Release(entry));
        }
        catch { Release(entry); throw; }
    }

    private void Touch(Entry entry)
    {
        entry.LastUsed = DateTime.UtcNow;
        if (entry.Node != null && !ReferenceEquals(_lru.First, entry.Node))
        {
            _lru.Remove(entry.Node);
            _lru.AddFirst(entry.Node);
        }
    }

    private async Task LoadAsync(Entry entry, FileSystemEntry file, int pixels,
        Func<FileSystemEntry, int, CancellationToken, Task<ThumbnailResult?>> provider,
        Func<FileSystemEntry, int, CancellationToken, Task<string?>>? pathProvider)
    {
        var token = entry.Cancellation.Token;
        Bitmap? bitmap = null;
        try
        {
            await Task.Delay(80, token);
            await LoadGate.WaitAsync(token);
            try
            {
                bitmap = await Task.Run(() => BoundedImageDecoder.LoadThumbnailAsync(
                    pathProvider == null ? null : () => pathProvider(file, pixels, token),
                    async () => (await provider(file, pixels, token).ConfigureAwait(false))?.Bytes, pixels, token), token);
            }
            finally { LoadGate.Release(); }
            token.ThrowIfCancellationRequested();
            if (entry.Removed || (_disposed && entry.Users == 0))
            {
                bitmap?.Dispose();
                bitmap = null;
                return;
            }
            entry.Bitmap = bitmap;
            if (bitmap != null)
            {
                entry.Bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
                _totalBytes += entry.Bytes;
            }
            bitmap = null;
            EvictIfNeeded();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { /* Unsupported or unavailable files retain the normal file icon. */ }
        finally { bitmap?.Dispose(); if (token.IsCancellationRequested) entry.Cancellation.Dispose(); }
    }

    private void Release(Entry entry)
    {
        entry.Users--;
        if (entry.Users == 0 && (entry.Loading?.IsCompleted != true || _disposed)) Remove(entry);
        EvictIfNeeded();
    }

    private void EvictIfNeeded()
    {
        while (_entries.Count > MaxCachedEntries || _totalBytes > MaxCachedBytes)
        {
            var node = _lru.Last;
            while (node != null && node.Value.Users > 0)
                node = node.Previous;
            if (node == null) break;
            Remove(node.Value);
        }
    }

    private void Remove(Entry entry)
    {
        if (entry.Removed) return;
        entry.Removed = true;
        _entries.Remove(entry.CacheKey);
        if (entry.Node != null)
        {
            _lru.Remove(entry.Node);
            entry.Node = null;
        }
        entry.Cancellation.Cancel();
        if (entry.Bitmap != null)
        {
            _totalBytes = Math.Max(0, _totalBytes - entry.Bytes);
            entry.Bytes = 0;
            entry.Bitmap.Dispose();
            entry.Bitmap = null;
        }
        // The pending loader still owns its token until it has unwound.
        if (entry.Loading?.IsCompleted == true) entry.Cancellation.Dispose();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var entry in _entries.Values.Where(e => e.Users == 0).ToArray()) Remove(entry);
    }

    public void TrimMemory(DateTime unusedBefore)
    {
        foreach (var entry in _entries.Values.Where(e => e.Users == 0 && e.LastUsed < unusedBefore).ToArray()) Remove(entry);
    }
}
