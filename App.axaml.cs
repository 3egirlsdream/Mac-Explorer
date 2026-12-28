using MacExplorer.Serialization;
using MacExplorer.Services.Subscriptions;
using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Views;
using MacExplorer.Indexing;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Search;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MacExplorer.Views.Dialogs;

namespace MacExplorer;

public partial class App : Application
{
    public static IServiceProvider Services { get; internal set; } = null!;
    private static readonly Platforms.Abstractions.IPlatformServicesModule PlatformModule =
#if WINDOWS
        new Platforms.Windows.WindowsPlatformModule();
#else
        new Platforms.MacOS.MacPlatformModule();
#endif
    private static IClassicDesktopStyleApplicationLifetime? _desktop;
    internal const string KeepRunningBackgroundKey = "keep_running_background";
    internal const string ExitBackgroundCliArgument = "--exit-background";
    internal static bool IsShuttingDown { get; private set; }
    internal static bool IsExplicitExitRequested { get; private set; }
    private static bool _searchIndexerInitialized;
    internal static bool IsSearchIndexerInitialized => _searchIndexerInitialized;
    internal static bool HasTimedOutShutdownStep { get; private set; }
    private static WeakReference<MainWindow>? _lastActiveMainWindow;
    private readonly System.Threading.CancellationTokenSource _startupUpdateCancellation = new();
    private Task _startupServicesTask = Task.CompletedTask;
    private MacExplorer.Services.MemoryDiagnostics? _memoryDiagnostics;
    private static AppFileLoggerProvider? _fileLoggerProvider;
#if WINDOWS
    private Platforms.Windows.Services.WindowsSingleInstanceBridge? _windowsSingleInstance;
    private static Platforms.Windows.Services.WindowsTrayController? _windowsTray;
    private static Platforms.Windows.Native.WindowsShellWindowsBridge? _windowsShellWindowsBridge;
#endif

    public override void Initialize()
    {
        StartupProfiler.Mark("app_init_entered", once: true);
        Platforms.MacOS.MacFontTableLifetime.Prepare();
        // Runtime XAML loading keeps startup behavior consistent across desktop platforms.
        // This ensures Application.Current is available before theme services initialize.
        AvaloniaXamlLoader.Load(this);
        StartupProfiler.Mark("app_xaml_loaded", once: true);
        if (OperatingSystem.IsWindows())
            ApplyWindowsPlatformFontStacks();
        Platforms.MacOS.MacFontLifetime.Prepare();
        AppTypography.RegisterGlobalTextOptions();
        MacExplorer.Services.Markdown.MarkdownLocalization.Register();
        Services = ConfigureServices();
        StartupProfiler.Mark("services_configured", once: true);
        FeatureAccess.Current = Services.GetRequiredService<FeatureAccessService>();
        FeatureAccess.UpgradeRequested += ShowFeatureUpgrade;
        var language = Services.GetRequiredService<ILocalizationService>();
        Name = AppBranding.Name;
        PlatformModule.OnApplicationInitialized(this);
        Services.GetRequiredService<IThemeService>().Initialize();
        StartupProfiler.Mark("settings_loaded", once: true);
        Services.GetRequiredService<IInteractionStyleService>().Initialize();
        Services.GetRequiredService<ITypographyService>().Initialize();
        Services.GetRequiredService<FolderIconStyleService>();
        SyncFileNameTruncationMode(Services.GetRequiredService<ISettingsService>());
        Services.GetRequiredService<ISettingsService>().SettingChanged += OnGlobalDisplaySettingChanged;
        RegisterOmniboxProviders();

        // Catch UI-thread exceptions so a single handler error never crashes the app.
        Dispatcher.UIThread.UnhandledException += OnDispatcherUnhandledException;
    }

    private static void SyncFileNameTruncationMode(ISettingsService settings)
    {
        var raw = settings.Get(Controls.FileNameText.SettingKey);
        Controls.FileNameText.Mode = Enum.TryParse<Controls.FileNameTruncationMode>(raw, ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : Controls.FileNameTruncationMode.Middle;
    }

    private static void OnGlobalDisplaySettingChanged(string key)
    {
        if (key == Controls.FileNameText.SettingKey && Services.GetService<ISettingsService>() is { } settings)
            SyncFileNameTruncationMode(settings);
    }

    private void ApplyWindowsPlatformFontStacks()
    {
        // Avoid probing macOS-only families (System Font, PingFang SC, Apple Color Emoji) on Windows.
        Resources["FontFamilyUi"] = new Avalonia.Media.FontFamily("Segoe UI, Microsoft YaHei UI, Segoe UI Emoji, Arial");
        Resources["FontFamilyButton"] = new Avalonia.Media.FontFamily("Segoe UI, Microsoft YaHei UI, Arial");
        Resources["FontFamilySidebar"] = new Avalonia.Media.FontFamily("Segoe UI, Microsoft YaHei UI");
        Resources["FontFamilyMono"] = new Avalonia.Media.FontFamily("Cascadia Mono, Consolas, monospace");
        Resources["FontFamilyShortcut"] = new Avalonia.Media.FontFamily("Segoe UI, Microsoft YaHei UI, Consolas, Segoe UI Symbol, monospace");
    }

    private static void OnDispatcherUnhandledException(object? sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Exception is FeatureAccessDeniedException denied)
        {
            e.Handled = true;
            if (FeatureAccess.Current?.Snapshot.State != FeatureAccessState.Initializing) ShowFeatureUpgrade(denied.Feature);
            return;
        }
        var logPath = Path.Combine(RuntimePaths.LogDirectory, "macexplorer_crash.log");
        try
        {
            Directory.CreateDirectory(RuntimePaths.LogDirectory);
            File.AppendAllText(logPath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] UI Thread Exception: {e.Exception}\n\n");
        }
        catch { }
        e.Handled = true;
    }

    internal static void RegisterOmniboxProviders()
    {
        OmniboxService.RegisterProvider(new PathOmniboxProvider());
        OmniboxService.RegisterProvider(new CommandOmniboxProvider(
            () => Services.GetRequiredService<Copilot.IAppCapabilityRegistry>()));
        // Search suggestions are backed by the app-wide FTS index, so the omnibox
        // reuses the same pipeline as in-window search, including OCR/AI tags.
        // Defer DI resolution of heavy index/DB services until the user opens omnibox search.
        OmniboxService.RegisterProvider(new OmniboxService.LazyOmniboxProvider(
            "Search", 10, () => new SearchOmniboxProvider(
                Services.GetService<IGlobalSearchScopeService>(),
                Services.GetRequiredService<ISearchService>(),
                Services.GetService<Services.Search.ISearchBackendStatusProvider>())));
        OmniboxService.RegisterProvider(new OmniboxService.LazyOmniboxProvider(
            "Pinned folders", 12, () => new PinnedFolderOmniboxProvider(Services.GetService<IPinnedFolderService>())));
        OmniboxService.RegisterProvider(new OmniboxService.LazyOmniboxProvider(
            "Recent", 15, () => new RecentDirectoryOmniboxProvider(Services.GetService<IFrequentFolderService>())));
    }

    public override void OnFrameworkInitializationCompleted()
    {
        MainWindow? mainWindow = null;
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.Args is { Length: > 0 } args &&
                Array.Exists(args, static a => string.Equals(a, "--folder-preview", StringComparison.OrdinalIgnoreCase)))
            {
                _desktop = desktop;
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new FrostedFolderPreviewWindow();
                base.OnFrameworkInitializationCompleted();
                return;
            }
            if (desktop.Args is { Length: > 0 } previewArgs &&
                Array.Exists(previewArgs, static a => string.Equals(a, "--control-preview", StringComparison.OrdinalIgnoreCase)))
            {
                _desktop = desktop;
                desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
                desktop.MainWindow = new ControlPreviewWindow();
                base.OnFrameworkInitializationCompleted();
                return;
            }

