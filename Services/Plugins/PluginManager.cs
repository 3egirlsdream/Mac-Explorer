using System.Collections.Concurrent;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services.Plugins;

public sealed record InstalledPlugin(
    PluginManifest Manifest,
    bool Enabled,
    bool Running,
    string? LastError,
    bool IsBuiltIn = false,
    string Source = "builtin",
    string? IconPath = null)
{
    public string Status => !Enabled ? LocalizationText.Get("已禁用")
        : Running ? LocalizationText.Get("正在运行") : LocalizationText.Get("已启用");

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
            return string.Join("、", parts.Distinct());
        }
    }
}

public sealed class PluginManager : IAsyncDisposable
{
    public const string BuiltInId = "com.macexplorer.file-conversion";

    private readonly SemaphoreSlim _gate = new(1);
    private readonly PluginStore _store;
    private readonly string _workRoot;
    private readonly string? _workerExecutableOverride;
    private readonly Func<CancellationToken, Task<string>>? _clipboardReadOverride;
    private readonly Func<string, CancellationToken, Task>? _clipboardWriteOverride;
    private readonly PluginHostUiBridge? _uiBridge;

    private readonly Dictionary<string, StoredPluginDescriptor> _descriptors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, (string PluginId, PluginSession Session)> _surfaceSessions = new();
    private readonly Dictionary<string, (PluginSession Session, DateTime LastUsedUtc)> _serviceSessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _lastErrors = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _logs = new(StringComparer.Ordinal);

    private InstalledPlugin[] _plugins = [];
    private bool _initialized;
    private bool _stopping;

    public PluginManager()
        : this(Path.Combine(RuntimePaths.DataDirectory, "Plugins", ".work"), new PluginStore()) { }

    internal PluginManager(string workRoot)
        : this(workRoot, new PluginStore(
            installedRoot: Path.Combine(workRoot, ".installed"),
            dataRoot: Path.Combine(workRoot, ".data"),
            storage: new PluginStorageService(Path.Combine(workRoot, ".meta", "plugins.db")))) { }

    internal PluginManager(
        string workRoot,
        PluginStore store,
        string? workerExecutableOverride = null,
        Func<CancellationToken, Task<string>>? clipboardReadOverride = null,
        Func<string, CancellationToken, Task>? clipboardWriteOverride = null,
        PluginHostUiBridge? uiBridge = null)
    {
        _workRoot = workRoot;
        _store = store;
        _workerExecutableOverride = workerExecutableOverride;
        _clipboardReadOverride = clipboardReadOverride;
        _clipboardWriteOverride = clipboardWriteOverride;
        _uiBridge = uiBridge;
    }

