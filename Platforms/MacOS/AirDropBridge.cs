#if !WINDOWS
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using MacExplorer.Services;

namespace Avalonia.Platform
{
    /// <summary>
    /// Avalonia 12 macOS top-level handle contract required by shared
    /// <c>Platforms/MacOS/MacAirDropService.cs</c>.
    /// </summary>
    public interface IMacOSTopLevelPlatformHandle : IPlatformHandle
    {
        IntPtr NSView { get; }
        IntPtr NSWindow { get; }
    }
}

namespace MacExplorer.Platforms.MacOS
{
    internal sealed class MacTopLevelPlatformHandle(IntPtr nsView, IntPtr nsWindow = default) : IMacOSTopLevelPlatformHandle
    {
        public IntPtr NSView { get; } = nsView;
        public IntPtr NSWindow { get; } = nsWindow;
        public IntPtr Handle => NSView != IntPtr.Zero ? NSView : NSWindow;
        public string? HandleDescriptor => NSView != IntPtr.Zero
            ? "NSView"
            : (NSWindow != IntPtr.Zero ? "NSWindow" : null);
    }

    /// <summary>
    /// Bridges AwAUI windows (<see cref="AwHostBridge"/> and <see cref="global::AwAUI.MacOS.MacWindow"/>)
    /// to the shared <see cref="MacAirDropService"/> by resolving a native AppKit <c>NSView</c>
    /// and exposing it through <see cref="IMacOSTopLevelPlatformHandle"/>.
    /// </summary>
    public sealed class AirDropBridge : IAirDropService
    {
        private readonly IAirDropService _inner;
        private readonly Func<Window?, (IntPtr NSView, IntPtr NSWindow)>? _handleResolver;
        private readonly Func<IntPtr, IntPtr> _contentViewResolver;

        public AirDropBridge()
            : this(new MacAirDropService(), handleResolver: null, contentViewResolver: null)
        {
        }

        internal AirDropBridge(
            IAirDropService inner,
            Func<Window?, (IntPtr NSView, IntPtr NSWindow)>? handleResolver = null,
            Func<IntPtr, IntPtr>? contentViewResolver = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _handleResolver = handleResolver;
            _contentViewResolver = contentViewResolver ?? ResolveContentViewFromNSWindow;
        }

        public bool IsSupported => _inner.IsSupported;

        public Task SendAsync(Window? owner, IReadOnlyList<string> paths)
        {
            ArgumentNullException.ThrowIfNull(paths);
            var adaptedOwner = new AirDropOwnerWindowAdapter(owner, ResolveNativeHandles);
            return _inner.SendAsync(adaptedOwner, paths);
        }

        internal (IntPtr NSView, IntPtr NSWindow) ResolveNativeHandles(Window? owner)
        {
            if (_handleResolver != null)
                return _handleResolver(owner);

            var fromOwner = ResolveFromCompatWindow(owner);
            if (fromOwner.NSView != IntPtr.Zero)
                return fromOwner;

            var fromHostBridge = ResolveFromAwWindow(AwHostBridge.MainWindow);
            if (fromHostBridge.NSView != IntPtr.Zero)
                return fromHostBridge;

            var desktopMain = App.DesktopLifetime.MainWindow;
            if (desktopMain != null && !ReferenceEquals(desktopMain, owner))
            {
                var fromDesktopMain = ResolveFromCompatWindow(desktopMain);
                if (fromDesktopMain.NSView != IntPtr.Zero)
                    return fromDesktopMain;
            }

            return default;
        }

        private (IntPtr NSView, IntPtr NSWindow) ResolveFromCompatWindow(Window? window)
        {
            if (window == null)
                return default;

            IPlatformHandle? platformHandle = null;
            try
            {
                platformHandle = window.TryGetPlatformHandle();
            }
            catch
            {
            }

            if (platformHandle is IMacOSTopLevelPlatformHandle macHandle && macHandle.NSView != IntPtr.Zero)
                return (macHandle.NSView, macHandle.NSWindow);

            var fromAw = ResolveFromAwWindow(window.AwWindow);
            if (fromAw.NSView != IntPtr.Zero)
                return fromAw;

            if (platformHandle != null)
                return ResolveFromDescriptorHandle(platformHandle.Handle, platformHandle.HandleDescriptor, _contentViewResolver);

            return default;
        }

        internal (IntPtr NSView, IntPtr NSWindow) ResolveFromAwWindow(global::AwAUI.UI.Window? awWindow)
        {
            if (awWindow == null)
                return default;

            if (awWindow.Host?.Window is global::AwAUI.MacOS.MacWindow macWindow)
            {
                var fromMacWindow = ResolveFromMacWindowHandles(macWindow.ViewHandle, macWindow.WindowHandle, _contentViewResolver);
                if (fromMacWindow.NSView != IntPtr.Zero)
                    return fromMacWindow;
            }

            try
            {
                var awHandle = awWindow.TryGetPlatformHandle();
                if (awHandle.HasValue)
                    return ResolveFromDescriptorHandle(awHandle.Value.Handle, awHandle.Value.HandleDescriptor, _contentViewResolver);
            }
            catch
            {
            }

            return default;
        }

        internal static (IntPtr NSView, IntPtr NSWindow) ResolveFromMacWindowHandles(
            IntPtr viewHandle,
            IntPtr windowHandle,
            Func<IntPtr, IntPtr>? contentViewResolver = null)
        {
            if (viewHandle != IntPtr.Zero)
                return (viewHandle, windowHandle);

            if (windowHandle != IntPtr.Zero)
            {
                var contentView = (contentViewResolver ?? ResolveContentViewFromNSWindow)(windowHandle);
                if (contentView != IntPtr.Zero)
                    return (contentView, windowHandle);
            }

            return default;
        }

        internal static (IntPtr NSView, IntPtr NSWindow) ResolveFromDescriptorHandle(
            IntPtr handle,
            string? descriptor,
            Func<IntPtr, IntPtr>? contentViewResolver = null)
        {
            if (handle == IntPtr.Zero || string.IsNullOrWhiteSpace(descriptor))
                return default;

            if (string.Equals(descriptor, "NSView", StringComparison.OrdinalIgnoreCase))
                return (handle, IntPtr.Zero);

            if (string.Equals(descriptor, "NSWindow", StringComparison.OrdinalIgnoreCase))
            {
                var contentView = (contentViewResolver ?? ResolveContentViewFromNSWindow)(handle);
                if (contentView != IntPtr.Zero)
                    return (contentView, handle);
            }

            return default;
        }

        private static IntPtr ResolveContentViewFromNSWindow(IntPtr nsWindow)
        {
            if (!OperatingSystem.IsMacOS() || nsWindow == IntPtr.Zero)
                return IntPtr.Zero;

            try
            {
                return objc_msgSend(nsWindow, sel_registerName("contentView"));
            }
            catch
            {
                return IntPtr.Zero;
            }
        }

        [DllImport("/usr/lib/libobjc.A.dylib")]
        private static extern IntPtr sel_registerName(string name);

        [DllImport("/usr/lib/libobjc.A.dylib")]
        private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr selector);

        private sealed class AirDropOwnerWindowAdapter(
            Window? originalOwner,
            Func<Window?, (IntPtr NSView, IntPtr NSWindow)> resolveHandles) : Window
        {
            public override IPlatformHandle? TryGetPlatformHandle()
            {
                var (nsView, nsWindow) = resolveHandles(originalOwner);
                return nsView != IntPtr.Zero ? new MacTopLevelPlatformHandle(nsView, nsWindow) : null;
            }
        }
    }
}
#endif
