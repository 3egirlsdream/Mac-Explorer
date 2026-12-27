#if DEBUG
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;

namespace MacExplorer.Tools.Testing;

internal static class TrayResidentSmoke
{
    internal static async Task RunAsync(MainWindow window)
    {
        if (RuntimePaths.TestRoot == null)
            throw new InvalidOperationException("An isolated test profile is required.");

        var reportPath = Path.Combine(RuntimePaths.TestRoot, "tray-smoke-report.json");
        var report = new Dictionary<string, object?>();
        var exitCode = 0;

        try
        {
            var settings = App.Services.GetRequiredService<ISettingsService>();
            settings.Set(App.KeepRunningBackgroundKey, true);
            settings.Set(FolderTabSession.EnabledKey, true);
            App.ApplyKeepRunningBackgroundSetting(true);

            // Create a real image directory inside TestRoot to exercise thumbnails, icons, and SuperPreview.
            var imageDir = Path.Combine(RuntimePaths.TestRoot, "photos");
            var extraDir = Path.Combine(RuntimePaths.TestRoot, "docs");
            Directory.CreateDirectory(imageDir);
            Directory.CreateDirectory(extraDir);
            for (var i = 0; i < 40; i++)
            {
                var imgPath = Path.Combine(imageDir, $"photo_{i:D2}.png");
                using var bmp = new SKBitmap(512, 512);
                using var canvas = new SKCanvas(bmp);
                canvas.Clear(new SKColor((byte)((i * 37) % 255), (byte)((i * 73) % 255), (byte)((i * 113) % 255)));
                using var data = bmp.Encode(SKEncodedImageFormat.Png, 80);
                using var fs = File.Create(imgPath);
                data.SaveTo(fs);
            }
            for (var i = 0; i < 50; i++)
                File.WriteAllText(Path.Combine(extraDir, $"doc_{i:D2}.txt"), new string('A', 4096));

            // Let initial Home dashboard populate startup snapshot once (matches real user profile).
            await Task.Delay(1200);

            // Open multiple real directories, Settings tab, and overlays to build up real memory & GPU usage.
            var sysDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            await window.NavigateToPathAsync(imageDir);
            if (window.DataContext is MainWindowViewModel vm0)
                vm0.FileList.SetViewMode(ViewMode.Grid);
            await window.OpenNewTabAsync(extraDir);
            if (Directory.Exists(sysDir))
                await window.OpenNewTabAsync(sysDir);
            await window.OpenSettingsAsync();

            _ = window.EnsureGlobalSearchOverlayForTesting();
            _ = window.EnsureTaskOverlayForTesting();
            _ = window.EnsurePaneLayoutPopupForTesting();
            var preview = window.EnsureSuperPreviewForTesting();
            var samplePhoto = Path.Combine(imageDir, "photo_00.png");
            await preview.OpenAsync(new FileSystemEntry
            {
                FullPath = samplePhoto,
                Name = "photo_00.png",
                Extension = ".png",
                IsDirectory = false,
                Size = new FileInfo(samplePhoto).Length
            });

            // Let thumbnails, Skia caches, and rendering settle.
            await Task.Delay(3000);
            var activeTabsBefore = (window.DataContext as MainWindowViewModel)?.Tabs.Count ?? 0;
            report["tabsBeforeHide"] = activeTabsBefore;
            report["beforeHide"] = CaptureMemory();

            // 1. Measure fast-reopen during debounce (no reset) as baseline summon timing.
            window.Close();
            await Task.Delay(300);
            report["hiddenDuringDebounce"] = !window.IsVisible && window.IsHiddenForTrayResident;
#if WINDOWS
            App.HandleWindowsLaunchArgs([]);
#endif
            await WaitUntilAsync(() => window.IsVisible, TimeSpan.FromSeconds(5));
            await Task.Delay(400);
            report["tabsAfterDebounceReopen"] = (window.DataContext as MainWindowViewModel)?.Tabs.Count ?? 0;

            // 2. Close into tray resident mode and wait 10 seconds for full reset + GPU purge + GC + working set trim.
            window.Close();
            await Task.Delay(10_000);

            report["isHiddenAfter10s"] = !window.IsVisible && window.IsHiddenForTrayResident;
            report["isSingleCleanHomeAfter10s"] = window.IsSingleCleanHomeTab;
            report["gpuPurgeTouchedGrContext"] = MemoryCacheMaintenance.LastGpuPurgeTouchedGrContext;
            report["gpuCacheBeforeMb"] = Math.Round(MemoryCacheMaintenance.LastGpuCacheBytesBefore / (1024.0 * 1024.0), 2);
            report["gpuCacheAfterMb"] = Math.Round(MemoryCacheMaintenance.LastGpuCacheBytesAfter / (1024.0 * 1024.0), 2);
            report["gpuCacheTotalFreedMb"] = Math.Round(MemoryCacheMaintenance.TotalGpuCacheBytesFreed / (1024.0 * 1024.0), 2);
            var savedAfterHide = FolderWindowSession.Read(settings, MainWindow.CanRestoreFolder);
            report["savedSessionTabCountAfterHide"] = savedAfterHide?.Windows.FirstOrDefault()?.Paths.Length ?? 0;
            report["afterTray10s"] = CaptureMemory();

            // 3. Summon from tray with empty args -> should reveal clean Home tab fast.
#if WINDOWS
            App.HandleWindowsLaunchArgs([]);
#endif
            await WaitUntilAsync(() => window.IsVisible, TimeSpan.FromSeconds(5));
            await Task.Delay(500);
            var vmAfterWake = window.DataContext as MainWindowViewModel;
            report["tabsAfterTrayWake"] = vmAfterWake?.Tabs.Count ?? 0;
            report["isHomeAfterTrayWake"] = vmAfterWake?.SelectedTab?.FileList.IsHomePage == true;
            report["afterWake"] = CaptureMemory();

            // 4. Close into tray again, wait for reset, then summon WITH a directory path -> should open 1 tab at that path.
            window.Close();
            await Task.Delay(5000);
#if WINDOWS
            App.HandleWindowsLaunchArgs([extraDir]);
#endif
            await WaitUntilAsync(() => window.IsVisible, TimeSpan.FromSeconds(5));
            await WaitUntilAsync(() =>
                (window.DataContext as MainWindowViewModel)?.SelectedTab?.FileList.CurrentPath == extraDir,
                TimeSpan.FromSeconds(5));
            var vmAfterPathWake = window.DataContext as MainWindowViewModel;
            report["tabsAfterPathWake"] = vmAfterPathWake?.Tabs.Count ?? 0;
            report["pathAfterPathWake"] = vmAfterPathWake?.SelectedTab?.FileList.CurrentPath;

            // Verify saved folder tab session from before hide was preserved.
            var savedSession = FolderWindowSession.Read(settings, MainWindow.CanRestoreFolder);
            report["savedSessionTabCount"] = savedSession?.Windows.FirstOrDefault()?.Paths.Length ?? 0;
        }
        catch (Exception ex)
        {
            report["error"] = ex.ToString();
            exitCode = 1;
        }
        finally
        {
            try
            {
                File.WriteAllText(reportPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
            Environment.ExitCode = exitCode;
            App.RequestExplicitExit();
        }
    }

    private static Dictionary<string, object?> CaptureMemory()
    {
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var gc = GC.GetGCMemoryInfo();
        return new Dictionary<string, object?>
        {
            ["workingSetMb"] = Math.Round(proc.WorkingSet64 / (1024.0 * 1024.0), 1),
            ["privateMb"] = Math.Round(proc.PrivateMemorySize64 / (1024.0 * 1024.0), 1),
            ["managedHeapMb"] = Math.Round(gc.HeapSizeBytes / (1024.0 * 1024.0), 1),
            ["committedMb"] = Math.Round(gc.TotalCommittedBytes / (1024.0 * 1024.0), 1),
            ["fragmentedMb"] = Math.Round(gc.FragmentedBytes / (1024.0 * 1024.0), 1),
            ["skiaCpuResourceMb"] = Math.Round(SKGraphics.GetResourceCacheTotalBytesUsed() / (1024.0 * 1024.0), 2),
            ["skiaCpuFontMb"] = Math.Round(SKGraphics.GetFontCacheUsed() / (1024.0 * 1024.0), 2)
        };
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(25);
    }
}
#endif
