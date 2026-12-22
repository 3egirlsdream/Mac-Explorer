using System.Collections.Concurrent;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins.Capabilities;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services.Plugins;

public sealed record InstalledPlugin(
    PluginManifest Manifest,
    bool Enabled,
    bool Running,
    string? LastError,
    bool IsBuiltIn = false,
    string Source = "builtin",
    string? IconPath = null,
    bool BackgroundRunning = false)
{
    public string Status => !Enabled ? LocalizationText.Get("已禁用")
        : Running || BackgroundRunning ? LocalizationText.Get("正在运行") : LocalizationText.Get("已启用");

    public string SupportedTypes
    {
        get
        {
            var parts = new List<string>();
            foreach (var c in Manifest.Commands)
            {
                if (c.Match.Target is "directories" or "any")
                    parts.Add(LocalizationText.Get("文件夹"));
                parts.AddRange(c.Match.Extensions);
                parts.AddRange(c.Match.FileNames);
                if (c.Match.TextFiles) parts.Add(LocalizationText.Get("文本文件"));
                if (c.Match.AnyFile) parts.Add(LocalizationText.Get("任意文件"));
            }
            if (Manifest.Contributions?.Previews is { Length: > 0 } previews)
            {
                foreach (var p in previews)
                    parts.AddRange(p.Extensions);
            }
            return string.Join("、", parts.Distinct());
        }
    }
}

public sealed class PluginManager : IAsyncDisposable, IIdleMemoryCache
{
    private sealed class ServiceSessionEntry(PluginSession session)
    {
        public PluginSession Session { get; } = session;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public int ActiveCalls { get; set; }
    }

    private sealed class PluginLogBuffer
    {
        private const int MaxEntries = 500;
        private const int MaxCharsPerEntry = 2048;
        private const int MaxTotalChars = 256 * 1024;
        private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);
        private readonly object _gate = new();
        private readonly Queue<(DateTime TimestampUtc, string Text)> _entries = new();
        private int _chars;

        internal void Append(DateTime timestampUtc, string line)
        {
            var text = line.Length > MaxCharsPerEntry
                ? line[..(MaxCharsPerEntry - 1)] + "…"
                : line;
            lock (_gate)
            {
                _entries.Enqueue((timestampUtc, text));
                _chars += text.Length;
                while (_entries.Count > MaxEntries || _chars > MaxTotalChars)
                {
                    if (_entries.Count == 0) break;
                    _chars -= _entries.Dequeue().Text.Length;
                }
                TrimOlderThanLocked(timestampUtc - MaxAge);
            }
        }

        internal string[] Snapshot()
        {
            lock (_gate) return _entries.Select(entry => entry.Text).ToArray();
        }

        internal void TrimTo(int maxEntries)
        {
            lock (_gate)
            {
                while (_entries.Count > Math.Max(0, maxEntries))
                    _chars -= _entries.Dequeue().Text.Length;
            }
        }

        internal void TrimOlderThan(DateTime cutoffUtc)
        {
            lock (_gate) TrimOlderThanLocked(cutoffUtc);
        }

