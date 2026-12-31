using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Services;

internal sealed record AwSearchIndexStatusSnapshot(
    string StatusText,
    string? Tooltip,
    bool CanIndexNow,
    bool CanStop,
    bool ShouldPoll,
    bool IsBusy,
    ActiveSearchBackendInfo? BackendInfo);

/// <summary>
/// Optional narrow delegates for injecting deterministic fakes in tests without touching real
/// filesystem, DI indexer singletons, or platform installers. All members default to real
/// service-backed behavior when null.
/// </summary>
internal sealed class AwSearchIndexBackendHooks
{
    public Func<ActiveSearchBackendInfo?>? GetCurrentBackendInfo { get; init; }
    public Func<bool, ActiveSearchBackendInfo?>? ResolveBackendInfo { get; init; }
    public Func<IReadOnlyList<string>>? GetDefaultStartupRoots { get; init; }
    public Func<IReadOnlyList<string>>? GetFixedDriveRoots { get; init; }
    public Func<string, bool>? DirectoryExists { get; init; }
    public Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>>? FilterCrawlRootsAsync { get; init; }
    public Func<bool>? IsUnifiedMxiEnabled { get; init; }
    public Func<bool>? IsMxiInitialized { get; init; }
    public Func<IReadOnlyList<string>, bool, bool, CancellationToken, Task<MxiFileIndexStore.MxiRefreshSummary>>? RefreshMxiRootsAsync { get; init; }
    public Action? StopMxiIndexing { get; init; }
    public Func<(int BusyRoots, long ScannedEntries, string? CurrentPath)>? GetMxiBuildProgress { get; init; }
    public Func<string, long>? GetMxiSnapshotBytes { get; init; }
    public Func<bool>? IsSearchIndexerInitialized { get; init; }
    public Action<string, bool>? EnsureSearchIndexerRoot { get; init; }
    public Action<string, bool>? EnsureSearchIndexerIncrementalUpdate { get; init; }
    public Action? StopSearchIndexerAllRoots { get; init; }
    public Func<(int TotalRoots, int BusyRoots, long ProcessedEntries, long ChangedEntries, string? CurrentPath, bool IsIncremental)>? GetSearchIndexerProgress { get; init; }
    public Func<INtfsIndexProvider?>? GetNtfsProvider { get; init; }
    public Func<int>? GetActiveSearchSessionCount { get; init; }
    public Action<string, string>? ShowToast { get; init; }
    public Func<bool>? IsWindowsPlatform { get; init; }
}

/// <summary>
/// Shared search index settings coordinator used by AwSettingsView instances (including split views)
/// to mirror legacy Views/SettingsView search index behavior while preventing eager DI creation on
/// empty/missing custom roots, guarding stale async continuations by generation/cancellation, and
/// preserving shared indexing service lifetime when a settings view closes.
/// </summary>
internal sealed class AwSearchIndexSettingsCoordinator
{
    private static readonly ConditionalWeakTable<ISettingsService, AwSearchIndexSettingsCoordinator> BySettings = new();
    private static readonly ConditionalWeakTable<IServiceProvider, AwSearchIndexSettingsCoordinator> ByServices = new();

    private readonly IServiceProvider _services;
    private readonly ISettingsService? _settings;
    private readonly IGlobalSearchScopeService? _scopeService;
    private readonly AwSearchIndexBackendHooks _hooks;
    private readonly object _gate = new();
    private readonly List<Task> _inFlightTasks = [];

    private long _operationGeneration;
    private long _statusGeneration;
    private long _backendGeneration;
    private CancellationTokenSource? _operationCts;
    private CancellationTokenSource? _ntfsRefreshCts;
    private bool _mxiRefreshing;
    private long _mxiRefreshOwnerGen;
    private bool _ntfsRefreshing;
    private long _ntfsRefreshOwnerGen;
    private bool _mxiInitialized;
    private bool _searchIndexerInitialized;
    private ActiveSearchBackendInfo? _lastBackendInfo;
    private AwSearchIndexStatusSnapshot? _cachedStatus;

    public event Action? StateChanged;

    public AwSearchIndexSettingsCoordinator(
        IServiceProvider services,
        AwSearchIndexBackendHooks? hooks = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _settings = services.GetService<ISettingsService>();
        _scopeService = services.GetService<IGlobalSearchScopeService>();
        _hooks = hooks ?? new AwSearchIndexBackendHooks();

        SearchIndexSettings.MigrateLegacyMacOSDefaultIfNeeded(_settings);
    }

    public static AwSearchIndexSettingsCoordinator GetOrCreate(IServiceProvider services)
    {
        if (services.GetService<AwSearchIndexSettingsCoordinator>() is { } registered)
            return registered;

        var settings = services.GetService<ISettingsService>();
        if (settings != null)
            return BySettings.GetValue(settings, _ => new AwSearchIndexSettingsCoordinator(services));

        return ByServices.GetValue(services, sp => new AwSearchIndexSettingsCoordinator(sp));
    }

    public bool IsEnabled => SearchIndexSettings.IsEnabled(_settings);

    public StartupIndexScope Scope => SearchIndexSettings.GetScope(_settings);

