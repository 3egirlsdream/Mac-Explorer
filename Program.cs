using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.Services;
using AwBrowserWindows = MacExplorer.AwAUI.Services.AwBrowserWindows;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.Services.Subscriptions;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacExplorer;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is [StartupUpdateChecker.WorkerArgument])
        {
            DistributionChannel.RequireWebsite("自更新工作进程");
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            Environment.ExitCode = StartupUpdateChecker.RunWorkerAsync(
                new AppUpdateService(http), Console.Out, Console.Error).GetAwaiter().GetResult();
            return;
        }

        Dispatcher.SetUiThread();
        StartupProfiler.Start();
#if WINDOWS
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWAUI_D3D11_VSYNC")))
            Environment.SetEnvironmentVariable("AWAUI_D3D11_VSYNC", "1");
        var bypassSingleInstance = AwAUI.Platform.Windows.WindowsLaunchBridge.ShouldBypassIntegration(args);
        if (!bypassSingleInstance && AwAUI.Platform.Windows.WindowsLaunchBridge.TryHandlePreLaunchArgs(args, false, out var exitCode))
        {
            Environment.ExitCode = exitCode;
            return;
        }
#endif
        StartupProfiler.Mark("single_instance_done", once: true);
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        var app = new App();
        app.InitializeServices();
        StartupProfiler.Mark("builder_configured", once: true);

        if (Array.Exists(args, static a => string.Equals(a, "--di-smoke", StringComparison.OrdinalIgnoreCase)))
        {
            RunDiSmoke();
            return;
        }

        // Pre-apply theme tokens and register all view stylesheets before creating the window
        // so first paint has complete styles and opening views never forces a mid-session restyle.
        var initialDark = App.Services.GetRequiredService<IThemeService>().IsDarkMode;
        ThemeStylesheet.Apply(initialDark);
        PreloadViewStyleSheets();

        // Start decoding configured background theme artwork before creating the window shell.
        _ = App.Services.GetRequiredService<BackgroundThemeService>().InitializeAsync();

        var verifyInteractions = Array.Exists(args, static a => string.Equals(a, "--verify-interactions", StringComparison.OrdinalIgnoreCase));
        string? captureDir = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--smoke-capture", StringComparison.OrdinalIgnoreCase))
            {
                captureDir = args[i + 1];
                break;
            }
        }

        using var scope = App.Services.CreateScope();
        var mainVm = scope.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        string? realTestIpcDir = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--real-test-ipc", StringComparison.OrdinalIgnoreCase))
            {
                realTestIpcDir = args[i + 1];
                break;
            }
        }
#if WINDOWS
        var (initialPath, initialReveal) = AwAUI.Platform.Windows.WindowsLaunchBridge.ParseLaunchTarget(args);
#else
        var (initialPath, initialReveal) = ParseLaunchTarget(args);
#endif
        var root = new AwAUI.Views.MainShellView(mainVm, App.Services, captureDir, verifyInteractions, realTestIpcDir, initialPath, initialReveal);
        FileDeliveryController? deliveryController = null;
#if WINDOWS
        using var launchBridge = new AwAUI.Platform.Windows.WindowsLaunchBridge();
        using var tray = new AwAUI.Platform.Windows.AwWindowsTrayController(
            () => Dispatcher.UIThread.Post(() => App.ShowMainWindow()),
            () => Dispatcher.UIThread.Post(() => App.OpenNewWindow()),
            () => Dispatcher.UIThread.Post(App.RequestExplicitExit));
        var traySettings = App.Services.GetRequiredService<ISettingsService>();
        void RefreshTray()
        {
            if (App.IsShuttingDown || bypassSingleInstance) return;
            tray.SetVisible(traySettings.Get(App.KeepRunningBackgroundKey, false));
            // A hidden window must remain reachable even if the notification area refused the icon.
            if (!tray.IsVisible && Avalonia.Platform.Storage.AwHostBridge.MainWindow is { IsVisible: false, IsClosed: false })
                App.ShowMainWindow();
        }
        void TraySettingChanged(string key)
        {
            if (key == App.KeepRunningBackgroundKey) Dispatcher.UIThread.Post(RefreshTray);
        }
#else
        global::AwAUI.MacOS.MacWindow? preparedMacWindow = null;
