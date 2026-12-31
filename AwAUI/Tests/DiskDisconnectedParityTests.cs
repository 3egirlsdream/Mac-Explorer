using System;
using System.Collections.Generic;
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
public sealed class DiskDisconnectedParityTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task SelectedDisk_WhenMissingOnRefresh_StaysDisconnected_PreservesDetails_AndBlocksOpenAndEject()
    {
        var delayGate = new ControlledDelayGate();
        var internalDisk = CreateDisk(
            identity: "disk-root",
            path: "/",
            name: "Macintosh HD",
            totalBytes: 1_000_000_000,
            availableBytes: 500_000_000);
        var externalDisk = CreateDisk(
            identity: "disk-ext-work",
            path: "/Volumes/Work",
            name: "Work SSD",
            format: "exfat",
            totalBytes: 2_000_000_000,
            availableBytes: 1_200_000_000,
            connection: "USB",
            deviceIdentifier: "disk4s1",
            volumeUuid: "UUID-WORK-001",
            containerIdentifier: "disk4",
            deviceName: "Portable SSD",
            isExternal: true,
            canEject: true);

        var snapshots = new Queue<IReadOnlyList<DiskInfo>>(new IReadOnlyList<DiskInfo>[]
        {
            [internalDisk, externalDisk],
            [internalDisk]
        });

        var diskService = new FakeDiskInformationService(_ => Task.FromResult(snapshots.Dequeue()));
        var ejectedPaths = new List<string>();
        var volumeService = new FakeVolumeMonitorService(path =>
        {
            ejectedPaths.Add(path);
            return Task.FromResult(new VolumeEjectResult(true));
        });
        var navigatedPaths = new List<string>();

        var view = new DiskManagementView(
            fileList: null,
            navigate: navigatedPaths.Add,
            diskInfoService: diskService,
            volumeService: volumeService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();
        var firstDelay = await delayGate.WaitForNextDelayAsync();

        try
        {
            Assert.True(view.SelectDiskForTesting(externalDisk.Identity));
            Assert.Equal(externalDisk.Identity, view.SelectedIdentity);
            Assert.False(view.IsDisconnected);
            Assert.True(view.CanOpen);
            Assert.True(view.CanEject);

            var connectedList = view.BuildDiskListForTesting();
            var connectedSelectedRow = Assert.Single(FindDiskRows(connectedList), row => HasClass(row, "selected"));
            Assert.Equal(externalDisk.Identity, GetAttribute(connectedSelectedRow, "data-disk-identity"));

            var connectedDetail = view.BuildDetailPaneForTesting();
            Assert.Equal("connected", GetAttribute(connectedDetail, "data-disk-state"));
            Assert.Null(FindDisconnectedBanner(connectedDetail));
            Assert.NotNull(FindActionButton(connectedDetail, "open").OnClick);
            Assert.NotNull(FindActionButton(connectedDetail, "eject").OnClick);

            // External disk disappears on next refresh; internal disk remains mounted.
            await view.RefreshForTestingAsync(showProgress: false).WaitAsync(TestTimeout);

            Assert.Equal(2, diskService.CallCount);
            Assert.Single(view.DisksSnapshot);
            Assert.Equal(internalDisk.Identity, view.DisksSnapshot[0].Identity);

            // Must keep original selection as disconnected rather than switching to first mounted disk.
            Assert.Equal(externalDisk.Identity, view.SelectedIdentity);
            Assert.True(view.IsDisconnected);
            Assert.False(view.CanOpen);
            Assert.False(view.CanEject);
            Assert.NotNull(view.SelectedDiskSnapshot);
            Assert.Equal("Work SSD", view.SelectedDiskSnapshot!.Name);
            Assert.Equal("/Volumes/Work", view.SelectedDiskSnapshot.Path);
            Assert.Equal(1_200_000_000, view.SelectedDiskSnapshot.AvailableBytes);
            Assert.Equal("UUID-WORK-001", view.SelectedDiskSnapshot.VolumeUuid);

            // Left list must not mark any remaining disk as selected.
            var disconnectedList = view.BuildDiskListForTesting();
            var remainingRows = FindDiskRows(disconnectedList);
            Assert.Single(remainingRows);
            Assert.Equal(internalDisk.Identity, GetAttribute(remainingRows[0], "data-disk-identity"));
            Assert.DoesNotContain(remainingRows, row => HasClass(row, "selected"));

            // Right detail pane must preserve original details, show legacy disk.disconnected text, and disable Open/Eject.
            var disconnectedDetail = view.BuildDetailPaneForTesting();
            Assert.Equal(externalDisk.Identity, GetAttribute(disconnectedDetail, "data-selected-identity"));
            Assert.Equal("disconnected", GetAttribute(disconnectedDetail, "data-disk-state"));

            var banner = FindDisconnectedBanner(disconnectedDetail);
            Assert.NotNull(banner);
            Assert.Equal(LocalizationText.Get("disk.disconnected"), GetAttribute(banner!, "aria-label"));

            var renderedTitles = FindSpanTitles(disconnectedDetail);
            Assert.Contains("Work SSD", renderedTitles);
            Assert.Contains("exFAT", renderedTitles);
            Assert.Contains("/Volumes/Work", renderedTitles);
            Assert.Contains("USB", renderedTitles);

            var openBtn = FindActionButton(disconnectedDetail, "open");
            Assert.True(HasClass(openBtn, "disabled"));
            Assert.Null(openBtn.OnClick);
            Assert.Equal("true", GetAttribute(openBtn, "aria-disabled"));
            Assert.Equal("button", GetAttribute(openBtn, "role"));
            Assert.Null(openBtn.TabIndex);
            Assert.Null(openBtn.OnKeyDown);

            var ejectBtn = FindActionButton(disconnectedDetail, "eject");
            Assert.True(HasClass(ejectBtn, "disabled"));
            Assert.Null(ejectBtn.OnClick);
            Assert.Equal("true", GetAttribute(ejectBtn, "aria-disabled"));
            Assert.Equal("button", GetAttribute(ejectBtn, "role"));
            Assert.Null(ejectBtn.TabIndex);
            Assert.Null(ejectBtn.OnKeyDown);

            var moreItems = view.BuildMoreMenuItemsForTesting(externalDisk);
            Assert.Collection(moreItems,
                copyItem =>
                {
                    Assert.Equal("copy", GetAttribute(copyItem, "data-disk-action"));
                    Assert.IsType<Span>(Assert.Single(copyItem.Children));
                },
                utilityItem =>
                {
                    Assert.Equal("disk-utility", GetAttribute(utilityItem, "data-disk-action"));
                    Assert.IsType<Span>(Assert.Single(utilityItem.Children));
                });

            // Direct handler invocations must be guarded and must not trigger navigation, eject, extra queries, or error toasts.
            var existingToastIds = ToastManager.Snapshot().Select(t => t.Id).ToHashSet();
            view.OpenDiskForTesting(externalDisk);
            await view.EjectForTestingAsync(externalDisk).WaitAsync(TestTimeout);

            var addedToasts = ToastManager.Snapshot().Where(t => !existingToastIds.Contains(t.Id)).ToList();
            try
            {
                Assert.Empty(navigatedPaths);
                Assert.Empty(ejectedPaths);
                Assert.Equal(2, diskService.CallCount);
                Assert.Empty(addedToasts);
                Assert.Null(view.ErrorMessage);
            }
            finally
            {
                foreach (var toast in addedToasts)
                    ToastManager.Dismiss(toast.Id);
            }
        }
        finally
        {
            await CleanupAsync(view, firstDelay);
        }
    }

    [Fact]
    public async Task SelectedDisk_WhenAnotherDiskReusesSamePath_RemainsDisconnectedUntilUserSelectsRealRow()
    {
        var delayGate = new ControlledDelayGate();
        var internalDisk = CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 500_000_000);
        var originalExternal = CreateDisk(
            identity: "disk-ext-original",
            path: "/Volumes/SharedMount",
            name: "Original Archive",
            totalBytes: 2_000_000_000,
            availableBytes: 900_000_000,
            volumeUuid: "UUID-ORIG",
            isExternal: true,
            canEject: true);
        var replacementExternal = CreateDisk(
            identity: "disk-ext-replacement",
            path: "/Volumes/SharedMount",
            name: "Replacement Drive",
            totalBytes: 4_000_000_000,
            availableBytes: 3_100_000_000,
            volumeUuid: "UUID-NEW",
            isExternal: true,
            canEject: true);

        var currentSnapshot = new IReadOnlyList<DiskInfo>[]
        {
            [internalDisk, originalExternal],
            [internalDisk, replacementExternal],
            [internalDisk, replacementExternal],
            [internalDisk]
        };
        var call = 0;

        var diskService = new FakeDiskInformationService(_ =>
        {
            var idx = Math.Min(Interlocked.Increment(ref call) - 1, currentSnapshot.Length - 1);
            return Task.FromResult(currentSnapshot[idx]);
        });
        var ejectedPaths = new List<string>();
        var volumeService = new FakeVolumeMonitorService(path =>
        {
            ejectedPaths.Add(path);
            return Task.FromResult(new VolumeEjectResult(true));
        });
        var navigatedPaths = new List<string>();

        var view = new DiskManagementView(
            fileList: null,
            navigate: navigatedPaths.Add,
            diskInfoService: diskService,
            volumeService: volumeService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();
        var firstDelay = await delayGate.WaitForNextDelayAsync();

        try
        {
            Assert.True(view.SelectDiskForTesting(originalExternal.Identity));
            Assert.False(view.IsDisconnected);

            // Different identity mounts at the exact same path "/Volumes/SharedMount".
            await view.RefreshForTestingAsync(showProgress: false).WaitAsync(TestTimeout);

            Assert.True(view.IsDisconnected);
            Assert.Equal(originalExternal.Identity, view.SelectedIdentity);
            Assert.Equal("Original Archive", view.SelectedDiskSnapshot?.Name);
            Assert.Equal("UUID-ORIG", view.SelectedDiskSnapshot?.VolumeUuid);
            Assert.False(view.CanOpen);
            Assert.False(view.CanEject);

            var listWhenReused = view.BuildDiskListForTesting();
            var rowsWhenReused = FindDiskRows(listWhenReused);
            Assert.Equal(2, rowsWhenReused.Count);
            Assert.Contains(rowsWhenReused, r => GetAttribute(r, "data-disk-identity") == replacementExternal.Identity);
            Assert.DoesNotContain(rowsWhenReused, r => HasClass(r, "selected"));

            var detailWhenReused = view.BuildDetailPaneForTesting();
            Assert.Equal(originalExternal.Identity, GetAttribute(detailWhenReused, "data-selected-identity"));
            Assert.Equal("disconnected", GetAttribute(detailWhenReused, "data-disk-state"));
            Assert.NotNull(FindDisconnectedBanner(detailWhenReused));
            Assert.Null(FindActionButton(detailWhenReused, "open").OnClick);
            Assert.Null(FindActionButton(detailWhenReused, "eject").OnClick);

            // Neither the old disk nor the unselected replacement can be opened or ejected while disconnected.
            var existingToastIds = ToastManager.Snapshot().Select(t => t.Id).ToHashSet();
            view.OpenDiskForTesting(originalExternal);
            view.OpenDiskForTesting(replacementExternal);
            await view.EjectForTestingAsync(originalExternal).WaitAsync(TestTimeout);
            await view.EjectForTestingAsync(replacementExternal).WaitAsync(TestTimeout);

            var addedToasts = ToastManager.Snapshot().Where(t => !existingToastIds.Contains(t.Id)).ToList();
            try
            {
                Assert.Empty(navigatedPaths);
                Assert.Empty(ejectedPaths);
                Assert.Equal(2, diskService.CallCount);
                Assert.Empty(addedToasts);
            }
            finally
            {
                foreach (var toast in addedToasts)
                    ToastManager.Dismiss(toast.Id);
            }

            // Explicit user selection of the real replacement row clears disconnected state and restores actions.
            Assert.True(view.SelectDiskForTesting(replacementExternal.Identity));
            Assert.False(view.IsDisconnected);
            Assert.Equal(replacementExternal.Identity, view.SelectedIdentity);
            Assert.Equal("Replacement Drive", view.SelectedDiskSnapshot?.Name);
            Assert.Equal("UUID-NEW", view.SelectedDiskSnapshot?.VolumeUuid);
            Assert.True(view.CanOpen);
            Assert.True(view.CanEject);

            var listAfterReselect = view.BuildDiskListForTesting();
            var selectedAfterReselect = Assert.Single(FindDiskRows(listAfterReselect), r => HasClass(r, "selected"));
            Assert.Equal(replacementExternal.Identity, GetAttribute(selectedAfterReselect, "data-disk-identity"));

            var detailAfterReselect = view.BuildDetailPaneForTesting();
            Assert.Equal(replacementExternal.Identity, GetAttribute(detailAfterReselect, "data-selected-identity"));
            Assert.Equal("connected", GetAttribute(detailAfterReselect, "data-disk-state"));
            Assert.Null(FindDisconnectedBanner(detailAfterReselect));
            Assert.NotNull(FindActionButton(detailAfterReselect, "open").OnClick);
            Assert.NotNull(FindActionButton(detailAfterReselect, "eject").OnClick);

            view.OpenDiskForTesting();
            Assert.Equal(new[] { "/Volumes/SharedMount" }, navigatedPaths);

            // Ejecting the newly selected real disk passes the revalidation guard and ejects once.
            var preEjectToastIds = ToastManager.Snapshot().Select(t => t.Id).ToHashSet();
            try
            {
                await view.EjectForTestingAsync(replacementExternal).WaitAsync(TestTimeout);
                Assert.Equal(new[] { "/Volumes/SharedMount" }, ejectedPaths);

                // Post-eject refresh no longer includes replacementExternal -> becomes disconnected cleanly.
                Assert.True(view.IsDisconnected);
                Assert.Equal(replacementExternal.Identity, view.SelectedIdentity);
            }
            finally
            {
                foreach (var toast in ToastManager.Snapshot().Where(t => !preEjectToastIds.Contains(t.Id)))
                    ToastManager.Dismiss(toast.Id);
            }
        }
        finally
        {
            await CleanupAsync(view, firstDelay);
        }
    }

    [Fact]
    public async Task DisconnectedDisk_WhenOriginalIdentityReappears_ClearsDisconnectedAndUpdatesSnapshot()
    {
        var delayGate = new ControlledDelayGate();
        var internalDisk = CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 500_000_000);
        var originalV1 = CreateDisk(
            identity: "disk-ext-studio",
            path: "/Volumes/Studio",
            name: "Studio",
            totalBytes: 2_000_000_000,
            availableBytes: 400_000_000,
            isExternal: true,
            canEject: true);
        var originalV2 = CreateDisk(
            identity: "disk-ext-studio",
            path: "/Volumes/Studio",
            name: "Studio Reconnected",
            totalBytes: 2_000_000_000,
            availableBytes: 750_000_000,
            isExternal: true,
            canEject: true);

        var snapshots = new Queue<IReadOnlyList<DiskInfo>>(new IReadOnlyList<DiskInfo>[]
        {
            [internalDisk, originalV1],
            [internalDisk],
            [internalDisk, originalV2]
        });

        var diskService = new FakeDiskInformationService(_ => Task.FromResult(snapshots.Dequeue()));
        var navigatedPaths = new List<string>();
        var view = new DiskManagementView(
            fileList: null,
            navigate: navigatedPaths.Add,
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();
        var firstDelay = await delayGate.WaitForNextDelayAsync();

        try
        {
            Assert.True(view.SelectDiskForTesting(originalV1.Identity));
            Assert.Equal(400_000_000, view.SelectedDiskSnapshot?.AvailableBytes);

            // Disconnect on refresh #2.
            await view.RefreshForTestingAsync(showProgress: false).WaitAsync(TestTimeout);
            Assert.True(view.IsDisconnected);
            Assert.Equal(originalV1.Identity, view.SelectedIdentity);
            Assert.Equal("Studio", view.SelectedDiskSnapshot?.Name);
            Assert.Equal(400_000_000, view.SelectedDiskSnapshot?.AvailableBytes);
            Assert.False(view.CanOpen);
            Assert.False(view.CanEject);

            // Same identity reconnects on refresh #3 with updated name and available space.
            await view.RefreshForTestingAsync(showProgress: false).WaitAsync(TestTimeout);
            Assert.False(view.IsDisconnected);
            Assert.Equal(originalV1.Identity, view.SelectedIdentity);
            Assert.Equal("Studio Reconnected", view.SelectedDiskSnapshot?.Name);
            Assert.Equal(750_000_000, view.SelectedDiskSnapshot?.AvailableBytes);
            Assert.True(view.CanOpen);
            Assert.True(view.CanEject);

            var list = view.BuildDiskListForTesting();
            var selectedRow = Assert.Single(FindDiskRows(list), r => HasClass(r, "selected"));
            Assert.Equal(originalV1.Identity, GetAttribute(selectedRow, "data-disk-identity"));

            var detail = view.BuildDetailPaneForTesting();
            Assert.Equal("connected", GetAttribute(detail, "data-disk-state"));
            Assert.Null(FindDisconnectedBanner(detail));
            Assert.Contains("Studio Reconnected", FindSpanTitles(detail));
            Assert.NotNull(FindActionButton(detail, "open").OnClick);
            Assert.NotNull(FindActionButton(detail, "eject").OnClick);

            view.OpenDiskForTesting();
            Assert.Equal(new[] { "/Volumes/Studio" }, navigatedPaths);
        }
        finally
        {
            await CleanupAsync(view, firstDelay);
        }
    }

    [Fact]
    public async Task DisconnectedDisk_WhenAllDisksDisappear_PreservesSnapshotInsteadOfEmptyState()
    {
        var delayGate = new ControlledDelayGate();
        var onlyDisk = CreateDisk(
            identity: "disk-only",
            path: "/Volumes/Solo",
            name: "Solo Disk",
            totalBytes: 1_000_000_000,
            availableBytes: 250_000_000,
            isExternal: true,
            canEject: true);

        var snapshots = new Queue<IReadOnlyList<DiskInfo>>(new IReadOnlyList<DiskInfo>[]
        {
            [onlyDisk],
            []
        });

        var diskService = new FakeDiskInformationService(_ => Task.FromResult(snapshots.Dequeue()));
        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();
        var firstDelay = await delayGate.WaitForNextDelayAsync();

        try
        {
            Assert.Equal(onlyDisk.Identity, view.SelectedIdentity);
            Assert.False(view.IsDisconnected);

            await view.RefreshForTestingAsync(showProgress: false).WaitAsync(TestTimeout);

            Assert.Empty(view.DisksSnapshot);
            Assert.True(view.IsDisconnected);
            Assert.Equal(onlyDisk.Identity, view.SelectedIdentity);
            Assert.Equal("Solo Disk", view.SelectedDiskSnapshot?.Name);
            Assert.False(view.CanOpen);
            Assert.False(view.CanEject);

            var detail = view.BuildDetailPaneForTesting();
            Assert.Equal(onlyDisk.Identity, GetAttribute(detail, "data-selected-identity"));
            Assert.Equal("disconnected", GetAttribute(detail, "data-disk-state"));
            Assert.NotNull(FindDisconnectedBanner(detail));
            Assert.Contains("Solo Disk", FindSpanTitles(detail));
        }
        finally
        {
            await CleanupAsync(view, firstDelay);
        }
    }

    [Fact]
    public async Task PeriodicFiveSecondRefresh_TransitionsToDisconnected_AndUnmountDropsLateReconnect()
    {
        var delayGate = new ControlledDelayGate();
        var lateRefreshStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateReconnectGate = new TaskCompletionSource<IReadOnlyList<DiskInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);

        var internalDisk = CreateDisk("disk-root", "/", "Macintosh HD", totalBytes: 1_000_000_000, availableBytes: 500_000_000);
        var externalDisk = CreateDisk("disk-ext", "/Volumes/Data", "Data", totalBytes: 1_000_000_000, availableBytes: 300_000_000, isExternal: true, canEject: true);
        var reconnectedExternal = CreateDisk("disk-ext", "/Volumes/Data", "Data", totalBytes: 1_000_000_000, availableBytes: 450_000_000, isExternal: true, canEject: true);

        var diskService = new FakeDiskInformationService((callIndex, ct) =>
        {
            if (callIndex == 1)
                return Task.FromResult<IReadOnlyList<DiskInfo>>([internalDisk, externalDisk]);
            if (callIndex == 2)
                return Task.FromResult<IReadOnlyList<DiskInfo>>([internalDisk]);

            lateRefreshStarted.TrySetResult(ct);
            return lateReconnectGate.Task;
        });

        var view = new DiskManagementView(
            fileList: null,
            navigate: _ => { },
            diskInfoService: diskService,
            delayAsync: delayGate.DelayAsync,
            uiPostOverride: static action => action());

        view.MountForTesting();
        var firstDelay = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(TimeSpan.FromSeconds(5), firstDelay.Delay);
        Assert.True(view.SelectDiskForTesting(externalDisk.Identity));

        // 5s periodic tick observes externalDisk missing -> transitions cleanly to disconnected.
        firstDelay.Complete();
        var secondDelay = await delayGate.WaitForNextDelayAsync();
        Assert.Equal(2, diskService.CallCount);
        Assert.True(view.IsDisconnected);
        Assert.Equal(externalDisk.Identity, view.SelectedIdentity);
        Assert.Equal(300_000_000, view.SelectedDiskSnapshot?.AvailableBytes);

        // Next 5s tick starts an in-flight refresh, then view unmounts before it resolves.
        secondDelay.Complete();
        var inFlightToken = await lateRefreshStarted.Task.WaitAsync(TestTimeout);
        var pollLoop = view.PollLoopTaskForTesting;

        view.UnmountForTesting();
        Assert.True(inFlightToken.IsCancellationRequested);
        Assert.False(view.IsListening);

        // Late reconnect result arriving after unmount must be dropped.
        lateReconnectGate.SetResult([internalDisk, reconnectedExternal]);
        if (pollLoop != null)
            await pollLoop.WaitAsync(TestTimeout);

        Assert.True(view.IsDisconnected);
        Assert.Equal(externalDisk.Identity, view.SelectedIdentity);
        Assert.Equal(300_000_000, view.SelectedDiskSnapshot?.AvailableBytes);
    }

    private static async Task CleanupAsync(DiskManagementView view, DelayWaiter activeDelay)
    {
        var pollLoop = view.PollLoopTaskForTesting;
        view.UnmountForTesting();
        Assert.True(activeDelay.Token.IsCancellationRequested);
        if (pollLoop != null)
            await pollLoop.WaitAsync(TestTimeout);
    }

    private static List<Div> FindDiskRows(Div listRoot)
        => EnumerateNodes(listRoot)
            .OfType<Div>()
            .Where(div => HasClass(div, "disk-row"))
            .ToList();

    private static Div? FindDisconnectedBanner(Div detailRoot)
        => EnumerateNodes(detailRoot)
            .OfType<Div>()
            .FirstOrDefault(div => HasClass(div, "disk-disconnected-banner"));

    private static Div FindActionButton(Div detailRoot, string action)
        => Assert.Single(
            EnumerateNodes(detailRoot).OfType<Div>(),
            div => GetAttribute(div, "data-disk-action") == action);

    private static List<string> FindSpanTitles(Div root)
        => EnumerateNodes(root)
            .OfType<Span>()
            .Select(span => GetAttribute(span, "title"))
            .Where(title => !string.IsNullOrEmpty(title))
            .Cast<string>()
            .ToList();

    private static IEnumerable<Node> EnumerateNodes(Node root)
    {
        yield return root;
        if (root is Div div)
        {
            foreach (var child in div.Children)
            {
                foreach (var descendant in EnumerateNodes(child))
                    yield return descendant;
            }
        }
        else if (root is AwBackdropGlassSurface glass && glass.Child != null)
        {
            foreach (var descendant in EnumerateNodes(glass.Child))
                yield return descendant;
        }
    }

    private static bool HasClass(Div div, string className)
        => !string.IsNullOrWhiteSpace(div.Class.ToString())
           && div.Class.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(className, StringComparer.Ordinal);

    private static string? GetAttribute(Div div, string key)
        => div.Attributes[key]?.ToString();

    private static string? GetAttribute(Span span, string key)
        => span.Attributes[key]?.ToString();

    private static DiskInfo CreateDisk(
        string identity,
        string path,
        string name,
        long totalBytes,
        long availableBytes,
        string format = "apfs",
        string? connection = null,
        string? deviceIdentifier = null,
        string? volumeUuid = null,
        string? containerIdentifier = null,
        string? deviceName = null,
        bool isExternal = false,
        bool canEject = false) => new()
        {
            Identity = identity,
            Path = path,
            Name = name,
            Format = format,
            Connection = connection,
            DeviceIdentifier = deviceIdentifier,
            VolumeUuid = volumeUuid,
            ContainerIdentifier = containerIdentifier,
            DeviceName = deviceName,
            TotalBytes = totalBytes,
            FreeBytes = availableBytes,
            AvailableBytes = availableBytes,
            IsReadOnly = path == "/",
            IsExternal = isExternal,
            CanEject = canEject
        };

    private sealed class FakeDiskInformationService : IDiskInformationService
    {
        private readonly Func<int, CancellationToken, Task<IReadOnlyList<DiskInfo>>> _handler;
        private int _callCount;

        public FakeDiskInformationService(Func<CancellationToken, Task<IReadOnlyList<DiskInfo>>> handler)
            : this((_, ct) => handler(ct))
        {
        }

        public FakeDiskInformationService(Func<int, CancellationToken, Task<IReadOnlyList<DiskInfo>>> handler)
            => _handler = handler;

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<IReadOnlyList<DiskInfo>> GetMountedDisksAsync(CancellationToken cancellationToken)
        {
            var index = Interlocked.Increment(ref _callCount);
            return _handler(index, cancellationToken);
        }
    }

    private sealed class FakeVolumeMonitorService(Func<string, Task<VolumeEjectResult>>? ejectHandler = null)
        : IVolumeMonitorService
    {
        public IReadOnlyList<VolumeInfo> ExternalVolumes => [];
        public event Action? VolumesChanged
        {
            add { }
            remove { }
        }

        public bool IsExternalVolume(string path) => false;
        public Task<bool> EjectVolumeAsync(string volumePath) => Task.FromResult(true);

        public Task<VolumeEjectResult> EjectVolumeWithResultAsync(string volumePath)
            => ejectHandler != null ? ejectHandler(volumePath) : Task.FromResult(new VolumeEjectResult(true));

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
