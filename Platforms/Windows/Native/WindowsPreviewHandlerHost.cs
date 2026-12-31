#if WINDOWS
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using MacExplorer.Services.Preview;
using Microsoft.Win32;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Out-of-process Windows Shell IPreviewHandler host backed by NativeAOT-safe direct COM vtables.
/// Strictly activates handlers with CLSCTX_LOCAL_SERVER (Prevhost.exe) so third-party DLL faults
/// cannot terminate MExplorer. Each host owns a dedicated STA message-pumping thread so slow or
/// hung handlers never block the UI thread or WindowsShellNative.StaPool.
/// </summary>
internal static class WindowsPreviewHandlerHost
{
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint COINIT_DISABLE_OLE1DDE = 0x4;
    private const uint CLSCTX_LOCAL_SERVER = 0x4;

    private const uint ASSOCF_INIT_DEFAULTTOSTAR = 0x4;
    private const uint ASSOCF_INIT_DEFAULTHANDLER = 0x400;
    private const uint ASSOCSTR_SHELLEXTENSION = 16;

    private const uint STGM_READ = 0x00000000;
    private const uint STGM_SHARE_DENY_WRITE = 0x00000020;

    private const uint WS_CHILD = 0x40000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int COLOR_WINDOW = 5;

    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_SYSKEYDOWN = 0x0104;
    private const int VK_BACK = 0x08;
    private const int VK_TAB = 0x09;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_SPACE = 0x20;

    private const uint QS_ALLINPUT = 0x04FF;
    private const uint PM_REMOVE = 0x0001;
    private const uint WAIT_OBJECT_0 = 0;
    private const uint WAIT_TIMEOUT = 258;

    private const int S_OK = 0;
    private const int S_FALSE = 1;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int RPC_S_SERVER_UNAVAILABLE = unchecked((int)0x800706BA);
    private const int RPC_E_DISCONNECTED = unchecked((int)0x80010108);
    private const int RPC_E_SERVERFAULT = unchecked((int)0x80010105);
    private const int CO_E_OBJNOTCONNECTED = unchecked((int)0x800401FD);

    private const string PreviewHandlerInterfaceIdString = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-c000-000000000046");
    private static readonly Guid IID_IPreviewHandler = new("8895b1c6-b41f-4c1c-a562-0d564250836f");
    private static readonly Guid IID_IPreviewHandlerFrame = new("fec87aaf-35f9-447a-adb7-20234491401a");
    private static readonly Guid IID_IInitializeWithStream = new("b824b49d-22ac-4161-ac8a-9916e8fa3f7f");
    private static readonly Guid IID_IInitializeWithItem = new("7f73be3f-fb79-493c-a6c7-7ee14e245841");
    private static readonly Guid IID_IInitializeWithFile = new("b7d14566-0509-4cce-a71f-0a554233bd9b");
    private static readonly Guid IID_IObjectWithSite = new("fc4801a3-2ba9-11cf-a229-00aa003d7352");
    private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid IID_IStream = new("0000000c-0000-0000-c000-000000000046");

    private static readonly TimeSpan ActivationTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan PreviewInitTimeout = TimeSpan.FromSeconds(8);

    private static readonly object ClassLock = new();
    private static bool _windowClassRegistered;
    private const string HostWindowClassName = "MExplorerPreviewHostChild";

    private static readonly unsafe IntPtr* FrameVTable = BuildFrameVTable();

