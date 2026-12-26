using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Services.Search;
using Microsoft.Data.Sqlite;

namespace MacExplorer.Services.Impl;

/// <summary>
/// Persistent, default-OFF, single-threaded ultra-low-priority folder size calculator with
/// OS background thread mode, CPU/I/O duty-cycle pacing, foreground yielding, and smart invalidation:
/// - Large-scale changes (&gt;= threshold count or ratio) trigger debounced recomputation.
/// - Small-scale changes keep serving cached values and only recompute after sitting stale for hours.
/// </summary>
public sealed class FolderSizeService : IFolderSizeService, IDisposable
{
    private const int MaxMemoryEntries = 20_000;
    private const int EntriesPerSlice = 128;
    private const int ForegroundYieldMs = 1_500;
    private const int MaintenanceIntervalMs = 10 * 60 * 1000;
    private const int DirtyFlushIntervalMs = 15_000;
    private const int UiNotifyDebounceMs = 350;
    private const int PersistedStateFresh = 0;
    private const int PersistedStateDirty = 1;
    private const long ErrorCacheTtlTicks = 60 * TimeSpan.TicksPerSecond;
    private const long EverythingParentCacheTtlTicks = 60 * TimeSpan.TicksPerSecond;
    private const int MaxEverythingParentEntries = 512;

    private readonly DatabaseConnectionFactory? _dbFactory;
    private readonly ISettingsService? _settings;
    private readonly IExternalFilenameIndex? _everything;
    private readonly TimeProvider _timeProvider;
    private readonly DirectoryAccess _access;
    private readonly object _legacyViewportOwner = new();

    private sealed class ViewportRegistration(HashSet<string> paths, CancellationTokenSource cts)
    {
        public HashSet<string> Paths { get; } = paths;
        public CancellationTokenSource Cts { get; } = cts;
        private int _disposed;

        public void CancelSafely()
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            try { Cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Cts.Dispose();
        }
    }

    private readonly ConcurrentDictionary<string, CacheRecord> _cache = new(PlatformPath.Comparer);
    private readonly ConcurrentDictionary<string, long> _everythingQueriedParents = new(PlatformPath.Comparer);
    private readonly Dictionary<object, ViewportRegistration> _viewports = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<string> _viewportWork = new(PlatformPath.Comparer);
    // Intentionally not disposed on shutdown so in-flight waiters never hit ObjectDisposedException.
    private readonly SemaphoreSlim _hydrateGate = new(1, 1);
    private CancellationTokenSource? _activeWalk;
    private string? _walkingPath;
    private readonly object _queueGate = new();
    private readonly LinkedList<string> _queue = new();
    private readonly Dictionary<string, LinkedListNode<string>> _queuedNodes = new(PlatformPath.Comparer);
    private readonly Dictionary<string, long> _bulkDueTicks = new(PlatformPath.Comparer);
    private readonly HashSet<string> _dirtyPersistSet = new(PlatformPath.Comparer);
    private readonly HashSet<string> _pendingUiNotify = new(PlatformPath.Comparer);
    private int _workerCount;
    private readonly ManualResetEventSlim _workSignal = new(false);

    private Thread? _workerThread;
    private CancellationTokenSource? _workerCts;
    private Timer? _maintenanceTimer;
    private Timer? _uiNotifyTimer;
    private long _foregroundQuietUntilUtcTicks;
    private string? _activePath;
    private int _disposed;
    private bool _isEnabled;
    private long _lastDirtyFlushTick;
    private int _dirtyCounterSinceFlush;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public static Func<bool>? PlatformEnterBackgroundMode { get; set; }
    public static Action? PlatformLeaveBackgroundMode { get; set; }

    public event Action<IReadOnlyList<string>>? SizesUpdated;
    public event Action? StateChanged;

    private sealed class CacheRecord
    {
        public string Path = string.Empty;
        public long Bytes;
        public int FileCount;
        public int DirCount;
        public bool IsComplete;
        public FolderSizeSource Source;
        public long ComputedAtUtcTicks;
        public long? FirstDirtyAtUtcTicks;
        public long? LastDirtyAtUtcTicks;
        public int PendingChangeCount;
        public FolderSizeState State;
        public long LastAccessTicks;

        public int ItemCount => FileCount + DirCount;
        public FolderSizeSnapshot ToSnapshot() => new(
            State == FolderSizeState.Error ? null : Bytes,
            FileCount,
            DirCount,
            IsComplete,
            State,
            Source,
            ComputedAtUtcTicks > 0 ? new DateTimeOffset(ComputedAtUtcTicks, TimeSpan.Zero) : null,
            PendingChangeCount);
    }

    public FolderSizeService(
        DatabaseConnectionFactory? dbFactory = null,
        ISettingsService? settings = null,
        IExternalFilenameIndex? everything = null,
        TimeProvider? timeProvider = null)
    {
        _dbFactory = dbFactory;
        _settings = settings;
        _everything = everything;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _access = DirectoryAccess.Current;
        _isEnabled = FolderSizeSettings.IsEnabled(_settings);
        if (_isEnabled)
            StartBackgroundInfra();
    }

    public bool IsEnabled => Volatile.Read(ref _isEnabled);

