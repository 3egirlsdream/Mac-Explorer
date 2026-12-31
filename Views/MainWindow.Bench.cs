using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class MainWindow
{
    private bool _benchIpcStarted;

    private void StartBenchIpcIfEnabled()
    {
        if (_benchIpcStarted) return;
        var ipcDir = Environment.GetEnvironmentVariable("MACEXPLORER_BENCH_IPC_DIR");
        if (string.IsNullOrWhiteSpace(ipcDir)) return;
        _benchIpcStarted = true;
        var task = RunBenchIpcLoopAsync(ipcDir);
        GC.KeepAlive(task);
    }

    private async Task RunBenchIpcLoopAsync(string ipcDir)
    {
        Directory.CreateDirectory(ipcDir);
        var cmdPath = Path.Combine(ipcDir, "cmd.txt");
        var respPath = Path.Combine(ipcDir, "resp.json");
        var tmpPath = Path.Combine(ipcDir, "resp.json.tmp");

        while (!_shutdownStarted)
        {
            try
            {
                if (!File.Exists(cmdPath))
                {
                    await Task.Delay(15).ConfigureAwait(false);
                    continue;
                }

                string raw;
                try
                {
                    raw = (await File.ReadAllTextAsync(cmdPath).ConfigureAwait(false)).Trim();
                    File.Delete(cmdPath);
                }
                catch
                {
                    await Task.Delay(10).ConfigureAwait(false);
                    continue;
                }

                if (string.IsNullOrEmpty(raw)) continue;

                string json;
                try
                {
                    json = await HandleBenchCommandAsync(raw).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    json = $"{{\"ok\":false,\"error\":\"{EscapeBenchJson(ex.Message)}\"}}";
                }

                await File.WriteAllTextAsync(tmpPath, json, Encoding.UTF8).ConfigureAwait(false);
                File.Move(tmpPath, respPath, overwrite: true);
            }
            catch
            {
                await Task.Delay(25).ConfigureAwait(false);
            }
        }
    }

    private Task WaitAvaloniaFrameAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            var tl = TopLevel.GetTopLevel(this);
            if (tl != null)
                tl.RequestAnimationFrame(_ => tcs.TrySetResult());
            else
                tcs.TrySetResult();
        }, DispatcherPriority.Render);
        return tcs.Task;
    }

    private async Task<string> HandleBenchCommandAsync(string raw)
    {
        var parts = raw.Split('\t');
        var cmd = parts[0].ToLowerInvariant();
        if (_vm == null) return "{\"ok\":false,\"error\":\"no vm\"}";

        switch (cmd)
        {
            case "ping":
                return await Dispatcher.UIThread.InvokeAsync(() =>
                    $"{{\"ok\":true,\"app\":\"avalonia\",\"pid\":{Environment.ProcessId},\"w\":{Bounds.Width.ToString("0.#", CultureInfo.InvariantCulture)},\"h\":{Bounds.Height.ToString("0.#", CultureInfo.InvariantCulture)},\"path\":\"{EscapeBenchJson(_vm.FileList.CurrentPath)}\",\"count\":{_vm.FileList.Entries.Count}}}").GetTask().ConfigureAwait(false);

            case "home":
            {
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    await _vm.FileList.NavigateToAsync(VirtualPath.Home).ConfigureAwait(false);
                }).ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "nav" when parts.Length >= 2:
            {
                var target = parts[1];
                var sw = Stopwatch.StartNew();
                double navMs = 0;
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    await _vm.FileList.NavigateToAsync(target).ConfigureAwait(false);
                    navMs = sw.Elapsed.TotalMilliseconds;
                }).ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                var count = await Dispatcher.UIThread.InvokeAsync(() => _vm.FileList.Entries.Count).GetTask().ConfigureAwait(false);
                return $"{{\"ok\":true,\"navMs\":{navMs.ToString("F2", CultureInfo.InvariantCulture)},\"totalMs\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)},\"count\":{count}}}";
            }

            case "view" when parts.Length >= 2:
            {
                if (!Enum.TryParse<ViewMode>(parts[1], true, out var mode))
                    return "{\"ok\":false,\"error\":\"bad view mode\"}";
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() => _vm.FileList.SetViewMode(mode)).GetTask().ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"viewMode\":\"{mode}\",\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "sort" when parts.Length >= 3:
            {
                if (!Enum.TryParse<SortField>(parts[1], true, out var field))
                    return "{\"ok\":false,\"error\":\"bad sort field\"}";
                var asc = string.Equals(parts[2], "asc", StringComparison.OrdinalIgnoreCase);
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() => _vm.FileList.SetSort(field, asc)).GetTask().ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"sort\":\"{field}\",\"asc\":{(asc ? "true" : "false")},\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "group" when parts.Length >= 2:
            {
                if (!Enum.TryParse<GroupField>(parts[1], true, out var gf))
                    return "{\"ok\":false,\"error\":\"bad group field\"}";
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() => _vm.FileList.GroupField = gf).GetTask().ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"group\":\"{gf}\",\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "scroll" when parts.Length >= 3:
            {
                var steps = Math.Clamp(int.Parse(parts[1], CultureInfo.InvariantCulture), 5, 600);
                var deltaY = double.Parse(parts[2], CultureInfo.InvariantCulture);
                return await RunBenchScrollAsync(steps, deltaY).ConfigureAwait(false);
            }

            case "resize" when parts.Length >= 2:
            {
                var steps = Math.Clamp(int.Parse(parts[1], CultureInfo.InvariantCulture), 5, 240);
                return await RunBenchResizeAsync(steps).ConfigureAwait(false);
            }

            case "search":
            {
                var q = parts.Length >= 2 ? parts[1] : "";
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (string.IsNullOrEmpty(q))
                        await _vm.FileList.ExitSearchAsync().ConfigureAwait(false);
                    else
                        await _vm.FileList.SearchAsync(q).ConfigureAwait(false);
                }).ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                var count = await Dispatcher.UIThread.InvokeAsync(() => _vm.FileList.Entries.Count).GetTask().ConfigureAwait(false);
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)},\"count\":{count}}}";
            }

            case "ctxmenu":
            {
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var flv = ActiveWorkspace?.FileListView;
                    var entry = _vm.FileList.Entries.FirstOrDefault();
                    if (flv != null)
                        await flv.BenchOpenContextMenuAsync(entry).ConfigureAwait(false);
                }).ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "ctxclose":
                await Dispatcher.UIThread.InvokeAsync(() => ActiveWorkspace?.FileListView?.BenchCloseContextMenu()).GetTask().ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                return "{\"ok\":true}";

            case "settings":
            {
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    await OpenSettingsAsync().ConfigureAwait(false);
                }).ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "settingsclose":
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    var st = _vm.Tabs.FirstOrDefault(t => t.FileList.IsSettingsPage);
                    if (st != null && _vm.Tabs.Count > 1)
                        await CloseTabCoreAsync(st).ConfigureAwait(false);
                }).ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                return "{\"ok\":true}";

            case "tabs_churn" when parts.Length >= 3:
            {
                var count = Math.Clamp(int.Parse(parts[1], CultureInfo.InvariantCulture), 1, 20);
                var dir = parts[2];
                var created = new List<ExplorerTabViewModel>();
                var sw = Stopwatch.StartNew();
                for (var i = 0; i < count; i++)
                {
                    ExplorerTabViewModel? tab = null;
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        tab = await AddTabAsync(select: true, directoryPath: dir, loadDirectory: true).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    if (tab != null) created.Add(tab);
                    await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                }
                var memPeak = BuildBenchMemJson(doGc: false);
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    foreach (var tab in created)
                    {
                        if (_vm.Tabs.Count > 1)
                            await CloseTabCoreAsync(tab).ConfigureAwait(false);
                    }
                }).ConfigureAwait(false);
                await WaitAvaloniaFrameAsync().ConfigureAwait(false);
                var memBeforeGc = BuildBenchMemJson(doGc: false);
                var memAfterGc = BuildBenchMemJson(doGc: true);
                await Task.Delay(3000).ConfigureAwait(false);
                var memSettled = BuildBenchMemJson(doGc: false);
                sw.Stop();
                return $"{{\"ok\":true,\"elapsedMs\":{sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)},\"peak\":{memPeak},\"afterCloseBeforeGc\":{memBeforeGc},\"afterGc\":{memAfterGc},\"afterSettle3s\":{memSettled}}}";
            }

            case "mem":
            {
                var doGc = parts.Length >= 2 && string.Equals(parts[1], "gc", StringComparison.OrdinalIgnoreCase);
                return BuildBenchMemJson(doGc);
            }

            case "quit":
                var qt = Task.Run(async () => { await Task.Delay(60); Environment.Exit(0); });
                GC.KeepAlive(qt);
                return "{\"ok\":true}";

            default:
                return $"{{\"ok\":false,\"error\":\"unknown: {EscapeBenchJson(cmd)}\"}}";
        }
    }

    private async Task<string> RunBenchScrollAsync(int steps, double deltaY)
    {
        var deltas = new List<double>(steps + 4);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long startTs = 0;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var fl = ActiveWorkspace?.FileListView?.BenchFastList;
            var tl = TopLevel.GetTopLevel(this);
            if (fl == null || tl == null)
            {
                done.TrySetResult();
                return;
            }
            fl.ScrollToOffset(0);
            var remaining = steps;
            var dir = 1.0;
            var lastTs = Stopwatch.GetTimestamp();
            startTs = lastTs;

            void Step(TimeSpan _)
            {
                var now = Stopwatch.GetTimestamp();
                deltas.Add(Stopwatch.GetElapsedTime(lastTs, now).TotalMilliseconds);
                lastTs = now;

                remaining--;
                if (remaining <= 0)
                {
                    done.TrySetResult();
                    return;
                }

                var max = Math.Max(0, fl.Extent.Height - fl.Viewport.Height);
                var next = fl.Offset.Y + deltaY * dir;
                if (max > 1)
                {
                    if (next >= max) { next = max; dir = -1.0; }
                    else if (next <= 0) { next = 0; dir = 1.0; }
                }
                fl.ScrollToOffset(next);
                tl.RequestAnimationFrame(Step);
            }

            tl.RequestAnimationFrame(Step);
            fl.ScrollToOffset(Math.Min(deltaY, Math.Max(0, fl.Extent.Height - fl.Viewport.Height)));
        }).GetTask().ConfigureAwait(false);

        await done.Task.ConfigureAwait(false);
        var totalMs = startTs > 0 ? Stopwatch.GetElapsedTime(startTs).TotalMilliseconds : 0;
        return FormatBenchFrameStatsJson(deltas, totalMs);
    }

    private async Task<string> RunBenchResizeAsync(int steps)
    {
        var deltas = new List<double>(steps + 4);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long startTs = 0;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var tl = TopLevel.GetTopLevel(this);
            var hwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (tl == null || hwnd == IntPtr.Zero)
            {
                done.TrySetResult();
                return;
            }

            var remaining = steps;
            var idx = 0;
            var lastTs = Stopwatch.GetTimestamp();
            startTs = lastTs;
            (int W, int H)[] sizes = [(1280, 800), (1440, 880), (1560, 920), (1360, 840), (1120, 720), (1024, 680), (1180, 760)];

            void Step(TimeSpan _)
            {
                var now = Stopwatch.GetTimestamp();
                deltas.Add(Stopwatch.GetElapsedTime(lastTs, now).TotalMilliseconds);
                lastTs = now;

                remaining--;
                if (remaining <= 0)
                {
#if WINDOWS
                    BenchSetWindowPos(hwnd, IntPtr.Zero, 0, 0, 1280, 800, 0x0002 | 0x0004 | 0x0010);
#endif
                    done.TrySetResult();
                    return;
                }

                idx++;
                var (w, h) = sizes[idx % sizes.Length];
#if WINDOWS
                BenchSetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h, 0x0002 | 0x0004 | 0x0010);
#endif
                tl.RequestAnimationFrame(Step);
            }

            tl.RequestAnimationFrame(Step);
        }).GetTask().ConfigureAwait(false);

        await done.Task.ConfigureAwait(false);
        var totalMs = startTs > 0 ? Stopwatch.GetElapsedTime(startTs).TotalMilliseconds : 0;
        return FormatBenchFrameStatsJson(deltas, totalMs);
    }