    public static unsafe bool TryResolveHandlerClsid(string displayExtension, out Guid clsid)
    {
        clsid = Guid.Empty;
        if (string.IsNullOrEmpty(displayExtension) || displayExtension[0] != '.')
            return false;

        try
        {
            uint size = 128;
            var buffer = stackalloc char[(int)size];
            var hr = AssocQueryStringW(
                ASSOCF_INIT_DEFAULTHANDLER,
                ASSOCSTR_SHELLEXTENSION,
                displayExtension,
                PreviewHandlerInterfaceIdString,
                buffer,
                ref size);

            if (hr != S_OK || size == 0)
            {
                size = 128;
                hr = AssocQueryStringW(
                    ASSOCF_INIT_DEFAULTTOSTAR,
                    ASSOCSTR_SHELLEXTENSION,
                    displayExtension,
                    PreviewHandlerInterfaceIdString,
                    buffer,
                    ref size);
            }

            if (hr == S_OK && size > 1)
            {
                var raw = new string(buffer).TrimEnd('\0');
                if (Guid.TryParse(raw, out var parsed) && parsed != Guid.Empty && HasOutOfProcAppId(parsed))
                {
                    clsid = parsed;
                    return true;
                }
            }

            // Fallback lookup in HKCR for handlers registered without full AssocQueryString metadata.
            using var key = Registry.ClassesRoot.OpenSubKey($@"{displayExtension}\ShellEx\{PreviewHandlerInterfaceIdString}");
            var regValue = key?.GetValue(null) as string;
            if (!string.IsNullOrWhiteSpace(regValue) && Guid.TryParse(regValue.Trim(), out var fallback) && fallback != Guid.Empty && HasOutOfProcAppId(fallback))
            {
                clsid = fallback;
                return true;
            }
        }
        catch
        {
            // Ignore malformed registry entries.
        }
        return false;
    }

    private static bool HasOutOfProcAppId(Guid clsid)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey($@"CLSID\{clsid:B}");
            var appId = key?.GetValue("AppID") as string;
            return !string.IsNullOrWhiteSpace(appId);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsRpcDisconnect(int hr)
        => hr is RPC_S_SERVER_UNAVAILABLE or RPC_E_DISCONNECTED or RPC_E_SERVERFAULT or CO_E_OBJNOTCONNECTED;

