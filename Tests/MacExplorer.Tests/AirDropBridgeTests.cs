using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
#if !WINDOWS
using MacExplorer.Platforms.MacOS;
#endif

namespace MacExplorer.AwAUI.Tests;

public sealed class AirDropBridgeTests
{
#if !WINDOWS
    [Fact]
    public void ResolveFromMacWindowHandles_PrefersViewHandleOverWindowHandle()
    {
        var expectedView = new IntPtr(0x1111);
        var expectedWindow = new IntPtr(0x2222);
        var queriedContentView = false;

        var resolved = AirDropBridge.ResolveFromMacWindowHandles(
            expectedView,
            expectedWindow,
            _ =>
            {
                queriedContentView = true;
                return new IntPtr(0x9999);
            });

        Assert.False(queriedContentView);
        Assert.Equal(expectedView, resolved.NSView);
        Assert.Equal(expectedWindow, resolved.NSWindow);
    }

    [Fact]
    public void ResolveFromMacWindowHandles_FallsBackToWindowContentView_WhenViewHandleIsZero()
    {
        var expectedWindow = new IntPtr(0x2222);
        var expectedContentView = new IntPtr(0x3333);

        var resolved = AirDropBridge.ResolveFromMacWindowHandles(
            IntPtr.Zero,
            expectedWindow,
            win => win == expectedWindow ? expectedContentView : IntPtr.Zero);

        Assert.Equal(expectedContentView, resolved.NSView);
        Assert.Equal(expectedWindow, resolved.NSWindow);
    }

    [Fact]
    public void ResolveFromMacWindowHandles_ReturnsZero_WhenBothHandlesAreZero()
    {
        var resolved = AirDropBridge.ResolveFromMacWindowHandles(
            IntPtr.Zero,
            IntPtr.Zero,
            _ => new IntPtr(0x9999));

        Assert.Equal(IntPtr.Zero, resolved.NSView);
        Assert.Equal(IntPtr.Zero, resolved.NSWindow);
    }

    [Fact]
    public void ResolveFromDescriptorHandle_HandlesNSViewNSWindow_AndRejectsUnknownDescriptors()
    {
        var nsView = new IntPtr(0x4001);
        var nsWindow = new IntPtr(0x4002);
        var resolvedContentView = new IntPtr(0x4003);

        var fromView = AirDropBridge.ResolveFromDescriptorHandle(nsView, "NSView", _ => IntPtr.Zero);
        Assert.Equal(nsView, fromView.NSView);
        Assert.Equal(IntPtr.Zero, fromView.NSWindow);

        var fromWindow = AirDropBridge.ResolveFromDescriptorHandle(
            nsWindow,
            "NSWindow",
            win => win == nsWindow ? resolvedContentView : IntPtr.Zero);
        Assert.Equal(resolvedContentView, fromWindow.NSView);
        Assert.Equal(nsWindow, fromWindow.NSWindow);

        var fromUnknown = AirDropBridge.ResolveFromDescriptorHandle(new IntPtr(0x4004), "HWND", _ => new IntPtr(0x4005));
        Assert.Equal(IntPtr.Zero, fromUnknown.NSView);
        Assert.Equal(IntPtr.Zero, fromUnknown.NSWindow);

        var fromZero = AirDropBridge.ResolveFromDescriptorHandle(IntPtr.Zero, "NSView", _ => IntPtr.Zero);
        Assert.Equal(IntPtr.Zero, fromZero.NSView);
    }

    [Fact]
    public async Task SendAsync_AdaptsIncompatiblePlatformHandle_ToIMacOSTopLevelPlatformHandle()
    {
        var spy = new SpyAirDropService();
        var bridge = new AirDropBridge(spy);
        var owner = new FakeHandleWindow(new PlatformHandle(new IntPtr(0x5100), "NSView"));

        await bridge.SendAsync(owner, ["/tmp/sample.txt"]);

        Assert.Equal(1, spy.CallCount);
        var macHandle = Assert.IsAssignableFrom<IMacOSTopLevelPlatformHandle>(spy.CapturedHandle);
        Assert.Equal(new IntPtr(0x5100), macHandle.NSView);
        Assert.Equal("NSView", macHandle.HandleDescriptor);
    }

    [Fact]
    public async Task SendAsync_WhenOwnerIsNull_ResolvesNativeNSViewFromFallback()
    {
        var spy = new SpyAirDropService();
        var previousHostWindow = AwHostBridge.MainWindow;
        var previousDesktopMain = App.DesktopLifetime.MainWindow;
        var nsWindowPtr = new IntPtr(0x6200);
        var contentViewPtr = new IntPtr(0x6201);

        try
        {
            AwHostBridge.MainWindow = null;
            App.DesktopLifetime.MainWindow = new FakeHandleWindow(new PlatformHandle(nsWindowPtr, "NSWindow"));
            var bridge = new AirDropBridge(
                spy,
                handleResolver: null,
                contentViewResolver: win => win == nsWindowPtr ? contentViewPtr : IntPtr.Zero);

            await bridge.SendAsync(null, ["/tmp/sample.txt"]);

            Assert.Equal(1, spy.CallCount);
            var macHandle = Assert.IsAssignableFrom<IMacOSTopLevelPlatformHandle>(spy.CapturedHandle);
            Assert.Equal(contentViewPtr, macHandle.NSView);
            Assert.Equal(nsWindowPtr, macHandle.NSWindow);
        }
        finally
        {
            AwHostBridge.MainWindow = previousHostWindow;
            App.DesktopLifetime.MainWindow = previousDesktopMain;
        }
    }

