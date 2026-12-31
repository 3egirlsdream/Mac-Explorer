using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class DiskManagementLifecycleParityTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Mount_StartsFiveSecondPeriodicRefresh_AndUpdatesCapacityWithoutLoadingBar()
    {
        var delayGate = new ControlledDelayGate();
        var loadingDuringCalls = new List<bool>();
        DiskManagementView? view = null;

        var snapshots = new Queue<IReadOnlyList<DiskInfo>>(new IReadOnlyList<DiskInfo>[]
        {
            [CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 500_000_000)],
            [CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 480_000_000)],
            [CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 460_000_000)]
        });

        var diskService = new FakeDiskInformationService(_ =>
        {
            loadingDuringCalls.Add(view!.IsLoading);
            return Task.FromResult(snapshots.Dequeue());
        });

        view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();

        var firstDelay = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(DiskManagementView.DefaultRefreshInterval, firstDelay.Delay);
        Assert.Equal(TimeSpan.FromSeconds(5), firstDelay.Delay);
        Assert.Equal(1, diskService.CallCount);
        Assert.Single(view.DisksSnapshot);
        Assert.Equal(500_000_000, view.DisksSnapshot[0].AvailableBytes);
        Assert.Equal("disk-root", view.SelectedIdentity);
        Assert.True(loadingDuringCalls[0]);

        firstDelay.Complete();
        var secondDelay = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(TimeSpan.FromSeconds(5), secondDelay.Delay);
        Assert.Equal(2, diskService.CallCount);
        Assert.Equal(480_000_000, view.DisksSnapshot[0].AvailableBytes);
        Assert.Equal("disk-root", view.SelectedIdentity);
        Assert.False(loadingDuringCalls[1]);

        secondDelay.Complete();
        var thirdDelay = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(3, diskService.CallCount);
        Assert.Equal(460_000_000, view.DisksSnapshot[0].AvailableBytes);
        Assert.False(loadingDuringCalls[2]);

        var pollLoop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();

        Assert.True(thirdDelay.Token.IsCancellationRequested);
        Assert.NotNull(pollLoop);
        await pollLoop!.WaitAsync(TestTimeout);
        Assert.False(view.IsListening);
    }

    [Fact]
    public async Task PeriodicTick_DoesNotOverlap_WhileRefreshOrEjectIsInFlight()
    {
        var delayGate = new ControlledDelayGate();
        var firstRefreshGate = new TaskCompletionSource<IReadOnlyList<DiskInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRefreshCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ejectGate = new TaskCompletionSource<VolumeEjectResult>(TaskCreationOptions.RunContinuationsAsynchronously);

        var diskService = new FakeDiskInformationService((callIndex, _) =>
        {
            if (callIndex == 1)
                return firstRefreshGate.Task;
            if (callIndex == 2)
                secondRefreshCompleted.TrySetResult();

            return Task.FromResult<IReadOnlyList<DiskInfo>>(
            [
                CreateDisk("disk-ext", "/Volumes/Data", "Data", totalBytes: 2_000_000_000, availableBytes: 1_200_000_000, isExternal: true, canEject: true)
            ]);
        });
        var volumeService = new FakeVolumeMonitorService(_ => ejectGate.Task);

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            volumeService: volumeService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();

        var tickWhileInitialRefreshing = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(1, diskService.CallCount);
        Assert.True(view.IsRefreshing);

        // Periodic tick fires while initial refresh is still pending: must skip without overlapping.
        tickWhileInitialRefreshing.Complete();
        var tickAfterSkipped = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(1, diskService.CallCount);
        Assert.Equal(1, diskService.MaxConcurrency);

        // Complete initial refresh, then let next periodic tick run.
        var initialDisk = CreateDisk("disk-ext", "/Volumes/Data", "Data", totalBytes: 2_000_000_000, availableBytes: 1_500_000_000, isExternal: true, canEject: true);
        firstRefreshGate.SetResult([initialDisk]);
        await WaitUntilAsync(() => !view.IsRefreshing);

        tickAfterSkipped.Complete();
        await secondRefreshCompleted.Task.WaitAsync(TestTimeout);
        var tickWhileIdle = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(2, diskService.CallCount);
        Assert.Equal(1, diskService.MaxConcurrency);
        Assert.Equal(1_200_000_000, view.DisksSnapshot[0].AvailableBytes);

        // Start an eject and fire a periodic tick while ejecting: must skip refresh.
        var ejectTask = view.EjectForTestingAsync(initialDisk);
        Assert.True(view.IsEjecting);

        tickWhileIdle.Complete();
        var tickDuringEject = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(3, diskService.CallCount); // includes mandatory identity revalidation before eject
        Assert.Equal(1, diskService.MaxConcurrency);

        // Finish eject with failure so no extra post-eject refresh is needed, then clean up.
        ejectGate.SetResult(new VolumeEjectResult(false, "Busy"));
        await ejectTask.WaitAsync(TestTimeout);
        Assert.False(view.IsEjecting);

        var pollLoop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();
        Assert.True(tickDuringEject.Token.IsCancellationRequested);
        if (pollLoop != null)
            await pollLoop.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task Eject_ReusedMountPath_NeverCallsVolumeService()
    {
        var delay = new ControlledDelayGate();
        var original = CreateDisk("disk-original", "/Volumes/Data", "Data", totalBytes: 1000, availableBytes: 500, isExternal: true, canEject: true);
        var replacement = CreateDisk("disk-replacement", "/Volumes/Data", "Replacement", totalBytes: 2000, availableBytes: 1000, isExternal: true, canEject: true);
        var info = new FakeDiskInformationService((call, _) => Task.FromResult<IReadOnlyList<DiskInfo>>(call == 1 ? [original] : [replacement]));
        var ejectCalls = 0;
        var volume = new FakeVolumeMonitorService(_ => { ejectCalls++; return Task.FromResult(new VolumeEjectResult(true)); });
        var view = new DiskManagementView(null, _ => { }, diskInfoService: info, volumeService: volume,
            delayAsync: delay.DelayAsync, uiPostOverride: static action => action());
        view.MountForTesting();
        var tick = await delay.WaitForNextDelayAsync();
        await view.EjectForTestingAsync(original).WaitAsync(TestTimeout);
        Assert.Equal(2, info.CallCount);
        Assert.Equal(0, ejectCalls);
        Assert.Equal(LocalizationText.Get("disk.disconnected"), view.ErrorMessage);
        var loop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();
        Assert.True(tick.Token.IsCancellationRequested);
        if (loop != null) await loop.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task Unmount_CancelsTimerAndInFlightRefresh_UnsubscribesVolumes_AndDropsLateResult()
    {
        var delayGate = new ControlledDelayGate();
        var secondRefreshStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateRefreshGate = new TaskCompletionSource<IReadOnlyList<DiskInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var volumeService = new FakeVolumeMonitorService();
        var invalidations = 0;

        var diskService = new FakeDiskInformationService((callIndex, ct) =>
        {
            if (callIndex == 1)
            {
                return Task.FromResult<IReadOnlyList<DiskInfo>>(
                [
                    CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 500_000_000)
                ]);
            }

            secondRefreshStarted.TrySetResult(ct);
            // Intentionally ignore ct to simulate a native call returning a late result after cancel.
            return lateRefreshGate.Task;
        });

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            volumeService: volumeService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action(),
            onInvalidated: () => Interlocked.Increment(ref invalidations));

        view.MountForTesting();
        var firstDelay = await delayGate.WaitForNextDelayAsync();
        Assert.True(volumeService.HasSubscribers);
        Assert.Equal(500_000_000, view.DisksSnapshot[0].AvailableBytes);

        // Trigger second refresh via periodic tick and wait until it is in-flight.
        firstDelay.Complete();
        var inFlightToken = await secondRefreshStarted.Task.WaitAsync(TestTimeout);
        Assert.Equal(2, diskService.CallCount);

        view.OpenMoreMenuForTesting();
        Assert.True(view.IsMoreMenuOpen);

        var pollLoop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();

        Assert.False(view.IsListening);
        Assert.False(view.IsMoreMenuOpen);
        Assert.False(volumeService.HasSubscribers);
        Assert.True(inFlightToken.IsCancellationRequested);

        var invalidationsAfterUnmount = Volatile.Read(ref invalidations);

        // Raising VolumesChanged after unmount must not start a refresh.
        volumeService.RaiseVolumesChanged();
        Assert.Equal(2, diskService.CallCount);

        // Resolving the stale in-flight refresh late must not overwrite state or re-render.
        lateRefreshGate.SetResult(
        [
            CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 100_000_000)
        ]);

        if (pollLoop != null)
            await pollLoop.WaitAsync(TestTimeout);

        Assert.Equal(500_000_000, view.DisksSnapshot[0].AvailableBytes);
        Assert.Equal(invalidationsAfterUnmount, Volatile.Read(ref invalidations));
    }

    [Fact]
    public async Task HideAndShowVisibility_StopsAndResumesPolling_AndDropsLateResultsWhileHidden()
    {
        var delayGate = new ControlledDelayGate();
        var secondRefreshStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateHiddenResult = new TaskCompletionSource<IReadOnlyList<DiskInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var volumeService = new FakeVolumeMonitorService();

        var diskService = new FakeDiskInformationService((callIndex, ct) =>
        {
            if (callIndex == 1)
            {
                return Task.FromResult<IReadOnlyList<DiskInfo>>(
                [
                    CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 600_000_000)
                ]);
            }
            if (callIndex == 2)
            {
                secondRefreshStarted.TrySetResult(ct);
                return lateHiddenResult.Task;
            }

            return Task.FromResult<IReadOnlyList<DiskInfo>>(
            [
                CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 550_000_000)
            ]);
        });

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            volumeService: volumeService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();
        var delay1 = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(600_000_000, view.DisksSnapshot[0].AvailableBytes);

        // Start refresh #2, then hide view (simulating tab switch / window hidden).
        delay1.Complete();
        var hiddenRefreshToken = await secondRefreshStarted.Task.WaitAsync(TestTimeout);
        view.OpenMoreMenuForTesting();
        var firstPollLoop = view.PollLoopTaskForTesting;

        view.SetVisible(false);

        Assert.False(view.IsListening);
        Assert.False(view.IsMoreMenuOpen);
        Assert.False(volumeService.HasSubscribers);
        Assert.True(hiddenRefreshToken.IsCancellationRequested);

        // VolumesChanged while hidden is ignored.
        volumeService.RaiseVolumesChanged();
        Assert.Equal(2, diskService.CallCount);

        // Late result from refresh #2 must be dropped while hidden.
        lateHiddenResult.SetResult(
        [
            CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 123_000_000)
        ]);
        if (firstPollLoop != null)
            await firstPollLoop.WaitAsync(TestTimeout);
        Assert.Equal(600_000_000, view.DisksSnapshot[0].AvailableBytes);

        // Becoming visible again resumes polling and refreshes with fresh data.
        view.SetVisible(true);
        var resumedDelay = await delayGate.WaitForNextDelayAsync();
        Assert.True(view.IsListening);
        Assert.True(volumeService.HasSubscribers);
        Assert.Equal(3, diskService.CallCount);
        Assert.Equal(550_000_000, view.DisksSnapshot[0].AvailableBytes);

        var secondPollLoop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();
        Assert.True(resumedDelay.Token.IsCancellationRequested);
        if (secondPollLoop != null)
            await secondPollLoop.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task UnmountWhileUiApplyIsQueued_DropsQueuedStaleResult()
    {
        var delayGate = new ControlledDelayGate();
        var uiQueue = new Queue<Action>();
        var queueLock = new object();
        var invalidations = 0;

        void EnqueueUi(Action action)
        {
            lock (queueLock)
                uiQueue.Enqueue(action);
        }

        void DrainUi()
        {
            while (true)
            {
                Action next;
                lock (queueLock)
                {
                    if (uiQueue.Count == 0)
                        return;
                    next = uiQueue.Dequeue();
                }
                next();
            }
        }

        var diskService = new FakeDiskInformationService((callIndex, _) =>
        {
            var available = callIndex == 1 ? 700_000_000L : 200_000_000L;
            return Task.FromResult<IReadOnlyList<DiskInfo>>(
            [
                CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: available)
            ]);
        });

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: EnqueueUi,
            onInvalidated: () => Interlocked.Increment(ref invalidations));

        view.MountForTesting();
        await WaitUntilAsync(() =>
        {
            DrainUi();
            return view.DisksSnapshot.Count == 1 && !view.IsRefreshing;
        });
        Assert.Equal(700_000_000, view.DisksSnapshot[0].AvailableBytes);

        // Start a refresh whose UI apply callback stays queued until after unmount.
        var refreshTask = view.RefreshForTestingAsync(showProgress: false);
        await WaitUntilAsync(() =>
        {
            lock (queueLock)
                return uiQueue.Count > 0;
        });

        view.UnmountForTesting();
        var invalidationsAtUnmount = Volatile.Read(ref invalidations);

        await refreshTask.WaitAsync(TestTimeout);
        DrainUi();

        Assert.Equal(700_000_000, view.DisksSnapshot[0].AvailableBytes);
        Assert.Equal(invalidationsAtUnmount, Volatile.Read(ref invalidations));
    }

    [Fact]
    public async Task MoreMenu_IncludesLocalizedDiskUtility_AndLaunchesResolvedMacPathViaInjectedLauncher()
    {
        string? requestedBundleId = null;
        Uri? launchedUri = null;
        var errors = new List<string>();
        var sampleDisk = CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 500_000_000);

        var delayGate = new ControlledDelayGate();
        var diskService = new FakeDiskInformationService(_ => Task.FromResult<IReadOnlyList<DiskInfo>>([sampleDisk]));
        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action(),
            isMacOs: () => true,
            resolveApplicationPath: bundle =>
            {
                requestedBundleId = bundle;
                return "/System/Applications/Utilities/Disk Utility.app";
            },
            launchUriAsync: uri =>
            {
                launchedUri = uri;
                return Task.FromResult(true);
            },
            showErrorToast: errors.Add);

        var menuItems = view.BuildMoreMenuItemsForTesting(sampleDisk);
        var utilityItem = Assert.Single(menuItems, item =>
            item.Attributes["data-disk-action"]?.ToString() == "disk-utility");
        Assert.Equal(LocalizationText.Get("disk.utility"), utilityItem.Attributes["aria-label"]);

        view.MountForTesting();
        var delay = await delayGate.WaitForNextDelayAsync();
        view.OpenMoreMenuForTesting();
        Assert.NotNull(view.BuildForTesting());
        Assert.NotNull(utilityItem.OnClick);

        var launched = await view.OpenDiskUtilityAsync();

        Assert.True(launched);
        Assert.Equal(DiskManagementView.DiskUtilityBundleId, requestedBundleId);
        Assert.NotNull(launchedUri);
        Assert.True(launchedUri!.IsFile);
        Assert.Equal("/System/Applications/Utilities/Disk Utility.app", Uri.UnescapeDataString(launchedUri.AbsolutePath));
        Assert.Empty(errors);

        var pollLoop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();
        Assert.True(delay.Token.IsCancellationRequested);
        if (pollLoop != null)
            await pollLoop.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task HostWindowVisibility_PausesPollingWhenHiddenOrMinimized_AndResumesWhenRestored()
    {
        var delayGate = new ControlledDelayGate();
        var hostVisible = true;
        var diskService = new FakeDiskInformationService((callIndex, _) => Task.FromResult<IReadOnlyList<DiskInfo>>(
        [
            CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 500_000_000 - callIndex * 10_000_000L)
        ]));

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action(),
            hostVisibleOverride: () => hostVisible);

        view.MountForTesting();
        var firstDelay = await delayGate.WaitForNextDelayAsync();
        Assert.True(view.IsListening);
        Assert.Equal(1, diskService.CallCount);

        var firstPollLoop = view.PollLoopTaskForTesting;
        hostVisible = false;
        view.UpdateActivity();

        Assert.False(view.IsListening);
        Assert.True(firstDelay.Token.IsCancellationRequested);
        if (firstPollLoop != null)
            await firstPollLoop.WaitAsync(TestTimeout);

        hostVisible = true;
        view.UpdateActivity();

        var resumedDelay = await delayGate.WaitForNextDelayAsync();
        Assert.True(view.IsListening);
        Assert.Equal(2, diskService.CallCount);
        Assert.Equal(480_000_000, view.DisksSnapshot[0].AvailableBytes);

        var secondPollLoop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();
        Assert.True(resumedDelay.Token.IsCancellationRequested);
        if (secondPollLoop != null)
            await secondPollLoop.WaitAsync(TestTimeout);
    }

    [Fact]
    public async Task OpenDiskUtility_OnNonMacOs_DoesNotResolveOrLaunch_AndShowsLegacyErrorFeedback()
    {
        var resolverCalled = false;
        var launcherCalled = false;
        var errors = new List<string>();

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            isMacOs: () => false,
            resolveApplicationPath: _ =>
            {
                resolverCalled = true;
                return "/System/Applications/Utilities/Disk Utility.app";
            },
            launchUriAsync: _ =>
            {
                launcherCalled = true;
                return Task.FromResult(true);
            },
            showErrorToast: errors.Add);

        var launched = await view.OpenDiskUtilityAsync();

        Assert.False(launched);
        Assert.False(resolverCalled);
        Assert.False(launcherCalled);
        var expected = LocalizationText.Get("disk.operation-error", LocalizationText.Get("disk.utility-error"));
        Assert.Equal(new[] { expected }, errors);
    }

    [Fact]
    public async Task OpenDiskUtility_WhenPathMissingOrLauncherReturnsFalse_ShowsLegacyUtilityErrorToast()
    {
        var errors = new List<string>();
        var launcherCalledWhenMissing = false;

        var missingPathView = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            isMacOs: () => true,
            resolveApplicationPath: _ => null,
            launchUriAsync: _ =>
            {
                launcherCalledWhenMissing = true;
                return Task.FromResult(true);
            },
            showErrorToast: errors.Add);

        Assert.False(await missingPathView.OpenDiskUtilityAsync());
        Assert.False(launcherCalledWhenMissing);

        var failedLaunchView = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            isMacOs: () => true,
            resolveApplicationPath: _ => "/System/Applications/Utilities/Disk Utility.app",
            launchUriAsync: _ => Task.FromResult(false),
            showErrorToast: errors.Add);

        Assert.False(await failedLaunchView.OpenDiskUtilityAsync());

        var expected = LocalizationText.Get("disk.operation-error", LocalizationText.Get("disk.utility-error"));
        Assert.Equal(new[] { expected, expected }, errors);
    }

    [Fact]
    public async Task OpenDiskUtility_WhenResolverOrLauncherThrows_ShowsOperationErrorWithExceptionMessage()
    {
        var errors = new List<string>();

        var throwingResolverView = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            isMacOs: () => true,
            resolveApplicationPath: _ => throw new InvalidOperationException("app lookup failed"),
            launchUriAsync: _ => Task.FromResult(true),
            showErrorToast: errors.Add);

        Assert.False(await throwingResolverView.OpenDiskUtilityAsync());

        var throwingLauncherView = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            isMacOs: () => true,
            resolveApplicationPath: _ => "/System/Applications/Utilities/Disk Utility.app",
            launchUriAsync: _ => throw new IOException("launch failed"),
            showErrorToast: errors.Add);

        Assert.False(await throwingLauncherView.OpenDiskUtilityAsync());

        Assert.Equal(
            new[]
            {
                LocalizationText.Get("disk.operation-error", "app lookup failed"),
                LocalizationText.Get("disk.operation-error", "launch failed")
            },
            errors);
    }

    [Fact]
    public async Task OpenDiskUtility_DefaultErrorSink_PublishesErrorToastToToastManager()
    {
        var expected = LocalizationText.Get("disk.operation-error", LocalizationText.Get("disk.utility-error"));
        var existingIds = ToastManager.Snapshot().Select(t => t.Id).ToHashSet();

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            isMacOs: () => false);

        var launched = await view.OpenDiskUtilityAsync();

        var added = ToastManager.Snapshot().Where(t => !existingIds.Contains(t.Id)).ToList();
        try
        {
            Assert.False(launched);
            Assert.Contains(added, t => t.Kind == "error" && t.Message == expected);
        }
        finally
        {
            foreach (var item in added)
                ToastManager.Dismiss(item.Id);
        }
    }

    [Fact]
    public async Task CompactWidth_ClickAndEnterShowDetails_BackAndResizeRestoreList_ManualRefreshShowsProgress()
    {
        var delayGate = new ControlledDelayGate();
        DiskManagementView? view = null;
        var loadingDuringCalls = new List<bool>();
        var diskService = new FakeDiskInformationService(_ =>
        {
            loadingDuringCalls.Add(view!.IsLoading);
            return Task.FromResult<IReadOnlyList<DiskInfo>>(
            [
                CreateDisk("a", "/synthetic/a", "A", 1000, 500),
                CreateDisk("b", "/synthetic/b", "B", 1000, 500)
            ]);
        });
        view = new DiskManagementView(null, _ => { }, diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync, uiPostOverride: action => action());
        view.MountForTesting();
        try
        {
            await delayGate.WaitForNextDelayAsync();
            view.SetLayoutWidthForTesting(719);
            Assert.True(view.IsCompactForTesting);
            Assert.False(view.IsShowingDetailForTesting);
            Assert.Single(Elements(view.BuildForTesting()).Where(d => d.Attributes["data-disk-pane"] == "list"));
            Assert.Empty(Elements(view.BuildForTesting()).Where(d => d.Attributes["data-disk-pane"] == "detail"));

            var diskB = Elements(view.BuildForTesting()).Single(d => d.Attributes["data-disk-identity"] == "b");
            diskB.OnClick!(new PointerEvent("click", false));
            Assert.Equal("b", view.SelectedIdentity);
            Assert.True(view.IsShowingDetailForTesting);
            Assert.Empty(Elements(view.BuildForTesting()).Where(d => d.Attributes["data-disk-pane"] == "list"));
            var back = Elements(view.BuildForTesting()).Single(d => d.Attributes["data-disk-action"] == "back");
            back.OnClick!(new PointerEvent("click", false));
            Assert.False(view.IsShowingDetailForTesting);
            Assert.Equal("b", view.SelectedIdentity);
            Assert.True(view.HandleDiskListKeyForTesting("Home"));
            Assert.Equal("a", view.SelectedIdentity);
            Assert.True(view.HandleDiskListKeyForTesting("Enter"));
            Assert.True(view.IsShowingDetailForTesting);

            view.SetLayoutWidthForTesting(720);
            Assert.False(view.IsCompactForTesting);
            Assert.False(view.IsShowingDetailForTesting);
            Assert.Equal(2, Elements(view.BuildForTesting()).Count(d => d.Attributes["data-disk-pane"] is "list" or "detail"));
            view.SetLayoutWidthForTesting(600);
            Assert.False(view.IsShowingDetailForTesting);

            var refresh = Elements(view.BuildForTesting()).Single(d => d.Attributes["data-disk-action"] == "refresh-manual");
            refresh.OnClick!(new PointerEvent("click", false));
            await WaitUntilAsync(() => diskService.CallCount == 2);
            Assert.True(loadingDuringCalls[1]);
        }
        finally { view.UnmountForTesting(); }
    }

    [Fact]
    public async Task CompactDetail_MatchesLegacyLayout_AndActionButtonsAreKeyboardReachable()
    {
        var delayGate = new ControlledDelayGate();
        var externalDisk = CreateDisk(
            "disk-ext",
            "/Volumes/Extern",
            "External SSD",
            totalBytes: 1_000_000_000,
            availableBytes: 400_000_000,
            isExternal: true,
            canEject: true);
        var diskService = new FakeDiskInformationService(_ =>
            Task.FromResult<IReadOnlyList<DiskInfo>>([externalDisk]));
        var navigated = new List<string>();
        var view = new DiskManagementView(
            null,
            navigated.Add,
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());
        view.MountForTesting();

        try
        {
            await delayGate.WaitForNextDelayAsync();
            Assert.True(view.SelectDiskForTesting(externalDisk.Identity));
            view.SetLayoutWidthForTesting(719);
            Assert.True(view.IsCompactForTesting);

            var detail = view.BuildDetailPaneForTesting();
            var detailNodes = Elements(detail).ToList();
            var back = detailNodes.Single(d => d.Attributes["data-disk-action"] == "back");
            Assert.Equal("button", back.Attributes["role"]);
            Assert.Equal(0, back.TabIndex);
            Assert.IsType<Span>(Assert.Single(back.Children));

            var actions = detailNodes.Single(d => d.Attributes["data-disk-role"] == "detail-actions");
            Assert.Contains("flex-wrap:wrap", actions.Style.Text, StringComparison.Ordinal);
            Assert.Contains("row-gap:4px", actions.Style.Text, StringComparison.Ordinal);

            var open = detailNodes.Single(d => d.Attributes["data-disk-action"] == "open");
            var eject = detailNodes.Single(d => d.Attributes["data-disk-action"] == "eject");
            var more = detailNodes.Single(d => d.Attributes["data-disk-action"] == "more");
            foreach (var button in new[] { open, eject, more })
            {
                Assert.Equal("button", button.Attributes["role"]);
                Assert.Equal(0, button.TabIndex);
                Assert.Equal("false", button.Attributes["aria-disabled"]);
                Assert.NotNull(button.OnKeyDown);
            }

            var openKey = CreateKeyboardEvent("Enter");
            open.OnKeyDown!(openKey);
            Assert.True(openKey.DefaultPrevented);
            Assert.True(openKey.IsPropagationStopped);
            Assert.Equal("/Volumes/Extern", Assert.Single(navigated));

            var moreKey = CreateKeyboardEvent("Space");
            more.OnKeyDown!(moreKey);
            Assert.True(moreKey.DefaultPrevented);
            var openedDetail = view.BuildDetailPaneForTesting();
            Assert.Contains(Elements(openedDetail), d => HasClass(d, "disk-more-popover"));

            var listTracks = Elements(view.BuildDiskListForTesting())
                .Where(d => HasClass(d, "disk-capacity-track")).ToList();
            var detailTracks = Elements(detail)
                .Where(d => HasClass(d, "disk-capacity-track")).ToList();
            Assert.NotEmpty(listTracks);
            Assert.NotEmpty(detailTracks);
            Assert.All(listTracks.Concat(detailTracks), track =>
                Assert.Contains("height:5px", track.Style.Text, StringComparison.Ordinal));

            var menuItems = view.BuildMoreMenuItemsForTesting(externalDisk);
            Assert.Collection(menuItems,
                copy =>
                {
                    Assert.Equal("copy", copy.Attributes["data-disk-action"]);
                    Assert.IsType<Span>(Assert.Single(copy.Children));
                },
                utility =>
                {
                    Assert.Equal("disk-utility", utility.Attributes["data-disk-action"]);
                    Assert.IsType<Span>(Assert.Single(utility.Children));
                });

            var diskCss = AppStyleSheets.Registered
                .Select(sheet => sheet.Text)
                .FirstOrDefault(text => text.Contains(".disk-detail-pane", StringComparison.Ordinal)) ?? string.Empty;
            Assert.Contains("padding: 16px;", diskCss, StringComparison.Ordinal);
            Assert.DoesNotContain("padding: 16px 24px;", diskCss, StringComparison.Ordinal);
            Assert.Contains("height: 30px;", diskCss, StringComparison.Ordinal);
        }
        finally
        {
            view.UnmountForTesting();
        }
    }

    private static bool HasClass(Div div, string className)
    {
        var classes = div.Class.Text ?? string.Empty;
        return classes.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(className, StringComparer.Ordinal);
    }

    private static KeyEvent CreateKeyboardEvent(string key)
    {
        var e = new KeyEvent("keydown");
        typeof(KeyEvent).GetProperty(nameof(e.Key))!.SetValue(e, key);
        return e;
    }

    private static IEnumerable<Div> Elements(Node node)
    {
        if (node is Div d) yield return d;
        if (node is ElementNode element)
            foreach (var child in element.Children)
                foreach (var nested in Elements(child)) yield return nested;
        else if (node is AwBackdropGlassSurface surface && surface.Child is { } body)
            foreach (var nested in Elements(body)) yield return nested;
    }

    private static DiskInfo CreateDisk(
        string identity,
        string path,
        string name,
        long totalBytes,
        long availableBytes,
        bool isExternal = false,
        bool canEject = false) => new()
        {
            Identity = identity,
            Path = path,
            Name = name,
            Format = "apfs",
            TotalBytes = totalBytes,
            FreeBytes = availableBytes,
            AvailableBytes = availableBytes,
            IsReadOnly = path == "/",
            IsExternal = isExternal,
            CanEject = canEject
        };

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TestTimeout);
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not satisfied within the timeout.");
            await Task.Delay(5);
        }
    }

    private sealed class FakeDiskInformationService : IDiskInformationService
    {
        private readonly Func<int, CancellationToken, Task<IReadOnlyList<DiskInfo>>> _handler;
        private int _callCount;
        private int _inFlight;
        private int _maxConcurrency;

        public FakeDiskInformationService(Func<CancellationToken, Task<IReadOnlyList<DiskInfo>>> handler)
            : this((_, ct) => handler(ct))
        {
        }

        public FakeDiskInformationService(Func<int, CancellationToken, Task<IReadOnlyList<DiskInfo>>> handler)
            => _handler = handler;

        public int CallCount => Volatile.Read(ref _callCount);
        public int MaxConcurrency => Volatile.Read(ref _maxConcurrency);

        public async Task<IReadOnlyList<DiskInfo>> GetMountedDisksAsync(CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _callCount);
            var active = Interlocked.Increment(ref _inFlight);
            UpdateMaxConcurrency(active);
            try
            {
                return await _handler(index, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }

        private void UpdateMaxConcurrency(int current)
        {
            while (true)
            {
                var snapshot = Volatile.Read(ref _maxConcurrency);
                if (current <= snapshot)
                    return;
                if (Interlocked.CompareExchange(ref _maxConcurrency, current, snapshot) == snapshot)
                    return;
            }
        }
    }

    private sealed class FakeVolumeMonitorService(Func<string, Task<VolumeEjectResult>>? ejectHandler = null)
        : IVolumeMonitorService
    {
        public IReadOnlyList<VolumeInfo> ExternalVolumes => [];
        public bool HasSubscribers => VolumesChanged != null;
        public event Action? VolumesChanged;

        public bool IsExternalVolume(string path) => false;
        public Task<bool> EjectVolumeAsync(string volumePath) => Task.FromResult(true);

        public Task<VolumeEjectResult> EjectVolumeWithResultAsync(string volumePath)
            => ejectHandler != null ? ejectHandler(volumePath) : Task.FromResult(new VolumeEjectResult(true));

        public void RaiseVolumesChanged() => VolumesChanged?.Invoke();

        public void Dispose()
        {
        }
    }

    private sealed class ControlledDelayGate
    {
        private readonly object _gate = new();
        private readonly Queue<DelayWaiter> _pending = new();
        private TaskCompletionSource<DelayWaiter>? _nextWaiterSignal;

        public Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var waiter = new DelayWaiter(delay, cancellationToken);
            TaskCompletionSource<DelayWaiter>? signal = null;
            lock (_gate)
            {
                if (_nextWaiterSignal != null)
                {
                    signal = _nextWaiterSignal;
                    _nextWaiterSignal = null;
                }
                else
                {
                    _pending.Enqueue(waiter);
                }
            }
            signal?.TrySetResult(waiter);
            return waiter.Task;
        }

        public async Task<DelayWaiter> WaitForNextDelayAsync(TimeSpan? timeout = null)
        {
            Task<DelayWaiter> waitTask;
            lock (_gate)
            {
                if (_pending.Count > 0)
                    return _pending.Dequeue();
                _nextWaiterSignal = new TaskCompletionSource<DelayWaiter>(TaskCreationOptions.RunContinuationsAsynchronously);
                waitTask = _nextWaiterSignal.Task;
            }

            return await waitTask.WaitAsync(timeout ?? TestTimeout);
        }
    }

    private sealed class DelayWaiter
    {
        private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly CancellationTokenRegistration _registration;

        public DelayWaiter(TimeSpan delay, CancellationToken token)
        {
            Delay = delay;
            Token = token;
            _registration = token.Register(static state =>
            {
                var self = (DelayWaiter)state!;
                self._tcs.TrySetCanceled(self.Token);
            }, this);
        }

        public TimeSpan Delay { get; }
        public CancellationToken Token { get; }
        public Task Task => _tcs.Task;

        public void Complete()
        {
            _registration.Dispose();
            _tcs.TrySetResult();
        }
    }
}