    private static unsafe void EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (_windowClassRegistered) return;
            fixed (char* className = HostWindowClassName)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(WNDCLASSEXW),
                    lpfnWndProc = &DefWndProc,
                    hInstance = GetModuleHandleW(null),
                    hbrBackground = (IntPtr)(COLOR_WINDOW + 1),
                    lpszClassName = className
                };
                RegisterClassExW(&wc);
            }
            _windowClassRegistered = true;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static IntPtr DefWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProcW(hwnd, msg, wParam, lParam);

    private static unsafe IntPtr* BuildFrameVTable()
    {
        var table = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(WindowsPreviewHandlerHost), sizeof(IntPtr) * 5);
        table[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&FrameQueryInterface;
        table[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&FrameAddRef;
        table[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&FrameRelease;
        table[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, PREVIEWHANDLERFRAMEINFO*, int>)&FrameGetWindowContext;
        table[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, MSG*, int>)&FrameTranslateAccelerator;
        return table;
    }

    private static readonly ConcurrentDictionary<IntPtr, WeakReference<WindowsPreviewHandlerView>> FrameMap = new();

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct FrameComObject
    {
        public IntPtr* VTable;
        public int RefCount;
        public IntPtr Id;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int FrameQueryInterface(IntPtr thisPtr, Guid* iid, IntPtr* ppv)
    {
        if (ppv == null || iid == null) return unchecked((int)0x80004003);
        *ppv = IntPtr.Zero;
        if (*iid == IID_IUnknown || *iid == IID_IPreviewHandlerFrame)
        {
            var obj = (FrameComObject*)thisPtr;
            Interlocked.Increment(ref obj->RefCount);
            *ppv = thisPtr;
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint FrameAddRef(IntPtr thisPtr)
    {
        var obj = (FrameComObject*)thisPtr;
        return (uint)Interlocked.Increment(ref obj->RefCount);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe uint FrameRelease(IntPtr thisPtr)
    {
        var obj = (FrameComObject*)thisPtr;
        var count = Interlocked.Decrement(ref obj->RefCount);
        if (count <= 0)
        {
            FrameMap.TryRemove(obj->Id, out _);
            NativeMemory.Free(obj);
            return 0;
        }
        return (uint)count;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int FrameGetWindowContext(IntPtr thisPtr, PREVIEWHANDLERFRAMEINFO* pinfo)
    {
        if (pinfo == null) return unchecked((int)0x80004003);
        pinfo->haccel = IntPtr.Zero;
        pinfo->cAccelEntries = 0;
        return S_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static unsafe int FrameTranslateAccelerator(IntPtr thisPtr, MSG* pmsg)
    {
        if (pmsg == null) return S_FALSE;
        if (pmsg->message is not (WM_KEYDOWN or WM_SYSKEYDOWN))
            return S_FALSE;

        var obj = (FrameComObject*)thisPtr;
        if (!FrameMap.TryGetValue(obj->Id, out var weak) || !weak.TryGetTarget(out var view))
            return S_FALSE;

        var vk = (int)pmsg->wParam;
        Key? key = vk switch
        {
            VK_ESCAPE => Key.Escape,
            VK_TAB => Key.Tab,
            VK_SPACE when view.NavigationKeysEnabled => Key.Space,
            VK_BACK when view.NavigationKeysEnabled => Key.Back,
            _ => null
        };
        if (key is { } mapped)
        {
            Dispatcher.UIThread.Post(() => view.RaiseForwardedKey(mapped));
            return S_OK;
        }
        return S_FALSE;
    }

    private static unsafe IntPtr* VTable(IntPtr obj) => *(IntPtr**)obj;

    private static unsafe IntPtr QueryInterface(IntPtr obj, Guid iid)
    {
        if (obj == IntPtr.Zero) return IntPtr.Zero;
        IntPtr ppv = IntPtr.Zero;
        return ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)VTable(obj)[0])(obj, &iid, &ppv) >= 0 ? ppv : IntPtr.Zero;
    }

    private static unsafe void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero)
            ((delegate* unmanaged[Stdcall]<IntPtr, uint>)VTable(obj)[2])(obj);
    }

    /// <summary>
    /// Avalonia NativeControlHost hosting a WS_CHILD container HWND filled by an out-of-proc IPreviewHandler.
    /// </summary>
#if AWAUI
    internal sealed class WindowsPreviewHandlerView : Control, INativeEmbeddedPreviewView
#else
    internal sealed class WindowsPreviewHandlerView : NativeControlHost, INativeEmbeddedPreviewView
#endif
    {
        private readonly Guid _clsid;
        private readonly string _filePath;
        private readonly bool _navigationKeysEnabled;
        private readonly PreviewStaWorker _sta;
#if AWAUI
        private IntPtr _parentHwnd;
#endif
        private IntPtr _hwnd;
        private IntPtr _handler;
        private IntPtr _stream;
        private IntPtr _shellItem;
        private IntPtr _frame;
        private bool _attached;
        private bool _ready;
        private bool _occluded;
        private bool _disposed;
        private readonly int _initialWidthPx;
        private readonly int _initialHeightPx;
        private volatile int _lastWidthPx;
        private volatile int _lastHeightPx;

        internal bool NavigationKeysEnabled => _navigationKeysEnabled;
        public Control View => this;
        public bool IsReady => !_disposed && _ready;
        public bool RequiresBottomToolbarInset => true;
        public event Action<Key>? KeyForwarded;
        public event Action<PreviewOutcome>? StateChanged;

        public WindowsPreviewHandlerView(
            Guid clsid,
            string filePath,
            bool navigationKeysEnabled,
            int initialWidthPx = 240,
            int initialHeightPx = 180)
        {
            _clsid = clsid;
            _filePath = filePath;
            _navigationKeysEnabled = navigationKeysEnabled;
            _initialWidthPx = Math.Max(1, initialWidthPx);
            _initialHeightPx = Math.Max(1, initialHeightPx);
            _sta = new PreviewStaWorker();
#if !AWAUI
            Focusable = false;
            SizeChanged += (_, e) => UpdateViewport(e.NewSize.Width, e.NewSize.Height, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0);
#endif
        }

        internal void RaiseForwardedKey(Key key)
        {
#if AWAUI
            if (!_disposed && !_occluded)
#else
            if (!_disposed && IsEffectivelyVisible)
#endif
                KeyForwarded?.Invoke(key);
        }

#if AWAUI
        internal IntPtr NativeHwnd => _hwnd;

        internal IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
#else
        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
#endif
        {
            EnsureWindowClass();
#if AWAUI
            _parentHwnd = parent.Handle;
            var initW = 0;
            var initH = 0;
#else
            var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            var initW = Bounds.Width > 1 ? Math.Max(1, (int)Math.Ceiling(Bounds.Width * scaling)) : 0;
            var initH = Bounds.Height > 1 ? Math.Max(1, (int)Math.Ceiling(Bounds.Height * scaling)) : 0;
#endif
            if ((initW <= 0 || initH <= 0) && parent.Handle != IntPtr.Zero && GetClientRect(parent.Handle, out var parentRect))
            {
                if (initW <= 0 && parentRect.Right > parentRect.Left) initW = parentRect.Right - parentRect.Left;
                if (initH <= 0 && parentRect.Bottom > parentRect.Top) initH = parentRect.Bottom - parentRect.Top;
            }
            _lastWidthPx = initW > 0 ? initW : _initialWidthPx;
            _lastHeightPx = initH > 0 ? initH : _initialHeightPx;
            unsafe
            {
                _hwnd = CreateWindowExW(
                    0,
                    HostWindowClassName,
                    string.Empty,
                    WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS | (_occluded ? 0u : WS_VISIBLE),
                    0, 0, _lastWidthPx, _lastHeightPx,
                    parent.Handle,
                    IntPtr.Zero,
                    GetModuleHandleW(null),
                    IntPtr.Zero);
            }
            _attached = true;
            BeginLoadAsync();
            return new PlatformHandle(_hwnd, "HWND");
        }

        private void BeginLoadAsync()
        {
            var hwnd = _hwnd;
            _ = Task.Run(async () =>
            {
                var outcome = await LoadOnStaAsync(hwnd).ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed) return;
                    if (outcome.Kind == PreviewOutcomeKind.Ready)
                    {
                        _ready = true;
                        if (!_occluded && _hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_SHOW);
                        SyncCurrentViewportToHandler();
                        StateChanged?.Invoke(PreviewOutcome.Ready);
                    }
                    else
                    {
                        StateChanged?.Invoke(outcome);
                    }
                });
            });
        }

        private async Task<PreviewOutcome> LoadOnStaAsync(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || _disposed) return PreviewOutcome.Unsupported;

            // Step 1: Out-of-proc COM activation bounded by ActivationTimeout.
            IntPtr handler = IntPtr.Zero;
            var activateOk = await _sta.RunAsync(() =>
            {
                var clsid = _clsid;
                var iid = IID_IPreviewHandler;
                var hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_LOCAL_SERVER, ref iid, out var ptr);
                if (hr >= 0 && ptr != IntPtr.Zero) handler = ptr;
            }, ActivationTimeout).ConfigureAwait(false);

            if (!activateOk || handler == IntPtr.Zero || _disposed)
            {
                if (handler != IntPtr.Zero) _sta.Post(() => Release(handler));
                return PreviewOutcome.Unsupported;
            }
            _handler = handler;

            // Step 2: Initialize (Stream -> Item -> File), attach frame site, SetWindow, DoPreview.
            var outcome = PreviewOutcome.Unsupported;
            var initOk = await _sta.RunAsync(() => outcome = InitializeAndPreviewOnSta(handler, hwnd), PreviewInitTimeout).ConfigureAwait(false);

            if (!initOk || _disposed)
            {
                UnloadOnStaBestEffort();
                return PreviewOutcome.Unsupported;
            }
            if (outcome.Kind != PreviewOutcomeKind.Ready)
                UnloadOnStaBestEffort();
            return outcome;
        }

        private RECT ResolveTargetRect(IntPtr hwnd)
        {
            if (hwnd != IntPtr.Zero && GetClientRect(hwnd, out var client)
                && client.Right > client.Left && client.Bottom > client.Top)
            {
                return new RECT { Left = 0, Top = 0, Right = client.Right - client.Left, Bottom = client.Bottom - client.Top };
            }
            return new RECT { Left = 0, Top = 0, Right = Math.Max(1, _lastWidthPx), Bottom = Math.Max(1, _lastHeightPx) };
        }

        private unsafe PreviewOutcome InitializeAndPreviewOnSta(IntPtr handler, IntPtr hwnd)
        {
            try
            {
                var initialized = TryInitializeHandler(handler, _filePath, out var stream, out var item);
                _stream = stream;
                _shellItem = item;
                if (!initialized)
                    return PreviewOutcome.Unsupported;

                // Attach IPreviewHandlerFrame site for keyboard forwarding.
                var framePtr = (FrameComObject*)NativeMemory.AllocZeroed((nuint)sizeof(FrameComObject));
                framePtr->VTable = FrameVTable;
                framePtr->RefCount = 1;
                framePtr->Id = (IntPtr)framePtr;
                FrameMap[framePtr->Id] = new WeakReference<WindowsPreviewHandlerView>(this);
                _frame = (IntPtr)framePtr;

                var siteObj = QueryInterface(handler, IID_IObjectWithSite);
                if (siteObj != IntPtr.Zero)
                {
                    try
                    {
                        ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VTable(siteObj)[3])(siteObj, _frame);
                    }
                    finally { Release(siteObj); }
                }

                var rect = ResolveTargetRect(hwnd);
                var hrWin = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, RECT*, int>)VTable(handler)[3])(handler, hwnd, &rect);
                if (hrWin < 0)
                {
                    return IsRpcDisconnect(hrWin)
                        ? PreviewOutcome.Failed("preview.unavailable", "系统预览进程已断开", canRetry: false)
                        : PreviewOutcome.Unsupported;
                }

                var hrPreview = ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(handler)[5])(handler);
                if (hrPreview < 0)
                {
                    return IsRpcDisconnect(hrPreview)
                        ? PreviewOutcome.Failed("preview.unavailable", "系统预览进程已断开", canRetry: false)
                        : PreviewOutcome.Unsupported;
                }

                // Re-apply bounds if layout changed while activation/DoPreview ran.
                var latest = ResolveTargetRect(hwnd);
                if (latest.Right != rect.Right || latest.Bottom != rect.Bottom)
                    ((delegate* unmanaged[Stdcall]<IntPtr, RECT*, int>)VTable(handler)[4])(handler, &latest);

                return PreviewOutcome.Ready;
            }
            catch
            {
                return PreviewOutcome.Unsupported;
            }
        }

        private static unsafe bool TryInitializeHandler(IntPtr handler, string path, out IntPtr streamOut, out IntPtr itemOut)
        {
            streamOut = IntPtr.Zero;
            itemOut = IntPtr.Zero;

            var withStream = QueryInterface(handler, IID_IInitializeWithStream);
            if (withStream != IntPtr.Zero)
            {
                try
                {
                    var iidStream = IID_IStream;
                    if (SHCreateStreamOnFileEx(path, STGM_READ | STGM_SHARE_DENY_WRITE, 0, false, IntPtr.Zero, out var stream) >= 0 && stream != IntPtr.Zero)
                    {
                        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)VTable(withStream)[3])(withStream, stream, STGM_READ);
                        if (hr >= 0)
                        {
                            streamOut = stream;
                            return true;
                        }
                        Release(stream);
                    }
                    _ = iidStream;
                }
                finally { Release(withStream); }
            }

            var withItem = QueryInterface(handler, IID_IInitializeWithItem);
            if (withItem != IntPtr.Zero)
            {
                try
                {
                    var iidItem = IID_IShellItem;
                    if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iidItem, out var item) >= 0 && item != IntPtr.Zero)
                    {
                        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)VTable(withItem)[3])(withItem, item, STGM_READ);
                        if (hr >= 0)
                        {
                            itemOut = item;
                            return true;
                        }
                        Release(item);
                    }
                }
                finally { Release(withItem); }
            }

            var withFile = QueryInterface(handler, IID_IInitializeWithFile);
            if (withFile != IntPtr.Zero)
            {
                try
                {
                    fixed (char* pPath = path)
                    {
                        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, char*, uint, int>)VTable(withFile)[3])(withFile, pPath, STGM_READ);
                        if (hr >= 0) return true;
                    }
                }
                finally { Release(withFile); }
            }

            return false;
        }

        public void SetOccluded(bool occluded)
        {
            _occluded = occluded;
#if !AWAUI
            IsVisible = !occluded;
#endif
            if (_hwnd != IntPtr.Zero && !_disposed)
                ShowWindow(_hwnd, occluded ? SW_HIDE : SW_SHOW);
        }

        public void UpdateAppearance(bool isDark, double cornerRadius, PreviewScrollBarPalette? scrollbars = null)
        {
            // IPreviewHandler manages its own internal surface; never reload on host theme toggle.
        }

        private void SyncCurrentViewportToHandler()
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;
#if AWAUI
            if (_parentHwnd != IntPtr.Zero && GetClientRect(_parentHwnd, out var parentRect)
                && parentRect.Right > parentRect.Left && parentRect.Bottom > parentRect.Top)
            {
                var w = parentRect.Right - parentRect.Left;
                var h = parentRect.Bottom - parentRect.Top;
                _lastWidthPx = w;
                _lastHeightPx = h;
                MoveWindow(_hwnd, 0, 0, w, h, true);
            }
            else if (_lastWidthPx > 0 && _lastHeightPx > 0)
            {
                MoveWindow(_hwnd, 0, 0, _lastWidthPx, _lastHeightPx, true);
            }