    [Fact]
    public async Task SendAsync_WhenOwnerIsNullAndResolvedZero_NeverPassesNullHandleToNativeAndThrowsNoWindow()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        EnsureTestUiThreadAccess();
        var tempFile = CreateTempFile();
        try
        {
            var bridge = new AirDropBridge(new MacAirDropService(), handleResolver: _ => default);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                bridge.SendAsync(null, [tempFile]));

            Assert.Equal(LocalizationText.Get("airdrop.no-window"), ex.Message);
        }
        finally
        {
            TryDeleteFile(tempFile);
        }
    }

    [Fact]
    public async Task SendAsync_ValidatesPathsAndRejectsInvalidInputs_BeforeNativeInvocation()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        EnsureTestUiThreadAccess();
        var bridge = new AirDropBridge(new MacAirDropService(), handleResolver: _ => default);

        await Assert.ThrowsAsync<ArgumentNullException>(() => bridge.SendAsync(null, null!));

        var emptyEx = await Assert.ThrowsAsync<IOException>(() => bridge.SendAsync(null, []));
        Assert.Equal(LocalizationText.Get("airdrop.invalid-files"), emptyEx.Message);

        var relativeEx = await Assert.ThrowsAsync<IOException>(() => bridge.SendAsync(null, ["relative/file.txt"]));
        Assert.Equal(LocalizationText.Get("airdrop.invalid-files"), relativeEx.Message);

        var nulEx = await Assert.ThrowsAsync<IOException>(() => bridge.SendAsync(null, ["/tmp/bad\0file.txt"]));
        Assert.Equal(LocalizationText.Get("airdrop.invalid-files"), nulEx.Message);

        var missingPath = Path.Combine(Path.GetTempPath(), $"fkfinder-airdrop-missing-{Guid.NewGuid():N}.txt");
        var missingEx = await Assert.ThrowsAsync<FileNotFoundException>(() => bridge.SendAsync(null, [missingPath]));
        Assert.Equal(LocalizationText.Get("airdrop.invalid-files"), missingEx.Message);
    }

    [Fact]
    public async Task SendAsync_EnforcesDirectoryAccessPermission_BeforeOpeningAirDrop()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        EnsureTestUiThreadAccess();
        var tempFile = CreateTempFile();
        var storePath = Path.Combine(Path.GetTempPath(), $"fkfinder-airdrop-grants-{Guid.NewGuid():N}.json");
        try
        {
            using var restrictedAccess = new DirectoryAccess(
                storePath,
                restricted: true,
                backend: new FakeBookmarkAccess(),
                internalRoots: []);
            using var scope = DirectoryAccess.UseForTests(restrictedAccess);

            var bridge = new AirDropBridge(new MacAirDropService(), handleResolver: _ => default);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => bridge.SendAsync(null, [tempFile]));
        }
        finally
        {
            TryDeleteFile(tempFile);
            TryDeleteFile(storePath);
        }
    }

    [Fact]
    public async Task MacAirDropService_OnCompleted_HandlesSuccessCancellationAndFailure()
    {
        var onCompleted = typeof(MacAirDropService).GetMethod(
            "OnCompleted",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(onCompleted);

        // 1. Success callback (result > 0)
        var successTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var successHandle = GCHandle.Alloc(successTcs);
        onCompleted!.Invoke(null, [GCHandle.ToIntPtr(successHandle), 1, IntPtr.Zero]);
        await successTcs.Task;
        Assert.True(successTcs.Task.IsCompletedSuccessfully);

        // 2. Normal user cancellation callback (result == 0)
        var cancelTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelHandle = GCHandle.Alloc(cancelTcs);
        onCompleted.Invoke(null, [GCHandle.ToIntPtr(cancelHandle), 0, IntPtr.Zero]);
        await cancelTcs.Task;
        Assert.True(cancelTcs.Task.IsCompletedSuccessfully);

        // 3. Failure callback (result < 0) with UTF-8 error detail
        var failTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failHandle = GCHandle.Alloc(failTcs);
        var errorPtr = Marshal.StringToCoTaskMemUTF8("Bluetooth disabled");
        try
        {
            onCompleted.Invoke(null, [GCHandle.ToIntPtr(failHandle), -1, errorPtr]);
        }
        finally
        {
            Marshal.FreeCoTaskMem(errorPtr);
        }

        var ioEx = await Assert.ThrowsAsync<IOException>(() => failTcs.Task);
        Assert.Equal(LocalizationText.Get("airdrop.failed", "Bluetooth disabled"), ioEx.Message);
    }

    [Fact]
    public void MacPlatformModule_RegistersAirDropBridgeForIAirDropService()
    {
        var services = new ServiceCollection();
        new MacPlatformModule().RegisterPlatformServices(services);

        var descriptor = Assert.Single(services, d => d.ServiceType == typeof(IAirDropService));
        Assert.Equal(typeof(AirDropBridge), descriptor.ImplementationType);
    }
#endif

    [Fact]
    public async Task SendAirDropSafeAsync_ShowsLocalizedErrors_AndSuppressesCancellation()
    {
        EnsureTestUiThreadAccess();

        var reported = new List<string>();

        await AwContextMenuBuilder.SendAirDropSafeAsync(
            new ThrowingAirDropService(new DllNotFoundException("libMacExplorerNativeDrag.dylib")),
            owner: null,
            paths: ["/tmp/a.txt"],
            fileList: null,
            showError: reported.Add);
        Assert.Equal(LocalizationText.Get("airdrop.unavailable"), Assert.Single(reported));
        reported.Clear();

        await AwContextMenuBuilder.SendAirDropSafeAsync(
            new ThrowingAirDropService(new EntryPointNotFoundException("me_airdrop_send")),
            owner: null,
            paths: ["/tmp/a.txt"],
            fileList: null,
            showError: reported.Add);
        Assert.Equal(LocalizationText.Get("airdrop.unavailable"), Assert.Single(reported));
        reported.Clear();

        var busyMessage = LocalizationText.Get("airdrop.busy");
        await AwContextMenuBuilder.SendAirDropSafeAsync(
            new ThrowingAirDropService(new IOException(busyMessage)),
            owner: null,
            paths: ["/tmp/a.txt"],
            fileList: null,
            showError: reported.Add);
        Assert.Equal(busyMessage, Assert.Single(reported));
        reported.Clear();

        var noWindowMessage = LocalizationText.Get("airdrop.no-window");
        await AwContextMenuBuilder.SendAirDropSafeAsync(
            new ThrowingAirDropService(new InvalidOperationException(noWindowMessage)),
            owner: null,
            paths: ["/tmp/a.txt"],
            fileList: null,
            showError: reported.Add);
        Assert.Equal(noWindowMessage, Assert.Single(reported));
        reported.Clear();

        await AwContextMenuBuilder.SendAirDropSafeAsync(
            new ThrowingAirDropService(new UnauthorizedAccessException("permission denied")),
            owner: null,
            paths: ["/tmp/a.txt"],
            fileList: null,
            showError: reported.Add);
        Assert.Equal("permission denied", Assert.Single(reported));
        reported.Clear();

        // Cancellation must not emit an error toast.
        await AwContextMenuBuilder.SendAirDropSafeAsync(
            new ThrowingAirDropService(new OperationCanceledException()),
            owner: null,
            paths: ["/tmp/a.txt"],
            fileList: null,
            showError: reported.Add);
        Assert.Empty(reported);

        // Normal completion must not emit an error toast.
        await AwContextMenuBuilder.SendAirDropSafeAsync(
            new SpyAirDropService(),
            owner: null,
            paths: ["/tmp/a.txt"],
            fileList: null,
            showError: reported.Add);
        Assert.Empty(reported);
    }

    private static void EnsureTestUiThreadAccess()
    {
        if (!Dispatcher.UIThread.CheckAccess())
            Dispatcher.SetUiThread();
    }

    private static string CreateTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"fkfinder-airdrop-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "airdrop-test");
        return path;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    private sealed class FakeHandleWindow(IPlatformHandle? handle) : Window
    {
        public override IPlatformHandle? TryGetPlatformHandle() => handle;
    }

    private sealed class SpyAirDropService : IAirDropService
    {
        public bool IsSupported => true;
        public int CallCount { get; private set; }
        public Window? CapturedOwner { get; private set; }
        public IPlatformHandle? CapturedHandle { get; private set; }
        public IReadOnlyList<string>? CapturedPaths { get; private set; }

        public Task SendAsync(Window? owner, IReadOnlyList<string> paths)
        {
            CallCount++;
            CapturedOwner = owner;
            CapturedHandle = owner?.TryGetPlatformHandle();
            CapturedPaths = paths;
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingAirDropService(Exception exception) : IAirDropService
    {
        public bool IsSupported => true;
        public Task SendAsync(Window? owner, IReadOnlyList<string> paths) => Task.FromException(exception);
    }

    private sealed class FakeBookmarkAccess : IBookmarkAccess
    {
        public string Create(string path, bool explicitScope) => "bookmark:" + path;
        public (IntPtr Scope, string? Path, string? Refreshed, bool Stale) Open(string bookmark) => (IntPtr.Zero, null, null, false);
        public void Close(IntPtr scope) { }
        public string RealPath(string path) => Path.GetFullPath(path);
    }
}
