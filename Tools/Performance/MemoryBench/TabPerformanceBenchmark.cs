using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer;
using MacExplorer.Controls;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using SkiaSharp;

/// <summary>
/// Deterministic 1-hour (or scaled) multi-tab memory + tab-switch latency benchmark.
/// Uses only APIs available on both pre-optimization and post-optimization builds so
/// before/after runs execute the exact same workload apples-to-apples.
/// </summary>
internal static class TabPerformanceBenchmark
{
    private static readonly MethodInfo CloseTab = typeof(MainWindow).GetMethod("CloseTabCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly PropertyInfo? IsHibernatedProperty = typeof(ExplorerTabViewModel).GetProperty("IsHibernated", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    private static string _output = "";
    private static long _sampleSequence;
    private static long _switchSequence;
    private static readonly Stopwatch Clock = new();

    internal static async Task RunAsync(string output, TimeSpan duration)
    {
        _output = output;
        var desktop = (IClassicDesktopStyleApplicationLifetime)Application.Current!.ApplicationLifetime!;
        var window = (MainWindow)desktop.MainWindow!;
        var model = (MainWindowViewModel)window.DataContext!;
        var root = RuntimePaths.TestRoot ?? throw new InvalidOperationException("Run through Tools/Testing/run-isolated.sh.");
        Clock.Restart();

        try
        {
            foreach (var name in new[] { "tab-perf-samples.jsonl", "switch-latencies.jsonl", "progress.json", "verification.json", "failure.json" })
                File.Delete(Path.Combine(output, name));

            var dirs = await Task.Run(() => CreateDeterministicFixtures(root));
            var quickScale = duration.TotalMinutes < 10;

            // Stage 0: 1-tab baseline
            await model.FileList.NavigateToAsync(dirs[0]);
            model.FileList.SetViewMode(ViewMode.List);
            await Task.Delay(quickScale ? 1500 : 5000);
            RecordMemory("baseline.1tab", window, model);

            // Stage 1: Open 4 tabs (2 medium, 1 large 2000-file, 1 media Grid)
            await window.OpenNewTabAsync(dirs[1]);
            await window.OpenNewTabAsync(dirs[4]); // 2000 files
            await window.OpenNewTabAsync(dirs[6]); // 120 PNG images
            model.SelectedTab!.FileList.SetViewMode(ViewMode.Grid);
            await WaitForUiIdleAsync();

            var fourTabs = model.Tabs.ToArray();
            for (var i = 0; i < fourTabs.Length; i++)
            {
                await MeasureSwitchAsync(window, model, fourTabs[i], "warmup-4tabs", i);
                ScrollAndSelect(window, fourTabs[i], i == 2 ? 320 : 120, Math.Min(15, Math.Max(0, fourTabs[i].FileList.Entries.Count - 1)));
                await Task.Delay(120);
            }
            await Task.Delay(quickScale ? 1000 : 3000);
            RecordMemory("4tabs.steady", window, model);

            // 40 timed hot switches across 4 tabs (10 full cycles)
            var hot4Rounds = quickScale ? 4 : 10;
            for (var round = 0; round < hot4Rounds; round++)
            {
                for (var i = 0; i < fourTabs.Length; i++)
                    await MeasureSwitchAsync(window, model, fourTabs[i], "hot-4tabs", i);
            }
            RecordMemory("4tabs.after-switches", window, model);

            // Stage 2: Expand to 8 tabs (add 2 medium, 1 large 2000-file, 1 media Grid)
            await window.OpenNewTabAsync(dirs[2]);
            await window.OpenNewTabAsync(dirs[3]);
            await window.OpenNewTabAsync(dirs[5]); // 2000 files
            await window.OpenNewTabAsync(dirs[7]); // 120 PNG images
            model.SelectedTab!.FileList.SetViewMode(ViewMode.Grid);
            await WaitForUiIdleAsync();

            var eightTabs = model.Tabs.ToArray();
            for (var i = 4; i < eightTabs.Length; i++)
            {
                await MeasureSwitchAsync(window, model, eightTabs[i], "warmup-8tabs", i);
                ScrollAndSelect(window, eightTabs[i], 180, Math.Min(10, Math.Max(0, eightTabs[i].FileList.Entries.Count - 1)));
                await Task.Delay(120);
            }
            await Task.Delay(quickScale ? 1000 : 3000);
            RecordMemory("8tabs.steady", window, model);

            // 48 timed switches across all 8 tabs (exercises eviction vs slot reuse)
            var hot8Rounds = quickScale ? 2 : 6;
            for (var round = 0; round < hot8Rounds; round++)
            {
                for (var i = 0; i < eightTabs.Length; i++)
                    await MeasureSwitchAsync(window, model, eightTabs[i], "hot-8tabs", i);
            }
            RecordMemory("8tabs.after-switches", window, model);

            // Stage 3: Split view expansion (1 -> 4 panes) & shrink (4 -> 1 pane)
            await MeasureSwitchAsync(window, model, eightTabs[0], "split-prep", 0);
            await window.SetPaneLayoutAsync(PaneLayout.FourGrid);
            await WaitForUiIdleAsync();
            await Task.Delay(quickScale ? 800 : 2000);
            RecordMemory("split.4panes", window, model);

            await window.SetPaneLayoutAsync(PaneLayout.Single);
            await WaitForUiIdleAsync();
            await Task.Delay(quickScale ? 3500 : 6000);
            RecordMemory("split.after-shrink", window, model);

            // Stage 4: Long soak (fills remaining time minus close-reclaim reserve)
            // In a 60-min run, 3 blocks x ~17.5 min naturally cross the 15-min hibernation threshold
            // while switching only tabs[0..3] and leaving tabs[4..7] idle in background.
            var reserveForClose = quickScale ? TimeSpan.FromSeconds(15) : TimeSpan.FromMinutes(2.5);
            var soakEnd = duration > reserveForClose ? duration - reserveForClose : TimeSpan.FromSeconds(10);
            var remaining = soakEnd - Clock.Elapsed;
            if (remaining > TimeSpan.FromSeconds(6))
            {
                const int blocks = 3;
                var blockDuration = TimeSpan.FromTicks(remaining.Ticks / blocks);
                var sampleInterval = quickScale ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(30);
                var switchInterval = quickScale ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(20);
                var occludedHold = quickScale ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(45);

                for (var block = 1; block <= blocks; block++)
                {
                    var blockStart = Clock.Elapsed;
                    var blockTargetEnd = blockStart + blockDuration;
                    var hotPhaseEnd = blockTargetEnd - occludedHold - TimeSpan.FromSeconds(quickScale ? 3 : 20);
                    if (hotPhaseEnd < blockStart + TimeSpan.FromSeconds(2))
                        hotPhaseEnd = blockStart + TimeSpan.FromSeconds(2);

                    RecordMemory($"soak.block{block}.start", window, model);

                    var hotCursor = 0;
                    var nextSwitch = Clock.Elapsed;
                    var nextSample = Clock.Elapsed + sampleInterval;

                    // Keep tabs[0..3] hot while tabs[4..7] remain untouched in background.
                    while (Clock.Elapsed < hotPhaseEnd)
                    {
                        var now = Clock.Elapsed;
                        if (now >= nextSwitch)
                        {
                            var targetIndex = hotCursor % 4;
                            hotCursor++;
                            await MeasureSwitchAsync(window, model, eightTabs[targetIndex], "soak-hot", targetIndex);
                            nextSwitch = Clock.Elapsed + switchInterval;
                        }
                        if (Clock.Elapsed >= nextSample)
                        {
                            RecordMemory($"soak.block{block}.hot", window, model);
                            nextSample = Clock.Elapsed + sampleInterval;
                        }
                        await Task.Delay(500);
                    }

                    // Brief minimized/occluded window idle phase to test idle compaction behavior.
                    RecordMemory($"soak.block{block}.pre-occluded", window, model);
                    window.WindowState = WindowState.Minimized;
                    await WaitForUiIdleAsync();
                    var occludedUntil = Clock.Elapsed + occludedHold;
                    while (Clock.Elapsed < occludedUntil)
                    {
                        await Task.Delay(quickScale ? 1500 : 15000);
                        RecordMemory($"soak.block{block}.occluded", window, model);
                    }
                    window.WindowState = WindowState.Normal;
                    await WaitForUiIdleAsync();
                    await Task.Delay(quickScale ? 500 : 2000);
                    RecordMemory($"soak.block{block}.post-occluded", window, model);

                    // Cold/wake test: visit the untouched background tabs[4..7].
                    for (var i = 4; i < eightTabs.Length; i++)
                    {
                        await MeasureSwitchAsync(window, model, eightTabs[i], "cold-wake", i);
                        await Task.Delay(quickScale ? 150 : 400);
                    }
                    RecordMemory($"soak.block{block}.after-wake", window, model);
                }
            }

            // Stage 5: Tab-close memory reclamation (open Settings + close 8 tabs down to 1)
            await window.OpenNewTabAsync(VirtualPath.Settings);
            await WaitForUiIdleAsync();
            await Task.Delay(quickScale ? 500 : 2000);
            RecordMemory("close.before", window, model);

            var keeper = eightTabs[0];
            await MeasureSwitchAsync(window, model, keeper, "close-prep", 0);
            foreach (var tab in model.Tabs.Where(t => !ReferenceEquals(t, keeper)).ToArray())
            {
                await (Task)CloseTab.Invoke(window, [tab])!;
                await Task.Delay(80);
            }
            await WaitForUiIdleAsync();
            RecordMemory("close.immediate", window, model);

            await Task.Delay(5000);
            RecordMemory("close.after-5s", window, model);

            await Task.Delay(quickScale ? 3000 : 25000);
            RecordMemory("close.after-30s", window, model);

            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            await Task.Delay(1000);
            RecordMemory("close.after-forced-gc", window, model);

            File.WriteAllText(Path.Combine(output, "verification.json"), JsonSerializer.Serialize(new
            {
                completed = true,
                requestedMinutes = duration.TotalMinutes,
                elapsedMinutes = Clock.Elapsed.TotalMinutes,
                memorySamples = _sampleSequence,
                switchSamples = _switchSequence,
                supportsHibernation = IsHibernatedProperty != null
            }, PrettyJson));

            desktop.Shutdown();
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(output, "failure.json"), JsonSerializer.Serialize(new
            {
                completed = false,
                exception = ex.GetType().Name,
                message = ex.Message,
                stack = ex.StackTrace,
                elapsedSeconds = Clock.Elapsed.TotalSeconds
            }, PrettyJson));
            Console.Error.WriteLine($"Tab performance benchmark failed: {ex}");
            desktop.Shutdown(1);
        }
    }