#else
            var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
            if (Bounds.Width > 1 && Bounds.Height > 1)
            {
                var w = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scaling));
                var h = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scaling));
                _lastWidthPx = w;
                _lastHeightPx = h;
                MoveWindow(_hwnd, 0, 0, w, h, true);
            }
#endif
            PostSetRect();
        }

        private void PostSetRect()
        {
            var handler = _handler;
            var hwnd = _hwnd;
            if (handler == IntPtr.Zero || !_ready || hwnd == IntPtr.Zero) return;
            _sta.Post(() =>
            {
                unsafe
                {
                    if (_disposed || handler != _handler) return;
                    var rect = ResolveTargetRect(hwnd);
                    var hr = ((delegate* unmanaged[Stdcall]<IntPtr, RECT*, int>)VTable(handler)[4])(handler, &rect);
                    if (IsRpcDisconnect(hr))
                        Dispatcher.UIThread.Post(() => StateChanged?.Invoke(PreviewOutcome.Failed("preview.unavailable", "系统预览进程已断开", canRetry: false)));
                }
            });
        }

        public void UpdateViewport(double widthDip, double heightDip, double renderScaling)
        {
            if (_disposed || _hwnd == IntPtr.Zero) return;
            var w = Math.Max(1, (int)Math.Ceiling(widthDip * renderScaling));
            var h = Math.Max(1, (int)Math.Ceiling(heightDip * renderScaling));
            if (w == _lastWidthPx && h == _lastHeightPx) return;
            _lastWidthPx = w;
            _lastHeightPx = h;
            MoveWindow(_hwnd, 0, 0, w, h, true);
            PostSetRect();
        }

        public void RestoreHostFocus(TopLevel? topLevel)
        {
            if (topLevel?.TryGetPlatformHandle() is { Handle: var root } && root != IntPtr.Zero)
                SetFocus(root);
        }

        public void NavigateTo(int page, string? query) { }
        public void Play() { }