#endif
        var primaryHostConfigured = 0;
        var operations = App.Services.GetRequiredService<IBackgroundTaskManager>() as BackgroundTaskManager;
        void OnOperationQueued(Models.BackgroundTaskInfo task) => OperationProgressWindow.Observe(operations!, task);
        Task startupIndex = Task.CompletedTask;
        Task updateLoop = Task.CompletedTask;
        using var shutdown = new CancellationTokenSource();
        var storageMaintenance = CreateStorageMaintenanceLifecycle(App.Services, shutdown.Token);
        var localSend = App.Services.GetRequiredService<ILocalSendService>();
        localSend.RequestPinAsync = token => Dispatcher.UIThread.InvokeAsync<string?>(
            () => AwLocalSendPinDialog.PromptPinAsync("", token));

        var builder = AwAppBuilder.Create()
            .UseGpuRenderer()
            // Keep the process available for Dock reopen on macOS. On Windows the last
            // browser closes the app, even when transient helper windows still exist.
            .UseShutdownMode(global::AwAUI.UI.ShutdownMode.OnExplicitShutdown)
            .UseClientSideWindowDecorations(true)
            .ConfigureHost((host, context) =>
            {
                // ConfigureHost runs for EVERY UIHost created under RunApplication (including
                // secondary FileDelivery drop/popover windows). Only wire primary chrome,
                // global theme/plugins, and the menu bar status item once for the main window.
                if (System.Threading.Interlocked.Exchange(ref primaryHostConfigured, 1) != 0)
                    return;

                StartupProfiler.Mark("after_setup_done", once: true);
                if (host.Dispatcher != null)
                    Dispatcher.Attach(host.Dispatcher);
                Dispatcher.SetUiThread();
                if (operations != null) operations.OperationQueued += OnOperationQueued;
                if (host.TopLevel != null)
                {
                    Avalonia.Platform.Storage.AwHostBridge.MainWindow = host.TopLevel;
                    var compatMain = App.DesktopLifetime.MainWindow as MacExplorer.Views.MainWindow
                        ?? new MacExplorer.Views.MainWindow();
                    App.DesktopLifetime.MainWindow = compatMain;
                    if (!App.DesktopLifetime.WindowList.Contains(compatMain))
                        App.DesktopLifetime.WindowList.Add(compatMain);
                    AwBrowserWindows.RegisterPrimary(host.TopLevel, compatMain, root);
                    App.BrowserLifetimeActive = true;
                    AwBrowserWindows.AllWindowsClosed = () =>
                    {
                        if (App.IsShuttingDown || (OperatingSystem.IsMacOS() && !App.IsExplicitExitRequested)) return;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (!App.IsShuttingDown && AwBrowserWindows.OpenCount == 0)
                                global::AwAUI.UI.Application.Current?.Lifetime?.Shutdown(0);
                        });
                    };
                    StartupProfiler.Mark("window_created", once: true);
#if WINDOWS
                    launchBridge.Enable((path, reveal) =>
                    {
                        var active = AwBrowserWindows.ActiveWindow?.AwWindow?.Content as AwAUI.Views.MainShellView;
                        (active ?? root).HandleExternalLaunchTarget(path, reveal);
                    }, !bypassSingleInstance, AwBrowserWindows.RequestCloseAll);
                    if (!bypassSingleInstance)
                    {
                        traySettings.SettingChanged += TraySettingChanged;
                        Dispatcher.UIThread.Post(RefreshTray);
                        AwBrowserWindows.KeepLastWindowInTray = () =>
                            tray.IsVisible && traySettings.Get(App.KeepRunningBackgroundKey, false);
                    }
#else
                    if (host.TopLevel.Host?.Window is global::AwAUI.MacOS.MacWindow macWindow)
                    {
                        preparedMacWindow = macWindow;
                        // Install background-drag NSView subclass BEFORE me_window_chrome_prepare attaches KVO!
                        global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.PrepareBrowserDrag(
                            macWindow, root.CanBeginBackgroundFileDragAt);
                        global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.PrepareWindow(macWindow);
                        Dispatcher.UIThread.Post(() =>
                        {
                            global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.PrepareWindow(macWindow);
                            global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.UpdateShadow(macWindow, 14, true);
                        });
                    }
#endif
                }
                host.ClearColor = initialDark
                    ? global::AwAUI.Color.FromRgb(0x1B, 0x1D, 0x21)
                    : global::AwAUI.Color.White;
                if (App.Services.GetRequiredService<IThemeService>() is { } themeService)
                {
                    themeService.ThemeChanged += (_, e) =>
                        Dispatcher.UIThread.Post(() =>
                        {
                            host.ClearColor = e.IsDarkMode
                                ? global::AwAUI.Color.FromRgb(0x1B, 0x1D, 0x21)
                                : global::AwAUI.Color.White;
                            ThemeStylesheet.Apply(e.IsDarkMode, ThemeStylesheet.IsThemedBackdrop);
                        });
                }
