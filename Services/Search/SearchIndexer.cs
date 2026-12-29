using System.Threading.Channels;
using MacExplorer.Indexing;

namespace MacExplorer.Services.Search;

internal interface ISearchWatchHandle : IDisposable
{
    ulong InitialEventId { get; }
    bool RequiresFullScan { get; }
    bool SupportsDeferredReconciliation => false;
}

internal interface IDiagnosticSearchChangeSource : ISearchChangeSource
{
    IDisposable Watch(string root, ulong sinceEventId, Action<SearchChange> onChange, bool fullScanFollows,
        Action<string, uint, ulong>? onRecoverySignal);
}

/// <summary>One background writer, resumable directory traversals, and independent search readers.</summary>
public sealed partial class SearchIndexer : IAsyncDisposable
{
    private readonly SearchCatalog _catalog;
    private readonly IndexConfiguration _configuration;
    private readonly IPinyinInitials _pinyin;
    private readonly ISearchChangeSource _changes;
    private readonly TimeProvider _timeProvider;
    private readonly DirectoryAccess _access;
    private readonly string _databasePath;
    private readonly string _databaseWalPath;
    private readonly string _databaseShmPath;
    private readonly string _databaseJournalPath;
    private readonly string _diagnosticsDirectory;
    private readonly string _diagnosticsDirectoryPrefix;
    private readonly string _diagnosticsStatusPath;
    private readonly string _userLibraryPath;
    private readonly object _gate = new();
    private readonly Dictionary<string, RootState> _roots = new(StringComparer.Ordinal);
    private readonly List<CancellationTokenSource> _retiredStops = [];
    private readonly Channel<byte> _work = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly Queue<RootState> _ready = new(), _urgentReady = new();
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _worker;
    private bool _disposed;
    private Task? _disposeTask;
    internal Func<bool>? AutoIndexEnabledProvider { get; set; }
    private long _receivedEvents, _filteredEvents, _checkedEntries, _inserted, _updated, _deleted, _directoryScans, _fullScans;
    private long _pendingPeak, _pendingBytesPeak, _coalescedRecoveries, _incrementalStarts;
    private readonly Dictionary<SearchWorkReason, long> _scanReasons = [];

    private static readonly HashSet<string> ExcludedNames = new(StringComparer.Ordinal)
    {
        ".git", ".svn", ".hg", "node_modules", ".cache", ".gradle", "DerivedData",
        ".Spotlight-V100", ".fseventsd", ".Trash", ".Trashes"
    };
    private static readonly HashSet<string> Packages = new(StringComparer.OrdinalIgnoreCase)
    {
        ".app", ".photoslibrary", ".musiclibrary", ".photobooth", ".fcpbundle",
        ".bundle", ".framework", ".plugin", ".appex", ".kext", ".pvm", ".vmwarevm"
    };

    public SearchIndexer(SearchCatalog catalog, IndexConfiguration configuration, IPinyinInitials pinyin,
        ISearchChangeSource changes, TimeProvider? timeProvider = null)
    {
        _catalog = catalog; _configuration = configuration; _pinyin = pinyin; _changes = changes;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _access = DirectoryAccess.Current;
        _databasePath = SearchPath.Normalize(_configuration.DatabasePath);
        _databaseWalPath = _databasePath + "-wal";
        _databaseShmPath = _databasePath + "-shm";
        _databaseJournalPath = _databasePath + "-journal";
        _diagnosticsDirectory = Path.Combine(Path.GetDirectoryName(_databasePath)!, "Logs");
        _diagnosticsDirectoryPrefix = SearchPath.Prefix(_diagnosticsDirectory);
        _diagnosticsStatusPath = Path.Combine(_diagnosticsDirectory, "search-index-status.json");
        _userLibraryPath = SearchPath.UserLibrary;
        if (_traceToStderr) RequestDiagnostics();
        _access.GrantsChanged += OnGrantsChanged;
        _diagnosticWorker = Task.Run(DiagnosticsAsync);
        _worker = Task.Run(WorkAsync);
    }

    internal sealed record DirectoryError(string Directory, string? Entry, string ExceptionType, int HResult, string Message);
    private sealed class Traversal(SearchWork[] items)
    {
        private readonly LinkedList<SearchWork> _items = new(items);
        public int Count => _items.Count;
        public SearchWork? First => _items.First?.Value;
        public void Enqueue(SearchWork work) => _items.AddLast(work);
        public SearchWork Dequeue() { var work = _items.First!.Value; _items.RemoveFirst(); return work; }
        public void AddChildren(List<string> children, SearchWorkReason reason)
        { for (var i = children.Count - 1; i >= 0; i--) _items.AddFirst(new SearchWork(children[i], SearchWorkKind.Recursive, reason)); }
    }
    private sealed class Generation(long number, ulong observed, SearchWork[] work, bool restart)
    {
        public long Number = number;
        public ulong Observed = observed;
        public readonly Traversal Work = new(work);
        public bool Restart = restart, Started;
        public bool Urgent = work.Any(item => item.Urgent);
        public bool FullScan, IsJournalRecovery;
    }
    private sealed class RootState(string root, IndexConfiguration configuration, CancellationToken lifetimeToken)
    {
        public string Root { get; } = root;
        public SearchIndexStatus Status = new(root, SearchIndexPhase.Building);
        public readonly SearchPendingWork Pending = new(root, configuration.PendingLimit, configuration.PendingBytesLimit);
        public readonly List<Generation> Generations = [];
        public readonly Dictionary<string, DirectoryError> DirectoryErrors = new(StringComparer.Ordinal);
        public readonly Queue<SearchRecoveryEvent> RecentRecoveries = new(MaxRecentRecoveryEvents);
        public readonly CancellationTokenSource RunStop = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        public string? WatcherError;
        public SearchIndexStartupReport? Startup;
        public SearchWork? ActiveWork;
        public TaskCompletionSource<bool> Changed = NewSignal();
        public IDisposable? Watcher;
        public bool Queued, PriorityQueued, Running, Started, RestartWatcher, IncludeHiddenFolders, Deferred, RequireReconciliation, Stopped;
        public bool DeferredRestartWatcher, TrailingRecovery, TrailingRestartWatcher, IsIncremental;
        public long ChangedEntries;
        public string? CurrentPath;
        public SearchWorkReason? DeferredReason;
        public ulong ObservedId, Checkpoint, RetiredObserved;
        public long? LastAttemptTick;
        public long NextGeneration, LastProgressTick, CoalescedRecoveries;
        public long DirectoryErrorsRevision, PersistedDirectoryErrorsRevision;
        public long? LastFullScanTick, LastJournalRecoveryTick;
        public long? LastFullScanCompletedUtcTicks;
        public Dictionary<string, long> RecentDirectoryReconciles { get; } = new(Platforms.Abstractions.PlatformPath.Comparer);
        public (string Path, uint RawFlags, ulong EventId)? PendingRecoverySignal;
        public CancellationTokenSource? Cooldown;
        public Task? CooldownTask;
        public Task? PermissionRetryTask;
    }

