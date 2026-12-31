using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Windows NTFS helper service actions exposed by <see cref="AwNtfsServiceActions"/>.
/// </summary>
public enum NtfsServiceActionKind
{
    Install,
    Start,
    Stop,
    Uninstall
}

/// <summary>
/// Recorded outcome of the latest executed NTFS service action.
/// </summary>
public sealed record NtfsServiceActionOutcome(
    NtfsServiceActionKind Action,
    bool Succeeded,
    string? ErrorMessage);

/// <summary>
/// Optional narrow delegates for injecting deterministic test doubles without touching real
/// Windows services, registry, UAC, installers, or live modal/toast hosts. All members default
/// to real service-backed behavior when null.
/// </summary>
public sealed class AwNtfsServiceActionHooks
{
    public Func<bool>? IsWindows { get; init; }

    /// <summary>
    /// Confirmation prompt hook: (title, message, confirmLabel, cancelLabel, cancellationToken) =&gt; accepted.
    /// Defaults to <see cref="AwCoreDialogs.ConfirmAsync"/>.
    /// </summary>
    public Func<string, string, string, string?, CancellationToken, Task<bool>>? ConfirmAsync { get; init; }

    public Func<ISearchBackendStatusProvider?>? GetStatusProvider { get; init; }
    public Func<INtfsIndexProvider?>? GetNtfsProvider { get; init; }

    /// <summary>
    /// Optional async backend probe override for <see cref="AwNtfsServiceActionsController.MaybePromptEnableAsync"/>.
    /// Defaults to <c>Task.Run(() =&gt; statusProvider.Resolve(forceRefresh: forceRefresh))</c>.
    /// </summary>
    public Func<bool, CancellationToken, Task<ActiveSearchBackendInfo?>>? ResolveBackendAsync { get; init; }

    /// <summary>
    /// Optional narrow service action executor override. When null, dispatches to the matching
    /// <see cref="INtfsIndexProvider"/> UAC method.
    /// </summary>
    public Func<NtfsServiceActionKind, INtfsIndexProvider?, CancellationToken, Task<bool>>? ExecuteActionAsync { get; init; }

    /// <summary>Optional failure detail override; defaults to <see cref="INtfsIndexProvider.LastError"/>.</summary>
    public Func<string?>? GetLastError { get; init; }

    /// <summary>Optional toast hook: (message, kind). Defaults to <see cref="ToastManager.Show"/>.</summary>
    public Action<string, string>? ShowToast { get; init; }

    /// <summary>Optional UI-thread marshaling hook used by <see cref="AwNtfsServiceActions"/>.</summary>
    public Action<Action>? DispatchToUi { get; init; }
}

/// <summary>
/// Per-owner session controller for Windows NTFS search service management controls and the
/// once-per-session enable prompt (<see cref="MaybePromptEnableAsync"/>).
/// Mirrors legacy <c>Views/SettingsView.SearchAndSizes.cs</c> with a single action gate,
/// post-await owner/backend rechecks, and strict owner unmount cancellation so stale UI
/// callbacks never fire after the owning Settings view closes.
/// </summary>
public sealed class AwNtfsServiceActionsController : IDisposable
{
    private readonly IServiceProvider _services;
    private readonly AwNtfsServiceActionHooks _hooks;
    private readonly object _gate = new();
    private readonly List<Task> _inFlightTasks = [];
    private readonly CancellationTokenSource _lifetimeCts = new();

    private Func<bool, Task>? _onRefreshBackend;
    private ActiveSearchBackendInfo? _backendInfo;
    private NtfsServiceActionOutcome? _lastOutcome;
    private long _backendVersion;
    private long _ownerGeneration;
    private bool _busy;
    private bool _promptedInSession;
    private bool _disposed;

    public event Action? StateChanged;

    public AwNtfsServiceActionsController(
        IServiceProvider services,
        Func<bool, Task>? onRefreshBackend = null,
        AwNtfsServiceActionHooks? hooks = null,
        ActiveSearchBackendInfo? initialBackendInfo = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _onRefreshBackend = onRefreshBackend;
        _hooks = hooks ?? new AwNtfsServiceActionHooks();
        _backendInfo = initialBackendInfo;
    }