    public void ReloadSettings()
    {
        var next = FolderSizeSettings.IsEnabled(_settings);
        var prev = Volatile.Read(ref _isEnabled);
        if (next == prev) return;
        Volatile.Write(ref _isEnabled, next);
        if (next)
            StartBackgroundInfra();
        else
            StopBackgroundInfra();
        StateChanged?.Invoke();
    }

    private bool IsRecordUsable(CacheRecord rec, long nowTicks)
        => rec.State != FolderSizeState.Error || nowTicks - rec.ComputedAtUtcTicks < ErrorCacheTtlTicks;

    public FolderSizeSnapshot GetCached(string path)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(path))
            return FolderSizeSnapshot.Empty;
        var norm = NormalizePath(path);
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        if (_cache.TryGetValue(norm, out var rec))
        {
            if (!IsRecordUsable(rec, nowTicks))
            {
                _cache.TryRemove(new KeyValuePair<string, CacheRecord>(norm, rec));
                return FolderSizeSnapshot.Empty;
            }
            rec.LastAccessTicks = nowTicks;
            return rec.ToSnapshot();
        }
        return FolderSizeSnapshot.Empty;
    }

    public void HydrateCache(IReadOnlyList<string> folderPaths)
    {
        if (!IsEnabled || _dbFactory == null || folderPaths.Count == 0)
            return;

        var missing = new List<string>(folderPaths.Count);
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        foreach (var p in folderPaths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            var norm = NormalizePath(p);
            if (_cache.TryGetValue(norm, out var existing))
            {
                if (IsRecordUsable(existing, nowTicks))
                {
                    existing.LastAccessTicks = nowTicks;
                    continue;
                }
                _cache.TryRemove(new KeyValuePair<string, CacheRecord>(norm, existing));
            }
            missing.Add(norm);
        }

        if (missing.Count == 0) return;
        LoadFromSqlite(missing);
    }

    public void RequestVisible(string parentDirectory, IReadOnlyList<string> childFolderPaths)
        => _ = RequestViewportAsync(_legacyViewportOwner, parentDirectory, childFolderPaths, default);

    public void ReleaseViewport(object owner)
    {
        ViewportRegistration? removed;
        lock (_queueGate)
        {
            if (!_viewports.Remove(owner, out removed)) return;
            PruneViewportWork(removed.Paths);
        }
        removed.CancelSafely();
    }

    private void PruneViewportWork(HashSet<string>? removedPaths, HashSet<string>? replacementPaths = null)
    {
        if (removedPaths == null || removedPaths.Count == 0 || _viewportWork.Count == 0)
            return;

        foreach (var path in removedPaths)
        {
            if (replacementPaths != null && replacementPaths.Contains(path)) continue;
            if (!_viewportWork.Contains(path)) continue;
            var stillNeeded = false;
            foreach (var registration in _viewports.Values)
            {
                if (registration.Paths.Contains(path))
                {
                    stillNeeded = true;
                    break;
                }
            }
            if (stillNeeded) continue;
            if (_queuedNodes.Remove(path, out var node))
                _queue.Remove(node);
            if (PlatformPath.PathsEqual(_walkingPath, path)) _activeWalk?.Cancel();
            _viewportWork.Remove(path);
        }
    }

    private string[] CollectMissing(IEnumerable<string> paths, long nowTicks)
    {
        List<string>? missing = null;
        foreach (var path in paths)
        {
            if (_cache.TryGetValue(path, out var rec))
            {
                if (IsRecordUsable(rec, nowTicks)) continue;
                _cache.TryRemove(new KeyValuePair<string, CacheRecord>(path, rec));
            }
            (missing ??= []).Add(path);
        }
        return missing == null ? [] : missing.ToArray();
    }

    public async Task RequestViewportAsync(object owner, string parent, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (!IsEnabled || IsDisposed) return;
        var network = FolderSizeSettings.IncludeNetwork(_settings);
        var visible = new HashSet<string>(PlatformPath.Comparer);
        foreach (var path in paths)
            if (IsEligiblePath(path, network)) visible.Add(NormalizePath(path));

        ViewportRegistration? previous = null;
        ViewportRegistration registration;
        CancellationToken token;
        lock (_queueGate)
        {
            if (IsDisposed || _workerCts == null || ct.IsCancellationRequested) return;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _workerCts.Token);
            registration = new ViewportRegistration(visible, linked);
            if (_viewports.TryGetValue(owner, out previous))
                _viewports[owner] = registration;
            else
                _viewports.Add(owner, registration);
            token = linked.Token;
            PruneViewportWork(previous?.Paths, visible);
        }
        previous?.CancelSafely();

        try
        {
            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            string[] missing;
            // Hold _hydrateGate strictly around SQLite batch hydration so slow Everything IPC never blocks other tabs.
            await _hydrateGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                missing = CollectMissing(visible, nowTicks);
                if (missing.Length == 0) return;
                await Task.Run(() => HydrateCache(missing), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
            finally { _hydrateGate.Release(); }

            nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            var loaded = new List<string>(missing.Length);
            var stillMissing = new List<string>(missing.Length);
            foreach (var path in missing)
            {
                if (_cache.TryGetValue(path, out var rec) && IsRecordUsable(rec, nowTicks))
                    loaded.Add(path);
                else
                    stillMissing.Add(path);
            }
            if (loaded.Count > 0) QueueUiNotify(loaded);
            if (stillMissing.Count == 0) return;

            if (_everything != null && IsEligiblePath(parent, false))
            {
                var parentKey = NormalizePath(parent);
                var recentlyQueried = _everythingQueriedParents.TryGetValue(parentKey, out var queriedAtTicks)
                    && nowTicks - queriedAtTicks < EverythingParentCacheTtlTicks;
                if (!recentlyQueried)
                {
                    var supportsFolderSizes = await Task.Run(() => _everything.Probe().SupportsFolderSizes, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    if (supportsFolderSizes)
                        await TryPopulateFromEverythingAsync(parentKey, visible, token).ConfigureAwait(false);
                    else
                        RecordEverythingParentChecked(parentKey);
                }
            }
            if (FolderSizeSettings.GetPolicy(_settings) == FolderSizeUpdatePolicy.ManualOnly) return;

            nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            lock (_queueGate)
            {
                if (token.IsCancellationRequested || IsDisposed || !_viewports.TryGetValue(owner, out var current)
                    || !ReferenceEquals(current, registration)) return;
                for (int i = stillMissing.Count - 1; i >= 0; i--)
                {
                    var path = stillMissing[i];
                    if ((_cache.TryGetValue(path, out var rec) && IsRecordUsable(rec, nowTicks))
                        || (PlatformPath.PathsEqual(_walkingPath, path) && _activeWalk?.IsCancellationRequested == false)
                        || _queuedNodes.ContainsKey(path)) continue;
                    _viewportWork.Add(path);
                    _queuedNodes[path] = _queue.AddFirst(path);
                }
                _workSignal.Set();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { registration.Dispose(); }
    }

    private void RecordEverythingParentChecked(string parentKey)
    {
        if (_everythingQueriedParents.Count >= MaxEverythingParentEntries)
            PruneExpiredEverythingParents(_timeProvider.GetUtcNow().UtcTicks);
        _everythingQueriedParents[parentKey] = _timeProvider.GetUtcNow().UtcTicks;
    }

    private void PruneExpiredEverythingParents(long nowTicks)
    {
        foreach (var (key, ticks) in _everythingQueriedParents)
        {
            if (nowTicks - ticks >= EverythingParentCacheTtlTicks)
                _everythingQueriedParents.TryRemove(new KeyValuePair<string, long>(key, ticks));
        }
        if (_everythingQueriedParents.Count >= MaxEverythingParentEntries)
            _everythingQueriedParents.Clear();
    }

    private async Task TryPopulateFromEverythingAsync(string parentKey, HashSet<string> expectedChildren, CancellationToken token)
    {
        try
        {
            var items = await _everything!.TryGetDirectChildFolderSizesAsync(parentKey, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RecordEverythingParentChecked(parentKey);
            if (items == null || items.Count == 0) return;
            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            var updated = new List<string>(expectedChildren.Count);
            var recordsToPersist = new List<CacheRecord>(expectedChildren.Count);
            foreach (var item in items)
            {
                var norm = NormalizePath(item.Path);
                if (!expectedChildren.Contains(norm)) continue;
                var rec = new CacheRecord
                {
                    Path = norm,
                    Bytes = Math.Max(0, item.Bytes),
                    IsComplete = true,
                    Source = FolderSizeSource.Everything,
                    ComputedAtUtcTicks = nowTicks,
                    State = FolderSizeState.Cached,
                    LastAccessTicks = nowTicks
                };
                _cache[norm] = rec;
                recordsToPersist.Add(rec);
                updated.Add(norm);
            }
            PersistRecords(recordsToPersist);
            if (updated.Count > 0) QueueUiNotify(updated);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Cache negative lookup briefly so scrolling doesn't storm Everything IPC on errors.
            if (!token.IsCancellationRequested)
                RecordEverythingParentChecked(parentKey);
        }
    }

    public async Task<DirectorySizeResult> CalculateImmediateAsync(string path, CancellationToken ct = default)
    {
        var norm = NormalizePath(path);
        if (IsEnabled)
        {
            HydrateCache([norm]);
            if (_cache.TryGetValue(norm, out var cached)
                && cached.State == FolderSizeState.Cached
                && cached.Source != FolderSizeSource.Walk)
            {
                return new DirectorySizeResult(cached.Bytes, cached.IsComplete);
            }
            if (_cache.TryGetValue(norm, out cached) && cached.State == FolderSizeState.Cached)
            {
                return new DirectorySizeResult(cached.Bytes, cached.IsComplete);
            }
        }

        var result = await DirectorySizeCalculator.CalculateAsync(norm, ct).ConfigureAwait(false);
        if (IsEnabled && !IsVirtualOrSpecial(norm))
        {
            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            var rec = new CacheRecord
            {
                Path = norm,
                Bytes = result.Bytes,
                IsComplete = result.IsComplete,
                Source = FolderSizeSource.Walk,
                ComputedAtUtcTicks = nowTicks,
                State = result.IsComplete ? FolderSizeState.Cached : FolderSizeState.Incomplete,
                LastAccessTicks = nowTicks
            };
            _cache[norm] = rec;
            PersistRecords([rec]);
            QueueUiNotify([norm]);
        }
        return result;
    }

    public void NotifyPathsChanged(IReadOnlyList<string> changedPaths)
    {
        if (!IsEnabled || changedPaths.Count == 0)
            return;

        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var bulkCount = FolderSizeSettings.GetBulkChangeCount(_settings);
        var bulkRatio = FolderSizeSettings.GetBulkChangeRatio(_settings);
        var bulkDebounceTicks = TimeSpan.FromSeconds(FolderSizeSettings.DefaultBulkDebounceSeconds).Ticks;
        var updatedUi = new List<string>();

        var touchedAncestors = new Dictionary<string, int>(PlatformPath.Comparer);
        foreach (var raw in changedPaths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var cur = NormalizePath(raw);
            var guard = 0;
            while (!string.IsNullOrEmpty(cur) && guard++ < 64)
            {
                _everythingQueriedParents.TryRemove(cur, out _);
                if (_cache.ContainsKey(cur))
                    touchedAncestors[cur] = touchedAncestors.GetValueOrDefault(cur) + 1;
                var parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, PlatformPath.Comparison))
                    break;
                cur = NormalizePath(parent);
            }
        }

        if (touchedAncestors.Count == 0)
            return;

        lock (_queueGate)
        {
            foreach (var (ancestor, deltaCount) in touchedAncestors)
            {
                if (!_cache.TryGetValue(ancestor, out var rec))
                    continue;
                if (rec.State == FolderSizeState.Error)
                {
                    _cache.TryRemove(new KeyValuePair<string, CacheRecord>(ancestor, rec));
                    continue;
                }
                rec.PendingChangeCount += deltaCount;
                rec.FirstDirtyAtUtcTicks ??= nowTicks;
                rec.LastDirtyAtUtcTicks = nowTicks;
                if (rec.State == FolderSizeState.Cached)
                {
                    rec.State = FolderSizeState.Stale;
                    updatedUi.Add(ancestor);
                }

                _dirtyPersistSet.Add(ancestor);
                _dirtyCounterSinceFlush++;

                var isLargeScale = rec.PendingChangeCount >= bulkCount
                                   || (rec.ItemCount >= FolderSizeSettings.DefaultRatioItemFloor
                                       && rec.PendingChangeCount >= Math.Max(
                                           FolderSizeSettings.DefaultMinRatioChangeCount,
                                           (int)Math.Ceiling(rec.ItemCount * bulkRatio)));

                if (isLargeScale && FolderSizeSettings.GetPolicy(_settings) == FolderSizeUpdatePolicy.Auto)
                    _bulkDueTicks[ancestor] = nowTicks + bulkDebounceTicks;
            }
        }

        if (updatedUi.Count > 0)
            QueueUiNotify(updatedUi);

        var shouldFlush = _dirtyCounterSinceFlush >= 100
                          || _timeProvider.GetElapsedTime(_lastDirtyFlushTick) >= TimeSpan.FromMilliseconds(DirtyFlushIntervalMs);
        if (shouldFlush)
            FlushDirtyRecords();
    }

    public void NotifyForegroundActivity()
    {
        if (!IsEnabled) return;
        var until = _timeProvider.GetUtcNow().UtcTicks + TimeSpan.FromMilliseconds(ForegroundYieldMs).Ticks;
        Interlocked.Exchange(ref _foregroundQuietUntilUtcTicks, until);
    }

    public void RecalculateDirectory(string path)
    {
        if (!IsEnabled || string.IsNullOrWhiteSpace(path)) return;
        if (!IsEligiblePath(path, FolderSizeSettings.IncludeNetwork(_settings))) return;
        var norm = NormalizePath(path);
        _everythingQueriedParents.TryRemove(norm, out _);
        var parent = Path.GetDirectoryName(norm);
        if (!string.IsNullOrEmpty(parent))
            _everythingQueriedParents.TryRemove(NormalizePath(parent), out _);
        if (_cache.TryGetValue(norm, out var existing) && existing.State == FolderSizeState.Error)
            _cache.TryRemove(new KeyValuePair<string, CacheRecord>(norm, existing));
        EnqueueFrontBatch([norm]);
    }

    public void ClearCache()
    {
        _cache.Clear();
        _everythingQueriedParents.Clear();
        ViewportRegistration[] removedViewports;
        lock (_queueGate)
        {
            removedViewports = _viewports.Values.ToArray();
            _viewports.Clear();
            _viewportWork.Clear();
            _pendingUiNotify.Clear();
            _activeWalk?.Cancel();
            _queue.Clear();
            _queuedNodes.Clear();
            _bulkDueTicks.Clear();
            _dirtyPersistSet.Clear();
            _dirtyCounterSinceFlush = 0;
        }
        foreach (var viewport in removedViewports)
            viewport.CancelSafely();
        if (_dbFactory != null)
        {
            try
            {
                using var conn = _dbFactory.GetConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DELETE FROM folder_sizes";
                cmd.ExecuteNonQuery();
            }
            catch { }
        }
        StateChanged?.Invoke();
    }

    public FolderSizeRuntimeStats GetStats()
    {
        int queued;
        lock (_queueGate) queued = _queue.Count;
        var dirty = _cache.Values.Count(v => v.State == FolderSizeState.Stale);
        return new FolderSizeRuntimeStats(IsEnabled, _cache.Count, queued, Volatile.Read(ref _activePath), dirty);
    }

    /// <summary>Evaluates debounced bulk changes and small-scale long-stale entries (public internal for unit tests).</summary>
    internal int RunMaintenanceSweep()
    {
        if (!IsEnabled || FolderSizeSettings.GetPolicy(_settings) == FolderSizeUpdatePolicy.ManualOnly)
            return 0;

        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var staleTicks = FolderSizeSettings.GetStaleThreshold(_settings).Ticks;
        var toEnqueue = new HashSet<string>(PlatformPath.Comparer);

        lock (_queueGate)
        {
            foreach (var kv in _bulkDueTicks.ToArray())
            {
                if (nowTicks >= kv.Value)
                {
                    _bulkDueTicks.Remove(kv.Key);
                    toEnqueue.Add(kv.Key);
                }
            }
        }

        // Check in-memory stale entries.
        foreach (var rec in _cache.Values)
        {
            if (rec.State == FolderSizeState.Stale
                && rec.FirstDirtyAtUtcTicks is { } firstDirty
                && nowTicks - firstDirty >= staleTicks)
            {
                toEnqueue.Add(rec.Path);
            }
        }

        // Also check persisted stale entries on disk that haven't been hydrated yet.
        if (_dbFactory != null)
        {
            try
            {
                using var conn = _dbFactory.GetConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT path FROM folder_sizes
                    WHERE state = $dirty AND first_dirty_at_utc_ticks IS NOT NULL
                      AND first_dirty_at_utc_ticks <= $cutoff
                    ORDER BY first_dirty_at_utc_ticks ASC
                    LIMIT 32
                    """;
                cmd.Parameters.AddWithValue("$dirty", PersistedStateDirty);
                cmd.Parameters.AddWithValue("$cutoff", nowTicks - staleTicks);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var p = reader.GetString(0);
                    if (IsEligiblePath(p, FolderSizeSettings.IncludeNetwork(_settings)))
                        toEnqueue.Add(p);
                }
            }
            catch { }
        }

        FlushDirtyRecords();

        if (toEnqueue.Count > 0)
            EnqueueBackBatch([.. toEnqueue]);

        EvictIfOverLimit();
        return toEnqueue.Count;
    }

    private void StartBackgroundInfra()
    {
        lock (_queueGate)
        {
            if (IsDisposed || _workerThread != null) return;
            _lastDirtyFlushTick = _timeProvider.GetTimestamp();
            _workerCts = new CancellationTokenSource();
            var owner = _workerCts;
            _workerCount++;
            _workerThread = new Thread(() =>
            {
                try { WorkerLoop(owner.Token); }
                finally
                {
                    lock (_queueGate)
                    {
                        if (ReferenceEquals(_workerCts, owner))
                        {
                            _workerCts = null;
                            _workerThread = null;
                        }
                        owner.Dispose();
                        if (--_workerCount == 0 && IsDisposed && _workerCts == null) _workSignal.Dispose();
                    }
                }
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.Lowest,
                Name = "FolderSizeWorker"
            };
            _workerThread.Start();
            _maintenanceTimer = new Timer(_ =>
            {
                try { RunMaintenanceSweep(); } catch { }
            }, null, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(MaintenanceIntervalMs));
        }
    }

    private void StopBackgroundInfra()
    {
        CancellationTokenSource? cts;
        Timer? maint;
        Timer? ui;
        ViewportRegistration[] removedViewports;
        _everythingQueriedParents.Clear();
        lock (_queueGate)
        {
            cts = _workerCts;
            cts?.Cancel();
            _workSignal.Set();
            _workerCts = null;
            _workerThread = null;
            maint = _maintenanceTimer;
            _maintenanceTimer = null;
            ui = _uiNotifyTimer;
            _uiNotifyTimer = null;
            removedViewports = _viewports.Values.ToArray();
            _viewports.Clear();
            _viewportWork.Clear();
            _pendingUiNotify.Clear();
            _activeWalk?.Cancel();
            _queue.Clear();
            _queuedNodes.Clear();
            _bulkDueTicks.Clear();
        }
        foreach (var viewport in removedViewports)
            viewport.CancelSafely();
        maint?.Dispose();
        ui?.Dispose();
        FlushDirtyRecords();
        Volatile.Write(ref _activePath, null);
    }

    private void WorkerLoop(CancellationToken ct)
    {
        var enteredBg = false;
        try
        {
            if (OperatingSystem.IsWindows())
                enteredBg = PlatformEnterBackgroundMode?.Invoke() ?? false;
            else if (OperatingSystem.IsMacOS())
                TryEnterMacBackgroundQos();

            while (!ct.IsCancellationRequested)
            {
                string? nextPath = null;
                CancellationTokenSource? current = null;
                lock (_queueGate)
                {
                    if (ct.IsCancellationRequested) break;
                    if (_queue.Count > 0)
                    {
                        nextPath = _queue.First!.Value;
                        _queue.RemoveFirst();
                        _queuedNodes.Remove(nextPath);
                        _walkingPath = nextPath;
                        current = _activeWalk = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    }
                    else
                    {
                        _workSignal.Reset();
                    }
                }

                if (nextPath == null)
                {
                    try { _workSignal.Wait(TimeSpan.FromSeconds(5), ct); }
                    catch (OperationCanceledException) { break; }
                    continue;
                }

                using var walk = current!;
                try
                {
                    WaitForForegroundQuiet(walk.Token);
                    if (ct.IsCancellationRequested || !IsEnabled) break;
                    walk.Token.ThrowIfCancellationRequested();
                    Volatile.Write(ref _activePath, nextPath);
                    StateChanged?.Invoke();
                    var result = CalculateThrottled(nextPath, walk.Token);
                    if (!walk.IsCancellationRequested)
                    {
                        if (result.HasValue)
                        {
                            var (bytes, files, dirs, complete) = result.Value;
                            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
                            var rec = new CacheRecord
                            {
                                Path = nextPath,
                                Bytes = bytes,
                                FileCount = files,
                                DirCount = dirs,
                                IsComplete = complete,
                                Source = FolderSizeSource.Walk,
                                ComputedAtUtcTicks = nowTicks,
                                FirstDirtyAtUtcTicks = null,
                                LastDirtyAtUtcTicks = null,
                                PendingChangeCount = 0,
                                State = complete ? FolderSizeState.Cached : FolderSizeState.Incomplete,
                                LastAccessTicks = nowTicks
                            };
                            _cache[nextPath] = rec;
                            PersistRecords([rec]);
                            QueueUiNotify([nextPath]);
                        }
                        else
                        {
                            RecordErrorResult(nextPath);
                        }
                    }
                }
                catch (OperationCanceledException) { if (ct.IsCancellationRequested) break; }
                catch
                {
                    // Cache transient failure briefly so unreadable/missing directories don't endlessly re-queue.
                    if (!walk.IsCancellationRequested)
                        RecordErrorResult(nextPath);
                }
                finally
                {
                    lock (_queueGate)
                    {
                        if (ReferenceEquals(_activeWalk, walk))
                        {
                            _activeWalk = null;
                            _walkingPath = null;
                            if (!_queuedNodes.ContainsKey(nextPath)) _viewportWork.Remove(nextPath);
                            Volatile.Write(ref _activePath, null);
                        }
                    }
                    StateChanged?.Invoke();
                }
            }
        }
        finally
        {
            if (enteredBg && OperatingSystem.IsWindows())
                PlatformLeaveBackgroundMode?.Invoke();
        }
    }

    private void RecordErrorResult(string path)
    {
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var hadError = _cache.TryGetValue(path, out var previous) && previous.State == FolderSizeState.Error;
        _cache[path] = new CacheRecord
        {
            Path = path,
            Source = FolderSizeSource.Walk,
            ComputedAtUtcTicks = nowTicks,
            State = FolderSizeState.Error,
            LastAccessTicks = nowTicks
        };
        if (!hadError) QueueUiNotify([path]);
    }

    private void WaitForForegroundQuiet(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var quietUntil = Interlocked.Read(ref _foregroundQuietUntilUtcTicks);
            var remainingTicks = quietUntil - _timeProvider.GetUtcNow().UtcTicks;
            if (remainingTicks <= 0)
                return;
            var waitMs = (int)Math.Clamp(remainingTicks / TimeSpan.TicksPerMillisecond, 50, 500);
            ct.WaitHandle.WaitOne(waitMs);
        }
    }

    private (long Bytes, int Files, int Dirs, bool Complete)? CalculateThrottled(string rootPath, CancellationToken ct)
    {
        if (!_access.CanAccess(rootPath) || !Directory.Exists(rootPath))
            return null;

        var attrs = File.GetAttributes(rootPath);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
            return (0, 0, 0, false);

        var workSliceMs = FolderSizeSettings.GetWorkSliceMs(_settings);
        var baseRestMs = FolderSizeSettings.GetRestMs(_settings);
        var slowRestMs = FolderSizeSettings.GetSlowRestMs(_settings);

        long bytes = 0;
        var files = 0;
        var dirs = 0;
        var complete = true;
        var stack = new Stack<string>();
        stack.Push(rootPath);
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
            BufferSize = 64 * 1024
        };

        var sliceEntries = 0;
        var sw = Stopwatch.StartNew();

        while (stack.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            if (!_access.CanAccess(directory))
            {
                complete = false;
                continue;
            }

            try
            {
                var enumerable = new FileSystemEnumerable<(string FullPath, FileAttributes Attrs, long Length)>(
                    directory,
                    static (ref System.IO.Enumeration.FileSystemEntry e) => (e.ToFullPath(), e.Attributes, e.IsDirectory ? 0L : e.Length),
                    options);

                foreach (var entry in enumerable)
                {
                    ct.ThrowIfCancellationRequested();
                    if ((entry.Attrs & FileAttributes.ReparsePoint) != 0)
                        continue;

                    if ((entry.Attrs & FileAttributes.Directory) != 0)
                    {
                        dirs++;
                        if (_access.CanAccess(entry.FullPath))
                            stack.Push(entry.FullPath);
                        else
                            complete = false;
                    }
                    else
                    {
                        files++;
                        bytes += entry.Length;
                    }

                    sliceEntries++;
                    if (sliceEntries >= EntriesPerSlice || sw.ElapsedMilliseconds >= workSliceMs)
                    {
                        var elapsedMs = Math.Max(1, sw.ElapsedMilliseconds);
                        // Auto-backoff when slow spinning disks take longer per slice.
                        var effectiveBase = elapsedMs > workSliceMs * 2 ? slowRestMs : baseRestMs;
                        var sleepMs = (int)Math.Clamp(elapsedMs * 10, effectiveBase, FolderSizeSettings.DefaultMaxRestMs);
                        sliceEntries = 0;
                        WaitForForegroundQuiet(ct);
                        ct.WaitHandle.WaitOne(sleepMs);
                        sw.Restart();
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                complete = false;
            }
        }

        return (bytes, files, dirs, complete);
    }

    private void EnqueueFrontBatch(IReadOnlyList<string> paths)
    {
        lock (_queueGate)
        {
            for (var i = paths.Count - 1; i >= 0; i--)
            {
                var p = paths[i];
                _viewportWork.Remove(p);
                if (!_queuedNodes.ContainsKey(p))
                    _queuedNodes[p] = _queue.AddFirst(p);
            }
            _workSignal.Set();
        }
    }

    private void EnqueueBackBatch(IReadOnlyList<string> paths)
    {
        lock (_queueGate)
        {
            foreach (var p in paths)
            {
                if (!_queuedNodes.ContainsKey(p))
                    _queuedNodes[p] = _queue.AddLast(p);
            }
            _workSignal.Set();
        }
    }

    private void QueueUiNotify(IReadOnlyList<string> paths)
    {
        lock (_queueGate)
        {
            if (!IsEnabled || IsDisposed) return;
            foreach (var p in paths)
                _pendingUiNotify.Add(p);
            _uiNotifyTimer ??= new Timer(_ => FlushUiNotify(), null, UiNotifyDebounceMs, Timeout.Infinite);
        }
    }

    private void FlushUiNotify()
    {
        string[] batch;
        lock (_queueGate)
        {
            _uiNotifyTimer?.Dispose();
            _uiNotifyTimer = null;
            if (_pendingUiNotify.Count == 0) return;
            batch = [.. _pendingUiNotify];
            _pendingUiNotify.Clear();
        }
        SizesUpdated?.Invoke(batch);
    }

    private void FlushDirtyRecords()
    {
        if (_dbFactory == null) return;
        List<CacheRecord> toWrite;
        lock (_queueGate)
        {
            if (_dirtyPersistSet.Count == 0) return;
            toWrite = new List<CacheRecord>(_dirtyPersistSet.Count);
            foreach (var p in _dirtyPersistSet)
            {
                if (_cache.TryGetValue(p, out var rec))
                    toWrite.Add(rec);
            }
            _dirtyPersistSet.Clear();
            _dirtyCounterSinceFlush = 0;
            _lastDirtyFlushTick = _timeProvider.GetTimestamp();
        }
        PersistRecords(toWrite);
    }

    private void LoadFromSqlite(IReadOnlyList<string> paths)
    {
        if (_dbFactory == null || paths.Count == 0) return;
        try
        {
            var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
            using var conn = _dbFactory.GetConnection();
            const int chunkSize = 200;
            for (var start = 0; start < paths.Count; start += chunkSize)
            {
                var count = Math.Min(chunkSize, paths.Count - start);
                using var cmd = conn.CreateCommand();
                var placeholders = new string[count];
                for (var i = 0; i < count; i++)
                {
                    var name = $"$p{i}";
                    placeholders[i] = name;
                    cmd.Parameters.AddWithValue(name, paths[start + i]);
                }
                cmd.CommandText = $"""
                    SELECT path, size_bytes, file_count, dir_count, is_complete, source,
                           computed_at_utc_ticks, first_dirty_at_utc_ticks, last_dirty_at_utc_ticks,
                           pending_change_count, state
                    FROM folder_sizes
                    WHERE path IN ({string.Join(',', placeholders)})
                    """;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var path = reader.GetString(0);
                    var isComplete = reader.GetInt32(4) != 0;
                    var persistedState = reader.GetInt32(10);
                    var state = persistedState == PersistedStateDirty
                        ? FolderSizeState.Stale
                        : (isComplete ? FolderSizeState.Cached : FolderSizeState.Incomplete);
                    _cache[path] = new CacheRecord
                    {
                        Path = path,
                        Bytes = reader.GetInt64(1),
                        FileCount = reader.GetInt32(2),
                        DirCount = reader.GetInt32(3),
                        IsComplete = isComplete,
                        Source = (FolderSizeSource)reader.GetInt32(5),
                        ComputedAtUtcTicks = reader.GetInt64(6),
                        FirstDirtyAtUtcTicks = reader.IsDBNull(7) ? null : reader.GetInt64(7),
                        LastDirtyAtUtcTicks = reader.IsDBNull(8) ? null : reader.GetInt64(8),
                        PendingChangeCount = reader.GetInt32(9),
                        State = state,
                        LastAccessTicks = nowTicks
                    };
                }
            }
        }
        catch { }
    }

    private void PersistRecords(IReadOnlyList<CacheRecord> records)
    {
        if (_dbFactory == null || records.Count == 0) return;
        try
        {
            using var conn = _dbFactory.GetConnection();
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO folder_sizes (
                    path, size_bytes, file_count, dir_count, is_complete, source,
                    computed_at_utc_ticks, first_dirty_at_utc_ticks, last_dirty_at_utc_ticks,
                    pending_change_count, state
                ) VALUES (
                    $path, $size, $files, $dirs, $complete, $source,
                    $computed, $firstDirty, $lastDirty,
                    $pending, $state
                )
                ON CONFLICT(path) DO UPDATE SET
                    size_bytes = excluded.size_bytes,
                    file_count = excluded.file_count,
                    dir_count = excluded.dir_count,
                    is_complete = excluded.is_complete,
                    source = excluded.source,
                    computed_at_utc_ticks = excluded.computed_at_utc_ticks,
                    first_dirty_at_utc_ticks = excluded.first_dirty_at_utc_ticks,
                    last_dirty_at_utc_ticks = excluded.last_dirty_at_utc_ticks,
                    pending_change_count = excluded.pending_change_count,
                    state = excluded.state
                """;
            var pPath = cmd.Parameters.Add("$path", SqliteType.Text);
            var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
            var pFiles = cmd.Parameters.Add("$files", SqliteType.Integer);
            var pDirs = cmd.Parameters.Add("$dirs", SqliteType.Integer);
            var pComplete = cmd.Parameters.Add("$complete", SqliteType.Integer);
            var pSource = cmd.Parameters.Add("$source", SqliteType.Integer);
            var pComputed = cmd.Parameters.Add("$computed", SqliteType.Integer);
            var pFirstDirty = cmd.Parameters.Add("$firstDirty", SqliteType.Integer);
            var pLastDirty = cmd.Parameters.Add("$lastDirty", SqliteType.Integer);
            var pPending = cmd.Parameters.Add("$pending", SqliteType.Integer);
            var pState = cmd.Parameters.Add("$state", SqliteType.Integer);

            foreach (var r in records)
            {
                pPath.Value = r.Path;
                pSize.Value = r.Bytes;
                pFiles.Value = r.FileCount;
                pDirs.Value = r.DirCount;
                pComplete.Value = r.IsComplete ? 1 : 0;
                pSource.Value = (int)r.Source;
                pComputed.Value = r.ComputedAtUtcTicks;
                pFirstDirty.Value = r.FirstDirtyAtUtcTicks.HasValue ? r.FirstDirtyAtUtcTicks.Value : DBNull.Value;
                pLastDirty.Value = r.LastDirtyAtUtcTicks.HasValue ? r.LastDirtyAtUtcTicks.Value : DBNull.Value;
                pPending.Value = r.PendingChangeCount;
                pState.Value = r.State == FolderSizeState.Stale ? PersistedStateDirty : PersistedStateFresh;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch { }
    }

    private void EvictIfOverLimit()
    {
        if (_cache.Count <= MaxMemoryEntries) return;
        var excess = _cache.Count - MaxMemoryEntries;
        var oldest = _cache.Values
            .OrderBy(v => v.LastAccessTicks)
            .Take(excess)
            .Select(v => v.Path)
            .ToArray();
        foreach (var k in oldest)
            _cache.TryRemove(k, out _);
    }

    private static bool IsEligiblePath(string? path, bool includeNetwork)
    {
        if (string.IsNullOrWhiteSpace(path) || IsVirtualOrSpecial(path))
            return false;
        if (!Path.IsPathFullyQualified(path))
            return false;
        if (!includeNetwork && (SmbAddress.TryParseUncShareRoot(path, out _, out _) || SmbAddress.TryParseUncHost(path, out _)))
            return false;
        return true;
    }

    private static bool IsVirtualOrSpecial(string path)
        => VirtualPath.IsRemotePath(path)
           || VirtualPath.IsHomePath(path)
           || ArchivePathHelper.IsArchivePath(path)
           || AiPathHelper.IsAiPath(path)
           || TagPathHelper.IsTagPath(path)
           || SmbAddress.TryParseUncHost(path, out _);

    private static string NormalizePath(string path)
    {
        try { return PlatformPath.Normalize(path); }
        catch { return path.TrimEnd('\\', '/'); }
    }

    private static void TryEnterMacBackgroundQos()
    {
        const int PRIO_DARWIN_THREAD = 3;
        const int PRIO_DARWIN_BG = 0x1000;
        try { _ = SetPriorityDarwin(PRIO_DARWIN_THREAD, 0, PRIO_DARWIN_BG); }
        catch { }
    }

    [DllImport("libc", EntryPoint = "setpriority")]
    private static extern int SetPriorityDarwin(int which, int who, int prio);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        StopBackgroundInfra();
        lock (_queueGate)
            if (_workerCount == 0) _workSignal.Dispose();
    }
}
