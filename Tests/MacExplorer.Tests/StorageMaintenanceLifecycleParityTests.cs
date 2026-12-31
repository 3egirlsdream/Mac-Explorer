using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AwWindow = global::AwAUI.UI.Window;
using CompatMainWindow = MacExplorer.Views.MainWindow;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class StorageMaintenanceLifecycleParityTests : IDisposable
{
    private readonly string? _savedTestRoot;
    private readonly bool _savedShuttingDown;
    private readonly bool _savedBrowserLifetimeActive;
    private readonly bool _savedExplicitExit;
    private readonly Avalonia.Controls.Window? _savedMainWindow;
    private readonly Avalonia.Controls.Window[] _savedWindowList;

    public StorageMaintenanceLifecycleParityTests()
    {
        _savedTestRoot = Environment.GetEnvironmentVariable(RuntimePaths.TestRootVariable);
        _savedShuttingDown = App.IsShuttingDown;
        _savedBrowserLifetimeActive = App.BrowserLifetimeActive;
        _savedExplicitExit = App.IsExplicitExitRequested;
        _savedMainWindow = App.DesktopLifetime.MainWindow;
        _savedWindowList = App.DesktopLifetime.WindowList.ToArray();

        App.IsShuttingDown = false;
        App.BrowserLifetimeActive = false;
        App.IsExplicitExitRequested = false;
        App.DesktopLifetime.MainWindow = null;
        App.DesktopLifetime.WindowList.Clear();
        AwBrowserWindows.ResetForTests();
        DismissAllToasts();
    }

    public void Dispose()
    {
        DismissAllToasts();
        AwBrowserWindows.ResetForTests();
        Environment.SetEnvironmentVariable(RuntimePaths.TestRootVariable, _savedTestRoot);
        App.IsShuttingDown = _savedShuttingDown;
        App.BrowserLifetimeActive = _savedBrowserLifetimeActive;
        App.IsExplicitExitRequested = _savedExplicitExit;
        App.DesktopLifetime.WindowList.Clear();
        foreach (var window in _savedWindowList)
            App.DesktopLifetime.WindowList.Add(window);
        App.DesktopLifetime.MainWindow = _savedMainWindow;
    }

    [Fact]
    public async Task TestRoot_SharedMaintenance_DisablesRealBackgroundWorkAndPreservesIsolatedFiles()
    {
        var isolatedRoot = Path.Combine(Path.GetTempPath(), $"fkfinder-storage-parity-{Guid.NewGuid():N}");
        var legacyCacheDir = Path.Combine(isolatedRoot, ".macexplorer", "MacExplorer", "thumbnail-cache");
        var legacyCacheFile = Path.Combine(legacyCacheDir, "stale.bin");
        Directory.CreateDirectory(legacyCacheDir);
        await File.WriteAllBytesAsync(legacyCacheFile, [1, 2, 3, 4]);
        File.SetLastWriteTimeUtc(legacyCacheFile, DateTime.UtcNow.AddDays(-30));

        try
        {
            Environment.SetEnvironmentVariable(RuntimePaths.TestRootVariable, isolatedRoot);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(isolatedRoot)), RuntimePaths.TestRoot);

            var maintenance = new ApplicationStorageMaintenance();
            using var shutdown = new CancellationTokenSource();
            var uiPosts = new Queue<Action>();
            var toastCount = 0;

            var lifecycle = new Program.StorageMaintenanceLifecycle(
                startMaintenance: cb => maintenance.Start(cb),
                disposeMaintenance: maintenance.DisposeAsync,
                shutdownToken: shutdown.Token,
                isShuttingDown: () => false,
                hasActiveBrowserWindow: () => true,
                postToUi: uiPosts.Enqueue,
                showToast: (_, _, _) => toastCount++);

            Assert.True(lifecycle.StartOnce());
            Assert.True(lifecycle.IsStarted);

            var disposeTask = lifecycle.DisposeAsync().AsTask();
            var completed = await Task.WhenAny(disposeTask, Task.Delay(1000));
            Assert.Same(disposeTask, completed);
            await disposeTask;

            Assert.Empty(uiPosts);
            Assert.Equal(0, toastCount);
            Assert.True(File.Exists(legacyCacheFile));
        }
        finally
        {
            Environment.SetEnvironmentVariable(RuntimePaths.TestRootVariable, _savedTestRoot);
            try { Directory.Delete(isolatedRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MultiWindow_StartOnce_StartsSharedMaintenanceExactlyOnce()
    {
        var screen = CreateDefaultScreen();
        var primaryHost = new FakeBrowserWindowHost(screen) { IsVisible = true, IsActive = true };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => { });

        var factory = new FakeBrowserWindowFactory(screen);
        AwBrowserWindows.SetFactoryForTests(factory);

        var startCount = 0;
        using var shutdown = new CancellationTokenSource();
        var lifecycle = new Program.StorageMaintenanceLifecycle(
            startMaintenance: _ => Interlocked.Increment(ref startCount),
            disposeMaintenance: () => ValueTask.CompletedTask,
            shutdownToken: shutdown.Token,
            isShuttingDown: () => false,
            hasActiveBrowserWindow: () => true,
            postToUi: action => action(),
            showToast: (_, _, _) => { });

        // Primary window configure starts maintenance once.
        Assert.True(lifecycle.StartOnce());

        // Opening secondary browser windows and re-invoking StartOnce concurrently must not re-start.
        Assert.NotNull(AwBrowserWindows.Open(VirtualPath.Home));
        Assert.NotNull(AwBrowserWindows.Open(VirtualPath.Settings));
        Assert.Equal(3, AwBrowserWindows.OpenCount);

        var extraResults = await Task.WhenAll(
            Task.Run(() => lifecycle.StartOnce()),
            Task.Run(() => lifecycle.StartOnce()),
            Task.Run(() => lifecycle.StartOnce()));

        Assert.All(extraResults, started => Assert.False(started));
        Assert.Equal(1, startCount);
    }

    [Fact]
    public async Task StartOnce_WhenShutdownOrDisposed_DoesNotStartMaintenance()
    {
        var startCount = 0;

        using (var cancelledCts = new CancellationTokenSource())
        {
            cancelledCts.Cancel();
            var cancelledLifecycle = new Program.StorageMaintenanceLifecycle(
                startMaintenance: _ => startCount++,
                disposeMaintenance: () => ValueTask.CompletedTask,
                shutdownToken: cancelledCts.Token,
                isShuttingDown: () => false,
                hasActiveBrowserWindow: () => true,
                postToUi: action => action(),
                showToast: (_, _, _) => { });
            Assert.False(cancelledLifecycle.StartOnce());
        }

        using (var activeCts = new CancellationTokenSource())
        {
            var shuttingDownLifecycle = new Program.StorageMaintenanceLifecycle(
                startMaintenance: _ => startCount++,
                disposeMaintenance: () => ValueTask.CompletedTask,
                shutdownToken: activeCts.Token,
                isShuttingDown: () => true,
                hasActiveBrowserWindow: () => true,
                postToUi: action => action(),
                showToast: (_, _, _) => { });
            Assert.False(shuttingDownLifecycle.StartOnce());

            var disposedLifecycle = new Program.StorageMaintenanceLifecycle(
                startMaintenance: _ => startCount++,
                disposeMaintenance: () => ValueTask.CompletedTask,
                shutdownToken: activeCts.Token,
                isShuttingDown: () => false,
                hasActiveBrowserWindow: () => true,
                postToUi: action => action(),
                showToast: (_, _, _) => { });
            await disposedLifecycle.DisposeAsync();
            Assert.False(disposedLifecycle.StartOnce());
        }

        Assert.Equal(0, startCount);
    }

    [Fact]
    public async Task OptimizationCallback_ActiveBrowser_DispatchesToUiAndShowsInformationalToastOnly()
    {
        Action<DatabaseStorageStatus>? capturedCallback = null;
        var uiQueue = new Queue<Action>();
        var isActiveWindow = true;
        using var shutdown = new CancellationTokenSource();

        var lifecycle = new Program.StorageMaintenanceLifecycle(
            startMaintenance: cb => capturedCallback = cb,
            disposeMaintenance: () => ValueTask.CompletedTask,
            shutdownToken: shutdown.Token,
            isShuttingDown: () => false,
            hasActiveBrowserWindow: () => isActiveWindow,
            postToUi: uiQueue.Enqueue,
            showToast: static (message, kind, durationMs) =>
                ToastManager.Show(message, kind, durationMs, activate: null));

        Assert.True(lifecycle.StartOnce());
        Assert.NotNull(capturedCallback);

        var status = CreateReclaimableStatus(freeBytes: 128L * 1024 * 1024);
        Assert.True(status.NeedsOneTimeConversion);

        // Simulate background maintenance thread raising the notification.
        await Task.Run(() => capturedCallback!(status));

        // Must marshal to UI thread rather than mutating toast state directly on background thread.
        Assert.Single(uiQueue);
        Assert.Empty(ToastManager.Snapshot());

        uiQueue.Dequeue()();

        var toasts = ToastManager.Snapshot();
        var toast = Assert.Single(toasts);
        var formattedBytes = FileListStatusFormatter.FormatBytes(status.FreeBytes);
        var expectedMessage = Program.FormatStorageOptimizationToastMessage(status);

        Assert.Equal("info", toast.Kind);
        Assert.Null(toast.Activate);
        Assert.Equal(expectedMessage, toast.Message);
        Assert.Contains(formattedBytes, toast.Message);
        Assert.Contains(LocalizationText.Get("storage.optimize.toast_title", formattedBytes), toast.Message);
    }

    [Fact]
    public void OptimizationCallback_NoActiveBrowserOrShutdown_SuppressesToast()
    {
        Action<DatabaseStorageStatus>? capturedCallback = null;
        var uiQueue = new Queue<Action>();
        var hasActiveBrowser = false;
        var isShuttingDown = false;
        var shownMessages = new List<string>();
        using var shutdown = new CancellationTokenSource();

        var lifecycle = new Program.StorageMaintenanceLifecycle(
            startMaintenance: cb => capturedCallback = cb,
            disposeMaintenance: () => ValueTask.CompletedTask,
            shutdownToken: shutdown.Token,
            isShuttingDown: () => isShuttingDown,
            hasActiveBrowserWindow: () => hasActiveBrowser,
            postToUi: uiQueue.Enqueue,
            showToast: (message, _, _) => shownMessages.Add(message));

        Assert.True(lifecycle.StartOnce());
        var status = CreateReclaimableStatus(freeBytes: 96L * 1024 * 1024);

        // 1. No active browser window when UI callback executes -> suppressed.
        capturedCallback!(status);
        Assert.Single(uiQueue);
        uiQueue.Dequeue()();
        Assert.Empty(shownMessages);

        // 2. Window becomes inactive/closed AFTER callback is posted, BEFORE UI runs -> suppressed.
        hasActiveBrowser = true;
        capturedCallback!(status);
        Assert.Single(uiQueue);
        hasActiveBrowser = false;
        uiQueue.Dequeue()();
        Assert.Empty(shownMessages);

        // 3. App enters shutdown AFTER callback is posted, BEFORE UI runs -> suppressed.
        hasActiveBrowser = true;
        capturedCallback!(status);
        Assert.Single(uiQueue);
        isShuttingDown = true;
        uiQueue.Dequeue()();
        Assert.Empty(shownMessages);

        // 4. App already shutting down when callback arrives -> does not even post to UI.
        capturedCallback!(status);
        Assert.Empty(uiQueue);
        Assert.Empty(shownMessages);

        // 5. Shutdown token cancelled -> does not post to UI.
        isShuttingDown = false;
        shutdown.Cancel();
        capturedCallback!(status);
        Assert.Empty(uiQueue);
        Assert.Empty(shownMessages);
    }

    [Fact]
    public void HasActiveBrowserWindow_ReturnsFalseWhenNoOpenBrowserOrShuttingDown()
    {
        // Before browser lifetime is active.
        App.BrowserLifetimeActive = false;
        Assert.False(Program.HasActiveBrowserWindow());

        // Lifetime active, but zero open browser windows (e.g. macOS Dock-resident with all closed).
        App.BrowserLifetimeActive = true;
        Assert.Equal(0, AwBrowserWindows.OpenCount);
        Assert.False(Program.HasActiveBrowserWindow());

        // Register a browser window and close it -> OpenCount returns to 0 -> false.
        var screen = CreateDefaultScreen();
        var host = new FakeBrowserWindowHost(screen) { IsVisible = true, IsActive = true };
        AwBrowserWindows.RegisterPrimaryCore(host, new CompatMainWindow(), () => { });
        host.Close();
        Assert.Equal(0, AwBrowserWindows.OpenCount);
        Assert.False(Program.HasActiveBrowserWindow());

        // During shutdown -> always false.
        App.IsShuttingDown = true;
        Assert.False(Program.HasActiveBrowserWindow());
    }

    [Fact]
    public async Task ShutdownAllBounded_CancelsAndAwaitsMaintenanceDisposeBeforeClosingDatabaseAndPools()
    {
        var events = new List<string>();
        var workerStop = new CancellationTokenSource();
        var workerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerCancelled = false;
        var workerCompleted = false;
        var disposeCount = 0;

        var workerTask = Task.Run(async () =>
        {
            workerStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, workerStop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (workerStop.IsCancellationRequested)
            {
                workerCancelled = true;
                await Task.Delay(25).ConfigureAwait(false);
            }
            finally
            {
                workerCompleted = true;
            }
        });

        await workerStarted.Task;

        using var shutdown = new CancellationTokenSource();
        var lifecycle = new Program.StorageMaintenanceLifecycle(
            startMaintenance: _ => { },
            disposeMaintenance: async () =>
            {
                Interlocked.Increment(ref disposeCount);
                events.Add("maintenance-dispose-start");
                await workerStop.CancelAsync().ConfigureAwait(false);
                await workerTask.ConfigureAwait(false);
                events.Add("maintenance-dispose-complete");
            },
            shutdownToken: shutdown.Token,
            isShuttingDown: () => false,
            hasActiveBrowserWindow: () => true,
            postToUi: action => action(),
            showToast: (_, _, _) => { });

        Assert.True(lifecycle.StartOnce());

        var timeouts = new List<(string Name, int TimeoutMs)>();
        Program.ShutdownAllBounded(
            sp: null,
            storageMaintenance: lifecycle,
            closeDatabaseConnections: () => events.Add("close-db"),
            clearConnectionPools: () => events.Add("clear-pools"),
            timeoutMs: 2000,
            onTimeout: (name, ms) => timeouts.Add((name, ms)));

        Assert.Empty(timeouts);
        Assert.True(workerCancelled);
        Assert.True(workerCompleted);
        Assert.True(lifecycle.IsDisposed);
        Assert.Equal(1, disposeCount);
        Assert.Equal(
            ["maintenance-dispose-start", "maintenance-dispose-complete", "close-db", "clear-pools"],
            events);

        // DisposeAsync is idempotent.
        await lifecycle.DisposeAsync();
        Assert.Equal(1, disposeCount);
        workerStop.Dispose();
    }

    [Fact]
    public void ShutdownAllBounded_WhenMaintenanceDisposeHangs_LogsTimeoutAndAvoidsRacingDatabase()
    {
        var hungDispose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events = new List<string>();
        var timeouts = new List<(string Name, int TimeoutMs)>();
        using var shutdown = new CancellationTokenSource();

        var lifecycle = new Program.StorageMaintenanceLifecycle(
            startMaintenance: _ => { },
            disposeMaintenance: () =>
            {
                events.Add("maintenance-dispose-start");
                return new ValueTask(hungDispose.Task);
            },
            shutdownToken: shutdown.Token,
            isShuttingDown: () => false,
            hasActiveBrowserWindow: () => true,
            postToUi: action => action(),
            showToast: (_, _, _) => { });

        Assert.True(lifecycle.StartOnce());

        var sw = Stopwatch.StartNew();
        Program.ShutdownAllBounded(
            sp: null,
            storageMaintenance: lifecycle,
            closeDatabaseConnections: () => events.Add("close-db"),
            clearConnectionPools: () => events.Add("clear-pools"),
            timeoutMs: 120,
            onTimeout: (name, ms) => timeouts.Add((name, ms)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Expected bounded timeout, took {sw.Elapsed}");
        Assert.Equal([("storage-maintenance", 120)], timeouts);
        Assert.Equal(["maintenance-dispose-start"], events);

        // Faulting the abandoned task later must be observed safely without crashing.
        hungDispose.TrySetException(new InvalidOperationException("Simulated late maintenance failure"));
    }

    private static DatabaseStorageStatus CreateReclaimableStatus(long freeBytes)
    {
        const long pageSize = 4096;
        var freePages = freeBytes / pageSize;
        var pageCount = freePages * 2;
        return new DatabaseStorageStatus(
            DatabaseBytes: pageCount * pageSize,
            WalBytes: 0,
            FreeBytes: freeBytes,
            PageSize: pageSize,
            PageCount: pageCount,
            FreePages: freePages,
            AutoVacuumMode: 0);
    }

    private static void DismissAllToasts()
    {
        foreach (var item in ToastManager.Snapshot())
            ToastManager.Dismiss(item.Id);
    }

    private static BrowserScreenInfo CreateDefaultScreen()
        => new(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

    private sealed class FakeServiceScope : IServiceScope
    {
        public IServiceProvider ServiceProvider { get; } = new ServiceCollection().BuildServiceProvider();
        public void Dispose() { }
    }

    private sealed class FakeBrowserWindowHost(BrowserScreenInfo screen) : IBrowserWindowHost
    {
        public AwWindow? NativeWindow => null;
        public bool IsVisible { get; set; }
        public bool IsClosed { get; private set; }
        public bool IsActive { get; set; }
        public WindowState WindowState { get; set; } = WindowState.Normal;
        public (double X, double Y) Position { get; set; } = (100, 100);
        public (double Width, double Height) ClientSize { get; set; } = (1280, 800);

        public event Action? Activated;
        public event Action<bool>? IsActiveChanged;
        public event Action? PositionChanged;
        public event Action? Closed;

        public (double X, double Y) GetPosition() => Position;
        public void SetPosition(double x, double y)
        {
            Position = (x, y);
            PositionChanged?.Invoke();
        }

        public (double Width, double Height) GetClientSize() => ClientSize;
        public BrowserScreenInfo? GetCurrentScreen() => screen;
        public IReadOnlyList<BrowserScreenInfo> GetScreens() => [screen];

        public void Show()
        {
            IsVisible = true;
            IsActive = true;
            Activated?.Invoke();
            IsActiveChanged?.Invoke(true);
        }

        public void Close()
        {
            if (IsClosed) return;
            IsVisible = false;
            IsActive = false;
            IsClosed = true;
            Closed?.Invoke();
        }
    }

    private sealed class FakeBrowserWindowFactory(BrowserScreenInfo screen) : AwBrowserWindows.IBrowserWindowFactory
    {
        public AwBrowserWindows.CreatedBrowserWindow? CreateSecondary(string? normalizedPath, BrowserWindowPlacement placement)
        {
            var scope = new FakeServiceScope();
            var host = new FakeBrowserWindowHost(screen);
            var compat = new CompatMainWindow();
            return new AwBrowserWindows.CreatedBrowserWindow(
                host,
                AwWindow: null,
                compat,
                ActivateRoutes: () => { },
                Scope: scope,
                ViewModel: null,
                Shell: null,
                Services: scope.ServiceProvider,
                AttachOwner: null,
                AfterShow: null);
        }
    }
}