    public IReadOnlyList<InstalledPlugin> Plugins => Volatile.Read(ref _plugins);
    public PluginStorageService Storage => _store.Storage;
    public event Action? Changed;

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
        InstalledPlugin installed;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            var desc = _store.InstallPackage(packagePath, source);
            if (_activeSessions.ContainsKey(desc.Manifest.Id))
                throw new InvalidOperationException("该插件正在运行，请先取消或等待任务完成后再更新。");
            _descriptors[desc.Manifest.Id] = desc;
            _lastErrors[desc.Manifest.Id] = null;
            PublishLocked();
            installed = Plugins.First(p => p.Manifest.Id == desc.Manifest.Id);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return installed;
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
            _descriptors.Remove(id);
            _lastErrors.Remove(id);
            _logs.TryRemove(id, out _);
            PublishLocked();
        }
        finally { _gate.Release(); }
        if (serviceToDispose != null)
            try { await serviceToDispose.DisposeAsync().ConfigureAwait(false); } catch { }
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
            _store.SetEnabled(id, enabled, desc.Source, desc.Sha256);
            _descriptors[id] = desc with { Enabled = enabled };
            PublishLocked();
        }
        finally { _gate.Release(); }
        if (serviceToDispose != null)
            try { await serviceToDispose.DisposeAsync().ConfigureAwait(false); } catch { }
        Changed?.Invoke();
    }

    public string[] GetLogs(string id)
        => _logs.TryGetValue(id, out var queue) ? queue.ToArray() : [];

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
            if (!desc.Enabled || !desc.Manifest.Commands.Any(c => c.Id == commandId && c.Match.Matches(files)) ||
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
                _uiBridge);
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
            _surfaceSessions[key] = (id, session);
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    /// <summary>
    /// Opens an independent long-lived session for a declarative Surface (tab or dialog),
    /// allowing multiple surfaces and background service calls to coexist safely.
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
            if (!_descriptors.TryGetValue(id, out var desc) || !desc.Enabled)
                throw new InvalidOperationException($"插件不可用：{id}");
            var work = Path.Combine(_workRoot, "surface-" + sessionKey.ToString("N"));
            session = new PluginSession(
                desc, files, work, _store.Storage,
                () => ReleaseSurfaceAsync(sessionKey),
                msg => AppendLog(id, msg),
                _workerExecutableOverride,
                _clipboardReadOverride,
                _clipboardWriteOverride,
                _uiBridge);
            _surfaceSessions[sessionKey] = (id, session);
            PublishLocked();
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return session;
    }

    /// <summary>
    /// Runs a lightweight background service action (file decoration, sidebar badge, dynamic menu)
    /// on a reusable per-plugin Wasm worker without colliding with open tabs or running tasks.
    /// </summary>
    public async Task<T> InvokeServiceAsync<T>(string id, Func<PluginSession, CancellationToken, Task<T>> operation, CancellationToken token = default)
    {
        await InitializeAsync(token).ConfigureAwait(false);
        PluginSession session;
        await _gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_stopping, this);
            if (!_descriptors.TryGetValue(id, out var desc) || !desc.Enabled)
                throw new InvalidOperationException($"插件不可用：{id}");
            if (_serviceSessions.TryGetValue(id, out var existing))
            {
                session = existing.Session;
                _serviceSessions[id] = (session, DateTime.UtcNow);
            }
            else
            {
                var work = Path.Combine(_workRoot, "svc-" + Guid.NewGuid().ToString("N"));
                session = new PluginSession(
                    desc, [], work, _store.Storage,
                    () => ReleaseServiceAsync(id),
                    msg => AppendLog(id, msg),
                    _workerExecutableOverride,
                    _clipboardReadOverride,
                    _clipboardWriteOverride,
                    _uiBridge);
                _serviceSessions[id] = (session, DateTime.UtcNow);
            }
        }
        finally { _gate.Release(); }

        try
        {
            return await operation(session, token).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Worker exited unexpectedly; evict stale service session so next call respawns cleanly.
            await EvictServiceSessionAsync(id, session).ConfigureAwait(false);
            throw;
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
                removed = true;
            }
        }
        finally { _gate.Release(); }
        if (removed)
            try { await stale.DisposeAsync().ConfigureAwait(false); } catch { }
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
            _lastErrors[id] = message;
            AppendLog(id, $"[{DateTime.Now:HH:mm:ss}] [ERROR] {message}");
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
        var queue = _logs.GetOrAdd(pluginId, _ => new ConcurrentQueue<string>());
        queue.Enqueue(line);
        while (queue.Count > 500) queue.TryDequeue(out _);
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

    private async Task ReleaseServiceAsync(string id)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { _serviceSessions.Remove(id); }
        finally { _gate.Release(); }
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
                PluginPackage.TryResolveIconPath(d.Directory, d.Manifest.IconFile)))
            .ToArray();
        Volatile.Write(ref _plugins, list);
    }

    public async ValueTask DisposeAsync()
    {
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
            _serviceSessions.Clear();
            _surfaceSessions.Clear();
        }
        finally { _gate.Release(); }

        foreach (var session in sessions)
            await session.DisposeAsync().ConfigureAwait(false);
    }
}