    internal Action<Action>? DispatchToUi => _hooks.DispatchToUi;

    public bool IsWindowsPlatform => _hooks.IsWindows?.Invoke() ?? OperatingSystem.IsWindows();

    public bool IsBusy
    {
        get
        {
            lock (_gate) return _busy;
        }
    }

    public bool IsDisposed
    {
        get
        {
            lock (_gate) return _disposed;
        }
    }

    public bool HasPromptedInSession
    {
        get
        {
            lock (_gate) return _promptedInSession;
        }
    }

    public ActiveSearchBackendInfo? BackendInfo
    {
        get
        {
            lock (_gate) return _backendInfo;
        }
    }

    public NtfsServiceActionOutcome? LastActionOutcome
    {
        get
        {
            lock (_gate) return _lastOutcome;
        }
    }

    public void UpdateBackendInfo(ActiveSearchBackendInfo? backendInfo)
    {
        long ownerGen;
        bool changed;
        lock (_gate)
        {
            if (_disposed || Equals(_backendInfo, backendInfo))
                return;
            _backendInfo = backendInfo;
            _backendVersion++;
            ownerGen = _ownerGeneration;
            changed = true;
        }

        if (changed)
            NotifyStateChangedIfAlive(ownerGen);
    }

    internal bool SyncBackendInfoSilent(ActiveSearchBackendInfo? backendInfo)
    {
        lock (_gate)
        {
            if (_disposed || Equals(_backendInfo, backendInfo))
                return false;
            _backendInfo = backendInfo;
            _backendVersion++;
            return true;
        }
    }

    public void SetRefreshBackendCallback(Func<bool, Task>? onRefreshBackend)
    {
        lock (_gate)
        {
            if (_disposed) return;
            _onRefreshBackend = onRefreshBackend;
        }
    }

    public Task TriggerRefreshBackendAsync()
    {
        Func<bool, Task>? refresh;
        long ownerGen;
        lock (_gate)
        {
            if (_disposed || _busy || !IsWindowsPlatform)
                return Task.CompletedTask;
            refresh = _onRefreshBackend;
            ownerGen = _ownerGeneration;
        }

        if (refresh == null)
            return Task.CompletedTask;

        var task = InvokeRefreshCallbackSafelyAsync(refresh, ownerGen);
        TrackTask(task);
        return task;
    }

    public Task<bool> TriggerInstallAsync(CancellationToken ct = default)
    {
        var task = RunButtonActionCoreAsync(
            NtfsServiceActionKind.Install,
            requireConfirmation: true,
            isValidState: static state => state == NtfsServiceState.DirectAdmin,
            confirmTitleKey: "search.ntfs.prompt_install_title",
            confirmMessageKey: "search.ntfs.prompt_install_message",
            confirmAcceptKey: "search.ntfs.install_service",
            failKey: "search.ntfs.install_failed",
            ct);
        TrackTask(task);
        return task;
    }

    public Task<bool> TriggerStartAsync(CancellationToken ct = default)
    {
        var task = RunButtonActionCoreAsync(
            NtfsServiceActionKind.Start,
            requireConfirmation: false,
            isValidState: static state => state == NtfsServiceState.Stopped,
            confirmTitleKey: null,
            confirmMessageKey: null,
            confirmAcceptKey: null,
            failKey: "search.ntfs.start_failed",
            ct);
        TrackTask(task);
        return task;
    }

    public Task<bool> TriggerStopAsync(CancellationToken ct = default)
    {
        var task = RunButtonActionCoreAsync(
            NtfsServiceActionKind.Stop,
            requireConfirmation: false,
            isValidState: static state => state == NtfsServiceState.Running,
            confirmTitleKey: null,
            confirmMessageKey: null,
            confirmAcceptKey: null,
            failKey: "search.ntfs.stop_failed",
            ct);
        TrackTask(task);
        return task;
    }

