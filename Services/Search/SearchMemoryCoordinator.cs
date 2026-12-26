namespace MacExplorer.Services.Search;

/// <summary>
/// Tracks active search UI surfaces (GlobalSearch overlay and any tab/pane in search mode) via
/// reference counting. Prewarms the active NTFS volume snapshot when the first surface opens and
/// immediately releases in-memory index caches after a short debounce once all surfaces close.
/// </summary>
public sealed class SearchMemoryCoordinator : IDisposable
{
    private readonly INtfsIndexProvider? _ntfs;
    private readonly IExternalFilenameIndex? _everything;
    private readonly MxiFileIndexStore? _mxiStore;
    private readonly TimeSpan _releaseDelay;
    private readonly object _gate = new();
    private CancellationTokenSource? _pendingReleaseCts;
    private int _activeCount;
    private long? _sessionVersion;
    private bool _disposed;

    public SearchMemoryCoordinator(
        INtfsIndexProvider? ntfs = null,
        IExternalFilenameIndex? everything = null,
        TimeSpan? releaseDelay = null,
        MxiFileIndexStore? mxiStore = null)
    {
        _ntfs = ntfs;
        _everything = everything;
        _mxiStore = mxiStore;
        _releaseDelay = releaseDelay ?? TimeSpan.FromMilliseconds(300);
    }

    public int ActiveSessionCount
    {
        get { lock (_gate) return _activeCount; }
    }

    public IDisposable AcquireSession(string? scopeRoot = null, bool prewarm = true)
        => AcquireSession(string.IsNullOrWhiteSpace(scopeRoot) ? null : [scopeRoot], prewarm);

    public IDisposable AcquireSession(IReadOnlyList<string>? scopeRoots, bool prewarm = true)
    {
        if (_disposed)
            return NoopDisposable.Instance;

        var becameActive = false;
        lock (_gate)
        {
            if (_disposed)
                return NoopDisposable.Instance;
            CancelPendingReleaseLocked();
            _activeCount++;
            becameActive = _activeCount == 1;
            if (becameActive) _sessionVersion = _mxiStore?.BeginSession();
        }

        if (becameActive && prewarm)
        {
            if (OperatingSystem.IsWindows()) _ = Task.Run(Warm);
            else Warm();
        }
        return new SessionLease(this);

        void Warm()
        {
            if (_everything?.Probe().IsAvailable == true) return;
            lock (_gate) if (_disposed || _activeCount == 0) return;
            var primaryRoot = scopeRoots?.FirstOrDefault(r => !string.IsNullOrWhiteSpace(r));
            if (_ntfs != null && !string.IsNullOrWhiteSpace(primaryRoot) && _ntfs.SupportsVolume(primaryRoot)
                && _ntfs.GetServiceState() is NtfsServiceState.Running or NtfsServiceState.DirectAdmin)
            {
                _ntfs.NotifySearchActive(primaryRoot);
            }
            else if (_ntfs != null && _ntfs.GetServiceState() is NtfsServiceState.Running or NtfsServiceState.DirectAdmin)
            {
                _ntfs.NotifySearchActive(primaryRoot);
            }
            else if (scopeRoots is { Count: > 0 })
            {
                _mxiStore?.NotifySearchActive(scopeRoots);
            }
        }
    }

    public void UpdatePrewarmScope(string? scopeRoot)
    {
        if (_disposed || _ntfs == null)
            return;
        lock (_gate)
        {
            if (_disposed || _activeCount <= 0)
                return;
        }
        _ = Task.Run(() =>
        {
            if (_everything?.Probe().IsAvailable == true) return;
            lock (_gate) if (_disposed || _activeCount == 0) return;
            _ntfs.NotifySearchActive(scopeRoot);
        });
    }

    private void ReleaseOne()
    {
        CancellationTokenSource? cts = null;
        CancellationToken token = default;
        long? version;
        lock (_gate)
        {
            if (_disposed || _activeCount <= 0)
                return;
            _activeCount--;
            if (_activeCount > 0)
                return;

            version = _sessionVersion;
            CancelPendingReleaseLocked();
            if (_releaseDelay <= TimeSpan.Zero)
            {
                // Execute synchronously when no debounce is configured (unit tests).
            }
            else
            {
                cts = new CancellationTokenSource();
                token = cts.Token;
                _pendingReleaseCts = cts;
            }
        }

        if (cts == null)
        {
            _ntfs?.ReleaseInMemoryCache(compactMemory: true);
            _mxiStore?.EndSession(version);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_releaseDelay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_gate)
            {
                if (_disposed || _activeCount > 0 || !ReferenceEquals(_pendingReleaseCts, cts))
                    return;
                _pendingReleaseCts = null;
            }

            cts.Dispose();
            _ntfs?.ReleaseInMemoryCache(compactMemory: true);
            _mxiStore?.EndSession(version);
        }, CancellationToken.None);
    }

    private void CancelPendingReleaseLocked()
    {
        if (_pendingReleaseCts == null) return;
        var cts = _pendingReleaseCts;
        _pendingReleaseCts = null;
        try { cts.Cancel(); } catch { }
        cts.Dispose();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _activeCount = 0;
            CancelPendingReleaseLocked();
        }
    }

    private sealed class SessionLease(SearchMemoryCoordinator owner) : IDisposable
    {
        private SearchMemoryCoordinator? _owner = owner;

        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            owner?.ReleaseOne();
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