    private static async Task MeasureSwitchAsync(
        MainWindow window,
        MainWindowViewModel model,
        ExplorerTabViewModel target,
        string scenario,
        int targetIndex)
    {
        var fromIndex = model.SelectedTab == null ? -1 : model.Tabs.IndexOf(model.SelectedTab);
        if (ReferenceEquals(model.SelectedTab, target))
            return;

        var wasHibernated = ReadIsHibernated(target);
        var expectedPath = target.FileList.CurrentPath;
        var sw = Stopwatch.StartNew();

        model.SelectedTab = target;

        // Measure until the target workspace is visible and Avalonia finishes the Render frame.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        var uiSwitchMs = sw.Elapsed.TotalMilliseconds;

        // Measure until Background priority work (scroll anchor restore, preview handoff) completes.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var settledMs = sw.Elapsed.TotalMilliseconds;

        // If the tab was hibernated on disk, also wait until its entries finish reloading so
        // wake latency is captured honestly and completely.
        double? wakeReadyMs = null;
        if (wasHibernated)
        {
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(15))
            {
                if (!ReadIsHibernated(target) && !target.FileList.IsDirectoryLoading && target.FileList.Entries.Count > 0)
                    break;
                await Task.Delay(10);
            }
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
            wakeReadyMs = sw.Elapsed.TotalMilliseconds;
        }