            _desktop = desktop;
            if (OperatingSystem.IsWindows() && desktop.Args is { Length: > 0 } exitArgs
                && Array.Exists(exitArgs, static a => string.Equals(a, ExitBackgroundCliArgument, StringComparison.OrdinalIgnoreCase)))
            {
                base.OnFrameworkInitializationCompleted();
                RequestExplicitExit();
                return;
            }
            desktop.ShutdownMode = OperatingSystem.IsMacOS()
                ? ShutdownMode.OnExplicitShutdown
                : ResolveWindowsShutdownMode(IsKeepRunningBackgroundEnabled());
            var launchTarget = RuntimePaths.TestRoot != null
                ? (Path: RuntimePaths.TestRoot, RevealInParent: false)
                : ParseLaunchTarget(desktop.Args);
            var startupPath = launchTarget.Path;
            var startupReveal = launchTarget.RevealInParent;
#if DEBUG
            Tools.Testing.FolderTabRestoreSmoke.Prepare();
            if (Tools.Testing.FolderTabRestoreSmoke.UseSavedSession) { startupPath = null; startupReveal = false; }
#endif
            mainWindow = CreateWindow(
                string.IsNullOrEmpty(startupPath) || VirtualPath.IsHomePath(startupPath) ? startupPath : Path.GetFullPath(startupPath),
                isPrimary: true,
                revealInParent: startupReveal);
#if WINDOWS
            if (RuntimePaths.TestRoot == null)
            {
                _windowsSingleInstance = new Platforms.Windows.Services.WindowsSingleInstanceBridge();
                _windowsSingleInstance.StartListening(HandleWindowsLaunchArgs);
                _windowsTray = new Platforms.Windows.Services.WindowsTrayController(
                    this,
                    openMainWindow: () => Dispatcher.UIThread.Post(() => _ = ShowMainWindow()),
                    openNewWindow: () => Dispatcher.UIThread.Post(() => _ = OpenNewWindow(null)),
                    quit: () => Dispatcher.UIThread.Post(RequestExplicitExit));
                if (IsKeepRunningBackgroundEnabled())
                    _windowsTray.SetVisible(true);
            }
#endif
            if (mainWindow != null)
            {
                desktop.MainWindow = mainWindow;
                mainWindow.Opened += OnStartupWindowOpened;
            }
            StartupProfiler.Mark("app_post_window_done", once: true);
            if (Services.GetRequiredService<IBackgroundTaskManager>() is BackgroundTaskManager operations)
                operations.OperationQueued += task => FileOperationWindow.Observe(operations, task, desktop);
            var stoppingPlugins = false;
            var pluginsStopped = false;
            desktop.ShutdownRequested += async (_, e) =>
            {
                if (pluginsStopped) return;
                e.Cancel = true;
                if (stoppingPlugins) return;
                stoppingPlugins = true;
                if (Services.GetRequiredService<IRemoteFileEditService>().HasPendingChanges)
                {
                    var owner = desktop.Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsActive)
                        ?? desktop.Windows.OfType<MainWindow>().FirstOrDefault();
                    if (owner != null && !await new ConfirmDialog("remote-edit.exit-title", "remote-edit.exit-message", "remote-edit.exit").ShowDialog<bool>(owner))
                    { stoppingPlugins = false; return; }
                }
                IsShuttingDown = true;
                MemoryPressureRelief.Current.Stop();
                SaveFolderTabSession();
                _startupUpdateCancellation.Cancel();
                try
                {
                    await RunShutdownStepAsync("startup-services", () => _startupServicesTask);
                    await Task.WhenAll(
                        RunShutdownStepAsync("directory-preferences", () => Services.GetRequiredService<IDirectoryPreferencesService>().FlushAsync()),
                        RunShutdownStepAsync("remote-edit", () => Services.GetRequiredService<IRemoteFileEditService>().StopAsync()),
                        RunShutdownStepAsync("background-tasks", async () =>
                        {
                            await Services.GetRequiredService<IBackgroundTaskManager>().ShutdownAsync();
                            await Services.GetRequiredService<IFileOperationHistoryService>().ClearHistoryAsync();
                        }),
                        RunShutdownStepAsync("localsend", () => ((IAsyncDisposable)Services.GetRequiredService<ILocalSendService>()).DisposeAsync().AsTask()),
                        _searchIndexerInitialized
                            ? RunShutdownStepAsync("search-indexer", () => Services.GetRequiredService<SearchIndexer>().DisposeAsync().AsTask())
                            : Task.CompletedTask,
                        RunShutdownStepAsync("plugins", () => Services.GetRequiredService<Services.Plugins.PluginManager>().DisposeAsync().AsTask()),
                        RunShutdownStepAsync("storage-maintenance", () => Services.GetRequiredService<ApplicationStorageMaintenance>().DisposeAsync().AsTask()),
                        RunShutdownStepAsync("folder-sizes", () =>
                        {
                            if (Services.GetService<IFolderSizeService>() is IDisposable disposable) disposable.Dispose();
                            return Task.CompletedTask;
                        }),
                        RunShutdownStepAsync("directory-change-notifier", () =>
                        {
                            if (Services.GetService<IDirectoryChangeNotifier>() is IDisposable disposable) disposable.Dispose();
                            return Task.CompletedTask;
                        }),
                        RunShutdownStepAsync("search-backends", () =>
                        {
                            if (Services.GetService<Services.Search.SearchMemoryCoordinator>() is { } memory) memory.Dispose();
                            if (Services.GetService<Services.Search.MxiFileIndexStore>() is { } mxi) mxi.Dispose();
                            if (Services.GetService<Services.Search.IExternalFilenameIndex>() is IDisposable ev) ev.Dispose();
                            if (Services.GetService<Services.Search.INtfsIndexProvider>() is IDisposable ntfs) ntfs.Dispose();
                            return Task.CompletedTask;
                        }));
                }
                finally { pluginsStopped = true; desktop.Shutdown(); }
            };
            desktop.Exit += (_, _) =>
            {
                FeatureAccess.UpgradeRequested -= ShowFeatureUpgrade;
                FeatureAccess.Current?.Dispose();
                FeatureAccess.Current = null;
                Services.GetService<Services.Subscriptions.SubscriptionService>()?.Dispose();
                _startupUpdateCancellation.Cancel();
                Services.GetRequiredService<FileDeliveryController>().Dispose();
                Services.GetRequiredService<BackgroundThemeService>().Dispose();
                Services.GetRequiredService<FolderIconStyleService>().Dispose();
                if (Services.GetService<ISettingsService>() is { } appSettings)
                    appSettings.SettingChanged -= OnGlobalDisplaySettingChanged;
                Services.GetService<StartupSnapshotService>()?.Dispose();
                DirectoryAccess.Current.Dispose();
                System.Threading.Interlocked.Exchange(ref _memoryDiagnostics, null)?.Dispose();
                _fileLoggerProvider?.FlushAndWait(TimeSpan.FromSeconds(2));
#if WINDOWS
                _windowsTray?.Dispose();
                _windowsTray = null;
                _windowsShellWindowsBridge?.Dispose();
                _windowsShellWindowsBridge = null;
                _windowsSingleInstance?.Dispose();
                _windowsSingleInstance = null;
                if (Services.GetService<IDefaultAppService>() is IDisposable disposableDefaultApp)
                    disposableDefaultApp.Dispose();
#endif
            };

            if (TryGetFeature(typeof(IActivatableLifetime)) is IActivatableLifetime activatable)
                activatable.Activated += OnApplicationActivated;

        }

        base.OnFrameworkInitializationCompleted();
        if (!Design.IsDesignMode && mainWindow != null)
        {
            var localSend = Services.GetRequiredService<ILocalSendService>();
            localSend.ConfirmReceiveAsync = ShowLocalSendReceiveAsync;
            localSend.RequestPinAsync = ShowLocalSendPinAsync;
        }

        if (mainWindow is { IsVisible: false })
        {
            mainWindow.ShowAndActivate();
        }

