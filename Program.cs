using Avalonia;
using Avalonia.Rendering.Composition;
using SkiaSharp;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace MacExplorer;

sealed class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
#if WINDOWS
        if (args is [Platforms.Windows.Services.WindowsDefaultAppService.RestoreCliArgument])
        {
            using var defaultApp = new Platforms.Windows.Services.WindowsDefaultAppService();
            var (ok, _) = defaultApp.ResetDefaultFolderHandler();
            Environment.ExitCode = ok ? 0 : 1;
            return;
        }
        if (Array.Exists(args, static a => string.Equals(a, Platforms.Windows.Native.WindowsDelegateExecuteServer.DelegateExecuteCliArgument, StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Platforms.Windows.Native.WindowsDelegateExecuteServer.RunStandaloneServer();
            return;
        }
        if (Platforms.Windows.Services.WindowsDefaultAppService.TryForwardVirtualShellArgument(args))
            return;
        if (RuntimePaths.TestRoot == null
            && !Array.Exists(args, static a => a is Tools.Testing.NativeBundleSmoke.Argument
                or Services.Impl.StartupUpdateChecker.WorkerArgument
                or "--folder-preview" or "--control-preview")
            && Platforms.Windows.Services.WindowsSingleInstanceBridge.TryForwardToRunningInstance(args))
        {
            return;
        }
#endif
#if DEMO_AUTOMATION
        Tools.DemoRecord.DemoAutomation.ValidateStartup();
#endif
        if (args is [Tools.Testing.NativeBundleSmoke.Argument])
        {
            Tools.Testing.NativeBundleSmoke.RunAsync().GetAwaiter().GetResult();
            return;
        }

        if (args is [Services.Impl.StartupUpdateChecker.WorkerArgument])
        {
            DistributionChannel.RequireWebsite("自更新工作进程");
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            Environment.ExitCode = Services.Impl.StartupUpdateChecker.RunWorkerAsync(
                new Services.Impl.AppUpdateService(http), Console.Out, Console.Error).GetAwaiter().GetResult();
            return;
        }

        using var memoryDiagnostics = Services.MemoryDiagnostics.Start(RuntimePaths.LogDirectory);
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        // Avalonia's macOS render timer is backed by CVDisplayLink. macOS can
        // briefly report no active display (especially after sleep, wake, or
        // when launched from Xcode while the display is reconfiguring), which
        // otherwise makes Avalonia abort before the first window is created.
        if (OperatingSystem.IsMacOS())
            WaitForMacDisplayLinkAsync().GetAwaiter().GetResult();
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        // The UI, task workers and search indexer have stopped. Keep exit strictly
        // bounded: never run a full-database VACUUM synchronously on shutdown.
        if (RuntimePaths.TestRoot == null)
        {
            App.CloseDatabaseConnections();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Services.Impl.DatabaseSpaceMaintenance.ReclaimFastOnExit(RuntimePaths.DatabasePath);
        }
#if WINDOWS
        // Guarantee no stray native/COM/WebView2 thread keeps a ghost process alive after UI exit.
        Environment.Exit(Environment.ExitCode);
#endif
    }

    private static async Task WaitForMacDisplayLinkAsync()
    {
        try
        {
            IntPtr displayLink;
            while (CVDisplayLinkCreateWithActiveCGDisplays(out displayLink) != 0)
                await Task.Delay(250).ConfigureAwait(false);

            if (displayLink != IntPtr.Zero)
                CVDisplayLinkRelease(displayLink);
        }
        catch (DllNotFoundException)
        {
            // Non-standard macOS environments may not expose CoreVideo; let
            // Avalonia perform its normal platform initialization in that case.
        }
        catch (EntryPointNotFoundException)
        {
        }
    }

    [DllImport("/System/Library/Frameworks/CoreVideo.framework/CoreVideo")]
    private static extern int CVDisplayLinkCreateWithActiveCGDisplays(out IntPtr displayLinkOut);

    [DllImport("/System/Library/Frameworks/CoreVideo.framework/CoreVideo")]
    private static extern void CVDisplayLinkRelease(IntPtr displayLink);

    private static void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var ex = e.ExceptionObject as Exception;
        var logPath = Path.Combine(RuntimePaths.LogDirectory, "macexplorer_crash.log");
        try { Directory.CreateDirectory(RuntimePaths.LogDirectory);
            File.AppendAllText(logPath,
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] UnhandledException: {ex}\n\n"); } catch { }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        var logPath = Path.Combine(RuntimePaths.LogDirectory, "macexplorer_crash.log");
        try { Directory.CreateDirectory(RuntimePaths.LogDirectory);
            File.AppendAllText(logPath,
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] UnobservedTaskException: {e.Exception}\n\n"); } catch { }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new AvaloniaNativePlatformOptions
            {
                OverlayPopups = true
            })
            .With(new Win32PlatformOptions
            {
                OverlayPopups = true
            })
            .With(new CompositionOptions
            {
                UseRegionDirtyRectClipping = true,
                MaxDirtyRects = 8
            })
            .With(new SkiaOptions
            {
                MaxGpuResourceSizeBytes = 24L * 1024L * 1024L
            })
            .AfterSetup(_ => SKGraphics.SetResourceCacheTotalByteLimit(16 * 1024 * 1024))
            .LogToTrace();
}
