using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Memory")]
public sealed class MemoryPressureReliefTests
{
    private static Avalonia.Media.Imaging.Bitmap OnePixelBitmap()
        => new(new MemoryStream(Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=")));

    [Fact]
    public async Task IdleCompactionIgnoresCommittedHeadroomAndSmallFootprints()
    {
        const long mib = 1024 * 1024;
        var memory = new MemoryPressureSnapshot(950 * mib, 300 * mib, 15 * mib, 700 * mib);
        using var relief = new MemoryPressureRelief(
            readMemory: () => memory,
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(true, false)),
            trimCaches: () => Task.CompletedTask,
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: _ => throw new InvalidOperationException());
        Assert.False(await relief.TryIdleCompactionAsync());
        memory = new MemoryPressureSnapshot(180 * mib, 140 * mib, 120 * mib);
        Assert.False(await relief.TryIdleCompactionAsync());
    }

    [AvaloniaFact]
    public void FastFileListImagesEvictsClosedDirectoryWithoutTouchingOtherDirectories()
    {
        var images = new FastFileListImages();
        var closedEntry = new FileSystemEntry { FullPath = "/tmp/dir-closed/a.png", Name = "a.png", Extension = ".png" };
        var activeEntry = new FileSystemEntry { FullPath = "/tmp/dir-active/b.png", Name = "b.png", Extension = ".png" };

        images.UpdateVisible([activeEntry], 64);
        images.SeedBitmap(closedEntry, OnePixelBitmap());
        images.SeedBitmap(activeEntry, OnePixelBitmap());
        Assert.Equal(2, images.GetMemoryState().Entries);

        var evicted = images.EvictDirectory("/tmp/dir-closed");
        Assert.Equal(1, evicted);
        Assert.Equal(1, images.GetMemoryState().Entries);
        Assert.NotNull(images.Get(activeEntry));
        images.Clear();
    }

    [AvaloniaFact]
    public void FastFileListImagesEvictDirectorySkipsVisibleRequestsAndSubdirectories()
    {
        var images = new FastFileListImages();
        var directClosed = new FileSystemEntry { FullPath = "/tmp/parent/a.png", Name = "a.png", Extension = ".png" };
        var visibleParentItem = new FileSystemEntry { FullPath = "/tmp/parent/visible.png", Name = "visible.png", Extension = ".png" };
        var childItem = new FileSystemEntry { FullPath = "/tmp/parent/sub/child.png", Name = "child.png", Extension = ".png" };

        images.UpdateVisible([visibleParentItem, childItem], 64);
        images.SeedBitmap(directClosed, OnePixelBitmap());
        images.SeedBitmap(childItem, OnePixelBitmap());

        var requestsField = typeof(FastFileListImages).GetField("_requests", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var visibleKey = typeof(FastFileListImages).GetNestedType("ImageKey", BindingFlags.NonPublic)!
            .GetMethod("For", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, [visibleParentItem, 64])!;
        var childKey = typeof(FastFileListImages).GetNestedType("ImageKey", BindingFlags.NonPublic)!
            .GetMethod("For", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, [childItem, 64])!;
        var directKey = typeof(FastFileListImages).GetNestedType("ImageKey", BindingFlags.NonPublic)!
            .GetMethod("For", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, [directClosed, 64])!;

        var typedRequests = requestsField.GetValue(images)!;
        var addMethod = typedRequests.GetType().GetMethod("Add")!;
        using var visibleCts = new CancellationTokenSource();
        using var childCts = new CancellationTokenSource();
        using var directCts = new CancellationTokenSource();
        addMethod.Invoke(typedRequests, [visibleKey, visibleCts]);
        addMethod.Invoke(typedRequests, [childKey, childCts]);
        addMethod.Invoke(typedRequests, [directKey, directCts]);

        var evicted = images.EvictDirectory("/tmp/parent");
        Assert.Equal(1, evicted);
        Assert.False(visibleCts.IsCancellationRequested);
        Assert.False(childCts.IsCancellationRequested);
        Assert.True(directCts.IsCancellationRequested);
        Assert.NotNull(images.Get(childItem));
        images.Clear();
    }

    [AvaloniaFact]
    public void FastFileListTrimsTextsWhenHiddenAndEvictsDirectDirectoryOnly()
    {
        var list = new FastFileList();
        list.Measure(new global::Avalonia.Size(900, 300));
        list.Arrange(new global::Avalonia.Rect(0, 0, 900, 300));

        var direct = new FileSystemEntry { FullPath = "/tmp/parent/a.txt", Name = "a.txt", Extension = ".txt" };
        var nested = new FileSystemEntry { FullPath = "/tmp/parent/sub/b.txt", Name = "b.txt", Extension = ".txt" };
        list.SetRows([direct, nested]);
        using (var drawing = new global::Avalonia.Media.DrawingGroup().Open()) list.Render(drawing);
        Assert.True(list.CachedTextCount >= 2);

        list.SetWorkspaceVisible(false);
        list.TrimMemory(DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(0, list.CachedTextCount);

        list.SetWorkspaceVisible(true);
        using (var drawing = new global::Avalonia.Media.DrawingGroup().Open()) list.Render(drawing);
        Assert.True(list.CachedTextCount >= 2);

        // Move to an unrelated folder so cached texts are eligible for EvictDirectory.
        list.SetRows([new FileSystemEntry { FullPath = "/tmp/other/c.txt", Name = "c.txt", Extension = ".txt" }]);
        var evicted = list.EvictDirectory("/tmp/parent");
        Assert.Equal(1, evicted);
        Assert.Equal(1, list.CachedTextCount);
    }

    [AvaloniaFact]
    public void HiddenWorkspaceGridModeTrimsVisibleThumbnails()
    {
        var images = new FastFileListImages();
        var entry = new FileSystemEntry { FullPath = "/tmp/grid-hidden/photo.png", Name = "photo.png", Extension = ".png" };

        images.UpdateVisible([entry], 128, reuseSizes: true);
        images.SeedBitmap(entry, OnePixelBitmap());
        Assert.True(images.CachedBytes > 0);

        images.SetWorkspaceVisible(false);
        images.TrimMemory(DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(0, images.CachedBytes);
        images.Clear();
    }

    [Fact]
    public async Task PostCloseReclamationCompactsWhenFragmentedAndUserIsIdle()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var trims = 0;
        var gcCalls = new List<bool>();
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(900L * 1024 * 1024, 500L * 1024 * 1024, 80L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: false, AnyWindowBusy: false)),
            trimCaches: () => { trims++; return Task.CompletedTask; },
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => gcCalls.Add(compacting),
            nonBlockingGcCooldown: TimeSpan.FromSeconds(30),
            postCloseDebounce: TimeSpan.FromHours(1));

        relief.NotifyUserActivity();
        relief.NotifyTabClosed(closedTabs: 1);

        // User just interacted (< 3s ago): runs non-blocking GC, skips blocking compaction.
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(1, trims);
        Assert.Equal([false], gcCalls);

        // After user idle (> 3s), closing another tab triggers blocking compaction (non-blocking GC still in 30s cooldown).
        now = now.AddSeconds(5);
        relief.NotifyTabClosed(closedTabs: 1);
        Assert.True(await relief.RunPostCloseReclamationAsync());
        Assert.Equal([false, true], gcCalls);

        // Within post-close cooldown (2 min) and non-blocking GC cooldown (30s), avoids repeating trim and Gen2.
        now = now.AddSeconds(10);
        relief.NotifyTabClosed(closedTabs: 1);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(2, trims);
        Assert.Equal([false, true], gcCalls);

        // Once non-blocking GC cooldown (30s) expires while still in 2 min compaction cooldown, non-blocking GC may run again.
        now = now.AddSeconds(25);
        relief.NotifyTabClosed(closedTabs: 1);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal([false, true, false], gcCalls);
    }

    [Fact]
    public async Task IdleCompactionRunsOnlyWhenOccludedAboveThresholdsAndNotBusy()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var occluded = false;
        var busy = false;
        var releasedGraphics = 0;
        var compactCount = 0;

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(950L * 1024 * 1024, 600L * 1024 * 1024, 200L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(occluded, busy)),
            trimCaches: () => Task.CompletedTask,
            releaseOccludedGraphics: () => { releasedGraphics++; return Task.CompletedTask; },
            collectGc: compacting => { if (compacting) compactCount++; });