#if DEBUG
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_FOLDER_RENDER_SOAK") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FolderRenderSoak.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_FOLDER_COVER_STYLE_SMOKE") is "1" or "interactive" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FolderCoverStyleSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_DISK_MANAGEMENT_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.DiskManagementSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_SIDEBAR_GROUPS_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.SidebarGroupsSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_WINDOW_RESIZE_SMOKE") is "1" or "interactive" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.WindowResizeSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_FILE_OPERATION_SMOKE") == "1" && mainWindow != null)
        {
            var owner = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FileOperationWindowSmoke.RunAsync(owner), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_FILE_CONFLICT_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FileConflictSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_GIT_MENU_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.GitMenuSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_FEATURE_UPGRADE_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FeatureUpgradeSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_VIDEO_PREVIEW_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.VideoPreviewSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_GALLERY_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.GalleryPreviewSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_COLUMNS_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.MillerColumnsSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_GROUP_PRESETS_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.GroupPresetsSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_FEEDBACK_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FeedbackOptimizationSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_SHORTCUT_MATRIX") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.ShortcutMatrixSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (Tools.Testing.FolderTabRestoreSmoke.Phase != null && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FolderTabRestoreSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_TAB_GROUPS_SMOKE") != null && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.TabGroupsSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (Tools.Testing.FeatureAccessSmoke.Enabled && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FeatureAccessSmoke.ManualExpired
                ? Tools.Testing.FeatureAccessSmoke.PrepareManualExpiredAsync(smokeWindow)
                : Tools.Testing.FeatureAccessSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_TRAY_RESIDENT_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.TrayResidentSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_BACKGROUND_THEME_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.BackgroundThemeSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_BULK_PASTE_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.BulkPasteSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_TAG_CLIPBOARD_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.TagClipboardSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_DELIVERY_SMOKE") != null && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FileDeliverySmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_WINDOW_RENDER_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.WindowRenderSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_TASK_RING_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.TaskProgressRingSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_WEBDAV_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.WebDavMountSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_FILE_TYPE_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.FileTypeSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot != null && Environment.GetEnvironmentVariable("MACEXPLORER_WINDOW_OPEN_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(() => _ = Tools.Testing.WindowOpenSmoke.RunAsync(smokeWindow), TimeSpan.FromSeconds(1));
        }
        if (RuntimePaths.TestRoot is { } smokeRoot && Environment.GetEnvironmentVariable("MACEXPLORER_NETWORK_SMOKE") == "1" && mainWindow != null)
        {
            var smokeWindow = mainWindow;
            DispatcherTimer.RunOnce(async () =>
            {
                try
                {
                    if (smokeWindow.DataContext is MainWindowViewModel model)
                        await model.FileList.NavigateToAsync(VirtualPath.Network);
                    await Task.Delay(8000);
                    var discovery = Services.GetRequiredService<INetworkDiscoveryService>();
                    Console.Error.WriteLine($"Network smoke: {discovery.Servers.Count} servers, error={discovery.Error}");
                    File.WriteAllText(Path.Combine(smokeRoot, "network-smoke.json"),
                        System.Text.Json.JsonSerializer.Serialize(new NetworkSmokeReport(discovery.Servers, discovery.Error), AppJsonContext.Default.NetworkSmokeReport));
                }
                catch (Exception ex) { Console.Error.WriteLine(ex); }
            }, TimeSpan.FromSeconds(1));
        }
#endif

        PlatformModule.OnFrameworkInitializationCompleted(this);
#if DEMO_AUTOMATION
        if (mainWindow != null) Tools.DemoRecord.DemoAutomation.Start(mainWindow);