#if WINDOWS
    [DllImport("user32.dll", EntryPoint = "SetWindowPos", SetLastError = true)]
    private static extern bool BenchSetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
#endif

    private string BuildBenchMemJson(bool doGc)
    {
        if (doGc)
        {
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var info = GC.GetGCMemoryInfo();
        var managed = GC.GetTotalMemory(false);
        var alloc = GC.GetTotalAllocatedBytes(precise: false);
        return $"{{\"ok\":true,\"wsBytes\":{proc.WorkingSet64},\"privateBytes\":{proc.PrivateMemorySize64},\"managedBytes\":{managed},\"heapSizeBytes\":{info.HeapSizeBytes},\"totalAllocatedBytes\":{alloc},\"gen0\":{GC.CollectionCount(0)},\"gen1\":{GC.CollectionCount(1)},\"gen2\":{GC.CollectionCount(2)},\"tabs\":{_vm?.Tabs.Count ?? 0},\"entries\":{_vm?.FileList.Entries.Count ?? 0}}}";
    }

    private static string FormatBenchFrameStatsJson(List<double> deltas, double totalMs)
    {
        if (deltas.Count == 0)
            return "{\"ok\":false,\"error\":\"no frames\"}";
        var sorted = deltas.OrderBy(static d => d).ToArray();
        double Pct(double p) => sorted[Math.Clamp((int)Math.Ceiling(sorted.Length * p) - 1, 0, sorted.Length - 1)];
        var mean = deltas.Average();
        var fps = totalMs > 0 ? deltas.Count * 1000.0 / totalMs : 0;
        var drop75 = deltas.Count(static d => d > 13.34);
        var drop60 = deltas.Count(static d => d > 16.67);
        var sb = new StringBuilder(512);
        sb.Append("{\"ok\":true,\"frames\":").Append(deltas.Count)
          .Append(",\"elapsedMs\":").Append(totalMs.ToString("F2", CultureInfo.InvariantCulture))
          .Append(",\"fps\":").Append(fps.ToString("F2", CultureInfo.InvariantCulture))
          .Append(",\"meanMs\":").Append(mean.ToString("F2", CultureInfo.InvariantCulture))
          .Append(",\"p50Ms\":").Append(Pct(0.50).ToString("F2", CultureInfo.InvariantCulture))
          .Append(",\"p95Ms\":").Append(Pct(0.95).ToString("F2", CultureInfo.InvariantCulture))
          .Append(",\"p99Ms\":").Append(Pct(0.99).ToString("F2", CultureInfo.InvariantCulture))
          .Append(",\"maxMs\":").Append(sorted[^1].ToString("F2", CultureInfo.InvariantCulture))
          .Append(",\"drop75Pct\":").Append((drop75 * 100.0 / deltas.Count).ToString("F1", CultureInfo.InvariantCulture))
          .Append(",\"drop60Pct\":").Append((drop60 * 100.0 / deltas.Count).ToString("F1", CultureInfo.InvariantCulture))
          .Append('}');
        return sb.ToString();
    }

    private static string EscapeBenchJson(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
    }
}
