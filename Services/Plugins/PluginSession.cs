using MacExplorer.FileConversion.Plugin;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Plugins.Capabilities;

namespace MacExplorer.Services.Plugins;

public sealed class PluginSession : IAsyncDisposable
{
    private static readonly TimeSpan CallsDrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WorkerDisposeTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReleaseCallbackTimeout = TimeSpan.FromSeconds(1);
    private readonly ConversionPlugin? _builtInFallback;
    private readonly WasmPluginSession? _wasm;
    private Func<Task> _onDisposed;
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _lifetimeGate = new();
    private readonly TaskCompletionSource _callsDrained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _disposeTask;
    private int _activeCalls;
    private bool _disposed;

    public PluginManifest Manifest { get; }
    public string WorkDirectory { get; }
    public string DataDirectory { get; }
    public bool IsWasm => _wasm != null;
    internal bool IsWasmInitialized => _wasm?.IsInitialized == true;
    public bool IsDisposed => _disposed;
    internal bool HasActiveCalls
    {
        get
        {
            lock (_lifetimeGate) return _activeCalls > 0;
        }
    }
    internal bool IsHealthy => !_disposed && !_cancel.IsCancellationRequested && (_wasm == null || _wasm.IsHealthy);
    public event Action<PluginProgress>? Progress;

    internal PluginSession(
        StoredPluginDescriptor descriptor,
        PluginFile[] files,
        string workDirectory,
        PluginStorageService storage,
        Func<Task> onDisposed,
        Action<string>? onLog = null,
        string? workerExecutable = null,
        Func<CancellationToken, Task<string>>? clipboardRead = null,
        Func<string, CancellationToken, Task>? clipboardWrite = null,
        PluginHostUiBridge? uiBridge = null,
        PluginManagedProcessRegistry? managedProcesses = null)
    {
        Manifest = descriptor.Manifest;
        WorkDirectory = workDirectory;
        DataDirectory = descriptor.DataDirectory;
        _onDisposed = onDisposed;
        Directory.CreateDirectory(workDirectory);

        if (descriptor.WasmEntryPath != null)
        {
            _wasm = new WasmPluginSession(
                descriptor, files, workDirectory, storage,
                p => Progress?.Invoke(p),
                onLog,
                workerExecutable,
                clipboardRead: clipboardRead,
                clipboardWrite: clipboardWrite,
                uiBridge: uiBridge,
                managedProcesses: managedProcesses);
        }
        else
        {
            _builtInFallback = new ConversionPlugin(start => DirectoryAccess.Current.ConfigureHelper(start));
        }
    }

    internal void RebindOnDisposed(Func<Task> onDisposed)
    {
        lock (_lifetimeGate)
            _onDisposed = onDisposed;
    }

    internal Task WarmUpAsync(CancellationToken token)
    {
        if (_wasm == null) return Task.CompletedTask;
        return RunWasmAsync(TimeSpan.FromSeconds(15), token, async ct =>
        {
            await _wasm.WarmUpAsync(ct).ConfigureAwait(false);
            return true;
        });
    }

    public string? ResolveUiImagePath(string? virtualPath) => _wasm?.ResolveUiImagePath(virtualPath);

    public void Cancel()
    {
        lock (_lifetimeGate)
            if (!_disposed) _cancel.Cancel();
        _wasm?.Cancel();
    }

    public Task<PluginAccessResult> CheckAccessAsync(PluginAccessRequest request, TimeSpan timeout, CancellationToken token)
    {
        if (_wasm != null)
            return RunWasmAsync(timeout, token, ct => _wasm.CheckAccessAsync(request, timeout, ct));
        return Task.FromResult(new PluginAccessResult(PluginAccessStatus.Allowed));
    }

    public Task<PluginPreparation> PrepareAsync(PluginInvocation invocation, TimeSpan timeout, CancellationToken token)
    {
        if (_wasm != null)
            return RunWasmAsync(timeout, token, ct => _wasm.PrepareAsync(invocation, timeout, ct));
        return RunBuiltInAsync(invocation, timeout, token, _builtInFallback!.PrepareAsync);
    }