        var workspaces = CountWorkspaceViews(window);
        var record = new
        {
            utc = DateTime.UtcNow,
            sequence = ++_switchSequence,
            elapsedSeconds = Math.Round(Clock.Elapsed.TotalSeconds, 3),
            scenario,
            fromIndex,
            toIndex = targetIndex,
            targetPath = Path.GetFileName(expectedPath),
            targetEntries = target.FileList.Entries.Count,
            wasHibernated,
            uiSwitchMs = Math.Round(uiSwitchMs, 3),
            settledMs = Math.Round(settledMs, 3),
            wakeReadyMs = wakeReadyMs.HasValue ? Math.Round(wakeReadyMs.Value, 3) : (double?)null,
            workspaceViews = workspaces
        };
        File.AppendAllText(Path.Combine(_output, "switch-latencies.jsonl"), JsonSerializer.Serialize(record) + "\n");
    }

    private static void RecordMemory(string phase, MainWindow window, MainWindowViewModel model)
    {
        using var process = Process.GetCurrentProcess();
        var gc = GC.GetGCMemoryInfo();
        var footprint = MemoryDiagnostics.ReadPhysicalFootprint();
        var workspaceViews = CountWorkspaceViews(window);
        var hibernatedTabs = model.Tabs.Count(ReadIsHibernated);

        var record = new
        {
            utc = DateTime.UtcNow,
            pid = Environment.ProcessId,
            sequence = ++_sampleSequence,
            phase,
            elapsedSeconds = Math.Round(Clock.Elapsed.TotalSeconds, 2),
            openTabs = model.Tabs.Count,
            workspaceViews,
            hibernatedTabs,
            footprintBytes = footprint,
            rssBytes = process.WorkingSet64,
            managedBytes = GC.GetTotalMemory(false),
            heapBytes = gc.HeapSizeBytes,
            fragmentedBytes = gc.FragmentedBytes,
            liveAfterGcBytes = gc.HeapSizeBytes - gc.FragmentedBytes,
            committedBytes = gc.TotalCommittedBytes,
            skiaCpuBytes = SKGraphics.GetResourceCacheTotalBytesUsed(),
            gen0 = GC.CollectionCount(0),
            gen1 = GC.CollectionCount(1),
            gen2 = GC.CollectionCount(2),
            nativeWindows = Program.ReadNativeWindows()
        };

        var json = JsonSerializer.Serialize(record);
        File.AppendAllText(Path.Combine(_output, "tab-perf-samples.jsonl"), json + "\n");
        var temp = Path.Combine(_output, "progress.tmp");
        File.WriteAllText(temp, json);
        File.Move(temp, Path.Combine(_output, "progress.json"), true);
        Console.WriteLine(json);
    }

    private static void ScrollAndSelect(MainWindow window, ExplorerTabViewModel tab, double offsetY, int selectIndex)
    {
        if (selectIndex >= 0 && selectIndex < tab.FileList.Entries.Count)
            tab.FileList.SetSelection([tab.FileList.Entries[selectIndex]]);
        var list = window.GetVisualDescendants()
            .OfType<ExplorerWorkspaceView>()
            .FirstOrDefault(ws => ws.IsVisible && ReferenceEquals(ws.Tab, tab))
            ?.FileListView.GetVisualDescendants().OfType<FastFileList>().FirstOrDefault(fl => fl.IsVisible);
        list?.ScrollToOffset(offsetY);
    }

    private static int CountWorkspaceViews(MainWindow window)
        => window.GetVisualDescendants().OfType<ExplorerWorkspaceView>().Count();

    private static bool ReadIsHibernated(ExplorerTabViewModel tab)
        => IsHibernatedProperty?.GetValue(tab) is true;

    private static async Task WaitForUiIdleAsync()
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    }

    private static string[] CreateDeterministicFixtures(string root)
    {
        var baseDir = Path.Combine(root, "tab-perf-fixtures");
        Directory.CreateDirectory(baseDir);
        var dirs = new string[8];
        string[] exts = [".txt", ".json", ".cs", ".md"];

        // 4 medium directories (200 files each)
        for (var d = 0; d < 4; d++)
        {
            var dir = Path.Combine(baseDir, $"dir-{d}-medium");
            Directory.CreateDirectory(dir);
            dirs[d] = dir;
            for (var f = 0; f < 200; f++)
                File.WriteAllText(Path.Combine(dir, $"item-{d}-{f:D4}{exts[f % exts.Length]}"), $"medium fixture {d}/{f}");
        }

        // 2 large directories (2000 files each)
        for (var d = 4; d < 6; d++)
        {
            var dir = Path.Combine(baseDir, $"dir-{d}-large");
            Directory.CreateDirectory(dir);
            dirs[d] = dir;
            for (var f = 0; f < 2000; f++)
                File.WriteAllText(Path.Combine(dir, $"large-{d}-{f:D4}{exts[f % exts.Length]}"), $"large fixture {d}/{f}");
        }

        // 2 media directories (120 real PNG images each for thumbnail decoding)
        for (var d = 6; d < 8; d++)
        {
            var dir = Path.Combine(baseDir, $"dir-{d}-media");
            Directory.CreateDirectory(dir);
            dirs[d] = dir;
            for (var f = 0; f < 120; f++)
            {
                var path = Path.Combine(dir, $"photo-{d}-{f:D3}.png");
                using var bitmap = new SKBitmap(160, 120);
                using var canvas = new SKCanvas(bitmap);
                var r = (byte)((f * 37 + d * 53) % 256);
                var g = (byte)((f * 71 + d * 29) % 256);
                var b = (byte)((f * 113 + d * 19) % 256);
                canvas.Clear(new SKColor(r, g, b));
                using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
                canvas.DrawCircle(40 + (f % 80), 30 + (f % 60), 22, paint);
                using var image = SKImage.FromBitmap(bitmap);
                using var data = image.Encode(SKEncodedImageFormat.Png, 80);
                using var stream = File.OpenWrite(path);
                data.SaveTo(stream);
            }
        }

        return dirs;
    }
}
