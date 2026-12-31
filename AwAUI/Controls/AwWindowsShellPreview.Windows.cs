#if WINDOWS
using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Input;
using Avalonia.Platform;
using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services.Preview;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Windows native backend for <see cref="AwWindowsShellPreview"/>.
/// Wraps <see cref="WindowsPreviewHandlerHost.WindowsPreviewHandlerView"/> inside a dedicated
/// WS_CHILD container HWND owned by the host top-level window and passed to AwAUI's NativeViewHost.
/// </summary>
internal sealed class WindowsShellPreviewNativeBackend : IWindowsShellPreviewBackend
{
    public static readonly WindowsShellPreviewNativeBackend Instance = new();

    private const uint WS_CHILD = 0x40000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const int COLOR_WINDOW = 5;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const uint WM_SIZE = 0x0005;
    private const int SIZE_MINIMIZED = 1;

    private const string ContainerWindowClassName = "MExplorerAwShellPreviewContainer";
    private static readonly object ClassLock = new();
    private static bool _containerClassRegistered;
    private static readonly ConcurrentDictionary<IntPtr, WeakReference<WindowsShellPreviewNativeSession>> ContainerMap = new();

    public bool IsSupported => OperatingSystem.IsWindows();
    public bool FileExists(string path) => File.Exists(path);

    public bool TryResolveHandlerClsid(string displayExtension, out Guid clsid)
        => WindowsPreviewHandlerHost.TryResolveHandlerClsid(displayExtension, out clsid);

    public IWindowsShellPreviewSession? TryCreateSession(
        Guid clsid,
        string path,
        IntPtr hostParentHwnd,
        bool navigationKeysEnabled,
        bool occluded)
    {
        if (!OperatingSystem.IsWindows() || hostParentHwnd == IntPtr.Zero)
            return null;

        EnsureContainerWindowClass();

        IntPtr containerHwnd;
        unsafe
        {
            // Start at 0x0 clipped until AwAUI's NativeViewHost positions and sizes the container.
            containerHwnd = CreateWindowExW(
                0,
                ContainerWindowClassName,
                string.Empty,
                WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS | (occluded ? 0u : WS_VISIBLE),
                0, 0, 0, 0,
                hostParentHwnd,
                IntPtr.Zero,
                GetModuleHandleW(null),
                IntPtr.Zero);
        }

        if (containerHwnd == IntPtr.Zero)
            return null;

        WindowsPreviewHandlerHost.WindowsPreviewHandlerView? view = null;
        try
        {
            view = new WindowsPreviewHandlerHost.WindowsPreviewHandlerView(
                clsid,
                path,
                navigationKeysEnabled,
                initialWidthPx: 240,
                initialHeightPx: 180);

            var session = new WindowsShellPreviewNativeSession(hostParentHwnd, containerHwnd, view);
            ContainerMap[containerHwnd] = new WeakReference<WindowsShellPreviewNativeSession>(session);

            if (!session.Attach(occluded))
            {
                session.Dispose();
                return null;
            }

            return session;
        }
        catch
        {
            ContainerMap.TryRemove(containerHwnd, out _);
            try { view?.Dispose(); } catch { }
            if (IsWindow(containerHwnd))
                DestroyWindow(containerHwnd);
            return null;
        }
    }