        private void TrimOlderThanLocked(DateTime cutoffUtc)
        {
            while (_entries.TryPeek(out var entry) && entry.TimestampUtc < cutoffUtc)
                _chars -= _entries.Dequeue().Text.Length;
        }
    }

    public const string BuiltInId = "com.macexplorer.file-conversion";
    internal static readonly TimeSpan DefaultServiceIdleTimeout = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan DefaultServiceReapInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SessionDisposeTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan LogRetention = TimeSpan.FromMinutes(10);
    private const int DefaultMaxServiceSessions = 4;

    private readonly SemaphoreSlim _gate = new(1);
    private readonly PluginStore _store;
    private readonly string _workRoot;
    private readonly string? _workerExecutableOverride;
    private readonly Func<CancellationToken, Task<string>>? _clipboardReadOverride;
    private readonly Func<string, CancellationToken, Task>? _clipboardWriteOverride;
    private readonly PluginHostUiBridge? _uiBridge;
    private readonly TimeSpan _serviceIdleTimeout;
    private readonly Timer? _serviceReapTimer;
    private readonly int _maxServiceSessions;

    private readonly Dictionary<string, StoredPluginDescriptor> _descriptors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (string PluginId, PluginSession Session)> _surfaceSessions = new();
    private readonly Dictionary<string, ServiceSessionEntry> _serviceSessions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingInstalls = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _lastErrors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PluginLogBuffer> _logs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Task, byte> _pendingDisposals = new();
    private readonly PluginSurfaceSnapshotCache _surfaceSnapshots;
    private readonly PluginManagedProcessRegistry _managedProcesses = new();
    private readonly MacExplorer.Services.Preview.PreviewPluginWorkerPool _previewPool;
    private readonly MacExplorer.Services.Preview.PreviewDiskCache _previewCache;

    private InstalledPlugin[] _plugins = [];
    private Dictionary<string, string> _enabledPluginSha256s = new(StringComparer.Ordinal);
    private bool _initialized;
    private bool _stopping;
    private int _serviceReapRunning;

    public PluginManager()
        : this(Path.Combine(RuntimePaths.DataDirectory, "Plugins", ".work"), new PluginStore()) { }

    internal PluginManager(string workRoot, int? maxServiceSessions = null)
        : this(workRoot, new PluginStore(
            installedRoot: Path.Combine(workRoot, ".installed"),
            dataRoot: Path.Combine(workRoot, ".data"),
            storage: new PluginStorageService(Path.Combine(workRoot, ".meta", "plugins.db"))),
            maxServiceSessions: maxServiceSessions) { }

    internal PluginManager(
        string workRoot,
        PluginStore store,
        string? workerExecutableOverride = null,
        Func<CancellationToken, Task<string>>? clipboardReadOverride = null,
        Func<string, CancellationToken, Task>? clipboardWriteOverride = null,
        PluginHostUiBridge? uiBridge = null,
        TimeSpan? serviceIdleTimeout = null,
        TimeSpan? serviceReapInterval = null,
        int? maxServiceSessions = null)
    {
        _workRoot = workRoot;
        _store = store;
        _surfaceSnapshots = new PluginSurfaceSnapshotCache(store.Storage);
        _workerExecutableOverride = workerExecutableOverride;
        _clipboardReadOverride = clipboardReadOverride;
        _clipboardWriteOverride = clipboardWriteOverride;
        _uiBridge = uiBridge;
        _serviceIdleTimeout = serviceIdleTimeout ?? DefaultServiceIdleTimeout;
        _maxServiceSessions = Math.Max(1, maxServiceSessions ?? DefaultMaxServiceSessions);
        _previewCache = string.IsNullOrWhiteSpace(workerExecutableOverride)
            && string.Equals(workRoot, Path.Combine(RuntimePaths.DataDirectory, "Plugins", ".work"), StringComparison.OrdinalIgnoreCase)
            ? MacExplorer.Services.Preview.PreviewDiskCache.Default
            : new MacExplorer.Services.Preview.PreviewDiskCache(Path.Combine(workRoot, ".preview-cache"));
        _previewPool = new MacExplorer.Services.Preview.PreviewPluginWorkerPool(CreatePreviewWorkerBackendAsync);
        var reapInterval = serviceReapInterval ?? DefaultServiceReapInterval;
        if (_serviceIdleTimeout > TimeSpan.Zero && reapInterval > TimeSpan.Zero)
        {
            using (ExecutionContext.SuppressFlow())
                _serviceReapTimer = new Timer(_ => _ = ReapServiceTimerTickAsync(), null, reapInterval, reapInterval);
        }
        MemoryCacheMaintenance.Register(this);
    }

    public IReadOnlyList<InstalledPlugin> Plugins => Volatile.Read(ref _plugins);
    public PluginStorageService Storage => _store.Storage;
    internal PluginSurfaceSnapshotCache SurfaceSnapshots => _surfaceSnapshots;
    internal MacExplorer.Services.Preview.PreviewPluginWorkerPool PreviewPool => _previewPool;
    internal MacExplorer.Services.Preview.PreviewDiskCache PreviewCache => _previewCache;
    public event Action? Changed;

    private async Task<MacExplorer.Services.Preview.IPreviewWorkerBackend> CreatePreviewWorkerBackendAsync(string id, CancellationToken token)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        StoredPluginDescriptor desc;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (!_descriptors.TryGetValue(id, out var found) || !found.Enabled || _pendingInstalls.Contains(id) || found.WasmEntryPath == null)
                throw new InvalidOperationException($"预览插件不可用：{id}");
            desc = found;
        }
        finally { _gate.Release(); }

        var workDir = Path.Combine(_workRoot, "preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var session = new WasmPluginSession(
            desc,
            [],
            workDir,
            _store.Storage,
            onLog: msg => AppendLog(id, msg),
            workerExecutable: _workerExecutableOverride,
            clipboardRead: _clipboardReadOverride,
            clipboardWrite: _clipboardWriteOverride,
            uiBridge: _uiBridge,
            managedProcesses: _managedProcesses,
            isPreviewMode: true);
        return new MacExplorer.Services.Preview.WasmPreviewWorkerBackend(session, id);
    }

    internal bool TryGetEnabledPluginSha256(string id, out string sha256)
    {
        var map = Volatile.Read(ref _enabledPluginSha256s);
        if (map.TryGetValue(id, out var found) && !string.IsNullOrWhiteSpace(found))
        {
            sha256 = found;
            return true;
        }
        sha256 = "";
        return false;
    }

    internal static NotSupportedException ExternalPluginsUnavailable() =>
        new(LocalizationText.Get("plugin.nativeOnly"));

    public StoredPluginDescriptor InspectPackage(string packagePath) => _store.InspectPackage(packagePath);

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (_initialized) return;
            ReloadLocked();
            _initialized = true;
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    public async Task InstallAsync(string package, CancellationToken token = default)
        => await InstallAsync(package, "local", token).ConfigureAwait(false);

    public async Task<InstalledPlugin> InstallAsync(string packagePath, string source, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        PluginStore.PendingInstall? pending = null;
        PluginSession? serviceToDispose = null;
        string? installingId = null;
        bool changed = false;
        InstalledPlugin? installed = null;
        try
        {
            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                pending = _store.StageInstall(packagePath, source, manifest =>
                {
                    var id = manifest.Id;
                    if (_pendingInstalls.Contains(id))
                        throw new InvalidOperationException("该插件正在更新，请稍后再试。");
                    if (_activeSessions.ContainsKey(id) ||
                        _surfaceSessions.Values.Any(s => string.Equals(s.PluginId, id, StringComparison.Ordinal)))
                    {
                        throw new InvalidOperationException("该插件正在运行，请先取消任务并关闭相关页面后再更新。");
                    }
                    if (!_pendingInstalls.Add(id))
                        throw new InvalidOperationException("该插件正在更新，请稍后再试。");
                    installingId = id;
                    if (_serviceSessions.Remove(id, out var service))
                    {
                        serviceToDispose = service.Session;
                        serviceToDispose.Cancel();
                        changed = true;
                        PublishLocked();
                    }
                });
            }
            finally { _gate.Release(); }

            if (changed)
            {
                Changed?.Invoke();
                changed = false;
            }
            if (serviceToDispose != null)
                await DisposeSessionBoundedAsync(serviceToDispose).ConfigureAwait(false);
            if (installingId != null)
                await _previewPool.EvictPluginAsync(installingId).ConfigureAwait(false);

            await _gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                if (installingId != null &&
                    (_activeSessions.ContainsKey(installingId) ||
                     _surfaceSessions.Values.Any(s => string.Equals(s.PluginId, installingId, StringComparison.Ordinal))))
                {
                    throw new InvalidOperationException("该插件正在运行，请先取消任务并关闭相关页面后再更新。");
                }
                var desc = pending.Commit();
                pending = null;
                _descriptors[desc.Manifest.Id] = desc;
                _lastErrors[desc.Manifest.Id] = null;
                _surfaceSnapshots.InvalidatePlugin(desc.Manifest.Id);
                _previewCache.PurgePlugin(desc.Manifest.Id);
                PublishLocked();
                installed = Plugins.First(p => p.Manifest.Id == desc.Manifest.Id);
                changed = true;
            }
            finally { _gate.Release(); }
            return installed;
        }
        finally
        {
            if (installingId != null)
            {
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try { _pendingInstalls.Remove(installingId); }
                finally { _gate.Release(); }
            }
            if (serviceToDispose != null)
                await DisposeSessionBoundedAsync(serviceToDispose).ConfigureAwait(false);
            pending?.Dispose();
            if (changed) Changed?.Invoke();
        }
    }

    public async Task UninstallAsync(string id, bool clearData = false, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        PluginSession? serviceToDispose = null;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_descriptors.TryGetValue(id, out var desc)) return;
            if (desc.IsBuiltIn) throw new InvalidOperationException("内置插件不可卸载。");
            if (_activeSessions.ContainsKey(id) || _surfaceSessions.Values.Any(s => s.PluginId == id))
                throw new InvalidOperationException("插件正在运行，请先关闭相关页面或取消任务再卸载。");
            if (_serviceSessions.Remove(id, out var svc)) serviceToDispose = svc.Session;
            _store.Uninstall(id, clearData);
            _surfaceSnapshots.InvalidatePlugin(id);
            _descriptors.Remove(id);
            _lastErrors.Remove(id);
            _logs.TryRemove(id, out _);
            PublishLocked();
        }
        finally { _gate.Release(); }
        if (serviceToDispose != null)
            await DisposeSessionBoundedAsync(serviceToDispose).ConfigureAwait(false);
        await _previewPool.EvictPluginAsync(id).ConfigureAwait(false);
        _previewCache.PurgePlugin(id);
        _managedProcesses.StopAllForPlugin(id);
        Changed?.Invoke();
    }

    public async Task SetEnabledAsync(string id, bool enabled, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        PluginSession? serviceToDispose = null;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_descriptors.TryGetValue(id, out var desc)) return;
            if (!enabled && _serviceSessions.Remove(id, out var svc))
                serviceToDispose = svc.Session;
            if (!enabled)
                _surfaceSnapshots.InvalidatePlugin(id);
            _store.SetEnabled(id, enabled, desc.Source, desc.Sha256);
            _descriptors[id] = desc with { Enabled = enabled };
            PublishLocked();
        }
        finally { _gate.Release(); }
        if (!enabled)
            _managedProcesses.StopAllForPlugin(id);
        if (!enabled && _logs.TryGetValue(id, out var logs))
            logs.TrimTo(64);
        if (serviceToDispose != null)
            await DisposeSessionBoundedAsync(serviceToDispose).ConfigureAwait(false);
        if (!enabled)
            await _previewPool.EvictPluginAsync(id).ConfigureAwait(false);
        _managedProcesses.StopAllForPlugin(id);
        Changed?.Invoke();
    }

    public string[] GetLogs(string id)
        => _logs.TryGetValue(id, out var buffer) ? buffer.Snapshot() : [];

    internal int ServiceSessionCount
    {
        get
        {
            _gate.Wait();
            try { return _serviceSessions.Count; }
            finally { _gate.Release(); }
        }
    }

    internal int SurfaceSessionCount
    {
        get
        {
            _gate.Wait();
            try { return _surfaceSessions.Count; }
            finally { _gate.Release(); }
        }
    }

    public async Task<PluginSession> StartAsync(string id, string commandId, PluginFile[] files, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);

        PluginSession session;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (!_descriptors.TryGetValue(id, out var desc))
                throw new InvalidOperationException($"未找到插件：{id}");
            if (_activeSessions.ContainsKey(id))
                throw new InvalidOperationException("此插件正在处理另一项任务。");
            if (_pendingInstalls.Contains(id) || !desc.Enabled ||
                !desc.Manifest.Commands.Any(c => c.Id == commandId && c.Match.Matches(files)) ||
                files.Any(f => f.IsDirectory ? !Directory.Exists(f.Path) : !File.Exists(f.Path)))
                throw new InvalidOperationException("所选文件不存在或不适用于此插件命令。");

            var work = Path.Combine(_workRoot, Guid.NewGuid().ToString("N"));
            session = new PluginSession(
                desc, files, work, _store.Storage,
                () => ReleaseAsync(id),
                msg => AppendLog(id, msg),
                _workerExecutableOverride,
                _clipboardReadOverride,
                _clipboardWriteOverride,
                _uiBridge,
                _managedProcesses);
            _activeSessions[id] = session;
            _lastErrors[id] = null;
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return session;
    }

    public async Task PromoteToSurfaceSessionAsync(string id, PluginSession session)
    {
        var key = Guid.NewGuid();
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeSessions.TryGetValue(id, out var existing) && ReferenceEquals(existing, session))
                _activeSessions.Remove(id);
            session.RebindOnDisposed(() => ReleaseSurfaceAsync(key));
            _surfaceSessions[key] = (id, session);
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>
    /// Opens an independent long-lived session for a declarative Surface (tab or dialog),
    /// allowing multiple surfaces and background service calls to coexist safely.
    /// Reuses an idle, healthy warm service worker when <paramref name="files"/> is empty
    /// to eliminate cold process spawn and WAMR module load latency.
    /// </summary>
    public async Task<PluginSession> OpenSurfaceSessionAsync(string id, PluginFile[] files, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        var sessionKey = Guid.NewGuid();
        PluginSession session;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (!_descriptors.TryGetValue(id, out var desc) || !desc.Enabled || _pendingInstalls.Contains(id))
                throw new InvalidOperationException($"插件不可用：{id}");
            if (files.Length == 0 &&
                _serviceSessions.TryGetValue(id, out var warmEntry) &&
                warmEntry.ActiveCalls == 0 &&
                warmEntry.Session.IsHealthy &&
                _serviceSessions.Remove(id))
            {
                session = warmEntry.Session;
                session.RebindOnDisposed(() => ReleaseSurfaceAsync(sessionKey));
            }
            else
            {
                var work = Path.Combine(_workRoot, "surface-" + sessionKey.ToString("N"));
                session = new PluginSession(
                    desc, files, work, _store.Storage,
                    () => ReleaseSurfaceAsync(sessionKey),
                    msg => AppendLog(id, msg),
                    _workerExecutableOverride,
                    _clipboardReadOverride,
                    _clipboardWriteOverride,
                    _uiBridge,
                    _managedProcesses);
            }
            _surfaceSessions[sessionKey] = (id, session);
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return session;
    }

    /// <summary>
    /// Pre-warms a plugin's background service worker so the first Surface open avoids OS process-launch
    /// and WAMR module initialization latency. Bounded by the service session pool and idle reaper.
    /// </summary>
    public async Task PrewarmServiceSessionAsync(string id, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(id) || _stopping) return;
        await InitializeAsync(token).ConfigureAwait(false);
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_stopping) return;
            if (!_descriptors.TryGetValue(id, out var desc) || !desc.Enabled || _pendingInstalls.Contains(id) || desc.WasmEntryPath == null)
                return;
            if (_serviceSessions.TryGetValue(id, out var existing) &&
                existing.Session.IsHealthy &&
                existing.Session.IsWasmInitialized)
            {
                existing.LastUsedUtc = DateTime.UtcNow;
                return;
            }
        }
        finally { _gate.Release(); }

        try
        {
            await InvokeServiceAsync(
                id,
                async (session, ct) =>
                {
                    await session.WarmUpAsync(ct).ConfigureAwait(false);
                    return true;
                },
                token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    /// <summary>
    /// Runs a lightweight background service action (file decoration, sidebar badge, dynamic menu)
    /// on a reusable per-plugin Wasm worker without colliding with open tabs or running tasks.
    /// </summary>
    public async Task<T> InvokeServiceAsync<T>(string id, Func<PluginSession, CancellationToken, Task<T>> operation, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        PluginSession session;
        PluginSession? replacedStale = null;
        bool serviceStateChanged = false;
        List<PluginSession> overflowSessions = [];
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (!_descriptors.TryGetValue(id, out var desc) || !desc.Enabled || _pendingInstalls.Contains(id))
                throw new InvalidOperationException($"插件不可用：{id}");
            if (_serviceSessions.TryGetValue(id, out var existing))
            {
                if (existing.Session.IsHealthy)
                {
                    session = existing.Session;
                    existing.LastUsedUtc = DateTime.UtcNow;
                    existing.ActiveCalls++;
                }
                else
                {
                    _serviceSessions.Remove(id);
                    replacedStale = existing.Session;
                    session = CreateServiceSession(desc, id);
                    _serviceSessions[id] = new ServiceSessionEntry(session) { ActiveCalls = 1 };
                    serviceStateChanged = true;
                }
            }
            else
            {
                session = CreateServiceSession(desc, id);
                _serviceSessions[id] = new ServiceSessionEntry(session) { ActiveCalls = 1 };
                serviceStateChanged = true;
            }
            if (serviceStateChanged) PublishLocked();
            overflowSessions = TakeOverflowServiceSessionsLocked();
        }
        finally { _gate.Release(); }
        var staleDisposals = new List<PluginSession>(overflowSessions.Count + 1);
        if (replacedStale != null) staleDisposals.Add(replacedStale);
        staleDisposals.AddRange(overflowSessions);
        if (staleDisposals.Count > 0)
            TrackDisposal(staleDisposals);
        if (serviceStateChanged || overflowSessions.Count > 0) Changed?.Invoke();

        try
        {
            return await operation(session, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            !session.IsHealthy ||
            ex is IOException or TimeoutException or ObjectDisposedException)
        {
            // Timeout/cancellation intentionally terminates the worker; never reuse the poisoned session.
            await EvictServiceSessionAsync(id, session).ConfigureAwait(false);
            throw;
        }
        finally
        {
            var overflow = await MarkServiceCallCompletedAsync(id, session).ConfigureAwait(false);
            if (overflow.Length > 0)
            {
                TrackDisposal(overflow);
                Changed?.Invoke();
            }
        }
    }

    private PluginSession CreateServiceSession(StoredPluginDescriptor desc, string id)
    {
        var work = Path.Combine(_workRoot, "svc-" + Guid.NewGuid().ToString("N"));
        PluginSession? created = null;
        created = new PluginSession(
            desc, [], work, _store.Storage,
            () => ReleaseServiceAsync(id, created!),
            msg => AppendLog(id, msg),
            _workerExecutableOverride,
            _clipboardReadOverride,
            _clipboardWriteOverride,
            _uiBridge,
            _managedProcesses);
        return created;
    }

    private async Task<PluginSession[]> MarkServiceCallCompletedAsync(string id, PluginSession session)
    {
        PluginSession[] overflow;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_serviceSessions.TryGetValue(id, out var entry) && ReferenceEquals(entry.Session, session))
            {
                entry.ActiveCalls = Math.Max(0, entry.ActiveCalls - 1);
                entry.LastUsedUtc = DateTime.UtcNow;
            }
            overflow = TakeOverflowServiceSessionsLocked().ToArray();
        }
        finally { _gate.Release(); }
        return overflow;
    }

    private List<PluginSession> TakeOverflowServiceSessionsLocked()
    {
        var removed = new List<PluginSession>();
        if (_serviceSessions.Count <= _maxServiceSessions) return removed;
        foreach (var item in _serviceSessions
                     .Where(kv => kv.Value.ActiveCalls == 0)
                     .OrderBy(kv => kv.Value.LastUsedUtc)
                     .ToArray())
        {
            if (_serviceSessions.Count <= _maxServiceSessions) break;
            if (_serviceSessions.Remove(item.Key))
                removed.Add(item.Value.Session);
        }
        if (removed.Count > 0) PublishLocked();
        return removed;
    }

    private async Task ReapServiceTimerTickAsync()
    {
        if (_stopping || Interlocked.Exchange(ref _serviceReapRunning, 1) != 0) return;
        try
        {
            await ReapIdleServiceSessionsAsync(DateTime.UtcNow - _serviceIdleTimeout).ConfigureAwait(false);
        }
        catch { }
        finally { Volatile.Write(ref _serviceReapRunning, 0); }
    }

    internal async Task<int> ReapIdleServiceSessionsAsync(DateTime cutoffUtc)
    {
        PluginSession[] stale;
        bool changed = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopping) return 0;
            var staleIds = _serviceSessions
                .Where(kv => kv.Value.LastUsedUtc <= cutoffUtc && kv.Value.ActiveCalls == 0)
                .Select(kv => kv.Key)
                .ToArray();
            var list = new List<PluginSession>(staleIds.Length);
            foreach (var id in staleIds)
            {
                if (!_serviceSessions.Remove(id, out var entry)) continue;
                list.Add(entry.Session);
                changed = true;
            }
            stale = list.ToArray();
            if (changed) PublishLocked();
        }
        finally { _gate.Release(); }

        if (stale.Length > 0)
            await DisposeSessionsBoundedAsync(stale).ConfigureAwait(false);
        if (changed) Changed?.Invoke();
        return stale.Length;
    }

    void IIdleMemoryCache.TrimMemory(DateTime unusedBefore)
    {
        var now = DateTime.UtcNow;
        var idleCutoff = now - _serviceIdleTimeout;
        var cutoff = now - unusedBefore <= TimeSpan.FromSeconds(5)
            ? now
            : (unusedBefore < idleCutoff ? unusedBefore : idleCutoff);
        _ = ReapIdleServiceSessionsAsync(cutoff);
        foreach (var buffer in _logs.Values)
        {
            if (now - unusedBefore <= TimeSpan.FromSeconds(5))
                buffer.TrimTo(0);
            else
                buffer.TrimOlderThan(now - LogRetention);
        }
    }

    private async Task EvictServiceSessionAsync(string id, PluginSession stale)
    {
        bool removed = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_serviceSessions.TryGetValue(id, out var current) && ReferenceEquals(current.Session, stale))
            {
                _serviceSessions.Remove(id);
                PublishLocked();
                removed = true;
            }
        }
        finally { _gate.Release(); }
        if (!removed) return;
        Changed?.Invoke();
        await DisposeSessionBoundedAsync(stale).ConfigureAwait(false);
    }

    public async Task CancelAsync(string id)
    {
        PluginSession? session;
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _activeSessions.TryGetValue(id, out session); }
        finally { _gate.Release(); }
        session?.Cancel();
    }

    public async Task RecordErrorAsync(string id, string message)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_descriptors.ContainsKey(id)) return;
            var bounded = message.Length > 4096 ? message[..4095] + "…" : message;
            _lastErrors[id] = bounded;
            AppendLog(id, $"[{DateTime.Now:HH:mm:ss}] [ERROR] {bounded}");
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private void ReloadLocked()
    {
        _descriptors.Clear();
        var errors = new List<(string Id, string Error)>();
        foreach (var desc in _store.LoadAll(errors))
            _descriptors[desc.Manifest.Id] = desc;

        foreach (var (errId, errMsg) in errors)
        {
            if (!_descriptors.ContainsKey(errId))
            {
                _descriptors[errId] = new StoredPluginDescriptor(
                    new PluginManifest { Id = errId, Name = errId == BuiltInId ? "文件转换" : errId },
                    "", null, _store.GetPluginDataDirectory(errId),
                    errId == BuiltInId ? "builtin" : "local", "", errId == BuiltInId, false);
                _lastErrors[errId] = errMsg;
            }
        }
        PublishLocked();
    }

    private void AppendLog(string pluginId, string line)
    {
        _logs.GetOrAdd(pluginId, _ => new PluginLogBuffer()).Append(DateTime.UtcNow, line);
    }

    private async Task ReleaseAsync(string id)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _activeSessions.Remove(id);
            foreach (var staleKey in _surfaceSessions.Where(kv => kv.Value.PluginId == id && kv.Value.Session.IsDisposed).Select(kv => kv.Key).ToArray())
                _surfaceSessions.Remove(staleKey);
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task ReleaseSurfaceAsync(Guid key)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _surfaceSessions.Remove(key);
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task ReleaseServiceAsync(string id, PluginSession session)
    {
        bool changed = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_serviceSessions.TryGetValue(id, out var current) &&
                ReferenceEquals(current.Session, session) &&
                _serviceSessions.Remove(id))
            {
                PublishLocked();
                changed = true;
            }
        }
        finally { _gate.Release(); }
        if (changed) Changed?.Invoke();
    }

    private void PublishLocked()
    {
        var list = _descriptors.Values
            .OrderByDescending(d => d.IsBuiltIn)
            .ThenBy(d => d.Manifest.Id == BuiltInId ? 0 : 1)
            .ThenBy(d => d.Manifest.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d => new InstalledPlugin(
                d.Manifest,
                d.Enabled,
                _activeSessions.ContainsKey(d.Manifest.Id),
                _lastErrors.GetValueOrDefault(d.Manifest.Id),
                d.IsBuiltIn,
                d.Source,
                PluginPackage.TryResolveIconPath(d.Directory, d.Manifest.IconFile),
                _surfaceSessions.Values.Any(s => string.Equals(s.PluginId, d.Manifest.Id, StringComparison.Ordinal)) ||
                _serviceSessions.ContainsKey(d.Manifest.Id)))
            .ToArray();
        var shaMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in _descriptors.Values)
        {
            if (d.Enabled && !string.IsNullOrWhiteSpace(d.Sha256))
                shaMap[d.Manifest.Id] = d.Sha256;
        }
        Volatile.Write(ref _enabledPluginSha256s, shaMap);
        Volatile.Write(ref _plugins, list);
    }

    private static async Task DisposeSessionBoundedAsync(PluginSession session)
    {
        try { await session.DisposeAsync().AsTask().WaitAsync(SessionDisposeTimeout).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            System.Diagnostics.Debug.WriteLine($"Plugin session disposal exceeded {SessionDisposeTimeout.TotalSeconds:0}s.");
        }
        catch { }
    }

    private static Task DisposeSessionsBoundedAsync(IEnumerable<PluginSession> sessions)
        => Task.WhenAll(sessions.Select(DisposeSessionBoundedAsync));

    private void TrackDisposal(IEnumerable<PluginSession> sessions)
    {
        var task = DisposeSessionsBoundedAsync(sessions);
        _pendingDisposals[task] = 0;
        _ = task.ContinueWith(
            completed => _pendingDisposals.TryRemove(completed, out _),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        _serviceReapTimer?.Dispose();
        PluginSession[] sessions;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _stopping = true;
            sessions = _activeSessions.Values
                .Concat(_surfaceSessions.Values.Select(v => v.Session))
                .Concat(_serviceSessions.Values.Select(v => v.Session))
                .Distinct()
                .ToArray();
            _activeSessions.Clear();
            _serviceSessions.Clear();
            _surfaceSessions.Clear();
        }
        finally { _gate.Release(); }

        _managedProcesses.StopAll();
        await _previewPool.DisposeAsync().ConfigureAwait(false);
        await DisposeSessionsBoundedAsync(sessions).ConfigureAwait(false);
        var pendingDisposals = _pendingDisposals.Keys.ToArray();
        if (pendingDisposals.Length > 0)
        {
            try { await Task.WhenAll(pendingDisposals).WaitAsync(SessionDisposeTimeout).ConfigureAwait(false); }
            catch (TimeoutException) { }
            catch { }
        }
    }
}