        // Window visible: must not compact.
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal(0, compactCount);

        // Window occluded but busy (e.g. modal/preview): must not compact.
        occluded = true;
        busy = true;
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal(0, compactCount);

        // Window occluded and idle: compacts and releases hidden graphics.
        busy = false;
        Assert.True(await relief.TryIdleCompactionAsync());
        Assert.Equal(1, compactCount);
        Assert.Equal(1, releasedGraphics);

        // Inside 10-minute cooldown: skips.
        now = now.AddMinutes(5);
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal(1, compactCount);

        // After 10-minute cooldown: allowed again.
        now = now.AddMinutes(6);
        Assert.True(await relief.TryIdleCompactionAsync());
        Assert.Equal(2, compactCount);
    }

    [Fact]
    public async Task IdleCompactionAwaitsGraphicsReleaseAndCacheTrimBeforeCompacting()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var events = new List<string>();
        var eventsGate = new object();
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trimStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var trimGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        void Record(string item)
        {
            lock (eventsGate) events.Add(item);
        }

        string[] SnapshotEvents()
        {
            lock (eventsGate) return events.ToArray();
        }

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(950L * 1024 * 1024, 600L * 1024 * 1024, 200L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: true, AnyWindowBusy: false)),
            trimCaches: async () =>
            {
                Record("trim:start");
                trimStarted.TrySetResult();
                await trimGate.Task;
                Record("trim:end");
            },
            releaseOccludedGraphics: async () =>
            {
                Record("release:start");
                releaseStarted.TrySetResult();
                await releaseGate.Task;
                Record("release:end");
            },
            collectGc: compacting => Record(compacting ? "gc:compact" : "gc:nonblocking"));

        var compaction = relief.TryIdleCompactionAsync();
        await releaseStarted.Task;
        Assert.Equal(["release:start"], SnapshotEvents());

        releaseGate.SetResult();
        await trimStarted.Task;
        Assert.Equal(["release:start", "release:end", "trim:start"], SnapshotEvents());

        trimGate.SetResult();
        Assert.True(await compaction);
        Assert.Equal(["release:start", "release:end", "trim:start", "trim:end", "gc:compact"], SnapshotEvents());
    }

    [Fact]
    public async Task PostCloseReclamationPreservesPendingCountsWhenBusyOrRunning()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var busy = true;
        var idleReadGate = new TaskCompletionSource<WindowCompactionReadiness>(TaskCreationOptions.RunContinuationsAsynchronously);
        var idleReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compactions = 0;

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(950L * 1024 * 1024, 600L * 1024 * 1024, 40L * 1024 * 1024),
            readWindows: () =>
            {
                if (idleReadStarted.TrySetResult())
                    return idleReadGate.Task;
                return Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: false, AnyWindowBusy: busy));
            },
            trimCaches: () => Task.CompletedTask,
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => { if (compacting) compactions++; },
            idleFragmentationThresholdBytes: 32L * 1024 * 1024,
            postCloseDebounce: TimeSpan.FromHours(1));

        now = now.AddSeconds(10);
        relief.NotifyTabClosed(closedTabs: 0, reclaimedSlots: 1);

        // Concurrent _running != 0 from TryIdleCompactionAsync must preserve pending reclaimed slots.
        var idleTask = relief.TryIdleCompactionAsync();
        await idleReadStarted.Task;
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(1, relief.PendingReclaimedSlots);
        idleReadGate.SetResult(new WindowCompactionReadiness(AllWindowsOccluded: false, AnyWindowBusy: true));
        Assert.False(await idleTask);

        // Busy window must also preserve pending reclaimed slots without discarding them.
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(1, relief.PendingReclaimedSlots);
        Assert.Equal(0, compactions);

        // Once no longer busy, preserved reclaimedSlots uses the 32 MiB threshold and compacts (40 MiB >= 32 MiB).
        busy = false;
        Assert.True(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(0, relief.PendingReclaimedSlots);
        Assert.Equal(1, compactions);
    }

    [Fact]
    public async Task MemoryPressureReliefRespectsSettingsEnabledKey()
    {
        var previousServices = App.Services;
        var settings = new InMemorySettingsService();
        settings.Set(MemoryPressureRelief.EnabledSettingKey, false);
        using var provider = new ServiceCollection().AddSingleton<ISettingsService>(settings).BuildServiceProvider();
        App.Services = provider;
        try
        {
            var trims = 0;
            using var relief = new MemoryPressureRelief(
                readMemory: () => new MemoryPressureSnapshot(950L * 1024 * 1024, 600L * 1024 * 1024, 200L * 1024 * 1024),
                readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: true, AnyWindowBusy: false)),
                trimCaches: () => { trims++; return Task.CompletedTask; },
                releaseOccludedGraphics: () => Task.CompletedTask,
                collectGc: _ => { },
                postCloseDebounce: TimeSpan.FromHours(1));

            relief.NotifyTabClosed(closedTabs: 1);
            Assert.Equal(0, relief.PendingClosedTabs);
            Assert.False(await relief.RunPostCloseReclamationAsync());
            Assert.False(await relief.TryIdleCompactionAsync());
            Assert.Equal(0, trims);

            settings.Set(MemoryPressureRelief.EnabledSettingKey, true);
            relief.NotifyTabClosed(closedTabs: 1);
            Assert.Equal(1, relief.PendingClosedTabs);
            Assert.True(await relief.TryIdleCompactionAsync());
            Assert.Equal(1, trims);
        }
        finally
        {
            App.Services = previousServices;
        }
    }

    [Fact]
    public async Task StopPreventsSubsequentNotifyTabClosedFromRestartingReclamation()
    {
        var trims = 0;
        using var relief = new MemoryPressureRelief(
            readMemory: () => new MemoryPressureSnapshot(950L * 1024 * 1024, 600L * 1024 * 1024, 200L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: true, AnyWindowBusy: false)),
            trimCaches: () => { trims++; return Task.CompletedTask; },
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: _ => { },
            postCloseDebounce: TimeSpan.FromHours(1));

        relief.Stop();
        relief.NotifyTabClosed(closedTabs: 2, reclaimedSlots: 1);
        Assert.Equal(0, relief.PendingClosedTabs);
        Assert.Equal(0, relief.PendingReclaimedSlots);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal(0, trims);
    }

    [AvaloniaFact]
    public void FastFileListImagesEvictDirectoryPreservesSizeReusedVisibleGridThumbnails()
    {
        var images = new FastFileListImages();
        var visiblePhoto = new FileSystemEntry { FullPath = "/tmp/photos/keep.png", Name = "keep.png", Extension = ".png" };
        var hiddenPhoto = new FileSystemEntry { FullPath = "/tmp/photos/drop.png", Name = "drop.png", Extension = ".png" };

        // Seed at 256px bucket, then view at 128px with reuseSizes=true.
        images.UpdateVisible([visiblePhoto], 256, reuseSizes: true);
        images.SeedBitmap(visiblePhoto, OnePixelBitmap());
        images.SeedBitmap(hiddenPhoto, OnePixelBitmap());
        images.UpdateVisible([visiblePhoto], 128, reuseSizes: true);

        var evicted = images.EvictDirectory("/tmp/photos");
        Assert.Equal(1, evicted);
        Assert.NotNull(images.Get(visiblePhoto));
        Assert.Null(images.Get(hiddenPhoto));
        images.Clear();
    }

    [Fact]
    public async Task PostCloseReclamationUsesGentleCacheTrimWhenVisibleAndAggressiveWhenOccluded()
    {
        var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
        var occluded = false;
        var trimModes = new List<bool>();

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(900L * 1024 * 1024, 500L * 1024 * 1024, 80L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(occluded, AnyWindowBusy: false)),
            trimCachesWithMode: aggressive => { trimModes.Add(aggressive); return Task.CompletedTask; },
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: _ => { },
            postCloseDebounce: TimeSpan.FromHours(1));

        relief.NotifyUserActivity();
        relief.NotifyTabClosed(closedTabs: 1);
        await relief.RunPostCloseReclamationAsync();

        occluded = true;
        relief.NotifyTabClosed(closedTabs: 1);
        await relief.RunPostCloseReclamationAsync();

        Assert.Equal([false, true], trimModes);
    }

    [AvaloniaFact]
    public async Task HidingWorkspaceCancelsInFlightAndQueuedThumbnailRequests()
    {
        var images = new FastFileListImages();
        var providerGate = new TaskCompletionSource<ThumbnailResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedToken = default;
        images.ThumbnailProvider = (_, _, ct) =>
        {
            observedToken = ct;
            started.TrySetResult();
            return providerGate.Task.WaitAsync(ct);
        };

        var items = Enumerable.Range(0, 12)
            .Select(i => new FileSystemEntry { FullPath = $"/tmp/hide-cancel/p{i}.png", Name = $"p{i}.png", Extension = ".png" })
            .ToArray();
        images.UpdateVisible(items, 64);
        Assert.True(images.PendingCount > 0);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        images.SetWorkspaceVisible(false);

        Assert.Equal(0, images.PendingCount);
        Assert.True(observedToken.IsCancellationRequested);
        Assert.Equal(0, images.CachedBytes);
        images.Clear();
    }

    [Fact]
    public async Task LargeDirLeftHonorsForegroundIdleAndFragmentationGates()
    {
        var now = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var occluded = false;
        var compactCount = 0;

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(900L * 1024 * 1024, 500L * 1024 * 1024, 1L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(occluded, AnyWindowBusy: false)),
            trimCachesWithMode: _ => Task.CompletedTask,
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => { if (compacting) compactCount++; },
            postCloseDebounce: TimeSpan.FromHours(1));

        relief.NotifyUserActivity();
        relief.NotifyLargeDirectoryLeft(12_000);
        await relief.RunPostCloseReclamationAsync();
        Assert.Equal(0, compactCount);

        occluded = true;
        relief.NotifyLargeDirectoryLeft(12_000);
        await relief.RunPostCloseReclamationAsync();
        Assert.Equal(1, compactCount);
    }

    [Fact]
    public async Task LargeDirLeftRetainsSignalUntilForegroundGatesAllowRetry()
    {
        var now = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var compactCount = 0;
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(900L * 1024 * 1024, 500L * 1024 * 1024, 40L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(false, AnyWindowBusy: false)),
            trimCachesWithMode: _ => Task.CompletedTask,
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => { if (compacting) compactCount++; },
            postCloseCooldown: TimeSpan.FromSeconds(1),
            postCloseUserIdle: TimeSpan.FromSeconds(2),
            postCloseDebounce: TimeSpan.FromHours(1));

        relief.NotifyUserActivity();
        relief.NotifyLargeDirectoryLeft(12_000);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(0, compactCount);
        Assert.Equal(12_000, relief.PendingLargeDirectories);

        now = now.AddSeconds(3);
        Assert.True(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(1, compactCount);
        Assert.Equal(0, relief.PendingLargeDirectories);
    }

    [Fact]
    public async Task LargeDirLeftRetriesAutomaticallyAfterForegroundIdle()
    {
        var now = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var compacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () =>
            {
                firstRead.TrySetResult();
                return new MemoryPressureSnapshot(900L * 1024 * 1024, 500L * 1024 * 1024, 40L * 1024 * 1024);
            },
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(false, AnyWindowBusy: false)),
            trimCachesWithMode: _ => Task.CompletedTask,
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => { if (compacting) compacted.TrySetResult(); },
            postCloseCooldown: TimeSpan.Zero,
            postCloseUserIdle: TimeSpan.FromMilliseconds(150),
            postCloseDebounce: TimeSpan.FromMilliseconds(40));

        relief.NotifyUserActivity();
        relief.NotifyLargeDirectoryLeft(12_000);
        await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(compacted.Task.IsCompleted);

        now = now.AddSeconds(1);
        await compacted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, relief.PendingLargeDirectories);
    }

    [Fact]
    public async Task LargeDirLeftBelowThresholdStillProcessesPendingTabClose()
    {
        var now = new DateTime(2026, 12, 21, 10, 0, 0, DateTimeKind.Utc);
        var trims = 0;
        var gcCalls = new List<bool>();
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(900L * 1024 * 1024, 500L * 1024 * 1024, 1L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(false, AnyWindowBusy: false)),
            trimCachesWithMode: _ => { trims++; return Task.CompletedTask; },
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => gcCalls.Add(compacting),
            postCloseDebounce: TimeSpan.FromHours(1));

        relief.NotifyUserActivity();
        relief.NotifyTabClosed(1);
        relief.NotifyLargeDirectoryLeft(12_000);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(1, trims);
        Assert.Equal([false], gcCalls);
        Assert.Equal(0, relief.PendingLargeDirectories);
        Assert.Equal(0, relief.PendingClosedTabs);
    }

    [Fact]
    public async Task PostCloseReclamationRetriesWhenUserRecentlyActiveAndUsesExcessCommittedBytes()
    {
        var now = new DateTime(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);
        var compacted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () =>
            {
                firstRead.TrySetResult();
                // FragmentedBytes is only 15 MiB, but CommittedBytes exceeds HeapBytes by 320 MiB.
                return new MemoryPressureSnapshot(520L * 1024 * 1024, 91L * 1024 * 1024, 15L * 1024 * 1024, 411L * 1024 * 1024);
            },
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: false, AnyWindowBusy: false)),
            trimCachesWithMode: _ => Task.CompletedTask,
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => { if (compacting) compacted.TrySetResult(); },
            postCloseCooldown: TimeSpan.Zero,
            postCloseUserIdle: TimeSpan.FromMilliseconds(150),
            postCloseDebounce: TimeSpan.FromMilliseconds(40));

        relief.NotifyUserActivity();
        relief.NotifyPreviewClosed(0, allPreviewsClosed: true);
        await firstRead.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(compacted.Task.IsCompleted);

        now = now.AddSeconds(1);
        await compacted.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task PostCloseReclamationDoesNotDropRequestWhenOccludedDuringCooldown()
    {
        var now = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
        var workingSetTrims = new List<bool>();
        var compactions = 0;

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(900L * 1024 * 1024, 500L * 1024 * 1024, 80L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: true, AnyWindowBusy: false)),
            trimCachesWithMode: _ => Task.CompletedTask,
            releaseOccludedGraphics: () => Task.CompletedTask,
            collectGc: compacting => { if (compacting) compactions++; },
            trimWorkingSet: lowPriority => workingSetTrims.Add(lowPriority),
            postCloseCooldown: TimeSpan.FromMinutes(2),
            nonBlockingGcCooldown: TimeSpan.FromSeconds(30),
            postCloseDebounce: TimeSpan.FromHours(1));

        // First occluded close compacts and trims working set.
        relief.NotifyTabClosed(closedTabs: 1);
        Assert.True(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(1, compactions);
        Assert.Equal([true], workingSetTrims);

        // Immediately closing again while occluded and inside BOTH cooldowns must defer instead of dropping.
        now = now.AddSeconds(5);
        relief.NotifyTabClosed(closedTabs: 1);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(1, relief.PendingClosedTabs);

        // After cooldown expires, the preserved request compacts and trims working set.
        now = now.AddMinutes(3);
        Assert.True(await relief.RunPostCloseReclamationAsync());
        Assert.Equal(0, relief.PendingClosedTabs);
        Assert.Equal(2, compactions);
        Assert.Equal([true, true], workingSetTrims);
    }

    [Fact]
    public async Task IdleCompactionReleasesGraphicsAndTrimsWorkingSetWhenFootprintHighButFragmentationLow()
    {
        const long mib = 1024 * 1024;
        var now = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
        var events = new List<string>();

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(950 * mib, 100 * mib, 10 * mib),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: true, AnyWindowBusy: false)),
            trimCachesWithMode: aggressive => { events.Add($"trim:{aggressive}"); return Task.CompletedTask; },
            releaseOccludedGraphics: () => { events.Add("release"); return Task.CompletedTask; },
            collectGc: _ => throw new InvalidOperationException("Should not run managed GC when fragmentation is low"),
            trimWorkingSet: lowPriority => events.Add($"ws:{lowPriority}"));

        // High native/GPU footprint with low fragmentation skips GC (returns false) but still releases graphics, trims caches, and trims working set.
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal(["release", "trim:True", "ws:True"], events);

        // Respects idle cooldown on immediate retry.
        now = now.AddMinutes(5);
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal(3, events.Count);

        // Runs again after cooldown expires.
        now = now.AddMinutes(6);
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal(6, events.Count);
    }

    [Fact]
    public async Task TrayResidentReclamationBypassesCooldownAndFragmentationInExactOrder()
    {
        const long mib = 1024 * 1024;
        var now = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
        var events = new List<string>();

        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(120 * mib, 40 * mib, 2 * mib),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: true, AnyWindowBusy: false)),
            trimCachesWithMode: aggressive => { events.Add($"trim:{aggressive}"); return Task.CompletedTask; },
            releaseOccludedGraphics: () => { events.Add("release"); return Task.CompletedTask; },
            collectGc: compacting => events.Add(compacting ? "gc:compact" : "gc:nonblocking"),
            trimWorkingSet: lowPriority => events.Add($"ws:{lowPriority}"),
            postCloseCooldown: TimeSpan.FromMinutes(10),
            idleCooldown: TimeSpan.FromMinutes(10));

        // First tray entry runs immediately despite tiny memory and fragmentation.
        Assert.True(await relief.NotifyEnteredTrayResidentAsync());
        Assert.Equal(["release", "trim:True", "gc:compact", "ws:True"], events);

        // Second tray entry 1 second later still bypasses all cooldowns.
        now = now.AddSeconds(1);
        events.Clear();
        Assert.True(await relief.NotifyEnteredTrayResidentAsync());
        Assert.Equal(["release", "trim:True", "gc:compact", "ws:True"], events);
    }

    [Fact]
    public async Task TrayResidentReclamationAbortsWhenWindowBecomesVisibleOrCancelled()
    {
        var occluded = false;
        var events = new List<string>();
        using var relief = new MemoryPressureRelief(
            readMemory: () => new MemoryPressureSnapshot(800L * 1024 * 1024, 200L * 1024 * 1024, 80L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(occluded, AnyWindowBusy: false)),
            trimCachesWithMode: _ => { events.Add("trim"); return Task.CompletedTask; },
            releaseOccludedGraphics: () => { events.Add("release"); return Task.CompletedTask; },
            collectGc: _ => events.Add("gc"),
            trimWorkingSet: _ => events.Add("ws"));

        // Visible window: must abort cleanly.
        Assert.False(await relief.NotifyEnteredTrayResidentAsync());
        Assert.Empty(events);

        // Cancelled mid-flow: must not compact or trim working set.
        occluded = true;
        using var cts = new CancellationTokenSource();
        using var cancelRelief = new MemoryPressureRelief(
            readMemory: () => new MemoryPressureSnapshot(800L * 1024 * 1024, 200L * 1024 * 1024, 80L * 1024 * 1024),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: true, AnyWindowBusy: false)),
            trimCachesWithMode: _ =>
            {
                events.Add("trim");
                cts.Cancel();
                return Task.CompletedTask;
            },
            releaseOccludedGraphics: () => { events.Add("release"); return Task.CompletedTask; },
            collectGc: _ => events.Add("gc"),
            trimWorkingSet: _ => events.Add("ws"));

        Assert.False(await cancelRelief.NotifyEnteredTrayResidentAsync(cts.Token));
        Assert.Equal(["release", "trim"], events);
    }

    [Fact]
    public async Task MemoryCacheMaintenanceTrimNowAsyncInvokesGpuPurgeWhenRequested()
    {
        var gpuCalls = new List<bool>();
        var previous = MemoryCacheMaintenance.GpuPurgeOverrideForTesting;
        MemoryCacheMaintenance.GpuPurgeOverrideForTesting = full =>
        {
            gpuCalls.Add(full);
            return Task.CompletedTask;
        };
        try
        {
            await MemoryCacheMaintenance.TrimNowAsync(DateTime.UtcNow, purgeGpuCache: false, purgeFullGpuCache: false);
            Assert.Empty(gpuCalls);

            await MemoryCacheMaintenance.TrimNowAsync(DateTime.UtcNow, purgeGpuCache: true, purgeFullGpuCache: false);
            Assert.Equal([false], gpuCalls);

            await MemoryCacheMaintenance.TrimNowAsync(DateTime.UtcNow, purgeGpuCache: true, purgeFullGpuCache: true);
            Assert.Equal([false, true], gpuCalls);
        }
        finally
        {
            MemoryCacheMaintenance.GpuPurgeOverrideForTesting = previous;
        }
    }

    [Fact]
    public async Task ForegroundIdleRunsNonBlockingReliefWithoutBlockingCompaction()
    {
        const long mib = 1024 * 1024;
        var now = new DateTime(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
        var trims = new List<bool>();
        var gcCalls = new List<bool>();
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(420 * mib, 200 * mib, 40 * mib),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: false, AnyWindowBusy: false)),
            trimCachesWithMode: aggressive => { trims.Add(aggressive); return Task.CompletedTask; },
            releaseOccludedGraphics: () => throw new InvalidOperationException("Visible window must not release occluded graphics"),
            collectGc: compacting => gcCalls.Add(compacting));

        // User just interacted: skips foreground relief.
        relief.NotifyUserActivity();
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Empty(trims);
        Assert.Empty(gcCalls);

        // User idle >= 45s while visible: trims gently and triggers non-blocking Gen2 only (never blocking compaction).
        now = now.AddSeconds(50);
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal([false], trims);
        Assert.Equal([false], gcCalls);

        // Inside 2-minute cooldown: skips repeat foreground relief.
        now = now.AddSeconds(30);
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Single(trims);
        Assert.Single(gcCalls);
    }

    [Fact]
    public async Task ForegroundPreviewCloseTrimsNativeHeapEvenWhenManagedFragmentationIsLow()
    {
        const long mib = 1024 * 1024;
        var now = new DateTime(2026, 12, 28, 16, 0, 0, DateTimeKind.Utc);
        var gcCalls = new List<bool>();
        var workingSetTrims = 0;
        var nativeHeapTrims = 0;
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(382 * mib, 86 * mib, 8 * mib, 91 * mib),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: false, AnyWindowBusy: false)),
            trimCachesWithMode: _ => Task.CompletedTask,
            releaseOccludedGraphics: () => throw new InvalidOperationException("Visible window must not release occluded graphics"),
            collectGc: compacting => gcCalls.Add(compacting),
            trimWorkingSet: _ => workingSetTrims++,
            trimNativeHeap: () => nativeHeapTrims++);

        // Pure DocumentPreview close (0 managed bitmap bytes, low managed fragmentation, high native MALLOC empty pages).
        relief.NotifyPreviewClosed(releasedBitmapBytes: 0, allPreviewsClosed: true);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Equal([false], gcCalls);
        Assert.Equal(0, workingSetTrims);
        Assert.Equal(1, nativeHeapTrims);

        // Even inside the 30s non-blocking GC cooldown, closing another document preview still trims native empty pages.
        now = now.AddSeconds(5);
        relief.NotifyPreviewClosed(releasedBitmapBytes: 0, allPreviewsClosed: true);
        Assert.False(await relief.RunPostCloseReclamationAsync());
        Assert.Single(gcCalls);
        Assert.Equal(0, workingSetTrims);
        Assert.Equal(2, nativeHeapTrims);
    }

    [Fact]
    public async Task ForegroundIdleInNativeAotGrayZoneTrimsNativeHeapAndNonBlockingGc()
    {
        const long mib = 1024 * 1024;
        var now = new DateTime(2026, 12, 28, 16, 0, 0, DateTimeKind.Utc);
        var trims = new List<bool>();
        var gcCalls = new List<bool>();
        var workingSetTrims = 0;
        var nativeHeapTrims = 0;
        using var relief = new MemoryPressureRelief(
            utcNow: () => now,
            readMemory: () => new MemoryPressureSnapshot(325 * mib, 117 * mib, 24 * mib, 128 * mib),
            readWindows: () => Task.FromResult(new WindowCompactionReadiness(AllWindowsOccluded: false, AnyWindowBusy: false)),
            trimCachesWithMode: aggressive => { trims.Add(aggressive); return Task.CompletedTask; },
            releaseOccludedGraphics: () => throw new InvalidOperationException("Visible window must not release occluded graphics"),
            collectGc: compacting => gcCalls.Add(compacting),
            trimWorkingSet: _ => workingSetTrims++,
            trimNativeHeap: () => nativeHeapTrims++);

        relief.NotifyUserActivity();
        now = now.AddSeconds(50);
        Assert.False(await relief.TryIdleCompactionAsync());
        Assert.Equal([false], trims);
        Assert.Equal([false], gcCalls);
        Assert.Equal(0, workingSetTrims);
        Assert.Equal(1, nativeHeapTrims);
    }

    [Fact]
    public void PreviewCoordinatorPreservesReleasedBitmapBytesEvenWhenClearedBeforeNotify()
    {
        using var coord = new MacExplorer.Services.Preview.PreviewSessionCoordinator();
        coord.SetHostActive(true);
        // Simulate SuperPreviewView.Close(): bitmap is loaded (+16 MiB), then CloseResources() clears it (-16 MiB)
        // BEFORE NotifyPreviewClosed() runs.
        coord.TrackBitmapBytes(16L * 1024 * 1024);
        coord.TrackBitmapBytes(-16L * 1024 * 1024);
        coord.NotifyPreviewClosed(releasePoolIfIdle: false);
        Assert.Equal(16L * 1024 * 1024, coord.LastClosedReleasedBytes);
        Assert.True(coord.LastClosedNotifiedRelief);
        Assert.Equal(0, MacExplorer.Services.Preview.PreviewSessionCoordinator.ActiveHostCount);

        // Simulate pure DocumentPreview (no tracked bitmap bytes): closing the last active host still notifies relief.
        coord.SetHostActive(true);
        coord.NotifyPreviewClosed(releasePoolIfIdle: false);
        Assert.Equal(0L, coord.LastClosedReleasedBytes);
        Assert.True(coord.LastClosedNotifiedRelief);
    }

    [Fact]
    public async Task MacZeroWindowResidentCleanupRunsAfterDelayAndCancelsWhenReopened()
    {
        var previousDelay = App.MacZeroWindowResidentDelay;
        App.MacZeroWindowResidentDelay = TimeSpan.FromMilliseconds(40);
        try
        {
            var cancelledRuns = 0;
            App.ScheduleMacZeroWindowResidentCleanup(_ =>
            {
                Interlocked.Increment(ref cancelledRuns);
                return Task.CompletedTask;
            });
            App.CancelMacZeroWindowResidentCleanup();
            await Task.Delay(100);
            Assert.Equal(0, Volatile.Read(ref cancelledRuns));

            var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            App.ScheduleMacZeroWindowResidentCleanup(_ =>
            {
                ran.TrySetResult();
                return Task.CompletedTask;
            });
            await ran.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            App.CancelMacZeroWindowResidentCleanup();
            App.MacZeroWindowResidentDelay = previousDelay;
        }
    }
}