#if WINDOWS
                if (!bypassSingleInstance)
#else
                if (OperatingSystem.IsMacOS())
#endif
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (App.IsShuttingDown) return;
#if !WINDOWS
                        if (RuntimePaths.TestRoot == null && captureDir == null && realTestIpcDir == null && !verifyInteractions)
                            App.Services.GetRequiredService<Platforms.MacCatalyst.Services.MacDockMenuService>().Register();
#endif
                        deliveryController = App.Services.GetRequiredService<FileDeliveryController>();
                        deliveryController.Initialize();
                    });
                }
                StartupProfiler.Mark("show_called", once: true);
                Dispatcher.UIThread.Post(() =>
                {
                    StartupProfiler.Mark("first_frame_committed", once: true);
                    StartupProfiler.Mark("window_revealed", once: true);
                });
                if (DistributionChannel.IsAppStore)
                    Dispatcher.UIThread.Post(async () =>
                    {
                        await App.Services.GetRequiredService<FeatureAccessService>().StartAsync();
                        if (!shutdown.IsCancellationRequested)
                            App.Services.GetRequiredService<SubscriptionService>().Start();
                    });
                if (RuntimePaths.TestRoot == null && captureDir == null && realTestIpcDir == null)
                    updateLoop = App.Services.GetRequiredService<AppUpdateMonitor>().StartAsync(shutdown.Token);
                if (captureDir == null && realTestIpcDir == null && !verifyInteractions)
                {
                    startupIndex = App.StartSearchIndexAsync(shutdown.Token);
                    storageMaintenance.StartOnce();
                }

                var initTask = Task.Run(async () =>
                {
                    try { await App.Services.GetRequiredService<PluginManager>().InitializeAsync(CancellationToken.None); }
                    catch (Exception ex) { Console.WriteLine($"[PLUGIN INIT] {ex.Message}"); }
                });
                GC.KeepAlive(initTask);
#if !WINDOWS
                if (OperatingSystem.IsMacOS() && !DistributionChannel.IsAppStore && captureDir == null && realTestIpcDir == null)
                {
                    var prewarmTask = Task.Run(async () =>
                    {
                        try
                        {
                            await Task.Delay(1200, shutdown.Token).ConfigureAwait(false);
                            if (!shutdown.IsCancellationRequested)
                                Platforms.MacCatalyst.Services.MacThumbnailService.PrewarmWorker();
                        }
                        catch { }
                    });
                    GC.KeepAlive(prewarmTask);
                }
#endif
            });

        var awApp = new MacExplorerAwApplication(root, options =>
        {
            options.Title = AppBranding.Name;
            options.Size = new global::AwAUI.Size(1280, 800);
            options.MinWidth = 640;
            options.MinHeight = 400;
            options.Decorations = WindowDecorations.ExtendClientArea;
            options.StartupLocation = WindowStartupLocation.CenterScreen;
            options.Theme = App.Services.GetRequiredService<IThemeService>().IsDarkMode
                ? WindowTheme.Dark
                : WindowTheme.Light;
        });
        try { builder.RunApplication(awApp, args); }
        finally
        {
            App.BeginShutdown();
            App.BrowserLifetimeActive = false;
            AwBrowserWindows.Shutdown();
#if WINDOWS
            traySettings.SettingChanged -= TraySettingChanged;
            tray.SetVisible(false);
#endif
            if (operations != null) operations.OperationQueued -= OnOperationQueued;
            OperationProgressWindow.CloseAll();
            localSend.RequestPinAsync = null;
            shutdown.Cancel();
            AwModalHost.CloseAll();
            RunShutdownStepAsync("startup services", () => Task.WhenAll(startupIndex, updateLoop))
                .GetAwaiter().GetResult();
        }

        deliveryController?.Dispose();
#if WINDOWS
        launchBridge.Release();
#else
        if (preparedMacWindow != null)
            global::MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.DetachBrowserDrag(preparedMacWindow);
