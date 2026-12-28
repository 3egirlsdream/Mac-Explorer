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
        Services.Impl.StartupProfiler.Start();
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
        Services.Impl.StartupProfiler.Mark("single_instance_done", once: true);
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

        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
        // Avalonia's macOS render timer is backed by CVDisplayLink. macOS can
        // briefly report no active display (especially after sleep, wake, or
        // when launched from Xcode while the display is reconfiguring), which
        // otherwise makes Avalonia abort before the first window is created.
        if (OperatingSystem.IsMacOS())
            WaitForMacDisplayLinkAsync().GetAwaiter().GetResult();
        var builder = BuildAvaloniaApp();
        Services.Impl.StartupProfiler.Mark("builder_configured", once: true);
        builder.StartWithClassicDesktopLifetime(args);
        // The UI, task workers and search indexer have stopped. Keep exit strictly
        // bounded: never run a full-database VACUUM synchronously on shutdown.
        if (RuntimePaths.TestRoot == null && !App.HasTimedOutShutdownStep)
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
    {
        var win32Options = new Win32PlatformOptions
        {
            OverlayPopups = true
        };
#if WINDOWS
        var renderModeEnv = Environment.GetEnvironmentVariable("MACEXPLORER_WIN32_RENDER_MODE");
        if (!string.IsNullOrWhiteSpace(renderModeEnv))
        {
            win32Options.RenderingMode = renderModeEnv.Trim().ToLowerInvariant() switch
            {
                "angle" => [Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
                "wgl" => [Win32RenderingMode.Wgl, Win32RenderingMode.Software],
                "vulkan" => [Win32RenderingMode.Vulkan, Win32RenderingMode.AngleEgl, Win32RenderingMode.Software],
                "software" => [Win32RenderingMode.Software],
                _ => win32Options.RenderingMode
            };
        }
        var compModeEnv = Environment.GetEnvironmentVariable("MACEXPLORER_WIN32_COMP_MODE");
        if (!string.IsNullOrWhiteSpace(compModeEnv))
        {
            win32Options.CompositionMode = compModeEnv.Trim().ToLowerInvariant() switch
            {
                "winui" => [Win32CompositionMode.WinUIComposition, Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface],
                "dcomp" => [Win32CompositionMode.DirectComposition, Win32CompositionMode.RedirectionSurface],
                "swapchain" => [Win32CompositionMode.LowLatencyDxgiSwapChain, Win32CompositionMode.RedirectionSurface],
                "redirect" => [Win32CompositionMode.RedirectionSurface],
                _ => win32Options.CompositionMode
            };
        }
        if (Environment.GetEnvironmentVariable("MACEXPLORER_FAST_GPU_ADAPTER") == "1")
        {
            win32Options.GraphicsAdapterSelectionCallback = static adapters =>
            {
                for (var i = 0; i < adapters.Count; i++)
                {
                    var desc = adapters[i].Description;
                    if (desc?.Contains("Oray", StringComparison.OrdinalIgnoreCase) != true
                        && desc?.Contains("Basic Render", StringComparison.OrdinalIgnoreCase) != true)
                        return i;
                }
                return 0;
            };
        }
        if (Environment.GetEnvironmentVariable("MACEXPLORER_PRELOAD_ANGLE") == "1")
        {
            _ = Task.Run(static () =>
            {
                try { NativeLibrary.TryLoad("dxgi.dll", out _); } catch { }
                try { NativeLibrary.TryLoad("d3d11.dll", out _); } catch { }
                try
                {
                    var anglePath = Path.Combine(AppContext.BaseDirectory, "av_libglesv2.dll");
                    NativeLibrary.TryLoad(anglePath, out _);
                }
                catch { }
            });
        }
#endif
        var builder = AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new AvaloniaNativePlatformOptions
            {
                OverlayPopups = true
            })
            .With(win32Options)
            .With(new CompositionOptions
            {
                UseRegionDirtyRectClipping = true,
                MaxDirtyRects = 8
            })
            .With(new SkiaOptions
            {
                // On macOS unified memory, Skia's GPU resource cache counts directly toward
                // process phys_footprint. 64 MiB is ample for active Retina layers/icons without
                // holding 128+ MiB of stale preview/scroll textures while idle.
                MaxGpuResourceSizeBytes = OperatingSystem.IsMacOS()
                    ? 64L * 1024L * 1024L
                    : 128L * 1024L * 1024L
            })
            .AfterSetup(_ =>
            {
                SKGraphics.SetResourceCacheTotalByteLimit(
                    OperatingSystem.IsMacOS() ? 32 * 1024 * 1024 : 64 * 1024 * 1024);
                Services.Impl.StartupProfiler.Mark("after_setup_done", once: true);
            });
#if DEBUG
        builder = builder.LogToTrace();
#endif
        return builder;
    }
}
