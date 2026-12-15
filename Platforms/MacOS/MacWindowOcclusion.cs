using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace MacExplorer.Platforms.MacOS;

/// <summary>Checks whether a top-level window is hidden, minimized, or occluded by other windows.</summary>
internal static class MacWindowOcclusion
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void OcclusionCallback(int occluded);

    internal static bool IsWindowOccluded(Window window)
    {
        if (!window.IsVisible || window.WindowState == WindowState.Minimized)
            return true;
        if (!OperatingSystem.IsMacOS())
            return false;
        var view = GetNativeView(window);
        if (view == IntPtr.Zero)
            return false;
        try { return NativeIsOccluded(view) == 1; }
        catch (DllNotFoundException) { return false; }
        catch (EntryPointNotFoundException) { return false; }
    }

    internal static IDisposable? Observe(Window window, Action<bool> onOcclusionChanged)
    {
        if (!OperatingSystem.IsMacOS())
            return null;
        return new NativeOcclusionSubscription(window, onOcclusionChanged);
    }

    internal static IntPtr GetNativeView(TopLevel topLevel)
    {
        if (!OperatingSystem.IsMacOS()) return IntPtr.Zero;
        var handle = topLevel.TryGetPlatformHandle();
        return handle is IMacOSTopLevelPlatformHandle mac ? mac.NSView
            : handle?.HandleDescriptor == "NSView" ? handle.Handle : IntPtr.Zero;
    }

    private sealed class NativeOcclusionSubscription : IDisposable
    {
        private readonly Window _window;
        private readonly OcclusionCallback _callback;
        private IntPtr _handle;
        private bool _disposed;

        public NativeOcclusionSubscription(Window window, Action<bool> onOcclusionChanged)
        {
            _window = window;
            _callback = occluded =>
            {
                try { onOcclusionChanged(occluded == 1); }
                catch { }
            };
            TryAttach();
            Dispatcher.UIThread.Post(TryAttach, DispatcherPriority.Loaded);
            _window.Activated += OnWindowActivated;
        }

        private void OnWindowActivated(object? sender, EventArgs e) => TryAttach();

        private void TryAttach()
        {
            if (_disposed || _handle != IntPtr.Zero) return;
            var view = GetNativeView(_window);
            if (view == IntPtr.Zero) return;
            try { _handle = NativeObserve(view, _callback); }
            catch (DllNotFoundException) { _disposed = true; }
            catch (EntryPointNotFoundException) { _disposed = true; }
        }

        public void Dispose()
        {
            if (_disposed && _handle == IntPtr.Zero) return;
            _disposed = true;
            _window.Activated -= OnWindowActivated;
            if (_handle != IntPtr.Zero)
            {
                try { NativeUnobserve(_handle); }
                catch { }
                _handle = IntPtr.Zero;
            }
            GC.KeepAlive(_callback);
        }
    }

    [DllImport("libMacExplorerNativeDrag", EntryPoint = "me_window_is_occluded")]
    private static extern int NativeIsOccluded(IntPtr view);

    [DllImport("libMacExplorerNativeDrag", EntryPoint = "me_window_occlusion_observe")]
    private static extern IntPtr NativeObserve(IntPtr view, OcclusionCallback callback);

    [DllImport("libMacExplorerNativeDrag", EntryPoint = "me_window_occlusion_unobserve")]
    private static extern void NativeUnobserve(IntPtr handle);
}
