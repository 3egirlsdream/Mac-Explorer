using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using MacExplorer;
using MacExplorer.Services;
using MacExplorer.Views;
using Xunit;
#if WINDOWS
using MacExplorer.AwAUI.Platform.Windows;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Platforms.Windows.Services;
using Microsoft.Extensions.DependencyInjection;
#endif

namespace MacExplorer.AwAUI.Tests;

[Collection("WindowsDefaultAppSerial")]
public sealed class WindowsDefaultTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _subDir;
    private readonly string _tempFile;

    private readonly Window? _origMainWindow;
    private readonly List<Window> _origWindows;
    private readonly Action<int>? _origShutdownAction;
    private readonly Action<string, bool>? _origExternalLaunchTarget;
    private readonly Func<string, Task<bool>>? _origRevealHandler;
    private readonly Func<string[], bool>? _origVirtualForwarder;
    private readonly Action<Window>? _origActivatedOverride;
    private readonly Action<IntPtr>? _origBringToFrontOverride;
    private readonly Action<string?>? _origOpenNewTab;
    private readonly bool _origShuttingDown;
    private readonly bool _origExplicitExit;

    public WindowsDefaultTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"fkfinder-win-default-tests-{Guid.NewGuid():N}");
        _subDir = Path.Combine(_tempDir, "SubFolder");
        Directory.CreateDirectory(_subDir);
        _tempFile = Path.Combine(_subDir, "sample.txt");
        File.WriteAllText(_tempFile, "test");

        _origMainWindow = App.DesktopLifetime.MainWindow;
        _origWindows = [.. App.DesktopLifetime.WindowList];
        _origShutdownAction = App.DesktopLifetime.ShutdownAction;
        _origExternalLaunchTarget = App.OnExternalLaunchTarget;
        _origRevealHandler = App.OnRevealPathInMainWindow;
        _origVirtualForwarder = App.ForwardVirtualShellArgumentOverride;
        _origActivatedOverride = App.MainWindowActivatedOverride;
        _origBringToFrontOverride = App.BringWindowToFrontOverride;
        _origOpenNewTab = MainWindow.OnOpenNewTab;
        _origShuttingDown = App.IsShuttingDown;
        _origExplicitExit = App.IsExplicitExitRequested;

        App.DesktopLifetime.MainWindow = null;
        App.DesktopLifetime.WindowList.Clear();
        App.DesktopLifetime.ShutdownAction = null;
        App.OnExternalLaunchTarget = null;
        App.OnRevealPathInMainWindow = null;
        App.ForwardVirtualShellArgumentOverride = null;
        App.MainWindowActivatedOverride = null;
        App.BringWindowToFrontOverride = null;
        MainWindow.OnOpenNewTab = null;
        App.IsShuttingDown = false;
        App.IsExplicitExitRequested = false;
    }

    public void Dispose()
    {
        App.DesktopLifetime.MainWindow = _origMainWindow;
        App.DesktopLifetime.WindowList.Clear();
        App.DesktopLifetime.WindowList.AddRange(_origWindows);
        App.DesktopLifetime.ShutdownAction = _origShutdownAction;
        App.OnExternalLaunchTarget = _origExternalLaunchTarget;
        App.OnRevealPathInMainWindow = _origRevealHandler;
        App.ForwardVirtualShellArgumentOverride = _origVirtualForwarder;
        App.MainWindowActivatedOverride = _origActivatedOverride;
        App.BringWindowToFrontOverride = _origBringToFrontOverride;
        MainWindow.OnOpenNewTab = _origOpenNewTab;
        App.IsShuttingDown = _origShuttingDown;
        App.IsExplicitExitRequested = _origExplicitExit;

        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("::{20D04FE0-3AEA-1069-A2D8-08002B30309D}")]
    [InlineData("::{F874310E-B6B7-47DC-BC84-B9E6B38F5903}")]
    [InlineData("::{679F85CB-0220-4080-B29B-5540CC05AAB6}")]
    [InlineData("shell:MyComputerFolder")]
    [InlineData("shell:HomeFolder")]
    [InlineData("\"shell:MyComputerFolder\"")]
    public void ParseWindowsLaunchTarget_HomeShellTargets_MapToHomeAndNotVirtualForward(string arg)
    {
        Assert.True(App.IsWindowsHomeShellTarget(arg));
        Assert.False(App.IsWindowsVirtualShellTarget(arg));

        var (path, reveal) = App.ParseWindowsLaunchTarget([arg]);
        Assert.Equal(VirtualPath.Home, path);
        Assert.False(reveal);
        Assert.Equal(WindowsPreLaunchAction.ForwardToRunningInstance, App.ClassifyWindowsPreLaunch([arg], bypassSingleInstance: false));
    }

    [Theory]
    [InlineData("::{26EE0668-A00A-44D7-9371-BEB064C98683}")]
    [InlineData("shell:ControlPanelFolder")]
    [InlineData("search-ms:query=report")]
    [InlineData("ms-settings:display")]
    public void ClassifyWindowsPreLaunch_VirtualShellTargets_ForwardToExplorer(string arg)
    {
        Assert.True(App.IsWindowsVirtualShellTarget(arg));
        Assert.Equal(WindowsPreLaunchAction.ForwardVirtualShellToExplorer, App.ClassifyWindowsPreLaunch([arg], bypassSingleInstance: false));
        Assert.Equal(WindowsPreLaunchAction.ForwardVirtualShellToExplorer, App.ClassifyWindowsPreLaunch([arg], bypassSingleInstance: true));

        var (path, reveal) = App.ParseWindowsLaunchTarget([arg]);
        Assert.Null(path);
        Assert.False(reveal);
    }

    [Fact]
    public void ClassifyWindowsPreLaunch_SpecialCliArguments_TakePriority()
    {
        Assert.Equal(
            WindowsPreLaunchAction.RestoreDefaultFileManager,
            App.ClassifyWindowsPreLaunch(["--restore-default-fm"], bypassSingleInstance: false));
        Assert.Equal(
            WindowsPreLaunchAction.RunDelegateExecuteServer,
            App.ClassifyWindowsPreLaunch(["--delegate-execute"], bypassSingleInstance: false));
        Assert.Equal(
            WindowsPreLaunchAction.ContinueNormalStartup,
            App.ClassifyWindowsPreLaunch([_subDir], bypassSingleInstance: true));
        Assert.Equal(
            WindowsPreLaunchAction.ForwardToRunningInstance,
            App.ClassifyWindowsPreLaunch([_subDir], bypassSingleInstance: false));
    }

    [Fact]
    public void ShouldBypassWindowsIntegration_DetectsTestBenchAndSmokeFlags()
    {
        Assert.False(App.ShouldBypassWindowsIntegration([_subDir], testRoot: null, benchIpcDir: null));
        Assert.True(App.ShouldBypassWindowsIntegration([_subDir], testRoot: _tempDir, benchIpcDir: null));
        Assert.True(App.ShouldBypassWindowsIntegration([_subDir], testRoot: null, benchIpcDir: _tempDir));
        Assert.True(App.ShouldBypassWindowsIntegration(["--di-smoke"]));
        Assert.True(App.ShouldBypassWindowsIntegration(["--smoke-capture", _tempDir]));
        Assert.True(App.ShouldBypassWindowsIntegration(["--verify-interactions"]));
        Assert.True(App.ShouldBypassWindowsIntegration(["--real-test-ipc", _tempDir]));
    }

    [Fact]
    public void ParseWindowsLaunchTarget_HandlesDirectoryFileSelectFlagsAndSkipsValueFlags()
    {
        var (dirPath, dirReveal) = App.ParseWindowsLaunchTarget([_subDir]);
        Assert.Equal(Path.GetFullPath(_subDir), dirPath);
        Assert.False(dirReveal);

        var (filePath, fileReveal) = App.ParseWindowsLaunchTarget([_tempFile]);
        Assert.Equal(Path.GetFullPath(_tempFile), filePath);
        Assert.True(fileReveal);

        var (selectCommaPath, selectCommaReveal) = App.ParseWindowsLaunchTarget([$" /select,\"{_tempFile}\" "]);
        Assert.Equal(Path.GetFullPath(_tempFile), selectCommaPath);
        Assert.True(selectCommaReveal);

        var (selectEqPath, selectEqReveal) = App.ParseWindowsLaunchTarget([$"--select={_subDir}"]);
        Assert.Equal(Path.GetFullPath(_subDir), selectEqPath);
        Assert.True(selectEqReveal);

        var (selectPairPath, selectPairReveal) = App.ParseWindowsLaunchTarget(["/select", _tempFile]);
        Assert.Equal(Path.GetFullPath(_tempFile), selectPairPath);
        Assert.True(selectPairReveal);

        var (skippedPath, skippedReveal) = App.ParseWindowsLaunchTarget(["--smoke-capture", _subDir, "--real-test-ipc", _tempDir]);
        Assert.Null(skippedPath);
        Assert.False(skippedReveal);
    }

    [Theory]
    [InlineData(VirtualPath.Home, VirtualPath.Home)]
    [InlineData("__HOME__", VirtualPath.Home)]
    [InlineData(VirtualPath.Settings, VirtualPath.Settings)]
    [InlineData(VirtualPath.Disks, VirtualPath.Disks)]
    [InlineData(VirtualPath.Network, VirtualPath.Network)]
    [InlineData(VirtualPath.Git, VirtualPath.Git)]
    [InlineData("__plugin:demo:main", "__plugin:demo:main")]
    [InlineData("__ai:textsearch", "__ai:textsearch")]
    public void ParseWindowsLaunchTarget_AppVirtualPaths_RecognizedWithoutReveal(string raw, string expected)
    {
        var (path, reveal) = App.ParseWindowsLaunchTarget([raw]);
        Assert.Equal(expected, path);
        Assert.False(reveal);
    }

    [Fact]
    public void ShowMainWindow_RestoresMinimizedWindowAndBringsHandleToFront()
    {
        var fakeWindow = new ProbeWindow(new IntPtr(0x1234))
        {
            ProbeIsVisible = false,
            ProbeIsActive = false,
            ProbeWindowState = WindowState.Minimized
        };
        App.DesktopLifetime.MainWindow = fakeWindow;

        Window? activatedWindow = null;
        var broughtHwnd = IntPtr.Zero;
        App.MainWindowActivatedOverride = w => activatedWindow = w;
        App.BringWindowToFrontOverride = h => broughtHwnd = h;

        var returned = App.ShowMainWindow();

        Assert.Same(fakeWindow, returned);
        Assert.Same(fakeWindow, activatedWindow);
        Assert.Equal(WindowState.Normal, fakeWindow.WindowState);
        Assert.Equal(new IntPtr(0x1234), broughtHwnd);
    }

    [Fact]
    public void ShowMainWindow_WhenNoWindowExists_ReturnsNullSafely()
    {
        Assert.Null(App.ShowMainWindow());
    }

    [Fact]
    public void HandleWindowsLaunchArgs_VirtualShellTarget_ForwardsWithoutActivatingWindow()
    {
        var mainWindow = new MainWindow();
        App.DesktopLifetime.MainWindow = mainWindow;
        App.DesktopLifetime.WindowList.Add(mainWindow);

        var activated = false;
        App.MainWindowActivatedOverride = _ => activated = true;

        string[]? forwarded = null;
        App.ForwardVirtualShellArgumentOverride = args =>
        {
            forwarded = args;
            return true;
        };

        var openedTabs = new List<string?>();
        MainWindow.OnOpenNewTab = p => openedTabs.Add(p);

        App.HandleWindowsLaunchArgs(["shell:ControlPanelFolder"]);

        Assert.NotNull(forwarded);
        Assert.Equal(new[] { "shell:ControlPanelFolder" }, forwarded);
        Assert.False(activated);
        Assert.Empty(openedTabs);
    }

    [Fact]
    public void HandleWindowsLaunchArgs_ForwardsDirectoryRevealHomeAndVirtualPaths()
    {
        var mainWindow = new MainWindow();
        App.DesktopLifetime.MainWindow = mainWindow;
        App.DesktopLifetime.WindowList.Add(mainWindow);

        var activations = 0;
        App.MainWindowActivatedOverride = _ => activations++;

        var externalCalls = new List<(string Path, bool Reveal)>();
        App.OnExternalLaunchTarget = (path, reveal) => externalCalls.Add((path, reveal));

        var newTabs = new List<string?>();
        MainWindow.OnOpenNewTab = p => newTabs.Add(p);

        // 1. Directory -> external launch target (reveal = false)
        App.HandleWindowsLaunchArgs([_subDir]);
        // 2. /select,<file> -> external launch target (reveal = true)
        App.HandleWindowsLaunchArgs([ $"/select,{_tempFile}" ]);
        // 3. Home CLSID -> VirtualPath.Home
        App.HandleWindowsLaunchArgs(["::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"]);
        // 4. Non-home app VirtualPath -> MainWindow.OpenNewTabAsync
        App.HandleWindowsLaunchArgs([VirtualPath.Settings]);
        // 5. Empty args -> activate only
        App.HandleWindowsLaunchArgs([]);

        Assert.Equal(5, activations);
        Assert.Equal(
            new (string Path, bool Reveal)[]
            {
                (Path.GetFullPath(_subDir), false),
                (Path.GetFullPath(_tempFile), true),
                (VirtualPath.Home, false)
            },
            externalCalls);
        Assert.Equal(new string?[] { VirtualPath.Settings }, newTabs);
    }

    [Fact]
    public void HandleWindowsLaunchArgs_FallsBackToMainWindowNewTabAndRevealHook_WhenExternalHandlerUnset()
    {
        var mainWindow = new MainWindow();
        App.DesktopLifetime.MainWindow = mainWindow;
        App.DesktopLifetime.WindowList.Add(mainWindow);

        var openedTabs = new List<string?>();
        MainWindow.OnOpenNewTab = p => openedTabs.Add(p);

        var revealed = new List<string>();
        App.OnRevealPathInMainWindow = p =>
        {
            revealed.Add(p);
            return Task.FromResult(true);
        };

        App.HandleWindowsLaunchArgs([_subDir]);
        App.HandleWindowsLaunchArgs(["/select", _tempFile]);

        Assert.Equal(new string?[] { Path.GetFullPath(_subDir) }, openedTabs);
        Assert.Equal(new[] { Path.GetFullPath(_tempFile) }, revealed);
    }

    [Fact]
    public void HandleWindowsLaunchArgs_ExitBackground_RequestsExplicitShutdown()
    {
        var shutdownCodes = new List<int>();
        App.DesktopLifetime.ShutdownAction = code => shutdownCodes.Add(code);

        App.HandleWindowsLaunchArgs([App.ExitBackgroundCliArgument]);

        Assert.True(App.IsExplicitExitRequested);
        Assert.Equal(new[] { 0 }, shutdownCodes);
    }

    [Fact]
    public void HandleWindowsLaunchArgs_WhileShuttingDown_IsIgnored()
    {
        App.IsShuttingDown = true;
        var called = false;
        App.OnExternalLaunchTarget = (_, _) => called = true;

        App.HandleWindowsLaunchArgs([_subDir]);

        Assert.False(called);
    }

