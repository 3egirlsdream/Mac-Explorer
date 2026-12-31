using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class NtfsServiceActionsParityTests
{
    private static ActiveSearchBackendInfo MakeInfo(
        SearchBackendKind kind,
        NtfsServiceState ntfsState,
        bool isFallback = false)
        => new(
            Kind: kind,
            Version: null,
            Detail: null,
            IsFallback: isFallback,
            FallbackReason: null,
            NtfsState: ntfsState,
            EverythingSupportsFolderSizes: false);

    private sealed class FakeServiceProvider : IServiceProvider
    {
        private readonly Dictionary<Type, object> _map = [];

        public FakeServiceProvider Add<T>(T instance) where T : notnull
        {
            _map[typeof(T)] = instance;
            return this;
        }

        public object? GetService(Type serviceType)
            => _map.TryGetValue(serviceType, out var value) ? value : null;
    }

    private sealed class FakeSearchBackendStatusProvider : ISearchBackendStatusProvider
    {
        public ActiveSearchBackendInfo Current { get; set; }
        public Func<bool, ActiveSearchBackendInfo>? OnResolve { get; set; }
        public int ResolveCallCount { get; private set; }
        public int RefreshProbeCallCount { get; private set; }

        public event Action? Changed;

        public FakeSearchBackendStatusProvider(ActiveSearchBackendInfo initial)
        {
            Current = initial;
        }

        public ActiveSearchBackendInfo Resolve(string? scopeRoot = null, bool needsContentSearch = false, bool forceRefresh = false)
        {
            ResolveCallCount++;
            if (OnResolve != null)
                Current = OnResolve(forceRefresh);
            return Current;
        }

        public void RefreshProbe()
        {
            RefreshProbeCallCount++;
            Changed?.Invoke();
        }
    }

    private sealed class FakeNtfsIndexProvider : INtfsIndexProvider
    {
        public NtfsServiceState State { get; set; } = NtfsServiceState.NotInstalled;
        public string? LastError { get; set; }
        public List<NtfsServiceActionKind> Calls { get; } = [];

        public Func<CancellationToken, Task<bool>>? OnInstall { get; set; }
        public Func<CancellationToken, Task<bool>>? OnStart { get; set; }
        public Func<CancellationToken, Task<bool>>? OnStop { get; set; }
        public Func<CancellationToken, Task<bool>>? OnUninstall { get; set; }

        public event Action? StateChanged;
        public event Action<IReadOnlyList<string>>? DirectoriesChanged;

        public NtfsServiceState GetServiceState(bool forceRefresh = false) => State;
        public bool SupportsVolume(string path) => false;
        public bool HasReadyIndex(string path) => false;

        public Task<IReadOnlyList<SearchEntry>?> QueryAsync(
            string scopeRoot,
            SearchQuery query,
            SearchOptions options,
            int limit,
            CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SearchEntry>?>(null);

        public Task<bool> EnsureVolumeReadyAsync(string path, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<bool> InstallServiceWithUacAsync(CancellationToken ct = default)
        {
            Calls.Add(NtfsServiceActionKind.Install);
            return OnInstall?.Invoke(ct) ?? Task.FromResult(true);
        }

        public Task<bool> StartServiceWithUacAsync(CancellationToken ct = default)
        {
            Calls.Add(NtfsServiceActionKind.Start);
            return OnStart?.Invoke(ct) ?? Task.FromResult(true);
        }

        public Task<bool> StopServiceWithUacAsync(CancellationToken ct = default)
        {
            Calls.Add(NtfsServiceActionKind.Stop);
            return OnStop?.Invoke(ct) ?? Task.FromResult(true);
        }

        public Task<bool> UninstallServiceWithUacAsync(CancellationToken ct = default)
        {
            Calls.Add(NtfsServiceActionKind.Uninstall);
            return OnUninstall?.Invoke(ct) ?? Task.FromResult(true);
        }

        public void RaiseDummyEventsForTest()
        {
            StateChanged?.Invoke();
            DirectoriesChanged?.Invoke([]);
        }
    }

    private sealed record ConfirmInvocation(
        string Title,
        string Message,
        string ConfirmLabel,
        string? CancelLabel);

    private static List<Div> GetRenderedButtons(Div root)
        => root.Children.OfType<Div>().ToList();

    private static Div FindButton(Div root, string role)
        => Assert.Single(GetRenderedButtons(root), b => string.Equals(b.Attributes["data-role"], role, StringComparison.Ordinal));

    private static void ClickButton(Div button)
    {
        Assert.NotNull(button.OnClick);
        button.OnClick!(null!);
    }

    [Theory]
    [InlineData(NtfsServiceState.NotSupported)]
    [InlineData(NtfsServiceState.NotInstalled)]
    [InlineData(NtfsServiceState.DirectAdmin)]
    [InlineData(NtfsServiceState.Stopped)]
    [InlineData(NtfsServiceState.Running)]
    [InlineData(NtfsServiceState.AccessError)]
    public async Task NonWindows_RendersHiddenEmptyContainer_AndMakesNoServiceOrPromptCalls(NtfsServiceState state)
    {
        var info = MakeInfo(SearchBackendKind.BuiltInSqlite, state);
        var ntfs = new FakeNtfsIndexProvider { State = state };
        var status = new FakeSearchBackendStatusProvider(info);
        var services = new FakeServiceProvider().Add<INtfsIndexProvider>(ntfs).Add<ISearchBackendStatusProvider>(status);
        var refreshCalls = 0;
        var confirmCalls = 0;

        var view = new AwNtfsServiceActions(
            services,
            info,
            onRefreshBackend: _ => { refreshCalls++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => false,
                ConfirmAsync = (_, _, _, _, _) => { confirmCalls++; return Task.FromResult(true); },
                ShowToast = (_, _) => { }
            });

        var root = view.BuildForTest();

        Assert.Equal("false", root.Attributes["data-visible"]);
        Assert.Contains("display:none", root.Style.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(GetRenderedButtons(root));

        var prompted = await view.MaybePromptEnableAsync(["C:\\Projects"]);
        Assert.False(prompted);
        Assert.False(view.Controller.HasPromptedInSession);
        Assert.Empty(ntfs.Calls);
        Assert.Equal(0, status.ResolveCallCount);
        Assert.Equal(0, status.RefreshProbeCallCount);
        Assert.Equal(0, refreshCalls);
        Assert.Equal(0, confirmCalls);
    }

    [Fact]
    public void Windows_ButtonVisibilityAndVariants_MatchOriginalSettingsViewStates()
    {
        var services = new FakeServiceProvider();
        var hooks = new AwNtfsServiceActionHooks
        {
            IsWindows = () => true,
            ShowToast = (_, _) => { }
        };

        var controller = new AwNtfsServiceActionsController(services, _ => Task.CompletedTask, hooks);
        var view = new AwNtfsServiceActions(controller);

        // DirectAdmin => Install (secondary) + Refresh (ghost)
        controller.UpdateBackendInfo(MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.DirectAdmin));
        var adminRoot = view.BuildForTest();
        var adminBtns = GetRenderedButtons(adminRoot);
        Assert.Equal(
            new string?[] { "ntfs-install-service-btn", "search-backend-refresh-btn" },
            adminBtns.Select(b => b.Attributes["data-role"]).ToArray());
        Assert.Equal(LocalizationText.Get("search.ntfs.install_service"), adminBtns[0].Attributes["aria-label"]);
        Assert.Contains("secondary", adminBtns[0].Class.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(LocalizationText.Get("search.backend.refresh"), adminBtns[1].Attributes["aria-label"]);
        Assert.Contains("ghost", adminBtns[1].Class.Text ?? string.Empty, StringComparison.Ordinal);

        // Stopped => Start (secondary) + Uninstall (ghost) + Refresh (ghost)
        controller.UpdateBackendInfo(MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.Stopped, isFallback: true));
        var stoppedBtns = GetRenderedButtons(view.BuildForTest());
        Assert.Equal(
            new string?[] { "ntfs-start-service-btn", "ntfs-uninstall-service-btn", "search-backend-refresh-btn" },
            stoppedBtns.Select(b => b.Attributes["data-role"]).ToArray());
        Assert.Equal(LocalizationText.Get("search.ntfs.enable_service"), stoppedBtns[0].Attributes["aria-label"]);
        Assert.Contains("secondary", stoppedBtns[0].Class.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(LocalizationText.Get("search.ntfs.uninstall_service"), stoppedBtns[1].Attributes["aria-label"]);
        Assert.Contains("ghost", stoppedBtns[1].Class.Text ?? string.Empty, StringComparison.Ordinal);

        // Running => Stop (secondary) + Uninstall (ghost) + Refresh (ghost)
        controller.UpdateBackendInfo(MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.Running));
        var runningBtns = GetRenderedButtons(view.BuildForTest());
        Assert.Equal(
            new string?[] { "ntfs-stop-service-btn", "ntfs-uninstall-service-btn", "search-backend-refresh-btn" },
            runningBtns.Select(b => b.Attributes["data-role"]).ToArray());
        Assert.Equal(LocalizationText.Get("search.ntfs.disable_service"), runningBtns[0].Attributes["aria-label"]);
        Assert.Contains("secondary", runningBtns[0].Class.Text ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(LocalizationText.Get("search.ntfs.uninstall_service"), runningBtns[1].Attributes["aria-label"]);
        Assert.Contains("ghost", runningBtns[1].Class.Text ?? string.Empty, StringComparison.Ordinal);

        // NotInstalled / AccessError / NotSupported => Refresh only
        foreach (var state in new[] { NtfsServiceState.NotInstalled, NtfsServiceState.AccessError, NtfsServiceState.NotSupported })
        {
            controller.UpdateBackendInfo(MakeInfo(SearchBackendKind.BuiltInSqlite, state));
            var btns = GetRenderedButtons(view.BuildForTest());
            Assert.Equal(
                new string?[] { "search-backend-refresh-btn" },
                btns.Select(b => b.Attributes["data-role"]).ToArray());
        }
    }

    [Fact]
    public async Task RefreshButtonClick_CallsExplicitRefreshCallbackWithForceTrue()
    {
        var info = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.NotInstalled);
        var services = new FakeServiceProvider();
        var refreshArgs = new List<bool>();

        var view = new AwNtfsServiceActions(
            services,
            info,
            onRefreshBackend: force => { refreshArgs.Add(force); return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ShowToast = (_, _) => { }
            });

        var root = view.BuildForTest();
        ClickButton(FindButton(root, "search-backend-refresh-btn"));
        await view.WaitPendingOperationsAsync();

        Assert.Equal(new[] { true }, refreshArgs.ToArray());
    }

    [Fact]
    public async Task InstallButtonClick_ConfirmAndCancel_RespectsDialogAndRefreshesOnlyOnConfirm()
    {
        var info = MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.DirectAdmin);
        var ntfs = new FakeNtfsIndexProvider { State = NtfsServiceState.DirectAdmin };
        var status = new FakeSearchBackendStatusProvider(info);
        var services = new FakeServiceProvider().Add<INtfsIndexProvider>(ntfs).Add<ISearchBackendStatusProvider>(status);
        var confirms = new List<ConfirmInvocation>();
        var toasts = new List<(string Msg, string Kind)>();
        var refreshCalls = 0;
        var nextConfirmResult = false;

        var view = new AwNtfsServiceActions(
            services,
            info,
            onRefreshBackend: _ => { refreshCalls++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (t, m, c, x, _) =>
                {
                    confirms.Add(new ConfirmInvocation(t, m, c, x));
                    return Task.FromResult(nextConfirmResult);
                },
                ShowToast = (msg, kind) => toasts.Add((msg, kind))
            });

        // 1. Cancel install -> no service call, no probe refresh, no error toast
        ClickButton(FindButton(view.BuildForTest(), "ntfs-install-service-btn"));
        await view.WaitPendingOperationsAsync();

        Assert.Single(confirms);
        Assert.Equal(LocalizationText.Get("search.ntfs.prompt_install_title"), confirms[0].Title);
        Assert.Equal(LocalizationText.Get("search.ntfs.prompt_install_message"), confirms[0].Message);
        Assert.Equal(LocalizationText.Get("search.ntfs.install_service"), confirms[0].ConfirmLabel);
        Assert.Equal(LocalizationText.Get("settings.cancel"), confirms[0].CancelLabel);
        Assert.Empty(ntfs.Calls);
        Assert.Equal(0, status.RefreshProbeCallCount);
        Assert.Equal(0, refreshCalls);
        Assert.Empty(toasts);
        Assert.False(view.IsBusy);

        // 2. Confirm install -> calls InstallServiceWithUacAsync, RefreshProbe, and backend refresh
        nextConfirmResult = true;
        ClickButton(FindButton(view.BuildForTest(), "ntfs-install-service-btn"));
        await view.WaitPendingOperationsAsync();

        Assert.Equal(new[] { NtfsServiceActionKind.Install }, ntfs.Calls.ToArray());
        Assert.Equal(1, status.RefreshProbeCallCount);
        Assert.Equal(1, refreshCalls);
        Assert.Empty(toasts);
        Assert.NotNull(view.LastActionOutcome);
        Assert.Equal(NtfsServiceActionKind.Install, view.LastActionOutcome!.Action);
        Assert.True(view.LastActionOutcome.Succeeded);
        Assert.False(view.IsBusy);
    }

    [Fact]
    public async Task UninstallButtonClick_ConfirmCancelAndFailureToast_WorksForRunningAndStopped()
    {
        var info = MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.Running);
        var ntfs = new FakeNtfsIndexProvider
        {
            State = NtfsServiceState.Running,
            LastError = "Access denied",
            OnUninstall = _ => Task.FromResult(false)
        };
        var status = new FakeSearchBackendStatusProvider(info);
        var services = new FakeServiceProvider().Add<INtfsIndexProvider>(ntfs).Add<ISearchBackendStatusProvider>(status);
        var confirms = new List<ConfirmInvocation>();
        var toasts = new List<(string Msg, string Kind)>();
        var refreshCalls = 0;
        var accept = false;

        var view = new AwNtfsServiceActions(
            services,
            info,
            onRefreshBackend: _ => { refreshCalls++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (t, m, c, x, _) =>
                {
                    confirms.Add(new ConfirmInvocation(t, m, c, x));
                    return Task.FromResult(accept);
                },
                ShowToast = (msg, kind) => toasts.Add((msg, kind))
            });

        // Cancel uninstall
        ClickButton(FindButton(view.BuildForTest(), "ntfs-uninstall-service-btn"));
        await view.WaitPendingOperationsAsync();
        Assert.Single(confirms);
        Assert.Equal(LocalizationText.Get("search.ntfs.prompt_uninstall_title"), confirms[0].Title);
        Assert.Equal(LocalizationText.Get("search.ntfs.uninstall_service"), confirms[0].ConfirmLabel);
        Assert.Empty(ntfs.Calls);

        // Confirm uninstall -> fails with LastError toast & still refreshes probe + backend
        accept = true;
        ClickButton(FindButton(view.BuildForTest(), "ntfs-uninstall-service-btn"));
        await view.WaitPendingOperationsAsync();

        Assert.Equal(new[] { NtfsServiceActionKind.Uninstall }, ntfs.Calls.ToArray());
        Assert.Equal(1, status.RefreshProbeCallCount);
        Assert.Equal(1, refreshCalls);
        Assert.Single(toasts);
        Assert.Equal("error", toasts[0].Kind);
        Assert.Equal(LocalizationText.Get("search.ntfs.uninstall_failed", "Access denied"), toasts[0].Msg);
        Assert.NotNull(view.LastActionOutcome);
        Assert.False(view.LastActionOutcome!.Succeeded);
        Assert.False(view.IsBusy);
    }

    [Fact]
    public async Task StartAndStopButtonClicks_ExecuteDirectlyWithoutConfirmation_AndReportErrors()
    {
        var info = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.Stopped, isFallback: true);
        var ntfs = new FakeNtfsIndexProvider
        {
            State = NtfsServiceState.Stopped,
            LastError = "SCM busy",
            OnStart = _ => Task.FromResult(true),
            OnStop = _ => Task.FromResult(false)
        };
        var status = new FakeSearchBackendStatusProvider(info);
        var services = new FakeServiceProvider().Add<INtfsIndexProvider>(ntfs).Add<ISearchBackendStatusProvider>(status);
        var confirmCalls = 0;
        var toasts = new List<(string Msg, string Kind)>();
        var refreshCalls = 0;

        var view = new AwNtfsServiceActions(
            services,
            info,
            onRefreshBackend: _ => { refreshCalls++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (_, _, _, _, _) => { confirmCalls++; return Task.FromResult(true); },
                ShowToast = (msg, kind) => toasts.Add((msg, kind))
            });

        // Start button -> direct click, no confirm
        ClickButton(FindButton(view.BuildForTest(), "ntfs-start-service-btn"));
        await view.WaitPendingOperationsAsync();

        Assert.Equal(0, confirmCalls);
        Assert.Equal(new[] { NtfsServiceActionKind.Start }, ntfs.Calls.ToArray());
        Assert.Equal(1, status.RefreshProbeCallCount);
        Assert.Equal(1, refreshCalls);
        Assert.Empty(toasts);

        // Transition to Running -> Stop button fails and shows formatted error toast
        var runningInfo = MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.Running);
        status.Current = runningInfo;
        view.UpdateBackendInfo(runningInfo);

        ClickButton(FindButton(view.BuildForTest(), "ntfs-stop-service-btn"));
        await view.WaitPendingOperationsAsync();

        Assert.Equal(0, confirmCalls);
        Assert.Equal(new[] { NtfsServiceActionKind.Start, NtfsServiceActionKind.Stop }, ntfs.Calls.ToArray());
        Assert.Equal(2, status.RefreshProbeCallCount);
        Assert.Equal(2, refreshCalls);
        Assert.Single(toasts);
        Assert.Equal("error", toasts[0].Kind);
        Assert.Equal(LocalizationText.Get("search.ntfs.stop_failed", "SCM busy"), toasts[0].Msg);
    }

    [Fact]
    public async Task SingleActionGate_DisablesButtonsAndBlocksOverlappingRequestsUntilCompletion()
    {
        var info = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.Stopped, isFallback: true);
        var startGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ntfs = new FakeNtfsIndexProvider
        {
            State = NtfsServiceState.Stopped,
            OnStart = _ => startGate.Task
        };
        var status = new FakeSearchBackendStatusProvider(info);
        var services = new FakeServiceProvider().Add<INtfsIndexProvider>(ntfs).Add<ISearchBackendStatusProvider>(status);
        var refreshBusyStates = new List<bool>();

        AwNtfsServiceActions? view = null;
        view = new AwNtfsServiceActions(
            services,
            info,
            onRefreshBackend: _ => { refreshBusyStates.Add(view!.IsBusy); return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (_, _, _, _, _) => Task.FromResult(true),
                ShowToast = (_, _) => { }
            });

        // Click Start -> enters busy gate synchronously
        ClickButton(FindButton(view.BuildForTest(), "ntfs-start-service-btn"));
        Assert.True(view.IsBusy);

        // Re-rendered buttons are all disabled while busy
        var busyRoot = view.BuildForTest();
        Assert.Equal("true", busyRoot.Attributes["data-busy"]);
        foreach (var btn in GetRenderedButtons(busyRoot))
        {
            Assert.Null(btn.OnClick);
            Assert.Equal("false", btn.Attributes["data-enabled"]);
            Assert.Equal("true", btn.Attributes["aria-disabled"]);
            Assert.Contains("disabled", btn.Class.Text ?? string.Empty, StringComparison.Ordinal);
        }

        // Overlapping triggers & prompts are rejected while busy
        Assert.False(await view.Controller.TriggerStartAsync());
        Assert.False(await view.Controller.TriggerUninstallAsync());
        await view.Controller.TriggerRefreshBackendAsync();
        Assert.False(await view.MaybePromptEnableAsync(["C:\\Work"]));
        Assert.Single(ntfs.Calls);
        Assert.Empty(refreshBusyStates);

        // Complete action -> gate releases BEFORE onRefreshBackend runs
        startGate.SetResult(true);
        await view.WaitPendingOperationsAsync();

        Assert.False(view.IsBusy);
        Assert.Equal(new[] { false }, refreshBusyStates.ToArray());
        foreach (var btn in GetRenderedButtons(view.BuildForTest()))
        {
            Assert.NotNull(btn.OnClick);
            Assert.Equal("true", btn.Attributes["data-enabled"]);
        }
    }

    [Fact]
    public async Task OwnerUnmountDuringConfirmOrAction_SuppressesServiceCallsAndStaleUiCallbacks()
    {
        // Case 1: Owner unmounts while Install confirmation dialog is open
        var adminInfo = MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.DirectAdmin);
        var confirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ntfs1 = new FakeNtfsIndexProvider { State = NtfsServiceState.DirectAdmin };
        var status1 = new FakeSearchBackendStatusProvider(adminInfo);
        var services1 = new FakeServiceProvider().Add<INtfsIndexProvider>(ntfs1).Add<ISearchBackendStatusProvider>(status1);
        var refreshCalls1 = 0;
        var toastCalls1 = 0;
        var stateEventsAfterUnmount1 = 0;
        var unmounted1 = false;

        var view1 = new AwNtfsServiceActions(
            services1,
            adminInfo,
            onRefreshBackend: _ => { refreshCalls1++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (_, _, _, _, _) => confirmGate.Task,
                ShowToast = (_, _) => toastCalls1++
            });
        view1.Controller.StateChanged += () => { if (unmounted1) stateEventsAfterUnmount1++; };

        ClickButton(FindButton(view1.BuildForTest(), "ntfs-install-service-btn"));
        Assert.True(view1.IsBusy);

        unmounted1 = true;
        view1.SimulateUnmountForTest();
        confirmGate.SetResult(true);
        await view1.WaitPendingOperationsAsync();

        Assert.Empty(ntfs1.Calls);
        Assert.Equal(0, status1.RefreshProbeCallCount);
        Assert.Equal(0, refreshCalls1);
        Assert.Equal(0, toastCalls1);
        Assert.Equal(0, stateEventsAfterUnmount1);

        // Case 2: Owner unmounts while Start service action is already running and fails
        var stoppedInfo = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.Stopped, isFallback: true);
        var actionGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ntfs2 = new FakeNtfsIndexProvider
        {
            State = NtfsServiceState.Stopped,
            LastError = "Boom",
            OnStart = _ => actionGate.Task
        };
        var status2 = new FakeSearchBackendStatusProvider(stoppedInfo);
        var services2 = new FakeServiceProvider().Add<INtfsIndexProvider>(ntfs2).Add<ISearchBackendStatusProvider>(status2);
        var refreshCalls2 = 0;
        var toastCalls2 = 0;
        var stateEventsAfterUnmount2 = 0;
        var unmounted2 = false;

        var view2 = new AwNtfsServiceActions(
            services2,
            stoppedInfo,
            onRefreshBackend: _ => { refreshCalls2++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ShowToast = (_, _) => toastCalls2++
            });
        view2.Controller.StateChanged += () => { if (unmounted2) stateEventsAfterUnmount2++; };

        ClickButton(FindButton(view2.BuildForTest(), "ntfs-start-service-btn"));
        Assert.Equal(new[] { NtfsServiceActionKind.Start }, ntfs2.Calls.ToArray());

        unmounted2 = true;
        view2.SimulateUnmountForTest();
        actionGate.SetResult(false);
        await view2.WaitPendingOperationsAsync();

        Assert.Equal(0, refreshCalls2);
        Assert.Equal(0, toastCalls2);
        Assert.Equal(0, stateEventsAfterUnmount2);
        Assert.False(view2.IsBusy);
    }

    [Fact]
    public async Task MaybePromptEnableAsync_SkipsEmptyRootsAndNonEligibleBackendsWithoutConsumingSession()
    {
        var current = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.NotInstalled, isFallback: true);
        var status = new FakeSearchBackendStatusProvider(current);
        var ntfs = new FakeNtfsIndexProvider { State = NtfsServiceState.NotInstalled };
        var services = new FakeServiceProvider().Add<ISearchBackendStatusProvider>(status).Add<INtfsIndexProvider>(ntfs);
        var confirmCalls = 0;

        var controller = new AwNtfsServiceActionsController(
            services,
            onRefreshBackend: _ => Task.CompletedTask,
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (_, _, _, _, _) => { confirmCalls++; return Task.FromResult(true); },
                ShowToast = (_, _) => { }
            });

        // Empty/null/whitespace configured roots => skip without probing or marking prompted
        Assert.False(await controller.MaybePromptEnableAsync(null));
        Assert.False(await controller.MaybePromptEnableAsync([]));
        Assert.False(await controller.MaybePromptEnableAsync(["", "   "]));
        Assert.Equal(0, status.ResolveCallCount);
        Assert.False(controller.HasPromptedInSession);

        // Non-SQLite backends => skip without prompting or marking prompted
        foreach (var backend in new[]
        {
            MakeInfo(SearchBackendKind.Everything, NtfsServiceState.NotInstalled),
            MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.Running),
            MakeInfo(SearchBackendKind.LiveScan, NtfsServiceState.NotInstalled),
            MakeInfo(SearchBackendKind.Unavailable, NtfsServiceState.NotInstalled)
        })
        {
            status.Current = backend;
            Assert.False(await controller.MaybePromptEnableAsync(["C:\\Docs"]));
            Assert.False(controller.HasPromptedInSession);
        }

        // SQLite with ineligible NtfsServiceState => skip without prompting or marking prompted
        foreach (var state in new[] { NtfsServiceState.DirectAdmin, NtfsServiceState.Running, NtfsServiceState.AccessError, NtfsServiceState.NotSupported })
        {
            status.Current = MakeInfo(SearchBackendKind.BuiltInSqlite, state);
            Assert.False(await controller.MaybePromptEnableAsync(["C:\\Docs"]));
            Assert.False(controller.HasPromptedInSession);
        }

        Assert.Equal(0, confirmCalls);
        Assert.Empty(ntfs.Calls);

        // Now eligible: SQLite + NotInstalled + nonempty roots => prompts once!
        status.Current = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.NotInstalled, isFallback: true);
        Assert.True(await controller.MaybePromptEnableAsync(new[] { "C:\\Docs" }));
        Assert.True(controller.HasPromptedInSession);
        Assert.Equal(1, confirmCalls);
        Assert.Equal(new[] { NtfsServiceActionKind.Install }, ntfs.Calls.ToArray());
    }

    [Fact]
    public async Task MaybePromptEnableAsync_OncePerOwnerSession_UsesLocalizedUseSqliteCancelAndRespectsDecline()
    {
        var stoppedSqlite = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.Stopped, isFallback: true);
        var status = new FakeSearchBackendStatusProvider(stoppedSqlite);
        var ntfs = new FakeNtfsIndexProvider { State = NtfsServiceState.Stopped };
        var services = new FakeServiceProvider().Add<ISearchBackendStatusProvider>(status).Add<INtfsIndexProvider>(ntfs);
        var confirms = new List<ConfirmInvocation>();

        var controller = new AwNtfsServiceActionsController(
            services,
            onRefreshBackend: _ => Task.CompletedTask,
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (t, m, c, x, _) =>
                {
                    confirms.Add(new ConfirmInvocation(t, m, c, x));
                    return Task.FromResult(false); // User declines -> "暂不启用"
                },
                ShowToast = (_, _) => { }
            });

        // First call prompts with start title/confirm + localized use-SQLite cancel
        var first = await controller.MaybePromptEnableAsync(["D:\\Media"]);
        Assert.False(first);
        Assert.True(controller.HasPromptedInSession);
        Assert.Single(confirms);
        Assert.Equal(LocalizationText.Get("search.ntfs.prompt_start_title"), confirms[0].Title);
        Assert.Equal(LocalizationText.Get("search.ntfs.prompt_start_message"), confirms[0].Message);
        Assert.Equal(LocalizationText.Get("search.ntfs.enable_service"), confirms[0].ConfirmLabel);
        Assert.Equal(LocalizationText.Get("search.ntfs.prompt_use_sqlite"), confirms[0].CancelLabel);
        Assert.Empty(ntfs.Calls);
        Assert.Equal(0, status.RefreshProbeCallCount);

        // Second call in same owner session does NOT re-probe or re-prompt
        var resolveCountBefore = status.ResolveCallCount;
        var second = await controller.MaybePromptEnableAsync(["D:\\Media"]);
        Assert.False(second);
        Assert.Equal(resolveCountBefore, status.ResolveCallCount);
        Assert.Single(confirms);
        Assert.Empty(ntfs.Calls);
    }

    [Fact]
    public async Task MaybePromptEnableAsync_RechecksBackendAndOwnerAfterConfirmAwaitBeforeCallingService()
    {
        // Scenario A: Backend flips to Everything while confirm dialog is open
        var initialSqlite = MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.NotInstalled, isFallback: true);
        var statusA = new FakeSearchBackendStatusProvider(initialSqlite);
        var ntfsA = new FakeNtfsIndexProvider { State = NtfsServiceState.NotInstalled };
        var servicesA = new FakeServiceProvider().Add<ISearchBackendStatusProvider>(statusA).Add<INtfsIndexProvider>(ntfsA);
        var confirmEnteredA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmGateA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCallsA = 0;

        var controllerA = new AwNtfsServiceActionsController(
            servicesA,
            onRefreshBackend: _ => { refreshCallsA++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (_, _, _, _, _) =>
                {
                    confirmEnteredA.TrySetResult(true);
                    return confirmGateA.Task;
                },
                ShowToast = (_, _) => { }
            });

        var promptTaskA = controllerA.MaybePromptEnableAsync(new[] { "C:\\Code" });
        await confirmEnteredA.Task;

        statusA.Current = MakeInfo(SearchBackendKind.Everything, NtfsServiceState.NotInstalled);
        confirmGateA.SetResult(true);

        Assert.False(await promptTaskA);
        Assert.Empty(ntfsA.Calls);
        Assert.Equal(0, statusA.RefreshProbeCallCount);
        Assert.Equal(0, refreshCallsA);

        // Scenario B: Owner disposes while confirm dialog is open (using narrow delegates without DI providers)
        var confirmEnteredB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmGateB = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delegateActions = new List<NtfsServiceActionKind>();
        var refreshCallsB = 0;
        var controllerB = new AwNtfsServiceActionsController(
            new FakeServiceProvider(),
            onRefreshBackend: _ => { refreshCallsB++; return Task.CompletedTask; },
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ResolveBackendAsync = (_, _) => Task.FromResult<ActiveSearchBackendInfo?>(
                    MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.Stopped, isFallback: true)),
                ConfirmAsync = (_, _, _, _, _) =>
                {
                    confirmEnteredB.TrySetResult(true);
                    return confirmGateB.Task;
                },
                ExecuteActionAsync = (kind, _, _) => { delegateActions.Add(kind); return Task.FromResult(true); },
                ShowToast = (_, _) => { }
            });

        var promptTaskB = controllerB.MaybePromptEnableAsync(new[] { "C:\\Code" });
        await confirmEnteredB.Task;

        controllerB.Dispose();
        confirmGateB.SetResult(true);

        Assert.False(await promptTaskB);
        Assert.Empty(delegateActions);
        Assert.Equal(0, refreshCallsB);
    }

    [Fact]
    public async Task NarrowDelegateHooks_WorkWithoutDiProviders_AndInstallConfirmRechecksStaleProps()
    {
        var actions = new List<NtfsServiceActionKind>();
        var confirmGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adminInfo = MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.DirectAdmin);

        var controller = new AwNtfsServiceActionsController(
            new FakeServiceProvider(),
            onRefreshBackend: _ => Task.CompletedTask,
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = (_, _, _, _, _) => confirmGate.Task,
                ExecuteActionAsync = (kind, _, _) => { actions.Add(kind); return Task.FromResult(true); },
                ShowToast = (_, _) => { }
            },
            initialBackendInfo: adminInfo);

        var view = new AwNtfsServiceActions(controller);
        ClickButton(FindButton(view.BuildForTest(), "ntfs-install-service-btn"));
        Assert.True(controller.IsBusy);

        // Backend transitions away from DirectAdmin while confirm dialog is open
        controller.UpdateBackendInfo(MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.Running));
        confirmGate.SetResult(true);
        await controller.WaitPendingOperationsAsync();

        Assert.Empty(actions);
        Assert.False(controller.IsBusy);
    }

    [Fact]
    public async Task PendingConfirmation_CancelsWithoutServiceCall_OnPromptTokenAndOwnerDispose()
    {
        var adminInfo = MakeInfo(SearchBackendKind.NtfsMftUsn, NtfsServiceState.DirectAdmin);
        using var promptCts = new CancellationTokenSource();
        var confirmEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var confirmCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var promptActions = new List<NtfsServiceActionKind>();
        var promptController = new AwNtfsServiceActionsController(
            new FakeServiceProvider(),
            onRefreshBackend: _ => Task.CompletedTask,
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ResolveBackendAsync = (_, _) => Task.FromResult<ActiveSearchBackendInfo?>(
                    MakeInfo(SearchBackendKind.BuiltInSqlite, NtfsServiceState.NotInstalled, isFallback: true)),
                ConfirmAsync = async (_, _, _, _, ct) =>
                {
                    confirmEntered.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                        return true;
                    }
                    catch (OperationCanceledException)
                    {
                        confirmCancelled.TrySetResult();
                        return false;
                    }
                },
                ExecuteActionAsync = (kind, _, _) =>
                {
                    promptActions.Add(kind);
                    return Task.FromResult(true);
                },
                ShowToast = (_, _) => { }
            });

        var promptAction = promptController.MaybePromptEnableAsync(["C:\\Work"], promptCts.Token);
        await confirmEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(promptController.IsBusy);

        promptCts.Cancel();
        Assert.False(await promptAction.WaitAsync(TimeSpan.FromSeconds(5)));
        await confirmCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(promptActions);
        Assert.False(promptController.IsBusy);
        promptController.Dispose();

        var disposeConfirmEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeConfirmCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeActions = new List<NtfsServiceActionKind>();
        var disposeController = new AwNtfsServiceActionsController(
            new FakeServiceProvider(),
            onRefreshBackend: _ => Task.CompletedTask,
            hooks: new AwNtfsServiceActionHooks
            {
                IsWindows = () => true,
                ConfirmAsync = async (_, _, _, _, ct) =>
                {
                    disposeConfirmEntered.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                        return true;
                    }
                    catch (OperationCanceledException)
                    {
                        disposeConfirmCancelled.TrySetResult();
                        return false;
                    }
                },
                ExecuteActionAsync = (kind, _, _) =>
                {
                    disposeActions.Add(kind);
                    return Task.FromResult(true);
                },
                ShowToast = (_, _) => { }
            },
            initialBackendInfo: adminInfo);

        var ownerDisposedAction = disposeController.TriggerInstallAsync();
        await disposeConfirmEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(disposeController.IsBusy);

        disposeController.Dispose();
        Assert.False(await ownerDisposedAction.WaitAsync(TimeSpan.FromSeconds(5)));
        await disposeConfirmCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(disposeActions);
        Assert.False(disposeController.IsBusy);
    }
}
