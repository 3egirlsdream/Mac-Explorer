using System.Collections.Concurrent;
using MacExplorer.Platforms.Abstractions;
using System.Security.Cryptography;
using System.Text;
using MacExplorer.Indexing;

namespace MacExplorer.Services.Search;

/// <summary>
/// Cross-platform unified .mxi filename index store for macOS and Windows Tier-3 fallback
/// (non-NTFS volumes or when neither Everything nor the NTFS helper service is active).
/// Supports FSEvents / FileSystemWatcher directory-level incremental refreshes, TCC / sandbox
/// boundaries, macOS bundle skipping, ~/Library exclusion, and instant memory release on close.
/// </summary>
public sealed class MxiFileIndexStore : IDisposable
{
    private const int SnapshotSaveMutationThreshold = 500;
    private static readonly TimeSpan SnapshotSaveDebounce = TimeSpan.FromMinutes(10);
    private static readonly string HiddenSegmentMarker = $"{Path.DirectorySeparatorChar}.";

    private readonly IndexConfiguration _config;
    private readonly IPinyinInitials? _pinyin;
    private readonly ISearchChangeSource? _changes;
    private readonly ISettingsService? _settings;
    private readonly string _storageDirectory;
    private readonly ConcurrentDictionary<string, RootRuntime> _roots = new(Platforms.Abstractions.PlatformPath.Comparer);
    private readonly object _gate = new();
    private readonly Dictionary<string, BuildJob> _activeBuilds = new(PlatformPath.Comparer);
    private readonly HashSet<CancellationTokenSource> _refreshes = [];
    private readonly IGlobalSearchScopeService? _scope;
    private CancellationTokenSource? _prewarm;
    private bool _session;
    private long _sessionVersion;
    private sealed class BuildJob(CancellationTokenSource stop, bool hidden)
    {
        public readonly CancellationTokenSource Stop = stop;
        public readonly bool Hidden = hidden;
        public Task<bool> Task = null!;
        public bool ReadOnly;
        public bool Background;
    }
    private readonly SemaphoreSlim _initGate = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private int _inFlightQueries;
    private int _buildingRoots;
    private long _buildScannedCount;
    private string? _buildCurrentPath;
    private long _lastProgressTick;
    private bool _releasePending;
    private bool _disposed;

    public event Action? ProgressChanged;

    public bool IsBuildingAny => Volatile.Read(ref _buildingRoots) > 0;

    public (int BusyRoots, long ScannedEntries, string? CurrentPath) GetBuildProgress()
        => (Volatile.Read(ref _buildingRoots), Volatile.Read(ref _buildScannedCount), Volatile.Read(ref _buildCurrentPath));