#if AWAUI
        internal void DestroyNativeControlCore(IPlatformHandle control)
#else
        protected override void DestroyNativeControlCore(IPlatformHandle control)
#endif
        {
            UnloadOnStaBestEffort();
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            _attached = false;
        }

#if !AWAUI
        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            Dispose();
            base.OnDetachedFromVisualTree(e);
        }
#endif

        private void UnloadOnStaBestEffort()
        {
            var handler = Interlocked.Exchange(ref _handler, IntPtr.Zero);
            var stream = Interlocked.Exchange(ref _stream, IntPtr.Zero);
            var item = Interlocked.Exchange(ref _shellItem, IntPtr.Zero);
            var frame = Interlocked.Exchange(ref _frame, IntPtr.Zero);
            if (handler == IntPtr.Zero && stream == IntPtr.Zero && item == IntPtr.Zero && frame == IntPtr.Zero)
                return;

            _sta.Post(() =>
            {
                unsafe
                {
                    if (handler != IntPtr.Zero)
                    {
                        try { ((delegate* unmanaged[Stdcall]<IntPtr, int>)VTable(handler)[6])(handler); } catch { }
                        var siteObj = QueryInterface(handler, IID_IObjectWithSite);
                        if (siteObj != IntPtr.Zero)
                        {
                            try { ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)VTable(siteObj)[3])(siteObj, IntPtr.Zero); } catch { }
                            Release(siteObj);
                        }
                        Release(handler);
                    }
                }
                if (stream != IntPtr.Zero) Release(stream);
                if (item != IntPtr.Zero) Release(item);
                if (frame != IntPtr.Zero) Release(frame);
            });
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _ready = false;
            UnloadOnStaBestEffort();
