using System;
using System.IO;
using System.Net.Http;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using MacExplorer.Indexing;
using MacExplorer.Platforms.MacCatalyst.Services;
#if WINDOWS
using MacExplorer.AwAUI.Platform.Windows;
#else
using MacExplorer.Platforms.MacOS;
#endif
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Preview;
using MacExplorer.Services.Search;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacExplorer;

public enum WindowsPreLaunchAction
{
    ContinueNormalStartup,
    RestoreDefaultFileManager,
    RunDelegateExecuteServer,
    ForwardVirtualShellToExplorer,
    ForwardToRunningInstance
}

public sealed class App : Application
{
    public static IServiceProvider Services { get; internal set; } = null!;
    internal const string KeepRunningBackgroundKey = "keep_running_background";
    internal const string ExitBackgroundCliArgument = "--exit-background";
    internal const string RestoreDefaultFileManagerCliArgument = "--restore-default-fm";
    internal const string DelegateExecuteCliArgument = "--delegate-execute";
    internal static bool IsShuttingDown { get; set; }
    internal static bool BrowserLifetimeActive { get; set; }
    internal static bool IsExplicitExitRequested { get; set; }
    internal static bool HasTimedOutShutdownStep { get; private set; }
    internal static bool IsSearchIndexerInitialized { get; private set; }
    internal static bool IsMxiIndexStoreInitialized { get; private set; }
    internal static readonly ClassicDesktopLifetimeAdapter DesktopLifetime = new();
    private static readonly object ShellWindowsGate = new();
    private static readonly List<AwAUI.Views.MainShellView> OpenShellWindows = [];
    private static WeakReference<AwAUI.Views.MainShellView>? _lastActiveShellWindow;
    private static bool _featureUpgradeSubscribed;
    [ThreadStatic]
    private static AwAUI.Views.MainShellView? _scopedUpgradeTargetShell;
    private static FolderTabSession? _pendingRestoredWindowSession;
    private static bool _allowNextShellSessionRestore;
    private static bool _primaryStartupSessionConsumed;
    internal static Func<FolderTabSession, AwAUI.Views.MainShellView?>? OpenRestoredWindowOverride;

    internal readonly record struct InitialShellSessionPlan(
        FolderTabSession? PrimaryTabs,
        FolderWindowSession? SiblingWindows,
        string? FallbackDirectoryPath);

#if WINDOWS
    private static readonly WindowsPlatformModule PlatformModule = new();
#else
    private static readonly MacPlatformModule PlatformModule = new();
#endif
    private static AppFileLoggerProvider? _fileLoggerProvider;

    public App()
    {
        Current = this;
        ApplicationLifetime = DesktopLifetime;
        Name = AppBranding.Name;
    }

    public void InitializeServices()
    {
        StartupProfiler.Mark("app_init_entered", once: true);
#if !WINDOWS
        MacFontTableLifetime.Prepare();
#endif
        Services = ConfigureServices();
        StartupProfiler.Mark("services_configured", once: true);
        FeatureAccess.Current = Services.GetRequiredService<FeatureAccessService>();
        EnsureFeatureUpgradeRoutingRegistered();
        _ = Services.GetRequiredService<ILocalizationService>();
        PlatformModule.OnApplicationInitialized(this);
        Services.GetRequiredService<IThemeService>().Initialize();
        Services.GetRequiredService<IInteractionStyleService>().Initialize();
        Services.GetRequiredService<ITypographyService>().Initialize();
        Services.GetRequiredService<FolderIconStyleService>();
        RegisterOmniboxProviders();
    }

    internal static void RegisterOmniboxProviders()
    {
        OmniboxService.RegisterProvider(new PathOmniboxProvider());
        OmniboxService.RegisterProvider(new CommandOmniboxProvider(
            () => Services.GetRequiredService<Copilot.IAppCapabilityRegistry>()));
        OmniboxService.RegisterProvider(new OmniboxService.LazyOmniboxProvider(
            "Search", 10, () => new SearchOmniboxProvider(
                Services.GetService<IGlobalSearchScopeService>(),
                Services.GetRequiredService<ISearchService>(),
                Services.GetService<ISearchBackendStatusProvider>())));
        OmniboxService.RegisterProvider(new OmniboxService.LazyOmniboxProvider(
            "Pinned folders", 12, () => new PinnedFolderOmniboxProvider(Services.GetService<IPinnedFolderService>())));
        OmniboxService.RegisterProvider(new OmniboxService.LazyOmniboxProvider(
            "Recent", 15, () => new RecentDirectoryOmniboxProvider(Services.GetService<IFrequentFolderService>())));
    }

    internal static bool IsSearchStartupPlanCurrent(ISettingsService? settings, IGlobalSearchScopeService? scopeService,
        StartupIndexScope scope, IReadOnlyList<string> roots)
        => roots.Count > 0 && SearchIndexSettings.IsEnabled(settings)
            && SearchIndexSettings.GetScope(settings) == scope
            && roots.SequenceEqual(SearchIndexSettings.ResolveStartupRoots(settings, scopeService), StringComparer.OrdinalIgnoreCase);

    internal static async Task StartSearchIndexAsync(CancellationToken ct, TimeSpan? delayOverride = null)
    {
        try
        {
            var settings = Services.GetService<ISettingsService>();
            SearchIndexSettings.MigrateLegacyMacOSDefaultIfNeeded(settings);
            if (!SearchIndexSettings.IsEnabled(settings))
                return;

            var delay = delayOverride ?? (RuntimePaths.TestRoot != null ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30));
            await Task.Delay(delay, ct).ConfigureAwait(false);
            if (!SearchIndexSettings.IsEnabled(settings))
                return;

            var scopeService = Services.GetService<IGlobalSearchScopeService>();
            var scope = SearchIndexSettings.GetScope(settings);
            var roots = SearchIndexSettings.ResolveStartupRoots(settings, scopeService);
            if (roots.Count == 0) return;
            var rootsToCrawl = MacExplorer.Services.Search.SearchBackendRoutingHelper.FilterSqliteCrawlRoots(
                roots,
                Services.GetService<MacExplorer.Services.Search.IExternalFilenameIndex>(),
                Services.GetService<MacExplorer.Services.Search.INtfsIndexProvider>());
            if (rootsToCrawl.Count == 0 || !IsSearchStartupPlanCurrent(settings, scopeService, scope, roots))
                return;

            var includeHiddenFolders = !(settings?.Get("HideDotFolders", true) ?? true);
            if (MxiIndexPolicy.IsUnifiedMxiEnabled(settings) && Services.GetService<MxiFileIndexStore>() is { } store)
            {
                await store.RefreshRootsAsync(rootsToCrawl, includeHiddenFolders, true, ct).ConfigureAwait(false);
                return;
            }
            var indexer = Services.GetRequiredService<SearchIndexer>();
            foreach (var root in rootsToCrawl)
            {
                ct.ThrowIfCancellationRequested();
                if (!IsSearchStartupPlanCurrent(settings, scopeService, scope, roots)) return;
                indexer.EnsureRoot(root, includeHiddenFolders);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Services.GetService<ILogger<App>>()?.LogError(ex, "Search index startup failed"); }
    }

