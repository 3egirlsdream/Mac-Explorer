using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Platform;
using MacExplorer.AwAUI.Platform.Windows;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using Xunit;
using AwWindow = global::AwAUI.UI.Window;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class WinDeliveryTests : IDisposable
{
    private readonly string _tempDir;

    public WinDeliveryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"FKFinder.WinDeliveryTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void MessageMap_ClassifiesLeftClickRightClickAndMenuItems_WithoutConflictingWithResidentTray()
    {
        // Single left-click and keyboard select open/toggle File Delivery flyout.
        Assert.Equal(AwWindowsTrayAction.OpenMainWindow,
            AwWindowsFileDeliveryMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmLButtonUp)));
        Assert.Equal(AwWindowsTrayAction.OpenMainWindow,
            AwWindowsFileDeliveryMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.NinKeySelect)));

        // Double-click is ignored so fast clicks do not double-toggle.
        Assert.Equal(AwWindowsTrayAction.None,
            AwWindowsFileDeliveryMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmLButtonDblClk)));

        // Right-click & context menu open the 3-item popup menu.
        Assert.Equal(AwWindowsTrayAction.ShowContextMenu,
            AwWindowsFileDeliveryMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmRButtonUp)));
        Assert.Equal(AwWindowsTrayAction.ShowContextMenu,
            AwWindowsFileDeliveryMessageMap.ClassifyTrayCallbackMessage(new IntPtr(AwWindowsTrayMessageMap.WmContextMenu)));

        // High-word icon ID packed into lParam still routes cleanly.
        var packedClick = new IntPtr(((int)AwWindowsFileDeliveryMessageMap.TrayIconId << 16) | (int)AwWindowsTrayMessageMap.WmLButtonUp);
        Assert.Equal(AwWindowsTrayAction.OpenMainWindow,
            AwWindowsFileDeliveryMessageMap.ClassifyTrayCallbackMessage(packedClick));

        // Right-click 3 menu items map to delivery-specific actions.
        Assert.Equal(AwWindowsFileDeliveryTrayAction.TogglePanel,
            AwWindowsFileDeliveryMessageMap.ClassifyMenuCommand(AwWindowsTrayMessageMap.CmdOpen));
        Assert.Equal(AwWindowsFileDeliveryTrayAction.ToggleDropShelf,
            AwWindowsFileDeliveryMessageMap.ClassifyMenuCommand(AwWindowsTrayMessageMap.CmdNewWindow));
        Assert.Equal(AwWindowsFileDeliveryTrayAction.OpenMainWindow,
            AwWindowsFileDeliveryMessageMap.ClassifyMenuCommand(AwWindowsTrayMessageMap.CmdQuit));
        Assert.Equal(AwWindowsFileDeliveryTrayAction.None,
            AwWindowsFileDeliveryMessageMap.ClassifyMenuCommand(0));
        Assert.Equal(AwWindowsFileDeliveryTrayAction.None,
            AwWindowsFileDeliveryMessageMap.ClassifyMenuCommand(9999));

        // Independent tray class name and icon ID never conflict with resident tray.
        var deliveryClass = AwWindowsFileDeliveryMessageMap.BuildWindowClassName(4321);
        Assert.NotEqual($"{AwWindowsFileDeliveryMessageMap.ResidentTrayWindowClassPrefix}.4321", deliveryClass);
        Assert.Equal("MacExplorer.AwAUI.FileDeliveryTrayWindow.4321", deliveryClass);
        Assert.NotEqual(1u, AwWindowsFileDeliveryMessageMap.TrayIconId);
    }

    [Fact]
    public void MessageMap_ResolveLabels_PopulatesThreeMenuItemsTooltipAndTruncatesLongNames()
    {
        var labels = AwWindowsFileDeliveryMessageMap.ResolveLabels(
            key => key switch
            {
                "app.delivery" => "文件速递 · {0}",
                _ => key
            },
            () => "MExplorer");

        Assert.Equal("文件速递 · MExplorer", labels.Tooltip);
        Assert.Equal("打开文件速递", labels.OpenText);
        Assert.Equal("显示/隐藏边缘悬浮拖放舱", labels.NewWindowText);
        Assert.Equal("打开 MExplorer 主窗口", labels.QuitText);

        var longBrand = new string('W', 200);
        var truncated = AwWindowsFileDeliveryMessageMap.ResolveLabels(null, () => longBrand);
        Assert.Equal(AwWindowsTrayMessageMap.MaxTooltipLength, truncated.Tooltip.Length);
    }

    [Fact]
    public void TrayHost_LifecycleLanguageRefreshAndActionRouting_WorkWithoutRealWin32()
    {
        var backend = new FakeTrayBackend();
        var lang = new FakeLanguageHub();
        var clicked = 0;
        var shelfToggled = 0;
        var mainOpened = 0;

        using var host = new AwWindowsFileDeliveryTrayHost(
            backend,
            lang.Get,
            static () => "MExplorer",
            lang.Subscribe,
            lang.Unsubscribe);

        host.Clicked += () => clicked++;
        host.ToggleDropShelfRequested += () => shelfToggled++;
        host.OpenMainWindowRequested += () => mainOpened++;

        // Lazy before Show().
        Assert.False(host.IsVisible);
        Assert.Equal(0, backend.ShowCount);
        Assert.Equal(0, lang.ActiveSubscribers);

        // Idempotent Show().
        Assert.True(host.Show());
        Assert.True(host.Show());
        Assert.True(host.IsVisible);
        Assert.Equal(1, backend.ShowCount);
        Assert.Equal(1, lang.ActiveSubscribers);

        // All three tray actions route cleanly.
        backend.SimulateAction(AwWindowsTrayAction.OpenMainWindow);
        backend.SimulateAction(AwWindowsTrayAction.OpenNewWindow);
        backend.SimulateAction(AwWindowsTrayAction.Quit);
        Assert.Equal(1, clicked);
        Assert.Equal(1, shelfToggled);
        Assert.Equal(1, mainOpened);

        // Language change updates visible tray tooltip/menu labels.
        lang.SetEnglish();
        Assert.Equal(1, backend.UpdateCount);
        Assert.Equal("File Delivery · MExplorer", backend.LastLabels.Tooltip);

        // Hide unsubscribes language and ignores late backend events.
        host.Hide();
        Assert.False(host.IsVisible);
        Assert.Equal(1, backend.HideCount);
        Assert.Equal(0, lang.ActiveSubscribers);

        backend.SimulateAction(AwWindowsTrayAction.OpenMainWindow);
        Assert.Equal(1, clicked);

        // Re-show works cleanly; backend failure rolls back language subscription.
        backend.ShowResult = false;
        Assert.False(host.Show());
        Assert.False(host.IsVisible);
        Assert.Equal(0, lang.ActiveSubscribers);

        // Synchronous Dispose() triggered from a tray callback cleans up safely.
        backend.ShowResult = true;
        Assert.True(host.Show());
        var disposeCallbackCount = 0;
        host.OpenMainWindowRequested += () =>
        {
            disposeCallbackCount++;
            host.Dispose();
        };
        backend.SimulateAction(AwWindowsTrayAction.Quit);
        Assert.Equal(1, disposeCallbackCount);
        Assert.False(host.IsVisible);
        Assert.Equal(1, backend.DisposeCount);
        Assert.Equal(0, lang.ActiveSubscribers);
    }

    [Fact]
    public void Placement_ComputesFlyoutBottomRightAndDropShelfRightEdgeUpperThird_AcrossDpiAndMonitors()
    {
        var work1080 = new BrowserWindowRect(0, 0, 1920, 1040);

        // 1x DPI flyout: bottom-right with 12 DIP margin.
        var (fx1, fy1) = AwWindowsFileDeliveryPlacement.ComputeFlyoutPosition(work1080, 1.0, 620, 438);
        Assert.Equal(1920 - 620 - 12, fx1);
        Assert.Equal(1040 - 438 - 12, fy1);

        // 1.5x DPI flyout: scaled dimensions & margin.
        var (fx15, fy15) = AwWindowsFileDeliveryPlacement.ComputeFlyoutPosition(work1080, 1.5, 620, 438);
        Assert.Equal(1920 - Math.Round(620 * 1.5) - Math.Round(12 * 1.5), fx15);
        Assert.Equal(1040 - Math.Round(438 * 1.5) - Math.Round(12 * 1.5), fy15);

        // 1x DPI edge drop shelf: right edge, upper third.
        var (dx1, dy1) = AwWindowsFileDeliveryPlacement.ComputeEdgeDropShelfPosition(work1080, 1.0, 240, 170);
        Assert.Equal(1920 - 240 - 12, dx1);
        Assert.Equal(Math.Floor((1040 - 170) / 3.0), dy1);

        // Offset secondary monitor & tiny work area clamping.
        var tinyMonitor = new BrowserWindowRect(-800, 100, 500, 300);
        var (fxClamp, fyClamp) = AwWindowsFileDeliveryPlacement.ComputeFlyoutPosition(tinyMonitor, 1.0, 620, 438);
        Assert.Equal(-800 + 12, fxClamp);
        Assert.Equal(100 + 12, fyClamp);

        var (dxClamp, dyClamp) = AwWindowsFileDeliveryPlacement.ComputeEdgeDropShelfPosition(tinyMonitor, 1.0, 0, 0);
        Assert.Equal(-800 + 500 - 240 - 12, dxClamp);
        Assert.Equal(100 + Math.Floor((300 - 140) / 3.0), dyClamp);
    }

    [Fact]
    public void DropSurface_ExtractsDeduplicatesHoverStatesAndStagesFilesWithoutAlteringDisk()
    {
        var prevAccess = FeatureAccess.Current;
        FeatureAccess.Current = null;
        try
        {
            var fileA = Path.Combine(_tempDir, "report.txt");
            var dirB = Path.Combine(_tempDir, "FolderB");
            File.WriteAllText(fileA, "original-content");
            Directory.CreateDirectory(dirB);
            var missing = Path.Combine(_tempDir, "missing.txt");

            var settings = new InMemorySettingsService();
            using var delivery = new FileDeliveryService(settings, new FakeFileTagService());
            var dropView = new FileDeliveryDropView(delivery);
            var canAccept = true;
            var surface = new AwWindowsFileDeliveryDropSurface(
                dropView,
                () => canAccept,
                paths =>
                {
                    delivery.StagePaths(paths);
                    return paths.Length > 0;
                });

            // Valid files + missing + duplicate + relative path.
            var data = new DataTransfer
            {
                Files =
                [
                    new LocalDragStorageFile(fileA),
                    new LocalDragStorageFile(fileA),
                    new LocalDragStorageFile(dirB),
                    new LocalDragStorageFile(missing),
                    new LocalDragStorageFile("relative/path.txt")
                ]
            };

            var extracted = AwWindowsFileDeliveryDropExtractor.ExtractLocalPaths(data);
            Assert.Equal(2, extracted.Length);
            Assert.Contains(fileA, extracted);
            Assert.Contains(dirB, extracted);

            // DragOver highlights surface and reports Copy.
            Assert.Equal(DragDropEffects.Copy, surface.EvaluateDragOver(data));
            Assert.True(dropView.IsDropHovered);

            // DragLeave clears highlight.
            surface.HandleDragLeave();
            Assert.False(dropView.IsDropHovered);

            // Drop clears highlight, stages paths, and preserves files on disk.
            Assert.Equal(DragDropEffects.Copy, surface.EvaluateDragOver(data));
            Assert.Equal(DragDropEffects.Copy, surface.HandleDropData(data));
            Assert.False(dropView.IsDropHovered);
            Assert.Equal(2, delivery.StagedPaths.Count);
            Assert.Contains(fileA, delivery.StagedPaths);
            Assert.Contains(dirB, delivery.StagedPaths);

            // Clearing staging never deletes or alters original files on disk.
            delivery.ClearStaging();
            Assert.Empty(delivery.StagedPaths);
            Assert.True(File.Exists(fileA));
            Assert.Equal("original-content", File.ReadAllText(fileA));
            Assert.True(Directory.Exists(dirB));

            // Denied permission rejects DragOver and Drop.
            canAccept = false;
            Assert.Equal(DragDropEffects.None, surface.EvaluateDragOver(data));
            Assert.False(dropView.IsDropHovered);
            Assert.Equal(DragDropEffects.None, surface.HandleDropData(data));
            Assert.Empty(delivery.StagedPaths);

            // Custom internal drag payload extraction works too (used for Windows internal drags).
            canAccept = true;
            var customData = new DataTransfer();
            customData.Custom[FileDragService.CustomPathsFormat] = System.Text.Encoding.UTF8.GetBytes($"{fileA}\0{missing}");
            Assert.Equal(DragDropEffects.Copy, surface.HandleDropData(customData));
            Assert.Single(delivery.StagedPaths);
            Assert.Equal(fileA, delivery.StagedPaths[0]);
        }
        finally
        {
            FeatureAccess.Current = prevAccess;
        }
    }

    [Fact]
    public async Task Controller_SwitchLifecycleTrayActionsFlyoutAndDropShelf_EndToEnd()
    {
        var prevAccess = FeatureAccess.Current;
        FeatureAccess.Current = null;
        try
        {
            var settings = new InMemorySettingsService();
            using var delivery = new FileDeliveryService(settings, new FakeFileTagService());
            delivery.Enabled = false;

            var factory = new FakeHostFactory();
            var mainOpened = 0;

            using var controller = new AwWindowsFileDeliveryController(
                new EmptyServiceProvider(),
                delivery,
                factory,
                openMainWindow: () => mainOpened++,
                isPlatformSupported: () => true,
                dispatchUi: static a => a(),
                invokeUiAsync: static f => f());

            controller.Initialize();

            // Disabled at startup -> lazy, zero tray or window creation.
            Assert.True(controller.IsInitialized);
            Assert.False(controller.IsTrayVisible);
            Assert.Equal(0, factory.TrayCreatedCount);
            Assert.Equal(0, factory.PopoverCreatedCount);
            Assert.Equal(0, factory.DropCreatedCount);

            // Enable -> tray created & shown; popover/drop still lazy.
            delivery.Enabled = true;
            Assert.True(controller.IsTrayVisible);
            Assert.Equal(1, factory.TrayCreatedCount);
            Assert.Equal(0, factory.PopoverCreatedCount);
            Assert.Equal(0, factory.DropCreatedCount);

            // Tray left-click toggles popover open -> ResumeAsync called.
            factory.LastTray!.SimulateClick();
            Assert.True(controller.IsPopoverVisible);
            Assert.Equal(1, factory.PopoverCreatedCount);
            Assert.Equal(1, factory.LastPopover!.ShowCount);
            Assert.Equal(1, factory.LastPopover.ResumeCount);

            // Tray left-click again hides & suspends popover.
            factory.LastTray.SimulateClick();
            Assert.False(controller.IsPopoverVisible);
            Assert.Equal(1, factory.LastPopover.HideCount);
            Assert.Equal(1, factory.LastPopover.SuspendCount);

            // ShowPanelAsync reopens popover; DismissRequested (Escape) hides & suspends it.
            await controller.ShowPanelAsync();
            Assert.True(controller.IsPopoverVisible);
            Assert.Equal(2, factory.LastPopover.ResumeCount);

            factory.LastPopover.SimulateDismissRequested();
            Assert.False(controller.IsPopoverVisible);
            Assert.Equal(2, factory.LastPopover.SuspendCount);

            // Tray right-click item 2 toggles non-activating edge drop shelf.
            factory.LastTray.SimulateToggleDropShelf();
            Assert.True(controller.IsDropShelfVisible);
            Assert.Equal(1, factory.DropCreatedCount);
            Assert.False(factory.LastDrop!.ShowActivated);
            Assert.False(factory.LastDrop.CanActivate);
            Assert.True(factory.LastDrop.Topmost);
            Assert.False(factory.LastDrop.ShowInTaskbar);

            // Dropping file onto shelf stages it into FileDeliveryService.
            var droppedFile = Path.Combine(_tempDir, "staged.pdf");
            File.WriteAllText(droppedFile, "pdf");
            Assert.True(factory.LastDrop.SimulateDrop([droppedFile]));
            Assert.Single(delivery.StagedPaths);
            Assert.Equal(droppedFile, delivery.StagedPaths[0]);

            // Toggling shelf again hides it.
            factory.LastTray.SimulateToggleDropShelf();
            Assert.False(controller.IsDropShelfVisible);

            // Tray right-click item 3 opens main window.
            factory.LastTray.SimulateOpenMainWindow();
            Assert.Equal(1, mainOpened);

            // Reopen both popover and shelf, then turn Enabled off -> full release.
            await controller.ShowPanelAsync();
            factory.LastTray.SimulateToggleDropShelf();
            Assert.True(controller.IsPopoverVisible);
            Assert.True(controller.IsDropShelfVisible);

            var oldTray = factory.LastTray;
            var oldPopover = factory.LastPopover;
            var oldDrop = factory.LastDrop;

            delivery.Enabled = false;
            Assert.False(controller.IsTrayVisible);
            Assert.False(controller.IsPopoverVisible);
            Assert.False(controller.IsDropShelfVisible);
            Assert.True(oldTray.Disposed);
            Assert.True(oldPopover.Disposed);
            Assert.True(oldDrop.Disposed);

            // Re-enabling recreates a clean tray instance.
            delivery.Enabled = true;
            Assert.True(controller.IsTrayVisible);
            Assert.Equal(2, factory.TrayCreatedCount);
        }
        finally
        {
            FeatureAccess.Current = prevAccess;
        }
    }

    [Fact]
    public async Task Controller_PermissionGatingRevocationAndDragDeferral_BehaveSafely()
    {
        var prevAccess = FeatureAccess.Current;
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var trialStore = new FakeTrialStore(time.GetUtcNow(), time.GetUtcNow().AddHours(168));
        using var access = new FeatureAccessService(subscription: null, store: trialStore, enabled: true, time: time);
        await access.StartAsync();
        FeatureAccess.Current = access;

        var upgradesRequested = new List<PremiumFeature>();
        void OnUpgrade(PremiumFeature feature) => upgradesRequested.Add(feature);
        FeatureAccess.UpgradeRequested += OnUpgrade;

        try
        {
            var settings = new InMemorySettingsService();
            using var delivery = new FileDeliveryService(settings, new FakeFileTagService());
            delivery.Enabled = true;

            var factory = new FakeHostFactory();
            Action<bool>? dragHandler = null;
            using var controller = new AwWindowsFileDeliveryController(
                new EmptyServiceProvider(),
                delivery,
                factory,
                isPlatformSupported: () => true,
                dispatchUi: static a => a(),
                invokeUiAsync: static f => f(),
                subscribeDragState: h => dragHandler += h,
                unsubscribeDragState: h => dragHandler -= h,
                getActiveDragWindow: static () => null);

            controller.Initialize();
            await controller.ShowPanelAsync();
            controller.ShowDropWindow();
            Assert.True(controller.IsPopoverVisible);
            Assert.True(controller.IsDropShelfVisible);

            // Dragging from another window does NOT mark popover as dragging.
            factory.LastPopover!.MatchNullDragWindow = false;
            dragHandler?.Invoke(true);
            dragHandler?.Invoke(false);
            Assert.True(controller.IsPopoverVisible);

            // Start drag from popover: revocation while dragging must defer hiding until drag ends.
            factory.LastPopover.MatchNullDragWindow = true;
            dragHandler?.Invoke(true);
            time.Advance(TimeSpan.FromDays(10));
            access.Refresh();
            Assert.False(FeatureAccess.CanUse(PremiumFeature.FileDelivery));
            Assert.True(controller.IsPopoverVisible);
            Assert.True(controller.IsDropShelfVisible);

            // Ending drag immediately hides both popover and drop shelf.
            dragHandler?.Invoke(false);
            Assert.False(controller.IsPopoverVisible);
            Assert.False(controller.IsDropShelfVisible);

            // While unauthorized: ShowPopover triggers UpgradeRequested, ShowPanelAsync throws, drop shelf & drops are rejected.
            controller.ShowPopover();
            Assert.Contains(PremiumFeature.FileDelivery, upgradesRequested);
            Assert.False(controller.IsPopoverVisible);

            await Assert.ThrowsAsync<FeatureAccessDeniedException>(() => controller.ShowPanelAsync());

            controller.ToggleDropShelf();
            Assert.False(controller.IsDropShelfVisible);

            var file = Path.Combine(_tempDir, "denied.txt");
            File.WriteAllText(file, "x");
            Assert.False(controller.OnFilesDropped([file]));
            Assert.Empty(delivery.StagedPaths);
        }
        finally
        {
            FeatureAccess.UpgradeRequested -= OnUpgrade;
            FeatureAccess.Current = prevAccess;
        }
    }

    [Fact]
    public async Task Controller_Dispose_IsIdempotentAndUnbindsAllEvents()
    {
        var prevAccess = FeatureAccess.Current;
        var time = new MutableTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var trialStore = new FakeTrialStore(time.GetUtcNow(), time.GetUtcNow().AddHours(168));
        using var access = new FeatureAccessService(subscription: null, store: trialStore, enabled: true, time: time);
        await access.StartAsync();
        FeatureAccess.Current = access;

        try
        {
            var settings = new InMemorySettingsService();
            using var delivery = new FileDeliveryService(settings, new FakeFileTagService());
            delivery.Enabled = true;

            var factory = new FakeHostFactory();
            var dragSubscribers = 0;
            Action<bool>? dragHub = null;

            var controller = new AwWindowsFileDeliveryController(
                new EmptyServiceProvider(),
                delivery,
                factory,
                isPlatformSupported: () => true,
                dispatchUi: static a => a(),
                invokeUiAsync: static f => f(),
                subscribeDragState: h => { dragHub += h; dragSubscribers++; },
                unsubscribeDragState: h => { dragHub -= h; dragSubscribers--; });

            controller.Initialize();
            await controller.ShowPanelAsync();
            controller.ShowDropWindow();

            var tray = factory.LastTray!;
            var popover = factory.LastPopover!;
            var drop = factory.LastDrop!;

            Assert.Equal(1, dragSubscribers);
            Assert.Equal(1, tray.ClickSubscribers);
            Assert.Equal(1, popover.DismissSubscribers);

            // Dispose twice (idempotent).
            controller.Dispose();
            controller.Dispose();

            Assert.True(controller.IsDisposed);
            Assert.False(controller.IsInitialized);
            Assert.Equal(0, dragSubscribers);
            Assert.Equal(0, tray.ClickSubscribers);
            Assert.Equal(0, tray.ToggleDropSubscribers);
            Assert.Equal(0, tray.OpenMainSubscribers);
            Assert.Equal(0, popover.DismissSubscribers);
            Assert.True(tray.Disposed);
            Assert.True(popover.Disposed);
            Assert.True(drop.Disposed);

            // Events fired after Dispose do not recreate tray or throw.
            delivery.Enabled = false;
            delivery.Enabled = true;
            access.Refresh();
            dragHub?.Invoke(true);
            dragHub?.Invoke(false);
            controller.Initialize();
            controller.ShowPopover();
            controller.TogglePopover();
            controller.ToggleDropShelf();

            Assert.Equal(1, factory.TrayCreatedCount);
            Assert.Equal(1, factory.PopoverCreatedCount);
            Assert.Equal(1, factory.DropCreatedCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ShowPanelAsync());
        }
        finally
        {
            FeatureAccess.Current = prevAccess;
        }
    }

    [Fact]
    public async Task Controller_ShowPanelAsync_HonorsCancellationAndDisabledState()
    {
        var prevAccess = FeatureAccess.Current;
        FeatureAccess.Current = null;
        try
        {
            var settings = new InMemorySettingsService();
            using var delivery = new FileDeliveryService(settings, new FakeFileTagService());
            delivery.Enabled = true;
            var factory = new FakeHostFactory();

            using var controller = new AwWindowsFileDeliveryController(
                new EmptyServiceProvider(),
                delivery,
                factory,
                isPlatformSupported: () => true,
                dispatchUi: static a => a(),
                invokeUiAsync: static f => f());

            controller.Initialize();

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => controller.ShowPanelAsync(cts.Token));

            delivery.Enabled = false;
            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.ShowPanelAsync());
        }
        finally
        {
            FeatureAccess.Current = prevAccess;
        }
    }

    [Fact]
    public void DefaultConstructor_OnNonWindows_NeverTouchesRealSystemTray()
    {
        if (OperatingSystem.IsWindows())
            return;

        var settings = new InMemorySettingsService();
        using var delivery = new FileDeliveryService(settings, new FakeFileTagService());
        using var controller = new AwWindowsFileDeliveryController(new EmptyServiceProvider(), delivery);

        controller.Initialize();
        Assert.False(controller.IsInitialized);
        Assert.False(controller.IsTrayVisible);
    }

    private sealed class FakeHostFactory : IAwWindowsFileDeliveryHostFactory
    {
        public int TrayCreatedCount { get; private set; }
        public int PopoverCreatedCount { get; private set; }
        public int DropCreatedCount { get; private set; }
        public FakeDeliveryTrayHost? LastTray { get; private set; }
        public FakePopoverSurface? LastPopover { get; private set; }
        public FakeDropWindow? LastDrop { get; private set; }

        public IAwWindowsFileDeliveryTrayHost CreateTrayHost()
        {
            TrayCreatedCount++;
            LastTray = new FakeDeliveryTrayHost();
            return LastTray;
        }

        public IAwWindowsFileDeliveryPopoverSurface CreatePopover(IServiceProvider services, FileDeliveryService delivery)
        {
            PopoverCreatedCount++;
            LastPopover = new FakePopoverSurface();
            return LastPopover;
        }

        public IAwWindowsFileDeliveryDropWindow CreateDropShelf(
            FileDeliveryService delivery,
            Func<bool> canAcceptDrop,
            Func<string[], bool> onFilesDropped)
        {
            DropCreatedCount++;
            LastDrop = new FakeDropWindow(canAcceptDrop, onFilesDropped);
            return LastDrop;
        }
    }

    private sealed class FakeDeliveryTrayHost : IAwWindowsFileDeliveryTrayHost
    {
        public bool IsVisible { get; private set; }
        public bool Disposed { get; private set; }
        public int ClickSubscribers => Clicked?.GetInvocationList().Length ?? 0;
        public int ToggleDropSubscribers => ToggleDropShelfRequested?.GetInvocationList().Length ?? 0;
        public int OpenMainSubscribers => OpenMainWindowRequested?.GetInvocationList().Length ?? 0;

        public event Action? Clicked;
        public event Action? ToggleDropShelfRequested;
        public event Action? OpenMainWindowRequested;

        public bool Show()
        {
            if (Disposed) return false;
            IsVisible = true;
            return true;
        }

        public void Hide() => IsVisible = false;
        public void RefreshLabels() { }

        public void SimulateClick() => Clicked?.Invoke();
        public void SimulateToggleDropShelf() => ToggleDropShelfRequested?.Invoke();
        public void SimulateOpenMainWindow() => OpenMainWindowRequested?.Invoke();

        public void Dispose()
        {
            Disposed = true;
            IsVisible = false;
        }
    }

    private sealed class FakePopoverSurface : IAwWindowsFileDeliveryPopoverSurface
    {
        public bool IsVisible { get; private set; }
        public bool Disposed { get; private set; }
        public int ShowCount { get; private set; }
        public int HideCount { get; private set; }
        public int ResumeCount { get; private set; }
        public int SuspendCount { get; private set; }
        public int DismissSubscribers => DismissRequested?.GetInvocationList().Length ?? 0;

        public bool MatchNullDragWindow { get; set; }
        public event Action? DismissRequested;

        public bool IsNativeWindow(AwWindow? window) => MatchNullDragWindow && window == null;

        public void ShowAndPlace()
        {
            if (Disposed) return;
            ShowCount++;
            IsVisible = true;
        }

        public void Hide()
        {
            HideCount++;
            IsVisible = false;
        }

        public Task ResumeAsync()
        {
            ResumeCount++;
            return Task.CompletedTask;
        }

        public void Suspend() => SuspendCount++;

        public void SimulateDismissRequested() => DismissRequested?.Invoke();

        public void Close() => Dispose();

        public void Dispose()
        {
            Disposed = true;
            IsVisible = false;
        }
    }

    private sealed class FakeDropWindow(Func<bool> canAcceptDrop, Func<string[], bool> onFilesDropped)
        : IAwWindowsFileDeliveryDropWindow
    {
        public bool IsVisible { get; private set; }
        public bool Disposed { get; private set; }
        public bool IsHovered { get; private set; }
        public bool ShowActivated => false;
        public bool CanActivate => false;
        public bool Topmost => true;
        public bool ShowInTaskbar => false;

        public void ShowAndPlace()
        {
            if (Disposed) return;
            IsVisible = true;
        }

        public void Hide()
        {
            IsHovered = false;
            IsVisible = false;
        }

        public void SetDropHover(bool hover) => IsHovered = hover;

        public bool SimulateDrop(string[] paths)
            => canAcceptDrop() && onFilesDropped(paths);

        public void Close() => Dispose();

        public void Dispose()
        {
            Disposed = true;
            IsHovered = false;
            IsVisible = false;
        }
    }

    private sealed class FakeTrayBackend : IAwWindowsTrayBackend
    {
        private Action<AwWindowsTrayAction>? _onAction;

        public bool ShowResult { get; set; } = true;
        public int ShowCount { get; private set; }
        public int UpdateCount { get; private set; }
        public int HideCount { get; private set; }
        public int DisposeCount { get; private set; }
        public AwWindowsTrayLabels LastLabels { get; private set; }

        public bool Show(AwWindowsTrayLabels labels, Action<AwWindowsTrayAction> onAction)
        {
            ShowCount++;
            LastLabels = labels;
            if (!ShowResult)
                return false;
            _onAction = onAction;
            return true;
        }

        public void UpdateLabels(AwWindowsTrayLabels labels)
        {
            UpdateCount++;
            LastLabels = labels;
        }

        public void Hide()
        {
            HideCount++;
            _onAction = null;
        }

        public void Dispose()
        {
            DisposeCount++;
            _onAction = null;
        }

        public void SimulateAction(AwWindowsTrayAction action) => _onAction?.Invoke(action);
    }

    private sealed class FakeLanguageHub
    {
        private readonly List<Action> _subscribers = [];
        private Dictionary<string, string> _strings = new()
        {
            ["app.delivery"] = "文件速递 · {0}"
        };

        public int ActiveSubscribers => _subscribers.Count;
        public string Get(string key) => _strings.TryGetValue(key, out var value) ? value : key;
        public void Subscribe(Action handler) => _subscribers.Add(handler);
        public void Unsubscribe(Action handler) => _subscribers.Remove(handler);

        public void SetEnglish()
        {
            _strings = new()
            {
                ["app.delivery"] = "File Delivery · {0}"
            };
            foreach (var handler in _subscribers.ToArray())
                handler();
        }
    }

    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;

        public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b))
                return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(raw, out var i))
                return (T)(object)i;
            if (typeof(T) == typeof(string))
                return (T)(object)raw;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
        {
            _values[key] = value?.ToString() ?? string.Empty;
            SettingChanged?.Invoke(key);
        }

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class FakeFileTagService : IFileTagService
    {
        public event EventHandler? TagsChanged { add { } remove { } }
        public event EventHandler<TagRenamedEventArgs>? TagRenamed { add { } remove { } }

        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FileTag>>([]);
        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default) => Task.FromResult(new TagSyncResult(0, 0));
        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default) => Task.FromResult(new TagSyncResult(0, 0));
        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(new TagSyncResult(0, 0));
        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FileTag>>([]);
        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeTrialStore(DateTimeOffset startedAt, DateTimeOffset expiresAt) : IAppTrialStore
    {
        private AppTrialRecord _record = new(startedAt, expiresAt);
        public AppTrialRecord LoadOrCreate(DateTimeOffset firstReadyAt) => _record;
        public void Save(AppTrialRecord record) => _record = record;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}