#if AWAUI
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
            _attached = false;
#else
            if (!_attached && _hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
#endif
            _sta.Dispose();
        }
    }

    private sealed class PreviewStaWorker : IDisposable
    {
        private readonly ConcurrentQueue<Action> _queue = new();
        private readonly AutoResetEvent _signal = new(false);
        private volatile bool _stopped;
        private readonly Thread _thread;

        public PreviewStaWorker()
        {
            _thread = new Thread(PumpLoop)
            {
                IsBackground = true,
                Name = "MExplorer-PreviewSTA"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
        }

        public void Post(Action action)
        {
            if (_stopped) return;
            _queue.Enqueue(action);
            _signal.Set();
        }

        public async Task<bool> RunAsync(Action action, TimeSpan timeout)
        {
            if (_stopped) return false;
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _queue.Enqueue(() =>
            {
                try { action(); }
                finally { tcs.TrySetResult(); }
            });
            _signal.Set();
            try
            {
                await tcs.Task.WaitAsync(timeout).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        private unsafe void PumpLoop()
        {
            _ = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
            try
            {
                var waitHandle = _signal.SafeWaitHandle.DangerousGetHandle();
                while (!_stopped || !_queue.IsEmpty)
                {
                    while (_queue.TryDequeue(out var work))
                    {
                        try { work(); } catch { }
                    }
                    if (_stopped && _queue.IsEmpty) break;
                    var result = MsgWaitForMultipleObjects(1, &waitHandle, false, 200, QS_ALLINPUT);
                    if (result == WAIT_OBJECT_0 + 1)
                    {
                        while (PeekMessageW(out var msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                        {
                            TranslateMessage(&msg);
                            DispatchMessageW(&msg);
                        }
                    }
                    else if (result == WAIT_TIMEOUT && _stopped)
                    {
                        break;
                    }
                }
            }
            finally
            {
                CoUninitialize();
            }
        }

        public void Dispose()
        {
            if (_stopped) return;
            _stopped = true;
            _signal.Set();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PREVIEWHANDLERFRAMEINFO
    {
        public IntPtr haccel;
        public uint cAccelEntries;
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

    [DllImport("ole32.dll")] private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("ole32.dll")] private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static unsafe extern int AssocQueryStringW(uint flags, uint str, string pszAssoc, string pszExtra, char* pszOut, ref uint pcchOut);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateStreamOnFileEx(string pszFile, uint grfMode, uint dwAttributes, [MarshalAs(UnmanagedType.Bool)] bool fCreate, IntPtr pstmTemplate, out IntPtr ppstm);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static unsafe extern IntPtr GetModuleHandleW(char* lpModuleName);
    [DllImport("user32.dll")] private static unsafe extern ushort RegisterClassExW(WNDCLASSEXW* lpwcx);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr hWnd, int x, int y, int width, int height, [MarshalAs(UnmanagedType.Bool)] bool repaint);
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmdShow);
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hWnd);
    [DllImport("user32.dll")] private static unsafe extern uint MsgWaitForMultipleObjects(uint nCount, IntPtr* pHandles, [MarshalAs(UnmanagedType.Bool)] bool fWaitAll, uint dwMilliseconds, uint dwWakeMask);
    [DllImport("user32.dll")] private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);
    [DllImport("user32.dll")] private static unsafe extern bool TranslateMessage(MSG* lpMsg);
    [DllImport("user32.dll")] private static unsafe extern IntPtr DispatchMessageW(MSG* lpMsg);
}
#endif