    public long GetSnapshotBytes(string root)
    {
        var path = GetSnapshotPath(root);
        if (!CompactNameIndex.HasValidSnapshotHeader(path))
            return 0;
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    private sealed class RootRuntime(string root, string snapshotPath, CompactNameIndex index, bool includeHiddenFolders)
    {
        public string Root { get; } = root;
        public string SnapshotPath { get; } = snapshotPath;
        public CompactNameIndex Index { get; } = index;
        public bool IncludeHiddenFolders { get; set; } = includeHiddenFolders;
        public bool Dirty;
        public int PendingMutations;
        public long LastSavedTick = Environment.TickCount64;
        public IDisposable? Watcher;
        public readonly object PendingLock = new();
        public readonly HashSet<string> DirtyDirs = new(Platforms.Abstractions.PlatformPath.Comparer);
        public ulong PendingCheckpoint;
        public bool PendingRescan;
        public bool PendingRestart;
        public bool Retry;
        public bool Incomplete;
        public bool Stopped;
        public int ActiveUsers;
        public bool RetireWhenIdle;
        public bool RetireSave;
        public long PendingBytes;
        public readonly object Writer = new();
        public readonly CancellationTokenSource Stop = new();
        public CancellationTokenSource? FlushCts;
    }

    public MxiFileIndexStore(
        IndexConfiguration config,
        IPinyinInitials? pinyin = null,
        ISearchChangeSource? changes = null,
        string? storageDirectory = null,
        ISettingsService? settings = null, IGlobalSearchScopeService? scope = null)
    {
        _scope = scope;
        _config = config;
        _pinyin = pinyin;
        _changes = changes;
        _settings = settings;
        _storageDirectory = string.IsNullOrWhiteSpace(storageDirectory)
            ? RuntimePaths.DataDirectory
            : storageDirectory;
    }

    public string GetSnapshotPath(string root)
    {
        var normalized = NormalizeRoot(root);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        var hex = Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
        return Path.Combine(_storageDirectory, $"mxi-root-{hex}.mxi");
    }

    public bool HasReadyIndex(string root)
        => ResolveLoadedCoveringRoot(NormalizeRoot(root)) != null;

    public bool HasSnapshotOnDisk(string root)
        => CompactNameIndex.HasValidSnapshotHeader(GetSnapshotPath(root));

    private RootRuntime? ResolveLoadedCoveringRoot(string normalizedPath)
    {
        if (_roots.TryGetValue(normalizedPath, out var exact) && exact.Index.Current != null)
            return exact;

        RootRuntime? best = null;
        foreach (var rt in _roots.Values)
        {
            if (rt.Index.Current == null || !Covers(rt.Root, normalizedPath, rt.IncludeHiddenFolders)) continue;
            if (!Platforms.Abstractions.PlatformPath.IsSameOrChild(normalizedPath, rt.Root)) continue;
            if (best == null || rt.Root.Length > best.Root.Length)
                best = rt;
        }
        return best;
    }

    private bool Covers(string root, string path, bool hidden)
    {
        if (PlatformPath.PathsEqual(root, path)) return true;
        if (!PlatformPath.IsSameOrChild(path, root) || MxiIndexPolicy.IsExcludedUserLibrary(root, path)
            || !_config.ShouldIndexUnderRoot(root, path) || MxiIndexPolicy.IsExcludedOrInsidePackage(root, path)
            || MxiIndexPolicy.IsPackageDirectory(Path.GetFileName(path))) return false;
        var suffix = path.AsSpan(root.Length);
        return hidden || (!suffix.StartsWith(".") && !suffix.Contains(HiddenSegmentMarker, StringComparison.Ordinal));
    }

    private string? ResolveDiskCoveringRoot(string normalizedPath, bool hidden = true)
    {
        var current = normalizedPath;
        while (!string.IsNullOrEmpty(current))
        {
            if (Covers(current, normalizedPath, hidden) && CompactNameIndex.HasValidSnapshotHeader(GetSnapshotPath(current)))
                return current;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent)) break;
            var normalizedParent = NormalizeRoot(parent);
            if (string.Equals(normalizedParent, current, Platforms.Abstractions.PlatformPath.Comparison))
                break;
            current = normalizedParent;
        }
        return null;
    }

    public Task<bool> EnsureRootReadyAsync(string root, bool includeHiddenFolders, CancellationToken ct = default)
        => EnsureAsync(root, includeHiddenFolders, false, false, ct);

    private async Task<bool> EnsureAsync(string root, bool hidden, bool background, bool readOnly, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        var path = NormalizeRoot(root);
        ct.ThrowIfCancellationRequested();
        while (true)
        {
            BuildJob job;
            bool retry;
            lock (_gate)
            {
                if (_disposed) return false;
                ct.ThrowIfCancellationRequested();
                if (ResolveLoadedCoveringRoot(path) is { } ready && ready.IncludeHiddenFolders == hidden)
                {
                    if (!readOnly) EnsureWatcher(ready);
                    return true;
                }
                var found = _activeBuilds.FirstOrDefault(pair => Covers(pair.Key, path, hidden)).Value;
                if (found != null)
                {
                    job = found;
                    retry = job.Stop.IsCancellationRequested || job.Hidden != hidden || !readOnly && job.ReadOnly;
                }
                else
                {
                    job = new BuildJob(CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token), hidden)
                        { ReadOnly = readOnly };
                    _activeBuilds.Add(path, job);
                    job.Task = Task.Run(() => LoadOrBuildAsync(path, job));
                    retry = false;
                }
                if (!retry && background) job.Background = true;
            }
            try
            {
                var result = await job.Task.WaitAsync(ct).ConfigureAwait(false);
                if (!retry) return result;
            }
            catch (OperationCanceledException) when (retry && !ct.IsCancellationRequested) { }
        }
    }

    private async Task<bool> LoadOrBuildAsync(string path, BuildJob job)
    {
        var token = job.Stop.Token;
        RootRuntime? candidate = null;
        bool entered = false;
        try
        {
            await _initGate.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            if (!DirectoryAccess.Current.CanAccess(path) || !Directory.Exists(path)) return false;
            if (ResolveLoadedCoveringRoot(path) is { } ready && ready.IncludeHiddenFolders == job.Hidden)
            {
                if (!job.ReadOnly) EnsureWatcher(ready);
                return true;
            }
            var key = ResolveDiskCoveringRoot(path, job.Hidden) ?? path;
            var file = GetSnapshotPath(key);
            var loaded = CompactNameIndex.TryLoadMappedSnapshot(file, token);
            if (loaded != null && (!PlatformPath.PathsEqual(loaded.RootPath, key)
                || loaded.IncludesHiddenFolders != job.Hidden || !DirectoryAccess.Current.CanAccess(key)))
            {
                loaded.DisposeMapped();
                loaded = null;
            }
            if (loaded == null)
            {
                if (job.ReadOnly) return false;
                key = path;
                file = GetSnapshotPath(key);
            }
            candidate = new RootRuntime(key, file, new(), job.Hidden);
            if (loaded != null) candidate.Index.SetSnapshot(loaded);
            else
            {
                // Events are merged into the bounded pending set even during the cold walk.
                EnsureWatcher(candidate, fullScan: true);
                var checkpoint = (candidate.Watcher as ISearchWatchHandle)?.InitialEventId ?? 0;
                var snapshot = Build(candidate, checkpoint, token, strict: false);
                candidate.Index.SetSnapshot(snapshot);
                token.ThrowIfCancellationRequested();
                candidate.Dirty = !Save(candidate, token);
            }
            token.ThrowIfCancellationRequested();
            RootRuntime? previous;
            var retirePreviousNow = false;
            lock (_gate)
            {
                if (_roots.TryGetValue(key, out previous))
                {
                    previous.RetireSave = false;
                    if (previous.ActiveUsers == 0)
                    {
                        previous.RetireWhenIdle = false;
                        retirePreviousNow = true;
                    }
                    else
                    {
                        previous.RetireWhenIdle = true;
                    }
                }
                _roots[key] = candidate;
            }
            var published = candidate;
            candidate = null;
            if (!job.ReadOnly) EnsureWatcher(published);
            ScheduleFlush(published);
            if (entered) { _initGate.Release(); entered = false; }
            if (previous != null)
            {
                CancelStop(previous);
                if (retirePreviousNow) Close(previous, save: false);
            }
            return true;
        }
        finally
        {
            if (candidate != null) Close(candidate, save: false);
            if (entered) _initGate.Release();
            lock (_gate)
            {
                _activeBuilds.Remove(path);
                job.Stop.Dispose();
            }
            TryRelease();
        }
    }

    private CompactNameIndex.Snapshot Build(RootRuntime rt, ulong checkpoint, CancellationToken token, bool strict)
    {
        Interlocked.Increment(ref _buildingRoots);
        Volatile.Write(ref _buildCurrentPath, rt.Root);
        try
        {
            ProgressChanged?.Invoke();
            token.ThrowIfCancellationRequested();
            var result = CompactNameIndex.Build(rt.Root, _config, _pinyin, rt.IncludeHiddenFolders,
                DirectoryAccess.Current.CanAccess, token, (count, path) =>
                {
                    Interlocked.Exchange(ref _buildScannedCount, count);
                    Volatile.Write(ref _buildCurrentPath, path);
                    if (Environment.TickCount64 - _lastProgressTick < 120) return;
                    _lastProgressTick = Environment.TickCount64;
                    ProgressChanged?.Invoke();
                }, requireComplete: strict);
            result.Checkpoint = Math.Max(result.Checkpoint, checkpoint);
            return result;
        }
        finally
        {
            if (Interlocked.Decrement(ref _buildingRoots) == 0)
            {
                Interlocked.Exchange(ref _buildScannedCount, 0);
                Volatile.Write(ref _buildCurrentPath, null);
            }
            ProgressChanged?.Invoke();
        }
    }

    public async Task<IReadOnlyList<SearchEntry>> QueryAsync(string root, SearchQuery query,
        SearchOptions options, int limit, CancellationToken ct = default)
    {
        if (query.IsEmpty || limit <= 0) return [];
        var path = NormalizeRoot(root);
        RootRuntime rt;
        lock (_gate)
        {
            if (_disposed || ResolveLoadedCoveringRoot(path) is not { } current) return [];
            rt = current;
            rt.ActiveUsers++;
            _inFlightQueries++;
        }
        try { return await Task.Run(() => rt.Index.Search(path, query, options, limit, ct), ct).ConfigureAwait(false); }
        finally { EndActivity(rt); }
    }

    public void NotifySearchActive(string? scopeRoot = null)
        => NotifySearchActive(string.IsNullOrWhiteSpace(scopeRoot) ? [] : [scopeRoot]);

    public void NotifySearchActive(IEnumerable<string> scopeRoots)
    {
        var roots = scopeRoots as string[] ?? scopeRoots.ToArray();
        lock (_gate)
        {
            if (_disposed) return;
            _prewarm?.Cancel();
            if (roots.Length == 0) return;
            var warm = _prewarm = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _ = Task.Run(async () =>
            {
                try
                {
                    var hidden = !(_settings?.Get("HideDotFolders", true) ?? true);
                    foreach (var root in roots)
                        await EnsureAsync(root, hidden, false, true, warm.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException) { }
                finally
                {
                    lock (_gate)
                    {
                        if (_prewarm == warm) _prewarm = null;
                        warm.Dispose();
                    }
                }
            });
        }
    }

    internal long BeginSession()
    {
        List<RootRuntime>? wake = null;
        long version;
        lock (_gate)
        {
            _session = true;
            _releasePending = false;
            version = ++_sessionVersion;
            if (!_roots.IsEmpty) wake = [.. _roots.Values];
        }
        if (wake != null)
            foreach (var rt in wake) ScheduleFlush(rt);
        return version;
    }

    public void ReleaseInMemoryCache(bool compactMemory = true) => EndSession(null, compactMemory);

    internal void EndSession(long? version, bool compactMemory = true)
    {
        var configured = SearchIndexSettings.IsEnabled(_settings)
            ? SearchIndexSettings.ResolveStartupRoots(_settings, _scope, verifyDirectories: false) : [];
        lock (_gate)
        {
            if (version.HasValue && version != _sessionVersion) return;
            _session = false;
            _releasePending = true;
            _prewarm?.Cancel();
            foreach (var (path, job) in _activeBuilds)
                if (!job.Background && (job.ReadOnly || !configured.Any(r => PlatformPath.IsSameOrChild(path, r))))
                    job.Stop.Cancel();
            if (_refreshes.Count == 0)
                foreach (var rt in _roots.Values) lock (rt.PendingLock) rt.FlushCts?.Cancel();
        }
        TryRelease(compactMemory);
    }

    public void StopIndexing()
    {
        lock (_gate)
        {
            foreach (var refresh in _refreshes) refresh.Cancel();
            foreach (var job in _activeBuilds.Values) job.Stop.Cancel();
            foreach (var rt in _roots.Values)
                lock (rt.PendingLock) rt.FlushCts?.Cancel();
            if (!_session) _releasePending = true;
        }
        TryRelease();
    }

    private void EndActivity(RootRuntime? usedRt = null)
    {
        var retireUsed = false;
        var retireSave = false;
        lock (_gate)
        {
            _inFlightQueries--;
            if (usedRt != null && --usedRt.ActiveUsers == 0 && usedRt.RetireWhenIdle)
            {
                usedRt.RetireWhenIdle = false;
                retireSave = usedRt.RetireSave;
                retireUsed = true;
            }
        }
        if (retireUsed && usedRt != null)
            Close(usedRt, retireSave);
        TryRelease();
    }

    private void TryRelease(bool compact = true)
    {
        RootRuntime[] retiring;
        lock (_gate)
        {
            if (!_releasePending || _session || _inFlightQueries != 0 || _activeBuilds.Count != 0) return;
            _releasePending = false;
            if (_roots.IsEmpty) return;
            // Loaders hold this semaphore only while registered in _activeBuilds.
            // Keep disk publication ordered without blocking UI session acquisition.
            if (!_initGate.Wait(0)) { _releasePending = true; return; }
            retiring = [.. _roots.Values];
            _roots.Clear();
        }
        try
        {
            foreach (var rt in retiring)
            {
                var count = rt.Index.Count;
                Close(rt, save: true);
                if (compact) MemoryPressureRelief.Current.NotifyLargeDirectoryLeft(count);
            }
        }
        finally { _initGate.Release(); }
    }

    private static void CancelStop(RootRuntime rt)
    {
        lock (rt.PendingLock)
        {
            rt.Stopped = true;
            rt.Stop.Cancel();
            rt.DirtyDirs.Clear();
            rt.PendingBytes = 0;
        }
    }

    private static void Close(RootRuntime rt, bool save)
    {
        CancelStop(rt);
        rt.Watcher?.Dispose();
        lock (rt.Writer)
        {
            if (save && rt.Dirty && !rt.Incomplete) Save(rt, default);
            rt.Index.Dispose();
        }
        rt.Stop.Dispose();
    }

    private void EnsureWatcher(RootRuntime rt, bool fullScan = false)
    {
        if (_disposed || _changes == null || rt.Watcher != null || rt.Stopped) return;
        lock (rt.PendingLock)
        {
            if (rt.Watcher != null || rt.Stopped) return;
            try
            {
                rt.Watcher = _changes.Watch(rt.Root, rt.Index.Current?.Checkpoint ?? 0,
                    change => OnWatcherChange(rt, change), fullScan);
                if (!fullScan && rt.Watcher is ISearchWatchHandle { RequiresFullScan: true } wh)
                {
                    if (wh.SupportsDeferredReconciliation)
                        _ = ReconcileLaterAsync(rt, wh.InitialEventId, rt.Stop.Token);
                    else
                    {
                        rt.PendingRescan = true;
                        rt.PendingCheckpoint = wh.InitialEventId;
                        ScheduleFlush(rt);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { }
        }
    }

    private async Task ReconcileLaterAsync(RootRuntime rt, ulong initial, CancellationToken token)
    {
        try
        {
            await Task.Delay(_config.DeferredReconcileDelay, token).ConfigureAwait(false);
            OnWatcherChange(rt, new SearchChange(rt.Root, true, true, initial));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) { }
    }

    private void QueuePendingDirLocked(RootRuntime rt, string directory)
    {
        if (!rt.DirtyDirs.Add(directory)) return;
        rt.PendingBytes += directory.Length * 2L;
        if (rt.DirtyDirs.Count > _config.PendingLimit || rt.PendingBytes > _config.PendingBytesLimit)
            rt.PendingRescan = true;
    }

    private void OnWatcherChange(RootRuntime rt, SearchChange change)
    {
        if (_disposed || string.IsNullOrWhiteSpace(change.Path)) return;
        var path = change.Path;
        var rescan = change.MustRescan || change.RestartWatcher;
        if (!rescan && (MxiIndexPolicy.IsIndexArtifact(path) || MxiIndexPolicy.IsExcludedUserLibrary(rt.Root, path)
            || MxiIndexPolicy.IsExcludedOrInsidePackage(rt.Root, path))) return;
        var parent = Path.GetDirectoryName(path);
        var dir = parent != null && PlatformPath.IsSameOrChild(parent, rt.Root) ? parent : rt.Root;
        lock (rt.PendingLock)
        {
            if (rt.Stopped) return;
            rt.PendingCheckpoint = Math.Max(rt.PendingCheckpoint, change.EventId);
            rt.PendingRestart |= change.RestartWatcher;
            rt.PendingRescan |= rescan;
            if (!rt.PendingRescan)
            {
                QueuePendingDirLocked(rt, dir);
                if (change.IsDirectory && (change.Kind & SearchChangeKind.Removed) == 0 &&
                    PlatformPath.IsSameOrChild(path, rt.Root)) QueuePendingDirLocked(rt, path);
            }
            if (rt.PendingRescan)
            {
                rt.DirtyDirs.Clear();
                rt.PendingBytes = 0;
            }
            ScheduleFlush(rt);
        }
    }

    private void ScheduleFlush(RootRuntime rt, TimeSpan? delay = null)
    {
        lock (rt.PendingLock)
        {
            if (rt.Stopped || rt.FlushCts != null || !rt.PendingRescan && rt.DirtyDirs.Count == 0 ||
                !_roots.TryGetValue(rt.Root, out var active) || active != rt) return;
            var timer = rt.FlushCts = CancellationTokenSource.CreateLinkedTokenSource(rt.Stop.Token);
            _ = Task.Run(async () =>
            {
                bool entered = false;
                try
                {
                    await Task.Delay(delay ?? _config.EventMergeDelay, timer.Token).ConfigureAwait(false);
                    lock (_gate)
                    {
                        timer.Token.ThrowIfCancellationRequested();
                        _inFlightQueries++;
                        entered = true;
                    }
                    Flush(rt, false, timer.Token);
                }
                catch (OperationCanceledException) { }
                finally
                {
                    var reschedule = false;
                    TimeSpan? nextDelay = null;
                    lock (rt.PendingLock)
                    {
                        if (rt.FlushCts == timer) rt.FlushCts = null;
                        if (!rt.Stopped && !rt.Stop.IsCancellationRequested && !_disposed && !_releasePending
                            && (rt.PendingRescan || rt.DirtyDirs.Count > 0))
                        {
                            reschedule = true;
                            nextDelay = rt.Retry ? _config.PermissionRetryInterval : null;
                        }
                        timer.Dispose();
                    }
                    if (reschedule) ScheduleFlush(rt, nextDelay);
                    if (entered) EndActivity();
                }
            });
        }
    }

    public readonly record struct MxiRefreshSummary(int ReadyRoots, int BuiltRoots, int UpdatedDirs);

    public async Task<MxiRefreshSummary> RefreshRootsAsync(IReadOnlyList<string> roots,
        bool includeHiddenFolders, bool releaseIfIdle, CancellationToken ct = default)
    {
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetime.Token);
        lock (_gate)
        {
            if (_disposed) return default;
            _refreshes.Add(refresh);
            _inFlightQueries++;
        }
        try
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            var token = refresh.Token;
            int ready = 0, built = 0, updated = 0;
            var runtimes = new HashSet<RootRuntime>();
            foreach (var root in roots.Distinct(PlatformPath.Comparer))
            {
                token.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(root)) continue;
                var existed = ResolveDiskCoveringRoot(NormalizeRoot(root), includeHiddenFolders) != null;
                if (!await EnsureAsync(root, includeHiddenFolders, true, false, token).ConfigureAwait(false)) continue;
                ready++;
                if (!existed) built++;
                if (ResolveLoadedCoveringRoot(NormalizeRoot(root)) is { } rt) runtimes.Add(rt);
            }
            if (ready > built)
                await Task.Delay(Math.Clamp((int)_config.EventMergeDelay.TotalMilliseconds + 100, 150, 500), token).ConfigureAwait(false);
            foreach (var rt in runtimes)
                updated += await Task.Run(() => Flush(rt, true, token), token).ConfigureAwait(false);
            return new(ready, built, updated);
        }
        finally
        {
            lock (_gate)
            {
                _refreshes.Remove(refresh);
                if (releaseIfIdle && !_session) _releasePending = true;
            }
            EndActivity();
        }
    }

    private int Flush(RootRuntime rt, bool forceSave, CancellationToken token)
    {
        lock (rt.Writer)
        {
            if (rt.Stopped) return 0;
            token.ThrowIfCancellationRequested();
            string[] dirs;
            ulong checkpoint;
            bool rescan, restart;
            lock (rt.PendingLock)
            {
                dirs = [.. rt.DirtyDirs.OrderBy(d => d.Length)];
                rt.DirtyDirs.Clear();
                rt.PendingBytes = 0;
                checkpoint = rt.PendingCheckpoint;
                rt.PendingCheckpoint = 0;
                rt.Retry = false;
                rescan = rt.PendingRescan;
                restart = rt.PendingRestart;
                rt.PendingRescan = rt.PendingRestart = false;
            }
            int updated = 0;
            try
            {
                if (restart)
                {
                    rt.Watcher?.Dispose();
                    rt.Watcher = null;
                    EnsureWatcher(rt, fullScan: true);
                    checkpoint = (rt.Watcher as ISearchWatchHandle)?.InitialEventId ?? checkpoint;
                }
                if (rescan)
                {
                    var snapshot = Build(rt, checkpoint, token, strict: false);
                    token.ThrowIfCancellationRequested();
                    rt.Index.SetSnapshot(snapshot);
                    rt.Incomplete = false;
                    updated++;
                }
                else
                {
                    var seen = new HashSet<string>(PlatformPath.Comparer);
                    var queue = new Queue<string>(dirs);
                    while (queue.TryDequeue(out var dir))
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Covers(rt.Root, dir, rt.IncludeHiddenFolders)) continue;
                        while (!Directory.Exists(dir) && !PlatformPath.PathsEqual(dir, rt.Root))
                            dir = Path.GetDirectoryName(dir) ?? rt.Root;
                        if (!Directory.Exists(dir))
                            throw new DirectoryNotFoundException(rt.Root);
                        // Watchers can coalesce a move into a single nested file event.
                        while (!rt.Index.HasDirectory(dir) && !PlatformPath.PathsEqual(dir, rt.Root))
                            dir = Path.GetDirectoryName(dir) ?? rt.Root;
                        if (!seen.Add(dir)) continue;
                        if (!DirectoryAccess.Current.CanAccess(dir))
                        {
                            if (PlatformPath.PathsEqual(dir, rt.Root)) throw new UnauthorizedAccessException();
                            continue;
                        }
                        List<CompactNameIndex.DirectoryChild> children;
                        try
                        {
                            if (!PlatformPath.PathsEqual(dir, rt.Root))
                            {
                                var attrs = File.GetAttributes(dir);
                                if ((attrs & FileAttributes.ReparsePoint) != 0 ||
                                    !rt.IncludeHiddenFolders && (attrs & FileAttributes.Hidden) != 0) continue;
                            }
                            children = EnumerateChildrenSafe(dir, token);
                        }
                        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
                        {
                            if (PlatformPath.PathsEqual(dir, rt.Root)) throw;
                            queue.Enqueue(Path.GetDirectoryName(dir) ?? rt.Root);
                            continue;
                        }
                        catch (UnauthorizedAccessException)
                        {
                            if (PlatformPath.PathsEqual(dir, rt.Root)) throw;
                            continue;
                        }
                        var added = new List<string>();
                        if (!rt.Index.ApplyDirectoryRefresh(dir, children, 0, _pinyin, out var changed, added))
                            throw new IOException();
                        if (changed) updated++;
                        foreach (var name in added)
                        {
                            var sub = Path.Combine(dir, name);
                            if (MxiIndexPolicy.CanDescend(rt.Root, sub, name, name.StartsWith('.'),
                                rt.IncludeHiddenFolders, _config, DirectoryAccess.Current.CanAccess)) queue.Enqueue(sub);
                        }
                    }
                    if (rt.Index.Current is { } current && checkpoint > current.Checkpoint)
                        current.Checkpoint = checkpoint;
                }
                rt.Dirty |= updated > 0 || checkpoint > 0;
                rt.PendingMutations += updated;
                if (rt.Dirty && (forceSave || rescan || rt.PendingMutations >= SnapshotSaveMutationThreshold ||
                    Environment.TickCount64 - rt.LastSavedTick >= SnapshotSaveDebounce.TotalMilliseconds))
                    Save(rt, token);
                return updated;
            }
            catch (OperationCanceledException)
            {
                lock (rt.PendingLock)
                {
                    if (rescan)
                    {
                        rt.PendingRescan = true;
                        rt.DirtyDirs.Clear();
                        rt.PendingBytes = 0;
                    }
                    else if (!rt.PendingRescan)
                    {
                        foreach (var d in dirs) QueuePendingDirLocked(rt, d);
                        if (rt.PendingRescan)
                        {
                            rt.DirtyDirs.Clear();
                            rt.PendingBytes = 0;
                        }
                    }
                    rt.PendingCheckpoint = Math.Max(rt.PendingCheckpoint, checkpoint);
                }
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                if (!rescan && updated != 0) rt.Incomplete = true;
                lock (rt.PendingLock)
                {
                    rt.PendingRescan = true;
                    rt.DirtyDirs.Clear();
                    rt.PendingBytes = 0;
                    rt.PendingCheckpoint = Math.Max(rt.PendingCheckpoint, checkpoint);
                    rt.Retry = true;
                }
                return 0;
            }
        }
    }

    private static bool Save(RootRuntime rt, CancellationToken token)
    {
        try
        {
            if (rt.Incomplete || !rt.Index.SaveSnapshot(rt.SnapshotPath, token)) return false;
            rt.LastSavedTick = Environment.TickCount64;
            rt.Dirty = false;
            rt.PendingMutations = 0;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return false; }
    }

    private static List<CompactNameIndex.DirectoryChild> EnumerateChildrenSafe(string dir, CancellationToken ct)
    {
        var list = new List<CompactNameIndex.DirectoryChild>(32);
        {
            var opts = new EnumerationOptions
            {
                IgnoreInaccessible = false,
                AttributesToSkip = 0,
                ReturnSpecialDirectories = false,
                BufferSize = 64 * 1024
            };
            var enumerable = new System.IO.Enumeration.FileSystemEnumerable<CompactNameIndex.DirectoryChild?>(
                dir,
                (ref System.IO.Enumeration.FileSystemEntry e) =>
                {
                    var name = e.FileName.ToString();
                    if (MxiIndexPolicy.IsIndexArtifact(name))
                        return null;
                    var attrs = e.Attributes;
                    var isDir = e.IsDirectory;
                    var isSymlink = (attrs & FileAttributes.ReparsePoint) != 0;
                    var isHidden = (attrs & FileAttributes.Hidden) != 0 || (name.Length > 0 && name[0] == '.');
                    return new CompactNameIndex.DirectoryChild(
                        name,
                        isDir,
                        isHidden,
                        isSymlink,
                        isDir || isSymlink ? 0L : e.Length,
                        e.LastWriteTimeUtc.UtcDateTime.Ticks);
                },
                opts);

            foreach (var item in enumerable)
            {
                ct.ThrowIfCancellationRequested();
                if (item.HasValue)
                    list.Add(item.Value);
            }
        }
        return list;
    }

    private static string NormalizeRoot(string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return string.IsNullOrEmpty(full) ? (Path.GetPathRoot(root) ?? "/") : full;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _session = false;
            _prewarm?.Cancel();
            _lifetime.Cancel();
        }
        StopIndexing();
    }
}
