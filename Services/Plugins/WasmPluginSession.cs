using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins.Capabilities;

namespace MacExplorer.Services.Plugins;

/// <summary>
/// Out-of-process WAMR execution session backed by the signed built-in `MacExplorer.PluginWorker` helper.
/// Provides process isolation, WASI preopen sandboxing, APFS CoW input staging, and bidirectional Host Capability RPC.
/// </summary>
internal sealed class WasmPluginSession : IAsyncDisposable
{
    private const long MaxDirectStageCopyBytes = 64L * 1024 * 1024;
    private const int MaxRpcLineBytes = 8 * 1024 * 1024;
    private const int MaxStdoutLineChars = 8 * 1024 * 1024;
    private const int MaxStderrLineChars = 8 * 1024;
    private static readonly TimeSpan ReaderShutdownTimeout = TimeSpan.FromMilliseconds(500);

    private readonly StoredPluginDescriptor _descriptor;
    private readonly PluginFile[] _files;
    private readonly string _workDirectory;
    private readonly string _workerExecutable;
    private readonly PluginStorageService _storage;
    private readonly Action<string>? _onLog;
    private readonly Action<PluginProgress>? _onProgress;
    private readonly Action<ProcessStartInfo>? _configureHelper;
    private readonly Func<CancellationToken, Task<string>>? _clipboardRead;
    private readonly Func<string, CancellationToken, Task>? _clipboardWrite;
    private readonly PluginHostUiBridge? _uiBridge;
    private readonly PluginManagedProcessRegistry? _managedProcesses;
    private readonly bool _isPreviewMode;

    private readonly List<VirtualMountInfo> _mounts = [];
    private readonly Dictionary<string, FileIdentitySnapshot> _writeVersions = new(PlatformPath.Comparer);
    private readonly Dictionary<string, string> _virtualToRealInput = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _realToVirtualInput = new(PlatformPath.Comparer);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement?>> _pendingHostRequests = new();
    private readonly SemaphoreSlim _stdinLock = new(1, 1);
    private readonly SemaphoreSlim _invokeLock = new(1, 1);
    private readonly CancellationTokenSource _sessionCts = new();

    private Process? _process;
    private PluginHostApiDispatcher? _dispatcher;
    private Task? _stdoutLoop;
    private Task? _stderrLoop;
    private int _nextReqId = 1;
    private bool _initialized;
    private bool _disposed;
    private volatile bool _faulted;

    internal bool IsInitialized => _initialized;
    internal string WorkDirectory => _workDirectory;

