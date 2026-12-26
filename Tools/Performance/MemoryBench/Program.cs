using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using MacExplorer.Views.Dialogs;

internal static class Program
{
    internal static int NativeWindowsChecked { get; private set; }
    internal static int NativeWindowsRetained { get; private set; }
    private static readonly List<object> Samples = [];
    private static string Output = "";
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void RecordDiagnostic(string name, object data)
    {
        if (MacExplorer.Services.MemoryDiagnostics.IsEnabled)
            MacExplorer.Services.MemoryDiagnostics.Record(name, BenchJson.ToElement(data), BenchJsonContext.Default.JsonElement);
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is [StartupUpdateChecker.WorkerArgument])
        {
            MacExplorer.Program.Main(args);
            return;
        }
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MACEXPLORER_TEST_ROOT")))
            throw new InvalidOperationException("Run through Tools/Testing/run-isolated.sh.");
        Output = Path.GetFullPath(args.FirstOrDefault(arg => !arg.StartsWith("--", StringComparison.Ordinal)) ?? "outputs/memory-benchmark");
        var soakArgument = args.FirstOrDefault(arg => arg.StartsWith("--soak-minutes=", StringComparison.Ordinal));
        var soakMinutes = soakArgument == null ? 0 : double.Parse(soakArgument.Split('=')[1], System.Globalization.CultureInfo.InvariantCulture);
        var tabPerfArgument = args.FirstOrDefault(arg => arg.StartsWith("--tab-perf-minutes=", StringComparison.Ordinal));
        var tabPerfMinutes = tabPerfArgument == null ? 0 : double.Parse(tabPerfArgument.Split('=')[1], System.Globalization.CultureInfo.InvariantCulture);
        var lifetimeKind = args.FirstOrDefault(arg => arg.StartsWith("--lifetime-kind=", StringComparison.Ordinal))?.Split('=')[1];
        if (lifetimeKind != null && lifetimeKind is not ("tab" or "window" or "settings"))
            throw new ArgumentException("Unknown lifetime scenario.");
        if (soakArgument != null && (!double.IsFinite(soakMinutes) || soakMinutes < 1 || soakMinutes > 720))
            throw new ArgumentOutOfRangeException(nameof(args), "Soak duration must be between 1 and 720 minutes.");
        if (tabPerfArgument != null && (!double.IsFinite(tabPerfMinutes) || tabPerfMinutes < 0.5 || tabPerfMinutes > 720))
            throw new ArgumentOutOfRangeException(nameof(args), "Tab perf duration must be between 0.5 and 720 minutes.");
        Directory.CreateDirectory(Output);
        using var diagnostics = MacExplorer.Services.MemoryDiagnostics.Start(Path.Combine(Output, "diagnostics"));
        using var jitListener = MemoryRetentionProbe.Enabled ? new RetentionJitListener() : null;
        foreach (var name in new[] { "samples.json", "verification.json", "error.txt" }) File.Delete(Path.Combine(Output, name));
        var builder = AppBuilder.Configure<MacExplorer.App>().UsePlatformDetect();
        if (args.Contains("--software-rendering", StringComparer.Ordinal))
            builder.With(new AvaloniaNativePlatformOptions { RenderingMode = [AvaloniaNativeRenderingMode.Software], OverlayPopups = true });
        else
            builder.With(new AvaloniaNativePlatformOptions { OverlayPopups = true });
        builder
            .AfterSetup(_ =>
            {
                Dispatcher.UIThread.Post(async () =>
                {
                    if (tabPerfArgument != null) await TabPerformanceBenchmark.RunAsync(Output, TimeSpan.FromMinutes(tabPerfMinutes));
                    else if (soakArgument != null) await MemorySoak.RunAsync(Output, TimeSpan.FromMinutes(soakMinutes), lifetimeKind);
                    else await RunAsync();
                });
            })
            .StartWithClassicDesktopLifetime([]);
    }

    private static void Sample(string phase, bool collect = true)
    {
        if (collect)
        {
            GC.Collect(2, GCCollectionMode.Forced, true, true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, true, true);
        }
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        var sample = new { phase, pid = process.Id, utc = DateTime.UtcNow,
            physicalFootprintMiB = MacExplorer.Services.MemoryDiagnostics.ReadPhysicalFootprint() / 1048576.0,
            rssMiB = process.WorkingSet64 / 1048576.0, managedMiB = GC.GetTotalMemory(false) / 1048576.0,
            committedMiB = gc.TotalCommittedBytes / 1048576.0, heapMiB = gc.HeapSizeBytes / 1048576.0 };
        Samples.Add(sample);
        Console.WriteLine(BenchJson.Serialize(sample));
        File.WriteAllText(Path.Combine(Output, "samples.json"), BenchJson.Serialize(Samples, indented: true));
    }

    private static async Task RunAsync()
    {
        var lifetime = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        try
        {
            var quick = Environment.GetEnvironmentVariable("MACEXPLORER_MEMORY_QUICK") == "1";
            var window = (MainWindow)lifetime.MainWindow!;
            var model = (MainWindowViewModel)window.DataContext!;
            VerifyNativeFontReuse();
            await Task.Delay(quick ? 100 : 5000); Sample("startup", false);
            await Task.Delay(quick ? 100 : 20000); Sample("idle", false); Sample("baseline-gc");
            var data = Path.Combine(Environment.GetEnvironmentVariable("MACEXPLORER_TEST_ROOT")!, "fixtures");
            for (var d = 0; d < 4; d++)
            {
                var directory = Path.Combine(data, d.ToString()); Directory.CreateDirectory(directory);
                for (var f = 0; f < 500; f++) File.WriteAllText(Path.Combine(directory, $"file-{f:D4}.txt"), "memory benchmark");
            }
            for (var round = 0; round < (quick ? 0 : 3); round++)
            {
                for (var n = 0; n < 12; n++)
                {
                    await model.FileList.NavigateToAsync(Path.Combine(data, (n % 4).ToString()));
                    await Task.Delay(200);
                }
                Sample($"navigation-{(round + 1) * 12}-gc");
            }
            await model.FileList.NavigateToAsync(Environment.GetEnvironmentVariable("MACEXPLORER_TEST_ROOT")!);
            await Task.Delay(2000);
            var tabs = new List<WeakReference>();
            var close = typeof(MainWindow).GetMethod("CloseTabCoreAsync", PrivateInstance)!;
            var axNodes = 0;
            var closedTabBytes = new List<long>();
            for (var round = 0; round < (quick ? 1 : 3); round++)
            {
                for (var n = 0; n < 12; n++)
                {
                    await window.OpenNewTabAsync(Path.Combine(data, (n % 4).ToString()));
                    tabs.Add(new(model.SelectedTab!.FileList));
                    var currentNodes = ReadAccessibility(window);
                    Require(currentNodes > 1, "The active accessibility tree was lost.");
                    axNodes = Math.Max(axNodes, currentNodes);
                    await (Task)close.Invoke(window, [model.SelectedTab])!;
                    await Task.Delay(150);
                }
                await Task.Delay(500); Sample($"closed-tabs-{(round + 1) * 12}-gc");
                closedTabBytes.Add(GC.GetTotalMemory(false));
                Require(tabs.All(reference => !reference.IsAlive), "Closed tab view models survived collection.");
            }
            if (!quick)
                Require(closedTabBytes[^1] - closedTabBytes[0] < 8 * 1024 * 1024,
                    "Repeated closed tabs accumulated more than 8 MiB after warmup.");
            Require(axNodes > 1, "The native accessibility tree was not exercised.");
            var manager = new BackgroundTaskManager();
            var payloads = new List<WeakReference>();
            for (var n = 0; n < 30; n++) payloads.Add(await CompleteCapturedTaskAsync(manager, n));
            await Task.Delay(500); Sample("30-completed-tasks-gc");
            Require(payloads.All(reference => !reference.IsAlive), "Completed tasks retained their captured payloads.");
            Require(manager.Tasks.Count == 30, "Task summaries were lost.");
            var settings = new List<WeakReference>();
            for (var n = 0; n < 3; n++) settings.Add(await OpenAndCloseSettingsAsync(window, model.FileList));
            await Task.Delay(1000); Sample("closed-settings-gc");
            Require(settings.All(reference => !reference.IsAlive), "Closed settings windows survived collection.");
            Console.WriteLine("READY FOR HEAP SNAPSHOT");
            await Task.Delay(quick ? 100 : 60000);
            Sample(quick ? "idle-quick" : "idle-60s", false); Sample(quick ? "idle-quick-gc" : "idle-60s-gc");
            File.WriteAllText(Path.Combine(Output, "verification.json"), BenchJson.Serialize(new
            {
                version = typeof(MacExplorer.App).Assembly.GetName().Version?.ToString(), quick,
                closedTabs = tabs.Count, retainedTabs = tabs.Count(r => r.IsAlive),
                closedSettings = settings.Count, retainedSettings = settings.Count(r => r.IsAlive),
                retainedPayloads = payloads.Count(r => r.IsAlive), taskSummaries = manager.Tasks.Count, axNodes,
                closedTabGrowthMiB = (closedTabBytes[^1] - closedTabBytes[0]) / 1048576.0
            }, indented: true));
            GC.KeepAlive(manager);
            lifetime.Shutdown();
        }
        catch (Exception error)
        {
            File.WriteAllText(Path.Combine(Output, "error.txt"), error.ToString());
            Console.Error.WriteLine(error);
            if (Environment.GetEnvironmentVariable("MACEXPLORER_MEMORY_HOLD_ON_FAILURE") == "1") await Task.Delay(30000);
            lifetime.Shutdown(1);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> CompleteCapturedTaskAsync(BackgroundTaskManager manager, int n)
    {
        var payload = new byte[1024 * 1024]; Random.Shared.NextBytes(payload);
        var reference = new WeakReference(payload);
        await manager.RunAsync(new FileTaskRequest(BackgroundTaskKind.Copy, "probe", ["/tmp/memory-probe-" + n]),
            context => { context.Remember("payload", () => payload); return Task.FromResult(payload.Length); });
        return reference;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> OpenAndCloseSettingsAsync(Window owner, FileListViewModel model)
    {
        var dialog = new SettingsDialog { DataContext = model };
        dialog.Show(owner); await Task.Delay(300); ReadAccessibility(dialog);
        var reference = new WeakReference(dialog);
        dialog.Close(); await Task.Delay(300); return reference;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    // Force native AX wrappers to exist even when no screen reader is currently connected.
    internal static int ReadAccessibility(Window window)
    {
        var handle = window.TryGetPlatformHandle()!;
        var native = handle is IMacOSTopLevelPlatformHandle mac
            ? Send(mac.NSView, Selector("window"))
            : handle.HandleDescriptor == "NSView" ? Send(handle.Handle, Selector("window")) : handle.Handle;
        var seen = new HashSet<IntPtr>(); var pending = new Stack<IntPtr>(); pending.Push(native);
        var elementType = ObjCClass("AvnAccessibilityElement");
        while (pending.TryPop(out var current) && seen.Count < 10000)
        {
            if (current == IntPtr.Zero || !seen.Add(current)) continue;
            if (SendArgument(current, Selector("isKindOfClass:"), elementType) != IntPtr.Zero)
            {
                Require(Send(current, Selector("accessibilityParent")) != IntPtr.Zero,
                    "An active accessibility element lost its parent.");
                Require(Send(current, Selector("accessibilityWindow")) == native
                    && Send(current, Selector("accessibilityTopLevelUIElement")) == native,
                    "An active accessibility element lost its native window.");
            }
            var children = Send(current, Selector("accessibilityChildren"));
            var count = children == IntPtr.Zero ? 0 : (int)Send(children, Selector("count"));
            for (var i = 0; i < count; i++) pending.Push(SendIndex(children, Selector("objectAtIndex:"), (nuint)i));
        }
        return seen.Count;
    }

    internal static void VerifyNativeFontReuse()
    {
        Require(MacExplorer.TextShaping.PohTextShaping.IsActive,
            "The production POH font-table allocator was not installed.");
        FontShapingRegression.Verify();
        foreach (var name in new[] { "Helvetica", "Helvetica Neue" })
        foreach (var weight in new[] { Avalonia.Media.FontWeight.SemiBold, Avalonia.Media.FontWeight.Bold })
        {
            var typeface = new Avalonia.Media.Typeface(name, weight: weight);
            Require(Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(typeface, out var first),
                "A required native benchmark font was unavailable.");
            for (var index = 0; index < 50; index++)
                Require(Avalonia.Media.FontManager.Current.TryGetGlyphTypeface(typeface, out var repeated)
                    && ReferenceEquals(first, repeated), "Repeated native font lookup created another typeface.");
        }
    }

    internal static object ReadNativeWindows()
    {
        var app = Send(ObjCClass("NSApplication"), Selector("sharedApplication"));
        var windows = Send(app, Selector("windows"));
        var count = (int)Send(windows, Selector("count"));
        var shadowType = ObjCClass("MEWindowShadowWindow");
        var shadows = 0;
        var visible = 0;
        for (var index = 0; index < Math.Min(count, 4096); index++)
        {
            var window = SendIndex(windows, Selector("objectAtIndex:"), (nuint)index);
            if (SendArgument(window, Selector("isKindOfClass:"), shadowType) != IntPtr.Zero) shadows++;
            if (Send(window, Selector("isVisible")) != IntPtr.Zero) visible++;
        }
        return new { total = count, shadows, visible };
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint NativeReferenceCall(IntPtr instance);

    internal static IntPtr RetainNativeWindow(Window window)
    {
        var platform = typeof(TopLevel).GetProperty("PlatformImpl", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(window)!;
        FieldInfo? field = null;
        for (var t = platform.GetType(); t != null && field == null; t = t.BaseType)
            field = t.GetField("_native", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        var native = field?.GetValue(platform)
            ?? throw new InvalidOperationException($"Missing _native field on {platform.GetType().FullName}");
        PropertyInfo? prop = null;
        for (var t = native.GetType(); t != null && prop == null; t = t.BaseType)
            prop = t.GetProperty("NativePointer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
        if (prop == null)
        {
            foreach (var iface in native.GetType().GetInterfaces())
            {
                prop = iface.GetProperty("NativePointer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (prop != null) break;
            }
        }
        var pointer = (IntPtr)(prop?.GetValue(native)
            ?? throw new InvalidOperationException($"Missing NativePointer property on {native.GetType().FullName}"));
        var call = Marshal.GetDelegateForFunctionPointer<NativeReferenceCall>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), IntPtr.Size));
        call(pointer);
        return pointer;
    }

    internal static void ReleaseNativeWindow(IntPtr pointer)
    {
        var call = Marshal.GetDelegateForFunctionPointer<NativeReferenceCall>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(pointer), 2 * IntPtr.Size));
        var remaining = call(pointer);
        NativeWindowsChecked++;
        if (remaining != 0) NativeWindowsRetained++;
        RecordDiagnostic("soak.native_window_references", new { remaining });
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
    private static extern IntPtr ObjCClass(string name);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendArgument(IntPtr target, IntPtr selector, IntPtr argument);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
    private static extern IntPtr Selector(string name);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr target, IntPtr selector);
    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendIndex(IntPtr target, IntPtr selector, nuint index);
}