    public static void ShowAboutWindow()
        => (DesktopLifetime.MainWindow as Views.MainWindow)?.OpenSettings("about");

    internal static Func<string, Task<bool>>? OnRevealPathInMainWindow;
    internal static Action<string, bool>? OnExternalLaunchTarget;
    internal static Func<string[], bool>? ForwardVirtualShellArgumentOverride;
    internal static Action<Window>? MainWindowActivatedOverride;
    internal static Action<IntPtr>? BringWindowToFrontOverride;

    public static Window? ShowMainWindow()
    {
        var window = ResolveMainWindow();
        if (window == null)
            return BrowserLifetimeActive && !IsExplicitExitRequested && !IsShuttingDown
                ? OpenRestorableWindow() : null;

        AttachFallbackAwWindowIfNeeded(window);

        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        if (!window.IsVisible)
            window.Show();
        window.Activate();

        BringMainWindowToFront(window);
        MainWindowActivatedOverride?.Invoke(window);
        return window;
    }

    private static Window? OpenRestorableWindow()
    {
        var previous = _allowNextShellSessionRestore;
        _allowNextShellSessionRestore = true;
        try { return AwAUI.Services.AwBrowserWindows.Open(); }
        finally { _allowNextShellSessionRestore = previous; }
    }

    public static Views.MainWindow? OpenNewWindow(string? path = null)
    {
        if (BrowserLifetimeActive || AwAUI.Services.AwBrowserWindows.OpenCount > 0)
            return AwAUI.Services.AwBrowserWindows.Open(path);
        var window = ShowMainWindow() as Views.MainWindow ?? DesktopLifetime.MainWindow as Views.MainWindow;
        if (window != null && !string.IsNullOrWhiteSpace(path))
            _ = window.OpenNewTabAsync(path);
        return window;
    }

    public static Task<bool> RevealPathInMainWindowAsync(string path)
        => OnRevealPathInMainWindow != null ? OnRevealPathInMainWindow(path) : Task.FromResult(false);

    internal static void RegisterShellWindow(AwAUI.Views.MainShellView shell)
    {
        if (shell == null) return;
        lock (ShellWindowsGate)
        {
            if (!OpenShellWindows.Contains(shell))
                OpenShellWindows.Add(shell);
            if (!IsShuttingDown)
                EnsureFeatureUpgradeRoutingRegisteredLocked();
        }
    }

    internal static void UnregisterShellWindow(AwAUI.Views.MainShellView shell)
    {
        if (shell == null) return;
        lock (ShellWindowsGate)
        {
            OpenShellWindows.Remove(shell);
            if (_lastActiveShellWindow?.TryGetTarget(out var last) == true && ReferenceEquals(last, shell))
                _lastActiveShellWindow = null;
            if (OpenShellWindows.Count == 0)
                UnregisterFeatureUpgradeRoutingLocked();
        }
    }

    internal static void RecordActiveShellWindow(AwAUI.Views.MainShellView shell)
    {
        if (shell == null) return;
        lock (ShellWindowsGate)
        {
            if (!OpenShellWindows.Contains(shell))
                OpenShellWindows.Add(shell);
            _lastActiveShellWindow = new WeakReference<AwAUI.Views.MainShellView>(shell);
            if (!IsShuttingDown)
                EnsureFeatureUpgradeRoutingRegisteredLocked();
        }
    }

    internal static bool IsFeatureUpgradeRoutingRegisteredForTests
    {
        get
        {
            lock (ShellWindowsGate)
                return _featureUpgradeSubscribed;
        }
    }

    internal static void EnsureFeatureUpgradeRoutingRegistered()
    {
        lock (ShellWindowsGate)
        {
            if (!IsShuttingDown)
                EnsureFeatureUpgradeRoutingRegisteredLocked();
        }
    }

    internal static void UnregisterFeatureUpgradeRouting()
    {
        lock (ShellWindowsGate)
            UnregisterFeatureUpgradeRoutingLocked();
    }

    private static void EnsureFeatureUpgradeRoutingRegisteredLocked()
    {
        if (_featureUpgradeSubscribed) return;
        FeatureAccess.UpgradeRequested += OnFeatureUpgradeRequested;
        _featureUpgradeSubscribed = true;
    }

    private static void UnregisterFeatureUpgradeRoutingLocked()
    {
        if (!_featureUpgradeSubscribed) return;
        FeatureAccess.UpgradeRequested -= OnFeatureUpgradeRequested;
        _featureUpgradeSubscribed = false;
    }

    private static bool IsShellEligibleForUpgradeLocked(AwAUI.Views.MainShellView shell)
        => OpenShellWindows.Contains(shell)
           && !shell.IsClosingForSession
           && !shell.IsHiddenForTrayResident;

