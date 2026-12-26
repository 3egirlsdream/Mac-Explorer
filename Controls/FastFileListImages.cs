using Avalonia.Media.Imaging;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

/// <summary>Viewport requests and owned thumbnails; no disk work or decoding in Render.</summary>
internal sealed class FastFileListImages : IIdleMemoryCache, IMemoryDiagnosticSource
{
    private const long MaxBytes = 48L * 1024 * 1024;
    private const int MaxConcurrentThumbnailRequests = 8;
    private static readonly SemaphoreSlim DecodeGate = new(4);
    private readonly Dictionary<ImageKey, CancellationTokenSource> _requests = [];
    private readonly Queue<(FileSystemEntry Entry, ImageKey Key)> _thumbnailQueue = new();
    private readonly HashSet<ImageKey> _queuedKeys = [];
    private readonly Dictionary<ImageKey, DateTime> _failed = [];
    private readonly Dictionary<ImageKey, LinkedListNode<CachedImage>> _cache = [];
    private readonly LinkedList<CachedImage> _lru = new();
    private readonly Dictionary<TypeKey, Bitmap> _types = [];
    private readonly HashSet<TypeKey> _pendingTypes = [];
    private HashSet<ImageKey> _visible = [];
    private HashSet<ImageKey> _nextVisible = [];
    private readonly List<ImageKey> _cancelKeysBuffer = [];
    private bool _cancellingKeys;
    private readonly List<ImageKey> _failedKeysBuffer = [];
    private readonly List<LinkedListNode<CachedImage>> _evictNodesBuffer = [];
    private readonly List<FileSystemEntry> _coversBuffer = [];
    private bool _hasVisibleEntries;
    private int _pixelSize = 64;
    private int _typePixelSize = 48;
    private bool _reuseSizes;
    private int _thumbnailDelayMs;
    private long _renderTick = Environment.TickCount64;
    private bool _workspaceVisible = true;
    private int _lifetime;
    private long _bytes;
    private CancellationTokenSource? _coverSchedule;
    private DateTime _lastVisibleUse = DateTime.UtcNow;
    private FolderPhotoCoverStyle _folderStyle;
    internal FolderPhotoCoverStyle FolderStyle
    {
        get => _folderStyle;
        set
        {
            if (_folderStyle == value) return;
            _folderStyle = value;
            foreach (var key in _types.Keys.Where(key => key.IsDirectory && !key.Icon.StartsWith("ai-", StringComparison.Ordinal)).ToArray())
                _types.Remove(key);
        }
    }

    public FastFileListImages() { MemoryCacheMaintenance.Register(this); MemoryDiagnostics.Register(this); }
    public MemoryDiagnosticState GetMemoryState() => new("file-list-images", _cache.Count, _bytes, _requests.Count);

    public Func<FileSystemEntry, int, CancellationToken, Task<ThumbnailResult?>>? ThumbnailProvider { get; set; }
    public Func<FileSystemEntry, int, CancellationToken, Task<string?>>? ThumbnailPathProvider { get; set; }
    internal bool TypeIconsOnly { get; set; }
    internal bool ShowArchiveThumbnails { get; set; } = true;
    public Func<FileSystemEntry, int, CancellationToken, Task<ThumbnailResult?>>? FolderCoverProvider { get; set; }
    internal Func<FileSystemEntry, int, CancellationToken, Task<Bitmap?>>? FolderBitmapProvider { get; set; }
    internal bool HasCoverProvider => FolderBitmapProvider != null || FolderCoverProvider != null;
    public event Action? Changed;
    public event Action<FileSystemEntry, int, int>? ThumbnailDecoded;
    internal int PendingCount => _requests.Count + _queuedKeys.Count;
    internal long CachedBytes => _bytes;
    internal bool IsWorkspaceVisible => _workspaceVisible;

    internal void SetWorkspaceVisible(bool visible)
    {
        if (_workspaceVisible == visible) return;
        _workspaceVisible = visible;
        if (visible) return;

        var now = DateTime.UtcNow;
        _lastVisibleUse = now;
        foreach (var key in _visible)
            if (_cache.TryGetValue(key, out var node))
                node.Value.LastUsed = now;

        _coverSchedule?.Cancel();
        _coverSchedule = null;
        _thumbnailQueue.Clear();
        _queuedKeys.Clear();
        foreach (var cancellation in _requests.Values)
            cancellation.Cancel();
        _requests.Clear();
    }