    public bool DirectoryExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return (_hooks.DirectoryExists ?? Directory.Exists)(path); }
        catch { return false; }
    }

    public ActiveSearchBackendInfo? CurrentBackendInfo
    {
        get
        {
            var current = _hooks.GetCurrentBackendInfo != null
                ? _hooks.GetCurrentBackendInfo()
                : _services.GetService<ISearchBackendStatusProvider>()?.Current;
            lock (_gate)
            {
                if (current != null)
                    _lastBackendInfo = current;
                return _lastBackendInfo ?? current;
            }
        }
    }

    public IReadOnlyList<string> ResolveConfiguredRoots()
    {
        var scope = SearchIndexSettings.GetScope(_settings);
        if (scope == StartupIndexScope.Default)
        {
            if (_hooks.GetDefaultStartupRoots != null)
                return NormalizeUniqueRoots(_hooks.GetDefaultStartupRoots());
            return SearchIndexSettings.ResolveStartupRoots(_settings, _scopeService, verifyDirectories: false);
        }

        var candidates = SearchIndexSettings.ResolveStartupRoots(_settings, _scopeService, verifyDirectories: false);
        if (candidates.Count == 0)
            return [];

        var existing = new List<string>(candidates.Count);
        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (DirectoryExists(candidate))
                existing.Add(candidate);
        }
        return existing;
    }

    public AwSearchIndexStatusSnapshot GetCurrentSnapshot()
    {
        lock (_gate)
        {
            if (_cachedStatus != null)
                return _cachedStatus;
        }
        var snapshot = BuildImmediateSnapshot();
        lock (_gate)
            _cachedStatus ??= snapshot;
        return snapshot;
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken viewCancelToken = default)
    {
        if (_settings != null)
            SearchIndexSettings.SetEnabled(_settings, enabled);

        if (!enabled)
        {
            StopActiveSearchIndexing();
            var refreshTask = RefreshStatusAsync(viewCancelToken);
            NotifyStateChanged();
            return refreshTask;
        }

        UpdateCachedSnapshot(BuildImmediateSnapshot());
        var (opGen, opToken) = BeginOperation(stopPrevious: false);
        var task = StartAfterEnableAsync(opGen, opToken, viewCancelToken);
        TrackTask(task);
        NotifyStateChanged();
        return task;
    }

    public Task SetScopeAsync(StartupIndexScope scope, CancellationToken viewCancelToken = default)
    {
        if (_settings != null)
            SearchIndexSettings.SetScope(_settings, scope);

        if (SearchIndexSettings.IsEnabled(_settings))
        {
            StopActiveSearchIndexing();
            UpdateCachedSnapshot(BuildImmediateSnapshot());
            var (opGen, opToken) = BeginOperation(stopPrevious: false);
            var task = StartConfiguredCoreAsync(opGen, opToken, viewCancelToken, incrementalRefresh: false, allowWhenDisabled: false, showCompletionToast: false);
            TrackTask(task);
            NotifyStateChanged();
            return task;
        }

        UpdateCachedSnapshot(BuildImmediateSnapshot());
        var refreshTask = RefreshStatusAsync(viewCancelToken);
        NotifyStateChanged();
        return refreshTask;
    }

    public Task SyncCustomRootsAsync(CancellationToken viewCancelToken = default)
    {
        if (!SearchIndexSettings.IsEnabled(_settings)
            || SearchIndexSettings.GetScope(_settings) != StartupIndexScope.Custom)
        {
            UpdateCachedSnapshot(BuildImmediateSnapshot());
            var refreshTask = RefreshStatusAsync(viewCancelToken);
            NotifyStateChanged();
            return refreshTask;
        }

        StopActiveSearchIndexing();
        UpdateCachedSnapshot(BuildImmediateSnapshot());
        var (opGen, opToken) = BeginOperation(stopPrevious: false);
        var task = StartConfiguredCoreAsync(opGen, opToken, viewCancelToken, incrementalRefresh: false, allowWhenDisabled: false, showCompletionToast: false);
        TrackTask(task);
        NotifyStateChanged();
        return task;
    }

    public Task RefreshIndexNowAsync(CancellationToken viewCancelToken = default)
    {
        lock (_gate)
        {
            if (_mxiRefreshing || _ntfsRefreshing)
                return Task.CompletedTask;
        }

        var activeBackend = CurrentBackendInfo?.Kind;
        if (activeBackend == SearchBackendKind.Everything)
        {
            UpdateCachedSnapshot(BuildImmediateSnapshot());
            var refreshTask = RefreshStatusAsync(viewCancelToken);
            NotifyStateChanged();
            return refreshTask;
        }

        if (activeBackend == SearchBackendKind.NtfsMftUsn)
        {
            var ntfs = ResolveNtfsProvider();
            if (ntfs != null)
            {
                var volumeRoots = ResolveNtfsVolumeRoots(ntfs);
                var configuredRoots = ResolveConfiguredRoots();
                if (volumeRoots.Count == 0 && configuredRoots.Count == 0)
                {
                    UpdateCachedSnapshot(BuildImmediateSnapshot());
                    var refreshTask = RefreshStatusAsync(viewCancelToken);
                    NotifyStateChanged();
                    return refreshTask;
                }

                var (ntfsGen, ntfsToken) = BeginOperation(stopPrevious: false);
                var ntfsTask = RefreshNtfsThenRemainingAsync(ntfs, volumeRoots, ntfsGen, ntfsToken, viewCancelToken);
                TrackTask(ntfsTask);
                NotifyStateChanged();
                return ntfsTask;
            }
        }

        var roots = ResolveConfiguredRoots();
        if (roots.Count == 0)
        {
            UpdateCachedSnapshot(BuildImmediateSnapshot());
            var refreshTask = RefreshStatusAsync(viewCancelToken);
            NotifyStateChanged();
            return refreshTask;
        }

        var (opGen, opToken) = BeginOperation(stopPrevious: false);
        var task = StartConfiguredCoreAsync(opGen, opToken, viewCancelToken, incrementalRefresh: true, allowWhenDisabled: true, showCompletionToast: true);
        TrackTask(task);
        NotifyStateChanged();
        return task;
    }

    public void StopActiveSearchIndexing()
    {
        CancellationTokenSource? opCts;
        CancellationTokenSource? ntfsCts;
        bool stopMxi;
        bool stopIndexer;

        lock (_gate)
        {
            _operationGeneration++;
            opCts = _operationCts;
            _operationCts = null;
            ntfsCts = _ntfsRefreshCts;
            _ntfsRefreshCts = null;
            _mxiRefreshing = false;
            stopMxi = IsMxiInitializedLocked();
            stopIndexer = IsSearchIndexerInitializedLocked();
        }

        CancelAndDispose(opCts);
        CancelAndDispose(ntfsCts);

        if (stopMxi)
            InvokeStopMxi();

        if (stopIndexer)
            InvokeStopSearchIndexer();

        UpdateCachedSnapshot(BuildImmediateSnapshot());
        NotifyStateChanged();
    }

    public Task RefreshBackendStatusAsync(bool forceRefresh = false, CancellationToken viewCancelToken = default)
    {
        var task = RefreshBackendStatusCoreAsync(forceRefresh, viewCancelToken);
        TrackTask(task);
        return task;
    }

    public Task RefreshStatusAsync(CancellationToken viewCancelToken = default)
    {
        var task = RefreshStatusCoreAsync(viewCancelToken);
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
                snapshot = _inFlightTasks.ToArray();
            }
            try { await Task.WhenAll(snapshot).ConfigureAwait(false); }
            catch { }
        }
    }

    private async Task StartAfterEnableAsync(long opGen, CancellationToken opToken, CancellationToken viewCancelToken)
    {
        try
        {
            await StartConfiguredCoreAsync(opGen, opToken, viewCancelToken, incrementalRefresh: false, allowWhenDisabled: false, showCompletionToast: false).ConfigureAwait(false);
        }
        finally
        {
            if (!viewCancelToken.IsCancellationRequested)
                await RefreshStatusCoreAsync(viewCancelToken).ConfigureAwait(false);
        }
    }

    private async Task RefreshNtfsThenRemainingAsync(
        INtfsIndexProvider ntfs,
        IReadOnlyList<string> volumeRoots,
        long opGen,
        CancellationToken opToken,
        CancellationToken viewCancelToken)
    {
        try
        {
            if (volumeRoots.Count > 0)
                await RefreshNtfsVolumesAsync(ntfs, volumeRoots, opGen, opToken, viewCancelToken).ConfigureAwait(false);

            if (!IsCurrentGeneration(opGen) || opToken.IsCancellationRequested || viewCancelToken.IsCancellationRequested)
                return;

            await StartConfiguredCoreAsync(opGen, opToken, viewCancelToken, incrementalRefresh: true, allowWhenDisabled: true, showCompletionToast: false).ConfigureAwait(false);
        }
        finally
        {
            if (!viewCancelToken.IsCancellationRequested)
                await RefreshStatusCoreAsync(viewCancelToken).ConfigureAwait(false);
        }
    }

    private async Task RefreshNtfsVolumesAsync(
        INtfsIndexProvider ntfs,
        IReadOnlyList<string> volumeRoots,
        long opGen,
        CancellationToken opToken,
        CancellationToken viewCancelToken)
    {
        CancellationTokenSource? ntfsCts = null;
        lock (_gate)
        {
            if (_ntfsRefreshing || _operationGeneration != opGen || opToken.IsCancellationRequested || viewCancelToken.IsCancellationRequested)
                return;
            _ntfsRefreshing = true;
            _ntfsRefreshOwnerGen = opGen;
            CancelAndDispose(_ntfsRefreshCts);
            ntfsCts = CancellationTokenSource.CreateLinkedTokenSource(opToken);
            _ntfsRefreshCts = ntfsCts;
        }

        UpdateCachedSnapshot(new AwSearchIndexStatusSnapshot(
            Loc("search.status.ntfs_building"),
            null,
            CanIndexNow: false,
            CanStop: true,
            ShouldPoll: false,
            IsBusy: true,
            CurrentBackendInfo));
        NotifyStateChanged();

        var readyCount = 0;
        try
        {
            foreach (var root in volumeRoots)
            {
                ntfsCts.Token.ThrowIfCancellationRequested();
                if (!IsCurrentGeneration(opGen))
                    return;
                if (await ntfs.BuildOrRefreshVolumeAsync(root, ntfsCts.Token).ConfigureAwait(false))
                    readyCount++;
            }

            if (GetActiveSearchSessionCount() == 0)
                ntfs.ReleaseInMemoryCache(compactMemory: false);

            if (IsCurrentGeneration(opGen) && !ntfsCts.IsCancellationRequested && !viewCancelToken.IsCancellationRequested)
            {
                if (readyCount > 0)
                    ShowToast(Loc("settings.search.ntfs_refreshed", readyCount), "success");
                else
                    ShowToast(ntfs.LastError ?? Loc("search.backend.reason.ntfs_error"), "error");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentGeneration(opGen) && !viewCancelToken.IsCancellationRequested)
                ShowToast(ex.Message, "error");
        }
        finally
        {
            var clearOwned = false;
            lock (_gate)
            {
                if (ReferenceEquals(_ntfsRefreshCts, ntfsCts))
                    _ntfsRefreshCts = null;
                if (_ntfsRefreshOwnerGen == opGen)
                {
                    _ntfsRefreshing = false;
                    clearOwned = true;
                }
            }
            ntfsCts.Dispose();
            if (clearOwned)
            {
                UpdateCachedSnapshot(BuildImmediateSnapshot());
                NotifyStateChanged();
            }
        }
    }

    private async Task StartConfiguredCoreAsync(
        long opGen,
        CancellationToken opToken,
        CancellationToken viewCancelToken,
        bool incrementalRefresh,
        bool allowWhenDisabled,
        bool showCompletionToast)
    {
        try
        {
            if (!IsCurrentGeneration(opGen) || opToken.IsCancellationRequested || viewCancelToken.IsCancellationRequested)
                return;
            if (!allowWhenDisabled && !SearchIndexSettings.IsEnabled(_settings))
                return;

            var activeBackend = CurrentBackendInfo?.Kind;
            if (activeBackend == SearchBackendKind.Everything)
                return;

            var roots = ResolveConfiguredRoots();
            if (roots.Count == 0)
                return;

            using var preStartCts = CancellationTokenSource.CreateLinkedTokenSource(opToken, viewCancelToken);
            var rootsToCrawl = await FilterCrawlRootsAsync(roots, preStartCts.Token).ConfigureAwait(false);

            if (!IsCurrentGeneration(opGen) || preStartCts.IsCancellationRequested)
                return;
            if (!allowWhenDisabled && !SearchIndexSettings.IsEnabled(_settings))
                return;
            if (rootsToCrawl.Count == 0)
                return;

            activeBackend = CurrentBackendInfo?.Kind;
            var fastActive = activeBackend is SearchBackendKind.Everything or SearchBackendKind.NtfsMftUsn;
            var includeHidden = !(_settings?.Get("HideDotFolders", true) ?? true);

            if (!fastActive && IsUnifiedMxiEnabled())
            {
                var mxiInvoker = ResolveMxiRefreshInvoker();
                if (mxiInvoker != null)
                {
                    await RunMxiRefreshAsync(mxiInvoker, rootsToCrawl, includeHidden, opGen, opToken, viewCancelToken, showCompletionToast).ConfigureAwait(false);
                    return;
                }
            }

            if (activeBackend == SearchBackendKind.Everything)
                return;

            var indexerAction = ResolveSearchIndexerAction(incrementalRefresh);
            if (indexerAction == null)
                return;

            foreach (var root in rootsToCrawl)
            {
                if (!IsCurrentGeneration(opGen) || opToken.IsCancellationRequested || viewCancelToken.IsCancellationRequested)
                    return;
                if (!allowWhenDisabled && !SearchIndexSettings.IsEnabled(_settings))
                    return;
                indexerAction(root, includeHidden);
            }

            if (IsCurrentGeneration(opGen))
            {
                UpdateCachedSnapshot(BuildImmediateSnapshot());
                NotifyStateChanged();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentGeneration(opGen) && !viewCancelToken.IsCancellationRequested)
                ShowToast(ex.Message, "error");
        }
    }

    private async Task RunMxiRefreshAsync(
        Func<IReadOnlyList<string>, bool, bool, CancellationToken, Task<MxiFileIndexStore.MxiRefreshSummary>> invoker,
        IReadOnlyList<string> rootsToCrawl,
        bool includeHidden,
        long opGen,
        CancellationToken opToken,
        CancellationToken viewCancelToken,
        bool isManualRefresh)
    {
        lock (_gate)
        {
            if (!IsCurrentGenerationLocked(opGen) || opToken.IsCancellationRequested || viewCancelToken.IsCancellationRequested)
                return;
            if (isManualRefresh && _mxiRefreshing)
                return;
            _mxiRefreshing = true;
            _mxiRefreshOwnerGen = opGen;
            _mxiInitialized = true;
        }

        UpdateCachedSnapshot(new AwSearchIndexStatusSnapshot(
            Loc("settings.search.mxi_refreshing"),
            null,
            CanIndexNow: false,
            CanStop: true,
            ShouldPoll: true,
            IsBusy: true,
            CurrentBackendInfo));
        NotifyStateChanged();

        try
        {
            var releaseIfIdle = isManualRefresh ? GetActiveSearchSessionCount() == 0 : true;
            var summary = await invoker(rootsToCrawl, includeHidden, releaseIfIdle, opToken).ConfigureAwait(false);
            if (isManualRefresh
                && IsCurrentGeneration(opGen)
                && !opToken.IsCancellationRequested
                && !viewCancelToken.IsCancellationRequested)
            {
                if (summary.UpdatedDirs > 0)
                    ShowToast(Loc("settings.search.mxi_refreshed", summary.UpdatedDirs), "success");
                else if (summary.ReadyRoots > 0 || summary.BuiltRoots > 0)
                    ShowToast(Loc("settings.search.mxi_up_to_date", summary.ReadyRoots), "success");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsCurrentGeneration(opGen) && !viewCancelToken.IsCancellationRequested)
                ShowToast(ex.Message, "error");
        }
        finally
        {
            var owned = false;
            lock (_gate)
            {
                if (_mxiRefreshOwnerGen == opGen)
                {
                    _mxiRefreshing = false;
                    owned = true;
                }
            }
            if (owned)
            {
                if (IsCurrentGeneration(opGen))
                    await RefreshStatusCoreAsync(CancellationToken.None).ConfigureAwait(false);
                else
                {
                    UpdateCachedSnapshot(BuildImmediateSnapshot());
                    NotifyStateChanged();
                }
            }
        }
    }

    private async Task RefreshBackendStatusCoreAsync(bool forceRefresh, CancellationToken viewCancelToken)
    {
        var req = Interlocked.Increment(ref _backendGeneration);
        try
        {
            ActiveSearchBackendInfo? info;
            if (IsWindowsPlatform() && (_hooks.ResolveBackendInfo != null || _services.GetService<ISearchBackendStatusProvider>() != null))
            {
                info = await Task.Run(() => _hooks.ResolveBackendInfo != null
                    ? _hooks.ResolveBackendInfo(forceRefresh)
                    : _services.GetService<ISearchBackendStatusProvider>()?.Resolve(forceRefresh: forceRefresh), viewCancelToken).ConfigureAwait(false);
            }
            else
            {
                info = CurrentBackendInfo;
            }

            if (viewCancelToken.IsCancellationRequested || req != Volatile.Read(ref _backendGeneration))
                return;

            lock (_gate)
                _lastBackendInfo = info;

            await RefreshStatusCoreAsync(viewCancelToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private async Task RefreshStatusCoreAsync(CancellationToken viewCancelToken)
    {
        var version = Interlocked.Increment(ref _statusGeneration);
        if (viewCancelToken.IsCancellationRequested)
            return;

        var enabled = SearchIndexSettings.IsEnabled(_settings);
        var scope = SearchIndexSettings.GetScope(_settings);
        var roots = ResolveConfiguredRoots();
        var backendInfo = CurrentBackendInfo;
        var activeBackend = backendInfo?.Kind;

        if (activeBackend == SearchBackendKind.Everything)
        {
            PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                Loc("settings.search.everything_managed"),
                null,
                CanIndexNow: false,
                CanStop: false,
                ShouldPoll: false,
                IsBusy: false,
                backendInfo));
            return;
        }

        if (activeBackend == SearchBackendKind.NtfsMftUsn && ResolveNtfsProvider() is { } ntfs)
        {
            bool ntfsRefreshing;
            lock (_gate) ntfsRefreshing = _ntfsRefreshing;
            if (ntfsRefreshing)
            {
                PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                    Loc("search.status.ntfs_building"),
                    null,
                    CanIndexNow: false,
                    CanStop: true,
                    ShouldPoll: false,
                    IsBusy: true,
                    backendInfo));
                return;
            }

            int ntfsTotalDrives;
            int ntfsReadyCount;
            long ntfsTotalBytes;
            try
            {
                (ntfsTotalDrives, ntfsReadyCount, ntfsTotalBytes) = await Task.Run(() =>
                {
                    var volumeRoots = ResolveNtfsVolumeRoots(ntfs);
                    var ready = 0;
                    long total = 0;
                    foreach (var v in volumeRoots)
                    {
                        var bytes = ntfs.GetSnapshotBytes(v);
                        if (bytes > 0)
                        {
                            ready++;
                            total += bytes;
                        }
                    }
                    return (volumeRoots.Count, ready, total);
                }, viewCancelToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch { return; }

            var ntfsText = ntfsReadyCount > 0
                ? Loc("settings.search.ntfs_ready", ntfsReadyCount, FileListStatusFormatter.FormatBytes(ntfsTotalBytes))
                : (!enabled
                    ? Loc("settings.search.status_off")
                    : (scope == StartupIndexScope.Custom && roots.Count == 0
                        ? Loc("settings.search.status_empty_custom")
                        : Loc("settings.search.ntfs_idle")));
            PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                ntfsText,
                null,
                CanIndexNow: ntfsTotalDrives > 0,
                CanStop: false,
                ShouldPoll: false,
                IsBusy: false,
                backendInfo));
            return;
        }

        var fastActive = activeBackend is SearchBackendKind.Everything or SearchBackendKind.NtfsMftUsn;
        if (!fastActive && IsUnifiedMxiEnabled() && ShouldUseMxiForStatus(roots, enabled))
        {
            var (mxiBusy, mxiScanned, mxiPath) = GetMxiBuildProgress();
            if (mxiBusy > 0)
            {
                var displayName = FormatLeafName(mxiPath);
                var text = displayName.Length > 0
                    ? Loc("search.building.hint_item", mxiScanned.ToString("N0"), displayName)
                    : Loc("search.building.hint", mxiScanned.ToString("N0"));
                PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                    text,
                    mxiPath,
                    CanIndexNow: false,
                    CanStop: true,
                    ShouldPoll: true,
                    IsBusy: true,
                    backendInfo));
                return;
            }

            bool mxiRefreshing;
            lock (_gate) mxiRefreshing = _mxiRefreshing;
            if (mxiRefreshing)
            {
                PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                    Loc("settings.search.mxi_refreshing"),
                    null,
                    CanIndexNow: false,
                    CanStop: true,
                    ShouldPoll: true,
                    IsBusy: true,
                    backendInfo));
                return;
            }

            if (roots.Count == 0)
            {
                PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                    !enabled ? Loc("settings.search.status_off") : Loc("settings.search.status_empty_custom"),
                    null,
                    CanIndexNow: false,
                    CanStop: false,
                    ShouldPoll: false,
                    IsBusy: false,
                    backendInfo));
                return;
            }

            var snapshotBytesGetter = ResolveMxiSnapshotBytesGetter(roots, enabled);
            if (snapshotBytesGetter != null)
            {
                int readyCount;
                long totalBytes;
                try
                {
                    (readyCount, totalBytes) = await Task.Run(() =>
                    {
                        var ready = 0;
                        long total = 0;
                        foreach (var r in roots)
                        {
                            var bytes = snapshotBytesGetter(r);
                            if (bytes > 0)
                            {
                                ready++;
                                total += bytes;
                            }
                        }
                        return (ready, total);
                    }, viewCancelToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }
                catch { return; }

                var mxiText = readyCount > 0
                    ? Loc("settings.search.mxi_ready", readyCount, FileListStatusFormatter.FormatBytes(totalBytes))
                    : Loc("settings.search.mxi_idle");
                PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                    mxiText,
                    null,
                    CanIndexNow: roots.Count > 0,
                    CanStop: false,
                    ShouldPoll: false,
                    IsBusy: false,
                    backendInfo));
                return;
            }

            PublishStatusIfCurrent(version, viewCancelToken, new AwSearchIndexStatusSnapshot(
                !enabled ? Loc("settings.search.status_off") : Loc("settings.search.mxi_idle"),
                null,
                CanIndexNow: roots.Count > 0,
                CanStop: false,
                ShouldPoll: false,
                IsBusy: false,
                backendInfo));
            return;
        }

        PublishStatusIfCurrent(version, viewCancelToken, BuildSearchIndexerSnapshot(enabled, scope, roots, backendInfo));
    }

    private AwSearchIndexStatusSnapshot BuildImmediateSnapshot()
    {
        var enabled = SearchIndexSettings.IsEnabled(_settings);
        var scope = SearchIndexSettings.GetScope(_settings);
        var roots = ResolveConfiguredRoots();
        var backendInfo = CurrentBackendInfo;
        var activeBackend = backendInfo?.Kind;

        if (activeBackend == SearchBackendKind.Everything)
        {
            return new AwSearchIndexStatusSnapshot(
                Loc("settings.search.everything_managed"),
                null,
                CanIndexNow: false,
                CanStop: false,
                ShouldPoll: false,
                IsBusy: false,
                backendInfo);
        }

        if (activeBackend == SearchBackendKind.NtfsMftUsn && ResolveNtfsProvider() is { } ntfs)
        {
            bool ntfsRefreshing;
            lock (_gate) ntfsRefreshing = _ntfsRefreshing;
            if (ntfsRefreshing)
            {
                return new AwSearchIndexStatusSnapshot(
                    Loc("search.status.ntfs_building"),
                    null,
                    CanIndexNow: false,
                    CanStop: true,
                    ShouldPoll: false,
                    IsBusy: true,
                    backendInfo);
            }

            var volumeRoots = ResolveNtfsVolumeRoots(ntfs);
            var text = !enabled
                ? Loc("settings.search.status_off")
                : (scope == StartupIndexScope.Custom && roots.Count == 0
                    ? Loc("settings.search.status_empty_custom")
                    : Loc("settings.search.ntfs_idle"));
            return new AwSearchIndexStatusSnapshot(
                text,
                null,
                CanIndexNow: volumeRoots.Count > 0,
                CanStop: false,
                ShouldPoll: false,
                IsBusy: false,
                backendInfo);
        }

        var fastActive = activeBackend is SearchBackendKind.Everything or SearchBackendKind.NtfsMftUsn;
        if (!fastActive && IsUnifiedMxiEnabled() && ShouldUseMxiForStatus(roots, enabled))
        {
            var (mxiBusy, mxiScanned, mxiPath) = GetMxiBuildProgress();
            if (mxiBusy > 0)
            {
                var displayName = FormatLeafName(mxiPath);
                var text = displayName.Length > 0
                    ? Loc("search.building.hint_item", mxiScanned.ToString("N0"), displayName)
                    : Loc("search.building.hint", mxiScanned.ToString("N0"));
                return new AwSearchIndexStatusSnapshot(
                    text,
                    mxiPath,
                    CanIndexNow: false,
                    CanStop: true,
                    ShouldPoll: true,
                    IsBusy: true,
                    backendInfo);
            }

            bool mxiRefreshing;
            lock (_gate) mxiRefreshing = _mxiRefreshing;
            if (mxiRefreshing)
            {
                return new AwSearchIndexStatusSnapshot(
                    Loc("settings.search.mxi_refreshing"),
                    null,
                    CanIndexNow: false,
                    CanStop: true,
                    ShouldPoll: true,
                    IsBusy: true,
                    backendInfo);
            }

            if (roots.Count == 0)
            {
                return new AwSearchIndexStatusSnapshot(
                    !enabled ? Loc("settings.search.status_off") : Loc("settings.search.status_empty_custom"),
                    null,
                    CanIndexNow: false,
                    CanStop: false,
                    ShouldPoll: false,
                    IsBusy: false,
                    backendInfo);
            }

            return new AwSearchIndexStatusSnapshot(
                !enabled ? Loc("settings.search.status_off") : Loc("settings.search.mxi_idle"),
                null,
                CanIndexNow: true,
                CanStop: false,
                ShouldPoll: false,
                IsBusy: false,
                backendInfo);
        }

        return BuildSearchIndexerSnapshot(enabled, scope, roots, backendInfo);
    }

    private AwSearchIndexStatusSnapshot BuildSearchIndexerSnapshot(
        bool enabled,
        StartupIndexScope scope,
        IReadOnlyList<string> roots,
        ActiveSearchBackendInfo? backendInfo)
    {
        var (totalRoots, busyRoots, processedEntries, changedEntries, currentPath, isIncremental) =
            GetSearchIndexerProgress();

        if (busyRoots > 0)
        {
            var displayName = FormatLeafName(currentPath);
            var text = isIncremental
                ? (displayName.Length > 0
                    ? string.Format(Loc("settings.search.status_incremental_item"), processedEntries, changedEntries, displayName)
                    : string.Format(Loc("settings.search.status_incremental"), processedEntries, changedEntries))
                : (displayName.Length > 0
                    ? string.Format(Loc("settings.search.status_running_item"), processedEntries, displayName)
                    : string.Format(Loc("settings.search.status_running"), busyRoots));
            return new AwSearchIndexStatusSnapshot(
                text,
                currentPath,
                CanIndexNow: false,
                CanStop: true,
                ShouldPoll: true,
                IsBusy: true,
                backendInfo);
        }

        string idleText;
        if (totalRoots > 0)
            idleText = string.Format(Loc("settings.search.status_idle"), totalRoots);
        else if (!enabled)
            idleText = Loc("settings.search.status_off");
        else if (scope == StartupIndexScope.Custom && roots.Count == 0)
            idleText = Loc("settings.search.status_empty_custom");
        else
            idleText = string.Format(Loc("settings.search.status_idle"), roots.Count);

        return new AwSearchIndexStatusSnapshot(
            idleText,
            null,
            CanIndexNow: roots.Count > 0,
            CanStop: totalRoots > 0,
            ShouldPoll: false,
            IsBusy: false,
            backendInfo);
    }

    private void PublishStatusIfCurrent(long version, CancellationToken viewCancelToken, AwSearchIndexStatusSnapshot snapshot)
    {
        if (viewCancelToken.IsCancellationRequested || version != Volatile.Read(ref _statusGeneration))
            return;
        UpdateCachedSnapshot(snapshot);
        NotifyStateChanged();
    }

    private void UpdateCachedSnapshot(AwSearchIndexStatusSnapshot snapshot)
    {
        lock (_gate)
            _cachedStatus = snapshot;
    }

    private (long Generation, CancellationToken Token) BeginOperation(bool stopPrevious)
    {
        if (stopPrevious)
            StopActiveSearchIndexing();

        CancellationTokenSource? previous;
        CancellationTokenSource next;
        long gen;
        lock (_gate)
        {
            gen = ++_operationGeneration;
            previous = _operationCts;
            next = new CancellationTokenSource();
            _operationCts = next;
        }
        CancelAndDispose(previous);
        return (gen, next.Token);
    }

    private bool IsCurrentGeneration(long opGen)
    {
        lock (_gate)
            return _operationGeneration == opGen;
    }

    private bool IsCurrentGenerationLocked(long opGen) => _operationGeneration == opGen;

    private bool IsWindowsPlatform()
        => _hooks.IsWindowsPlatform?.Invoke() ?? OperatingSystem.IsWindows();

    private bool IsUnifiedMxiEnabled()
        => _hooks.IsUnifiedMxiEnabled?.Invoke() ?? MxiIndexPolicy.IsUnifiedMxiEnabled(_settings);

    private bool IsMxiInitializedLocked()
        => _mxiInitialized || (_hooks.IsMxiInitialized?.Invoke()
            ?? (ReferenceEquals(_services, App.Services) && App.IsMxiIndexStoreInitialized));

    private bool IsSearchIndexerInitializedLocked()
        => _searchIndexerInitialized || (_hooks.IsSearchIndexerInitialized?.Invoke()
            ?? (ReferenceEquals(_services, App.Services) && App.IsSearchIndexerInitialized));

    private bool ShouldUseMxiForStatus(IReadOnlyList<string> roots, bool enabled)
    {
        if (_hooks.RefreshMxiRootsAsync != null
            || _hooks.GetMxiBuildProgress != null
            || _hooks.GetMxiSnapshotBytes != null)
        {
            return true;
        }
        if (_hooks.EnsureSearchIndexerRoot != null
            || _hooks.EnsureSearchIndexerIncrementalUpdate != null
            || _hooks.GetSearchIndexerProgress != null)
        {
            return false;
        }
        lock (_gate)
        {
            if (_mxiRefreshing || IsMxiInitializedLocked())
                return true;
        }
        // Never resolve MxiFileIndexStore eagerly on empty/missing custom roots or when disabled.
        return roots.Count > 0 && enabled;
    }

    private Task<IReadOnlyList<string>> FilterCrawlRootsAsync(IReadOnlyList<string> roots, CancellationToken ct)
    {
        if (_hooks.FilterCrawlRootsAsync != null)
            return _hooks.FilterCrawlRootsAsync(roots, ct);

        return Task.Run<IReadOnlyList<string>>(() =>
        {
            ct.ThrowIfCancellationRequested();
            return SearchBackendRoutingHelper.FilterSqliteCrawlRoots(
                roots,
                _services.GetService<IExternalFilenameIndex>(),
                ResolveNtfsProvider());
        }, ct);
    }

    private Func<IReadOnlyList<string>, bool, bool, CancellationToken, Task<MxiFileIndexStore.MxiRefreshSummary>>? ResolveMxiRefreshInvoker()
    {
        if (_hooks.RefreshMxiRootsAsync != null)
        {
            lock (_gate) _mxiInitialized = true;
            return _hooks.RefreshMxiRootsAsync;
        }
        if (_hooks.EnsureSearchIndexerRoot != null || _hooks.EnsureSearchIndexerIncrementalUpdate != null)
            return null;

        var store = _services.GetService<MxiFileIndexStore>();
        if (store == null)
            return null;
        lock (_gate) _mxiInitialized = true;
        return (roots, includeHidden, releaseIfIdle, ct) => store.RefreshRootsAsync(roots, includeHidden, releaseIfIdle, ct);
    }

    private Func<string, long>? ResolveMxiSnapshotBytesGetter(IReadOnlyList<string> roots, bool enabled)
    {
        if (_hooks.GetMxiSnapshotBytes != null)
            return _hooks.GetMxiSnapshotBytes;
        if (_hooks.RefreshMxiRootsAsync != null)
            return null;

        bool initialized;
        lock (_gate) initialized = IsMxiInitializedLocked();
        if (!initialized && (!enabled || roots.Count == 0))
            return null;

        var store = _services.GetService<MxiFileIndexStore>();
        if (store == null)
            return null;
        lock (_gate) _mxiInitialized = true;
        return store.GetSnapshotBytes;
    }

    private (int BusyRoots, long ScannedEntries, string? CurrentPath) GetMxiBuildProgress()
    {
        if (_hooks.GetMxiBuildProgress != null)
            return _hooks.GetMxiBuildProgress();

        bool initialized;
        lock (_gate) initialized = IsMxiInitializedLocked();
        if (!initialized)
            return (0, 0L, null);

        return _services.GetService<MxiFileIndexStore>()?.GetBuildProgress() ?? (0, 0L, null);
    }

    private void InvokeStopMxi()
    {
        if (_hooks.StopMxiIndexing != null)
        {
            _hooks.StopMxiIndexing();
            return;
        }
        if (_hooks.RefreshMxiRootsAsync != null)
            return;
        _services.GetService<MxiFileIndexStore>()?.StopIndexing();
    }

    private Action<string, bool>? ResolveSearchIndexerAction(bool incrementalRefresh)
    {
        if (incrementalRefresh && _hooks.EnsureSearchIndexerIncrementalUpdate != null)
        {
            lock (_gate) _searchIndexerInitialized = true;
            return _hooks.EnsureSearchIndexerIncrementalUpdate;
        }
        if (!incrementalRefresh && _hooks.EnsureSearchIndexerRoot != null)
        {
            lock (_gate) _searchIndexerInitialized = true;
            return _hooks.EnsureSearchIndexerRoot;
        }
        if (_hooks.EnsureSearchIndexerRoot != null || _hooks.EnsureSearchIndexerIncrementalUpdate != null)
            return null;

        var indexer = _services.GetService<SearchIndexer>();
        if (indexer == null)
            return null;
        lock (_gate) _searchIndexerInitialized = true;
        return incrementalRefresh
            ? indexer.EnsureIncrementalUpdate
            : (root, hidden) => indexer.EnsureRoot(root, hidden);
    }

    private (int TotalRoots, int BusyRoots, long ProcessedEntries, long ChangedEntries, string? CurrentPath, bool IsIncremental) GetSearchIndexerProgress()
    {
        bool initialized;
        lock (_gate) initialized = IsSearchIndexerInitializedLocked();
        if (!initialized)
            return (0, 0, 0L, 0L, null, false);

        if (_hooks.GetSearchIndexerProgress != null)
            return _hooks.GetSearchIndexerProgress();

        if (_hooks.EnsureSearchIndexerRoot != null || _hooks.EnsureSearchIndexerIncrementalUpdate != null)
            return (0, 0, 0L, 0L, null, false);

        return _services.GetService<SearchIndexer>()?.GetRuntimeProgress() ?? (0, 0, 0L, 0L, null, false);
    }

    private void InvokeStopSearchIndexer()
    {
        if (_hooks.StopSearchIndexerAllRoots != null)
        {
            _hooks.StopSearchIndexerAllRoots();
            return;
        }
        if (_hooks.EnsureSearchIndexerRoot != null || _hooks.EnsureSearchIndexerIncrementalUpdate != null)
            return;
        _services.GetService<SearchIndexer>()?.StopAllRoots();
    }

    private INtfsIndexProvider? ResolveNtfsProvider()
        => _hooks.GetNtfsProvider != null
            ? _hooks.GetNtfsProvider()
            : _services.GetService<INtfsIndexProvider>();

    private IReadOnlyList<string> ResolveNtfsVolumeRoots(INtfsIndexProvider ntfs)
    {
        var drives = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAddVolume(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !ntfs.SupportsVolume(candidate))
                return;
            var root = ExtractVolumeRoot(candidate);
            if (!string.IsNullOrWhiteSpace(root) && seen.Add(root))
                drives.Add(root);
        }

        var configuredRoots = ResolveConfiguredRoots();
        foreach (var r in configuredRoots)
            TryAddVolume(r);

        if (SearchIndexSettings.GetScope(_settings) == StartupIndexScope.Default)
        {
            if (_hooks.GetFixedDriveRoots != null)
            {
                foreach (var drive in _hooks.GetFixedDriveRoots())
                    TryAddVolume(drive);
            }
            else if (_hooks.GetDefaultStartupRoots == null)
            {
                try
                {
                    foreach (var drive in DriveInfo.GetDrives())
                    {
                        if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                            TryAddVolume(drive.Name);
                    }
                }
                catch { }
            }
        }

        return drives;
    }

    private static string? ExtractVolumeRoot(string candidate)
    {
        var trimmed = candidate.Trim();
        if (trimmed.Length >= 2 && char.IsLetter(trimmed[0]) && trimmed[1] == ':')
            return $"{char.ToUpperInvariant(trimmed[0])}:\\";
        try { return Path.GetPathRoot(trimmed); }
        catch { return null; }
    }

    private static IReadOnlyList<string> NormalizeUniqueRoots(IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return [];
        var list = new List<string>(candidates.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < candidates.Count; i++)
        {
            var item = candidates[i];
            if (!string.IsNullOrWhiteSpace(item) && seen.Add(item))
                list.Add(item);
        }
        return list;
    }

    private int GetActiveSearchSessionCount()
        => _hooks.GetActiveSearchSessionCount?.Invoke()
           ?? _services.GetService<SearchMemoryCoordinator>()?.ActiveSessionCount
           ?? 0;

    private void ShowToast(string message, string kind)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (_hooks.ShowToast != null)
            _hooks.ShowToast(message, kind);
        else
            ToastManager.Show(message, kind);
    }

    private string Loc(string key, params object?[] args)
    {
        var loc = _services.GetService<ILocalizationService>();
        if (loc != null) return args.Length == 0 ? loc[key] : loc.Get(key, args);
        return LocalizationText.Get(key, args);
    }

    private static string FormatLeafName(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return string.Empty;
        var fileName = Path.GetFileName(path);
        return fileName is { Length: > 0 } ? fileName : path;
    }

    private void TrackTask(Task task)
    {
        if (task.IsCompleted) return;
        lock (_gate) _inFlightTasks.Add(task);
        _ = task.ContinueWith(
            static (t, state) =>
            {
                var self = (AwSearchIndexSettingsCoordinator)state!;
                lock (self._gate) self._inFlightTasks.Remove(t);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void NotifyStateChanged()
    {
        try { StateChanged?.Invoke(); }
        catch { }
    }

    private static void CancelAndDispose(CancellationTokenSource? cts)
    {
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }
}
