using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AwSearchIndexSettingsParityTests
{
    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public event Action<string>? SettingChanged;

        public string? Get(string key)
            => _values.TryGetValue(key, out var val) ? val : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            try
            {
                var t = typeof(T);
                if (t.IsEnum) return (T)Enum.Parse(t, raw, ignoreCase: true);
                if (t == typeof(bool)) return (T)(object)bool.Parse(raw);
                if (t == typeof(int)) return (T)(object)int.Parse(raw);
                if (t == typeof(double)) return (T)(object)double.Parse(raw);
                return (T)(object)raw;
            }
            catch
            {
                return defaultValue;
            }
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
            => Set(key, value?.ToString() ?? string.Empty);

        public Dictionary<string, string> GetAll()
            => new(_values, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class InMemorySearchScopeService : IGlobalSearchScopeService
    {
        private readonly List<string> _folders = [];

        public GlobalSearchScope Scope { get; set; } = GlobalSearchScope.ThisMac;

        public IReadOnlyList<string> CustomFolders => _folders;

        public void SetCustomFolders(IEnumerable<string> folders)
        {
            var next = folders?.Where(f => !string.IsNullOrWhiteSpace(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            _folders.Clear();
            _folders.AddRange(next);
        }
    }

    private sealed class FakeBackendStatusProvider : ISearchBackendStatusProvider
    {
        public ActiveSearchBackendInfo Current { get; set; }

        public event Action? Changed;

        public FakeBackendStatusProvider(ActiveSearchBackendInfo current)
            => Current = current;

        public ActiveSearchBackendInfo Resolve(string? scopeRoot = null, bool needsContentSearch = false, bool forceRefresh = false)
            => Current;

        public void RefreshProbe()
            => Changed?.Invoke();
    }

    private sealed class FakeExternalFilenameIndex(bool available) : IExternalFilenameIndex
    {
        public ExternalIndexProbeResult Probe(bool forceRefresh = false)
            => new(available, available ? "1.4.1" : null);

        public Task<IReadOnlyList<SearchEntry>?> QueryAsync(string scopeRoot, SearchQuery query, SearchOptions options, int limit, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SearchEntry>?>([]);

        public Task<IReadOnlyList<DirectFolderSizeItem>?> TryGetDirectChildFolderSizesAsync(string directoryPath, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<DirectFolderSizeItem>?>(null);
    }

    private sealed class FakeNtfsIndexProvider : INtfsIndexProvider
    {
        private readonly HashSet<string> _supportedVolumes;

        public FakeNtfsIndexProvider(params string[] supportedPaths)
            => _supportedVolumes = new HashSet<string>(supportedPaths, StringComparer.OrdinalIgnoreCase);

        public NtfsServiceState ServiceState { get; set; } = NtfsServiceState.Running;
        public string? LastError { get; set; }
        public long SnapshotBytes { get; set; }
        public int ReleaseCacheCount { get; private set; }
        public List<string> RefreshedVolumes { get; } = [];
        public Func<string, CancellationToken, Task<bool>>? OnBuildOrRefreshAsync { get; set; }

        public event Action? StateChanged;
        public event Action<IReadOnlyList<string>>? DirectoriesChanged;

        public NtfsServiceState GetServiceState(bool forceRefresh = false) => ServiceState;

        public bool SupportsVolume(string path)
            => _supportedVolumes.Contains(path)
               || _supportedVolumes.Any(s => string.Equals(Path.GetPathRoot(s), path, StringComparison.OrdinalIgnoreCase));

        public bool HasReadyIndex(string path) => SnapshotBytes > 0 && SupportsVolume(path);

        public long GetSnapshotBytes(string path) => SupportsVolume(path) ? SnapshotBytes : 0;

        public Task<IReadOnlyList<SearchEntry>?> QueryAsync(string scopeRoot, SearchQuery query, SearchOptions options, int limit, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<SearchEntry>?>([]);

        public Task<bool> EnsureVolumeReadyAsync(string path, CancellationToken ct = default)
            => BuildOrRefreshVolumeAsync(path, ct);

        public Task<bool> BuildOrRefreshVolumeAsync(string path, CancellationToken ct = default)
        {
            RefreshedVolumes.Add(path);
            if (OnBuildOrRefreshAsync != null)
                return OnBuildOrRefreshAsync(path, ct);
            return Task.FromResult(true);
        }

        public void ReleaseInMemoryCache(bool compactMemory = true) => ReleaseCacheCount++;

        // Guard: tests must never trigger any UAC/service installer operations.
        public Task<bool> InstallServiceWithUacAsync(CancellationToken ct = default)
            => throw new InvalidOperationException("Installer must not be invoked in settings parity tests.");

        public Task<bool> StartServiceWithUacAsync(CancellationToken ct = default)
            => throw new InvalidOperationException("Service start UAC must not be invoked in settings parity tests.");

        public Task<bool> StopServiceWithUacAsync(CancellationToken ct = default)
            => throw new InvalidOperationException("Service stop UAC must not be invoked in settings parity tests.");

        public Task<bool> UninstallServiceWithUacAsync(CancellationToken ct = default)
            => throw new InvalidOperationException("Service uninstall UAC must not be invoked in settings parity tests.");

        internal void SuppressUnusedEvents()
        {
            StateChanged?.Invoke();
            DirectoriesChanged?.Invoke([]);
        }
    }

    private static IEnumerable<Node> Walk(Node? root)
    {
        if (root == null) yield break;
        yield return root;
        if (root is AwBackdropGlassSurface glass && glass.Child != null)
        {
            foreach (var child in Walk(glass.Child))
                yield return child;
        }
        else if (root is ElementNode el)
        {
            foreach (var child in el.Children)
            {
                foreach (var nested in Walk(child))
                    yield return nested;
            }
        }
    }

    private static ElementNode? FindByRole(Node root, string role)
        => Walk(root).OfType<ElementNode>()
            .FirstOrDefault(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal));

    private static List<ElementNode> FindAllByRole(Node root, string role)
        => Walk(root).OfType<ElementNode>()
            .Where(el => string.Equals(el.Attributes["data-role"], role, StringComparison.Ordinal))
            .ToList();

    private static CompactSwitchView FindStartupToggle(Node root)
    {
        var host = FindByRole(root, "search-startup-index-toggle");
        Assert.NotNull(host);
        var sw = host!.Children.OfType<CompactSwitchView>().FirstOrDefault();
        Assert.NotNull(sw);
        return sw!;
    }

    private static void ClickStartupToggle(AwSettingsView view)
    {
        var page = view.BuildSearchPageForTest();
        var sw = FindStartupToggle(page);
        var track = sw.BuildTrackForTest();
        Assert.NotNull(track.OnClick);
        track.OnClick!(null!);
    }

    private static void ClickButtonByRole(AwSettingsView view, string role)
    {
        var page = view.BuildSearchPageForTest();
        var btn = Assert.IsType<Div>(FindByRole(page, role));
        Assert.NotNull(btn.OnClick);
        btn.OnClick!(null!);
    }

    private static void SelectStartupScope(AwSettingsView view, string value)
    {
        var pageBefore = view.BuildSearchPageForTest();
        var trigger = Assert.IsType<Div>(FindByRole(pageBefore, "dropdown-trigger:search-index-scope"));
        Assert.NotNull(trigger.OnClick);
        trigger.OnClick!(null!);

        var pageOpen = view.BuildSearchPageForTest();
        var option = FindAllByRole(pageOpen, "dropdown-option:search-index-scope")
            .OfType<Div>()
            .FirstOrDefault(el => string.Equals(el.Attributes["data-value"], value, StringComparison.Ordinal));
        Assert.NotNull(option);
        Assert.NotNull(option!.OnClick);
        option.OnClick!(null!);
    }

    private static ServiceProvider BuildTestServiceProvider(
        ISettingsService settings,
        IGlobalSearchScopeService scopeSvc,
        AwSearchIndexBackendHooks? hooks = null,
        ISearchBackendStatusProvider? backendStatus = null,
        IExternalFilenameIndex? everything = null,
        INtfsIndexProvider? ntfs = null,
        Action? onSearchIndexerResolved = null,
        Action? onMxiResolved = null)
    {
        var sc = new ServiceCollection();
        sc.AddSingleton(settings);
        sc.AddSingleton(scopeSvc);
        if (backendStatus != null) sc.AddSingleton(backendStatus);
        if (everything != null) sc.AddSingleton(everything);
        if (ntfs != null) sc.AddSingleton(ntfs);
        if (hooks != null)
            sc.AddSingleton(sp => new AwSearchIndexSettingsCoordinator(sp, hooks));
        if (onSearchIndexerResolved != null)
        {
            sc.AddSingleton<SearchIndexer>(_ =>
            {
                onSearchIndexerResolved();
                throw new InvalidOperationException("SearchIndexer must not be eagerly resolved.");
            });
        }
        if (onMxiResolved != null)
        {
            sc.AddSingleton<MxiFileIndexStore>(_ =>
            {
                onMxiResolved();
                throw new InvalidOperationException("MxiFileIndexStore must not be eagerly resolved.");
            });
        }
        return sc.BuildServiceProvider();
    }

    [Fact]
    public async Task Defaults_DisabledAndCustom_HidesScopeRow_AndNeverResolvesIndexersEagerly()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        var searchIndexerResolves = 0;
        var mxiResolves = 0;
        var toasts = new ConcurrentQueue<(string Msg, string Kind)>();

        using var sp = BuildTestServiceProvider(
            settings,
            scopeSvc,
            hooks: new AwSearchIndexBackendHooks
            {
                DirectoryExists = _ => false,
                IsSearchIndexerInitialized = () => false,
                ShowToast = (msg, kind) => toasts.Enqueue((msg, kind))
            },
            onSearchIndexerResolved: () => Interlocked.Increment(ref searchIndexerResolves),
            onMxiResolved: () => Interlocked.Increment(ref mxiResolves));

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search");
        await view.WaitSearchIndexOperationsForTestAsync();

        var page = view.BuildSearchPageForTest();
        Assert.False(SearchIndexSettings.IsEnabled(settings));
        Assert.Equal(StartupIndexScope.Custom, SearchIndexSettings.GetScope(settings));
        Assert.False(FindStartupToggle(page).IsChecked);
        Assert.Null(FindByRole(page, "search-index-scope-row"));

        var indexNowBtn = Assert.IsType<Div>(FindByRole(page, "search-index-now-btn"));
        Assert.Equal("false", indexNowBtn.Attributes["data-enabled"]);
        Assert.Null(indexNowBtn.OnClick);
        Assert.Null(FindByRole(page, "search-index-stop-btn"));

        Assert.Equal(0, searchIndexerResolves);
        Assert.Equal(0, mxiResolves);
        Assert.Empty(toasts);
        view.UnmountForTest();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ToggleEnableAndManualRefresh_EmptyOrMissingCustomRoots_ZeroResolveZeroStartNoFakeToast(bool includeMissingCustomFolder)
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        if (includeMissingCustomFolder)
            scopeSvc.SetCustomFolders(["/fake/nonexistent-folder"]);

        var searchIndexerResolves = 0;
        var mxiResolves = 0;
        var toasts = new ConcurrentQueue<(string Msg, string Kind)>();

        using var sp = BuildTestServiceProvider(
            settings,
            scopeSvc,
            hooks: new AwSearchIndexBackendHooks
            {
                DirectoryExists = _ => false,
                IsSearchIndexerInitialized = () => false,
                GetDefaultStartupRoots = () => throw new InvalidOperationException("Must never fall back to default/home roots!"),
                ShowToast = (msg, kind) => toasts.Enqueue((msg, kind))
            },
            onSearchIndexerResolved: () => Interlocked.Increment(ref searchIndexerResolves),
            onMxiResolved: () => Interlocked.Increment(ref mxiResolves));

        var coordinator = sp.GetRequiredService<AwSearchIndexSettingsCoordinator>();
        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search");
        await view.WaitSearchIndexOperationsForTestAsync();

        // Click toggle false -> true via actual UI callback.
        ClickStartupToggle(view);
        await view.WaitSearchIndexOperationsForTestAsync();

        Assert.True(SearchIndexSettings.IsEnabled(settings));
        Assert.Equal(StartupIndexScope.Custom, SearchIndexSettings.GetScope(settings));

        var enabledPage = view.BuildSearchPageForTest();
        Assert.NotNull(FindByRole(enabledPage, "search-index-scope-row"));
        var indexNowBtn = Assert.IsType<Div>(FindByRole(enabledPage, "search-index-now-btn"));
        Assert.Equal("false", indexNowBtn.Attributes["data-enabled"]);
        Assert.Null(indexNowBtn.OnClick);
        Assert.Null(FindByRole(enabledPage, "search-index-stop-btn"));

        // Even direct manual refresh invocation must do zero crawl, zero DI resolve, and zero fake toasts.
        await coordinator.RefreshIndexNowAsync();
        await view.WaitSearchIndexOperationsForTestAsync();

        // Disable true -> false when uninitialized must also not resolve indexers.
        ClickStartupToggle(view);
        await view.WaitSearchIndexOperationsForTestAsync();

        Assert.False(SearchIndexSettings.IsEnabled(settings));
        Assert.Null(FindByRole(view.BuildSearchPageForTest(), "search-index-scope-row"));
        Assert.Equal(0, searchIndexerResolves);
        Assert.Equal(0, mxiResolves);
        Assert.Empty(toasts);
        view.UnmountForTest();
    }

    [Fact]
    public async Task ToggleEnable_ExplicitSafeFakeRoots_RoutesToMxi_AndDisableStopsActiveService()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/workspace-a"]);

        var mxiStarts = new List<IReadOnlyList<string>>();
        var mxiStops = 0;
        var mxiStartedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mxiReleaseGate = new TaskCompletionSource<MxiFileIndexStore.MxiRefreshSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelledObserved = false;
        var toasts = new ConcurrentQueue<(string Msg, string Kind)>();

        using var sp = BuildTestServiceProvider(settings, scopeSvc);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, "/fake/workspace-a", StringComparison.Ordinal),
            IsSearchIndexerInitialized = () => false,
            RefreshMxiRootsAsync = async (roots, _, _, ct) =>
            {
                mxiStarts.Add(roots.ToArray());
                mxiStartedGate.TrySetResult();
                using var registration = ct.Register(() =>
                {
                    cancelledObserved = true;
                    mxiReleaseGate.TrySetCanceled(ct);
                });
                return await mxiReleaseGate.Task.ConfigureAwait(false);
            },
            StopMxiIndexing = () => Interlocked.Increment(ref mxiStops),
            ShowToast = (msg, kind) => toasts.Enqueue((msg, kind))
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        // Toggle false -> true starts Mxi for configured safe fake root.
        ClickStartupToggle(view);
        await mxiStartedGate.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Single(mxiStarts);
        Assert.Equal(["/fake/workspace-a"], mxiStarts[0]);

        var busyPage = view.BuildSearchPageForTest();
        Assert.NotNull(FindByRole(busyPage, "search-index-scope-row"));
        Assert.NotNull(FindByRole(busyPage, "search-index-stop-btn"));
        Assert.Equal("false", FindByRole(busyPage, "search-index-now-btn")!.Attributes["data-enabled"]);

        // Toggle true -> false stops active Mxi service and cancels in-flight task.
        ClickStartupToggle(view);
        await view.WaitSearchIndexOperationsForTestAsync();

        Assert.False(SearchIndexSettings.IsEnabled(settings));
        Assert.True(cancelledObserved);
        Assert.True(mxiStops >= 1);
        Assert.Null(FindByRole(view.BuildSearchPageForTest(), "search-index-scope-row"));
        Assert.Null(FindByRole(view.BuildSearchPageForTest(), "search-index-stop-btn"));
        Assert.Empty(toasts);
    }

    [Fact]
    public async Task ManualRefresh_Mxi_UpdatesStatusAndToasts_WithoutFalseSuccess()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/docs"]);

        var snapshotBytes = 0L;
        var nextSummary = new MxiFileIndexStore.MxiRefreshSummary(ReadyRoots: 1, BuiltRoots: 0, UpdatedDirs: 4);
        var throwOnRefresh = false;
        var refreshGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var toasts = new List<(string Msg, string Kind)>();

        using var sp = BuildTestServiceProvider(settings, scopeSvc);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, "/fake/docs", StringComparison.Ordinal),
            IsSearchIndexerInitialized = () => false,
            RefreshMxiRootsAsync = async (roots, _, _, ct) =>
            {
                refreshEntered.TrySetResult();
                await refreshGate.Task.WaitAsync(ct).ConfigureAwait(false);
                if (throwOnRefresh)
                    throw new IOException("simulated mxi error");
                if (nextSummary.ReadyRoots > 0)
                    snapshotBytes = 4096;
                return nextSummary;
            },
            GetMxiSnapshotBytes = p => string.Equals(p, "/fake/docs", StringComparison.Ordinal) ? snapshotBytes : 0,
            ShowToast = (msg, kind) => { lock (toasts) toasts.Add((msg, kind)); }
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        // Click actual "立即索引" button.
        ClickButtonByRole(view, "search-index-now-btn");
        await refreshEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var runningPage = view.BuildSearchPageForTest();
        Assert.Equal("false", FindByRole(runningPage, "search-index-now-btn")!.Attributes["data-enabled"]);
        Assert.NotNull(FindByRole(runningPage, "search-index-stop-btn"));

        refreshGate.SetResult();
        await view.WaitSearchIndexOperationsForTestAsync();

        Assert.Single(toasts);
        Assert.Equal("success", toasts[0].Kind);
        var donePage = view.BuildSearchPageForTest();
        Assert.Equal("true", FindByRole(donePage, "search-index-now-btn")!.Attributes["data-enabled"]);
        Assert.Null(FindByRole(donePage, "search-index-stop-btn"));
        Assert.Contains("4 KB", FindByRole(donePage, "search-index-status")!.Attributes["data-text"]);

        // Zero ready/updated must NOT emit a false success toast.
        toasts.Clear();
        nextSummary = new MxiFileIndexStore.MxiRefreshSummary(ReadyRoots: 0, BuiltRoots: 0, UpdatedDirs: 0);
        ClickButtonByRole(view, "search-index-now-btn");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Empty(toasts);

        // Exception emits an error toast, never a false success toast.
        throwOnRefresh = true;
        ClickButtonByRole(view, "search-index-now-btn");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Single(toasts);
        Assert.Equal("error", toasts[0].Kind);
        Assert.Contains("simulated mxi error", toasts[0].Msg);
    }

    [Fact]
    public async Task SearchIndexerBackend_UsesEnsureRootOnEnable_EnsureIncrementalUpdateOnManualRefresh_AndStopAllRoots()
    {
        var settings = new InMemorySettingsService();
        settings.Set(MxiIndexPolicy.UnifiedMxiSettingKey, false);
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/code"]);

        var ensuredRoots = new List<string>();
        var incrementalRoots = new List<string>();
        var stopCalls = 0;
        var busyRoots = 0;
        var totalRoots = 0;

        using var sp = BuildTestServiceProvider(settings, scopeSvc);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, "/fake/code", StringComparison.Ordinal),
            IsSearchIndexerInitialized = () => totalRoots > 0 || ensuredRoots.Count > 0 || incrementalRoots.Count > 0,
            EnsureSearchIndexerRoot = (root, _) =>
            {
                ensuredRoots.Add(root);
                totalRoots = 1;
            },
            EnsureSearchIndexerIncrementalUpdate = (root, _) =>
            {
                incrementalRoots.Add(root);
                totalRoots = 1;
                busyRoots = 1;
            },
            StopSearchIndexerAllRoots = () =>
            {
                stopCalls++;
                busyRoots = 0;
                totalRoots = 0;
            },
            GetSearchIndexerProgress = () => (totalRoots, busyRoots, 120L, 5L, busyRoots > 0 ? "/fake/code/file.cs" : null, incrementalRoots.Count > 0)
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        // Enable uses EnsureRoot.
        ClickStartupToggle(view);
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(["/fake/code"], ensuredRoots);
        Assert.Empty(incrementalRoots);

        // Manual refresh uses EnsureIncrementalUpdate.
        ClickButtonByRole(view, "search-index-now-btn");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(["/fake/code"], incrementalRoots);

        var busyPage = view.BuildSearchPageForTest();
        Assert.Equal("false", FindByRole(busyPage, "search-index-now-btn")!.Attributes["data-enabled"]);
        Assert.NotNull(FindByRole(busyPage, "search-index-stop-btn"));

        // Clicking Stop invokes StopAllRoots.
        ClickButtonByRole(view, "search-index-stop-btn");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(1, stopCalls);
        Assert.Null(FindByRole(view.BuildSearchPageForTest(), "search-index-stop-btn"));
    }

    [Fact]
    public async Task EverythingBackend_DisablesManualRefresh_AndSkipsLocalCrawl()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/docs"]);

        var backendProvider = new FakeBackendStatusProvider(new ActiveSearchBackendInfo(
            SearchBackendKind.Everything, "1.4.1", "Everything active", false, null, NtfsServiceState.NotSupported, false));
        var mxiCalls = 0;
        var toasts = new List<(string Msg, string Kind)>();

        using var sp = BuildTestServiceProvider(
            settings,
            scopeSvc,
            backendStatus: backendProvider,
            everything: new FakeExternalFilenameIndex(available: true));

        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, "/fake/docs", StringComparison.Ordinal),
            RefreshMxiRootsAsync = (_, _, _, _) =>
            {
                mxiCalls++;
                return Task.FromResult(new MxiFileIndexStore.MxiRefreshSummary(1, 0, 0));
            },
            ShowToast = (m, k) => toasts.Add((m, k))
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        var page = view.BuildSearchPageForTest();
        var indexNowBtn = Assert.IsType<Div>(FindByRole(page, "search-index-now-btn"));
        Assert.Equal("false", indexNowBtn.Attributes["data-enabled"]);
        Assert.Null(indexNowBtn.OnClick);
        Assert.Null(FindByRole(page, "search-index-stop-btn"));
        Assert.Contains("Everything", FindByRole(page, "search-index-status")!.Attributes["data-text"]);

        ClickStartupToggle(view);
        await coordinator.RefreshIndexNowAsync();
        await view.WaitSearchIndexOperationsForTestAsync();

        Assert.Equal(0, mxiCalls);
        Assert.Empty(toasts);
    }

    [Fact]
    public async Task NtfsBackend_RefreshesConfiguredVolumes_ShowsBusyStop_AndNoFalseSuccessOrEmptyFallback()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        var ntfs = new FakeNtfsIndexProvider("/fake/ntfs-a");
        var backendProvider = new FakeBackendStatusProvider(new ActiveSearchBackendInfo(
            SearchBackendKind.NtfsMftUsn, null, "NTFS service", false, null, NtfsServiceState.Running, false));
        var toasts = new List<(string Msg, string Kind)>();

        using var sp = BuildTestServiceProvider(
            settings,
            scopeSvc,
            backendStatus: backendProvider,
            ntfs: ntfs);

        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, "/fake/ntfs-a", StringComparison.Ordinal),
            IsSearchIndexerInitialized = () => false,
            ShowToast = (m, k) => { lock (toasts) toasts.Add((m, k)); }
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        // Empty custom roots with NTFS must NOT fall back to scanning fixed drives.
        Assert.Equal("false", FindByRole(view.BuildSearchPageForTest(), "search-index-now-btn")!.Attributes["data-enabled"]);
        await coordinator.RefreshIndexNowAsync();
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Empty(ntfs.RefreshedVolumes);
        Assert.Empty(toasts);

        // Add safe fake NTFS root via UI and run manual refresh with stop-able gate.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ntfs.OnBuildOrRefreshAsync = async (_, ct) =>
        {
            entered.TrySetResult();
            using var registration = ct.Register(() => gate.TrySetCanceled(ct));
            var ok = await gate.Task.ConfigureAwait(false);
            if (ok) ntfs.SnapshotBytes = 2048;
            return ok;
        };

        var picker = new MaintenanceFakeFolderPicker("/fake/ntfs-a");
        view.StorageProviderOverride = () => picker;
        ClickButtonByRole(view, "search-location-add-btn");
        await view.WaitMaintenanceActionForTestAsync();
        Assert.Equal(1, picker.OpenCalls);
        Assert.True(picker.LastOptions?.AllowMultiple);
        await view.WaitSearchIndexOperationsForTestAsync();

        ClickButtonByRole(view, "search-index-now-btn");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var buildingPage = view.BuildSearchPageForTest();
        Assert.Equal("false", FindByRole(buildingPage, "search-index-now-btn")!.Attributes["data-enabled"]);
        Assert.NotNull(FindByRole(buildingPage, "search-index-stop-btn"));

        gate.SetResult(true);
        await view.WaitSearchIndexOperationsForTestAsync();

        Assert.Single(ntfs.RefreshedVolumes);
        Assert.Equal(1, ntfs.ReleaseCacheCount);
        Assert.Single(toasts);
        Assert.Equal("success", toasts[0].Kind);

        // Failed NTFS refresh must emit error toast (no false success).
        toasts.Clear();
        ntfs.LastError = "volume offline";
        ntfs.OnBuildOrRefreshAsync = (_, _) => Task.FromResult(false);
        ClickButtonByRole(view, "search-index-now-btn");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Single(toasts);
        Assert.Equal("error", toasts[0].Kind);
        Assert.Contains("volume offline", toasts[0].Msg);

        // Clicking Stop during an in-flight NTFS refresh cancels it cleanly without a false toast.
        toasts.Clear();
        var enteredStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateStop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ntfsCancelled = false;
        ntfs.OnBuildOrRefreshAsync = async (_, ct) =>
        {
            enteredStop.TrySetResult();
            using var registration = ct.Register(() =>
            {
                ntfsCancelled = true;
                gateStop.TrySetCanceled(ct);
            });
            return await gateStop.Task.ConfigureAwait(false);
        };
        ClickButtonByRole(view, "search-index-now-btn");
        await enteredStop.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ClickButtonByRole(view, "search-index-stop-btn");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.True(ntfsCancelled);
        Assert.Empty(toasts);
        view.UnmountForTest();
    }

    [Fact]
    public async Task NtfsStop_StaysBusyUntilIgnoredCancellationNativeCallReturns()
    {
        const string root = "/fake/ntfs-stop";
        var settings = new InMemorySettingsService();
        SearchIndexSettings.SetEnabled(settings, true);
        SearchIndexSettings.SetScope(settings, StartupIndexScope.Custom);
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders([root]);
        var ntfs = new FakeNtfsIndexProvider(root);
        var backend = new ActiveSearchBackendInfo(
            SearchBackendKind.NtfsMftUsn, null, "NTFS service", false, null, NtfsServiceState.Running, false);
        var backendProvider = new FakeBackendStatusProvider(backend);
        var toasts = new List<(string Msg, string Kind)>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ntfs.OnBuildOrRefreshAsync = async (_, _) =>
        {
            entered.TrySetResult();
            return await release.Task.ConfigureAwait(false);
        };

        using var sp = BuildTestServiceProvider(
            settings,
            scopeSvc,
            backendStatus: backendProvider,
            ntfs: ntfs);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, root, StringComparison.Ordinal),
            GetCurrentBackendInfo = () => backend,
            IsSearchIndexerInitialized = () => false,
            ShowToast = (m, k) => { lock (toasts) toasts.Add((m, k)); }
        });
        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator,
            IsWindowsPlatformOverride = () => false
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        ClickButtonByRole(view, "search-index-now-btn");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var busySnapshot = coordinator.GetCurrentSnapshot();
        Assert.True(busySnapshot.IsBusy);
        Assert.False(busySnapshot.CanIndexNow);
        Assert.True(busySnapshot.CanStop);

        ClickButtonByRole(view, "search-index-stop-btn");
        var stoppedSnapshot = coordinator.GetCurrentSnapshot();
        Assert.True(stoppedSnapshot.IsBusy);
        Assert.False(stoppedSnapshot.CanIndexNow);
        Assert.True(stoppedSnapshot.CanStop);
        Assert.Equal(LocalizationText.Get("search.status.ntfs_building"), stoppedSnapshot.StatusText);

        var stoppedPage = view.BuildSearchPageForTest();
        Assert.Equal("false", FindByRole(stoppedPage, "search-index-now-btn")!.Attributes["data-enabled"]);
        Assert.NotNull(FindByRole(stoppedPage, "search-index-stop-btn"));
        Assert.Equal(1, ntfs.RefreshedVolumes.Count);

        await coordinator.RefreshIndexNowAsync();
        Assert.Single(ntfs.RefreshedVolumes);

        release.SetResult(true);
        await view.WaitSearchIndexOperationsForTestAsync();

        var idleSnapshot = coordinator.GetCurrentSnapshot();
        Assert.False(idleSnapshot.IsBusy);
        Assert.True(idleSnapshot.CanIndexNow);
        Assert.False(idleSnapshot.CanStop);
        var idlePage = view.BuildSearchPageForTest();
        Assert.Equal("true", FindByRole(idlePage, "search-index-now-btn")!.Attributes["data-enabled"]);
        Assert.Null(FindByRole(idlePage, "search-index-stop-btn"));
        Assert.Empty(toasts);
        view.UnmountForTest();
    }

    [Fact]
    public async Task ScopeChangeAndCustomFolderAddRemove_StopAndRestartWhenEnabled_UsingSafeFakeDefaultRoots()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/a"]);

        var existingDirs = new HashSet<string>(StringComparer.Ordinal) { "/fake/a", "/fake/b" };
        var startedBatches = new List<string[]>();
        var stopCalls = 0;

        using var sp = BuildTestServiceProvider(settings, scopeSvc);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = existingDirs.Contains,
            GetDefaultStartupRoots = () => ["/fake/default-root"],
            IsSearchIndexerInitialized = () => false,
            RefreshMxiRootsAsync = (roots, _, _, _) =>
            {
                startedBatches.Add(roots.ToArray());
                return Task.FromResult(new MxiFileIndexStore.MxiRefreshSummary(roots.Count, 0, 0));
            },
            StopMxiIndexing = () => Interlocked.Increment(ref stopCalls)
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        // Enable startup indexing on /fake/a.
        ClickStartupToggle(view);
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Single(startedBatches);
        Assert.Equal(["/fake/a"], startedBatches[0]);

        // Add /fake/b via UI -> stops and restarts with [/fake/a, /fake/b].
        var picker = new MaintenanceFakeFolderPicker("/fake/b");
        view.StorageProviderOverride = () => picker;
        ClickButtonByRole(view, "search-location-add-btn");
        await view.WaitMaintenanceActionForTestAsync();
        Assert.Equal(1, picker.OpenCalls);
        Assert.True(picker.LastOptions?.AllowMultiple);
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(2, startedBatches.Count);
        Assert.Equal(["/fake/a", "/fake/b"], startedBatches[1]);
        Assert.True(stopCalls >= 1);

        // Remove /fake/a via UI -> stops and restarts with [/fake/b].
        var pageWithTwo = view.BuildSearchPageForTest();
        var selectA = FindAllByRole(pageWithTwo, "search-location-row")
            .OfType<Div>()
            .First(b => string.Equals(b.Attributes["data-path"], "/fake/a", StringComparison.Ordinal));
        selectA.OnClick!(null!);
        var removeA = Assert.IsType<Div>(FindByRole(view.BuildSearchPageForTest(), "search-location-remove-btn"));
        Assert.Equal("/fake/a", removeA.Attributes["data-path"]);
        removeA.OnClick!(null!);
        await view.WaitMaintenanceActionForTestAsync();
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(3, startedBatches.Count);
        Assert.Equal(["/fake/b"], startedBatches[2]);

        // Remove last folder /fake/b -> stops and starts ZERO new crawl.
        var stopsBeforeLastRemove = stopCalls;
        var pageWithOne = view.BuildSearchPageForTest();
        var selectB = FindAllByRole(pageWithOne, "search-location-row").OfType<Div>().Single();
        selectB.OnClick!(null!);
        var removeB = Assert.IsType<Div>(FindByRole(view.BuildSearchPageForTest(), "search-location-remove-btn"));
        Assert.Equal("/fake/b", removeB.Attributes["data-path"]);
        removeB.OnClick!(null!);
        await view.WaitMaintenanceActionForTestAsync();
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(3, startedBatches.Count);
        Assert.True(stopCalls > stopsBeforeLastRemove);

        // Explicitly select Default scope via UI dropdown -> routes to fake default root override (never real Home).
        SelectStartupScope(view, "default");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(StartupIndexScope.Default, SearchIndexSettings.GetScope(settings));
        Assert.Equal(4, startedBatches.Count);
        Assert.Equal(["/fake/default-root"], startedBatches[3]);

        // Switch back to Custom (empty) -> stops and starts ZERO new crawl.
        SelectStartupScope(view, "custom");
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(StartupIndexScope.Custom, SearchIndexSettings.GetScope(settings));
        Assert.Equal(4, startedBatches.Count);
    }

    [Fact]
    public async Task StalePreStartJob_CannotStartStaleRoot_OnDisableScopeChangeOrClose()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/stale"]);

        var existingDirs = new HashSet<string>(StringComparer.Ordinal) { "/fake/stale", "/fake/fresh" };
        var startedRoots = new ConcurrentQueue<string>();
        var filterGates = new ConcurrentQueue<TaskCompletionSource<IReadOnlyList<string>>>();
        var filterEntered = new ConcurrentQueue<TaskCompletionSource>();

        using var sp = BuildTestServiceProvider(settings, scopeSvc);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = existingDirs.Contains,
            IsSearchIndexerInitialized = () => false,
            FilterCrawlRootsAsync = async (roots, _) =>
            {
                // Intentionally ignore ct here to simulate a slow legacy/external probe returning late.
                if (filterEntered.TryDequeue(out var entered))
                    entered.TrySetResult();
                if (filterGates.TryDequeue(out var gate))
                    return await gate.Task.ConfigureAwait(false);
                return roots;
            },
            RefreshMxiRootsAsync = (roots, _, _, _) =>
            {
                foreach (var r in roots) startedRoots.Enqueue(r);
                return Task.FromResult(new MxiFileIndexStore.MxiRefreshSummary(roots.Count, 0, 0));
            }
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        // 1) Disable while pre-start filter is in flight -> stale root must never start.
        var entered1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate1 = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        filterEntered.Enqueue(entered1);
        filterGates.Enqueue(gate1);

        ClickStartupToggle(view);
        await entered1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ClickStartupToggle(view); // disable before filter finishes
        gate1.SetResult(["/fake/stale"]);
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Empty(startedRoots);

        // 2) Replace folder while pre-start filter is in flight -> only fresh root starts.
        var entered2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        filterEntered.Enqueue(entered2);
        filterGates.Enqueue(gate2);

        ClickStartupToggle(view); // re-enable on /fake/stale
        await entered2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        scopeSvc.SetCustomFolders(["/fake/fresh"]);
        _ = coordinator.SyncCustomRootsAsync();
        gate2.SetResult(["/fake/stale"]);
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Equal(["/fake/fresh"], startedRoots.ToArray());

        // 3) Close settings page while pre-start filter is in flight -> stale root must never start.
        while (startedRoots.TryDequeue(out _)) { }
        ClickStartupToggle(view); // disable first
        await view.WaitSearchIndexOperationsForTestAsync();

        var entered3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate3 = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        filterEntered.Enqueue(entered3);
        filterGates.Enqueue(gate3);

        ClickStartupToggle(view); // enable on /fake/fresh
        await entered3.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view.UnmountForTest(); // close settings page before backend start
        gate3.SetResult(["/fake/fresh"]);
        await view.WaitSearchIndexOperationsForTestAsync();
        Assert.Empty(startedRoots);
    }

    [Fact]
    public async Task CloseSettingsPage_DoesNotStopRunningSharedService_OnlyStopsPollingAndClosedViewToasts()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/shared"]);

        var mxiEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mxiRelease = new TaskCompletionSource<MxiFileIndexStore.MxiRefreshSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCalls = 0;
        var mxiTokenCancelled = false;
        var toasts = new List<(string Msg, string Kind)>();

        using var sp = BuildTestServiceProvider(settings, scopeSvc);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, "/fake/shared", StringComparison.Ordinal),
            IsSearchIndexerInitialized = () => false,
            RefreshMxiRootsAsync = async (_, _, _, ct) =>
            {
                mxiEntered.TrySetResult();
                using var registration = ct.Register(() => mxiTokenCancelled = true);
                return await mxiRelease.Task.ConfigureAwait(false);
            },
            StopMxiIndexing = () => Interlocked.Increment(ref stopCalls),
            ShowToast = (m, k) => { lock (toasts) toasts.Add((m, k)); }
        });

        var view = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexStatusPollIntervalMsForTest = 20,
            SearchIndexCoordinatorOverride = coordinator
        };
        await view.WaitSearchIndexOperationsForTestAsync();

        ClickButtonByRole(view, "search-index-now-btn");
        await mxiEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(view.IsSearchStatusPollingForTest);

        // Close Settings page while shared Mxi refresh is already running.
        view.UnmountForTest();

        Assert.False(view.IsSearchStatusPollingForTest);
        Assert.Equal(0, stopCalls);
        Assert.False(mxiTokenCancelled);

        // Complete shared Mxi job after view closed -> no toast to closed view, no crash.
        mxiRelease.SetResult(new MxiFileIndexStore.MxiRefreshSummary(1, 0, 2));
        await coordinator.WaitPendingOperationsAsync();
        Assert.Empty(toasts);
    }

    [Fact]
    public async Task SplitViews_ShareCoordinatorState_AndClosingOnePaneKeepsSharedServiceAndSiblingPaneAlive()
    {
        var settings = new InMemorySettingsService();
        var scopeSvc = new InMemorySearchScopeService();
        scopeSvc.SetCustomFolders(["/fake/split"]);

        var mxiEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var mxiRelease = new TaskCompletionSource<MxiFileIndexStore.MxiRefreshSummary>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCalls = 0;

        using var sp = BuildTestServiceProvider(settings, scopeSvc);
        var coordinator = new AwSearchIndexSettingsCoordinator(sp, new AwSearchIndexBackendHooks
        {
            DirectoryExists = p => string.Equals(p, "/fake/split", StringComparison.Ordinal),
            IsSearchIndexerInitialized = () => false,
            RefreshMxiRootsAsync = async (_, _, _, ct) =>
            {
                mxiEntered.TrySetResult();
                using var registration = ct.Register(() => mxiRelease.TrySetCanceled(ct));
                return await mxiRelease.Task.ConfigureAwait(false);
            },
            StopMxiIndexing = () => Interlocked.Increment(ref stopCalls)
        });

        var viewA = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexStatusPollIntervalMsForTest = 20,
            SearchIndexCoordinatorOverride = coordinator
        };
        var viewB = new AwSettingsView(null!, sp, static () => { }, initialSection: "search")
        {
            SearchIndexStatusPollIntervalMsForTest = 20,
            SearchIndexCoordinatorOverride = coordinator
        };
        await coordinator.WaitPendingOperationsAsync();

        // Toggle ON in split pane A -> split pane B immediately reflects enabled, scope row, busy status, and Stop button.
        ClickStartupToggle(viewA);
        await mxiEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var pageB = viewB.BuildSearchPageForTest();
        Assert.True(FindStartupToggle(pageB).IsChecked);
        Assert.NotNull(FindByRole(pageB, "search-index-scope-row"));
        Assert.Equal("false", FindByRole(pageB, "search-index-now-btn")!.Attributes["data-enabled"]);
        Assert.NotNull(FindByRole(pageB, "search-index-stop-btn"));
        Assert.True(viewA.IsSearchStatusPollingForTest);
        Assert.True(viewB.IsSearchStatusPollingForTest);

        // Close pane A -> shared service stays alive, pane A stops polling, pane B still shows active Stop button.
        viewA.UnmountForTest();
        Assert.False(viewA.IsSearchStatusPollingForTest);
        Assert.Equal(0, stopCalls);
        Assert.NotNull(FindByRole(viewB.BuildSearchPageForTest(), "search-index-stop-btn"));

        // Stop from pane B -> stops shared service and updates pane B.
        ClickButtonByRole(viewB, "search-index-stop-btn");
        await coordinator.WaitPendingOperationsAsync();
        Assert.Equal(1, stopCalls);
        Assert.Null(FindByRole(viewB.BuildSearchPageForTest(), "search-index-stop-btn"));
        Assert.Equal("true", FindByRole(viewB.BuildSearchPageForTest(), "search-index-now-btn")!.Attributes["data-enabled"]);

        // Disable from pane B -> persists disabled and hides scope row.
        ClickStartupToggle(viewB);
        await coordinator.WaitPendingOperationsAsync();
        Assert.False(SearchIndexSettings.IsEnabled(settings));
        Assert.Null(FindByRole(viewB.BuildSearchPageForTest(), "search-index-scope-row"));
        viewB.UnmountForTest();
    }
}
