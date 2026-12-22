using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Services.Preview;

internal interface IPreviewWorkerBackend : IAsyncDisposable
{
    string PluginId { get; }
    string WorkDirectory { get; }
    bool IsHealthy { get; }
    PluginFile StageInput(string sessionId, string realPath, long maxBytes);
    void CleanupSession(string sessionId);
    void CleanupAll();
    Task<PluginPreviewOpenResult> OpenAsync(PluginPreviewOpenRequest request, TimeSpan timeout, CancellationToken token);
    Task<PluginPreviewRenderResult> RenderAsync(PluginPreviewRenderRequest request, TimeSpan timeout, CancellationToken token);
    Task CloseAsync(PluginPreviewCloseRequest request, TimeSpan timeout, CancellationToken token);
}

internal sealed class WasmPreviewWorkerBackend(WasmPluginSession session, string pluginId) : IPreviewWorkerBackend
{
    public string PluginId => pluginId;
    public string WorkDirectory => session.WorkDirectory;
    public bool IsHealthy => session.IsHealthy;

    public PluginFile StageInput(string sessionId, string realPath, long maxBytes)
        => session.StagePreviewInput(sessionId, realPath, maxBytes);

    public void CleanupSession(string sessionId)
        => session.CleanupPreviewSessionDirectories(sessionId);

    public void CleanupAll()
        => session.CleanupAllPreviewDirectories();

    public Task<PluginPreviewOpenResult> OpenAsync(PluginPreviewOpenRequest request, TimeSpan timeout, CancellationToken token)
        => session.InvokePreviewOpenAsync(request, timeout, token);

    public Task<PluginPreviewRenderResult> RenderAsync(PluginPreviewRenderRequest request, TimeSpan timeout, CancellationToken token)
        => session.InvokePreviewRenderAsync(request, timeout, token);

    public Task CloseAsync(PluginPreviewCloseRequest request, TimeSpan timeout, CancellationToken token)
        => session.InvokePreviewCloseAsync(request, timeout, token);

    public ValueTask DisposeAsync() => session.DisposeAsync();
}

/// <summary>
/// Stateless, non-persistent preview plugin worker pool.
/// Shares at most 2 concurrent WASM preview workers across all tabs/panes/InfoPanels,
/// reaps idle workers after 15 seconds, immediately releases idle workers when the last
/// preview host closes, and never occupies PluginManager._activeSessions or _surfaceSessions.
/// </summary>
internal sealed class PreviewPluginWorkerPool : IAsyncDisposable
{
    private sealed class WorkerSlot(string pluginId, IPreviewWorkerBackend backend)
    {
        public string PluginId { get; } = pluginId;
        public IPreviewWorkerBackend Backend { get; } = backend;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public int ActiveCalls { get; set; }
        public int LaunchGeneration { get; set; }
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<string, CancellationToken, Task<IPreviewWorkerBackend>> _backendFactory;
    private readonly Dictionary<string, WorkerSlot> _slots = new(StringComparer.Ordinal);
    private readonly int _maxConcurrentWorkers;
    private readonly TimeSpan _idleTimeout;
    private readonly Timer? _reapTimer;
    private bool _disposed;
    private int _reapRunning;

    public PreviewPluginWorkerPool(
        Func<string, CancellationToken, Task<IPreviewWorkerBackend>> backendFactory,
        int maxConcurrentWorkers = PreviewLimits.MaxConcurrentPreviewWorkers,
        TimeSpan? idleTimeout = null,
        bool hookAllHostsClosed = true)
    {
        _backendFactory = backendFactory;
        _maxConcurrentWorkers = Math.Max(1, maxConcurrentWorkers);
        _idleTimeout = idleTimeout ?? PreviewLimits.WorkerIdleTimeout;

        if (_idleTimeout > TimeSpan.Zero)
        {
            var interval = TimeSpan.FromMilliseconds(Math.Clamp(_idleTimeout.TotalMilliseconds / 2, 500, 10_000));
            using (ExecutionContext.SuppressFlow())
                _reapTimer = new Timer(_ => _ = ReapTimerTickAsync(), null, interval, interval);
        }

        if (hookAllHostsClosed)
            PreviewCloseHooks.RegisterAllHostsClosed(OnAllHostsClosed);
    }

    public int ActiveWorkerCount
    {
        get
        {
            _gate.Wait();
            try { return _slots.Count; }
            finally { _gate.Release(); }
        }
    }

    private void OnAllHostsClosed()
        => _ = ReleaseIdleWorkersAsync(DateTime.UtcNow);

    public async Task<T> RunAsync<T>(
        string pluginId,
        Func<IPreviewWorkerBackend, CancellationToken, Task<T>> operation,
        CancellationToken token = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        WorkerSlot slot;
        List<IPreviewWorkerBackend> toDispose = [];

        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots.TryGetValue(pluginId, out var existing))
            {
                if (existing.Backend.IsHealthy)
                {
                    existing.ActiveCalls++;
                    existing.LastUsedUtc = DateTime.UtcNow;
                    slot = existing;
                }
                else
                {
                    _slots.Remove(pluginId);
                    toDispose.Add(existing.Backend);
                    slot = await CreateAndInsertSlotLockedAsync(pluginId, toDispose, token).ConfigureAwait(false);
                }
            }
            else
            {
                slot = await CreateAndInsertSlotLockedAsync(pluginId, toDispose, token).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }

        if (toDispose.Count > 0)
            await DisposeBackendsBestEffortAsync(toDispose).ConfigureAwait(false);

        try
        {
            return await operation(slot.Backend, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!slot.Backend.IsHealthy || ex is TimeoutException or IOException or ObjectDisposedException)
        {
            await EvictSlotIfSameAsync(pluginId, slot).ConfigureAwait(false);
            throw;
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_slots.TryGetValue(pluginId, out var current) && ReferenceEquals(current, slot))
                {
                    current.ActiveCalls = Math.Max(0, current.ActiveCalls - 1);
                    current.LastUsedUtc = DateTime.UtcNow;
                }
            }
            finally { _gate.Release(); }
        }
    }

    private async Task<WorkerSlot> CreateAndInsertSlotLockedAsync(
        string pluginId,
        List<IPreviewWorkerBackend> evicted,
        CancellationToken token)
    {
        while (_slots.Count >= _maxConcurrentWorkers)
        {
            var victim = _slots.Values
                .Where(s => s.ActiveCalls == 0)
                .OrderBy(s => s.LastUsedUtc)
                .FirstOrDefault();
            if (victim == null)
            {
                // All workers currently busy; release gate briefly and retry with backoff.
                _gate.Release();
                try { await Task.Delay(40, token).ConfigureAwait(false); }
                finally { await _gate.WaitAsync(token).ConfigureAwait(false); }
                if (_slots.TryGetValue(pluginId, out var raceExisting) && raceExisting.Backend.IsHealthy)
                {
                    raceExisting.ActiveCalls++;
                    raceExisting.LastUsedUtc = DateTime.UtcNow;
                    return raceExisting;
                }
                continue;
            }
            _slots.Remove(victim.PluginId);
            evicted.Add(victim.Backend);
        }

        var backend = await _backendFactory(pluginId, token).ConfigureAwait(false);
        var slot = new WorkerSlot(pluginId, backend) { ActiveCalls = 1, LastUsedUtc = DateTime.UtcNow };
        _slots[pluginId] = slot;
        return slot;
    }

    public async Task EvictPluginAsync(string pluginId)
    {
        IPreviewWorkerBackend? victim = null;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_slots.Remove(pluginId, out var slot))
                victim = slot.Backend;
        }
        finally { _gate.Release(); }

        if (victim != null)
            await DisposeBackendsBestEffortAsync([victim]).ConfigureAwait(false);
    }

    public async Task<int> ReleaseIdleWorkersAsync(DateTime cutoffUtc)
    {
        List<IPreviewWorkerBackend> victims = [];
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            var keys = _slots
                .Where(kv => kv.Value.ActiveCalls == 0 && kv.Value.LastUsedUtc <= cutoffUtc)
                .Select(kv => kv.Key)
                .ToArray();
            foreach (var key in keys)
            {
                if (_slots.Remove(key, out var slot))
                    victims.Add(slot.Backend);
            }
        }
        finally { _gate.Release(); }

        if (victims.Count > 0)
            await DisposeBackendsBestEffortAsync(victims).ConfigureAwait(false);
        return victims.Count;
    }

    private async Task EvictSlotIfSameAsync(string pluginId, WorkerSlot target)
    {
        IPreviewWorkerBackend? victim = null;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_slots.TryGetValue(pluginId, out var current) && ReferenceEquals(current, target))
            {
                _slots.Remove(pluginId);
                victim = target.Backend;
            }
        }
        finally { _gate.Release(); }

        if (victim != null)
            await DisposeBackendsBestEffortAsync([victim]).ConfigureAwait(false);
    }

    private async Task ReapTimerTickAsync()
    {
        if (_disposed || Interlocked.Exchange(ref _reapRunning, 1) != 0) return;
        try { await ReleaseIdleWorkersAsync(DateTime.UtcNow - _idleTimeout).ConfigureAwait(false); }
        catch { }
        finally { Volatile.Write(ref _reapRunning, 0); }
    }

    private static async Task DisposeBackendsBestEffortAsync(IEnumerable<IPreviewWorkerBackend> backends)
    {
        foreach (var backend in backends)
        {
            try { backend.CleanupAll(); } catch { }
            try { await backend.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        PreviewCloseHooks.UnregisterAllHostsClosed(OnAllHostsClosed);
        _reapTimer?.Dispose();
        List<IPreviewWorkerBackend> victims;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            victims = _slots.Values.Select(s => s.Backend).ToList();
            _slots.Clear();
        }
        finally { _gate.Release(); }
        await DisposeBackendsBestEffortAsync(victims).ConfigureAwait(false);
        _gate.Dispose();
    }
}