    public async Task WarmUpAsync(CancellationToken token)
    {
        if (_initialized) return;
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
        }
        finally { _invokeLock.Release(); }
    }

    internal bool IsHealthy
    {
        get
        {
            if (_disposed || _faulted || _sessionCts.IsCancellationRequested) return false;
            try
            {
                var process = _process;
                return process == null ? !_initialized : !process.HasExited;
            }
            catch { return false; }
        }
    }

    public WasmPluginSession(
        StoredPluginDescriptor descriptor,
        PluginFile[] files,
        string workDirectory,
        PluginStorageService storage,
        Action<PluginProgress>? onProgress = null,
        Action<string>? onLog = null,
        string? workerExecutable = null,
        Action<ProcessStartInfo>? configureHelper = null,
        Func<CancellationToken, Task<string>>? clipboardRead = null,
        Func<string, CancellationToken, Task>? clipboardWrite = null,
        PluginHostUiBridge? uiBridge = null,
        PluginManagedProcessRegistry? managedProcesses = null,
        bool isPreviewMode = false)
    {
        _descriptor = descriptor;
        _files = files;
        _workDirectory = Path.GetFullPath(workDirectory);
        _storage = storage;
        _onProgress = onProgress;
        _onLog = onLog;
        _workerExecutable = workerExecutable ?? ResolveWorkerExecutable();
        _configureHelper = configureHelper ?? (start => DirectoryAccess.Current.ConfigureHelper(start));
        _clipboardRead = clipboardRead;
        _clipboardWrite = clipboardWrite;
        _uiBridge = uiBridge;
        _managedProcesses = managedProcesses;
        _isPreviewMode = isPreviewMode;
    }

    public static string ResolveWorkerExecutable()
    {
        var fileName = OperatingSystem.IsWindows()
            ? "MacExplorer.PluginWorker.exe"
            : "MacExplorer.PluginWorker";
        var candidate = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(candidate)) return candidate;
        return candidate;
    }

    public string? ResolveUiImagePath(string? virtualPath)
    {
        if (string.IsNullOrWhiteSpace(virtualPath) || _dispatcher == null) return null;
        try
        {
            var resolved = _dispatcher.ResolveVirtualPath(virtualPath, false);
            return File.Exists(resolved) ? resolved : null;
        }
        catch { return null; }
    }

    public void Cancel()
    {
        if (_disposed) return;
        _faulted = true;
        try { _sessionCts.Cancel(); } catch { }
        _ = SendCancelBestEffortAsync();
    }

    public async Task<PluginAccessResult> CheckAccessAsync(PluginAccessRequest request, TimeSpan timeout, CancellationToken token)
    {
        await EnsureInitializedAsync(token).ConfigureAwait(false);
        var mapped = request with { Invocation = RewriteInvocationForGuest(request.Invocation) };
        var payload = JsonSerializer.SerializeToElement(mapped, PluginJsonContext.Default.PluginAccessRequest);
        var resultEl = await InvokeActionAsync("check_access", payload, timeout, token).ConfigureAwait(false);
        if (resultEl is not { ValueKind: JsonValueKind.Object })
            return new PluginAccessResult(PluginAccessStatus.Allowed);
        return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginAccessResult)
            ?? new PluginAccessResult(PluginAccessStatus.Allowed);
    }

    public async Task<PluginPreparation> PrepareAsync(PluginInvocation invocation, TimeSpan timeout, CancellationToken token)
    {
        await EnsureInitializedAsync(token).ConfigureAwait(false);
        var payload = SerializeGuestInvocation(invocation);
        var resultEl = await InvokeActionAsync("prepare", payload, timeout, token).ConfigureAwait(false);
        if (resultEl is not { ValueKind: JsonValueKind.Object })
            return new PluginPreparation();
        return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginPreparation) ?? new PluginPreparation();
    }

    public async Task<PluginPanelSchema> InvokeUiActionAsync(PluginPanelActionRequest actionRequest, TimeSpan timeout, CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var mapped = actionRequest with { Invocation = RewriteInvocationForGuest(actionRequest.Invocation) };
            var payload = JsonSerializer.SerializeToElement(mapped, PluginJsonContext.Default.PluginPanelActionRequest);
            var resultEl = await InvokeActionAsync("ui_action", payload, timeout, token).ConfigureAwait(false);
            if (resultEl is not { ValueKind: JsonValueKind.Object })
                throw new InvalidDataException("插件未返回有效的面板状态。");
            var panel = resultEl.Value.Deserialize(PluginJsonContext.Default.PluginPanelSchema)
                ?? throw new InvalidDataException("无法解析插件面板状态。");
            if (panel.Result != null)
                panel = panel with { Result = RewriteResultForHost(panel.Result) };
            return panel;
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginSurfaceSchema> InvokeOpenSurfaceAsync(
        string surfaceId,
        PluginInvocation invocation,
        Dictionary<string, JsonElement>? initialPayload,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            _dispatcher?.SetTransientAuthorizedRoots(transientAuthorizedRoots);
            try
            {
                var req = new PluginSurfaceEventRequest
                {
                    Invocation = RewriteInvocationForGuest(invocation),
                    SurfaceId = surfaceId,
                    ActionId = "open_surface",
                    EventType = "open",
                    Payload = initialPayload
                };
                var payload = JsonSerializer.SerializeToElement(req, PluginJsonContext.Default.PluginSurfaceEventRequest);
                var resultEl = await InvokeActionAsync("open_surface", payload, timeout, token).ConfigureAwait(false);
                if (resultEl is not { ValueKind: JsonValueKind.Object })
                    throw new InvalidDataException("插件未返回有效的声明式界面。");
                return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginSurfaceSchema)
                    ?? throw new InvalidDataException("无法解析插件声明式界面。");
            }
            finally { _dispatcher?.SetTransientAuthorizedRoots(null); }
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginSurfaceV2Schema> InvokeOpenSurfaceV2Async(
        string surfaceId,
        PluginInvocation invocation,
        Dictionary<string, JsonElement>? initialPayload,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            _dispatcher?.SetTransientAuthorizedRoots(transientAuthorizedRoots);
            try
            {
                var req = new PluginSurfaceV2EventRequest
                {
                    SurfaceVersion = _descriptor.Manifest.ApiVersion >= 4 ? PluginProtocol.A2UiVersion : 1,
                    Invocation = RewriteInvocationForGuest(invocation),
                    SurfaceId = surfaceId,
                    ActionId = "open_surface",
                    EventType = "open",
                    Payload = initialPayload
                };
                var payload = JsonSerializer.SerializeToElement(req, PluginJsonContext.Default.PluginSurfaceV2EventRequest);
                var resultEl = await InvokeActionAsync("open_surface", payload, timeout, token).ConfigureAwait(false);
                if (resultEl is not { ValueKind: JsonValueKind.Object })
                    throw new InvalidDataException("插件未返回有效的声明式界面。");
                if (IsSurfaceV2Payload(resultEl.Value))
                {
                    return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginSurfaceV2Schema)
                        ?? throw new InvalidDataException("无法解析插件声明式界面。");
                }
                var v1 = resultEl.Value.Deserialize(PluginJsonContext.Default.PluginSurfaceSchema)
                    ?? throw new InvalidDataException("无法解析插件声明式界面。");
                return SurfaceV1ToV2Adapter.ConvertSchema(v1);
            }
            finally { _dispatcher?.SetTransientAuthorizedRoots(null); }
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginSurfaceV2Update> InvokeSurfaceEventV2Async(
        PluginSurfaceV2EventRequest eventRequest,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            _dispatcher?.SetTransientAuthorizedRoots(transientAuthorizedRoots);
            try
            {
                var mapped = eventRequest with { Invocation = RewriteInvocationForGuest(eventRequest.Invocation) };
                var payload = JsonSerializer.SerializeToElement(mapped, PluginJsonContext.Default.PluginSurfaceV2EventRequest);
                var resultEl = await InvokeActionAsync("surface_event", payload, timeout, token).ConfigureAwait(false);
                if (resultEl is not { ValueKind: JsonValueKind.Object })
                    return new PluginSurfaceV2Update();
                PluginSurfaceV2Update update;
                if (IsSurfaceV2Payload(resultEl.Value))
                {
                    update = resultEl.Value.Deserialize(PluginJsonContext.Default.PluginSurfaceV2Update)
                        ?? new PluginSurfaceV2Update();
                }
                else
                {
                    var v1 = resultEl.Value.Deserialize(PluginJsonContext.Default.PluginSurfaceUpdate)
                        ?? new PluginSurfaceUpdate();
                    update = SurfaceV1ToV2Adapter.ConvertUpdate(v1);
                }
                if (update.Result != null)
                    update = update with { Result = await FinalizeResultForHostAsync(update.Result, token).ConfigureAwait(false) };
                return update;
            }
            finally { _dispatcher?.SetTransientAuthorizedRoots(null); }
        }
        finally { _invokeLock.Release(); }
    }

    private static bool IsSurfaceV2Payload(JsonElement el)
        => el.TryGetProperty("a2UiVersion", out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() >= 2
           || (el.TryGetProperty("a2uiVersion", out var v2) && v2.ValueKind == JsonValueKind.Number && v2.GetInt32() >= 2);

    public async Task<PluginSurfaceUpdate> InvokeSurfaceEventAsync(
        PluginSurfaceEventRequest eventRequest,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            _dispatcher?.SetTransientAuthorizedRoots(transientAuthorizedRoots);
            try
            {
                var mapped = eventRequest with { Invocation = RewriteInvocationForGuest(eventRequest.Invocation) };
                var payload = JsonSerializer.SerializeToElement(mapped, PluginJsonContext.Default.PluginSurfaceEventRequest);
                var resultEl = await InvokeActionAsync("surface_event", payload, timeout, token).ConfigureAwait(false);
                if (resultEl is not { ValueKind: JsonValueKind.Object })
                    return new PluginSurfaceUpdate();
                var update = resultEl.Value.Deserialize(PluginJsonContext.Default.PluginSurfaceUpdate)
                    ?? new PluginSurfaceUpdate();
                if (update.Result != null)
                    update = update with { Result = await FinalizeResultForHostAsync(update.Result, token).ConfigureAwait(false) };
                return update;
            }
            finally { _dispatcher?.SetTransientAuthorizedRoots(null); }
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginDecorateDirectoryResult> InvokeDecorateDirectoryAsync(
        string actionName,
        PluginDecorateDirectoryRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            _dispatcher?.SetTransientAuthorizedRoots([request.MarkerRoot, request.DirectoryPath]);
            try
            {
                var payload = JsonSerializer.SerializeToElement(request, PluginJsonContext.Default.PluginDecorateDirectoryRequest);
                var resultEl = await InvokeActionAsync(string.IsNullOrWhiteSpace(actionName) ? "decorate_directory" : actionName, payload, timeout, token).ConfigureAwait(false);
                if (resultEl is not { ValueKind: JsonValueKind.Object })
                    return new PluginDecorateDirectoryResult();
                return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginDecorateDirectoryResult)
                    ?? new PluginDecorateDirectoryResult();
            }
            finally { _dispatcher?.SetTransientAuthorizedRoots(null); }
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginSidebarBadgeResult> InvokeSidebarBadgeAsync(
        string actionName,
        PluginSidebarBadgeRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var payload = JsonSerializer.SerializeToElement(request, PluginJsonContext.Default.PluginSidebarBadgeRequest);
            var resultEl = await InvokeActionAsync(actionName, payload, timeout, token).ConfigureAwait(false);
            if (resultEl is not { ValueKind: JsonValueKind.Object })
                return new PluginSidebarBadgeResult(0);
            return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginSidebarBadgeResult)
                ?? new PluginSidebarBadgeResult(0);
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginDynamicMenuResult> InvokeDynamicMenuAsync(
        string actionName,
        PluginDynamicMenuRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var roots = string.IsNullOrWhiteSpace(request.MarkerRoot)
                ? new[] { request.DirectoryPath }
                : new[] { request.MarkerRoot, request.DirectoryPath };
            _dispatcher?.SetTransientAuthorizedRoots(roots);
            try
            {
                var payload = JsonSerializer.SerializeToElement(request, PluginJsonContext.Default.PluginDynamicMenuRequest);
                var resultEl = await InvokeActionAsync(string.IsNullOrWhiteSpace(actionName) ? "load_menu" : actionName, payload, timeout, token).ConfigureAwait(false);
                if (resultEl is not { ValueKind: JsonValueKind.Object })
                    return new PluginDynamicMenuResult();
                return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginDynamicMenuResult)
                    ?? new PluginDynamicMenuResult();
            }
            finally { _dispatcher?.SetTransientAuthorizedRoots(null); }
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginMenuInvokeResult> InvokeMenuActionAsync(
        PluginMenuInvokeRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var roots = string.IsNullOrWhiteSpace(request.MarkerRoot)
                ? new[] { request.DirectoryPath }
                : new[] { request.MarkerRoot, request.DirectoryPath };
            _dispatcher?.SetTransientAuthorizedRoots(roots);
            try
            {
                var payload = JsonSerializer.SerializeToElement(request, PluginJsonContext.Default.PluginMenuInvokeRequest);
                var resultEl = await InvokeActionAsync("invoke_menu", payload, timeout, token).ConfigureAwait(false);
                if (resultEl is not { ValueKind: JsonValueKind.Object })
                    return new PluginMenuInvokeResult();
                return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginMenuInvokeResult)
                    ?? new PluginMenuInvokeResult();
            }
            finally { _dispatcher?.SetTransientAuthorizedRoots(null); }
        }
        finally { _invokeLock.Release(); }
    }

    public async Task<PluginResult> ExecuteAsync(PluginInvocation invocation, TimeSpan timeout, CancellationToken token)
    {
        await EnsureInitializedAsync(token).ConfigureAwait(false);
        var payload = SerializeGuestInvocation(invocation);
        var resultEl = await InvokeActionAsync("execute", payload, timeout, token).ConfigureAwait(false);
        if (resultEl is not { ValueKind: JsonValueKind.Object })
            return new PluginResult([], []);
        var result = resultEl.Value.Deserialize(PluginJsonContext.Default.PluginResult) ?? new PluginResult([], []);
        return await FinalizeResultForHostAsync(result, token).ConfigureAwait(false);
    }

    internal PluginFile StagePreviewInput(string sessionId, string realPath, long maxBytes)
    {
        var fullSource = Path.GetFullPath(realPath);
        DirectoryAccess.Current.EnsureAccess(fullSource);
        var info = new FileInfo(fullSource);
        if (!info.Exists)
            throw new FileNotFoundException("找不到待预览文件。", fullSource);
        if (info.Length > maxBytes)
            throw new InvalidOperationException($"文件超过预览大小上限（{maxBytes / (1024 * 1024)} MiB）。");

        var fileName = Path.GetFileName(fullSource);
        var stageDir = Path.Combine(_workDirectory, ".preview-in", sessionId);
        var outDir = Path.Combine(_workDirectory, "preview", sessionId);
        Directory.CreateDirectory(stageDir);
        Directory.CreateDirectory(outDir);
        var destination = Path.Combine(stageDir, fileName);
        if (!File.Exists(destination))
            StageSingleFile(fullSource, destination, maxBytes);

        var virtualPath = $"/work/.preview-in/{sessionId}/{fileName}";
        return new PluginFile(virtualPath, "local", false) { FileName = fileName, VirtualPath = virtualPath };
    }

    internal void CleanupPreviewSessionDirectories(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Contains('/') || sessionId.Contains('\\') || sessionId.Contains(".."))
            return;
        TryDeleteDirectory(Path.Combine(_workDirectory, ".preview-in", sessionId));
        TryDeleteDirectory(Path.Combine(_workDirectory, "preview", sessionId));
    }

    internal void CleanupAllPreviewDirectories()
    {
        TryDeleteDirectory(Path.Combine(_workDirectory, ".preview-in"));
        TryDeleteDirectory(Path.Combine(_workDirectory, "preview"));
    }

    internal async Task<PluginPreviewOpenResult> InvokePreviewOpenAsync(
        PluginPreviewOpenRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var payload = JsonSerializer.SerializeToElement(request, PluginJsonContext.Default.PluginPreviewOpenRequest);
            var resultEl = await InvokeActionAsync("preview_open", payload, timeout, token).ConfigureAwait(false);
            if (resultEl is not { ValueKind: JsonValueKind.Object })
                throw new InvalidDataException("预览插件未返回有效的文档结构。");
            return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginPreviewOpenResult)
                ?? throw new InvalidDataException("无法解析预览插件打开结果。");
        }
        finally { _invokeLock.Release(); }
    }

    internal async Task<PluginPreviewRenderResult> InvokePreviewRenderAsync(
        PluginPreviewRenderRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await EnsureInitializedAsync(token).ConfigureAwait(false);
            var payload = JsonSerializer.SerializeToElement(request, PluginJsonContext.Default.PluginPreviewRenderRequest);
            var resultEl = await InvokeActionAsync("preview_render", payload, timeout, token).ConfigureAwait(false);
            if (resultEl is not { ValueKind: JsonValueKind.Object })
                throw new InvalidDataException("预览插件未返回有效的渲染结果。");
            return resultEl.Value.Deserialize(PluginJsonContext.Default.PluginPreviewRenderResult)
                ?? throw new InvalidDataException("无法解析预览插件渲染结果。");
        }
        finally { _invokeLock.Release(); }
    }

    internal async Task InvokePreviewCloseAsync(
        PluginPreviewCloseRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (!_initialized || !IsHealthy) return;
        await _invokeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_initialized || !IsHealthy) return;
            var payload = JsonSerializer.SerializeToElement(request, PluginJsonContext.Default.PluginPreviewCloseRequest);
            await InvokeActionAsync("preview_close", payload, timeout, token).ConfigureAwait(false);
        }
        catch { }
        finally { _invokeLock.Release(); }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private async Task EnsureInitializedAsync(CancellationToken token)
    {
        if (_initialized) return;
        ObjectDisposedException.ThrowIf(_disposed, this);
        try
        {
            if (string.IsNullOrEmpty(_descriptor.WasmEntryPath) || !File.Exists(_descriptor.WasmEntryPath))
                throw new FileNotFoundException("找不到 Wasm 插件入口文件。", _descriptor.WasmEntryPath);
            if (!File.Exists(_workerExecutable))
                throw new FileNotFoundException($"找不到内置 WAMR 插件执行器 {Path.GetFileName(_workerExecutable)}。", _workerExecutable);

            Directory.CreateDirectory(_workDirectory);
            Directory.CreateDirectory(_descriptor.DataDirectory);
            await Task.Run(() => StageInputs(token), token).ConfigureAwait(false);

            _dispatcher = new PluginHostApiDispatcher(
                _descriptor.Manifest,
                _workDirectory,
                _descriptor.DataDirectory,
                _mounts,
                _storage,
                _configureHelper,
                _clipboardRead,
                _clipboardWrite,
                _uiBridge,
                _managedProcesses);

            var startInfo = new ProcessStartInfo
            {
                FileName = _workerExecutable,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = new UTF8Encoding(false),
                StandardErrorEncoding = new UTF8Encoding(false)
            };
            foreach (var file in _files) DirectoryAccess.Current.EnsureAccess(file.Path);
            _configureHelper?.Invoke(startInfo);

            _process = Process.Start(startInfo)
                ?? throw new InvalidOperationException($"无法启动 {Path.GetFileName(_workerExecutable)}。");
#if WINDOWS
            Platforms.Windows.Native.WindowsChildProcessJob.Attach(_process);
#endif

            _stdoutLoop = Task.Run(() => ReadStdoutLoopAsync(_process.StandardOutput, _sessionCts.Token), CancellationToken.None);
            _stderrLoop = Task.Run(() => ReadStderrLoopAsync(_process.StandardError, _sessionCts.Token), CancellationToken.None);

            var wasiMounts = _mounts.Select(m => new WasmPathMount(m.VirtualPrefix, m.StagedWasiPath, m.ReadOnly)).ToArray();
            var maxMem = Math.Clamp(_descriptor.Manifest.Limits?.MaxMemoryMb ?? 256, 16, 512);
            var initReq = new WasmWorkerInitRequest(
                _descriptor.Manifest.Id,
                _descriptor.WasmEntryPath,
                _workDirectory,
                _descriptor.DataDirectory,
                wasiMounts,
                maxMem,
                _descriptor.Manifest.Permissions);

            using var initCts = CancellationTokenSource.CreateLinkedTokenSource(token, _sessionCts.Token);
            initCts.CancelAfter(TimeSpan.FromSeconds(15));
            await SendRequestAsync("init", JsonSerializer.SerializeToElement(initReq, PluginJsonContext.Default.WasmWorkerInitRequest), initCts.Token).ConfigureAwait(false);
            _initialized = true;
        }
        catch
        {
            _faulted = true;
            Cancel();
            throw;
        }
    }

    internal void StageInputs(CancellationToken token)
    {
        _writeVersions.Clear();
        _mounts.Clear();
        _virtualToRealInput.Clear();
        _realToVirtualInput.Clear();
        if (_isPreviewMode) return;

        var inputsRoot = Path.Combine(_workDirectory, ".inputs");
        bool canModify = _descriptor.Manifest.Permissions.Contains(PluginPermissions.FilesModifyInPlace, StringComparer.Ordinal);

        for (int i = 0; i < _files.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var file = _files[i];
            var realPath = Path.GetFullPath(file.Path);
            var prefix = $"/in/{i}";

            if (file.IsDirectory)
            {
                _mounts.Add(new VirtualMountInfo(prefix, realPath, realPath, true, !canModify, null));
                _virtualToRealInput[prefix] = realPath;
                _realToVirtualInput[realPath] = prefix;
            }
            else
            {
                var fileName = Path.GetFileName(realPath);
                var stageDir = Path.Combine(inputsRoot, i.ToString());
                Directory.CreateDirectory(stageDir);
                var stagedFile = Path.Combine(stageDir, fileName);
                if (canModify)
                    _writeVersions[prefix] = FileIdentitySnapshot.Capture(realPath, true, token)
                        ?? throw new FileNotFoundException(realPath);
                StageSingleFile(realPath, stagedFile);

                var virtualFile = $"{prefix}/{fileName}";
                _mounts.Add(new VirtualMountInfo(prefix, realPath, stageDir, false, !canModify, fileName));
                _virtualToRealInput[prefix] = realPath;
                _virtualToRealInput[virtualFile] = realPath;
                _realToVirtualInput[realPath] = virtualFile;
            }
        }
    }

    private static void StageSingleFile(string source, string destination, long maxCopyBytes = MaxDirectStageCopyBytes)
    {
        if (OperatingSystem.IsMacOS())
        {
            // APFS zero-copy Copy-on-Write clone: instant even for multi-GB files, isolated from original.
            if (CloneFile(source, destination, 0) == 0) return;
        }
        var info = new FileInfo(source);
        if (!info.Exists)
            throw new FileNotFoundException("找不到待处理文件。", source);
        if (info.Length <= maxCopyBytes)
        {
            File.Copy(source, destination, overwrite: true);
        }
        else
        {
            throw new InvalidOperationException($"文件超过暂存复制上限（{maxCopyBytes / (1024 * 1024)} MiB）。");
        }
    }

    [DllImport("libSystem.B.dylib", EntryPoint = "clonefile", SetLastError = true)]
    private static extern int CloneFile(string src, string dst, uint flags);

    private PluginInvocation RewriteInvocationForGuest(PluginInvocation invocation)
    {
        var guestFiles = invocation.Files.Select(f =>
        {
            var real = Path.GetFullPath(f.Path);
            var vp = _realToVirtualInput.TryGetValue(real, out var mapped) ? mapped : f.Path;
            var name = !string.IsNullOrEmpty(f.FileName) ? f.FileName : Path.GetFileName(real);
            return new PluginFile(vp, f.Source, f.IsDirectory) { FileName = name, VirtualPath = vp };
        }).ToArray();
        return invocation with { Files = guestFiles, WorkDirectory = "/work" };
    }

    private JsonElement SerializeGuestInvocation(PluginInvocation invocation)
    {
        var guest = RewriteInvocationForGuest(invocation);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("invocationId", guest.InvocationId);
            w.WriteString("commandId", guest.CommandId);
            w.WriteString("workDirectory", "/work");
            w.WriteString("culture", guest.Culture);
            w.WritePropertyName("files");
            w.WriteStartArray();
            for (int i = 0; i < guest.Files.Length; i++)
            {
                var gf = guest.Files[i];
                var real = Path.GetFullPath(invocation.Files[i].Path);
                w.WriteStartObject();
                w.WriteString("path", gf.Path);
                w.WriteString("virtualPath", gf.Path);
                w.WriteString("fileName", Path.GetFileName(real));
                w.WriteString("source", gf.Source);
                w.WriteBoolean("isDirectory", gf.IsDirectory);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (guest.Parameters != null)
            {
                w.WritePropertyName("parameters");
                JsonSerializer.Serialize(w, RewriteGuestParameters(guest.Parameters),
                    PluginJsonContext.Default.DictionaryStringJsonElement);
            }
            w.WriteEndObject();
        }
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }

    private Dictionary<string, JsonElement> RewriteGuestParameters(Dictionary<string, JsonElement> parameters)
    {
        if (!parameters.TryGetValue("orderedSourcePaths", out var raw) ||
            raw.ValueKind != JsonValueKind.Array)
            return parameters;

        var ordered = new List<string>();
        foreach (var item in raw.EnumerateArray())
        {
            // Match only mounted inputs. Never normalize an untrusted alias or follow a symlink.
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value)
            {
                if (_realToVirtualInput.TryGetValue(value, out var mapped))
                {
                    ordered.Add(mapped);
                    continue;
                }
                if (_virtualToRealInput.ContainsKey(value))
                {
                    ordered.Add(value);
                    continue;
                }
            }
            ordered.Clear();
            break;
        }
        return new Dictionary<string, JsonElement>(parameters, StringComparer.Ordinal)
        {
            ["orderedSourcePaths"] = JsonSerializer.SerializeToElement(
                ordered.ToArray(), PluginJsonContext.Default.StringArray)
        };
    }

    private PluginResult RewriteResultForHost(PluginResult result)
    {
        var outputs = (result.Outputs ?? []).Select(o =>
        {
            var resolvedOut = o.Path.StartsWith("/work/", StringComparison.Ordinal)
                ? PluginPackage.ContainedPath(_workDirectory, o.Path[6..])
                : o.Path;
            string? resolvedSource = o.SourcePath;
            if (!string.IsNullOrEmpty(o.SourcePath) && _virtualToRealInput.TryGetValue(o.SourcePath, out var realSrc))
                resolvedSource = realSrc;
            return o with { Path = resolvedOut, SourcePath = resolvedSource };
        }).ToArray();

        var modified = (result.ModifiedPaths ?? []).Select(p =>
            _virtualToRealInput.TryGetValue(p, out var real) ? real : p).ToArray();

        return result with { Outputs = outputs, ModifiedPaths = modified, Warnings = result.Warnings ?? [] };
    }

    internal async Task<PluginResult> FinalizeResultForHostAsync(PluginResult raw, CancellationToken token)
    {
        bool canModify = _descriptor.Manifest.Permissions.Contains(PluginPermissions.FilesModifyInPlace, StringComparer.Ordinal);
        if (raw.ModifiedPaths is { Length: > 0 })
        {
            if (!canModify)
                throw new UnauthorizedAccessException($"插件未声明 {PluginPermissions.FilesModifyInPlace} 权限，禁止原地修改文件。");
            var processed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var vpath in raw.ModifiedPaths)
            {
                var mount = _mounts.FirstOrDefault(m => !m.IsDirectory &&
                    (vpath == m.VirtualPrefix || vpath == $"{m.VirtualPrefix}/{m.FileName}"));
                if (mount != null && processed.Add(mount.VirtualPrefix))
                {
                    await Task.Run(() => CommitModifiedInput(mount, token), token).ConfigureAwait(false);
                }
            }
        }
        return RewriteResultForHost(raw);
    }

    private void CommitModifiedInput(VirtualMountInfo mount, CancellationToken token)
    {
        var original = mount.RealHostPath;
        var staged = Path.Combine(mount.StagedWasiPath, mount.FileName!);
        if (new FileInfo(staged).LinkTarget != null || new FileInfo(original).LinkTarget != null)
            throw new IOException(LocalizationText.Get("conflict.changed"));
        var temp = Path.Combine(Path.GetDirectoryName(original)!, $"mep-{Guid.NewGuid():N}.fkfinder-tmp");
        File.Copy(staged, temp, overwrite: false);
        try
        {
            // Capture our own new version before publishing. A later surface event must
            // compare against this write, never against a subsequent external save.
            var next = FileIdentitySnapshot.Capture(temp, true, token);
            if (next == null || !_writeVersions.TryGetValue(mount.VirtualPrefix, out var expected) ||
                FileIdentitySnapshot.Capture(original, true, token) != expected)
                throw new IOException(LocalizationText.Get("conflict.changed"));
            token.ThrowIfCancellationRequested();
            File.Move(temp, original, overwrite: true);
            _writeVersions[mount.VirtualPrefix] = next;
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Debug.WriteLine(ex); }
            throw;
        }
    }

    private async Task<JsonElement?> InvokeActionAsync(string action, JsonElement payload, TimeSpan timeout, CancellationToken token)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token, _sessionCts.Token);
        cts.CancelAfter(timeout);
        var req = new WasmInvokeRequest(action, payload);
        var reqEl = JsonSerializer.SerializeToElement(req, PluginJsonContext.Default.WasmInvokeRequest);
        try
        {
            return await SendRequestAsync("invoke", reqEl, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !token.IsCancellationRequested && !_sessionCts.IsCancellationRequested)
        {
            Cancel();
            throw new TimeoutException("插件处理超时，已终止 Wasm 沙盒工作进程。");
        }
    }

    private async Task<JsonElement?> SendRequestAsync(string method, JsonElement paramsEl, CancellationToken token)
    {
        var id = Interlocked.Increment(ref _nextReqId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingHostRequests[id] = tcs;

        using var reg = token.Register(() =>
        {
            _ = SendCancelBestEffortAsync();
            tcs.TrySetCanceled(token);
        });

        try
        {
            await WriteJsonMessageAsync(new PluginRpcMessage { Id = id, Method = method, Params = paramsEl }, token).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pendingHostRequests.TryRemove(id, out _);
        }
    }

    private async Task SendCancelBestEffortAsync()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _faulted = true;
                await WriteJsonMessageAsync(new PluginRpcMessage { Method = "cancel" }, CancellationToken.None).ConfigureAwait(false);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(600).ConfigureAwait(false);
                    try { if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true); } catch { }
                });
            }
        }
        catch { }
    }

    private async Task WriteJsonMessageAsync(PluginRpcMessage message, CancellationToken token)
    {
        var proc = _process;
        if (proc == null || proc.HasExited) throw new IOException("插件工作进程已退出。");
        var line = JsonSerializer.Serialize(message, PluginJsonContext.Default.PluginRpcMessage);
        if (Encoding.UTF8.GetByteCount(line) > MaxRpcLineBytes)
            throw new InvalidDataException($"插件协议消息超过 {MaxRpcLineBytes / (1024 * 1024)} MiB 上限。");
        await _stdinLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await proc.StandardInput.WriteLineAsync(line.AsMemory(), token).ConfigureAwait(false);
            await proc.StandardInput.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _stdinLock.Release();
        }
    }

    private async Task ReadStdoutLoopAsync(StreamReader reader, CancellationToken token)
    {
        var lines = new BoundedLineReader(reader, MaxStdoutLineChars);
        try
        {
            while (await lines.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                PluginRpcMessage? msg;
                try { msg = JsonSerializer.Deserialize(line, PluginJsonContext.Default.PluginRpcMessage); }
                catch { continue; }
                if (msg == null) continue;

                if (msg.Method == null && msg.Id is { } respId)
                {
                    if (_pendingHostRequests.TryRemove(respId, out var tcs))
                    {
                        if (msg.Error != null)
                        {
                            if (msg.Error.Code == -32099) tcs.TrySetCanceled();
                            else tcs.TrySetException(new InvalidOperationException(msg.Error.Message));
                        }
                        else
                        {
                            tcs.TrySetResult(msg.Result);
                        }
                    }
                }
                else if (msg.Method == "host.call" && msg.Id is { } workerCallId && msg.Params is { } callParams)
                {
                    _ = HandleWorkerHostCallAsync(workerCallId, callParams);
                }
                else if (msg.Method == "plugin.progress" && msg.Params is { } progressEl)
                {
                    var progress = progressEl.Deserialize(PluginJsonContext.Default.PluginProgress);
                    if (progress != null) _onProgress?.Invoke(progress);
                }
                else if (msg.Method == "plugin.log" && msg.Params is { } logEl)
                {
                    var text = logEl.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : "";
                    var level = logEl.TryGetProperty("level", out var lv) && lv.TryGetInt32(out var l) ? l : 0;
                    var tag = level switch { 1 => "WARN", 2 => "ERROR", _ => "INFO" };
                    _onLog?.Invoke($"[{DateTime.Now:HH:mm:ss}] [{tag}] {text}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidDataException ex)
        {
            _faulted = true;
            _onLog?.Invoke($"[Worker] stdout protocol error: {ex.Message}");
            try { _sessionCts.Cancel(); } catch { }
            _ = SendCancelBestEffortAsync();
        }
        catch (Exception ex)
        {
            _onLog?.Invoke($"[Worker] stdout error: {ex.Message}");
        }
        finally
        {
            foreach (var kv in _pendingHostRequests)
            {
                if (_pendingHostRequests.TryRemove(kv.Key, out var tcs))
                {
                    if (_sessionCts.IsCancellationRequested) tcs.TrySetCanceled();
                    else tcs.TrySetException(new IOException("插件工作进程意外退出。"));
                }
            }
        }
    }

    private async Task HandleWorkerHostCallAsync(int workerCallId, JsonElement paramsEl)
    {
        HostCallResponse response;
        try
        {
            var req = paramsEl.Deserialize(PluginJsonContext.Default.HostCallRequest)
                ?? throw new InvalidDataException("无效的 host.call 请求。");
            response = _dispatcher != null
                ? await _dispatcher.HandleAsync(req, _sessionCts.Token).ConfigureAwait(false)
                : new HostCallResponse(false, Error: "Host dispatcher unavailable.");
        }
        catch (Exception ex)
        {
            response = new HostCallResponse(false, Error: ex.Message);
        }

        try
        {
            var resEl = JsonSerializer.SerializeToElement(response, PluginJsonContext.Default.HostCallResponse);
            try
            {
                await WriteJsonMessageAsync(
                    new PluginRpcMessage { Id = workerCallId, Result = resEl },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidDataException)
            {
                var error = JsonSerializer.SerializeToElement(
                    new HostCallResponse(false, Error: "Host response exceeds the 8 MiB protocol limit."),
                    PluginJsonContext.Default.HostCallResponse);
                await WriteJsonMessageAsync(
                    new PluginRpcMessage { Id = workerCallId, Result = error },
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch { /* process already exiting */ }
    }

    private async Task ReadStderrLoopAsync(StreamReader reader, CancellationToken token)
    {
        var lines = new BoundedLineReader(reader, MaxStderrLineChars, truncateOverflow: true);
        try
        {
            while (await lines.ReadLineAsync(token).ConfigureAwait(false) is { } line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    _onLog?.Invoke($"[{DateTime.Now:HH:mm:ss}] [STDERR] {line}");
            }
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try { _sessionCts.Cancel(); } catch { }
        foreach (var kv in _pendingHostRequests)
        {
            if (_pendingHostRequests.TryRemove(kv.Key, out var tcs))
                tcs.TrySetCanceled();
        }

        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    try { _process.StandardInput.Close(); } catch { }
                    using var waitCts = new CancellationTokenSource(400);
                    try { await _process.WaitForExitAsync(waitCts.Token).ConfigureAwait(false); } catch { }
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                        using var killCts = new CancellationTokenSource(400);
                        try { await _process.WaitForExitAsync(killCts.Token).ConfigureAwait(false); } catch { }
                    }
                }
            }
            catch { }
            finally
            {
                _process.Dispose();
                _process = null;
            }
        }

        var stdoutCompleted = await WaitForReaderAsync(_stdoutLoop, ReaderShutdownTimeout).ConfigureAwait(false);
        var stderrCompleted = await WaitForReaderAsync(_stderrLoop, ReaderShutdownTimeout).ConfigureAwait(false);
        if (stdoutCompleted && stderrCompleted)
        {
            _stdinLock.Dispose();
            _invokeLock.Dispose();
            _sessionCts.Dispose();
        }
        else
        {
            _onLog?.Invoke($"[{DateTime.Now:HH:mm:ss}] [Worker] 管道读取器未在释放时限内结束，已放弃等待。");
        }
    }

    private static async Task<bool> WaitForReaderAsync(Task? task, TimeSpan timeout)
    {
        if (task == null) return true;
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) { return false; }
        catch { return true; }
    }
}