#endif
    }

    private static readonly TimeSpan ShutdownStepTimeout = TimeSpan.FromSeconds(3);

    private static async Task RunShutdownStepAsync(string step, Func<Task> action)
    {
        try
        {
            var task = action();
            var completed = await Task.WhenAny(task, Task.Delay(ShutdownStepTimeout)).ConfigureAwait(false);
            if (ReferenceEquals(completed, task))
                await task.ConfigureAwait(false);
            else
            {
                HasTimedOutShutdownStep = true;
                Services.GetService<ILogger<App>>()?.LogWarning("Shutdown step {Step} timed out after {TimeoutSeconds}s", step, ShutdownStepTimeout.TotalSeconds);
            }
        }
        catch (Exception ex) { Services.GetService<ILogger<App>>()?.LogDebug(ex, "Shutdown step {Step} failed", step); }
    }

    private static Window? LocalSendOwner()
        => _desktop?.Windows.OfType<MainWindow>().LastOrDefault(window => window.IsActive && window.IsVisible)
           ?? _desktop?.Windows.OfType<MainWindow>().LastOrDefault(window => window.IsVisible);

    internal static void ShowAboutWindow() => ShowAbout();

    private static void ShowAbout()
    {
        var owner = LocalSendOwner() ?? ShowMainWindow();
        if (owner is MainWindow mainWindow)
        {
            mainWindow.ShowAndActivate();
            mainWindow.ShowAbout();
        }
    }

    private static Task<LocalSendReceiveDecision> ShowLocalSendReceiveAsync(
        LocalSendIncomingRequest request, System.Threading.CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<LocalSendReceiveDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested || LocalSendListeningDialog.Active is not { IsVisible: true } owner)
                {
                    completion.TrySetResult(new LocalSendReceiveDecision(false, request.DefaultDirectory));
                    return;
                }

                var dialog = new LocalSendReceiveDialog(request);
                completion.TrySetResult(await dialog.ShowRequestAsync(owner, cancellationToken));
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        return completion.Task;
    }

    private static Task<string?> ShowLocalSendPinAsync(System.Threading.CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var dialog = new LocalSendPinDialog();
                completion.TrySetResult(await dialog.ShowRequestAsync(LocalSendOwner(), cancellationToken));
            }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        return completion.Task;
    }

    private void OnStartupWindowOpened(object? sender, EventArgs e)
    {
        if (sender is MainWindow window)
        {
            window.Opened -= OnStartupWindowOpened;
            if (RuntimePaths.TestRoot != null)
                StartMemoryDiagnosticsDeferred();
            _startupServicesTask = StartDeferredServicesAsync(window);
        }
        Dispatcher.UIThread.Post(Views.FileListView.PrepareFileDrag, DispatcherPriority.ApplicationIdle);
        if (DistributionChannel.IsAppStore)
            Dispatcher.UIThread.Post(async () =>
            {
                await Services.GetRequiredService<FeatureAccessService>().StartAsync();
                Services.GetRequiredService<SubscriptionService>().Start();
            }, DispatcherPriority.ApplicationIdle);
        _ = Task.Run(StartUpdateMonitorAsync);
        Services.GetRequiredService<ApplicationStorageMaintenance>().Start(OnStorageOptimizationRecommended);
        _ = StartSearchIndexAsync();
    }

    private void OnStorageOptimizationRecommended(DatabaseStorageStatus status)
    {
        if (_startupUpdateCancellation.IsCancellationRequested || IsShuttingDown) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_startupUpdateCancellation.IsCancellationRequested || IsShuttingDown) return;
            var window = _desktop?.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsActive)
                ?? _desktop?.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsVisible);
            window?.ShowStorageOptimizationToast(status);
        }, DispatcherPriority.Background);
    }

    private void StartMemoryDiagnosticsDeferred()
    {
        if (System.Threading.Volatile.Read(ref _memoryDiagnostics) != null || IsShuttingDown)
            return;
        try
        {
            var diagnostics = MacExplorer.Services.MemoryDiagnostics.Start(RuntimePaths.LogDirectory);
            if (System.Threading.Interlocked.CompareExchange(ref _memoryDiagnostics, diagnostics, null) != null)
                diagnostics.Dispose();
        }
        catch { }
    }

    private async Task StartDeferredServicesAsync(MainWindow window)
    {
        var token = _startupUpdateCancellation.Token;
        try
        {
            var compositor = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(window)?.Compositor;
            if (compositor != null) await compositor.RequestCommitAsync().WaitAsync(token);
            token.ThrowIfCancellationRequested();
            _fileLoggerProvider?.AttachTraceErrorListener();
            StartMemoryDiagnosticsDeferred();
            MemoryPressureRelief.Current.Start();
            _ = Task.Run(() => TabHibernationStore.Default.CleanupOrphanedSessions(), token);
#if WINDOWS
            if (RuntimePaths.TestRoot == null
                && Services.GetService<IDefaultAppService>() is Platforms.Windows.Services.WindowsDefaultAppService winDefaultApp)
            {
                _ = Task.Run(() =>
                {
                    if (token.IsCancellationRequested || IsShuttingDown) return;
                    try
                    {
                        winDefaultApp.SyncRuntimeHook();
                        winDefaultApp.DefaultStateChanged += enabled => Dispatcher.UIThread.Post(() => UpdateWindowsShellBridge(enabled));
                        var isDefault = winDefaultApp.IsDefaultFolderHandler();
                        Dispatcher.UIThread.Post(() => UpdateWindowsShellBridge(isDefault));
                    }
                    catch { }
                }, token);
            }
#endif
            var plugins = Services.GetRequiredService<Services.Plugins.PluginManager>();
            var tags = Services.GetRequiredService<IFileTagService>();
            await Task.Run(async () =>
            {
                try { token.ThrowIfCancellationRequested(); await plugins.InitializeAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch (Exception ex) { Services.GetService<ILogger<App>>()?.LogError(ex, "Plugin startup failed"); }
                token.ThrowIfCancellationRequested();
                await tags.RetryPendingAsync(token);
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Services.GetService<ILogger<App>>()?.LogError(ex, "Background service startup failed"); }
    }

    private async Task StartSearchIndexAsync()
    {
        var ct = _startupUpdateCancellation.Token;
        try
        {
            var settings = Services.GetService<ISettingsService>();
            SearchIndexSettings.MigrateLegacyMacOSDefaultIfNeeded(settings);
            if (!SearchIndexSettings.IsEnabled(settings))
                return;

            var delay = RuntimePaths.TestRoot != null ? TimeSpan.FromSeconds(2) : TimeSpan.FromSeconds(30);
            await Task.Delay(delay, ct).ConfigureAwait(false);
            if (!SearchIndexSettings.IsEnabled(settings))
                return;

            var roots = SearchIndexSettings.ResolveStartupRoots(settings, Services.GetService<IGlobalSearchScopeService>());
            var rootsToCrawl = MacExplorer.Services.Search.SearchBackendRoutingHelper.FilterSqliteCrawlRoots(
                roots,
                Services.GetService<MacExplorer.Services.Search.IExternalFilenameIndex>(),
                Services.GetService<MacExplorer.Services.Search.INtfsIndexProvider>());
            if (rootsToCrawl.Count == 0)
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
                indexer.EnsureRoot(root, includeHiddenFolders);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Services.GetService<ILogger<App>>()?.LogError(ex, "Search index startup failed"); }
    }

    private Task StartUpdateMonitorAsync()
    {
#if DEMO_AUTOMATION
        if (RuntimePaths.TestRoot != null) return Task.CompletedTask;
#endif
        var monitor = Services.GetRequiredService<AppUpdateMonitor>();
        monitor.NewUpdateDiscovered -= OnNewUpdateDiscovered;
        monitor.NewUpdateDiscovered += OnNewUpdateDiscovered;
        return monitor.StartAsync(_startupUpdateCancellation.Token);
    }

    private void OnNewUpdateDiscovered(Models.VersionInfo version)
    {
        var ct = _startupUpdateCancellation.Token;
        if (ct.IsCancellationRequested || IsShuttingDown)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (ct.IsCancellationRequested || IsShuttingDown)
                return;
            var window = _desktop?.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsActive)
                ?? _desktop?.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsVisible);
            window?.ShowUpdateAvailableToast(version);
        }, DispatcherPriority.Background);
    }

    public static MainWindow OpenNewWindow(string? path = null)
        => OpenNewWindow(path, restoreFolderTabsOnOpen: false);

    private static MainWindow OpenNewWindow(string? path, bool restoreFolderTabsOnOpen)
    {
        var source = _desktop?.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsActive)
                     ?? _desktop?.Windows.OfType<MainWindow>().LastOrDefault();
        var window = CreateWindow(path, isPrimary: restoreFolderTabsOnOpen, source);
        if (_desktop != null && (_desktop.MainWindow == null || !_desktop.Windows.Contains(_desktop.MainWindow)))
            _desktop.MainWindow = window;
        window.ShowAndActivate();
        return window;
    }

    internal static Window ShowMainWindow()
        => ShowOrCreateWindow(_desktop?.Windows.OfType<MainWindow>() ?? [],
            () => OpenNewWindow(null, restoreFolderTabsOnOpen: true));

    internal static Window ShowOrCreateWindow(System.Collections.Generic.IEnumerable<Window> windows, Func<Window> createWindow)
    {
        var candidates = windows.ToArray();
        var window = candidates.LastOrDefault(w => w.IsActive)
                     ?? candidates.LastOrDefault(w => w.IsVisible)
                     ?? candidates.LastOrDefault()
                     ?? createWindow();
        if (window.WindowState == WindowState.Minimized)
            window.WindowState = WindowState.Normal;
        ShowAndActivateWindow(window);
        return window;
    }

    private static void ShowAndActivateWindow(Window window)
    {
        if (window is MainWindow mainWindow) mainWindow.ShowAndActivate();
        else
        {
            window.Show();
            window.Activate();
        }
    }

    internal static void RecordActiveMainWindow(MainWindow window)
        => _lastActiveMainWindow = new WeakReference<MainWindow>(window);

    internal static void SaveFolderTabSession()
    {
        if (_desktop == null) return;
        var windows = _desktop.Windows.OfType<MainWindow>()
            .Where(window => !window.IsClosingForSession && !window.IsHiddenForTrayResident)
            .ToArray();
        if (windows.Length == 0) return; // Keep the last individually closed window when quitting without windows.
        var active = Array.FindLastIndex(windows, window => window.IsActive);
        if (active < 0 && _lastActiveMainWindow?.TryGetTarget(out var lastActive) == true)
            active = Array.IndexOf(windows, lastActive);
        SaveFolderWindowSession(FolderWindowSession.Capture(windows.Select(window => window.CaptureFolderTabs()),
            active >= 0 ? active : windows.Length - 1));
    }

    internal static void SaveLastWindowFolderTabs(MainWindow window)
    {
        if (!IsShuttingDown && _desktop?.Windows.OfType<MainWindow>()
            .All(candidate => ReferenceEquals(candidate, window) || candidate.IsClosingForSession) == true)
            SaveFolderWindowSession(FolderWindowSession.Capture([window.CaptureFolderTabs()], 0));
    }

    private static void SaveFolderWindowSession(FolderWindowSession session)
    {
        try { session.Save(Services.GetRequiredService<ISettingsService>()); }
        catch (Exception ex)
        {
            Services.GetService<ILogger<App>>()?.LogWarning(ex, "Could not save folder tabs before closing");
        }
    }

    internal static Task<FolderWindowSession?> ReadFolderWindowsAsync()
    {
        var settings = Services.GetRequiredService<ISettingsService>();
        return Task.Run(() => FolderWindowSession.Read(settings, MainWindow.CanRestoreFolder));
    }

    internal static void ShowRestoredFolderWindows(FolderWindowSession session)
    {
        for (var i = 0; i < session.Windows.Length; i++)
        {
            if (i == session.SelectedWindowIndex) continue;
            var window = CreateWindow(null, isPrimary: false, folderTabs: session.Windows[i]);
            window.ShowActivated = false;
            window.Show();
        }
    }

    private static readonly object MacResidentCleanupGate = new();
    private static CancellationTokenSource? _macResidentCleanupCts;
    internal static TimeSpan MacZeroWindowResidentDelay { get; set; } = TimeSpan.FromSeconds(2);

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_inputElement")]
    private static extern ref IInputElement? GetAvaloniaEditInputElement(AvaloniaEdit.RoutedCommand? _);

    /// <summary>
    /// AvaloniaEdit.RoutedCommand caches the last focused IInputElement in a static field without clearing it on LostFocus/Closed.
    /// Clear that reference when a window closes so closed windows (and their Metal/IOSurface backing stores) are immediately collectible.
    /// </summary>
    internal static void ReleaseAvaloniaEditFocusedElement(Window? closedWindow)
    {
        try
        {
            ref var focused = ref GetAvaloniaEditInputElement(null);
            var current = focused;
            if (current == null)
                return;

            if (ReferenceEquals(current, closedWindow)
                || (current is Visual visual
                    && (!visual.IsAttachedToVisualTree()
                        || (closedWindow != null && ReferenceEquals(TopLevel.GetTopLevel(visual), closedWindow)))))
            {
                focused = null;
            }
        }
        catch { }
    }

    internal static bool HasOtherMainWindows(Window closingWindow)
        => _desktop?.Windows.OfType<MainWindow>()
            .Any(w => !ReferenceEquals(w, closingWindow) && !w.IsClosingForSession) == true;

    internal static void CancelMacZeroWindowResidentCleanup()
    {
        CancellationTokenSource? previous;
        lock (MacResidentCleanupGate)
        {
            previous = _macResidentCleanupCts;
            _macResidentCleanupCts = null;
        }
        if (previous == null) return;
        try { previous.Cancel(); } catch { }
        previous.Dispose();
    }

    internal static void ScheduleMacZeroWindowResidentCleanup(Func<CancellationToken, Task>? actionOverride = null)
    {
        CancelMacZeroWindowResidentCleanup();
        var cts = new CancellationTokenSource();
        lock (MacResidentCleanupGate)
            _macResidentCleanupCts = cts;
        var delay = MacZeroWindowResidentDelay;
        _ = Task.Run(async () =>
        {
            try
            {
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay, cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || IsShuttingDown || IsExplicitExitRequested)
                    return;
                if (actionOverride != null)
                {
                    await actionOverride(cts.Token).ConfigureAwait(false);
                    return;
                }
                if (_desktop != null && _desktop.Windows.OfType<MainWindow>().Any())
                    return;
                await MemoryPressureRelief.Current.NotifyEnteredTrayResidentAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                lock (MacResidentCleanupGate)
                {
                    if (ReferenceEquals(_macResidentCleanupCts, cts))
                        _macResidentCleanupCts = null;
                }
                cts.Dispose();
            }
        });
    }

    private static MainWindow CreateWindow(string? path, bool isPrimary, MainWindow? source = null, FolderTabSession? folderTabs = null, bool revealInParent = false)
    {
        CancelMacZeroWindowResidentCleanup();
        var scope = Services.CreateScope();
        var window = new MainWindow { InitialNavigationPath = path, InitialRevealInParent = revealInParent, RestoreFolderTabsOnOpen = isPrimary, InitialFolderTabSession = folderTabs };
        var model = scope.ServiceProvider.GetRequiredService<MainWindowViewModel>();
        var restoreEnabled = Services.GetRequiredService<ISettingsService>().Get(FolderTabSession.EnabledKey, false);
        var initialPath = path ?? folderTabs?.Paths.FirstOrDefault()
            ?? (restoreEnabled ? model.FileList.GetRestorableDirectoryPath() : null);
        if (!string.IsNullOrEmpty(initialPath) && Path.IsPathFullyQualified(initialPath)
            && (!DistributionChannel.IsAppStore || DirectoryAccess.Current.CanAccess(initialPath)))
            model.FileList.PrepareInitialDirectoryView();
        window.DataContext = model;
        window.AttachScope(scope);
        window.Closed += OnMainWindowClosed;
        Services.GetRequiredService<WindowPlacementService>().Prepare(window, isPrimary, source);
        StartupProfiler.Mark("window_created", once: true);
        return window;
    }

    private static void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            window.Closed -= OnMainWindowClosed;
