using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Zero-GC viewport image manager ported from legacy <c>Controls/FastFileListImages.cs</c>.
/// Value-type keys, strong type-icon cache, bounded LRU thumbnail cache with 1s throttled touch,
/// negative failure cache, double-buffered visible sets, scroll debounce, and off-screen cancellation.
/// </summary>
internal sealed class FastFileListImages : IIdleMemoryCache, IMemoryDiagnosticSource
{
    private const long MaxBytes = 48L * 1024 * 1024;
    private const int MaxEntries = 512;
    private const int MaxTypeEntries = 256;
    private const int MaxFailedEntries = 1024;
    private const int MaxConcurrentThumbnailRequests = 8;
    private static readonly int[] PixelBuckets = [32, 64, 96, 128, 160, 192, 224, 256, 384, 512, 640];
    private static readonly SemaphoreSlim DecodeGate = new(4, 4);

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
    private readonly ConcurrentQueue<(TypeKey Key, int Lifetime, Bitmap? Bitmap)> _completedTypes = new();
    private readonly ConcurrentQueue<(FileSystemEntry Entry, ImageKey Key, CancellationTokenSource Cts, Bitmap? Bitmap, bool Failed)> _completedThumbs = new();
    private int _drainScheduled;
    private bool _hasVisibleEntries;
    private int _pixelSize = 64;
    private int _typePixelSize = 48;
    private bool _reuseSizes = true;
    private int _thumbnailDelayMs;
    private long _renderTick = Environment.TickCount64;
    private bool _workspaceVisible = true;
    private bool _disposed;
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
            var removeKeys = _types.Keys.Where(static k => k.IsDirectory && !k.Icon.StartsWith("ai-", StringComparison.Ordinal)).ToArray();
            for (var i = 0; i < removeKeys.Length; i++)
                _types.Remove(removeKeys[i]);
        }
    }

    public IThumbnailService? ThumbnailService { get; set; }
    public Func<FileSystemEntry, int, CancellationToken, Task<Bitmap?>>? FolderBitmapProvider { get; set; }
    internal bool TypeIconsOnly { get; set; }
    internal bool ShowArchiveThumbnails { get; set; } = true;
    internal bool HasCoverProvider => FolderBitmapProvider != null;
    public event Action? Changed;
    public event Action<FileSystemEntry, int, int>? ThumbnailDecoded;

    internal int PendingCount => _requests.Count + _queuedKeys.Count;
    internal long CachedBytes => _bytes;
    internal int CachedThumbnailCount => _cache.Count;
    internal int CachedTypeIconCount => _types.Count;
    internal int FailedCount => _failed.Count;

    public FastFileListImages()
    {
        MemoryCacheMaintenance.Register(this);
        MemoryDiagnostics.Register(this);
    }

    public MemoryDiagnosticState GetMemoryState()
        => new("file-list-images", _cache.Count, _bytes, _requests.Count);

    internal void BeginRenderTick() => _renderTick = Environment.TickCount64;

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

        CancelFolderCoverRequests();
        _thumbnailQueue.Clear();
        _queuedKeys.Clear();
        foreach (var cancellation in _requests.Values)
            cancellation.Cancel();
        _requests.Clear();
    }

    /// <summary>
    /// Fast, allocation-free lookup used directly during <c>PaintCore</c>.
    /// Performs zero I/O, zero string interpolation, and zero synchronous SVG rasterization.
    /// </summary>
    internal Bitmap? Get(FileSystemEntry entry, bool folderCoversEnabled, out bool isThumbnail)
    {
        isThumbnail = false;
        var canCover = folderCoversEnabled && HasCoverProvider;
        if (!TypeIconsOnly && !entry.IsCloudOnly && (ShowArchiveThumbnails || entry.ArchiveThumbnailVersion == null))
        {
            var key = ImageKey.ForView(entry, _pixelSize, canCover);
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
        }
        var typeKey = TypeKey.For(entry, _typePixelSize, _folderStyle);
        if (_types.TryGetValue(typeKey, out var cachedType))
            return cachedType;
        if (TryGetGlobalCachedTypeIcon(typeKey, out var globalIcon))
        {
            if (_types.Count >= MaxTypeEntries) _types.Clear();
            _types[typeKey] = globalIcon;
            return globalIcon;
        }
        return null;
    }

    private static bool TryGetGlobalCachedTypeIcon(TypeKey key, out Bitmap bitmap)
    {
        if (!key.IsDirectory)
            return SvgIconCache.TryGetCachedFileIcon(key.Icon, key.Extension, key.Pixels, out bitmap);
        return key.Icon.StartsWith("ai-", StringComparison.Ordinal)
            ? SvgIconCache.TryGetCachedAiIcon(key.Icon, key.Pixels, out bitmap)
            : SvgIconCache.TryGetCachedFolderIcon(key.Pixels, key.Style, out bitmap);
    }

    /// <summary>
    /// Checks cached thumbnail without triggering async work (for tests / aspect-ratio seeding).
    /// </summary>
    internal Bitmap? TryGetCached(FileSystemEntry entry, int pixelSize, bool folderCoversEnabled)
    {
        var key = ImageKey.ForView(entry, pixelSize, folderCoversEnabled && HasCoverProvider);
        if (FindThumbnail(key, allowSmaller: true) is { } thumb)
            return thumb.Value.Bitmap;
        return _types.GetValueOrDefault(TypeKey.For(entry, Math.Clamp(pixelSize, 48, 256), _folderStyle));
    }

    internal double? TryGetCachedRatio(FileSystemEntry entry)
    {
        if (entry.IsDirectory || entry.IsVirtual) return null;
        var key = ImageKey.ForView(entry, _pixelSize, folderCoversEnabled: false);
        var node = FindThumbnail(key, allowSmaller: true);
        if (node == null) return null;
        var size = node.Value.Bitmap.PixelSize;
        return size.Width > 0 && size.Height > 0 ? (double)size.Width / size.Height : null;
    }

    internal void UpdateVisible(
        IReadOnlyList<FileSystemEntry> entries,
        int pixelSize,
        int typePixelSize = 48,
        bool folderCoversEnabled = false,
        bool reuseSizes = true,
        int thumbnailDelayMs = 0)
    {
        if (_disposed) return;
        _pixelSize = NormalizeBucket(pixelSize);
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
                    _nextVisible.Add(ImageKey.ForView(entry, _pixelSize, loadCovers));
            }
        }
        var viewportChanged = !_visible.SetEquals(_nextVisible);
        (_visible, _nextVisible) = (_nextVisible, _visible);
        _nextVisible.Clear();

        _hasVisibleEntries = entries.Count > 0;
        if (_hasVisibleEntries) _lastVisibleUse = DateTime.UtcNow;

        if (viewportChanged)
            CancelFolderCoverRequests();

        CancelRequestsWhere(key => !_visible.Contains(key));
        _thumbnailQueue.Clear();
        _queuedKeys.Clear();
        _coversBuffer.Clear();

        var now = DateTime.UtcNow;
        var thumbSvc = ThumbnailService;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var type = TypeKey.For(entry, typePixelSize, _folderStyle);
            if (!_types.ContainsKey(type))
            {
                if (TryGetGlobalCachedTypeIcon(type, out var cachedIcon))
                {
                    if (_types.Count >= MaxTypeEntries) _types.Clear();
                    _types[type] = cachedIcon;
                }
                else if (_pendingTypes.Add(type))
                {
                    _ = LoadTypeAsync(type, _lifetime);
                }
            }

            if (TypeIconsOnly || entry.IsCloudOnly || entry.IsCloudDownloading
                || (!ShowArchiveThumbnails && entry.ArchiveThumbnailVersion != null))
                continue;

            var key = ImageKey.ForView(entry, _pixelSize, loadCovers);
            if (key.IsFolderCover)
            {
                if (_coverSchedule == null && FindThumbnail(key) == null && !_requests.ContainsKey(key)
                    && (!_failed.TryGetValue(key, out var coverUntil) || coverUntil <= now))
                    _coversBuffer.Add(entry);
                continue;
            }

            if (FindThumbnail(key) != null || _requests.ContainsKey(key)
                || (_failed.TryGetValue(key, out var until) && until > now))
                continue;

            if (!CanRequestThumbnail(entry, thumbSvc))
                continue;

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
            _ = ScheduleFolderCoversAsync(covers, _pixelSize, schedule);
        }
        else
        {
            _coversBuffer.Clear();
        }
    }

    private static int NormalizeBucket(int px)
    {
        for (var i = 0; i < PixelBuckets.Length; i++)
            if (PixelBuckets[i] >= px) return PixelBuckets[i];
        return PixelBuckets[^1];
    }

    private static bool CanRequestThumbnail(FileSystemEntry entry, IThumbnailService? thumbnailService)
    {
        if (thumbnailService == null || entry.IsDirectory || entry.IsVirtual || entry.IsCloudOnly || entry.IsCloudDownloading)
            return false;
        if (!Path.IsPathRooted(entry.FullPath) && entry.ArchiveThumbnailVersion == null)
            return false;
        var ext = string.IsNullOrEmpty(entry.Extension) ? Path.GetExtension(entry.Name) : entry.Extension;
        return MacThumbnailService.SupportsThumbnailExtension(ext) || thumbnailService.IsImageFile(ext);
    }

    private void PumpThumbnailQueue()
    {
        if (_disposed || !_workspaceVisible) return;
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
                || (_failed.TryGetValue(key, out var until) && until > now))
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
            await Task.Delay(180, schedule.Token).ConfigureAwait(false);
            foreach (var entry in entries)
            {
                schedule.Token.ThrowIfCancellationRequested();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (_disposed || schedule.IsCancellationRequested) return;
                    var key = ImageKey.ForView(entry, pixels, true);
                    if (!key.IsFolderCover || !_visible.Contains(key) || FindThumbnail(key) != null || _requests.ContainsKey(key)
                        || (_failed.TryGetValue(key, out var until) && until > DateTime.UtcNow))
                        return;
                    var request = new CancellationTokenSource();
                    _requests[key] = request;
                    _ = LoadThumbnailAsync(entry, key, request, 0);
                });
                await Task.Delay(18, schedule.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_coverSchedule, schedule)) _coverSchedule = null;
                schedule.Dispose();
            });
        }
    }

    private LinkedListNode<CachedImage>? FindThumbnail(ImageKey key, bool allowSmaller = false)
    {
        if (_cache.TryGetValue(key, out var node)) return node;
        if (!_reuseSizes || _cache.Count == 0) return null;
        for (var i = 0; i < PixelBuckets.Length; i++)
        {
            var pixels = PixelBuckets[i];
            if (pixels > key.Pixels && _cache.TryGetValue(key with { Pixels = pixels }, out node))
                return node;
        }
        if (allowSmaller)
        {
            for (var i = PixelBuckets.Length - 1; i >= 0; i--)
            {
                var pixels = PixelBuckets[i];
                if (pixels < key.Pixels && _cache.TryGetValue(key with { Pixels = pixels }, out node))
                    return node;
            }
        }
        return null;
    }

    private async Task LoadTypeAsync(TypeKey key, int lifetime)
    {
        Bitmap? bitmap = null;
        try
        {
            bitmap = await Task.Run(async () =>
            {
                await DecodeGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!key.IsDirectory)
                        return SvgIconCache.GetFileIcon(key.Icon, key.Extension, key.Pixels);
                    return key.Icon.StartsWith("ai-", StringComparison.Ordinal)
                        ? SvgIconCache.GetAiIcon(key.Icon, key.Pixels)
                        : SvgIconCache.GetFolderIcon(key.Pixels, key.Style);
                }
                catch { return (Bitmap?)null; }
                finally { DecodeGate.Release(); }
            }).ConfigureAwait(false);
        }
        catch { }
        finally
        {
            _completedTypes.Enqueue((key, lifetime, bitmap));
            ScheduleDrain();
        }
    }

    private async Task LoadThumbnailAsync(FileSystemEntry entry, ImageKey key, CancellationTokenSource cancellation, int delayMs)
    {
        var token = cancellation.Token;
        var coverProvider = FolderBitmapProvider;
        var thumbSvc = ThumbnailService;
        Bitmap? bitmap = null;
        var failed = false;
        try
        {
            // Fast scrolling cancels off-screen entries before touching Quick Look or disk.
            if (delayMs > 0)
                await Task.Delay(delayMs, token).ConfigureAwait(false);

            bitmap = await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                if (key.IsFolderCover && coverProvider != null)
                    return await coverProvider(entry, key.Pixels, token).ConfigureAwait(false);
                if (thumbSvc != null && !entry.IsCloudOnly && !entry.IsCloudDownloading)
                    return await thumbSvc.GetThumbnailBitmapAsync(entry.FullPath, key.Pixels, token).ConfigureAwait(false);
                return null;
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!token.IsCancellationRequested)
                failed = true;
        }
        finally
        {
            _completedThumbs.Enqueue((entry, key, cancellation, bitmap, failed));
            ScheduleDrain();
        }
    }

    private void ScheduleDrain()
    {
        if (_disposed || Interlocked.CompareExchange(ref _drainScheduled, 1, 0) != 0)
            return;
        Dispatcher.UIThread.Post(DrainCompletions);
    }

    private void DrainCompletions()
    {
        Interlocked.Exchange(ref _drainScheduled, 0);
        if (_disposed)
        {
            while (_completedTypes.TryDequeue(out _)) { }
            while (_completedThumbs.TryDequeue(out var discarded)) discarded.Cts.Dispose();
            return;
        }

        var anyChanged = false;
        while (_completedTypes.TryDequeue(out var item))
        {
            if (item.Lifetime == _lifetime)
            {
                _pendingTypes.Remove(item.Key);
                if (item.Bitmap != null
                    && (!item.Key.IsDirectory || item.Key.Icon.StartsWith("ai-", StringComparison.Ordinal) || item.Key.Style == _folderStyle))
                {
                    if (_types.Count >= MaxTypeEntries) _types.Clear();
                    _types[item.Key] = item.Bitmap;
                    anyChanged = true;
                }
            }
        }

        var anyThumbFinished = false;
        while (_completedThumbs.TryDequeue(out var item))
        {
            if (_requests.TryGetValue(item.Key, out var active) && ReferenceEquals(active, item.Cts))
                _requests.Remove(item.Key);

            var cancelled = false;
            try { cancelled = item.Cts.IsCancellationRequested; }
            catch { cancelled = true; }
            finally { item.Cts.Dispose(); }

            if (!item.Key.IsFolderCover)
                anyThumbFinished = true;

            if (!_workspaceVisible || cancelled || !_visible.Contains(item.Key))
                continue;

            if (item.Failed || item.Bitmap == null)
            {
                MarkFailed(item.Key);
                continue;
            }

            var pw = item.Bitmap.PixelSize.Width;
            var ph = item.Bitmap.PixelSize.Height;
            Add(item.Key, item.Bitmap);
            if (!item.Key.IsFolderCover)
            {
                var cachePx = item.Key.Pixels >= 192 ? 256 : item.Key.Pixels >= 96 ? 128 : 48;
                BoundedBitmapLruCache.SharedThumbnails.Set($"{item.Key.Path}:{cachePx}", item.Bitmap);
                if (pw > 0 && ph > 0)
                    ThumbnailDecoded?.Invoke(item.Entry, pw, ph);
            }
            anyChanged = true;
        }

        if (anyThumbFinished)
            PumpThumbnailQueue();

        if (anyChanged)
            Changed?.Invoke();
    }

    private void Add(ImageKey key, Bitmap bitmap)
    {
        var bytes = Math.Max(1L, (long)bitmap.PixelSize.Width * bitmap.PixelSize.Height * 4L + 128L);
        if (_cache.TryGetValue(key, out var existing))
        {
            _lru.Remove(existing);
            _bytes -= existing.Value.Bytes;
            _cache.Remove(key);
        }
        _cache[key] = _lru.AddFirst(new CachedImage(key, bitmap, bytes));
        _bytes += bytes;
        while ((_bytes > MaxBytes || _cache.Count > MaxEntries) && _lru.Last is { } oldest)
        {
            _cache.Remove(oldest.Value.Key);
            _lru.RemoveLast();
            _bytes -= oldest.Value.Bytes;
        }
    }

    private void MarkFailed(ImageKey key)
    {
        if (_failed.Count >= MaxFailedEntries) _failed.Clear();
        _failed[key] = DateTime.UtcNow.Add(key.IsFolderCover ? TimeSpan.FromMinutes(2) : TimeSpan.FromMinutes(5));
    }

    private void CancelRequestsWhere(Func<ImageKey, bool> predicate)
    {
        if (_cancellingKeys || _requests.Count == 0) return;
        _cancellingKeys = true;
        try
        {
            _cancelKeysBuffer.Clear();
            foreach (var key in _requests.Keys)
                if (predicate(key)) _cancelKeysBuffer.Add(key);
            for (var i = 0; i < _cancelKeysBuffer.Count; i++)
            {
                var key = _cancelKeysBuffer[i];
                if (_requests.Remove(key, out var cts))
                    cts.Cancel();
            }
            _cancelKeysBuffer.Clear();
        }
        finally
        {
            _cancellingKeys = false;
        }
    }

    private void CancelFolderCoverRequests()
    {
        var schedule = _coverSchedule;
        _coverSchedule = null;
        schedule?.Cancel();
        CancelRequestsWhere(static key => key.IsFolderCover);
    }

    public void EvictPath(string fullPath)
    {
        if (string.IsNullOrEmpty(fullPath)) return;
        CancelRequestsWhere(key => string.Equals(key.Path, fullPath, StringComparison.Ordinal));
        _evictNodesBuffer.Clear();
        foreach (var node in _cache.Values)
            if (string.Equals(node.Value.Key.Path, fullPath, StringComparison.Ordinal))
                _evictNodesBuffer.Add(node);
        for (var i = 0; i < _evictNodesBuffer.Count; i++)
        {
            var node = _evictNodesBuffer[i];
            _lru.Remove(node);
            _cache.Remove(node.Value.Key);
            _bytes -= node.Value.Bytes;
        }
        _evictNodesBuffer.Clear();

        _failedKeysBuffer.Clear();
        foreach (var key in _failed.Keys)
            if (string.Equals(key.Path, fullPath, StringComparison.Ordinal))
                _failedKeysBuffer.Add(key);
        for (var i = 0; i < _failedKeysBuffer.Count; i++)
            _failed.Remove(_failedKeysBuffer[i]);
        _failedKeysBuffer.Clear();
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
        }
        _evictNodesBuffer.Clear();

        _failedKeysBuffer.Clear();
        foreach (var key in _failed.Keys)
            if (key.IsFolderCover) _failedKeysBuffer.Add(key);
        for (var i = 0; i < _failedKeysBuffer.Count; i++)
            _failed.Remove(_failedKeysBuffer[i]);
        _failedKeysBuffer.Clear();
    }

    public void Clear()
    {
        _lifetime++;
        CancelFolderCoverRequests();
        _thumbnailQueue.Clear();
        _queuedKeys.Clear();
        foreach (var cts in _requests.Values)
            cts.Cancel();
        _requests.Clear();
        _visible.Clear();
        _nextVisible.Clear();
        _cache.Clear();
        _lru.Clear();
        _bytes = 0;
        _failed.Clear();
        _pendingTypes.Clear();
        _types.Clear();
        _hasVisibleEntries = false;
    }

    public void TrimMemory(DateTime unusedBefore)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => { if (!_disposed) TrimMemory(unusedBefore); });
            return;
        }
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
        }
        _evictNodesBuffer.Clear();

        if ((!_hasVisibleEntries || !_workspaceVisible) && _lastVisibleUse < unusedBefore)
        {
            _types.Clear();
            _failed.Clear();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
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