    private static TaskCompletionSource<bool> NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private void Pulse(RootState state, bool diagnostics = true)
    {
        var previous = state.Changed; state.Changed = NewSignal(); previous.TrySetResult(true);
        if (diagnostics) RequestDiagnostics();
    }

    public bool EnsureRoot(string directory, bool includeHiddenFolders = false)
    {
        _access.EnsureAccess(directory);
        var root = SearchPath.Normalize(directory);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var state = FindState(root);
            if (state == null)
            {
                state = new(root, _configuration, _lifetime.Token) { IncludeHiddenFolders = includeHiddenFolders };
                _roots.Add(root, state);
                Pulse(state);
                Queue(state);
                return true;
            }
            if (includeHiddenFolders && !state.IncludeHiddenFolders)
            {
                state.IncludeHiddenFolders = true;
                AddWork(state, new(state.Root, SearchWorkKind.Recursive, SearchWorkReason.Coverage));
                return true;
            }
            if (!state.Running && !state.Queued && (state.Status.Phase == SearchIndexPhase.Unavailable || state.Watcher == null)
                && (state.LastAttemptTick is not { } attempt || _timeProvider.GetElapsedTime(attempt) > TimeSpan.FromSeconds(30)))
                AddWork(state, new(state.Root, SearchWorkKind.Recursive, SearchWorkReason.WatcherRecovery));
            return false;
        }
    }

    public void Refresh(string directory)
    {
        EnsureRoot(directory);
        lock (_gate)
        {
            var state = FindState(SearchPath.Normalize(directory))!;
            state.RestartWatcher = true;
            AddWork(state, new(state.Root, SearchWorkKind.Recursive, SearchWorkReason.Refresh));
        }
    }

    public void ReconcileDirectory(string directory, bool force = false)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            return;
        string path;
        try { path = SearchPath.Normalize(directory); }
        catch { return; }

        lock (_gate)
        {
            if (_disposed) return;
            var state = FindState(path);
            if (state == null || state.Stopped || !state.Started || state.Watcher == null)
                return;
            if (IsIndexArtifact(path) || IsExcludedUserLibrary(state, path)
                || !_configuration.ShouldIndexUnderRoot(state.Root, path)
                || !_access.CanAccess(path))
                return;
            if (state.Generations.Any(g => g.FullScan) || state.Pending.HasUrgentRoot)
                return;

            var now = _timeProvider.GetTimestamp();
            var cooldown = force
                ? _configuration.ForcedDirectoryReconcileCooldown
                : _configuration.DirectoryReconcileCooldown;
            if (state.RecentDirectoryReconciles.TryGetValue(path, out var lastTick)
                && _timeProvider.GetElapsedTime(lastTick, now) < cooldown)
                return;

            if (state.RecentDirectoryReconciles.Count >= 512)
                PruneRecentDirectoryReconcilesLocked(state, now);
            state.RecentDirectoryReconciles[path] = now;
            AddWork(state, new(path, SearchWorkKind.Directory, SearchWorkReason.Change));
        }
    }

    private void PruneRecentDirectoryReconcilesLocked(RootState state, long now)
    {
        var expired = _configuration.DirectoryReconcileCooldown;
        var stale = state.RecentDirectoryReconciles
            .Where(kv => _timeProvider.GetElapsedTime(kv.Value, now) >= expired)
            .Select(kv => kv.Key)
            .ToArray();
        foreach (var key in stale)
            state.RecentDirectoryReconciles.Remove(key);
        if (state.RecentDirectoryReconciles.Count >= 512)
        {
            var oldest = state.RecentDirectoryReconciles
                .OrderBy(kv => kv.Value)
                .Take(state.RecentDirectoryReconciles.Count - 256)
                .Select(kv => kv.Key)
                .ToArray();
            foreach (var key in oldest)
                state.RecentDirectoryReconciles.Remove(key);
        }
    }

    public (SearchIndexStatus Status, Task Changed) Observe(string directory)
    {
        var root = SearchPath.Normalize(directory);
        lock (_gate)
        {
            var state = FindState(root);
            return state == null ? (new SearchIndexStatus(root, SearchIndexPhase.Unavailable), Task.CompletedTask)
                : (state.Status with { Root = root }, state.Changed.Task);
        }
    }

    private RootState? FindState(string root) => _roots.Values
        .Where(state => IsWithinNoAlloc(root, state.Root) && CanDescend(state, root))
        .OrderByDescending(state => state.Root.Length).FirstOrDefault();

    public (int TotalRoots, int BusyRoots) GetRuntimeSummary()
    {
        var progress = GetRuntimeProgress();
        return (progress.TotalRoots, progress.BusyRoots);
    }

    public (int TotalRoots, int BusyRoots, long ProcessedEntries, long ChangedEntries, string? CurrentPath, bool IsIncremental) GetRuntimeProgress()
    {
        lock (_gate)
        {
            var busy = 0;
            long processed = 0;
            long changed = 0;
            string? currentPath = null;
            var isIncremental = false;
            foreach (var state in _roots.Values)
            {
                if (state.Status.IsBusy || state.Running || state.Queued)
                {
                    busy++;
                    processed += state.Status.IndexedEntries;
                    changed += state.ChangedEntries;
                    isIncremental |= state.IsIncremental;
                    if (!string.IsNullOrEmpty(state.CurrentPath))
                        currentPath = state.CurrentPath;
                }
            }
            return (_roots.Count, busy, processed, changed, currentPath, isIncremental);
        }
    }

    public void EnsureIncrementalUpdate(string directory, bool includeHiddenFolders = false)
    {
        _access.EnsureAccess(directory);
        var root = SearchPath.Normalize(directory);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var state = FindState(root);
            if (state == null)
            {
                state = new(root, _configuration, _lifetime.Token) { IncludeHiddenFolders = includeHiddenFolders };
                _roots.Add(root, state);
                Pulse(state);
                Queue(state);
                return;
            }
            if (includeHiddenFolders && !state.IncludeHiddenFolders)
                state.IncludeHiddenFolders = true;
            if (!state.Running && !state.Queued)
            {
                state.IsIncremental = true;
                state.ChangedEntries = 0;
                state.Status = state.Status with
                {
                    Phase = SearchIndexPhase.Building,
                    IndexedEntries = 0,
                    ChangedEntries = 0,
                    IsIncremental = true,
                    CurrentPath = state.Root
                };
                AddWork(state, new(state.Root, SearchWorkKind.Recursive, SearchWorkReason.JournalRecovery));
            }
        }
    }

    public void StopAllRoots()
    {
        var watchers = new List<IDisposable>();
        var stops = new List<CancellationTokenSource>();
        var stopsToDispose = new List<CancellationTokenSource>();
        lock (_gate)
        {
            if (_roots.Count == 0) return;
            foreach (var state in _roots.Values)
            {
                state.Stopped = true;
                state.Queued = false;
                state.PriorityQueued = false;
                state.Pending.Clear();
                state.Generations.Clear();
                state.Deferred = false;
                state.DeferredReason = null;
                state.DeferredRestartWatcher = false;
                state.TrailingRecovery = false;
                state.TrailingRestartWatcher = false;
                state.Cooldown?.Cancel();
                stops.Add(state.RunStop);
                if (!state.Running && (state.PermissionRetryTask == null || state.PermissionRetryTask.IsCompleted))
                    stopsToDispose.Add(state.RunStop);
                else
                    _retiredStops.Add(state.RunStop);
                if (state.Watcher != null)
                {
                    watchers.Add(state.Watcher);
                    state.Watcher = null;
                }
                state.Status = state.Status with { Phase = SearchIndexPhase.Unavailable, Error = null };
                Pulse(state, diagnostics: false);
            }
            _roots.Clear();
            _ready.Clear();
            _urgentReady.Clear();
            RequestDiagnostics();
        }

        foreach (var stop in stops)
        {
            try { stop.Cancel(); } catch { }
        }
        foreach (var watcher in watchers)
        {
            try { watcher.Dispose(); } catch { }
        }
        foreach (var stop in stopsToDispose)
        {
            try { stop.Dispose(); } catch { }
        }
    }

    private void Queue(RootState state)
    {
        if (_disposed || state.Stopped || state.Running) return;
        var urgent = state.Pending.HasUrgent || state.Generations.Any(generation => generation.Urgent);
        if (state.Queued && (!urgent || state.PriorityQueued)) return;
        state.Queued = true; state.PriorityQueued = urgent;
        (urgent ? _urgentReady : _ready).Enqueue(state);
        _work.Writer.TryWrite(0);
    }

    private RootState? TakeReady()
    {
        while (_urgentReady.TryDequeue(out var state))
            if (state.Queued && state.PriorityQueued)
            { state.Queued = state.PriorityQueued = false; return state; }
        while (_ready.TryDequeue(out var state))
            if (state.Queued && !state.PriorityQueued) { state.Queued = false; return state; }
        return null;
    }

    private void AddWork(RootState state, SearchWork work)
    {
        state.Pending.Add(work);
        if (work.Path == state.Root && work.Kind == SearchWorkKind.Recursive && work.Urgent)
        {
            state.Deferred = false;
            state.DeferredReason = null;
            state.DeferredRestartWatcher = false;
            state.Cooldown?.Cancel();
            if (work.Reason == SearchWorkReason.Refresh)
            {
                state.TrailingRecovery = false;
                state.TrailingRestartWatcher = false;
            }
        }
        _pendingPeak = Math.Max(_pendingPeak, state.Pending.Count);
        _pendingBytesPeak = Math.Max(_pendingBytesPeak, state.Pending.Bytes);
        DeferOverflow(state);
        state.Status = state.Status with { Phase = SearchIndexPhase.Building };
        Pulse(state);
        if (state.Pending.Count != 0) Queue(state);
    }

    private void EnsureCooldownLocked(RootState state, TimeSpan delay)
    {
        if (state.Cooldown != null && !state.Cooldown.IsCancellationRequested) return;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        state.Cooldown = cancellation;
        state.CooldownTask = RequeueDeferredAsync(state, delay, cancellation);
    }

    private void DeferOverflow(RootState state)
    {
        if (state.LastFullScanTick is { } last)
        {
            var remaining = _configuration.OverflowFullScanCooldown - _timeProvider.GetElapsedTime(last);
            if (remaining > TimeSpan.Zero && state.Pending.RemoveOverflow() != null)
            {
                state.Deferred = state.RequireReconciliation = true;
                state.DeferredReason ??= SearchWorkReason.OverflowFallback;
                RequestDiagnostics();
                EnsureCooldownLocked(state, remaining);
            }
        }
    }

    private string HandleRootJournalRecoveryLocked(RootState state, bool restartWatcher)
    {
        if (state.Generations.Any(g => g.FullScan))
        {
            state.TrailingRecovery = true;
            state.TrailingRestartWatcher |= restartWatcher;
            state.RequireReconciliation = true;
            state.CoalescedRecoveries++;
            _coalescedRecoveries++;
            Pulse(state);
            return "Trailing";
        }
        if (state.Pending.HasUrgentRoot)
        {
            if (restartWatcher) state.RestartWatcher = true;
            state.CoalescedRecoveries++;
            _coalescedRecoveries++;
            RequestDiagnostics();
            return "CoalescedPending";
        }
        if (state.LastJournalRecoveryTick is { } lastRecovery)
        {
            var remaining = _configuration.OverflowFullScanCooldown - _timeProvider.GetElapsedTime(lastRecovery);
            if (remaining > TimeSpan.Zero)
            {
                var alreadyDeferred = state.Deferred && state.DeferredReason == SearchWorkReason.JournalRecovery;
                state.Deferred = state.RequireReconciliation = true;
                state.DeferredReason = SearchWorkReason.JournalRecovery;
                state.DeferredRestartWatcher |= restartWatcher;
                state.CoalescedRecoveries++;
                _coalescedRecoveries++;
                state.Status = state.Status with { Phase = SearchIndexPhase.Building };
                EnsureCooldownLocked(state, remaining);
                Pulse(state);
                return alreadyDeferred ? "CoalescedDeferred" : "Deferred";
            }
        }
        if (restartWatcher) state.RestartWatcher = true;
        AddWork(state, new(state.Root, SearchWorkKind.Recursive, SearchWorkReason.JournalRecovery));
        return "Queued";
    }

    private static bool HasBlockingDeferredWork(RootState state) =>
        state.Deferred && state.DeferredReason != SearchWorkReason.ScheduledReconcile;

    private void ScheduleDeferredReconcileIfStaleLocked(RootState state)
    {
        var interval = _configuration.DeferredReconcileInterval;
        if (interval <= TimeSpan.Zero)
            return;
        var lastTicks = state.LastFullScanCompletedUtcTicks ?? 0;
        var nowTicks = _timeProvider.GetUtcNow().UtcTicks;
        var elapsed = lastTicks > 0 && nowTicks >= lastTicks
            ? TimeSpan.FromTicks(nowTicks - lastTicks)
            : TimeSpan.MaxValue;
        if (elapsed < interval)
            return;
        state.Deferred = true;
        state.DeferredReason = SearchWorkReason.ScheduledReconcile;
        EnsureCooldownLocked(state, _configuration.DeferredReconcileDelay);
    }

    private async Task RequeueDeferredAsync(RootState state, TimeSpan delay, CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(delay, _timeProvider, cancellation.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (_disposed || cancellation.IsCancellationRequested || !state.Deferred) return;
                var reason = state.DeferredReason ?? SearchWorkReason.OverflowFallback;
                var restart = state.DeferredRestartWatcher;
                state.Deferred = false;
                state.DeferredReason = null;
                state.DeferredRestartWatcher = false;
                if (reason == SearchWorkReason.ScheduledReconcile)
                {
                    if (state.Stopped || state.Generations.Any(g => g.FullScan) || state.Pending.HasUrgentRoot)
                        return;
                    state.Pending.Add(new(state.Root, SearchWorkKind.Recursive, reason));
                    // The idle delay is non-blocking. Once queued, stay busy through the checkpoint write.
                    state.Status = state.Status with { Phase = SearchIndexPhase.Building };
                    Pulse(state);
                    Queue(state);
                    return;
                }
                if (state.Generations.Any(g => g.FullScan))
                {
                    state.TrailingRecovery = true;
                    state.TrailingRestartWatcher |= restart;
                    state.RequireReconciliation = true;
                    Pulse(state);
                    return;
                }
                if (restart) state.RestartWatcher = true;
                state.Pending.Add(new(state.Root, SearchWorkKind.Recursive, reason));
                Pulse(state);
                Queue(state);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            lock (_gate) if (ReferenceEquals(state.Cooldown, cancellation)) state.Cooldown = null;
            cancellation.Dispose();
        }
    }

    private void OnRecoverySignal(RootState state, string path, uint rawFlags, ulong eventId)
    {
        lock (_gate) state.PendingRecoverySignal = (path, rawFlags, eventId);
    }

    private IDisposable CreateWatch(RootState state, ulong sinceEventId, bool fullScanFollows) =>
        _changes is IDiagnosticSearchChangeSource diagnosticSource
            ? diagnosticSource.Watch(state.Root, sinceEventId, change => OnChange(state, change), fullScanFollows,
                (path, flags, id) => OnRecoverySignal(state, path, flags, id))
            : _changes.Watch(state.Root, sinceEventId, change => OnChange(state, change), fullScanFollows);

    private void OnChange(RootState state, SearchChange change)
    {
        lock (_gate)
        {
            _receivedEvents++;
            if (_disposed || state.Stopped || IsIndexArtifact(change.Path))
            { _filteredEvents++; return; }
            if (IsExcludedUserLibrary(state, change.Path) || !_configuration.ShouldIndexUnderRoot(state.Root, change.Path))
            {
                state.ObservedId = Math.Max(state.ObservedId, change.EventId);
                _filteredEvents++;
                return;
            }
            if (!_access.CanAccess(state.Root) || !_access.CanAccess(change.Path))
            { _filteredEvents++; return; }
            state.ObservedId = change.RestartWatcher ? change.EventId : Math.Max(state.ObservedId, change.EventId);
            if (change.MustRescan)
            {
                uint rawFlags = 0;
                if (state.PendingRecoverySignal is { } pending
                    && pending.EventId == change.EventId
                    && string.Equals(pending.Path, change.Path, StringComparison.Ordinal))
                {
                    rawFlags = pending.RawFlags;
                    state.PendingRecoverySignal = null;
                }
                var scope = IsWithinNoAlloc(change.Path, state.Root) ? change.Path : state.Root;
                if (scope != state.Root)
                {
                    state.RestartWatcher |= change.RestartWatcher;
                    var scopeParent = Path.GetDirectoryName(scope);
                    if (scopeParent != null && CanDescend(state, scopeParent))
                        AddWork(state, new(scopeParent, SearchWorkKind.Directory, SearchWorkReason.JournalRecovery));
                    AddWork(state, new(scope, SearchWorkKind.Recursive, SearchWorkReason.JournalRecovery));
                    RecordRecoveryEventLocked(state, scope, rawFlags, change.EventId, "Subtree");
                    return;
                }
                var disposition = HandleRootJournalRecoveryLocked(state, change.RestartWatcher);
                RecordRecoveryEventLocked(state, scope, rawFlags, change.EventId, disposition);
                return;
            }
            state.RestartWatcher |= change.RestartWatcher;
            if (!IsWithinNoAlloc(change.Path, state.Root)) { _filteredEvents++; return; }
            var parent = Path.GetDirectoryName(change.Path);
            if (change.Path == state.Root && change.IsDirectory)
            { AddWork(state, new(state.Root, SearchWorkKind.Directory)); return; }
            if (parent == null || !CanDescend(state, parent) || change.Path.EndsWith(".fkfinder-tmp", StringComparison.OrdinalIgnoreCase))
            { _filteredEvents++; return; }
            if (change.Kind == SearchChangeKind.Modified || !change.IsDirectory && change.Kind != SearchChangeKind.Unknown)
            {
                AddWork(state, new(change.Path, SearchWorkKind.Entry));
                return;
            }
            AddWork(state, new(parent, SearchWorkKind.Directory));
            if (change.IsDirectory && CanDescend(state, change.Path)
                && change.Kind != SearchChangeKind.Removed)
                AddWork(state, new(change.Path, SearchWorkKind.Recursive));
        }
    }

    private void OnGrantsChanged()
    {
        var watchers = new List<IDisposable>();
        lock (_gate)
        {
            if (_disposed) return;
            foreach (var state in _roots.Values)
            {
                if (_access.CanAccess(state.Root))
                {
                    if (state.Status.Phase == SearchIndexPhase.Unavailable)
                        AddWork(state, new(state.Root, SearchWorkKind.Recursive, SearchWorkReason.AccessRecovery));
                }
                else
                {
                    if (state.Watcher != null) watchers.Add(state.Watcher);
                    state.Watcher = null; state.Pending.Clear(); state.Generations.Clear();
                    state.Deferred = false; state.DeferredReason = null; state.DeferredRestartWatcher = false;
                    state.TrailingRecovery = false; state.TrailingRestartWatcher = false;
                    state.Cooldown?.Cancel(); state.LastAttemptTick = null;
                    state.Status = state.Status with { Phase = SearchIndexPhase.Unavailable, Error = "目录授权已撤销。" };
                    Pulse(state);
                }
            }
        }
        foreach (var watcher in watchers) watcher.Dispose();
        if (AutoIndexEnabledProvider?.Invoke() ?? true)
        {
            foreach (var root in _access.AuthorizedRoots)
                if (Directory.Exists(root)) EnsureRoot(root);
        }
    }

    private Generation Capture(RootState state)
    {
        var work = state.Pending.Take();
        var generation = new Generation(++state.NextGeneration, state.ObservedId, work, state.RestartWatcher);
        generation.FullScan = work.Any(item => item.Path == state.Root && item.Kind == SearchWorkKind.Recursive);
        state.RestartWatcher = false;
        if (generation.FullScan)
        {
            generation.IsJournalRecovery = work.Any(item => item.Path == state.Root && item.Kind == SearchWorkKind.Recursive
                && item.Reason == SearchWorkReason.JournalRecovery);
            // This traversal covers all earlier work; acknowledge it only when the new traversal finishes.
            state.Generations.Clear();
            state.Deferred = false;
            state.DeferredReason = null;
            state.DeferredRestartWatcher = false;
            state.Cooldown?.Cancel();
            state.RequireReconciliation = true;
        }
        state.Generations.Add(generation);
        return generation;
    }

    private async Task InitializeRootAsync(RootState state, CancellationToken ct)
    {
        try
        {
            _access.EnsureAccess(state.Root);
            var persisted = await _catalog.GetRootStateAsync(state.Root, ct).ConfigureAwait(false);
            bool canResume;
            lock (_gate)
            {
                if (_disposed || !_access.CanAccess(state.Root))
                {
                    state.Started = true;
                    return;
                }
                state.LastAttemptTick = _timeProvider.GetTimestamp();
                state.Started = true;
                var hasQueuedFullScan = state.RestartWatcher || state.Pending.HasUrgentRoot;
                var hasResumableCoverage = persisted.Phase == SearchIndexPhase.Ready && persisted.Failures.Length == 0
                    || persisted.Phase == SearchIndexPhase.Partial && persisted.Failures.Length > 0
                       && persisted.Failures.All(error => IsRetryablePermissionFailure(state, error));
                canResume = !hasQueuedFullScan
                    && (!state.IncludeHiddenFolders || persisted.IncludeHidden)
                    && persisted.Checkpoint > 0
                    && hasResumableCoverage
                    && persisted.HasEntries
                    && Directory.Exists(state.Root);
                state.Startup = new(persisted.Phase.ToString(), persisted.Checkpoint, persisted.HasEntries,
                    canResume ? "Resume" : hasQueuedFullScan ? "QueuedFullScan" : persisted.HasEntries ? "IncrementalReconcile" : "InitialScan");
                if (persisted.HasEntries)
                {
                    state.IsIncremental = true;
                    state.Status = state.Status with { IsIncremental = true };
                }
                if (canResume)
                {
                    state.Checkpoint = state.RetiredObserved = state.ObservedId = persisted.Checkpoint;
                    state.LastFullScanCompletedUtcTicks = persisted.LastFullScanTicks > 0 ? persisted.LastFullScanTicks : null;
                    foreach (var failure in persisted.Failures)
                        if (IsExcludedUserLibrary(state, failure.Directory)) state.DirectoryErrorsRevision++;
                        else state.DirectoryErrors.Add(failure.Directory, failure);
                }
                else
                {
                    state.Checkpoint = state.RetiredObserved = (hasResumableCoverage || persisted.HasEntries) && persisted.Checkpoint > 0
                        ? persisted.Checkpoint : 0;
                    if (!hasQueuedFullScan)
                        AddWork(state, new(state.Root, SearchWorkKind.Recursive,
                            persisted.HasEntries ? SearchWorkReason.JournalRecovery : SearchWorkReason.Initial));
                }
            }
            if (!canResume) return;

            try
            {
                var watcher = CreateWatch(state, persisted.Checkpoint, fullScanFollows: false);
                var requiresFullScan = false;
                var supportsDeferredReconciliation = false;
                ulong baselineEventId = 0;
                if (watcher is ISearchWatchHandle handle)
                {
                    requiresFullScan = handle.RequiresFullScan;
                    supportsDeferredReconciliation = handle.SupportsDeferredReconciliation;
                    baselineEventId = handle.InitialEventId;
                }
                var retained = false;
                lock (_gate)
                {
                    if (_access.CanAccess(state.Root) && !_disposed && !state.Stopped)
                    {
                        state.Watcher = watcher;
                        state.WatcherError = null;
                        retained = true;
                        if (requiresFullScan && supportsDeferredReconciliation)
                        {
                            state.Startup = state.Startup! with { Decision = "DeferredReconcile" };
                            state.IsIncremental = true;
                            state.ObservedId = baselineEventId;
                            state.Checkpoint = state.RetiredObserved = Math.Max(1ul, baselineEventId);
                            ScheduleDeferredReconcileIfStaleLocked(state);
                        }
                        else if (requiresFullScan)
                        {
                            state.Startup = state.Startup! with { Decision = persisted.HasEntries ? "IncrementalReconcile" : "StartupFallback" };
                            // Reset checkpoint to the fresh watch baseline so wrapped/reset FSEvents IDs do not loop full scans forever.
                            state.Checkpoint = state.RetiredObserved = baselineEventId;
                            if (persisted.HasEntries)
                                state.IsIncremental = true;
                            state.ObservedId = baselineEventId;
                            RecordRecoveryEventLocked(state, state.Root, 0x8u, baselineEventId,
                                persisted.HasEntries ? "IncrementalReconcile" : "StartupFallback");
                            AddWork(state, new(state.Root, SearchWorkKind.Recursive,
                                persisted.HasEntries ? SearchWorkReason.JournalRecovery : SearchWorkReason.Initial));
                        }
                        else
                        {
                            _incrementalStarts++;
                        }
                    }
                }
                if (!retained) { watcher.Dispose(); _access.EnsureAccess(state.Root); }
            }
            catch (Exception ex) { lock (_gate) state.WatcherError = "变更监听不可用: " + ex.Message; }

            lock (_gate)
            {
                state.Status = CompletedStatus(state);
                StartPermissionRetriesLocked(state);
                if (state.Pending.Count != 0 || state.Generations.Count != 0 || HasBlockingDeferredWork(state) || state.TrailingRecovery)
                    state.Status = state.Status with { Phase = SearchIndexPhase.Building };
                Pulse(state);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            SetError(state, state.Root, null, ex);
            lock (_gate)
            {
                state.Started = true;
                state.Status = CompletedStatus(state);
                Pulse(state);
            }
        }
    }

    private async Task WorkAsync()
    {
        var ct = _lifetime.Token;
        try
        {
            await foreach (var signal in _work.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            while (true)
            {
                RootState? state;
                bool needsStartup;
                bool merge;
                CancellationToken rootCt;
                lock (_gate)
                {
                    state = TakeReady();
                    if (state == null) break;
                    if (state.Stopped) continue;
                    state.Running = true;
                    needsStartup = !state.Started;
                    merge = !needsStartup && state.Generations.Count == 0 && state.Pending.Count > 0 && !state.Pending.HasUrgent;
                    rootCt = state.RunStop.Token;
                }
                try
                {
                    if (needsStartup)
                    {
                        await InitializeRootAsync(state, rootCt).ConfigureAwait(false);
                        var hasWork = false;
                        lock (_gate)
                        {
                            hasWork = !state.Stopped && (state.Pending.Count != 0 || state.Generations.Count != 0);
                            if (!hasWork) state.Running = false;
                        }
                        if (!hasWork) continue;
                    }
                    if (merge) await Task.Delay(_configuration.EventMergeDelay, _timeProvider, rootCt).ConfigureAwait(false);
                    Generation? generation;
                    SearchWork? item;
                    lock (_gate)
                    {
                        if (state.Stopped) { state.Running = false; continue; }
                        DeferOverflow(state);
                        var active = state.Generations.Where(g => g.Urgent).OrderBy(g => g.FullScan).ThenBy(g => g.Number).FirstOrDefault();
                        if (state.Pending.Count > 0 && (state.Generations.Count == 0 || state.Pending.HasUrgentRoot
                            || (active == null || active.FullScan) && state.Pending.HasUrgent)) Capture(state);
                        generation = state.Generations.OrderByDescending(g => g.Urgent).ThenBy(g => g.FullScan).ThenBy(g => g.Number).FirstOrDefault();
                        item = generation?.Work.Dequeue();
                        state.ActiveWork = item;
                    }
                    if (generation != null && item != null)
                    {
                        try
                        {
                            _access.EnsureAccess(state.Root);
                            if (!generation.Started) await StartGenerationAsync(state, generation, item, rootCt).ConfigureAwait(false);
                            if (item.Kind == SearchWorkKind.Entry)
                            {
                                var entries = new List<string>(16) { item.Path };
                                lock (_gate)
                                    while (entries.Count < 256 && generation.Work.First is { Kind: SearchWorkKind.Entry })
                                        entries.Add(generation.Work.Dequeue().Path);
                                await UpdateEntriesAsync(state, generation, entries, rootCt).ConfigureAwait(false);
                            }
                            else if (CanDescend(state, item.Path))
                            {
                                var children = await ScanDirectoryAsync(state, generation, item.Path, item.Kind == SearchWorkKind.Recursive, rootCt).ConfigureAwait(false);
                                lock (_gate)
                                    if (!state.Stopped && state.Generations.Contains(generation))
                                        generation.Work.AddChildren(children, item.Reason);
                            }
                        }
                        catch (OperationCanceledException) when (rootCt.IsCancellationRequested || ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            SetError(state, item.Kind == SearchWorkKind.Entry ? Path.GetDirectoryName(item.Path) ?? state.Root : item.Path,
                                item.Kind == SearchWorkKind.Entry ? item.Path : null, ex);
                        }
                        try { await FinishStepAsync(state, generation, rootCt).ConfigureAwait(false); }
                        catch (OperationCanceledException) when (rootCt.IsCancellationRequested || ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            SetError(state, state.Root, null, ex);
                            lock (_gate) { if (!state.Stopped) { state.Status = CompletedStatus(state); Pulse(state); } }
                        }
                    }
                }
                catch (OperationCanceledException) when (rootCt.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    lock (_gate) { state.ActiveWork = null; state.Running = false; }
                    continue;
                }
                lock (_gate)
                {
                    state.ActiveWork = null;
                    state.Running = false;
                    if (!state.Stopped && (state.Pending.Count != 0 || state.Generations.Count != 0)) Queue(state);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task StartGenerationAsync(RootState state, Generation generation, SearchWork first, CancellationToken ct)
    {
        generation.Started = true;
        state.LastAttemptTick = _timeProvider.GetTimestamp();
        if (!state.Started)
        {
            state.Checkpoint = state.RetiredObserved = await _catalog.GetCheckpointAsync(state.Root, ct).ConfigureAwait(false);
            state.Started = true;
        }
        if (generation.Restart)
        {
            state.Watcher?.Dispose();
            lock (_gate) { state.Watcher = null; state.Checkpoint = state.RetiredObserved = 0; }
        }
        if (generation.FullScan)
        {
            lock (_gate)
            {
                state.DirectoryErrors.Clear();
                state.DirectoryErrorsRevision++;
                state.Status = state.Status with { IndexedEntries = 0 };
                _fullScans++; _scanReasons[first.Reason] = _scanReasons.GetValueOrDefault(first.Reason) + 1;
            }
        }
        if (state.Watcher == null)
        {
            try
            {
                ulong priorObserved;
                lock (_gate) priorObserved = state.ObservedId;
                var watcher = CreateWatch(state, state.Checkpoint, generation.FullScan);
                var requiresFullScan = false;
                var supportsDeferredReconciliation = false;
                ulong baselineEventId = 0;
                if (watcher is ISearchWatchHandle handle)
                {
                    requiresFullScan = handle.RequiresFullScan;
                    supportsDeferredReconciliation = handle.SupportsDeferredReconciliation;
                    baselineEventId = handle.InitialEventId;
                }
                var retained = false;
                lock (_gate)
                {
                    if (_access.CanAccess(state.Root) && !_disposed && !state.Stopped)
                    {
                        state.Watcher = watcher;
                        if (generation.FullScan
                            && ((requiresFullScan && !supportsDeferredReconciliation)
                                || (baselineEventId > 0 && baselineEventId < state.Checkpoint)))
                        {
                            var liveObserved = state.ObservedId != priorObserved
                                ? Math.Max(state.ObservedId, baselineEventId)
                                : baselineEventId;
                            state.Checkpoint = state.RetiredObserved = baselineEventId;
                            state.ObservedId = liveObserved;
                            generation.Observed = liveObserved;
                        }
                        else if (generation.FullScan && baselineEventId > 0)
                        {
                            state.ObservedId = Math.Max(state.ObservedId, baselineEventId);
                            generation.Observed = Math.Max(generation.Observed, baselineEventId);
                        }
                        retained = true;
                    }
                }
                if (!retained) { watcher.Dispose(); _access.EnsureAccess(state.Root); }
                lock (_gate) state.WatcherError = null;
            }
            catch (Exception ex) { lock (_gate) state.WatcherError = "变更监听不可用: " + ex.Message; }
        }
    }

    private async Task FinishStepAsync(RootState state, Generation generation, CancellationToken ct)
    {
        ulong checkpoint;
        SearchIndexPhase phase;
        DirectoryError[]? failures;
        long failureRevision;
        bool persistedIncludeHidden;
        long? lastFullScanTicksToSave = null;
        lock (_gate)
        {
            if (generation.Work.Count != 0 || !state.Generations.Contains(generation)) return;
            state.RetiredObserved = Math.Max(state.RetiredObserved, generation.Observed);
            state.Generations.Remove(generation);
            if (generation.FullScan)
            {
                var now = _timeProvider.GetTimestamp();
                if (_access.CanAccess(state.Root))
                {
                    state.LastFullScanTick = now;
                    if (generation.IsJournalRecovery) state.LastJournalRecoveryTick = now;
                }
                if (state.TrailingRecovery)
                {
                    var restart = state.TrailingRestartWatcher;
                    state.TrailingRecovery = false;
                    state.TrailingRestartWatcher = false;
                    HandleRootJournalRecoveryLocked(state, restart);
                }
                state.RequireReconciliation = HasBlockingDeferredWork(state) || state.TrailingRecovery || state.Pending.HasUrgentRoot;
            }
            var completed = CompletedStatus(state);
            var canPersistCheckpoint = state.Watcher != null && !state.RequireReconciliation
                && !state.RestartWatcher && !state.Pending.HasUrgentRoot && state.Generations.Count == 0
                && (completed.Phase == SearchIndexPhase.Ready
                    || completed.Phase == SearchIndexPhase.Partial && state.WatcherError == null
                       && state.DirectoryErrors.Count > 0
                       && state.DirectoryErrors.Values.All(error => IsRetryablePermissionFailure(state, error)));
            if (canPersistCheckpoint)
            {
                state.Checkpoint = Math.Max(state.Checkpoint, state.RetiredObserved);
                if (generation.FullScan)
                {
                    var nowUtcTicks = _timeProvider.GetUtcNow().UtcTicks;
                    state.LastFullScanCompletedUtcTicks = nowUtcTicks;
                    lastFullScanTicksToSave = nowUtcTicks;
                }
            }
            // An unfinished traversal or a failed watcher cannot authorize replay from a checkpoint.
            // Ordinary events still queued beyond this checkpoint will be replayed on the next launch.
            var workOutstanding = state.Pending.Count != 0 || state.Generations.Count != 0 || HasBlockingDeferredWork(state) || state.TrailingRecovery;
            checkpoint = canPersistCheckpoint || workOutstanding ? state.Checkpoint : 0;
            phase = !canPersistCheckpoint && workOutstanding ? SearchIndexPhase.Building : completed.Phase;
            failureRevision = state.DirectoryErrorsRevision;
            failures = failureRevision != state.PersistedDirectoryErrorsRevision ? state.DirectoryErrors.Values.ToArray() : null;
            persistedIncludeHidden = state.IncludeHiddenFolders;
        }
        await _catalog.SaveRootStateAsync(state.Root, checkpoint, phase, failures, ct, persistedIncludeHidden, lastFullScanTicksToSave).ConfigureAwait(false);
        lock (_gate)
        {
            state.PersistedDirectoryErrorsRevision = failureRevision;
            state.Status = CompletedStatus(state);
            StartPermissionRetriesLocked(state);
            if (state.Pending.Count != 0 || state.Generations.Count != 0 || HasBlockingDeferredWork(state) || state.TrailingRecovery)
                state.Status = state.Status with { Phase = SearchIndexPhase.Building };
            else state.Running = false;
            Pulse(state);
        }
    }

    private SearchIndexStatus CompletedStatus(RootState state)
    {
        var error = state.WatcherError ?? state.DirectoryErrors.Values.LastOrDefault()?.Message;
        state.CurrentPath = null;
        return state.Status with
        {
            Phase = !_access.CanAccess(state.Root) || !Directory.Exists(state.Root) ? SearchIndexPhase.Unavailable
                : error != null ? SearchIndexPhase.Partial : SearchIndexPhase.Ready,
            FailedDirectories = state.DirectoryErrors.Count,
            Error = error,
            CurrentPath = null,
            IsIncremental = state.IsIncremental,
            ChangedEntries = state.ChangedEntries
        };
    }

    private void SetError(RootState state, string directory, string? entry, Exception ex)
    {
        var error = new DirectoryError(directory, entry, ex.GetType().Name, ex.HResult, ex.Message);
        lock (_gate)
        {
            if (state.DirectoryErrors.GetValueOrDefault(directory) == error) return;
            state.DirectoryErrors[directory] = error;
            state.DirectoryErrorsRevision++;
        }
    }

    private static bool IsRetryablePermissionFailure(RootState state, DirectoryError failure) =>
        failure.ExceptionType == nameof(UnauthorizedAccessException) && failure.Directory != state.Root
        && IsWithinNoAlloc(failure.Directory, state.Root);

    private void StartPermissionRetriesLocked(RootState state)
    {
        if (!state.Stopped && state.PermissionRetryTask == null && state.Watcher != null
            && state.DirectoryErrors.Values.Any(error => IsRetryablePermissionFailure(state, error)))
            state.PermissionRetryTask = RetryPermissionFailuresAsync(state, state.RunStop.Token);
    }

    private async Task RetryPermissionFailuresAsync(RootState state, CancellationToken ct)
    {
        string? last = null;
        try
        {
            while (true)
            {
                await Task.Delay(_configuration.PermissionRetryInterval, _timeProvider, ct).ConfigureAwait(false);
                lock (_gate)
                {
                    if (_disposed || state.Watcher == null) break;
                    var candidates = state.DirectoryErrors.Values.Where(error => IsRetryablePermissionFailure(state, error))
                        .Select(error => error.Directory).Order(StringComparer.Ordinal).ToArray();
                    if (candidates.Length == 0) break;
                    if (state.Running || state.Pending.Count != 0 || state.Generations.Count != 0) continue;
                    last = candidates.FirstOrDefault(directory => string.CompareOrdinal(directory, last) > 0) ?? candidates[0];
                    var work = new SearchWork(last, SearchWorkKind.Recursive, SearchWorkReason.PermissionRetry);
                    state.Generations.Add(new Generation(++state.NextGeneration, state.Checkpoint, [work], restart: false));
                    state.Status = state.Status with { Phase = SearchIndexPhase.Building };
                    Pulse(state);
                    Queue(state);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally { lock (_gate) state.PermissionRetryTask = null; }
    }

    private void RecordWrites(SearchWriteResult result)
    { lock (_gate) { _inserted += result.Inserted; _updated += result.Updated; _deleted += result.Deleted; } }

    internal SearchIndexStatistics GetStatistics()
    {
        lock (_gate) return new(_receivedEvents, _filteredEvents, Interlocked.Read(ref _checkedEntries), _inserted, _updated, _deleted,
            _directoryScans, _fullScans, _pendingPeak, _pendingBytesPeak, _diagnosticsWrites,
            _scanReasons.ToDictionary(item => item.Key.ToString(), item => item.Value),
            _roots.Values.Count(state => state.Deferred), _coalescedRecoveries, _incrementalStarts);
    }

    public bool CanDescend(string root, string directory)
        => CanDescend(root, directory, includeHiddenFolders: false);

    private bool CanDescend(RootState state, string directory)
        => CanDescend(state.Root, directory, state.IncludeHiddenFolders);

    private bool IsExcludedUserLibrary(RootState state, string path) =>
        IsWithinNoAlloc(path, _userLibraryPath) && SearchPath.ExcludesUserLibrary(state.Root, _userLibraryPath);

    private static bool IsWithinNoAlloc(string path, string root)
    {
        var cmp = SearchPath.Comparison;
        if (string.Equals(path, root, cmp)) return true;
        if (!path.StartsWith(root, cmp)) return false;
        if (root.Length > 0 && root[^1] == Path.DirectorySeparatorChar) return true;
        return path.Length > root.Length && path[root.Length] == Path.DirectorySeparatorChar;
    }

    private bool CanDescend(string root, string directory, bool includeHiddenFolders)
    {
        if (string.Equals(root, directory, SearchPath.Comparison)) return true; // Explicit scopes can opt into otherwise excluded locations.
        if (!IsWithinNoAlloc(directory, root)) return false;
        if (!_configuration.ShouldIndexUnderRoot(root, directory)) return false;
        if (IsWithinNoAlloc(directory, _userLibraryPath) && SearchPath.ExcludesUserLibrary(root, _userLibraryPath)) return false;
        var sep = Path.DirectorySeparatorChar;
        var pos = root.Length;
        if (pos > 0 && root[^1] != sep) pos++;
        var span = directory.AsSpan();
        var excludedLookup = ExcludedNames.GetAlternateLookup<ReadOnlySpan<char>>();
        var packagesLookup = Packages.GetAlternateLookup<ReadOnlySpan<char>>();
        while (pos <= span.Length)
        {
            var remaining = span[pos..];
            var slash = remaining.IndexOf(sep);
            var segLen = slash < 0 ? remaining.Length : slash;
            var segment = remaining[..segLen];
            if (excludedLookup.Contains(segment)
                || (!includeHiddenFolders && segment.Length > 0 && segment[0] == '.')
                || segment.EndsWith(".fkfinder-tmp", StringComparison.OrdinalIgnoreCase)) return false;
            var ext = Path.GetExtension(segment);
            if (ext.Length > 0 && packagesLookup.Contains(ext))
            {
                var candidate = directory[..(pos + segLen)];
                if (!OperatingSystem.IsMacOS() || !_access.CanAccess(candidate)
                    || Platforms.MacOS.MacSandboxNative.DirectoryPackage(candidate, out _) != false) return false;
            }
            if (slash < 0) break;
            pos += segLen + 1;
        }
        return true;
    }

    private bool IsIndexArtifact(string path) =>
        string.Equals(path, _databasePath, SearchPath.Comparison)
        || string.Equals(path, _databaseWalPath, SearchPath.Comparison)
        || string.Equals(path, _databaseShmPath, SearchPath.Comparison)
        || string.Equals(path, _databaseJournalPath, SearchPath.Comparison)
        || string.Equals(path, _diagnosticsDirectory, SearchPath.Comparison)
        || path.StartsWith(_diagnosticsDirectoryPrefix, SearchPath.Comparison);

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposeTask != null) return new(_disposeTask);
            _disposed = true; _access.GrantsChanged -= OnGrantsChanged;
            foreach (var state in _roots.Values) { state.Cooldown?.Cancel(); Pulse(state, diagnostics: false); }
            return new(_disposeTask = DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        try
        {
            _lifetime.Cancel(); _work.Writer.TryComplete();
            await _worker.ConfigureAwait(false);
            await Task.WhenAll(_roots.Values.Select(state => state.CooldownTask ?? Task.CompletedTask)).ConfigureAwait(false);
            await Task.WhenAll(_roots.Values.Select(state => state.PermissionRetryTask ?? Task.CompletedTask)).ConfigureAwait(false);
        }
        finally
        {
            _diagnosticRequests.Writer.TryComplete(); _diagnosticStop.Cancel();
            try { await _diagnosticWorker.ConfigureAwait(false); }
            finally
            {
                try
                {
                    foreach (var state in _roots.Values)
                    {
                        state.Watcher?.Dispose();
                        state.RunStop.Dispose();
                    }
                    foreach (var stop in _retiredStops)
                        stop.Dispose();
                    _retiredStops.Clear();
                }
                finally { _diagnosticStop.Dispose(); _lifetime.Dispose(); }
            }
        }
    }
}

internal sealed record SearchIndexStatistics(long ReceivedEvents, long FilteredEvents, long CheckedEntries,
    long InsertedEntries, long UpdatedEntries, long DeletedEntries, long DirectoryScans, long FullScans,
    long PendingPeak, long PendingBytesPeak, long DiagnosticsWrites, IReadOnlyDictionary<string, long> FullScanReasons,
    int DeferredRoots, long CoalescedRecoveries = 0, long IncrementalStarts = 0);