#if WINDOWS
            NotifyWindowsShellWindowClosed(window);
#endif
            ReleaseClosedMainWindow(_desktop, window);
            ReleaseAvaloniaEditFocusedElement(window);
            if (OperatingSystem.IsMacOS()
                && !IsShuttingDown
                && !IsExplicitExitRequested
                && _desktop != null
                && !_desktop.Windows.OfType<MainWindow>().Any(w => !ReferenceEquals(w, window)))
            {
                ScheduleMacZeroWindowResidentCleanup();
            }
#if WINDOWS
            // Exit cleanly when the last MainWindow closes unless optional tray resident mode is enabled.
            if (!IsShuttingDown && _desktop != null
                && !_desktop.Windows.OfType<MainWindow>().Any(w => !ReferenceEquals(w, window)))
            {
                if (ShouldStayAliveOnMainWindowClose(
                        IsKeepRunningBackgroundEnabled(),
                        IsExplicitExitRequested,
                        IsShuttingDown,
                        hasRemainingMainWindows: false))
                {
                    MemoryPressureRelief.Current.NotifyTabClosed();
                    return;
                }
                foreach (var extra in _desktop.Windows.ToArray())
                {
                    if (!ReferenceEquals(extra, window))
                    {
                        try { extra.Close(); } catch { }
                    }
                }
                _desktop.Shutdown();
            }
#endif
        }
    }

    internal static void ReleaseClosedMainWindow(IClassicDesktopStyleApplicationLifetime? desktop, Window closedWindow)
    {
        if (desktop == null)
            return;

        desktop.MainWindow = ResolveNextMainWindow(desktop.MainWindow, desktop.Windows, closedWindow);
    }

    internal static Window? ResolveNextMainWindow(Window? currentMainWindow, IReadOnlyList<Window> openWindows, Window closedWindow)
    {
        if (!ReferenceEquals(currentMainWindow, closedWindow))
            return currentMainWindow;

        return openWindows
            .OfType<MainWindow>()
            .LastOrDefault(candidate => !ReferenceEquals(candidate, closedWindow));
    }

    internal static Window? ResolveLiveWindow(IClassicDesktopStyleApplicationLifetime? desktop)
        => desktop == null ? null : ResolveLiveWindow(desktop.Windows, desktop.MainWindow);

    internal static Window? ResolveLiveWindow(IReadOnlyList<Window> openWindows, Window? currentMainWindow)
    {
        return openWindows.FirstOrDefault(window => window.IsActive)
            ?? openWindows.OfType<MainWindow>().LastOrDefault(window => window.IsVisible)
            ?? (currentMainWindow is { } main && openWindows.Contains(main) ? main : null)
            ?? openWindows.LastOrDefault(window => window.IsVisible)
            ?? openWindows.FirstOrDefault();
    }

    private static void ShowFeatureUpgrade(PremiumFeature feature)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var window = _desktop?.Windows.OfType<Controls.AppWindow>().FirstOrDefault(w => w.IsActive)
                ?? ShowMainWindow() as Controls.AppWindow;
            if (window != null) ShowAndActivateWindow(window);
            window?.ShowUpgrade(feature);
        });
    }

    private static async void OnApplicationActivated(object? sender, ActivatedEventArgs e)
    {
        if (_desktop == null) return;
        FeatureAccess.Current?.Refresh();
        if (DistributionChannel.IsAppStore)
            _ = Services.GetRequiredService<Services.Subscriptions.SubscriptionService>().RefreshAsync();

        if (e.Kind == ActivationKind.Reopen)
        {
            ShowMainWindow();
            return;
        }

        var path = GetActivatedPath(e);
        if (path == null) return;
        var window = _desktop.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsActive)
                     ?? _desktop.Windows.OfType<MainWindow>().LastOrDefault();

        if (window == null)
        {
            OpenNewWindow(path);
            return;
        }

        window.ShowAndActivate();
        if (!string.IsNullOrWhiteSpace(path))
            await window.NavigateToPathAsync(path);
    }

    internal static string? GetActivatedPath(ActivatedEventArgs e)
    {
        if (e is not FileActivatedEventArgs fileActivation)
            return null;

        var localPath = fileActivation.Files
            .Select(file => file.Path.LocalPath)
            .FirstOrDefault(path => Directory.Exists(path) || File.Exists(path));

        if (string.IsNullOrWhiteSpace(localPath)) return null;
        return Path.GetFullPath(localPath);
    }

    internal static (string? Path, bool RevealInParent) ParseLaunchTarget(string[]? args)
    {
        if (args == null || args.Length == 0)
            return (null, false);

        for (var i = 0; i < args.Length; i++)
        {
            var raw = args[i]?.Trim();
            if (string.IsNullOrEmpty(raw))
                continue;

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

#if WINDOWS
            if (Platforms.Windows.Services.WindowsDefaultAppService.IsHomeShellTarget(raw))
                return (VirtualPath.Home, false);
#endif

            var cleaned = raw.Trim('"');
            if (Directory.Exists(cleaned))
                return (Path.GetFullPath(cleaned), false);
            if (File.Exists(cleaned))
                return (Path.GetFullPath(cleaned), true);
        }

        return (null, false);
    }

    internal static async Task<bool> RevealPathInMainWindowAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || _desktop == null || IsShuttingDown)
            return false;

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            return false;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                var window = _desktop.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsActive)
                             ?? _desktop.Windows.OfType<MainWindow>().LastOrDefault(w => w.IsVisible)
                             ?? _desktop.Windows.OfType<MainWindow>().LastOrDefault();
                if (window == null)
                {
                    tcs.TrySetResult(false);
                    return;
                }

                if (window.WindowState == WindowState.Minimized)
                    window.WindowState = WindowState.Normal;
                window.ShowAndActivate();