    public Task<bool> TriggerUninstallAsync(CancellationToken ct = default)
    {
        var task = RunButtonActionCoreAsync(
            NtfsServiceActionKind.Uninstall,
            requireConfirmation: true,
            isValidState: static state => state is NtfsServiceState.Running or NtfsServiceState.Stopped,
            confirmTitleKey: "search.ntfs.prompt_uninstall_title",
            confirmMessageKey: "search.ntfs.prompt_uninstall_message",
            confirmAcceptKey: "search.ntfs.uninstall_service",
            failKey: "search.ntfs.uninstall_failed",
            ct);
        TrackTask(task);
        return task;
    }

    /// <summary>
    /// Prompts once per owner session when Windows search indexing is enabled or manually triggered
    /// with nonempty configured roots while falling back to SQLite and NTFS service is NotInstalled
    /// or Stopped. Never call on empty custom roots or during render.
    /// </summary>
    public Task<bool> MaybePromptEnableAsync(
        IReadOnlyList<string>? configuredRoots,
        CancellationToken ct = default)
    {
        var task = MaybePromptEnableCoreAsync(configuredRoots, ct);
        TrackTask(task);
        return task;
    }

    public async Task WaitPendingOperationsAsync()
    {
        while (true)
        {
            Task[] snapshot;
            lock (_gate)
            {
                if (_inFlightTasks.Count == 0)
                    return;
                snapshot = [.. _inFlightTasks];
            }

            try { await Task.WhenAll(snapshot).ConfigureAwait(false); }
            catch { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _ownerGeneration++;
            _onRefreshBackend = null;
        }
        try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { }
        StateChanged = null;
    }

    internal string Loc(string key, params object?[] args)
    {
        var loc = _services.GetService<ILocalizationService>();
        if (loc != null)
            return args.Length == 0 ? loc[key] : loc.Get(key, args);
        return LocalizationText.Get(key, args);
    }

    private async Task<bool> RunButtonActionCoreAsync(
        NtfsServiceActionKind actionKind,
        bool requireConfirmation,
        Func<NtfsServiceState, bool> isValidState,
        string? confirmTitleKey,
        string? confirmMessageKey,
        string? confirmAcceptKey,
        string failKey,
        CancellationToken ct)
    {
        if (!IsWindowsPlatform || ct.IsCancellationRequested)
            return false;

        if (!HasServiceExecutor(out _))
            return false;

        long ownerGen;
        long capturedBackendVersion;
        lock (_gate)
        {
            if (_disposed || _busy)
                return false;
            var state = _backendInfo?.NtfsState ?? NtfsServiceState.NotSupported;
            if (!isValidState(state))
                return false;
            _busy = true;
            ownerGen = _ownerGeneration;
            capturedBackendVersion = _backendVersion;
        }

        NotifyStateChangedIfAlive(ownerGen);

        var statusProvider = ResolveStatusProvider();
        var beforeAwaitProviderCurrent = statusProvider?.Current;
        var serviceActionInvoked = false;
        using var actionCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        var actionToken = actionCts.Token;

        try
        {
            if (requireConfirmation)
            {
                var accepted = await ConfirmAsync(
                    Loc(confirmTitleKey!),
                    Loc(confirmMessageKey!),
                    Loc(confirmAcceptKey!),
                    Loc("settings.cancel"),
                    actionToken).ConfigureAwait(false);

                if (!accepted || actionToken.IsCancellationRequested || !IsOwnerAlive(ownerGen))
                    return false;

                if (!IsStateStillValidAfterAwait(isValidState, capturedBackendVersion, statusProvider, beforeAwaitProviderCurrent))
                    return false;
            }

            if (actionToken.IsCancellationRequested || !IsOwnerAlive(ownerGen))
                return false;

            if (!HasServiceExecutor(out var ntfs))
                return false;

            serviceActionInvoked = true;
            return await ExecuteAndReportAsync(actionKind, ntfs, failKey, ownerGen, actionToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (serviceActionInvoked)
                RecordAndShowFailureIfAlive(actionKind, failKey, ex.Message, ownerGen);
            return false;
        }
        finally
        {
            await FinishActionGateAsync(ownerGen, refreshBackend: serviceActionInvoked, statusProvider).ConfigureAwait(false);
        }
    }

    private async Task<bool> MaybePromptEnableCoreAsync(
        IReadOnlyList<string>? configuredRoots,
        CancellationToken ct)
    {
        if (!IsWindowsPlatform || ct.IsCancellationRequested || !HasAnyNonEmptyRoot(configuredRoots))
            return false;

        var statusProvider = ResolveStatusProvider();
        if (_hooks.ResolveBackendAsync == null && statusProvider == null)
            return false;

        if (!HasServiceExecutor(out _))
            return false;

        long ownerGen;
        lock (_gate)
        {
            if (_disposed || _busy || _promptedInSession)
                return false;
            _busy = true;
            ownerGen = _ownerGeneration;
        }

        NotifyStateChangedIfAlive(ownerGen);

        var serviceActionInvoked = false;
        var executedActionKind = NtfsServiceActionKind.Install;
        var executedFailKey = "search.ntfs.install_failed";
        using var actionCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        var actionToken = actionCts.Token;
        try
        {
            ActiveSearchBackendInfo? probedInfo;
            try
            {
                probedInfo = _hooks.ResolveBackendAsync != null
                    ? await _hooks.ResolveBackendAsync(true, actionToken).ConfigureAwait(false)
                    : await Task.Run(() => statusProvider!.Resolve(forceRefresh: true), actionToken).ConfigureAwait(false);
            }
            catch
            {
                return false;
            }

            if (actionToken.IsCancellationRequested || !IsOwnerAlive(ownerGen))
                return false;

            if (probedInfo == null || probedInfo.Kind != SearchBackendKind.BuiltInSqlite)
                return false;

            if (probedInfo.NtfsState is not (NtfsServiceState.NotInstalled or NtfsServiceState.Stopped))
                return false;

            long capturedBackendVersion;
            lock (_gate)
            {
                if (_disposed || _ownerGeneration != ownerGen || _promptedInSession)
                    return false;
                _promptedInSession = true;
                capturedBackendVersion = _backendVersion;
            }

            var beforeConfirmProviderCurrent = statusProvider?.Current;
            var isStopped = probedInfo.NtfsState == NtfsServiceState.Stopped;
            var title = Loc(isStopped ? "search.ntfs.prompt_start_title" : "search.ntfs.prompt_install_title");
            var message = Loc(isStopped ? "search.ntfs.prompt_start_message" : "search.ntfs.prompt_install_message");
            var confirmText = Loc(isStopped ? "search.ntfs.enable_service" : "search.ntfs.install_service");
            var cancelText = Loc("search.ntfs.prompt_use_sqlite");

            var accepted = await ConfirmAsync(title, message, confirmText, cancelText, actionToken).ConfigureAwait(false);
            if (!accepted || actionToken.IsCancellationRequested || !IsOwnerAlive(ownerGen))
                return false;

            if (!IsCapturedBackendStillValidForPrompt(probedInfo, capturedBackendVersion, statusProvider, beforeConfirmProviderCurrent))
                return false;

            if (!HasServiceExecutor(out var ntfs))
                return false;

            executedActionKind = isStopped ? NtfsServiceActionKind.Start : NtfsServiceActionKind.Install;
            executedFailKey = isStopped ? "search.ntfs.start_failed" : "search.ntfs.install_failed";

            serviceActionInvoked = true;
            return await ExecuteAndReportAsync(executedActionKind, ntfs, executedFailKey, ownerGen, actionToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            if (serviceActionInvoked)
                RecordAndShowFailureIfAlive(executedActionKind, executedFailKey, ex.Message, ownerGen);
            return false;
        }
        finally
        {
            await FinishActionGateAsync(ownerGen, refreshBackend: serviceActionInvoked, statusProvider).ConfigureAwait(false);
        }
    }

    private async Task<bool> ExecuteAndReportAsync(
        NtfsServiceActionKind actionKind,
        INtfsIndexProvider? ntfs,
        string failKey,
        long ownerGen,
        CancellationToken ct)
    {
        bool ok;
        try
        {
            ok = await ExecuteServiceActionAsync(actionKind, ntfs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            RecordAndShowFailureIfAlive(actionKind, failKey, ex.Message, ownerGen);
            return false;
        }

        if (ok)
        {
            lock (_gate)
                _lastOutcome = new NtfsServiceActionOutcome(actionKind, Succeeded: true, ErrorMessage: null);
            return true;
        }

        var detail = ResolveLastError(ntfs);
        RecordAndShowFailureIfAlive(actionKind, failKey, detail, ownerGen);
        return false;
    }

    private void RecordAndShowFailureIfAlive(
        NtfsServiceActionKind actionKind,
        string failKey,
        string? detail,
        long ownerGen)
    {
        var formatted = Loc(failKey, detail ?? string.Empty);
        lock (_gate)
            _lastOutcome = new NtfsServiceActionOutcome(actionKind, Succeeded: false, ErrorMessage: formatted);

        if (IsOwnerAlive(ownerGen))
            ShowToast(formatted, "error");
    }

    private async Task FinishActionGateAsync(
        long ownerGen,
        bool refreshBackend,
        ISearchBackendStatusProvider? statusProvider)
    {
        Func<bool, Task>? refreshCallback = null;
        bool alive;
        lock (_gate)
        {
            _busy = false;
            alive = !_disposed && _ownerGeneration == ownerGen;
            if (alive && refreshBackend)
                refreshCallback = _onRefreshBackend;
        }

        if (refreshBackend)
        {
            try { statusProvider?.RefreshProbe(); }
            catch { }
        }

        if (!alive)
            return;

        if (refreshCallback != null)
            await InvokeRefreshCallbackSafelyAsync(refreshCallback, ownerGen).ConfigureAwait(false);

        NotifyStateChangedIfAlive(ownerGen);
    }

    private async Task InvokeRefreshCallbackSafelyAsync(Func<bool, Task> refreshCallback, long ownerGen)
    {
        if (!IsOwnerAlive(ownerGen))
            return;
        try
        {
            var task = refreshCallback(true);
            if (task != null)
                await task.ConfigureAwait(false);
        }
        catch { }
    }

    private Task<bool> ExecuteServiceActionAsync(
        NtfsServiceActionKind actionKind,
        INtfsIndexProvider? ntfs,
        CancellationToken ct)
    {
        if (_hooks.ExecuteActionAsync != null)
            return _hooks.ExecuteActionAsync(actionKind, ntfs, ct);

        if (ntfs == null)
            return Task.FromResult(false);

        return actionKind switch
        {
            NtfsServiceActionKind.Install => ntfs.InstallServiceWithUacAsync(ct),
            NtfsServiceActionKind.Start => ntfs.StartServiceWithUacAsync(ct),
            NtfsServiceActionKind.Stop => ntfs.StopServiceWithUacAsync(ct),
            NtfsServiceActionKind.Uninstall => ntfs.UninstallServiceWithUacAsync(ct),
            _ => Task.FromResult(false)
        };
    }

    private Task<bool> ConfirmAsync(
        string title,
        string message,
        string confirmLabel,
        string? cancelLabel,
        CancellationToken ct)
    {
        if (_hooks.ConfirmAsync != null)
            return _hooks.ConfirmAsync(title, message, confirmLabel, cancelLabel, ct);
        return AwCoreDialogs.ConfirmAsync(title, message, confirmLabel, cancelLabel, ct: ct);
    }

    private bool IsStateStillValidAfterAwait(
        Func<NtfsServiceState, bool> isValidState,
        long capturedBackendVersion,
        ISearchBackendStatusProvider? statusProvider,
        ActiveSearchBackendInfo? beforeAwaitProviderCurrent)
    {
        ActiveSearchBackendInfo? updatedFromProps = null;
        lock (_gate)
        {
            if (_backendVersion != capturedBackendVersion)
                updatedFromProps = _backendInfo;
        }

        if (updatedFromProps != null && !isValidState(updatedFromProps.NtfsState))
            return false;

        if (statusProvider != null)
        {
            var afterAwaitProviderCurrent = statusProvider.Current;
            if (!Equals(afterAwaitProviderCurrent, beforeAwaitProviderCurrent)
                && afterAwaitProviderCurrent != null
                && !isValidState(afterAwaitProviderCurrent.NtfsState))
            {
                return false;
            }
        }

        return true;
    }

    private bool IsCapturedBackendStillValidForPrompt(
        ActiveSearchBackendInfo captured,
        long capturedBackendVersion,
        ISearchBackendStatusProvider? statusProvider,
        ActiveSearchBackendInfo? beforeConfirmProviderCurrent)
    {
        ActiveSearchBackendInfo? updatedFromProps = null;
        lock (_gate)
        {
            if (_backendVersion != capturedBackendVersion)
                updatedFromProps = _backendInfo;
        }

        if (updatedFromProps != null && !MatchesPromptTarget(updatedFromProps, captured))
            return false;

        if (statusProvider != null)
        {
            var afterConfirmProviderCurrent = statusProvider.Current;
            if (afterConfirmProviderCurrent != null)
            {
                var providerChangedDuringConfirm = !Equals(afterConfirmProviderCurrent, beforeConfirmProviderCurrent);
                var providerMatchedCapturedBeforeConfirm = Equals(beforeConfirmProviderCurrent, captured);
                if ((providerChangedDuringConfirm || providerMatchedCapturedBeforeConfirm)
                    && !MatchesPromptTarget(afterConfirmProviderCurrent, captured))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool MatchesPromptTarget(ActiveSearchBackendInfo candidate, ActiveSearchBackendInfo expected)
        => candidate.Kind == SearchBackendKind.BuiltInSqlite
           && candidate.Kind == expected.Kind
           && candidate.NtfsState == expected.NtfsState;

    private bool IsOwnerAlive(long expectedGeneration)
    {
        lock (_gate)
            return !_disposed && _ownerGeneration == expectedGeneration;
    }

    private bool HasServiceExecutor(out INtfsIndexProvider? ntfs)
    {
        ntfs = ResolveNtfsProvider();
        return _hooks.ExecuteActionAsync != null || ntfs != null;
    }

    private ISearchBackendStatusProvider? ResolveStatusProvider()
        => _hooks.GetStatusProvider != null
            ? _hooks.GetStatusProvider()
            : _services.GetService<ISearchBackendStatusProvider>();

    private INtfsIndexProvider? ResolveNtfsProvider()
        => _hooks.GetNtfsProvider != null
            ? _hooks.GetNtfsProvider()
            : _services.GetService<INtfsIndexProvider>();

    private string ResolveLastError(INtfsIndexProvider? ntfs)
    {
        if (_hooks.GetLastError != null)
            return _hooks.GetLastError() ?? string.Empty;
        return ntfs?.LastError ?? ResolveNtfsProvider()?.LastError ?? string.Empty;
    }

    private void ShowToast(string message, string kind)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (_hooks.ShowToast != null)
            _hooks.ShowToast(message, kind);
        else
            ToastManager.Show(message, kind);
    }

    private static bool HasAnyNonEmptyRoot(IReadOnlyList<string>? configuredRoots)
    {
        if (configuredRoots == null || configuredRoots.Count == 0)
            return false;
        for (var i = 0; i < configuredRoots.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(configuredRoots[i]))
                return true;
        }
        return false;
    }

    private void NotifyStateChangedIfAlive(long expectedGeneration)
    {
        Action? handler;
        lock (_gate)
        {
            if (_disposed || _ownerGeneration != expectedGeneration)
                return;
            handler = StateChanged;
        }

        if (handler == null)
            return;

        try { handler(); }
        catch { }
    }

    private void TrackTask(Task task)
    {
        if (task.IsCompleted)
            return;

        lock (_gate)
            _inFlightTasks.Add(task);

        _ = task.ContinueWith(
            static (t, state) =>
            {
                var self = (AwNtfsServiceActionsController)state!;
                lock (self._gate)
                    self._inFlightTasks.Remove(t);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}

/// <summary>
/// Standalone AwAUI component rendering the Windows NTFS search service action buttons
/// (Install when DirectAdmin, Start when Stopped, Stop when Running, Uninstall when Running/Stopped,
/// and Refresh Backend on Windows) matching <c>Views/SettingsView.axaml</c> and
/// <c>Views/SettingsView.SearchAndSizes.cs</c>.
/// </summary>
public sealed class AwNtfsServiceActions : global::AwAUI.UI.Component
{
    private readonly IServiceProvider? _services;
    private readonly AwNtfsServiceActionsController _controller;
    private readonly bool _ownsController;
    private readonly ActiveSearchBackendInfo? _initialBackendInfo;
    private readonly bool _hasExplicitBackendInfo;
    private readonly Func<bool, Task>? _initialRefreshCallback;
    private readonly Action _stateChangedHandler;

    private ActiveSearchBackendInfo? _renderedBackendInfo;
    private bool _renderedIsWindows;
    private bool _renderedIsBusy;
    private bool _subscribed;
    private bool _unmounted;
    private bool _syncedInitialBackendInfo;

    /// <summary>
    /// Creates a self-contained component with its own <see cref="AwNtfsServiceActionsController"/>.
    /// Disposes its controller automatically when unmounted.
    /// </summary>
    public AwNtfsServiceActions(
        IServiceProvider services,
        ActiveSearchBackendInfo? backendInfo,
        Func<bool, Task>? onRefreshBackend,
        AwNtfsServiceActionHooks? hooks = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _initialBackendInfo = backendInfo;
        _hasExplicitBackendInfo = true;
        _initialRefreshCallback = onRefreshBackend;
        _ownsController = true;
        _controller = new AwNtfsServiceActionsController(services, onRefreshBackend, hooks, backendInfo);
        _syncedInitialBackendInfo = true;
        _stateChangedHandler = HandleControllerStateChanged;
    }

    /// <summary>
    /// Creates a component bound to an owner-managed <see cref="AwNtfsServiceActionsController"/>
    /// (recommended for <see cref="AwSettingsView"/> so toggle/manual-index handlers share the same
    /// action gate, session prompt flag, and unmount lifetime).
    /// </summary>
    public AwNtfsServiceActions(
        AwNtfsServiceActionsController controller,
        ActiveSearchBackendInfo? backendInfo = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _ownsController = false;
        _initialBackendInfo = backendInfo;
        _hasExplicitBackendInfo = backendInfo != null;
        _stateChangedHandler = HandleControllerStateChanged;
    }

    public AwNtfsServiceActionsController Controller => _controller;

    public bool IsBusy => _controller.IsBusy;

    public ActiveSearchBackendInfo? BackendInfo => _controller.BackendInfo;

    public NtfsServiceActionOutcome? LastActionOutcome => _controller.LastActionOutcome;

    public void UpdateBackendInfo(ActiveSearchBackendInfo? backendInfo)
        => _controller.UpdateBackendInfo(backendInfo);

    public Task<bool> MaybePromptEnableAsync(
        IReadOnlyList<string>? configuredRoots,
        CancellationToken ct = default)
        => _controller.MaybePromptEnableAsync(configuredRoots, ct);

    public Task WaitPendingOperationsAsync()
        => _controller.WaitPendingOperationsAsync();

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not AwNtfsServiceActions other)
            return false;
        if (!_ownsController && !other._ownsController)
            return ReferenceEquals(_controller, other._controller);
        if (_ownsController && other._ownsController)
            return ReferenceEquals(_services, other._services);
        return false;
    }

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not AwNtfsServiceActions other)
            return false;
        if (!CanAdoptProps(other))
            return false;
        var nextInfo = other._hasExplicitBackendInfo ? other._initialBackendInfo : _controller.BackendInfo;
        return Equals(_renderedBackendInfo, nextInfo)
               && _renderedIsWindows == _controller.IsWindowsPlatform
               && _renderedIsBusy == _controller.IsBusy;
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not AwNtfsServiceActions other)
            return;

        if (_ownsController)
        {
            _controller.SetRefreshBackendCallback(other._initialRefreshCallback);
            other._controller.Dispose();
        }

        var changed = other._hasExplicitBackendInfo
            && _controller.SyncBackendInfoSilent(other._initialBackendInfo);
        if (changed && IsMounted)
            Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        _unmounted = false;
        if (_hasExplicitBackendInfo && !_syncedInitialBackendInfo)
        {
            _syncedInitialBackendInfo = true;
            _controller.SyncBackendInfoSilent(_initialBackendInfo);
        }
        if (!_subscribed)
        {
            _controller.StateChanged += _stateChangedHandler;
            _subscribed = true;
        }
    }

    protected override void OnUnmount()
    {
        _unmounted = true;
        if (_subscribed)
        {
            _controller.StateChanged -= _stateChangedHandler;
            _subscribed = false;
        }

        if (_ownsController)
            _controller.Dispose();

        base.OnUnmount();
    }

    protected override Node Build()
    {
        if (_hasExplicitBackendInfo && !_syncedInitialBackendInfo)
        {
            _syncedInitialBackendInfo = true;
            _controller.SyncBackendInfoSilent(_initialBackendInfo);
        }

        var isWindows = _controller.IsWindowsPlatform;
        var backendInfo = _controller.BackendInfo;
        var ntfsState = backendInfo?.NtfsState ?? NtfsServiceState.NotSupported;
        var isBusy = _controller.IsBusy;

        _renderedIsWindows = isWindows;
        _renderedBackendInfo = backendInfo;
        _renderedIsBusy = isBusy;

        var container = new Div();
        container.Attributes["data-role"] = "ntfs-service-actions";
        container.Attributes["data-ntfs-state"] = ntfsState.ToString();
        container.Attributes["data-busy"] = isBusy ? "true" : "false";

        if (!isWindows)
        {
            container.Style = "display:none;";
            container.Attributes["data-visible"] = "false";
            return container;
        }

        container.Style = "display:flex;flex-direction:row;align-items:center;gap:6px;flex-shrink:0;";
        container.Attributes["data-visible"] = "true";

        var enabled = !isBusy;

        if (ntfsState == NtfsServiceState.DirectAdmin)
        {
            container.Children.Add(BuildActionButton(
                role: "ntfs-install-service-btn",
                label: _controller.Loc("search.ntfs.install_service"),
                variant: "secondary",
                enabled: enabled,
                onClick: () => _ = _controller.TriggerInstallAsync()));
        }

        if (ntfsState == NtfsServiceState.Stopped)
        {
            container.Children.Add(BuildActionButton(
                role: "ntfs-start-service-btn",
                label: _controller.Loc("search.ntfs.enable_service"),
                variant: "secondary",
                enabled: enabled,
                onClick: () => _ = _controller.TriggerStartAsync()));
        }

        if (ntfsState == NtfsServiceState.Running)
        {
            container.Children.Add(BuildActionButton(
                role: "ntfs-stop-service-btn",
                label: _controller.Loc("search.ntfs.disable_service"),
                variant: "secondary",
                enabled: enabled,
                onClick: () => _ = _controller.TriggerStopAsync()));
        }

        if (ntfsState is NtfsServiceState.Running or NtfsServiceState.Stopped)
        {
            container.Children.Add(BuildActionButton(
                role: "ntfs-uninstall-service-btn",
                label: _controller.Loc("search.ntfs.uninstall_service"),
                variant: "ghost",
                enabled: enabled,
                onClick: () => _ = _controller.TriggerUninstallAsync()));
        }

        container.Children.Add(BuildActionButton(
            role: "search-backend-refresh-btn",
            label: _controller.Loc("search.backend.refresh"),
            variant: "ghost",
            enabled: enabled,
            onClick: () => _ = _controller.TriggerRefreshBackendAsync()));

        return container;
    }

    internal Div BuildForTest() => (Div)Build();

    internal void SimulateUnmountForTest() => OnUnmount();

    private static Div BuildActionButton(
        string role,
        string label,
        string variant,
        bool enabled,
        Action onClick)
    {
        var btn = GlobalControls.Button(
            label,
            onClick,
            variant,
            compact: true,
            enabled: enabled);
        btn.Attributes["data-role"] = role;
        btn.Attributes["data-enabled"] = enabled ? "true" : "false";
        btn.Attributes["aria-disabled"] = enabled ? "false" : "true";
        btn.Attributes["aria-label"] = label;
        return btn;
    }

    private void HandleControllerStateChanged()
    {
        if (_unmounted || !IsMounted)
            return;

        var dispatch = _controller.DispatchToUi;
        if (dispatch != null)
        {
            dispatch(() =>
            {
                if (!_unmounted && IsMounted)
                    Invalidate();
            });
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!_unmounted && IsMounted)
                Invalidate();
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_unmounted && IsMounted)
                Invalidate();
        });
    }
}