    internal static AwAUI.Views.MainShellView? ResolveFeatureUpgradeTargetShell(
        AwAUI.Views.MainShellView? preferred = null)
    {
        if (IsShuttingDown)
            return null;

        lock (ShellWindowsGate)
        {
            if (preferred != null)
                return IsShellEligibleForUpgradeLocked(preferred) ? preferred : null;

            AwAUI.Views.MainShellView? lastActive = null;
            if (_lastActiveShellWindow?.TryGetTarget(out var candidateLastActive) == true
                && IsShellEligibleForUpgradeLocked(candidateLastActive))
            {
                lastActive = candidateLastActive;
                if (lastActive.IsWindowActiveForSession)
                    return lastActive;
            }

            for (var i = OpenShellWindows.Count - 1; i >= 0; i--)
            {
                var candidate = OpenShellWindows[i];
                if (IsShellEligibleForUpgradeLocked(candidate) && candidate.IsWindowActiveForSession)
                    return candidate;
            }

            if (lastActive != null)
                return lastActive;

            for (var i = OpenShellWindows.Count - 1; i >= 0; i--)
            {
                var candidate = OpenShellWindows[i];
                if (IsShellEligibleForUpgradeLocked(candidate))
                    return candidate;
            }
        }

        return null;
    }

    internal static bool TryUseFeatureForShell(AwAUI.Views.MainShellView shell, PremiumFeature feature)
    {
        if (FeatureAccess.CanUse(feature))
            return true;
        if (shell == null || IsShuttingDown || FeatureAccess.Current?.Snapshot.State == FeatureAccessState.Initializing)
            return false;

        bool eligible;
        lock (ShellWindowsGate)
            eligible = IsShellEligibleForUpgradeLocked(shell);
        if (!eligible)
            return false;

        var previousTarget = _scopedUpgradeTargetShell;
        _scopedUpgradeTargetShell = shell;
        try
        {
            return FeatureAccess.TryUse(feature);
        }
        finally
        {
            _scopedUpgradeTargetShell = previousTarget;
        }
    }

    private static void OnFeatureUpgradeRequested(PremiumFeature feature)
    {
        if (IsShuttingDown || FeatureAccess.Current?.Snapshot.State == FeatureAccessState.Initializing)
            return;

        var preferredTarget = _scopedUpgradeTargetShell;
        if (Dispatcher.UIThread.CheckAccess())
        {
            DispatchFeatureUpgradeOnUiThread(feature, preferredTarget);
            return;
        }

        Dispatcher.UIThread.Post(() => DispatchFeatureUpgradeOnUiThread(feature, preferredTarget));
    }

    private static void DispatchFeatureUpgradeOnUiThread(
        PremiumFeature feature,
        AwAUI.Views.MainShellView? preferredTarget)
    {
        if (IsShuttingDown || FeatureAccess.Current?.Snapshot.State == FeatureAccessState.Initializing)
            return;

        var target = ResolveFeatureUpgradeTargetShell(preferredTarget);
        target?.RequestSubscription(feature);
    }

    internal static InitialShellSessionPlan ResolveInitialSessionForShell(
        ISettingsService? settings,
        string? initialPath,
        bool isAutomatedMode,
        bool? allowSessionRestoreOverride = null,
        FolderTabSession? explicitSession = null,
        Func<string, bool>? canRestore = null,
        Func<string?>? fallbackDirectoryProvider = null)
    {
        if (explicitSession != null)
            return new InitialShellSessionPlan(explicitSession, SiblingWindows: null, FallbackDirectoryPath: null);

        if (_pendingRestoredWindowSession is { } staged)
        {
            _pendingRestoredWindowSession = null;
            return new InitialShellSessionPlan(staged, SiblingWindows: null, FallbackDirectoryPath: null);
        }

        if (isAutomatedMode)
            return default;

        if (!string.IsNullOrWhiteSpace(initialPath))
        {
            if (allowSessionRestoreOverride == null && !BrowserLifetimeActive && !_primaryStartupSessionConsumed)
                _primaryStartupSessionConsumed = true;
            return default;
        }

        bool canRestoreOnOpen;
        if (allowSessionRestoreOverride.HasValue)
        {
            canRestoreOnOpen = allowSessionRestoreOverride.Value;
        }
        else if (_allowNextShellSessionRestore)
        {
            _allowNextShellSessionRestore = false;
            canRestoreOnOpen = true;
        }
        else if (!BrowserLifetimeActive && !_primaryStartupSessionConsumed && AwAUI.Services.AwBrowserWindows.OpenCount == 0)
        {
            _primaryStartupSessionConsumed = true;
            canRestoreOnOpen = true;
        }
        else
        {
            canRestoreOnOpen = false;
        }

        if (!canRestoreOnOpen || !AwAUI.Services.TabGroupCoordinator.IsSessionRestoreEnabled(settings))
            return default;

        var windows = AwAUI.Services.TabGroupCoordinator.RestoreWindowSession(settings, canRestore);
        if (windows != null && windows.Windows.Length > 0)
        {
            var selectedIndex = Math.Clamp(windows.SelectedWindowIndex, 0, windows.Windows.Length - 1);
            var primary = windows.Windows[selectedIndex];
            var siblings = windows.Windows.Length > 1 ? windows : null;
            return new InitialShellSessionPlan(primary, siblings, FallbackDirectoryPath: null);
        }

        var fallback = fallbackDirectoryProvider?.Invoke();
        return new InitialShellSessionPlan(null, null, fallback);
    }

    internal static void ShowRestoredFolderWindows(FolderWindowSession session, AwAUI.Views.MainShellView? primaryShell = null)
    {
        if (session == null || session.Windows.Length <= 1 || IsShuttingDown)
            return;

        var selectedIndex = Math.Clamp(session.SelectedWindowIndex, 0, session.Windows.Length - 1);
        var openedAny = false;
        for (var i = 0; i < session.Windows.Length; i++)
        {
            if (i == selectedIndex) continue;
            var windowSession = session.Windows[i];
            if (windowSession.Paths.Length == 0) continue;

            if (OpenRestoredWindowOverride != null)
            {
                if (OpenRestoredWindowOverride(windowSession) != null)
                    openedAny = true;
                continue;
            }

            var previousPending = _pendingRestoredWindowSession;
            _pendingRestoredWindowSession = windowSession;
            try
            {
                if (AwAUI.Services.AwBrowserWindows.Open(null) != null)
                    openedAny = true;
            }
            finally
            {
                _pendingRestoredWindowSession = previousPending;
            }
        }

        if (openedAny && primaryShell != null && !IsShuttingDown)
            primaryShell.ReactivateAfterSiblingRestore();
    }