    public Task<PluginPanelSchema> InvokeUiActionAsync(PluginPanelActionRequest request, TimeSpan timeout, CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持交互式声明式面板。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeUiActionAsync(request, timeout, ct));
    }

    public bool AllowsNetworkImages
        => Manifest.Permissions?.Contains(PluginPermissions.Network, StringComparer.Ordinal) == true;

    public Task<PluginSurfaceSchema> OpenSurfaceAsync(
        string surfaceId,
        PluginInvocation invocation,
        Dictionary<string, System.Text.Json.JsonElement>? initialPayload,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持声明式界面。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeOpenSurfaceAsync(surfaceId, invocation, initialPayload, transientAuthorizedRoots, timeout, ct));
    }

    public Task<PluginSurfaceV2Schema> OpenSurfaceV2Async(
        string surfaceId,
        PluginInvocation invocation,
        Dictionary<string, System.Text.Json.JsonElement>? initialPayload,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持声明式界面。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeOpenSurfaceV2Async(surfaceId, invocation, initialPayload, transientAuthorizedRoots, timeout, ct));
    }

    public Task<PluginSurfaceUpdate> InvokeSurfaceEventAsync(
        PluginSurfaceEventRequest request,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持声明式界面事件。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeSurfaceEventAsync(request, transientAuthorizedRoots, timeout, ct));
    }

    public Task<PluginSurfaceV2Update> InvokeSurfaceEventV2Async(
        PluginSurfaceV2EventRequest request,
        string[]? transientAuthorizedRoots,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持声明式界面事件。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeSurfaceEventV2Async(request, transientAuthorizedRoots, timeout, ct));
    }

    public Task<PluginDecorateDirectoryResult> DecorateDirectoryAsync(
        string actionName,
        PluginDecorateDirectoryRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持文件装饰。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeDecorateDirectoryAsync(actionName, request, timeout, ct));
    }

    public Task<PluginSidebarBadgeResult> QuerySidebarBadgeAsync(
        string actionName,
        PluginSidebarBadgeRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持侧栏角标。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeSidebarBadgeAsync(actionName, request, timeout, ct));
    }

    public Task<PluginDynamicMenuResult> LoadDynamicMenuAsync(
        string actionName,
        PluginDynamicMenuRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持动态右键菜单。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeDynamicMenuAsync(actionName, request, timeout, ct));
    }

    public Task<PluginMenuInvokeResult> InvokeMenuActionAsync(
        PluginMenuInvokeRequest request,
        TimeSpan timeout,
        CancellationToken token)
    {
        if (_wasm == null) throw new NotSupportedException("当前插件不支持动态右键菜单动作。");
        return RunWasmAsync(timeout, token, ct => _wasm.InvokeMenuActionAsync(request, timeout, ct));
    }

    public Task<PluginResult> ExecuteAsync(PluginInvocation invocation, TimeSpan timeout, CancellationToken token)
    {
        if (_wasm != null)
            return RunWasmAsync(timeout, token, ct => _wasm.ExecuteAsync(invocation, timeout, ct));
        return RunBuiltInAsync(invocation, timeout, token, (request, ct) =>
            _builtInFallback!.ExecuteAsync(request, new BuiltInProgress(p => Progress?.Invoke(p)), ct));
    }

    private async Task<T> RunWasmAsync<T>(TimeSpan timeout, CancellationToken token, Func<CancellationToken, Task<T>> operation)
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeCalls++;
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _cancel.Token);
            return await operation(linked.Token).ConfigureAwait(false);
        }
        finally
        {
            lock (_lifetimeGate)
                if (--_activeCalls == 0 && _disposed) _callsDrained.TrySetResult();
        }
    }

    private async Task<T> RunBuiltInAsync<T>(PluginInvocation invocation, TimeSpan timeout, CancellationToken token,
        Func<PluginInvocation, CancellationToken, Task<T>> operation)
    {
        lock (_lifetimeGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeCalls++;
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, _cancel.Token);
            deadline.CancelAfter(timeout);
            try
            {
                return await Task.Run(() =>
                {
                    foreach (var file in invocation.Files) DirectoryAccess.Current.EnsureAccess(file.Path);
                    return operation(invocation, deadline.Token);
                }, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested && !_cancel.IsCancellationRequested)
            {
                throw new TimeoutException("插件处理超时，请尝试更小或更简单的文件。");
            }
        }
        finally
        {
            lock (_lifetimeGate)
                if (--_activeCalls == 0 && _disposed) _callsDrained.TrySetResult();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_lifetimeGate)
        {
            if (_disposeTask != null) return new(_disposeTask);
            _disposed = true;
            if (_activeCalls == 0) _callsDrained.TrySetResult();
            return new(_disposeTask = DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await Task.Yield();
        try
        {
            try { _cancel.Cancel(); } catch { }
            try { _wasm?.Cancel(); } catch { }
            try { await _callsDrained.Task.WaitAsync(CallsDrainTimeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                System.Diagnostics.Debug.WriteLine("Plugin session active calls did not drain before disposal timeout.");
            }
            if (_wasm != null)
            {
                try { await _wasm.DisposeAsync().AsTask().WaitAsync(WorkerDisposeTimeout).ConfigureAwait(false); }
                catch (TimeoutException)
                {
                    System.Diagnostics.Debug.WriteLine("Plugin worker disposal exceeded its timeout.");
                }
                catch { }
            }
            try { if (Directory.Exists(WorkDirectory)) Directory.Delete(WorkDirectory, true); } catch { }
        }
        finally
        {
            _cancel.Dispose();
            Func<Task> onDisposed;
            lock (_lifetimeGate) onDisposed = _onDisposed;
            try { await onDisposed().WaitAsync(ReleaseCallbackTimeout).ConfigureAwait(false); }
            catch (TimeoutException)
            {
                System.Diagnostics.Debug.WriteLine("Plugin session release callback exceeded its timeout.");
            }
            catch { }
        }
    }

    private sealed class BuiltInProgress(Action<PluginProgress> callback) : IProgress<PluginProgress>
    {
        public void Report(PluginProgress value) => callback(value);
    }
}