    private static unsafe void EnsureContainerWindowClass()
    {
        lock (ClassLock)
        {
            if (_containerClassRegistered) return;
            fixed (char* className = ContainerWindowClassName)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &ContainerWndProc,
                    hInstance = GetModuleHandleW(null),
                    hbrBackground = (IntPtr)(COLOR_WINDOW + 1),
                    lpszClassName = className
                };
                RegisterClassExW(&wc);
            }
            _containerClassRegistered = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr ContainerWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_SIZE && (int)wParam != SIZE_MINIMIZED)
        {
            var packed = lParam.ToInt64();
            var width = (int)(packed & 0xFFFF);
            var height = (int)((packed >> 16) & 0xFFFF);
            if (width > 0 && height > 0
                && ContainerMap.TryGetValue(hwnd, out var weak)
                && weak.TryGetTarget(out var session))
            {
                session.OnContainerResizedPx(width, height);
            }
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private sealed class WindowsShellPreviewNativeSession : IWindowsShellPreviewSession
    {
        private readonly IntPtr _hostParentHwnd;
        private readonly IntPtr _containerHwnd;
        private readonly WindowsPreviewHandlerHost.WindowsPreviewHandlerView _view;
        private IntPtr _innerHwnd;
        private int _disposed;

        public IntPtr ContainerHandle => _containerHwnd;
        public event Action<PreviewOutcome>? StateChanged;
        public event Action<Key>? KeyForwarded;

        public WindowsShellPreviewNativeSession(
            IntPtr hostParentHwnd,
            IntPtr containerHwnd,
            WindowsPreviewHandlerHost.WindowsPreviewHandlerView view)
        {
            _hostParentHwnd = hostParentHwnd;
            _containerHwnd = containerHwnd;
            _view = view;
        }

        public bool Attach(bool occluded)
        {
            _view.StateChanged += OnViewStateChanged;
            _view.KeyForwarded += OnViewKeyForwarded;

            var innerHandle = _view.CreateNativeControlCore(new PlatformHandle(_containerHwnd, "HWND"));
            _innerHwnd = innerHandle.Handle;
            if (_innerHwnd == IntPtr.Zero)
                return false;

            if (occluded)
                _view.SetOccluded(true);

            return true;
        }

        public void OnContainerResizedPx(int widthPx, int heightPx)
        {
            if (Volatile.Read(ref _disposed) != 0 || widthPx <= 0 || heightPx <= 0)
                return;
            _view.UpdateViewport(widthPx, heightPx, 1.0);
        }

        public void SetOccluded(bool occluded)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _view.SetOccluded(occluded);
            if (_containerHwnd != IntPtr.Zero && IsWindow(_containerHwnd))
                ShowWindow(_containerHwnd, occluded ? SW_HIDE : SW_SHOW);
        }

        public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _view.UpdateViewport(widthDip, heightDip, renderScaling);
        }

        public void RestoreHostFocus()
        {
            if (_hostParentHwnd == IntPtr.Zero)
                return;
            try
            {
                if (GetForegroundWindow() != _hostParentHwnd)
                    return;
                var focused = GetFocus();
                if (focused != IntPtr.Zero
                    && _containerHwnd != IntPtr.Zero
                    && (focused == _containerHwnd || IsChild(_containerHwnd, focused)))
                {
                    SetFocus(_hostParentHwnd);
                }
            }
            catch
            {
                // Best-effort focus restoration.
            }
        }

        private void OnViewStateChanged(PreviewOutcome outcome)
        {
            if (Volatile.Read(ref _disposed) == 0)
                StateChanged?.Invoke(outcome);
        }

        private void OnViewKeyForwarded(Key key)
        {
            if (Volatile.Read(ref _disposed) == 0)
                KeyForwarded?.Invoke(key);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            ContainerMap.TryRemove(_containerHwnd, out _);

            _view.StateChanged -= OnViewStateChanged;
            _view.KeyForwarded -= OnViewKeyForwarded;

            try
            {
                if (_innerHwnd != IntPtr.Zero)
                {
                    _view.DestroyNativeControlCore(new PlatformHandle(_innerHwnd, "HWND"));
                    _innerHwnd = IntPtr.Zero;
                }
            }
            catch { }

            try
            {
                _view.Dispose();
            }
            catch { }

            if (_containerHwnd != IntPtr.Zero)
            {
                try
                {
                    if (IsWindow(_containerHwnd))
                        DestroyWindow(_containerHwnd);
                }
                catch { }
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, IntPtr> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static unsafe extern IntPtr GetModuleHandleW(char* lpModuleName);
    [DllImport("user32.dll")] private static unsafe extern ushort RegisterClassExW(WNDCLASSEXW* lpwcx);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmdShow);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetFocus();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
}
#endif