    internal static void SaveFolderTabSession(ISettingsService? settingsOverride = null)
    {
        AwAUI.Views.MainShellView[] windows;
        AwAUI.Views.MainShellView? lastActive = null;
        lock (ShellWindowsGate)
        {
            windows = OpenShellWindows
                .Where(window => !window.IsClosingForSession && !window.IsHiddenForTrayResident)
                .ToArray();
            _lastActiveShellWindow?.TryGetTarget(out lastActive);
        }

        if (windows.Length == 0)
            return; // Keep the last individually closed window when quitting without windows.

        var active = Array.FindLastIndex(windows, window => window.IsWindowActiveForSession);
        if (active < 0 && lastActive != null)
            active = Array.IndexOf(windows, lastActive);

        SaveFolderWindowSession(
            AwAUI.Services.TabGroupCoordinator.CaptureWindowSession(
                windows.Select(window => window.CaptureFolderTabs()),
                active >= 0 ? active : windows.Length - 1),
            settingsOverride);
    }

    internal static void SaveLastWindowFolderTabs(AwAUI.Views.MainShellView window, ISettingsService? settingsOverride = null)
    {
        if (window == null || IsShuttingDown || IsExplicitExitRequested)
            return;

        bool isLastWindow;
        lock (ShellWindowsGate)
        {
            isLastWindow = OpenShellWindows.All(candidate =>
                ReferenceEquals(candidate, window) || candidate.IsClosingForSession || candidate.IsHiddenForTrayResident);
        }

        if (isLastWindow)
            SaveFolderWindowSession(
                AwAUI.Services.TabGroupCoordinator.CaptureWindowSession([window.CaptureFolderTabs()], 0),
                settingsOverride);
    }

    private static void SaveFolderWindowSession(FolderWindowSession session, ISettingsService? settingsOverride = null)
    {
        try
        {
            var settings = settingsOverride ?? Services?.GetService<ISettingsService>();
            if (settings != null)
                AwAUI.Services.TabGroupCoordinator.SaveWindowSession(settings, session);
        }
        catch (Exception ex)
        {
            Services?.GetService<ILogger<App>>()?.LogWarning(ex, "Could not save folder tabs before closing");
        }
    }

    internal static void ResetSessionStateForTests()
    {
        lock (ShellWindowsGate)
        {
            OpenShellWindows.Clear();
            _lastActiveShellWindow = null;
            UnregisterFeatureUpgradeRoutingLocked();
        }
        _pendingRestoredWindowSession = null;
        _allowNextShellSessionRestore = false;
        _primaryStartupSessionConsumed = false;
        OpenRestoredWindowOverride = null;
    }

    internal static void BeginShutdown()
    {
        if (!IsShuttingDown)
            SaveFolderTabSession();
        IsShuttingDown = true;
        UnregisterFeatureUpgradeRouting();
    }

    internal static void RequestExplicitExit()
    {
        if (!IsShuttingDown)
            SaveFolderTabSession();
        IsExplicitExitRequested = true;
        if (BrowserLifetimeActive)
        {
            AwAUI.Services.AwBrowserWindows.RequestCloseAll();
            return;
        }
        if (DesktopLifetime.ShutdownAction != null)
        {
            DesktopLifetime.Shutdown(0);
            return;
        }
        if (DesktopLifetime.MainWindow is { AwWindow: not null } window)
            window.Close();
    }

    internal static void ReleaseWindowsIntegration()
    {
#if WINDOWS
        try
        {
            if (Services?.GetService<IDefaultAppService>() is IDisposable disposable)
                disposable.Dispose();
        }
        catch { }
#endif
    }

    internal static bool ShouldBypassWindowsIntegration(string[]? args, string? testRoot = null, string? benchIpcDir = null)
    {
        if (!string.IsNullOrEmpty(testRoot) || !string.IsNullOrEmpty(benchIpcDir))
            return true;
        if (args == null || args.Length == 0)
            return false;
        return Array.Exists(args, static a =>
            string.Equals(a, "--di-smoke", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "--verify-interactions", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "--smoke-capture", StringComparison.OrdinalIgnoreCase)
            || string.Equals(a, "--real-test-ipc", StringComparison.OrdinalIgnoreCase));
    }

    internal static WindowsPreLaunchAction ClassifyWindowsPreLaunch(string[]? args, bool bypassSingleInstance)
    {
        if (args is { Length: 1 }
            && string.Equals(args[0]?.Trim(), RestoreDefaultFileManagerCliArgument, StringComparison.OrdinalIgnoreCase))
        {
            return WindowsPreLaunchAction.RestoreDefaultFileManager;
        }

        if (args is { Length: > 0 }
            && Array.Exists(args, static a => string.Equals(a?.Trim(), DelegateExecuteCliArgument, StringComparison.OrdinalIgnoreCase)))
        {
            return WindowsPreLaunchAction.RunDelegateExecuteServer;
        }

        if (args is { Length: 1 } && IsWindowsVirtualShellTarget(args[0]))
            return WindowsPreLaunchAction.ForwardVirtualShellToExplorer;

        if (!bypassSingleInstance)
            return WindowsPreLaunchAction.ForwardToRunningInstance;

        return WindowsPreLaunchAction.ContinueNormalStartup;
    }