#if WINDOWS
                if (window.TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != IntPtr.Zero)
                    Platforms.Windows.Native.WindowsWinEHook.BringWindowToFront(hwnd);
#endif
                await window.RevealPathAsync(fullPath);
                tcs.TrySetResult(true);
            }
            catch
            {
                tcs.TrySetResult(false);
            }
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    internal static bool IsKeepRunningBackgroundEnabled()
        => OperatingSystem.IsWindows()
           && (Services?.GetService<ISettingsService>()?.Get(KeepRunningBackgroundKey, false) ?? false);

    internal static ShutdownMode ResolveWindowsShutdownMode(bool keepRunningBackground)
        => keepRunningBackground ? ShutdownMode.OnExplicitShutdown : ShutdownMode.OnLastWindowClose;

    internal static bool ShouldStayAliveOnMainWindowClose(
        bool keepRunningBackground,
        bool isExplicitExitRequested,
        bool isShuttingDown,
        bool hasRemainingMainWindows)
        => !isShuttingDown && !isExplicitExitRequested && keepRunningBackground && !hasRemainingMainWindows;

    internal static bool ShouldHideInsteadOfClose(Window window)
    {
        if (!OperatingSystem.IsWindows() || _desktop == null)
            return false;
        var hasOtherMainWindows = _desktop.Windows.OfType<MainWindow>()
            .Any(w => !ReferenceEquals(w, window) && !w.IsClosingForSession);
        return ShouldStayAliveOnMainWindowClose(
            IsKeepRunningBackgroundEnabled(),
            IsExplicitExitRequested,
            IsShuttingDown,
            hasOtherMainWindows);
    }

    internal static void ApplyKeepRunningBackgroundSetting(bool enabled)
    {
#if WINDOWS
        if (_desktop == null || IsShuttingDown)
            return;
        _desktop.ShutdownMode = ResolveWindowsShutdownMode(enabled);
        _windowsTray?.SetVisible(enabled);
#endif
    }

    internal static void RequestExplicitExit()
    {
        CancelMacZeroWindowResidentCleanup();
        IsExplicitExitRequested = true;
        _desktop?.Shutdown();
    }

#if WINDOWS
    private void UpdateWindowsShellBridge(bool enabled)
    {
        if (_desktop == null || IsShuttingDown)
            return;

        _desktop.ShutdownMode = ResolveWindowsShutdownMode(IsKeepRunningBackgroundEnabled());

        if (enabled)
        {
            _windowsShellWindowsBridge ??= new Platforms.Windows.Native.WindowsShellWindowsBridge(path => _ = RevealPathInMainWindowAsync(path));
        }
        else
        {
            _windowsShellWindowsBridge?.Dispose();
            _windowsShellWindowsBridge = null;
        }
    }

    internal static void NotifyWindowsShellWindowNavigated(Window window, string? directoryPath)
    {
        if (_windowsShellWindowsBridge == null || string.IsNullOrWhiteSpace(directoryPath))
            return;

        if (window.TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != IntPtr.Zero)
            _windowsShellWindowsBridge.NotifyNavigated(hwnd, directoryPath);
    }

    internal static void NotifyWindowsShellWindowClosed(Window window)
    {
        if (_windowsShellWindowsBridge == null)
            return;

        if (window.TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != IntPtr.Zero)
            _windowsShellWindowsBridge.NotifyWindowClosed(hwnd);
    }

    internal static void HandleWindowsLaunchArgs(string[] args)
    {
        StartupProfiler.Mark("tray_summon_received");
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (_desktop == null || IsShuttingDown)
                    return;

                if (Array.Exists(args, static a => string.Equals(a, ExitBackgroundCliArgument, StringComparison.OrdinalIgnoreCase)))
                {
                    RequestExplicitExit();
                    return;
                }

                var (path, revealInParent) = ParseLaunchTarget(args);
                var hadVisibleWindow = _desktop.Windows.OfType<MainWindow>().Any(w => w.IsVisible);
                var wasHiddenInTray = !hadVisibleWindow
                    && _desktop.Windows.OfType<MainWindow>().LastOrDefault() is { IsHiddenForTrayResident: true };
                var window = ShowMainWindow() as MainWindow;
                if (window == null)
                    return;

                await window.WaitForTrayResetAsync();

                if (window.TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != IntPtr.Zero)
                    Platforms.Windows.Native.WindowsWinEHook.BringWindowToFront(hwnd);

                if (StartupProfiler.IsEnabled && !hadVisibleWindow)
                {
                    var compositor = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(window)?.Compositor;
                    if (compositor != null)
                        await compositor.RequestCommitAsync();
                    StartupProfiler.Mark("tray_summon_revealed");
                }

                if (string.IsNullOrEmpty(path))
                    return;

                if (VirtualPath.IsHomePath(path))
                {
                    if (!wasHiddenInTray || !window.IsSingleCleanHomeTab)
                        await window.OpenNewTabAsync(VirtualPath.Home);
                    return;
                }

                if (revealInParent)
                    await window.RevealPathAsync(path);
                else if (wasHiddenInTray && window.IsSingleCleanHomeTab)
                {
                    if (Directory.Exists(path))
                        NotifyWindowsShellWindowNavigated(window, path);
                    await window.NavigateToPathAsync(path);
                }
                else
                {
                    if (Directory.Exists(path))
                        NotifyWindowsShellWindowNavigated(window, path);
                    await window.OpenNewTabAsync(path);
                }
            }
            catch { }
        });
    }