#if WINDOWS
    [Fact]
    public void WindowsPlatformModule_RegistersRealWindowsDefaultAppService()
    {
        var services = new ServiceCollection();
        new WindowsPlatformModule().RegisterPlatformServices(services);

        Assert.Contains(services, d =>
            d.ServiceType == typeof(IDefaultAppService)
            && d.ImplementationType == typeof(WindowsDefaultAppService));
    }

    [Fact]
    public void WindowsDelegateExecuteServer_BuildLaunchArgs_CoversFileFolderHomeAndVirtualShell()
    {
        Assert.Equal(
            new[] { "/select", Path.GetFullPath(_tempFile) },
            WindowsDelegateExecuteServer.BuildLaunchArgs([_tempFile], _subDir));

        Assert.Equal(
            new[] { "/select", Path.GetFullPath(_subDir) },
            WindowsDelegateExecuteServer.BuildLaunchArgs([_subDir], _tempDir));

        Assert.Equal(
            new[] { Path.GetFullPath(_subDir) },
            WindowsDelegateExecuteServer.BuildLaunchArgs([_subDir], null));

        Assert.Equal(
            new[] { "::{20D04FE0-3AEA-1069-A2D8-08002B30309D}" },
            WindowsDelegateExecuteServer.BuildLaunchArgs(["::{20D04FE0-3AEA-1069-A2D8-08002B30309D}"], null));

        Assert.Equal(
            new[] { "shell:ControlPanelFolder" },
            WindowsDelegateExecuteServer.BuildLaunchArgs(["shell:ControlPanelFolder"], null));
    }

    [Fact]
    public void WindowsLaunchBridge_EnableWithoutRuntimeIntegrationAndRelease_WiresAndUnwiresCleanly()
    {
        var received = new List<(string Path, bool Reveal)>();
        var exited = false;

        using var bridge = new WindowsLaunchBridge();
        bridge.Enable(
            onExternalLaunchTarget: (path, reveal) => received.Add((path, reveal)),
            enableRuntimeIntegration: false,
            onExplicitExit: () => exited = true);

        Assert.True(bridge.IsEnabled);
        Assert.NotNull(App.OnExternalLaunchTarget);
        Assert.NotNull(App.DesktopLifetime.ShutdownAction);

        App.HandleWindowsLaunchArgs([_subDir]);
        Assert.Equal(new (string Path, bool Reveal)[] { (Path.GetFullPath(_subDir), false) }, received);

        App.HandleWindowsLaunchArgs([App.ExitBackgroundCliArgument]);
        Assert.True(exited);

        bridge.Release();
        Assert.False(bridge.IsEnabled);
        Assert.Null(App.OnExternalLaunchTarget);
        Assert.Null(App.DesktopLifetime.ShutdownAction);
    }
#endif

    private sealed class ProbeWindow(IntPtr handle) : Window
    {
        public bool ProbeIsVisible { get; set; } = true;
        public bool ProbeIsActive { get; set; }
        public WindowState ProbeWindowState { get; set; } = WindowState.Normal;

        public override bool IsVisible => ProbeIsVisible;
        public override bool IsActive => ProbeIsActive;
        public override WindowState WindowState
        {
            get => ProbeWindowState;
            set => ProbeWindowState = value;
        }
        public override IPlatformHandle? TryGetPlatformHandle() => new PlatformHandle(handle, "HWND");
    }
}