    public Bitmap? Get(FileSystemEntry entry, bool folderCoversEnabled = false)
        => Get(entry, folderCoversEnabled, out _);

    internal double? TryGetCachedRatio(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual) return null;
        var key = ImageKey.ForView(entry, _pixelSize, folderCoversEnabled: false);
        var node = FindThumbnail(key, allowSmaller: true);
        if (node == null) return null;
        var size = node.Value.Bitmap.PixelSize;
        return size.Width > 0 && size.Height > 0 ? (double)size.Width / size.Height : null;
    }

    internal void BeginRenderTick() => _renderTick = Environment.TickCount64;

    public Bitmap? Get(FileSystemEntry entry, bool folderCoversEnabled, out bool isThumbnail)
    {
        isThumbnail = false;
        if (TypeIconsOnly || entry.IsCloudOnly || !ShowArchiveThumbnails && entry.ArchiveThumbnailVersion != null)
            return _types.GetValueOrDefault(TypeKey.For(entry, _typePixelSize, _folderStyle));
        var key = ImageKey.ForView(entry, _pixelSize, folderCoversEnabled && HasCoverProvider);
        var node = FindThumbnail(key, allowSmaller: true);
        if (node != null)
        {
            isThumbnail = !entry.IsDirectory;
            var tick = _renderTick;
            if (unchecked(tick - node.Value.LastTouchTick) >= 1000)
            {
                node.Value.LastTouchTick = tick;
                node.Value.LastUsed = DateTime.UtcNow;
                if (!ReferenceEquals(_lru.First, node))
                {
                    _lru.Remove(node);
                    _lru.AddFirst(node);
                }
            }
            return node.Value.Bitmap;
        }
        return _types.GetValueOrDefault(TypeKey.For(entry, _typePixelSize, _folderStyle));
    }

    public void UpdateVisible(IReadOnlyList<FileSystemEntry> entries, int pixelSize, int typePixelSize = 48,
        bool folderCoversEnabled = false, bool reuseSizes = false, int thumbnailDelayMs = 0)
    {
        _pixelSize = pixelSize;
        _typePixelSize = typePixelSize;
        _reuseSizes = reuseSizes;
        _thumbnailDelayMs = thumbnailDelayMs;
        var loadCovers = folderCoversEnabled && HasCoverProvider;
        _nextVisible.Clear();
        if (!TypeIconsOnly)
        {
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (ShowArchiveThumbnails || entry.ArchiveThumbnailVersion == null)
                    _nextVisible.Add(ImageKey.ForView(entry, pixelSize, loadCovers));
            }
        }
        var viewportChanged = !_visible.SetEquals(_nextVisible);
        (_visible, _nextVisible) = (_nextVisible, _visible);
        _nextVisible.Clear();
        _hasVisibleEntries = entries.Count > 0;
        if (_hasVisibleEntries) _lastVisibleUse = DateTime.UtcNow;
        if (viewportChanged && _coverSchedule != null)
        {
            _coverSchedule.Cancel();
            _coverSchedule = null;
        }
        CancelRequestsWhere(key => !_visible.Contains(key));
        _thumbnailQueue.Clear();
        _queuedKeys.Clear();
        _coversBuffer.Clear();
        var now = DateTime.UtcNow;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var type = TypeKey.For(entry, typePixelSize, _folderStyle);
            if (!_types.ContainsKey(type) && _pendingTypes.Add(type))
                _ = LoadTypeAsync(type, _lifetime);
            if (TypeIconsOnly || entry.IsCloudOnly || entry.IsCloudDownloading
                || !ShowArchiveThumbnails && entry.ArchiveThumbnailVersion != null) continue;
            var key = ImageKey.ForView(entry, pixelSize, loadCovers);
            if (key.IsFolderCover)
            {
                if (_coverSchedule == null && FindThumbnail(key) == null && !_requests.ContainsKey(key)
                    && (!_failed.TryGetValue(key, out var coverUntil) || coverUntil <= now))
                    _coversBuffer.Add(entry);
                continue;
            }
            if (FindThumbnail(key) != null || _requests.ContainsKey(key)
                || _failed.TryGetValue(key, out var until) && until > now) continue;
            if (string.IsNullOrEmpty(key.Source) && !key.IsFolderCover
                && (!CanRequestThumbnail(entry) || (ThumbnailPathProvider == null && ThumbnailProvider == null))) continue;
            if (_queuedKeys.Add(key))
                _thumbnailQueue.Enqueue((entry, key));
        }
        PumpThumbnailQueue();
        if (loadCovers && _coverSchedule == null && _coversBuffer.Count > 0)
        {
            var covers = _coversBuffer.ToArray();
            _coversBuffer.Clear();
            var schedule = new CancellationTokenSource();
            _coverSchedule = schedule;
            _ = ScheduleFolderCoversAsync(covers, pixelSize, schedule);
        }
        else
        {
            _coversBuffer.Clear();
        }
    }

    private void PumpThumbnailQueue()
    {
        if (!_workspaceVisible) return;
        var activeFileRequests = 0;
        foreach (var activeKey in _requests.Keys)
            if (!activeKey.IsFolderCover) activeFileRequests++;
        var now = DateTime.UtcNow;
        var delayMs = _thumbnailDelayMs;
        while (activeFileRequests < MaxConcurrentThumbnailRequests && _thumbnailQueue.Count > 0)
        {
            var (entry, key) = _thumbnailQueue.Dequeue();
            _queuedKeys.Remove(key);
            if (!_visible.Contains(key) || FindThumbnail(key) != null || _requests.ContainsKey(key)
                || _failed.TryGetValue(key, out var until) && until > now)
                continue;
            var cancellation = new CancellationTokenSource();
            _requests[key] = cancellation;
            activeFileRequests++;
            _ = LoadThumbnailAsync(entry, key, cancellation, delayMs);
        }
    }

    private async Task ScheduleFolderCoversAsync(FileSystemEntry[] entries, int pixels, CancellationTokenSource schedule)
    {
        try
        {
            await Task.Delay(180, schedule.Token);
            foreach (var entry in entries)
            {
                schedule.Token.ThrowIfCancellationRequested();
                var key = ImageKey.ForView(entry, pixels, true);
                if (!key.IsFolderCover || !_visible.Contains(key) || FindThumbnail(key) != null || _requests.ContainsKey(key)
                    || _failed.TryGetValue(key, out var until) && until > DateTime.UtcNow) continue;
                var request = new CancellationTokenSource();
                _requests[key] = request;
                _ = LoadThumbnailAsync(entry, key, request, 0);
                await Task.Delay(18, schedule.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_coverSchedule, schedule)) _coverSchedule = null;
            schedule.Dispose();
        }
    }

    private static readonly int[] PixelBuckets = [32, 64, 96, 128, 160, 192, 224, 256, 384, 512, 640];

    private LinkedListNode<CachedImage>? FindThumbnail(ImageKey key, bool allowSmaller = false)
    {
        if (_cache.TryGetValue(key, out var node)) return node;
        if (!_reuseSizes || _cache.Count == 0) return null;
        foreach (var pixels in PixelBuckets)
            if (pixels > key.Pixels && _cache.TryGetValue(key with { Pixels = pixels }, out node)) return node;
        if (allowSmaller)
            for (var i = PixelBuckets.Length - 1; i >= 0; i--)
                if (PixelBuckets[i] < key.Pixels && _cache.TryGetValue(key with { Pixels = PixelBuckets[i] }, out node)) return node;
        return null;
    }

    private async Task LoadTypeAsync(TypeKey key, int lifetime)
    {
        try
        {
            var bitmap = await Task.Run(async () =>
            {
                await DecodeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!key.IsDirectory) return SvgIconCache.GetFileIcon(key.Icon, key.Extension, key.Pixels);
                    return key.Icon.StartsWith("ai-", StringComparison.Ordinal)
                        ? SvgIconCache.GetAiIcon(key.Icon, key.Pixels)
                        : SvgIconCache.GetFolderIcon(key.Pixels, key.Style);
                }
                catch (Exception) { return (Bitmap?)null; }
                finally { DecodeGate.Release(); }
            });
            if (bitmap == null || lifetime != _lifetime) return;
            if (key.IsDirectory && !key.Icon.StartsWith("ai-", StringComparison.Ordinal) && key.Style != _folderStyle) return;
            // These bitmaps belong to SvgIconCache. Thumbnail eviction never disposes them.
            if (_types.Count >= 256) _types.Clear();
            _types[key] = bitmap;
            Changed?.Invoke();
        }
        catch (Exception) { /* The Fluent geometry remains available as a fallback. */ }
        finally { if (lifetime == _lifetime) _pendingTypes.Remove(key); }
    }

    private async Task LoadThumbnailAsync(FileSystemEntry entry, ImageKey key, CancellationTokenSource cancellation, int delayMs)
    {
        Bitmap? bitmap = null;
        var token = cancellation.Token;
        var coverProvider = FolderBitmapProvider;
        var provider = ThumbnailProvider;
        var pathProvider = ThumbnailPathProvider;
        try
        {
            // Scrolling past an entry cancels it before a Quick Look helper is queued.
            if (delayMs > 0)
                await Task.Delay(delayMs, token);
            bitmap = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                if (key.IsFolderCover && coverProvider != null)
                    return await coverProvider(entry, key.Pixels, token).ConfigureAwait(false);
                byte[]? bytes = null;
                if (key.IsFolderCover && FolderCoverProvider != null)
                {
                    var result = await FolderCoverProvider(entry, key.Pixels, token).ConfigureAwait(false);
                    bytes = result?.Bytes;
                }
                else if (!entry.IsCloudOnly && !entry.IsCloudDownloading && CanRequestThumbnail(entry))
                {
                    var loaded = await BoundedImageDecoder.LoadThumbnailAsync(
                        pathProvider == null ? null : () => pathProvider(entry, key.Pixels, token),
                        provider == null ? null : async () => (await provider(entry, key.Pixels, token).ConfigureAwait(false))?.Bytes,
                        key.Pixels, token).ConfigureAwait(false);
                    if (loaded != null) return loaded;
                }
                token.ThrowIfCancellationRequested();
                if (bytes is not { Length: > 0 } && !string.IsNullOrEmpty(key.Source))
                    return BoundedImageDecoder.DecodeSource(key.Source, key.Pixels, token);
                if (bytes is not { Length: > 0 }) return null;
                return BoundedImageDecoder.Decode(bytes, key.Pixels, token);
            }, token);
            if (!_workspaceVisible || token.IsCancellationRequested || !_requests.TryGetValue(key, out var active)
                || !ReferenceEquals(active, cancellation) || !_visible.Contains(key)) return;
            if (bitmap == null) { MarkFailed(key); return; }
            var decodedWidth = bitmap.PixelSize.Width;
            var decodedHeight = bitmap.PixelSize.Height;
            Add(key, bitmap);
            bitmap = null;
            if (!key.IsFolderCover && decodedWidth > 0 && decodedHeight > 0)
                ThumbnailDecoded?.Invoke(entry, decodedWidth, decodedHeight);
            Changed?.Invoke();
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            if (!token.IsCancellationRequested) MarkFailed(key);
        }
        finally
        {
            bitmap?.Dispose();
            if (_requests.TryGetValue(key, out var active) && ReferenceEquals(active, cancellation)) _requests.Remove(key);
            cancellation.Dispose();
            if (!key.IsFolderCover) PumpThumbnailQueue();
        }
    }

    private static bool CanRequestThumbnail(FileSystemEntry entry) => !entry.IsDirectory && !entry.IsVirtual
        && (Path.IsPathRooted(entry.FullPath) || entry.ArchiveThumbnailVersion != null);

    private void MarkFailed(ImageKey key)
    {
        if (_failed.Count >= 1024) _failed.Clear();
        _failed[key] = DateTime.UtcNow.Add(key.IsFolderCover ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(5));
    }

    public void InvalidateFolderCovers()
    {
        CancelFolderCoverRequests();
        _evictNodesBuffer.Clear();
        foreach (var node in _cache.Values)
            if (node.Value.Key.IsFolderCover) _evictNodesBuffer.Add(node);
        for (var i = 0; i < _evictNodesBuffer.Count; i++)
        {
            var node = _evictNodesBuffer[i];
            _lru.Remove(node);
            _cache.Remove(node.Value.Key);
            _bytes -= node.Value.Bytes;
            node.Value.Bitmap.Dispose();
        }
        _evictNodesBuffer.Clear();
        _failedKeysBuffer.Clear();
        foreach (var key in _failed.Keys)
            if (key.IsFolderCover) _failedKeysBuffer.Add(key);
        for (var i = 0; i < _failedKeysBuffer.Count; i++) _failed.Remove(_failedKeysBuffer[i]);
        _failedKeysBuffer.Clear();
        Changed?.Invoke();
    }

    public void CancelFolderCoverRequests()
    {
        _coverSchedule?.Cancel();
        _coverSchedule = null;
        CancelRequestsWhere(static key => key.IsFolderCover);
    }

    private void CancelRequestsWhere(Func<ImageKey, bool> predicate)
    {
        var useBuffer = !_cancellingKeys;
        var keys = useBuffer ? _cancelKeysBuffer : new List<ImageKey>();
        if (useBuffer)
        {
            _cancellingKeys = true;
            keys.Clear();
        }
        try
        {
            foreach (var key in _requests.Keys)
                if (predicate(key)) keys.Add(key);
            for (var i = 0; i < keys.Count; i++)
            {
                if (_requests.Remove(keys[i], out var cancellation))
                    cancellation.Cancel();
            }
        }
        finally
        {
            if (useBuffer)
            {
                keys.Clear();
                _cancellingKeys = false;
            }
        }
    }
    internal void SeedBitmap(FileSystemEntry entry, Bitmap bitmap) => Add(ImageKey.For(entry, _pixelSize), bitmap);

    private void Add(ImageKey key, Bitmap bitmap)
    {
        var bytes = (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4;
        if (_cache.TryGetValue(key, out var existing))
        {
            _lru.Remove(existing);
            _bytes -= existing.Value.Bytes;
            existing.Value.Bitmap.Dispose();
        }
        _cache[key] = _lru.AddFirst(new CachedImage(key, bitmap, bytes));
        _bytes += bytes;
        while (_bytes > MaxBytes && _lru.Last is { } last)
        {
            _cache.Remove(last.Value.Key);
            _lru.RemoveLast();
            _bytes -= last.Value.Bytes;
            last.Value.Bitmap.Dispose();
        }
    }

    public void Clear()
    {
        _lifetime++;
        _coverSchedule?.Cancel();
        _coverSchedule = null;
        foreach (var cancellation in _requests.Values) cancellation.Cancel();
        _requests.Clear();
        _thumbnailQueue.Clear();
        _queuedKeys.Clear();
        _visible.Clear();
        _hasVisibleEntries = false;
        foreach (var item in _lru) item.Bitmap.Dispose();
        _lru.Clear();
        _cache.Clear();
        _types.Clear();
        _pendingTypes.Clear();
        _failed.Clear();
        _bytes = 0;
    }

    public void TrimMemory(DateTime unusedBefore)
    {
        _evictNodesBuffer.Clear();
        foreach (var node in _cache.Values)
        {
            if (node.Value.LastUsed < unusedBefore
                && (!_workspaceVisible
                    || (!_visible.Contains(node.Value.Key)
                        && (!_reuseSizes || !_visible.Contains(node.Value.Key with { Pixels = _pixelSize })))))
            {
                _evictNodesBuffer.Add(node);
            }
        }
        for (var i = 0; i < _evictNodesBuffer.Count; i++)
        {
            var node = _evictNodesBuffer[i];
            _cache.Remove(node.Value.Key);
            _lru.Remove(node);
            _bytes -= node.Value.Bytes;
            node.Value.Bitmap.Dispose();
        }
        _evictNodesBuffer.Clear();
        if ((!_hasVisibleEntries || !_workspaceVisible) && _lastVisibleUse < unusedBefore)
        {
            _types.Clear();
            _failed.Clear();
        }
    }

    internal int EvictDirectory(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath)) return 0;
        var normalizedDir = NormalizeDirectoryPath(directoryPath);
        var prefix = NormalizeDirectoryPrefix(normalizedDir);
        var removed = 0;

        CancelRequestsWhere(key =>
            IsDirectEntryInDirectory(key.Path, normalizedDir, prefix)
            && (!_workspaceVisible
                || (!_visible.Contains(key)
                    && (!_reuseSizes || !_visible.Contains(key with { Pixels = _pixelSize })))));

        _evictNodesBuffer.Clear();
        foreach (var node in _cache.Values)
        {
            if (IsDirectEntryInDirectory(node.Value.Key.Path, normalizedDir, prefix)
                && (!_workspaceVisible
                    || (!_visible.Contains(node.Value.Key)
                        && (!_reuseSizes || !_visible.Contains(node.Value.Key with { Pixels = _pixelSize })))))
            {
                _evictNodesBuffer.Add(node);
            }
        }
        for (var i = 0; i < _evictNodesBuffer.Count; i++)
        {
            var node = _evictNodesBuffer[i];
            _cache.Remove(node.Value.Key);
            _lru.Remove(node);
            _bytes -= node.Value.Bytes;
            node.Value.Bitmap.Dispose();
            removed++;
        }
        _evictNodesBuffer.Clear();

        _failedKeysBuffer.Clear();
        foreach (var key in _failed.Keys)
            if (IsDirectEntryInDirectory(key.Path, normalizedDir, prefix)) _failedKeysBuffer.Add(key);
        for (var i = 0; i < _failedKeysBuffer.Count; i++) _failed.Remove(_failedKeysBuffer[i]);
        _failedKeysBuffer.Clear();

        return removed;
    }

    private static string NormalizeDirectoryPath(string directoryPath)
        => directoryPath == "/" ? "/" : directoryPath.TrimEnd('/', '\\');

    private static string NormalizeDirectoryPrefix(string normalizedDir)
        => normalizedDir == "/" ? "/" : normalizedDir + "/";

    private static bool IsDirectEntryInDirectory(string path, string normalizedDir, string prefix)
    {
        if (string.Equals(path, normalizedDir, StringComparison.Ordinal))
            return true;
        if (!path.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        return path.AsSpan(prefix.Length).IndexOfAny('/', '\\') < 0;
    }

    private readonly record struct TypeKey(string Icon, string Extension, bool IsDirectory, int Pixels, FolderPhotoCoverStyle Style)
    {
        public static TypeKey For(FileSystemEntry entry, int pixels, FolderPhotoCoverStyle style)
        {
            var source = entry.DetailsIconSource;
            var badge = source.IsDirectory ? "" : FileIconRenderer.GetBadgeExtension(source.IconKey, source.Extension);
            return new(source.IconKey, badge, source.IsDirectory, pixels,
                source.IsDirectory && !source.IconKey.StartsWith("ai-", StringComparison.Ordinal) ? style : FolderPhotoCoverStyle.Default);
        }
    }
    private readonly record struct ImageKey(string Path, DateTime Modified, long Size, string? Source, int Pixels,
        bool IsFolderCover, string? ArchiveVersion)
    {
        public static ImageKey For(FileSystemEntry e, int pixels) => ForView(e, pixels, false);
        public static ImageKey ForView(FileSystemEntry e, int pixels, bool folderCoversEnabled) => new(
            e.FullPath, e.LastModified, e.Size,
            string.IsNullOrWhiteSpace(e.ThumbnailUrl) ? e.IconUrl : e.ThumbnailUrl, pixels,
            folderCoversEnabled && e.IsFolder && e.IsReadable && !e.IsSymbolicLink && !e.IsVirtual
                && System.IO.Path.IsPathFullyQualified(e.FullPath) && e.DetailsIconSource.IsDirectory,
            e.ArchiveThumbnailVersion);
    }
    private sealed record CachedImage(ImageKey Key, Bitmap Bitmap, long Bytes)
    {
        public DateTime LastUsed = DateTime.UtcNow;
        public long LastTouchTick = Environment.TickCount64;
    }
}
