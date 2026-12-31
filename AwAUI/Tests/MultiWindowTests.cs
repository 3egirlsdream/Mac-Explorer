using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Platform.Storage;
using AwAUI.Platform;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using AwWindow = global::AwAUI.UI.Window;
using CompatMainWindow = MacExplorer.Views.MainWindow;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class MultiWindowTests : IDisposable
{
    private readonly Avalonia.Controls.Window? _savedMainWindow;
    private readonly Avalonia.Controls.Window[] _savedWindowList;
    private readonly AwWindow? _savedHostBridgeWindow;
    private readonly bool _savedShuttingDown;
    private readonly bool _savedExplicitExit;

    public MultiWindowTests()
    {
        _savedMainWindow = App.DesktopLifetime.MainWindow;
        _savedWindowList = App.DesktopLifetime.WindowList.ToArray();
        _savedHostBridgeWindow = AwHostBridge.MainWindow;
        _savedShuttingDown = App.IsShuttingDown;
        _savedExplicitExit = App.IsExplicitExitRequested;

        App.IsShuttingDown = false;
        App.IsExplicitExitRequested = false;
        App.DesktopLifetime.MainWindow = null;
        App.DesktopLifetime.WindowList.Clear();
        AwBrowserWindows.ResetForTests();
    }

    public void Dispose()
    {
        AwBrowserWindows.ResetForTests();
        App.IsShuttingDown = _savedShuttingDown;
        App.IsExplicitExitRequested = _savedExplicitExit;
        App.DesktopLifetime.WindowList.Clear();
        foreach (var w in _savedWindowList)
            App.DesktopLifetime.WindowList.Add(w);
        App.DesktopLifetime.MainWindow = _savedMainWindow;
        AwHostBridge.MainWindow = _savedHostBridgeWindow;
    }

    [Fact]
    public void RetinaScreen_PreservesLogicalWorkAreaAndNegativeOrigin()
    {
        var screen = new Screen("Retina", new global::AwAUI.Rect(-1512, 0, 1512, 982),
            new global::AwAUI.Rect(-1512, 25, 1512, 911), 2, false);
        var info = AwBrowserWindowHost.DescribeScreen(screen);
        Assert.Equal(new BrowserWindowRect(-1512, 25, 1512, 911), info.WorkingArea);
        Assert.Equal(1, info.EffectiveScale);
        Assert.False(info.IsPrimary);
    }

    [Fact]
    public void Placement_SecondaryCascadesBy24DipsOnStandardAndRetinaScreens()
    {
        var screen1x = new BrowserScreenInfo(
            WorkingArea: new BrowserWindowRect(0, 0, 1920, 1080),
            Bounds: new BrowserWindowRect(0, 0, 1920, 1080),
            CoordinateScale: 1.0,
            IsPrimary: true);
        var host1x = new FakeBrowserWindowHost(screens: [screen1x], currentScreen: screen1x)
        {
            Position = (100, 80),
            ClientSize = (1280, 800)
        };
        var tracker = new BrowserWindowPlacementTracker();
        tracker.RecordInitial(host1x);

        var next1x = tracker.ComputeSecondary(host1x);
        Assert.True(next1x.HasExplicitPosition);
        Assert.Equal(1280, next1x.NormalWidth);
        Assert.Equal(800, next1x.NormalHeight);
        Assert.Equal(124, next1x.PositionX);
        Assert.Equal(104, next1x.PositionY);

        var screen2x = new BrowserScreenInfo(
            WorkingArea: new BrowserWindowRect(0, 0, 3840, 2160),
            Bounds: new BrowserWindowRect(0, 0, 3840, 2160),
            CoordinateScale: 2.0,
            IsPrimary: true);
        var host2x = new FakeBrowserWindowHost(screens: [screen2x], currentScreen: screen2x)
        {
            Position = (200, 160),
            ClientSize = (1280, 800)
        };
        tracker.RecordInitial(host2x);

        var next2x = tracker.ComputeSecondary(host2x);
        Assert.Equal(1280, next2x.NormalWidth);
        Assert.Equal(800, next2x.NormalHeight);
        Assert.Equal(248, next2x.PositionX);
        Assert.Equal(208, next2x.PositionY);
    }

    [Fact]
    public void Placement_UsesLastNormalBoundsWhenSourceIsMaximizedOrMinimized()
    {
        var screen = new BrowserScreenInfo(
            WorkingArea: new BrowserWindowRect(0, 0, 1920, 1080),
            Bounds: new BrowserWindowRect(0, 0, 1920, 1080),
            CoordinateScale: 1.0,
            IsPrimary: true);
        var source = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (150, 90),
            ClientSize = (1100, 720),
            WindowState = WindowState.Normal
        };

        var tracker = new BrowserWindowPlacementTracker();
        tracker.RecordInitial(source);

        // Maximizing must NOT overwrite normal placement.
        source.WindowState = WindowState.Maximized;
        source.Position = (0, 0);
        source.ClientSize = (1920, 1080);
        Assert.False(tracker.CaptureNormal(source));

        var fromMaximized = tracker.ComputeSecondary(source);
        Assert.Equal(1100, fromMaximized.NormalWidth);
        Assert.Equal(720, fromMaximized.NormalHeight);
        Assert.Equal(174, fromMaximized.PositionX);
        Assert.Equal(114, fromMaximized.PositionY);
        Assert.False(fromMaximized.IsMaximized);

        // Minimizing must NOT overwrite normal placement either.
        source.WindowState = WindowState.Minimized;
        source.Position = (-32000, -32000);
        source.ClientSize = (0, 0);
        var fromMinimized = tracker.ComputeSecondary(source);
        Assert.Equal(1100, fromMinimized.NormalWidth);
        Assert.Equal(720, fromMinimized.NormalHeight);
        Assert.Equal(174, fromMinimized.PositionX);
        Assert.Equal(114, fromMinimized.PositionY);
    }

    [Fact]
    public void Placement_RecentersInsideWorkingAreaWhenCascadeWouldOverflowEdge()
    {
        var screen = new BrowserScreenInfo(
            WorkingArea: new BrowserWindowRect(0, 40, 1600, 960),
            Bounds: new BrowserWindowRect(0, 0, 1600, 1000),
            CoordinateScale: 1.0,
            IsPrimary: true);
        var source = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (310, 195), // 310+24+1280 = 1614 > 1600
            ClientSize = (1280, 800)
        };

        var tracker = new BrowserWindowPlacementTracker();
        tracker.RecordInitial(source);

        var next = tracker.ComputeSecondary(source);
        Assert.Equal(1280, next.NormalWidth);
        Assert.Equal(800, next.NormalHeight);
        Assert.Equal(160, next.PositionX); // (1600 - 1280) / 2
        Assert.Equal(120, next.PositionY); // 40 + (960 - 800) / 2
    }

    [Fact]
    public void Placement_SelectsMonitorContainingSourcePositionInMultiMonitorSetup()
    {
        var primary = new BrowserScreenInfo(
            WorkingArea: new BrowserWindowRect(0, 0, 1920, 1080),
            Bounds: new BrowserWindowRect(0, 0, 1920, 1080),
            CoordinateScale: 1.0,
            IsPrimary: true);
        var secondary = new BrowserScreenInfo(
            WorkingArea: new BrowserWindowRect(1920, 50, 1440, 850),
            Bounds: new BrowserWindowRect(1920, 0, 1440, 900),
            CoordinateScale: 1.0,
            IsPrimary: false);

        var source = new FakeBrowserWindowHost(screens: [primary, secondary], currentScreen: primary)
        {
            Position = (2000, 100),
            ClientSize = (1000, 680)
        };

        var tracker = new BrowserWindowPlacementTracker();
        tracker.RecordInitial(source);

        var next = tracker.ComputeSecondary(source);
        Assert.Equal(2024, next.PositionX);
        Assert.Equal(124, next.PositionY);
        Assert.True(next.PositionX >= secondary.WorkingArea.X);
        Assert.True(next.PositionX + next.NormalWidth <= secondary.WorkingArea.Right);
    }

    [Fact]
    public void Placement_ClampsWindowToSmallerWorkingArea()
    {
        var smallScreen = new BrowserScreenInfo(
            WorkingArea: new BrowserWindowRect(10, 20, 900, 600),
            Bounds: new BrowserWindowRect(0, 0, 920, 640),
            CoordinateScale: 1.0,
            IsPrimary: true);

        var centered = BrowserWindowPlacementMath.Center(1280, 800, false, smallScreen.WorkingArea, 1.0);
        Assert.Equal(900, centered.NormalWidth);
        Assert.Equal(600, centered.NormalHeight);
        Assert.Equal(10, centered.PositionX);
        Assert.Equal(20, centered.PositionY);
    }

    [Fact]
    public void Open_CreatesIndependentSecondaryWindowsWithIsolatedScopesProxiesAndWindowList()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true,
            IsActive = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        var secondary1 = AwBrowserWindows.Open(VirtualPath.Home);
        var secondary2 = AwBrowserWindows.Open(VirtualPath.Settings);

        Assert.NotNull(secondary1);
        Assert.NotNull(secondary2);
        Assert.NotSame(primaryCompat, secondary1);
        Assert.NotSame(primaryCompat, secondary2);
        Assert.NotSame(secondary1, secondary2);

        Assert.Equal(3, AwBrowserWindows.OpenCount);
        Assert.Equal(3, App.DesktopLifetime.WindowList.Count);
        Assert.Contains(primaryCompat, App.DesktopLifetime.WindowList);
        Assert.Contains(secondary1, App.DesktopLifetime.WindowList);
        Assert.Contains(secondary2, App.DesktopLifetime.WindowList);
        Assert.Same(secondary2, App.DesktopLifetime.MainWindow);
        Assert.Same(secondary2, AwBrowserWindows.ActiveWindow);

        Assert.Equal(2, factory.Created.Count);
        Assert.NotSame(factory.Created[0].Scope, factory.Created[1].Scope);
        Assert.Equal(VirtualPath.Home, factory.Created[0].Path);
        Assert.Equal(VirtualPath.Settings, factory.Created[1].Path);
        Assert.Same(secondary1, factory.Created[0].AttachedOwner);
        Assert.Same(secondary2, factory.Created[1].AttachedOwner);
        Assert.True(factory.Created[0].Host.ShowCallCount == 1);
        Assert.True(factory.Created[1].Host.ShowCallCount == 1);

        // Second window cascades from primary (+24, +24); third cascades from second (+48, +48).
        Assert.Equal((124, 124), factory.Created[0].Host.Position);
        Assert.Equal((148, 148), factory.Created[1].Host.Position);

        Assert.Equal(["primary", "secondary-1", "secondary-2"], routeLog);
    }

    [Fact]
    public void ActivationSwitching_UpdatesMainWindowHostBridgeRoutesAndNextCascadeSource()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var hostBridgeSetCount = 0;
        AwBrowserWindows.SetHostBridgeMainWindowOverride = _ => hostBridgeSetCount++;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true,
            IsActive = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        var secondary1 = AwBrowserWindows.Open(VirtualPath.Home)!;
        var host1 = factory.Created[0].Host;

        // Deactivating should NOT clear active window or DesktopLifetime.MainWindow.
        host1.SimulateIsActiveChanged(false);
        Assert.Same(secondary1, App.DesktopLifetime.MainWindow);
        Assert.Equal("secondary-1", routeLog[^1]);

        // Re-activating primary via Activated switches MainWindow, HostBridge, and routes back to primary.
        var bridgeBefore = hostBridgeSetCount;
        primaryHost.MoveAndResize(300, 160, 1024, 700);
        primaryHost.SimulateActivated();
        Assert.Same(primaryCompat, App.DesktopLifetime.MainWindow);
        Assert.Same(primaryCompat, AwBrowserWindows.ActiveWindow);
        Assert.Equal("primary", routeLog[^1]);
        Assert.True(hostBridgeSetCount > bridgeBefore);

        // Opening another window now cascades from primary's updated position & size!
        var secondary2 = AwBrowserWindows.Open(VirtualPath.Disks)!;
        Assert.NotNull(secondary2);
        Assert.Equal((324, 184), factory.Created[1].Host.Position);
        Assert.Equal(1024, factory.Created[1].Placement.NormalWidth);
        Assert.Equal(700, factory.Created[1].Placement.NormalHeight);

        // Switching via IsActiveChanged(true) also updates active routes.
        host1.SimulateIsActiveChanged(true);
        Assert.Same(secondary1, App.DesktopLifetime.MainWindow);
        Assert.Equal("secondary-1", routeLog[^1]);
    }

    [Fact]
    public void CloseSecondary_DisposesOwnScopeRemovesFromWindowListAndRestoresSurvivingWindowRoutes()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true,
            IsActive = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        var secondary1 = AwBrowserWindows.Open(VirtualPath.Home)!;
        var created1 = factory.Created[0];

        Assert.False(created1.Scope.IsDisposed);
        created1.Host.Close();

        Assert.True(created1.Scope.IsDisposed);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.DoesNotContain(secondary1, App.DesktopLifetime.WindowList);
        Assert.Single(App.DesktopLifetime.WindowList);
        Assert.Same(primaryCompat, App.DesktopLifetime.MainWindow);
        Assert.Same(primaryCompat, AwBrowserWindows.ActiveWindow);
        Assert.Equal("primary", routeLog[^1]);
        Assert.False(AwBrowserWindows.TryGetRecordedPlacementForTests(created1.Host, out _));
    }

    [Fact]
    public void CloseSecondary_CancelledByUnsavedEditor_PreservesWindowScopeAndWindowList()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        var secondary1 = AwBrowserWindows.Open(VirtualPath.Home)!;
        var created1 = factory.Created[0];
        created1.Host.CancelNextClose = true;

        // Simulated close attempt blocked by unsaved editor prompt:
        created1.Host.Close();

        Assert.False(created1.Host.IsClosed);
        Assert.False(created1.Scope.IsDisposed);
        Assert.Equal(2, AwBrowserWindows.OpenCount);
        Assert.Contains(secondary1, App.DesktopLifetime.WindowList);
        Assert.Same(secondary1, App.DesktopLifetime.MainWindow);

        // Once user saves or confirms discard, close completes cleanly:
        created1.Host.CancelNextClose = false;
        created1.Host.Close();

        Assert.True(created1.Host.IsClosed);
        Assert.True(created1.Scope.IsDisposed);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.Same(primaryCompat, App.DesktopLifetime.MainWindow);
        Assert.Equal("primary", routeLog[^1]);
    }

    [Fact]
    public void ClosePrimary_FallsBackToRemainingSecondaryWithoutDisposingSecondary()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        var secondary1 = AwBrowserWindows.Open(VirtualPath.Home)!;
        var created1 = factory.Created[0];

        primaryHost.SimulateActivated();
        Assert.Same(primaryCompat, App.DesktopLifetime.MainWindow);

        primaryHost.Close();

        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.DoesNotContain(primaryCompat, App.DesktopLifetime.WindowList);
        Assert.Contains(secondary1, App.DesktopLifetime.WindowList);
        Assert.Same(secondary1, App.DesktopLifetime.MainWindow);
        Assert.Same(secondary1, AwBrowserWindows.ActiveWindow);
        Assert.False(created1.Scope.IsDisposed);
        Assert.Equal("secondary-1", routeLog[^1]);
    }

    [Fact]
    public void Open_WhenShowThrows_RollsBackWindowListDisposesScopeAndRestoresPrimary()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var errors = new List<Exception>();
        AwBrowserWindows.OnErrorForTests = ex => errors.Add(ex);

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true,
            IsActive = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog)
        {
            ThrowOnShow = true
        };
        AwBrowserWindows.SetFactoryForTests(factory);

        var result = AwBrowserWindows.Open(VirtualPath.Home);

        Assert.Null(result);
        Assert.Single(errors);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.Single(App.DesktopLifetime.WindowList);
        Assert.Same(primaryCompat, App.DesktopLifetime.MainWindow);
        Assert.Same(primaryCompat, AwBrowserWindows.ActiveWindow);
        Assert.True(factory.Created[0].Scope.IsDisposed);
        Assert.True(factory.Created[0].Host.IsClosed);
        Assert.Equal("primary", routeLog[^1]);
    }

    [Fact]
    public void Open_WhenFactoryThrowsBeforeRegistration_LeavesStateUntouchedAndReturnsNull()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var errors = new List<Exception>();
        AwBrowserWindows.OnErrorForTests = ex => errors.Add(ex);

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog)
        {
            ThrowOnCreate = true
        };
        AwBrowserWindows.SetFactoryForTests(factory);

        var result = AwBrowserWindows.Open("/tmp");

        Assert.Null(result);
        Assert.Single(errors);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.Single(App.DesktopLifetime.WindowList);
        Assert.Same(primaryCompat, App.DesktopLifetime.MainWindow);
    }

    [Fact]
    public void Shutdown_ClosesSecondaryWindowsWithoutClosingPrimaryOrDiscardingUnsavedEditors()
    {
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

        var routeLog = new List<string>();
        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        _ = AwBrowserWindows.Open(VirtualPath.Home);
        _ = AwBrowserWindows.Open(VirtualPath.Network);

        var cleanSecondary = factory.Created[0];
        var dirtySecondary = factory.Created[1];
        dirtySecondary.Host.CancelNextClose = true;

        // While app is NOT yet tearing down, Shutdown closes clean secondary, keeps dirty secondary & primary intact.
        AwBrowserWindows.Shutdown();

        Assert.False(primaryHost.IsClosed);
        Assert.Equal(0, primaryHost.CloseCallCount);
        Assert.True(cleanSecondary.Host.IsClosed);
        Assert.True(cleanSecondary.Scope.IsDisposed);
        Assert.False(dirtySecondary.Host.IsClosed);
        Assert.False(dirtySecondary.Scope.IsDisposed);
        Assert.Equal(2, AwBrowserWindows.OpenCount);

        // During actual final teardown (App.IsShuttingDown = true), Shutdown cleans up remaining scopes without closing primary.
        App.IsShuttingDown = true;
        AwBrowserWindows.Shutdown();

        Assert.Equal(0, primaryHost.CloseCallCount);
        Assert.True(dirtySecondary.Scope.IsDisposed);
        Assert.Equal(0, AwBrowserWindows.OpenCount);
    }

    [Fact]
    public void Open_ReturnsNullWhenAppIsShuttingDown()
    {
        App.IsShuttingDown = true;
        var screen = new BrowserScreenInfo(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);
        var factory = new FakeBrowserWindowFactory(screen, []);
        AwBrowserWindows.SetFactoryForTests(factory);

        Assert.Null(AwBrowserWindows.Open(VirtualPath.Home));
        Assert.Empty(factory.Created);
    }

    [Fact]
    public void NormalizeTargetPath_PreservesVirtualPathsAndNormalizesLocalPaths()
    {
        Assert.Null(AwBrowserWindows.NormalizeTargetPath(null));
        Assert.Null(AwBrowserWindows.NormalizeTargetPath("   "));
        Assert.Equal(VirtualPath.Home, AwBrowserWindows.NormalizeTargetPath(VirtualPath.Home));
        Assert.Equal(VirtualPath.Settings, AwBrowserWindows.NormalizeTargetPath(VirtualPath.Settings));
        Assert.Equal(VirtualPath.Network, AwBrowserWindows.NormalizeTargetPath(VirtualPath.Network));
        Assert.Equal(VirtualPath.Disks, AwBrowserWindows.NormalizeTargetPath(VirtualPath.Disks));
        Assert.Equal(VirtualPath.Git, AwBrowserWindows.NormalizeTargetPath(VirtualPath.Git));

        var tempDir = Path.GetTempPath();
        Assert.Equal(Path.GetFullPath(tempDir), AwBrowserWindows.NormalizeTargetPath(tempDir));
    }

    [Fact]
    public void ClosingRequested_WindowsLastWindow_HidesToTrayForPrimaryOrSecondary()
    {
        var screen = CreateDefaultScreen();
        var routeLog = new List<string>();
        var allClosedCount = 0;

        AwBrowserWindows.IsWindowsPlatformOverride = () => true;
        AwBrowserWindows.KeepLastWindowInTray = () => true;
        AwBrowserWindows.AllWindowsClosed = () => allClosedCount++;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true,
            IsActive = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);
        _ = AwBrowserWindows.Open(VirtualPath.Home)!;
        var secHost = factory.Created[0].Host;

        // Closing primary while secondary is open must NOT hide to tray; primary closes normally.
        primaryHost.Close();
        Assert.True(primaryHost.IsClosed);
        Assert.Equal(0, primaryHost.HideCallCount);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.Equal(0, allClosedCount);

        // Now secondary is the last window: closing it on Windows hides it to tray instead of closing.
        secHost.Close();
        Assert.False(secHost.IsClosed);
        Assert.False(secHost.IsVisible);
        Assert.Equal(1, secHost.HideCallCount);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.False(factory.Created[0].Scope.IsDisposed);
        Assert.Equal(0, allClosedCount);
    }

    [Fact]
    public void ClosingRequested_NonWindowsOrDelegateFalseOrExplicitExit_DoesNotHideToTray()
    {
        var screen = CreateDefaultScreen();
        var allClosedCount = 0;
        AwBrowserWindows.AllWindowsClosed = () => allClosedCount++;

        // 1. Non-Windows (macOS): KeepLastWindowInTray=true must NOT hide.
        AwBrowserWindows.IsWindowsPlatformOverride = () => false;
        AwBrowserWindows.KeepLastWindowInTray = () => true;
        var macHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen) { IsVisible = true };
        AwBrowserWindows.RegisterPrimaryCore(macHost, new CompatMainWindow(), () => { });
        macHost.Close();
        Assert.True(macHost.IsClosed);
        Assert.Equal(0, macHost.HideCallCount);
        Assert.Equal(1, allClosedCount);

        // 2. Windows with delegate returning false: must NOT hide.
        AwBrowserWindows.IsWindowsPlatformOverride = () => true;
        AwBrowserWindows.KeepLastWindowInTray = () => false;
        var winNoTrayHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen) { IsVisible = true };
        AwBrowserWindows.RegisterPrimaryCore(winNoTrayHost, new CompatMainWindow(), () => { });
        winNoTrayHost.Close();
        Assert.True(winNoTrayHost.IsClosed);
        Assert.Equal(0, winNoTrayHost.HideCallCount);
        Assert.Equal(2, allClosedCount);

        // 3. Windows with explicit exit requested: must NOT hide even when KeepLastWindowInTray=true.
        AwBrowserWindows.KeepLastWindowInTray = () => true;
        App.IsExplicitExitRequested = true;
        var winExitHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen) { IsVisible = true };
        AwBrowserWindows.RegisterPrimaryCore(winExitHost, new CompatMainWindow(), () => { });
        winExitHost.Close();
        Assert.True(winExitHost.IsClosed);
        Assert.Equal(0, winExitHost.HideCallCount);
        Assert.Equal(3, allClosedCount);
    }

    [Fact]
    public void ClosingRequested_UnsavedEditorTakesPriorityOverWindowsTrayHide()
    {
        var screen = CreateDefaultScreen();
        var canCloseImmediately = false;
        var editorPromptCount = 0;

        AwBrowserWindows.IsWindowsPlatformOverride = () => true;
        AwBrowserWindows.KeepLastWindowInTray = () => true;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen) { IsVisible = true };
        AwBrowserWindows.RegisterPrimaryCore(
            primaryHost,
            new CompatMainWindow(),
            () => { },
            canCloseImmediately: () => canCloseImmediately);

        // Simulate MainShellView.OnWindowClosing subscribed AFTER AwBrowserWindows.RegisterPrimary.
        primaryHost.ClosingRequested += args =>
        {
            if (args.Cancel || canCloseImmediately)
                return;
            args.Cancel = true;
            editorPromptCount++;
        };

        // Unsaved editor open: tray-hide must yield to MainShellView.OnWindowClosing.
        primaryHost.Close();
        Assert.Equal(1, editorPromptCount);
        Assert.Equal(0, primaryHost.HideCallCount);
        Assert.True(primaryHost.IsVisible);
        Assert.False(primaryHost.IsClosed);

        // After user saves/discards and MainShellView repeats Close(), tray-hide now triggers.
        canCloseImmediately = true;
        primaryHost.Close();
        Assert.Equal(1, editorPromptCount);
        Assert.Equal(1, primaryHost.HideCallCount);
        Assert.False(primaryHost.IsVisible);
        Assert.False(primaryHost.IsClosed);
    }

    [Fact]
    public void RequestCloseAll_ClosesInMruOrderWaitingForClosedBeforePostingNext()
    {
        var screen = CreateDefaultScreen();
        var routeLog = new List<string>();
        var closeOrder = new List<string>();
        var posted = new Queue<Action>();
        var allClosedCount = 0;

        AwBrowserWindows.PostToUiOverride = posted.Enqueue;
        AwBrowserWindows.AllWindowsClosed = () => allClosedCount++;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true,
            IsActive = true
        };
        primaryHost.Closed += () => closeOrder.Add("primary");
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, new CompatMainWindow(), () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        _ = AwBrowserWindows.Open(VirtualPath.Home)!;
        _ = AwBrowserWindows.Open(VirtualPath.Disks)!;
        var sec1Host = factory.Created[0].Host;
        var sec2Host = factory.Created[1].Host;
        sec1Host.Closed += () => closeOrder.Add("secondary-1");
        sec2Host.Closed += () => closeOrder.Add("secondary-2");

        // Re-activate primary so MRU order (newest to oldest) is: primary -> secondary-2 -> secondary-1.
        primaryHost.SimulateActivated();

        App.IsExplicitExitRequested = true;
        AwBrowserWindows.RequestCloseAll();

        // Only primary closed immediately; next close is posted rather than invoked synchronously.
        Assert.Equal(["primary"], closeOrder);
        Assert.Equal(0, sec2Host.CloseCallCount);
        Assert.Equal(0, sec1Host.CloseCallCount);
        Assert.Single(posted);
        Assert.Equal(0, allClosedCount);

        // Drain 1st posted step -> closes secondary-2 and posts step for secondary-1.
        posted.Dequeue()();
        Assert.Equal(["primary", "secondary-2"], closeOrder);
        Assert.Equal(0, sec1Host.CloseCallCount);
        Assert.Single(posted);
        Assert.Equal(0, allClosedCount);

        // Drain 2nd posted step -> closes secondary-1 and fires AllWindowsClosed once.
        posted.Dequeue()();
        Assert.Equal(["primary", "secondary-2", "secondary-1"], closeOrder);
        Assert.Empty(posted);
        Assert.Equal(0, AwBrowserWindows.OpenCount);
        Assert.Equal(1, allClosedCount);
    }

    [Fact]
    public void RequestCloseAll_UnsavedEditorSavesAndRepeatsClose_ContinuesQueueToCompletion()
    {
        var screen = CreateDefaultScreen();
        var routeLog = new List<string>();
        var posted = new Queue<Action>();
        var allClosedCount = 0;

        AwBrowserWindows.PostToUiOverride = posted.Enqueue;
        AwBrowserWindows.AllWindowsClosed = () => allClosedCount++;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true
        };
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, new CompatMainWindow(), () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);
        _ = AwBrowserWindows.Open(VirtualPath.Home)!;
        var sec = factory.Created[0];

        // Simulate unsaved editor in MRU window (secondary-1).
        sec.CanCloseImmediately = false;
        sec.Host.ClosingRequested += args =>
        {
            if (!sec.CanCloseImmediately)
                args.Cancel = true;
        };

        App.IsExplicitExitRequested = true;
        AwBrowserWindows.RequestCloseAll();

        // Secondary cancelled for save prompt; primary must NOT be closed yet.
        Assert.Equal(1, sec.Host.CloseCallCount);
        Assert.Equal(1, sec.Host.ShowAndActivateCallCount);
        Assert.False(sec.Host.IsClosed);
        Assert.Equal(0, primaryHost.CloseCallCount);
        Assert.Empty(posted);
        Assert.Equal(0, allClosedCount);

        // User saves and MainShellView calls BrowserWindow.Close() again.
        sec.CanCloseImmediately = true;
        sec.Host.Close();

        Assert.True(sec.Host.IsClosed);
        Assert.True(sec.Scope.IsDisposed);
        Assert.Equal(0, primaryHost.CloseCallCount);
        Assert.Single(posted);

        // Draining posted action closes primary and fires AllWindowsClosed.
        posted.Dequeue()();
        Assert.True(primaryHost.IsClosed);
        Assert.Equal(0, AwBrowserWindows.OpenCount);
        Assert.Equal(1, allClosedCount);
    }

    [Fact]
    public void RequestCloseAll_UnsavedEditorCancelled_StopsQueueAndPreservesRemainingWindows()
    {
        var screen = CreateDefaultScreen();
        var routeLog = new List<string>();
        var posted = new Queue<Action>();
        var allClosedCount = 0;

        AwBrowserWindows.PostToUiOverride = posted.Enqueue;
        AwBrowserWindows.AllWindowsClosed = () => allClosedCount++;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true
        };
        var primaryCompat = new CompatMainWindow();
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, primaryCompat, () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);
        _ = AwBrowserWindows.Open(VirtualPath.Home)!;
        var sec = factory.Created[0];

        sec.CanCloseImmediately = false;
        sec.Host.ClosingRequested += args =>
        {
            if (!sec.CanCloseImmediately)
                args.Cancel = true;
        };

        App.IsExplicitExitRequested = true;
        AwBrowserWindows.RequestCloseAll();

        // User clicks Cancel in MainShellView's editor prompt -> MainShellView resets IsExplicitExitRequested.
        App.IsExplicitExitRequested = false;

        Assert.False(sec.Host.IsClosed);
        Assert.False(sec.Scope.IsDisposed);
        Assert.Equal(0, primaryHost.CloseCallCount);
        Assert.Empty(posted);
        Assert.Equal(0, allClosedCount);

        // Later, user manually saves and closes secondary -> queue stays stopped; primary remains open.
        sec.CanCloseImmediately = true;
        sec.Host.Close();

        Assert.True(sec.Host.IsClosed);
        Assert.Empty(posted);
        Assert.False(primaryHost.IsClosed);
        Assert.Equal(0, primaryHost.CloseCallCount);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.Same(primaryCompat, App.DesktopLifetime.MainWindow);
        Assert.Equal(0, allClosedCount);
    }

    [Fact]
    public void RequestCloseAll_CleanWindowCancelled_StopsQueueImmediately()
    {
        var screen = CreateDefaultScreen();
        var routeLog = new List<string>();
        var posted = new Queue<Action>();
        var allClosedCount = 0;

        AwBrowserWindows.PostToUiOverride = posted.Enqueue;
        AwBrowserWindows.AllWindowsClosed = () => allClosedCount++;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen) { IsVisible = true };
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, new CompatMainWindow(), () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);
        _ = AwBrowserWindows.Open(VirtualPath.Home)!;
        var sec = factory.Created[0];

        // Cancel a clean window synchronously before AwBrowserWindows's handler sees it.
        sec.Host.CancelBeforeClosingHooks = true;

        AwBrowserWindows.RequestCloseAll();

        Assert.False(sec.Host.IsClosed);
        Assert.Equal(0, primaryHost.CloseCallCount);
        Assert.Empty(posted);
        Assert.Equal(0, allClosedCount);

        // Even if sec later closes normally, the cancelled queue must NOT close primary.
        sec.Host.CancelBeforeClosingHooks = false;
        sec.Host.Close();
        Assert.Empty(posted);
        Assert.False(primaryHost.IsClosed);
    }

    [Fact]
    public void MacLastWindowClosedWithoutExplicitExit_AllowsSubsequentReopenViaOpen()
    {
        var screen = CreateDefaultScreen();
        var routeLog = new List<string>();
        var allClosedCount = 0;

        AwBrowserWindows.IsWindowsPlatformOverride = () => false;
        AwBrowserWindows.KeepLastWindowInTray = () => true;
        AwBrowserWindows.AllWindowsClosed = () => allClosedCount++;

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen)
        {
            Position = (100, 100),
            ClientSize = (1280, 800),
            IsVisible = true
        };
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, new CompatMainWindow(), () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);

        // Close last window on macOS without explicit exit.
        primaryHost.Close();
        Assert.Equal(0, AwBrowserWindows.OpenCount);
        Assert.Null(App.DesktopLifetime.MainWindow);
        Assert.Empty(App.DesktopLifetime.WindowList);
        Assert.Equal(1, allClosedCount);
        Assert.False(App.IsShuttingDown);

        // Reopen via AwBrowserWindows.Open() succeeds cleanly with centered placement.
        var reopened = AwBrowserWindows.Open(VirtualPath.Home);
        Assert.NotNull(reopened);
        Assert.Equal(1, AwBrowserWindows.OpenCount);
        Assert.Same(reopened, App.DesktopLifetime.MainWindow);
        Assert.Contains(reopened, App.DesktopLifetime.WindowList);
        Assert.Equal("secondary-1", routeLog[^1]);

        // Closing the reopened window fires AllWindowsClosed again.
        factory.Created[0].Host.Close();
        Assert.Equal(0, AwBrowserWindows.OpenCount);
        Assert.Equal(2, allClosedCount);

        // Calling RequestCloseAll when already at 0 windows immediately notifies AllWindowsClosed.
        AwBrowserWindows.RequestCloseAll();
        Assert.Equal(3, allClosedCount);
    }

    [Fact]
    public void Shutdown_ClearsStaticDelegatesAndDetachesClosingHooks()
    {
        var screen = CreateDefaultScreen();
        var routeLog = new List<string>();

        AwBrowserWindows.KeepLastWindowInTray = () => true;
        AwBrowserWindows.AllWindowsClosed = () => { };

        var primaryHost = new FakeBrowserWindowHost(screens: [screen], currentScreen: screen) { IsVisible = true };
        AwBrowserWindows.RegisterPrimaryCore(primaryHost, new CompatMainWindow(), () => routeLog.Add("primary"));

        var factory = new FakeBrowserWindowFactory(screen, routeLog);
        AwBrowserWindows.SetFactoryForTests(factory);
        _ = AwBrowserWindows.Open(VirtualPath.Home)!;
        var secHost = factory.Created[0].Host;

        Assert.True(primaryHost.HasClosingSubscribers);
        Assert.True(secHost.HasClosingSubscribers);

        App.IsShuttingDown = true;
        AwBrowserWindows.Shutdown();

        Assert.Null(AwBrowserWindows.KeepLastWindowInTray);
        Assert.Null(AwBrowserWindows.AllWindowsClosed);
        Assert.False(primaryHost.HasClosingSubscribers);
        Assert.False(secHost.HasClosingSubscribers);
    }

    private static BrowserScreenInfo CreateDefaultScreen()
        => new(
            new BrowserWindowRect(0, 0, 1920, 1080),
            new BrowserWindowRect(0, 0, 1920, 1080),
            1.0,
            true);

    private sealed class FakeServiceScope : IServiceScope
    {
        public bool IsDisposed { get; private set; }
        public IServiceProvider ServiceProvider { get; } = new ServiceCollection().BuildServiceProvider();
        public void Dispose() => IsDisposed = true;
    }

    private sealed class FakeBrowserWindowHost : IBrowserWindowHost, AwBrowserWindows.IBrowserWindowCloseHooks
    {
        private readonly IReadOnlyList<BrowserScreenInfo> _screens;
        private readonly BrowserScreenInfo? _currentScreen;

        public FakeBrowserWindowHost(IReadOnlyList<BrowserScreenInfo> screens, BrowserScreenInfo? currentScreen)
        {
            _screens = screens;
            _currentScreen = currentScreen;
        }

        public AwWindow? NativeWindow => null;
        public bool IsVisible { get; set; }
        public bool IsClosed { get; private set; }
        public bool IsActive { get; set; }
        public WindowState WindowState { get; set; } = WindowState.Normal;
        public (double X, double Y) Position { get; set; }
        public (double Width, double Height) ClientSize { get; set; } = (1280, 800);
        public int ShowCallCount { get; private set; }
        public int CloseCallCount { get; private set; }
        public int HideCallCount { get; private set; }
        public int ShowAndActivateCallCount { get; private set; }
        public bool CancelNextClose { get; set; }
        public bool CancelBeforeClosingHooks { get; set; }
        public bool ThrowOnShow { get; set; }
        public bool HasClosingSubscribers => ClosingRequested != null;

        public event Action? Activated;
        public event Action<bool>? IsActiveChanged;
        public event Action? PositionChanged;
        public event Action<AwBrowserWindows.BrowserWindowClosingArgs>? ClosingRequested;
        public event Action? Closed;

        public (double X, double Y) GetPosition() => Position;
        public void SetPosition(double x, double y)
        {
            Position = (x, y);
            PositionChanged?.Invoke();
        }

        public (double Width, double Height) GetClientSize() => ClientSize;
        public BrowserScreenInfo? GetCurrentScreen() => _currentScreen;
        public IReadOnlyList<BrowserScreenInfo> GetScreens() => _screens;

        public void Show()
        {
            ShowCallCount++;
            if (ThrowOnShow)
                throw new InvalidOperationException("Simulated native window Show failure");
            IsVisible = true;
            IsActive = true;
        }

        public void Hide()
        {
            HideCallCount++;
            IsVisible = false;
            IsActive = false;
        }

        public void ShowAndActivate()
        {
            ShowAndActivateCallCount++;
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            IsVisible = true;
            IsActive = true;
        }

        public void Close()
        {
            CloseCallCount++;
            if (IsClosed)
                return;

            var args = new AwBrowserWindows.BrowserWindowClosingArgs
            {
                Cancel = CancelBeforeClosingHooks
            };
            ClosingRequested?.Invoke(args);
            if (args.Cancel || CancelNextClose)
                return;

            IsVisible = false;
            IsActive = false;
            IsClosed = true;
            Closed?.Invoke();
        }

        public void SimulateActivated()
        {
            if (IsClosed) return;
            IsActive = true;
            Activated?.Invoke();
        }

        public void SimulateIsActiveChanged(bool active)
        {
            if (IsClosed) return;
            IsActive = active;
            IsActiveChanged?.Invoke(active);
        }

        public void MoveAndResize(double x, double y, double width, double height)
        {
            Position = (x, y);
            ClientSize = (width, height);
            PositionChanged?.Invoke();
        }
    }

    private sealed class CreatedRecord
    {
        public required string Id { get; init; }
        public required string? Path { get; init; }
        public required BrowserWindowPlacement Placement { get; init; }
        public required FakeBrowserWindowHost Host { get; init; }
        public required FakeServiceScope Scope { get; init; }
        public required CompatMainWindow CompatWindow { get; init; }
        public CompatMainWindow? AttachedOwner { get; set; }
        public bool CanCloseImmediately { get; set; } = true;
    }

    private sealed class FakeBrowserWindowFactory : AwBrowserWindows.IBrowserWindowFactory
    {
        private readonly BrowserScreenInfo _screen;
        private readonly List<string> _routeLog;
        private int _counter;

        public FakeBrowserWindowFactory(BrowserScreenInfo screen, List<string> routeLog)
        {
            _screen = screen;
            _routeLog = routeLog;
        }

        public List<CreatedRecord> Created { get; } = [];
        public bool ThrowOnCreate { get; set; }
        public bool ThrowOnShow { get; set; }

        public AwBrowserWindows.CreatedBrowserWindow? CreateSecondary(string? normalizedPath, BrowserWindowPlacement placement)
        {
            if (ThrowOnCreate)
                throw new InvalidOperationException("Simulated factory failure");

            var id = $"secondary-{++_counter}";
            var scope = new FakeServiceScope();
            var host = new FakeBrowserWindowHost([_screen], _screen)
            {
                ClientSize = (placement.NormalWidth, placement.NormalHeight),
                ThrowOnShow = ThrowOnShow
            };
            var compat = new CompatMainWindow();
            var record = new CreatedRecord
            {
                Id = id,
                Path = normalizedPath,
                Placement = placement,
                Host = host,
                Scope = scope,
                CompatWindow = compat
            };
            Created.Add(record);

            return new AwBrowserWindows.CreatedBrowserWindow(
                host,
                AwWindow: null,
                compat,
                ActivateRoutes: () => _routeLog.Add(id),
                Scope: scope,
                ViewModel: null,
                Shell: null,
                Services: scope.ServiceProvider,
                AttachOwner: owner => record.AttachedOwner = owner,
                AfterShow: null,
                CanCloseImmediately: () => record.CanCloseImmediately);
        }
    }
}