    internal static bool IsWindowsHomeShellTarget(string? value)
    {
#if WINDOWS
        return Platforms.Windows.Services.WindowsDefaultAppService.IsHomeShellTarget(value);
#else
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var trimmed = value.Trim().Trim('"');
        return trimmed.Equals("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("::{679F85CB-0220-4080-B29B-5540CC05AAB6}", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("shell:MyComputerFolder", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("shell:HomeFolder", StringComparison.OrdinalIgnoreCase);
#endif
    }

    internal static bool IsWindowsVirtualShellTarget(string? value)
    {
#if WINDOWS
        return !string.IsNullOrWhiteSpace(value)
            && Platforms.Windows.Services.WindowsDefaultAppService.IsVirtualShellTarget(value);
#else
        if (string.IsNullOrWhiteSpace(value))
            return false;
        var trimmed = value.Trim().Trim('"');
        if (IsWindowsHomeShellTarget(trimmed))
            return false;
        return trimmed.StartsWith("::{", StringComparison.Ordinal)
            || trimmed.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("search-ms:", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase);
#endif
    }

    internal static bool TryNormalizeVirtualPath(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.Trim().Trim('"');
        if (string.Equals(trimmed, VirtualPath.Home, StringComparison.OrdinalIgnoreCase))
        {
            normalized = VirtualPath.Home;
            return true;
        }
        if (string.Equals(trimmed, VirtualPath.Network, StringComparison.OrdinalIgnoreCase))
        {
            normalized = VirtualPath.Network;
            return true;
        }
        if (string.Equals(trimmed, VirtualPath.Disks, StringComparison.OrdinalIgnoreCase))
        {
            normalized = VirtualPath.Disks;
            return true;
        }
        if (string.Equals(trimmed, VirtualPath.Git, StringComparison.OrdinalIgnoreCase))
        {
            normalized = VirtualPath.Git;
            return true;
        }
        if (string.Equals(trimmed, VirtualPath.Settings, StringComparison.OrdinalIgnoreCase))
        {
            normalized = VirtualPath.Settings;
            return true;
        }
        if (trimmed.StartsWith(VirtualPath.AiPrefix, StringComparison.Ordinal)
            || trimmed.StartsWith(VirtualPath.ArchivePrefix, StringComparison.Ordinal)
            || VirtualPath.IsRemotePath(trimmed)
            || VirtualPath.IsPluginPath(trimmed))
        {
            normalized = trimmed;
            return true;
        }

        return false;
    }

    internal static (string? Path, bool RevealInParent) ParseWindowsLaunchTarget(string[]? args)
    {
        if (args == null || args.Length == 0)
            return (null, false);

        for (var i = 0; i < args.Length; i++)
        {
            var raw = args[i]?.Trim();
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            if (string.Equals(raw, "--smoke-capture", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw, "--real-test-ipc", StringComparison.OrdinalIgnoreCase))
            {
                i++;
                continue;
            }

            if (raw.StartsWith("/select,", StringComparison.OrdinalIgnoreCase)
                || raw.StartsWith("--select=", StringComparison.OrdinalIgnoreCase))
            {
                var sep = raw.StartsWith("/select,", StringComparison.OrdinalIgnoreCase) ? 8 : 9;
                var candidate = raw[sep..].Trim().Trim('"');
                if (!string.IsNullOrEmpty(candidate) && (File.Exists(candidate) || Directory.Exists(candidate)))
                    return (Path.GetFullPath(candidate), true);
                continue;
            }

            if ((raw.Equals("/select", StringComparison.OrdinalIgnoreCase)
                 || raw.Equals("--select", StringComparison.OrdinalIgnoreCase))
                && i + 1 < args.Length)
            {
                var candidate = args[++i]?.Trim().Trim('"');
                if (!string.IsNullOrEmpty(candidate) && (File.Exists(candidate) || Directory.Exists(candidate)))
                    return (Path.GetFullPath(candidate), true);
                continue;
            }

            if (raw.StartsWith("--", StringComparison.Ordinal))
                continue;

            if (IsWindowsHomeShellTarget(raw))
                return (VirtualPath.Home, false);

            if (IsWindowsVirtualShellTarget(raw))
                continue;

            if (TryNormalizeVirtualPath(raw, out var virtualPath))
                return (virtualPath, false);

            var cleaned = raw.Trim('"');
            if (Directory.Exists(cleaned))
                return (Path.GetFullPath(cleaned), false);
            if (File.Exists(cleaned))
                return (Path.GetFullPath(cleaned), true);
        }

        return (null, false);
    }

    internal static bool TryForwardVirtualShellArgs(string[]? args)
    {
        if (args is not { Length: 1 } || string.IsNullOrWhiteSpace(args[0]))
            return false;

        if (!IsWindowsVirtualShellTarget(args[0]))
            return false;

        if (ForwardVirtualShellArgumentOverride != null)
            return ForwardVirtualShellArgumentOverride(args);

#if WINDOWS
        return Platforms.Windows.Services.WindowsDefaultAppService.TryForwardVirtualShellArgument(args);
#else
        return true;
#endif
    }

    internal static void HandleWindowsLaunchArgs(string[]? args)
    {
        var safeArgs = args ?? [];
        StartupProfiler.Mark("tray_summon_received");

        if (TryForwardVirtualShellArgs(safeArgs))
            return;

        if (Dispatcher.UIThread.CheckAccess())
            DispatchWindowsLaunchArgsOnUiThread(safeArgs);
        else
            Dispatcher.UIThread.Post(() => DispatchWindowsLaunchArgsOnUiThread(safeArgs));
    }

    internal static void DispatchWindowsLaunchArgsOnUiThread(string[] args)
    {
        try
        {
            if (IsShuttingDown)
                return;

            if (Array.Exists(args, static a => string.Equals(a, ExitBackgroundCliArgument, StringComparison.OrdinalIgnoreCase)))
            {
                RequestExplicitExit();
                return;
            }

            var (path, revealInParent) = ParseWindowsLaunchTarget(args);
            var window = ShowMainWindow();
            if (window == null && OnExternalLaunchTarget == null && OnRevealPathInMainWindow == null)
                return;

            if (string.IsNullOrEmpty(path))
                return;

            HandOffLaunchTarget(window, path, revealInParent);
        }
        catch { }
    }

    private static void HandOffLaunchTarget(Window? window, string path, bool revealInParent)
    {
        if (TryNormalizeVirtualPath(path, out var virtualPath))
        {
            if (VirtualPath.IsHomePath(virtualPath))
            {
                if (OnExternalLaunchTarget != null)
                    OnExternalLaunchTarget(VirtualPath.Home, false);
                else if (window is Views.MainWindow homeWindow)
                    _ = homeWindow.OpenNewTabAsync(VirtualPath.Home);
                return;
            }

            if (window is Views.MainWindow virtualWindow)
                _ = virtualWindow.OpenNewTabAsync(virtualPath);
            else
                OnExternalLaunchTarget?.Invoke(virtualPath, false);
            return;
        }

        if (revealInParent)
        {
            if (OnExternalLaunchTarget != null)
            {
                OnExternalLaunchTarget(path, true);
                return;
            }

            if (OnRevealPathInMainWindow != null)
            {
                _ = RevealPathInMainWindowAsync(path);
                return;
            }

            if (window is Views.MainWindow revealFallbackWindow)
            {
                var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
                    _ = revealFallbackWindow.OpenNewTabAsync(parent);
            }
            return;
        }

        if (OnExternalLaunchTarget != null)
            OnExternalLaunchTarget(path, false);
        else if (window is Views.MainWindow tabWindow)
            _ = tabWindow.OpenNewTabAsync(path);
    }

    private static Window? ResolveMainWindow()
    {
        var windows = DesktopLifetime.WindowList;
        Window? active = null;
        Window? visible = null;
        Window? fallback = null;
        for (var i = windows.Count - 1; i >= 0; i--)
        {
            var candidate = windows[i];
            if (candidate is Views.MainWindow)
            {
                if (active == null && candidate.IsActive) active = candidate;
                if (visible == null && candidate.IsVisible) visible = candidate;
                fallback ??= candidate;
            }
        }
        return active ?? visible ?? DesktopLifetime.MainWindow ?? fallback;
    }

    private static void AttachFallbackAwWindowIfNeeded(Window window)
    {
        if (window.AwWindow == null
            && ReferenceEquals(window, DesktopLifetime.MainWindow)
            && Avalonia.Platform.Storage.AwHostBridge.MainWindow is { } awWindow)
        {
            window.AttachAwWindow(awWindow);
        }
    }

    private static void BringMainWindowToFront(Window window)
    {
        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
#if WINDOWS
        if (hwnd == IntPtr.Zero && window.AwWindow != null)
        {
            try { hwnd = System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle; }
            catch { hwnd = IntPtr.Zero; }
        }
#endif
        if (hwnd == IntPtr.Zero)
            return;

        if (BringWindowToFrontOverride != null)
        {
            BringWindowToFrontOverride(hwnd);
            return;
        }

#if WINDOWS
        Platforms.Windows.Native.WindowsWinEHook.BringWindowToFront(hwnd);
#endif
    }

    public static void CloseDatabaseConnections()
    {
        if (Services == null) return;
        Type[] dbServices =
        [
            typeof(ISettingsService), typeof(IFileTagService), typeof(IAiTagService),
            typeof(IFrequentFolderService), typeof(IOpenWithAppService),
            typeof(IPinnedFolderService), typeof(IRatingService)
        ];
        foreach (var type in dbServices)
        {
            try { (Services.GetService(type) as IDisposable)?.Dispose(); } catch { }
        }
    }

    private static IServiceProvider ConfigureServices()
    {
        DirectoryAccess.PrepareSandboxTestProfile();
        RuntimePaths.PrepareTestRoot();
        ApplicationDataMigration.Prepare();
        _ = DirectoryAccess.Current;

        var services = new ServiceCollection();
        PlatformModule.RegisterPlatformServices(services);

        var indexConfig = new IndexConfiguration();
        var databaseExistedBeforeStartup = File.Exists(indexConfig.DatabasePath);
        services.AddSingleton(indexConfig);
        services.AddSingleton(_ => new ApplicationStorageMaintenance());
        services.AddSingleton(sp =>
        {
            var factory = new DatabaseConnectionFactory(indexConfig.DatabasePath);
            SqliteSchema.EnsureInitialized(factory);
            return factory;
        });
        services.AddSingleton<IRemoteConnectionService>(sp => new RemoteConnectionService(
            sp.GetService<ILogger<RemoteConnectionService>>())
        {
            ConfirmHostKeyAsync = Views.Dialogs.SftpHostKeyConsent.ConfirmAsync,
            RequestPrivateKeyPassphraseAsync = Views.Dialogs.SftpPrivateKeyConsent.RequestAsync
        });
        services.AddSingleton<INetworkMountService, NetworkMountService>();
        services.AddSingleton<IServerConnectionCoordinator, ServerConnectionCoordinator>();
        services.AddSingleton<INetworkDiscoveryService, NetworkDiscoveryService>();
        services.AddSingleton<INetworkLocationService, NetworkLocationService>();
        services.AddSingleton<SftpFileService>();
        services.AddSingleton(new StartupDatabaseState(databaseExistedBeforeStartup));
        services.AddSingleton<IRemoteFileService>(sp => sp.GetRequiredService<SftpFileService>());
        services.AddSingleton<IRemoteFileEditService, RemoteFileEditService>();
        services.AddSingleton<IFileConflictResolver, AwAUI.Views.Dialogs.AwFileConflictResolver>();
        services.AddSingleton<IFileService>(sp => new CompositeFileService(
            sp.GetRequiredKeyedService<IFileService>("local"),
            sp.GetRequiredService<IRemoteFileService>(),
            sp.GetService<IBackgroundTaskManager>(), sp.GetRequiredService<IRemoteConnectionService>(),
            () => sp.GetRequiredService<IFileOperationHistoryService>(), sp.GetRequiredService<IRatingService>(),
            sp.GetRequiredService<IFileConflictResolver>(), sp.GetService<IFileTagService>(), sp.GetService<IAiTagService>(),
            sp.GetService<HomeWorkspaceService>()));
        services.AddSingleton<IOpenWithAppService>(sp => new OpenWithAppService(sp.GetRequiredService<DatabaseConnectionFactory>(), sp.GetService<ILogger<OpenWithAppService>>()));
        services.AddSingleton<ApplicationOpenCommandService>();
        services.AddSingleton<PluginHostUiBridge>();
        services.AddSingleton<PluginCommandExecutor>();
        services.AddSingleton<PluginManager>(sp => new PluginManager(
            Path.Combine(RuntimePaths.DataDirectory, "Plugins", ".work"),
            new PluginStore(),
            uiBridge: sp.GetRequiredService<PluginHostUiBridge>()));
        services.AddSingleton<PreviewPluginProviderRegistry>();
        services.AddSingleton<PluginContributionCoordinator>();
        services.AddSingleton<SearchCatalog>();
        services.AddSingleton<SearchIndexer>(sp =>
        {
            IsSearchIndexerInitialized = true;
            return new SearchIndexer(
                sp.GetRequiredService<SearchCatalog>(),
                sp.GetRequiredService<IndexConfiguration>(),
                sp.GetRequiredService<IPinyinInitials>(),
                sp.GetRequiredService<ISearchChangeSource>())
            {
                AutoIndexEnabledProvider = () => SearchIndexSettings.IsEnabled(sp.GetService<ISettingsService>())
            };
        });
        services.AddSingleton<ISearchBackendStatusProvider>(sp =>
            new SearchBackendStatusProvider(sp.GetService<IExternalFilenameIndex>(), sp.GetService<INtfsIndexProvider>()));
        services.AddSingleton<MxiFileIndexStore>(sp =>
        {
            var store = new MxiFileIndexStore(
                sp.GetRequiredService<IndexConfiguration>(),
                sp.GetService<IPinyinInitials>(),
                sp.GetService<ISearchChangeSource>(),
                settings: sp.GetService<ISettingsService>(),
                scope: sp.GetService<IGlobalSearchScopeService>());
            IsMxiIndexStoreInitialized = true;
            return store;
        });
        services.AddSingleton<SearchMemoryCoordinator>(sp => new SearchMemoryCoordinator(
            sp.GetService<INtfsIndexProvider>(), sp.GetService<IExternalFilenameIndex>(), mxiStore: sp.GetService<MxiFileIndexStore>()));
        services.AddSingleton<IFolderSizeService>(sp =>
        {
            var service = new FolderSizeService(sp.GetService<DatabaseConnectionFactory>(), sp.GetService<ISettingsService>(), sp.GetService<IExternalFilenameIndex>());
            if (sp.GetService<IDirectoryChangeNotifier>() is DirectoryChangeNotifier notifier)
                notifier.DirectoriesChanged += service.NotifyPathsChanged;
            return service;
        });
        services.AddSingleton<MacSearchService>(sp => new MacSearchService(
            sp.GetRequiredService<SearchCatalog>(), sp.GetRequiredService<SearchIndexer>(),
            sp.GetRequiredService<IFileService>(), sp.GetRequiredService<IPinyinInitials>(),
            sp.GetService<ISettingsService>(), sp.GetService<IExternalFilenameIndex>(),
            sp.GetService<INtfsIndexProvider>(), sp.GetService<ISearchBackendStatusProvider>(),
            sp.GetService<MxiFileIndexStore>()));
        services.AddSingleton<ISearchService>(sp => sp.GetRequiredService<MacSearchService>());
        services.AddSingleton<IGlobalSearchService>(sp => sp.GetRequiredService<MacSearchService>());
        services.AddSingleton<ISearchSessionService>(sp => sp.GetRequiredService<MacSearchService>());
        services.AddSingleton<ISettingsService, SettingsService>();
        var snapshotService = new StartupSnapshotService();
        snapshotService.PreloadInBackground();
        services.AddSingleton(snapshotService);
        services.AddSingleton<FolderIconStyleService>();
        services.AddSingleton<BackgroundThemeService>();
        services.AddSingleton<ILocalizationService, LocalizationService>();
        services.AddSingleton<IShortcutService>(sp => ShortcutMigration.Create(sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton<ILocalSendService, LocalSendService>();
        services.AddSingleton<Copilot.CopilotSettings>();
        services.AddSingleton<Copilot.CopilotCredentialStore>();
        services.AddSingleton<Copilot.CopilotStore>();
        services.AddSingleton<Copilot.CopilotSkillCatalog>();
        services.AddSingleton<Copilot.CopilotContentExtractor>();
        services.AddSingleton<Copilot.IAppCapabilityRegistry, Copilot.AppCapabilityRegistry>();
        services.AddSingleton<HomeWorkspaceService>();
        services.AddSingleton<FileDeliveryService>();
#if !WINDOWS
        services.AddSingleton<AwAUI.Platform.MacOS.AwFileDeliveryController>();
#endif
        services.AddSingleton<FileDeliveryController>();
        services.AddSingleton<IAppTrialStore, AppTrialStore>();
        services.AddSingleton(sp => new FeatureAccessService(sp.GetService<SubscriptionService>(), sp.GetRequiredService<IAppTrialStore>(), DistributionChannel.IsAppStore, logger: sp.GetService<ILogger<FeatureAccessService>>()));
        services.AddSingleton<HomeScriptRunner>();
        services.AddSingleton<IGlobalSearchScopeService, GlobalSearchScopeService>();
        services.AddTransient<FileListColumnLayoutService>();
        services.AddSingleton<IDirectoryPreferencesService, DirectoryPreferencesService>();
        services.AddSingleton<WindowPlacementService>();
        services.AddSingleton<IRatingService, RatingService>();
        services.AddSingleton<IFileTagService, FileTagService>();
        services.AddSingleton<IFrequentFolderService>(sp => new FrequentFolderService(sp.GetRequiredService<DatabaseConnectionFactory>(), RuntimePaths.HomeDirectory));
        services.AddSingleton<IGitStatusService>(sp => new GitStatusService(sp.GetService<ILoggerFactory>()));
        services.AddSingleton<IGitWorkspaceService>(sp => new GitWorkspaceService(sp.GetService<ISettingsService>(), sp.GetService<IGitStatusService>(), sp.GetService<ILoggerFactory>()));
        services.AddSingleton<IPinnedFolderService>(sp => new PinnedFolderService(sp.GetRequiredService<DatabaseConnectionFactory>()));
        services.AddSingleton(sp => new ArchivePasswordVault(sp.GetRequiredService<ISettingsService>(), sp.GetRequiredService<DatabaseConnectionFactory>(), ArchivePasswordKeyFile.ReadLocalKey));
        services.AddSingleton<IArchiveService>(sp => new ArchiveService(sp.GetService<IBackgroundTaskManager>(), sp.GetService<IFileConflictResolver>(), sp.GetRequiredService<ArchivePasswordVault>()));
        services.AddSingleton<IBackgroundTaskManager>(sp => new BackgroundTaskManager(sp.GetService<ILoggerFactory>(), sp.GetService<ISettingsService>()));
        services.AddSingleton<IBatchRenameService>(sp => new BatchRenameService(sp.GetRequiredService<IFileService>(), sp.GetService<IAiTagService>(), sp.GetService<IPinnedFolderService>(), sp.GetService<IDirectoryChangeNotifier>(), sp.GetService<IFileTagService>(), sp.GetService<ILogger<BatchRenameService>>(), sp.GetService<IMetadataService>(), sp.GetRequiredService<IRatingService>(), sp.GetService<HomeWorkspaceService>()));
        services.AddSingleton<IFileOperationHistoryService>(sp => new FileOperationHistoryService(sp.GetRequiredService<IFileService>(), sp.GetService<IDirectoryChangeNotifier>(), sp.GetService<IFileTagService>(), sp.GetService<ILogger<FileOperationHistoryService>>(), sp.GetService<IBatchRenameService>(), sp.GetService<IBackgroundTaskManager>(), sp.GetService<IAiTagService>(), sp.GetService<IPinnedFolderService>(), sp.GetRequiredService<IRatingService>(), sp.GetService<HomeWorkspaceService>()));
        services.AddSingleton<BatchRenameOperationService>();
        services.AddSingleton<IAiTagService>(sp => new AiTagService(sp.GetRequiredService<DatabaseConnectionFactory>(), sp.GetService<ILoggerFactory>()));
        services.AddSingleton<PhotoLocationConsent>();
        services.AddSingleton<PdfAnalysisService>();
        services.AddSingleton<DocumentContentExtractor>();
        services.AddSingleton<DocumentIndexService>();
        services.AddSingleton<IInteractionStyleService, InteractionStyleService>();
        services.AddSingleton<ITypographyService, TypographyService>();
        services.AddSingleton<HttpClient>(_ => new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30), PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromMinutes(10) });
        services.AddSingleton<IAppUpdateService>(sp => AppUpdateService.Create(sp.GetRequiredService<HttpClient>()));
        services.AddSingleton(sp => new AppUpdateMonitor(
            ct => DistributionChannel.IsAppStore
                ? sp.GetRequiredService<IAppUpdateService>().CheckVersionAsync(ct)
                : StartupUpdateChecker.CheckAsync(ct),
            logger: sp.GetService<ILogger<AppUpdateMonitor>>()));
        services.AddSingleton<IDirectoryChangeNotifier, DirectoryChangeNotifier>();
        services.AddSingleton<IDiskInformationService, DiskInformationService>();
        services.AddScoped<NavigationViewModel>(sp =>
        {
            var nav = ActivatorUtilities.CreateInstance<NavigationViewModel>(sp);
            nav.TrackHomeUsageWith(sp.GetRequiredService<HomeWorkspaceService>());
            return nav;
        });
        services.AddScoped<FileOpsViewModel>();
        services.AddScoped<SearchViewModel>();
        services.AddScoped<ArchiveViewModel>();
        services.AddScoped<AiViewModel>(sp => new AiViewModel(sp.GetService<IAiTagService>(), sp.GetService<IThumbnailService>(), sp.GetService<IFileService>(), sp.GetService<IImageAnalysisService>(), sp.GetService<IBackgroundTaskManager>(), sp.GetService<ISettingsService>(), sp.GetService<ILogger<AiViewModel>>(), sp.GetService<PdfAnalysisService>()));
        services.AddScoped<PinnedFoldersViewModel>();
        services.AddScoped<SortFilterViewModel>();
        services.AddScoped<FileListViewModel>(sp =>
        {
            var vm = new FileListViewModel(
                sp.GetRequiredService<NavigationViewModel>(),
                sp.GetRequiredService<FileOpsViewModel>(),
                sp.GetRequiredService<SearchViewModel>(),
                sp.GetRequiredService<ArchiveViewModel>(),
                sp.GetRequiredService<AiViewModel>(),
                sp.GetRequiredService<PinnedFoldersViewModel>(),
                sp.GetRequiredService<SortFilterViewModel>(),
                sp.GetRequiredService<IFileService>(),
                sp.GetService<IContextMenuService>(),
                sp.GetService<IMetadataService>(), sp.GetService<IThumbnailService>(),
                sp.GetService<IQuickLookService>(), sp.GetService<INativeContextMenuService>(),
                sp.GetService<IClipboardService>(), sp.GetService<IApplicationLauncherService>(),
                sp.GetService<ISettingsService>(), sp.GetService<IArchiveService>(),
                sp.GetService<IDragDropBridge>(), sp.GetRequiredService<IDirectoryChangeNotifier>(),
                sp.GetService<ILoggerFactory>(), sp.GetService<IGitStatusService>(),
                sp.GetService<IDisplayNameService>(), sp.GetService<IVolumeMonitorService>(),
                null, null, null, null,
                sp.GetService<IFileTagService>(), sp.GetService<PluginManager>(),
                sp.GetService<IBackgroundTaskManager>(), null, null,
                airDropService: sp.GetRequiredService<IAirDropService>(),
                appCapabilitiesFactory: () => sp.GetRequiredService<Copilot.IAppCapabilityRegistry>(),
                gitWorkspaceService: sp.GetService<IGitWorkspaceService>());
            vm.UseLazyColdServices(
                () => Services.GetService<IRemoteConnectionService>(),
                () => Services.GetService<IRemoteFileService>(),
                () => Services.GetService<IRemoteFileEditService>(),
                () => Services.GetService<IOpenWithAppService>(),
                () => Services.GetService<ILocalSendService>());
            vm.UseColumnLayoutService(sp.GetRequiredService<FileListColumnLayoutService>());
            vm.UseDirectoryPreferences(sp.GetRequiredService<IDirectoryPreferencesService>());
            vm.UseDocumentIndex(() => Services.GetService<DocumentIndexService>());
            vm.UseStartupSnapshot(sp.GetService<StartupSnapshotService>());
            return vm;
        });
        services.AddScoped<MainWindowViewModel>();
        services.AddLogging(builder =>
        {
            builder.AddDebug();
            var fileLogger = new AppFileLoggerProvider(RuntimePaths.LogDirectory, LogLevel.Information);
            _fileLoggerProvider = fileLogger;
            builder.AddProvider(fileLogger);
            builder.SetMinimumLevel(LogLevel.Debug);
        });
        return services.BuildServiceProvider();
    }
}

internal sealed class AutoSkipConflictResolver : IFileConflictResolver
{
    public Task<FileConflictDecision> ResolveAsync(FileConflict conflict, CancellationToken cancellationToken = default)
        => Task.FromResult(new FileConflictDecision(FileConflictAction.KeepBoth, false));
}