#endif
        ShutdownAllBounded(
            App.Services,
            storageMaintenance,
            App.CloseDatabaseConnections,
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools);
    }

    internal const int StorageOptimizationToastDurationMs = 15000;
    internal const int DefaultShutdownStepTimeoutMs = 3000;

    internal static StorageMaintenanceLifecycle CreateStorageMaintenanceLifecycle(
        IServiceProvider? services,
        CancellationToken shutdownToken)
    {
        var maintenance = services?.GetService<ApplicationStorageMaintenance>();
        return new StorageMaintenanceLifecycle(
            startMaintenance: onOptimizationRecommended => maintenance?.Start(onOptimizationRecommended),
            disposeMaintenance: () => maintenance != null ? maintenance.DisposeAsync() : ValueTask.CompletedTask,
            shutdownToken: shutdownToken,
            isShuttingDown: static () => App.IsShuttingDown,
            hasActiveBrowserWindow: HasActiveBrowserWindow,
            postToUi: static action => Dispatcher.UIThread.Post(action),
            showToast: static (message, kind, durationMs) =>
                MacExplorer.AwAUI.Controls.ToastManager.Show(message, kind, durationMs, activate: null));
    }

    internal static string FormatStorageOptimizationToastMessage(DatabaseStorageStatus status)
    {
        var reclaimable = FileListStatusFormatter.FormatBytes(status.FreeBytes);
        var title = LocalizationText.Get("storage.optimize.toast_title", reclaimable);
        var database = LocalizationText.Get("storage.database");
        return string.IsNullOrWhiteSpace(database) ? title : $"{database} · {title}";
    }

    internal static bool HasActiveBrowserWindow()
    {
        if (App.IsShuttingDown || !App.BrowserLifetimeActive || AwBrowserWindows.OpenCount <= 0)
            return false;

        var active = AwBrowserWindows.ActiveWindow;
        if (active == null)
            return false;

        if (active.AwWindow is { } awWindow)
            return !awWindow.IsClosed && (awWindow.IsActive || awWindow.IsVisible);

        return active.IsActive || active.IsVisible;
    }

    internal static void ShutdownAllBounded(
        IServiceProvider? sp,
        IAsyncDisposable? storageMaintenance,
        Action closeDatabaseConnections,
        Action clearConnectionPools,
        int timeoutMs = DefaultShutdownStepTimeoutMs,
        Action<string, int>? onTimeout = null)
    {
        var storageTimedOut = 0;
        ShutdownServicesBounded(sp, storageMaintenance, timeoutMs, (name, ms) =>
        {
            if (name == "storage-maintenance") Interlocked.Exchange(ref storageTimedOut, 1);
            onTimeout?.Invoke(name, ms);
        });
        // A timed-out maintenance task may still own a live connection. Leave it to process teardown
        // rather than closing shared database resources while the worker is still running.
        if (Volatile.Read(ref storageTimedOut) != 0) return;
        closeDatabaseConnections();
        clearConnectionPools();
    }

    internal static void ShutdownServicesBounded(
        IServiceProvider? sp,
        IAsyncDisposable? storageMaintenance = null,
        int timeoutMs = DefaultShutdownStepTimeoutMs,
        Action<string, int>? onTimeout = null)
    {
        var maintenanceToDispose = storageMaintenance ?? sp?.GetService<ApplicationStorageMaintenance>();
        if (sp == null && maintenanceToDispose == null) return;

        Task[] steps =
        [
            sp != null
                ? RunShutdownStepAsync("plugin-contributions", () =>
                {
                    sp.GetService<PluginContributionCoordinator>()?.Dispose();
                    return Task.CompletedTask;
                }, timeoutMs, onTimeout)
                : Task.CompletedTask,
            sp != null
                ? RunShutdownStepAsync("plugins", () =>
                    sp.GetService<PluginManager>() is { } pm ? pm.DisposeAsync().AsTask() : Task.CompletedTask, timeoutMs, onTimeout)
                : Task.CompletedTask,
            sp != null
                ? RunShutdownStepAsync("directory-preferences", () =>
                    sp.GetService<IDirectoryPreferencesService>()?.FlushAsync() ?? Task.CompletedTask, timeoutMs, onTimeout)
                : Task.CompletedTask,
            sp != null
                ? RunShutdownStepAsync("remote-edit", () =>
                    sp.GetService<IRemoteFileEditService>()?.StopAsync() ?? Task.CompletedTask, timeoutMs, onTimeout)
                : Task.CompletedTask,
            sp != null
                ? RunShutdownStepAsync("background-tasks", () =>
                    sp.GetService<IBackgroundTaskManager>()?.ShutdownAsync() ?? Task.CompletedTask, timeoutMs, onTimeout)
                : Task.CompletedTask,
            sp != null
                ? RunShutdownStepAsync("localsend", () =>
                    sp.GetService<ILocalSendService>() is IAsyncDisposable ls ? ls.DisposeAsync().AsTask() : Task.CompletedTask, timeoutMs, onTimeout)
                : Task.CompletedTask,
            maintenanceToDispose != null
                ? RunShutdownStepAsync("storage-maintenance", () =>
                    maintenanceToDispose.DisposeAsync().AsTask(), timeoutMs, onTimeout)
                : Task.CompletedTask,
            sp != null && App.IsSearchIndexerInitialized
                ? RunShutdownStepAsync("search-indexer", () =>
                    sp.GetService<MacExplorer.Services.Search.SearchIndexer>() is { } idx ? idx.DisposeAsync().AsTask() : Task.CompletedTask, timeoutMs, onTimeout)
                : Task.CompletedTask
        ];

        try
        {
            Task.WhenAll(steps).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SHUTDOWN] {ex.Message}");
        }
    }

    internal static async Task RunShutdownStepAsync(
        string name,
        Func<Task> action,
        int timeoutMs = DefaultShutdownStepTimeoutMs,
        Action<string, int>? onTimeout = null)
    {
        try
        {
            var task = action();
            if (task.IsCompleted)
            {
                await task.ConfigureAwait(false);
                return;
            }

            using var delayCts = new CancellationTokenSource();
            var delayTask = Task.Delay(timeoutMs, delayCts.Token);
            var completed = await Task.WhenAny(task, delayTask).ConfigureAwait(false);
            if (!ReferenceEquals(completed, task))
            {
                RecordShutdownStepTimeout(name, timeoutMs, onTimeout);
                _ = task.ContinueWith(
                    static t => _ = t.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                delayCts.Cancel();
                await task.ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            App.Services?.GetService<ILogger<App>>()?.LogDebug(ex, "Shutdown step {Step} failed", name);
            Console.WriteLine($"[SHUTDOWN ERROR] {name}: {ex.Message}");
        }
    }

    private static void RecordShutdownStepTimeout(string name, int timeoutMs, Action<string, int>? onTimeout)
    {
        onTimeout?.Invoke(name, timeoutMs);
        try
        {
            App.Services?.GetService<ILogger<App>>()
                ?.LogWarning("Shutdown step {Step} timed out after {TimeoutMs}ms", name, timeoutMs);
        }
        catch { }
        Console.WriteLine($"[SHUTDOWN TIMEOUT] {name} exceeded {timeoutMs}ms");
    }

    internal sealed class StorageMaintenanceLifecycle : IAsyncDisposable
    {
        private readonly Action<Action<DatabaseStorageStatus>> _startMaintenance;
        private readonly Func<ValueTask> _disposeMaintenance;
        private readonly CancellationToken _shutdownToken;
        private readonly Func<bool> _isShuttingDown;
        private readonly Func<bool> _hasActiveBrowserWindow;
        private readonly Action<Action> _postToUi;
        private readonly Action<string, string, int> _showToast;
        private int _started;
        private int _disposed;

        internal StorageMaintenanceLifecycle(
            Action<Action<DatabaseStorageStatus>> startMaintenance,
            Func<ValueTask> disposeMaintenance,
            CancellationToken shutdownToken,
            Func<bool> isShuttingDown,
            Func<bool> hasActiveBrowserWindow,
            Action<Action> postToUi,
            Action<string, string, int> showToast)
        {
            _startMaintenance = startMaintenance ?? throw new ArgumentNullException(nameof(startMaintenance));
            _disposeMaintenance = disposeMaintenance ?? throw new ArgumentNullException(nameof(disposeMaintenance));
            _shutdownToken = shutdownToken;
            _isShuttingDown = isShuttingDown ?? throw new ArgumentNullException(nameof(isShuttingDown));
            _hasActiveBrowserWindow = hasActiveBrowserWindow ?? throw new ArgumentNullException(nameof(hasActiveBrowserWindow));
            _postToUi = postToUi ?? throw new ArgumentNullException(nameof(postToUi));
            _showToast = showToast ?? throw new ArgumentNullException(nameof(showToast));
        }

        internal bool IsStarted => Volatile.Read(ref _started) != 0;
        internal bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal bool StartOnce()
        {
            if (IsShutdownOrDisposed())
                return false;
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return false;

            _startMaintenance(OnOptimizationRecommended);
            return true;
        }

        internal void OnOptimizationRecommended(DatabaseStorageStatus status)
        {
            if (IsShutdownOrDisposed())
                return;

            try
            {
                _postToUi(() =>
                {
                    if (IsShutdownOrDisposed() || !_hasActiveBrowserWindow())
                        return;

                    var message = FormatStorageOptimizationToastMessage(status);
                    if (string.IsNullOrWhiteSpace(message))
                        return;

                    _showToast(message, "info", StorageOptimizationToastDurationMs);
                });
            }
            catch
            {
                // Ignore late callbacks if the UI dispatcher is already tearing down.
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return ValueTask.CompletedTask;

            return _disposeMaintenance();
        }

        private bool IsShutdownOrDisposed()
            => Volatile.Read(ref _disposed) != 0
               || _shutdownToken.IsCancellationRequested
               || _isShuttingDown();
    }

    internal static (string? Path, bool RevealInParent) ParseLaunchTarget(string[]? args)
    {
        if (args == null || args.Length == 0)
            return (null, false);

        for (var i = 0; i < args.Length; i++)
        {
            var raw = args[i]?.Trim();
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (raw is "--smoke-capture" or "--real-test-ipc") { i++; continue; }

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

            if (raw.StartsWith("--", StringComparison.Ordinal)) continue;
            if (VirtualPath.IsHomePath(raw)) return (VirtualPath.Home, false);
            var trimmed = raw.Trim('"');
            if (Directory.Exists(trimmed)) return (Path.GetFullPath(trimmed), false);
            if (File.Exists(trimmed)) return (Path.GetFullPath(trimmed), true);
        }
        return (null, false);
    }

    private sealed class MacExplorerAwApplication(global::AwAUI.UI.Node mainView, Action<WindowOptions> configureOptions)
        : global::AwAUI.UI.Application
    {
        protected override global::AwAUI.UI.Node CreateMainView() => mainView;
        protected override void ConfigureMainWindow(WindowOptions options) => configureOptions(options);
    }

    private static void PreloadViewStyleSheets()
    {
        AwAUI.Controls.VerticalTabBar.EnsureStyles();
        AwAUI.Views.AiSearchView.EnsureStyles();
        AwAUI.Views.AiTextSearchChromeView.EnsureStyles();
        AwAUI.Controls.AwContextMenuView.EnsureStyles();
        AwAUI.Views.CopilotPanelView.EnsureStyles();
        AwAUI.Views.Dialogs.CollectionManagerDialog.EnsureStyles();
        AwAUI.Views.DiskManagementView.EnsureStyles();
        AwAUI.Views.FileListHeaderView.EnsureStyles();
        AwAUI.Views.FinderSidebarView.EnsureStyles();
        AwAUI.Views.GitWorkspaceView.EnsureStyles();
        AwAUI.Views.InfoPanelView.EnsureStyles();
        AwAUI.Views.NetworkView.EnsureStyles();
        AwAUI.Views.ShortcutSettingsController.EnsureStyles();
        AwAUI.Views.AwSettingsView.EnsureSettingsLocalStyleSheet();
        AwAUI.Views.WorkspaceStatusBarView.EnsureStyles();
    }

    private static void RunDiSmoke()
    {
        var sp = App.Services;
        _ = sp.GetRequiredService<IFileService>();
        _ = sp.GetRequiredService<IThemeService>();
        _ = sp.GetRequiredService<ILocalizationService>();
        _ = sp.GetRequiredService<ISettingsService>();
        _ = sp.GetRequiredService<IShortcutService>();
        _ = sp.GetRequiredService<IThumbnailService>();
        _ = sp.GetRequiredService<IFileTagService>();
        _ = sp.GetRequiredService<PluginManager>();
        _ = sp.GetRequiredService<Copilot.IAppCapabilityRegistry>();
        using var scope = sp.CreateScope();
        var vm = scope.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        Console.WriteLine($"[DI-SMOKE OK] MainWindowViewModel tabs={vm.Tabs.Count} title='{vm.FileList.CurrentLocationTitle}'");
    }

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(RuntimePaths.LogDirectory);
            File.AppendAllText(Path.Combine(RuntimePaths.LogDirectory, "macexplorer_awaui_crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Unhandled: {e.ExceptionObject}\n\n");
        }
        catch { }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(RuntimePaths.LogDirectory);
            File.AppendAllText(Path.Combine(RuntimePaths.LogDirectory, "macexplorer_awaui_crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] Unobserved: {e.Exception}\n\n");
        }
        catch { }
    }
}
