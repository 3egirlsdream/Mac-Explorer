using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Views;

public sealed partial class MainShellView
{
    private string _benchmarkFilter = "";

    private async Task RunBenchIpcLoopAsync(string ipcDir)
    {
        Directory.CreateDirectory(ipcDir);
        var cmdPath = Path.Combine(ipcDir, "cmd.txt");
        var respPath = Path.Combine(ipcDir, "resp.json");
        var tmpPath = Path.Combine(ipcDir, "resp.json.tmp");

        while (true)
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
                    json = $"{{\"ok\":false,\"error\":\"{EscapeJson(ex.Message)}\"}}";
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

    private Task WaitAwFrameAsync()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            var clock = Root?.Clock;
            if (clock != null)
            {
                IDisposable? sub = null;
                sub = clock.ScheduleFrame(() =>
                {
                    sub?.Dispose();
                    tcs.TrySetResult();
                });
                Root?.RunFrame();
            }
            else
            {
                Root?.RunFrame();
                tcs.TrySetResult();
            }
        });
        return tcs.Task;
    }

    private async Task<string> HandleBenchCommandAsync(string raw)
    {
        var parts = raw.Split('\t');
        var cmd = parts[0].ToLowerInvariant();

        switch (cmd)
        {
            case "ping":
                return await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var vp = Root?.ViewportSize ?? default;
                    return $"{{\"ok\":true,\"app\":\"awaui\",\"pid\":{Environment.ProcessId},\"w\":{vp.Width.ToString("0.#", CultureInfo.InvariantCulture)},\"h\":{vp.Height.ToString("0.#", CultureInfo.InvariantCulture)},\"path\":\"{EscapeJson(ActiveList.CurrentPath)}\",\"count\":{ActiveList.Entries.Count}}}";
                }).ConfigureAwait(false);

            case "home":
            {
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    ActiveTabState.Page = "Home";
                    await ActiveList.NavigateToAsync(VirtualPath.Home).ConfigureAwait(false);
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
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
                    ActiveTabState.Page = "Files";
                    await ActiveList.NavigateToAsync(target).ConfigureAwait(false);
                    navMs = sw.Elapsed.TotalMilliseconds;
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                var count = await Dispatcher.UIThread.InvokeAsync(() => ActiveList.Entries.Count).ConfigureAwait(false);
                return $"{{\"ok\":true,\"navMs\":{navMs.ToString("F2", CultureInfo.InvariantCulture)},\"totalMs\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)},\"count\":{count},\"slots\":{(_mountedFileListView?.BenchSlotCount ?? -1)}}}";
            }

            case "view" when parts.Length >= 2:
            {
                if (!Enum.TryParse<ViewMode>(parts[1], true, out var mode))
                    return "{\"ok\":false,\"error\":\"bad view mode\"}";
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ActiveTabState.Page = "Files";
                    ActiveList.SetViewMode(mode);
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"viewMode\":\"{mode}\",\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "sort" when parts.Length >= 3:
            {
                if (!Enum.TryParse<SortField>(parts[1], true, out var field))
                    return "{\"ok\":false,\"error\":\"bad sort field\"}";
                var asc = string.Equals(parts[2], "asc", StringComparison.OrdinalIgnoreCase);
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ActiveList.SetSort(field, asc);
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"sort\":\"{field}\",\"asc\":{(asc ? "true" : "false")},\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "group" when parts.Length >= 2:
            {
                if (!Enum.TryParse<GroupField>(parts[1], true, out var gf))
                    return "{\"ok\":false,\"error\":\"bad group field\"}";
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    ActiveList.GroupField = gf;
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"group\":\"{gf}\",\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "scroll" when parts.Length >= 3:
            {
                var steps = Math.Clamp(int.Parse(parts[1], CultureInfo.InvariantCulture), 5, 600);
                var deltaY = float.Parse(parts[2], CultureInfo.InvariantCulture);
                return await RunBenchScrollAsync(steps, deltaY).ConfigureAwait(false);
            }

            case "resize" when parts.Length >= 2:
            {
                var steps = Math.Clamp(int.Parse(parts[1], CultureInfo.InvariantCulture), 5, 240);
                return await RunBenchResizeAsync(steps).ConfigureAwait(false);
            }

            case "filter":
            {
                var q = parts.Length >= 2 ? parts[1] : "";
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _benchmarkFilter = q;
                    _cachedVisibleEntries = null;
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                var matched = await Dispatcher.UIThread.InvokeAsync(() =>
                    string.IsNullOrWhiteSpace(q)
                        ? ActiveList.Entries.Count
                        : ActiveList.Entries.Count(e => e.Name.Contains(q, StringComparison.OrdinalIgnoreCase))).ConfigureAwait(false);
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)},\"count\":{matched}}}";
            }

            case "search":
            {
                var q = parts.Length >= 2 ? parts[1] : "";
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    if (string.IsNullOrEmpty(q))
                        await ActiveList.ExitSearchAsync().ConfigureAwait(false);
                    else
                        await ActiveList.SearchAsync(q).ConfigureAwait(false);
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                var count = await Dispatcher.UIThread.InvokeAsync(() => ActiveList.Entries.Count).ConfigureAwait(false);
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)},\"count\":{count}}}";
            }

            case "ctxmenu":
            {
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var entry = ActiveList.Entries.FirstOrDefault();
                    OpenEntryContextMenu(ActiveList, entry, new global::AwAUI.Point(280f, 220f));
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "ctxclose":
                await Dispatcher.UIThread.InvokeAsync(() => { DismissContextMenu(); Invalidate(); }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                return "{\"ok\":true}";

            case "settings":
            {
                var sw = Stopwatch.StartNew();
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    OpenSettingsTab();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                sw.Stop();
                return $"{{\"ok\":true,\"ms\":{sw.Elapsed.TotalMilliseconds.ToString("F2", CultureInfo.InvariantCulture)}}}";
            }

            case "settingsclose":
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var settingsTab = _vm.Tabs.FirstOrDefault(t =>
                        string.Equals(GetOrCreateTabState(t).Page, "Settings", StringComparison.Ordinal) || t.FileList.IsSettingsPage);
                    if (settingsTab != null && _vm.Tabs.Count > 1)
                        CloseTabCore(settingsTab);
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                return "{\"ok\":true}";
            }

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
                        tab = CreateAndAddTab(path: dir, select: true, openHome: false, bindAndInvalidate: true);
                        await tab.FileList.NavigateToAsync(dir).ConfigureAwait(false);
                        Invalidate();
                    }).ConfigureAwait(false);
                    if (tab != null) created.Add(tab);
                    await WaitAwFrameAsync().ConfigureAwait(false);
                }
                var memPeak = BuildMemJson(doGc: false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    foreach (var tab in created)
                    {
                        if (_vm.Tabs.Count > 1)
                            CloseTabCore(tab);
                    }
                    Invalidate();
                }).ConfigureAwait(false);
                await WaitAwFrameAsync().ConfigureAwait(false);
                var memBeforeGc = BuildMemJson(doGc: false);
                var memAfterGc = BuildMemJson(doGc: true);
                await Task.Delay(3000).ConfigureAwait(false);
                var memSettled = BuildMemJson(doGc: false);
                sw.Stop();
                return $"{{\"ok\":true,\"elapsedMs\":{sw.Elapsed.TotalMilliseconds.ToString("F1", CultureInfo.InvariantCulture)},\"peak\":{memPeak},\"afterCloseBeforeGc\":{memBeforeGc},\"afterGc\":{memAfterGc},\"afterSettle3s\":{memSettled}}}";
            }

            case "mem":
            {
                var doGc = parts.Length >= 2 && string.Equals(parts[1], "gc", StringComparison.OrdinalIgnoreCase);
                return BuildMemJson(doGc);
            }

            case "quit":
                var qt = Task.Run(async () => { await Task.Delay(60); Environment.Exit(0); });
                GC.KeepAlive(qt);
                return "{\"ok\":true}";

            default:
                return $"{{\"ok\":false,\"error\":\"unknown: {EscapeJson(cmd)}\"}}";
        }
    }

    private async Task<string> RunBenchScrollAsync(int steps, float deltaY)
    {
        var deltas = new List<double>(steps + 4);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long startTs = 0;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var flv = _mountedFileListView;
            if (flv == null)
            {
                done.TrySetResult();
                return;
            }
            flv.BenchSetScrollY(0f);
            var clock = Root?.Clock;
            if (clock == null)
            {
                done.TrySetResult();
                return;
            }

            var remaining = steps;
            var dir = 1f;
            var lastTs = Stopwatch.GetTimestamp();
            startTs = lastTs;
            IDisposable? sub = null;

            void Step()
            {
                sub?.Dispose();
                sub = null;
                var now = Stopwatch.GetTimestamp();
                deltas.Add(Stopwatch.GetElapsedTime(lastTs, now).TotalMilliseconds);
                lastTs = now;

                remaining--;
                if (remaining <= 0)
                {
                    done.TrySetResult();
                    return;
                }

                var max = flv.BenchMaxScrollY;
                var next = flv.BenchScrollY + deltaY * dir;
                if (max > 1f)
                {
                    if (next >= max) { next = max; dir = -1f; }
                    else if (next <= 0f) { next = 0f; dir = 1f; }
                }
                flv.BenchSetScrollY(next);
                sub = clock.ScheduleFrame(Step);
            }

            sub = clock.ScheduleFrame(Step);
            flv.BenchSetScrollY(Math.Min(deltaY, Math.Max(0f, flv.BenchMaxScrollY)));
        }).ConfigureAwait(false);

        await done.Task.ConfigureAwait(false);
        var totalMs = startTs > 0 ? Stopwatch.GetElapsedTime(startTs).TotalMilliseconds : 0;
        return FormatFrameStatsJson(deltas, totalMs);
    }

    private async Task<string> RunBenchResizeAsync(int steps)
    {
        var deltas = new List<double>(steps + 4);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long startTs = 0;

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var hwnd = Process.GetCurrentProcess().MainWindowHandle;
            var clock = Root?.Clock;
            if (hwnd == IntPtr.Zero || clock == null)
            {
                done.TrySetResult();
                return;
            }

            var remaining = steps;
            var idx = 0;
            var lastTs = Stopwatch.GetTimestamp();
            startTs = lastTs;
            IDisposable? sub = null;
            (int W, int H)[] sizes = [(1280, 800), (1440, 880), (1560, 920), (1360, 840), (1120, 720), (1024, 680), (1180, 760)];

            void Step()
            {
                sub?.Dispose();
                sub = null;
                var now = Stopwatch.GetTimestamp();
                deltas.Add(Stopwatch.GetElapsedTime(lastTs, now).TotalMilliseconds);
                lastTs = now;

                remaining--;
                if (remaining <= 0)
                {
#if WINDOWS
                    SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 1280, 800, 0x0002 | 0x0004 | 0x0010);
#endif
                    done.TrySetResult();
                    return;
                }

                idx++;
                var (w, h) = sizes[idx % sizes.Length];
#if WINDOWS
                SetWindowPos(hwnd, IntPtr.Zero, 0, 0, w, h, 0x0002 | 0x0004 | 0x0010);
#endif
                Invalidate();
                sub = clock.ScheduleFrame(Step);
            }

            sub = clock.ScheduleFrame(Step);
        }).ConfigureAwait(false);

        await done.Task.ConfigureAwait(false);
        var totalMs = startTs > 0 ? Stopwatch.GetElapsedTime(startTs).TotalMilliseconds : 0;
        return FormatFrameStatsJson(deltas, totalMs);
    }

#if WINDOWS
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
#endif

    private string BuildMemJson(bool doGc)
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
        return $"{{\"ok\":true,\"wsBytes\":{proc.WorkingSet64},\"privateBytes\":{proc.PrivateMemorySize64},\"managedBytes\":{managed},\"heapSizeBytes\":{info.HeapSizeBytes},\"totalAllocatedBytes\":{alloc},\"gen0\":{GC.CollectionCount(0)},\"gen1\":{GC.CollectionCount(1)},\"gen2\":{GC.CollectionCount(2)},\"tabs\":{_vm.Tabs.Count},\"entries\":{ActiveList.Entries.Count}}}";
    }

    private static string FormatFrameStatsJson(List<double> deltas, double totalMs)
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
}