#endif

    internal static void CloseDatabaseConnections()
    {
        if (Services == null) return;
        Type[] databaseServices =
        [
            typeof(ISettingsService),
            typeof(IFileTagService),
            typeof(IAiTagService),
            typeof(IFrequentFolderService),
            typeof(IOpenWithAppService),
            typeof(IPinnedFolderService),
            typeof(IRatingService)
        ];
        foreach (var type in databaseServices)
        {
            try { (Services.GetService(type) as IDisposable)?.Dispose(); }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Closing {type.Name} failed: {ex.Message}"); }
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
#if DEBUG
        if (Tools.Testing.FeatureAccessSmoke.Enabled)
            services.AddSingleton(_ => new SubscriptionService(Tools.Testing.FeatureAccessSmoke.Store, true, Tools.Testing.FeatureAccessSmoke.Clock));
#endif
        var indexConfig = new IndexConfiguration();
        var databaseExistedBeforeStartup = File.Exists(indexConfig.DatabasePath);
        services.AddSingleton(indexConfig);
        services.AddSingleton(_ => new ApplicationStorageMaintenance());
        services.AddSingleton(sp =>
        {
            var factory = new DatabaseConnectionFactory(indexConfig.DatabasePath);
            SqliteSchema.EnsureInitialized(factory);
            StartupProfiler.Mark("db_schema_done", once: true);
            return factory;
        });
        services.AddSingleton<IRemoteConnectionService>(sp => new Services.Impl.RemoteConnectionService(
            sp.GetService<ILogger<Services.Impl.RemoteConnectionService>>())
            { ConfirmHostKeyAsync = Views.Dialogs.SftpHostKeyConsent.ConfirmAsync,
                RequestPrivateKeyPassphraseAsync = Views.Dialogs.SftpPrivateKeyConsent.RequestAsync });
        services.AddSingleton<INetworkMountService, NetworkMountService>();
        services.AddSingleton<IServerConnectionCoordinator, ServerConnectionCoordinator>();
        services.AddSingleton<INetworkDiscoveryService, NetworkDiscoveryService>();
        services.AddSingleton<INetworkLocationService, NetworkLocationService>();
        services.AddSingleton<SftpFileService>();
        services.AddSingleton(new Services.Impl.StartupDatabaseState(databaseExistedBeforeStartup));
        services.AddSingleton<IRemoteFileService>(sp => sp.GetRequiredService<SftpFileService>());
        services.AddSingleton<IRemoteFileEditService, Services.Impl.RemoteFileEditService>();
        services.AddSingleton<IFileConflictResolver, UiFileConflictResolver>();
        services.AddSingleton<IFileService>(sp => new CompositeFileService(
            sp.GetRequiredKeyedService<IFileService>("local"),
            sp.GetRequiredService<IRemoteFileService>(),
            sp.GetService<IBackgroundTaskManager>(), sp.GetRequiredService<IRemoteConnectionService>(),
            () => sp.GetRequiredService<IFileOperationHistoryService>(), sp.GetRequiredService<IRatingService>(),
            sp.GetRequiredService<IFileConflictResolver>(), sp.GetService<IFileTagService>(), sp.GetService<IAiTagService>(),
            sp.GetService<HomeWorkspaceService>()));
        services.AddSingleton<IOpenWithAppService>(sp => new OpenWithAppService(sp.GetRequiredService<DatabaseConnectionFactory>(), sp.GetService<ILogger<OpenWithAppService>>()));
        services.AddSingleton<ApplicationOpenCommandService>();
        services.AddSingleton<Services.Plugins.PluginManager>();
        services.AddSingleton<Services.Preview.PreviewPluginProviderRegistry>();
        services.AddSingleton<Services.Plugins.PluginContributionCoordinator>();
        services.AddSingleton<SearchCatalog>();
        services.AddSingleton<SearchIndexer>(sp =>
        {
            _searchIndexerInitialized = true;
            return new SearchIndexer(
                sp.GetRequiredService<SearchCatalog>(),
                sp.GetRequiredService<IndexConfiguration>(),
                sp.GetRequiredService<IPinyinInitials>(),
                sp.GetRequiredService<ISearchChangeSource>())
            {
                AutoIndexEnabledProvider = () => SearchIndexSettings.IsEnabled(sp.GetService<ISettingsService>())
            };
        });
        services.AddSingleton<Services.Search.ISearchBackendStatusProvider>(sp =>
            new Services.Search.SearchBackendStatusProvider(
                sp.GetService<Services.Search.IExternalFilenameIndex>(),
                sp.GetService<Services.Search.INtfsIndexProvider>()));
        services.AddSingleton<Services.Search.MxiFileIndexStore>(sp =>
            new Services.Search.MxiFileIndexStore(
                sp.GetRequiredService<IndexConfiguration>(),
                sp.GetService<IPinyinInitials>(),
                sp.GetService<Services.Search.ISearchChangeSource>(),
                settings: sp.GetService<ISettingsService>(),
                scope: sp.GetService<IGlobalSearchScopeService>()));
        services.AddSingleton<Services.Search.SearchMemoryCoordinator>(sp =>
            new Services.Search.SearchMemoryCoordinator(
                sp.GetService<Services.Search.INtfsIndexProvider>(),
                sp.GetService<Services.Search.IExternalFilenameIndex>(),
                mxiStore: sp.GetService<Services.Search.MxiFileIndexStore>()));
        services.AddSingleton<IFolderSizeService>(sp =>
        {
            var service = new Services.Impl.FolderSizeService(
                sp.GetService<DatabaseConnectionFactory>(),
                sp.GetService<ISettingsService>(),
                sp.GetService<Services.Search.IExternalFilenameIndex>());
            if (sp.GetService<IDirectoryChangeNotifier>() is Services.Impl.DirectoryChangeNotifier notifier)
                notifier.DirectoriesChanged += service.NotifyPathsChanged;
            if (sp.GetService<Services.Search.INtfsIndexProvider>() is { } ntfs)
                ntfs.DirectoriesChanged += service.NotifyPathsChanged;
            return service;
        });
        services.AddSingleton<Platforms.MacCatalyst.Services.MacSearchService>(sp =>
            new Platforms.MacCatalyst.Services.MacSearchService(
                sp.GetRequiredService<SearchCatalog>(),
                sp.GetRequiredService<SearchIndexer>(),
                sp.GetRequiredService<IFileService>(),
                sp.GetRequiredService<IPinyinInitials>(),
                sp.GetService<ISettingsService>(),
                sp.GetService<Services.Search.IExternalFilenameIndex>(),
                sp.GetService<Services.Search.INtfsIndexProvider>(),
                sp.GetService<Services.Search.ISearchBackendStatusProvider>(),
                sp.GetService<Services.Search.MxiFileIndexStore>()));
        services.AddSingleton<ISearchService>(sp => sp.GetRequiredService<Platforms.MacCatalyst.Services.MacSearchService>());
        services.AddSingleton<IGlobalSearchService>(sp => sp.GetRequiredService<Platforms.MacCatalyst.Services.MacSearchService>());
        services.AddSingleton<ISearchSessionService>(sp => sp.GetRequiredService<Platforms.MacCatalyst.Services.MacSearchService>());
        services.AddSingleton<ISettingsService, Services.Impl.SettingsService>();
        var snapshotService = new Services.Impl.StartupSnapshotService();
        snapshotService.PreloadInBackground();
        services.AddSingleton(snapshotService);
        services.AddSingleton<FolderIconStyleService>();
        services.AddSingleton<BackgroundThemeService>();
        services.AddSingleton<ILocalizationService, Services.Impl.LocalizationService>();
        services.AddSingleton<IShortcutService, ShortcutService>();
        services.AddSingleton<ILocalSendService, Services.Impl.LocalSendService>();
        services.AddSingleton<Copilot.CopilotSettings>();
        services.AddSingleton<Copilot.CopilotCredentialStore>();
        services.AddSingleton<Copilot.CopilotStore>();
        services.AddSingleton<Copilot.CopilotSkillCatalog>();
        services.AddSingleton<Copilot.CopilotContentExtractor>();
        services.AddSingleton<Copilot.IAppCapabilityRegistry, Copilot.AppCapabilityRegistry>();
        services.AddSingleton<HomeWorkspaceService>();
        services.AddSingleton<FileDeliveryService>();
        services.AddSingleton<FileDeliveryController>();
        services.AddSingleton<IAppTrialStore, AppTrialStore>();
        services.AddSingleton(sp => new FeatureAccessService(sp.GetService<SubscriptionService>(),
            sp.GetRequiredService<IAppTrialStore>(),
#if DEBUG
            DistributionChannel.IsAppStore || Tools.Testing.FeatureAccessSmoke.Enabled,
            time: Tools.Testing.FeatureAccessSmoke.Enabled ? Tools.Testing.FeatureAccessSmoke.Clock : null,
#else
            DistributionChannel.IsAppStore,
#endif
            logger: sp.GetService<ILogger<FeatureAccessService>>()));
        services.AddSingleton<HomeScriptRunner>();
        services.AddSingleton<IGlobalSearchScopeService, Services.Impl.GlobalSearchScopeService>();
        services.AddTransient<FileListColumnLayoutService>();
        services.AddSingleton<IDirectoryPreferencesService, DirectoryPreferencesService>();
        services.AddSingleton<WindowPlacementService>();
        services.AddSingleton<IRatingService, Services.Impl.RatingService>();
        services.AddSingleton<IFileTagService, Services.Impl.FileTagService>();
        services.AddSingleton<IFrequentFolderService>(sp => new Services.Impl.FrequentFolderService(sp.GetRequiredService<DatabaseConnectionFactory>(), RuntimePaths.HomeDirectory));
        services.AddSingleton<IGitStatusService>(sp => new Services.Impl.GitStatusService(sp.GetService<ILoggerFactory>()));
        services.AddSingleton<IGitWorkspaceService>(sp => new Services.Impl.GitWorkspaceService(
            sp.GetService<ISettingsService>(), sp.GetService<IGitStatusService>(), sp.GetService<ILoggerFactory>()));
        services.AddSingleton<IPinnedFolderService>(sp => new Services.Impl.PinnedFolderService(sp.GetRequiredService<DatabaseConnectionFactory>()));
        services.AddSingleton(sp => new ArchivePasswordVault(sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<DatabaseConnectionFactory>(), ArchivePasswordKeyFile.ReadLocalKey));
        services.AddSingleton<IArchiveService>(sp => new ArchiveService(sp.GetService<IBackgroundTaskManager>(),
            sp.GetService<IFileConflictResolver>(), sp.GetRequiredService<ArchivePasswordVault>()));
        services.AddSingleton<IBackgroundTaskManager>(sp => new Services.Impl.BackgroundTaskManager(sp.GetService<ILoggerFactory>(), sp.GetRequiredService<ISettingsService>()));
        services.AddSingleton<IBatchRenameService>(sp => new Services.Impl.BatchRenameService(
            sp.GetRequiredService<IFileService>(),
            sp.GetService<IAiTagService>(),
            sp.GetService<IPinnedFolderService>(),
            sp.GetService<IDirectoryChangeNotifier>(),
            sp.GetService<IFileTagService>(),
            sp.GetService<ILogger<Services.Impl.BatchRenameService>>(), sp.GetService<IMetadataService>(), sp.GetRequiredService<IRatingService>(),
            sp.GetService<HomeWorkspaceService>()));
        services.AddSingleton<IFileOperationHistoryService>(sp => new Services.Impl.FileOperationHistoryService(
            sp.GetRequiredService<IFileService>(),
            sp.GetService<IDirectoryChangeNotifier>(),
            sp.GetService<IFileTagService>(),
            sp.GetService<ILogger<Services.Impl.FileOperationHistoryService>>(), sp.GetRequiredService<IBatchRenameService>(), sp.GetRequiredService<IBackgroundTaskManager>(),
            sp.GetService<IAiTagService>(), sp.GetService<IPinnedFolderService>(), sp.GetRequiredService<IRatingService>(),
            sp.GetService<HomeWorkspaceService>()));
        services.AddSingleton<BatchRenameOperationService>();
        services.AddSingleton<IAiTagService>(sp => new Services.Impl.AiTagService(sp.GetRequiredService<DatabaseConnectionFactory>(), sp.GetService<ILoggerFactory>()));
        services.AddSingleton<Services.Impl.PhotoLocationConsent>();
        services.AddSingleton<PdfAnalysisService>();
        services.AddSingleton<DocumentContentExtractor>();
        services.AddSingleton<DocumentIndexService>();
        services.AddSingleton<IInteractionStyleService, Services.Impl.InteractionStyleService>();
        services.AddSingleton<ITypographyService, Services.Impl.TypographyService>();
        services.AddSingleton<HttpClient>(_ => new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(30), PooledConnectionLifetime = TimeSpan.FromMinutes(5) }) { Timeout = TimeSpan.FromMinutes(10) });
        services.AddSingleton<IAppUpdateService>(sp => AppUpdateService.Create(sp.GetRequiredService<HttpClient>()));
        services.AddSingleton(sp => new AppUpdateMonitor(
            ct => DistributionChannel.IsAppStore
                ? sp.GetRequiredService<IAppUpdateService>().CheckVersionAsync(ct)
                : StartupUpdateChecker.CheckAsync(ct),
            logger: sp.GetService<ILogger<AppUpdateMonitor>>()));
        services.AddSingleton<IDirectoryChangeNotifier, Services.Impl.DirectoryChangeNotifier>();
        services.AddSingleton<IDiskInformationService, DiskInformationService>();
        services.AddScoped<NavigationViewModel>(sp =>
        {
            var navigation = ActivatorUtilities.CreateInstance<NavigationViewModel>(sp);
            navigation.TrackHomeUsageWith(sp.GetRequiredService<HomeWorkspaceService>());
            return navigation;
        });
        services.AddScoped<FileOpsViewModel>();
        services.AddScoped<SearchViewModel>();
        services.AddScoped<ArchiveViewModel>();
        services.AddScoped<AiViewModel>(sp => new AiViewModel(sp.GetService<IAiTagService>(), sp.GetService<IThumbnailService>(), sp.GetService<IFileService>(), sp.GetService<IImageAnalysisService>(), sp.GetService<IBackgroundTaskManager>(), sp.GetService<ISettingsService>(), sp.GetService<ILogger<AiViewModel>>(), sp.GetService<PdfAnalysisService>()));
        services.AddScoped<PinnedFoldersViewModel>();
        services.AddScoped<SortFilterViewModel>();
        services.AddScoped<FileListViewModel>(sp =>
        {
            var nav = sp.GetRequiredService<NavigationViewModel>();
            var ops = sp.GetRequiredService<FileOpsViewModel>();
            var search = sp.GetRequiredService<SearchViewModel>();
            var archive = sp.GetRequiredService<ArchiveViewModel>();
            var ai = sp.GetRequiredService<AiViewModel>();
            var pinned = sp.GetRequiredService<PinnedFoldersViewModel>();
            var sort = sp.GetRequiredService<SortFilterViewModel>();
            StartupProfiler.Mark("di_filelist_subvms_done", once: true);
            var viewModel = new FileListViewModel(
                nav, ops, search, archive, ai, pinned, sort,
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
                sp.GetService<IFileTagService>(), sp.GetService<Services.Plugins.PluginManager>(),
                sp.GetService<IBackgroundTaskManager>(), null,
                null, airDropService: sp.GetRequiredService<IAirDropService>(),
                appCapabilitiesFactory: () => sp.GetRequiredService<Copilot.IAppCapabilityRegistry>(),
                gitWorkspaceService: sp.GetService<IGitWorkspaceService>());
            viewModel.UseLazyColdServices(
                remoteConnectionServiceFactory: () => Services.GetService<IRemoteConnectionService>(),
                sftpFileServiceFactory: () => Services.GetService<IRemoteFileService>(),
                remoteFileEditServiceFactory: () => Services.GetService<IRemoteFileEditService>(),
                openWithAppServiceFactory: () => Services.GetService<IOpenWithAppService>(),
                localSendServiceFactory: () => Services.GetService<ILocalSendService>());
            viewModel.UseColumnLayoutService(sp.GetRequiredService<FileListColumnLayoutService>());
            viewModel.UseDirectoryPreferences(sp.GetRequiredService<IDirectoryPreferencesService>());
            viewModel.UseDocumentIndex(() => Services.GetService<DocumentIndexService>());
            viewModel.UseStartupSnapshot(sp.GetService<StartupSnapshotService>());
            StartupProfiler.Mark("di_filelist_ctor_done", once: true);
            return viewModel;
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
