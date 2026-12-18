#if WINDOWS
using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Registers MExplorer's active MainWindow with Windows Shell's IShellWindows table
/// while MExplorer is configured as the default file manager.
/// This enables native SHOpenFolderAndSelectItems ("打开文件所在位置" in Chrome, Edge,
/// WeChat, Task Manager, desktop shortcuts, etc.) to deliver the exact child file PIDL
/// via IServiceProvider -> IShellBrowser -> QueryActiveShellView -> IShellView::SelectItem
/// (or IFolderView::SelectAndPositionItems) so MExplorer highlights and scrolls to the item.
/// </summary>
internal sealed unsafe class WindowsShellWindowsBridge : IDisposable
{
    private static readonly Guid ClsidShellWindows = new("9BA05972-F6A8-11CF-A442-00A0C90A8F39");
    private static readonly Guid IidIShellWindows = new("85CB6900-4D95-11CF-960C-0080C7F4EE85");
    private static readonly Guid IidIDispatch = new("00020400-0000-0000-C000-000000000046");
    private static readonly Guid IidIWebBrowserApp = new("0002DF05-0000-0000-C000-000000000046");
    private static readonly Guid IidIServiceProvider = new("6D5140C1-7436-11CE-8034-00AA006009FA");
    private static readonly Guid SidSTopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private static readonly Guid IidIOleWindow = new("00000114-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellBrowser = new("000214E2-0000-0000-C000-000000000046");
    private static readonly Guid IidIShellView = new("000214E3-0000-0000-C000-000000000046");
    private static readonly Guid IidIFolderView = new("CDE725B0-CCC9-4519-917E-325D72FAB4CE");

    private const uint CLSCTX_ALL = 0x17;
    private const int SWC_BROWSER = 0x1;
    private const ushort VT_UI1 = 17;
    private const ushort VT_ARRAY = 0x2000;
    private const int S_OK = 0;
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_FAIL = unchecked((int)0x80004005);

    private readonly Action<string> _onSelectPath;
    private readonly ShellWindowComWrappers _wrappers = new();
    private IntPtr _shellWindowsPtr;
    private IntPtr _windowComPtr;
    private IntPtr _dispatchComPtr;
    private ShellWindowObject? _windowObject;
    private int _cookie;
    private IntPtr _registeredHwnd;
    private IntPtr _currentFolderPidl;
    private string? _currentFolderPath;
    private bool _disposed;

    public WindowsShellWindowsBridge(Action<string> onSelectPath)
    {
        _onSelectPath = onSelectPath ?? throw new ArgumentNullException(nameof(onSelectPath));
    }

    public bool IsRegistered => _cookie != 0;

    /// <summary>
    /// Must be called on the UI (STA) thread whenever a local directory is active in MainWindow.
    /// </summary>
    public void NotifyNavigated(IntPtr hwnd, string? localDirectoryPath)
    {
        if (_disposed || hwnd == IntPtr.Zero)
            return;

        if (string.IsNullOrWhiteSpace(localDirectoryPath) || !Directory.Exists(localDirectoryPath))
            return;

        var fullDir = Path.GetFullPath(localDirectoryPath);
        if (_cookie != 0
            && _registeredHwnd == hwnd
            && string.Equals(_currentFolderPath, fullDir, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var pidl = ILCreateFromPathW(fullDir);
            if (pidl == IntPtr.Zero)
                return;

            try
            {
                if (!RegisterForLocation(hwnd, pidl))
                {
                    ILFree(pidl);
                    return;
                }

                ReplaceCurrentFolderPidl(pidl, fullDir);
            }
            catch
            {
                ILFree(pidl);
            }
        }
        catch { }
    }

    public void NotifyWindowClosed(IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && hwnd == _registeredHwnd)
            RevokeInternal();
    }

    public void Revoke()
    {
        RevokeInternal();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        RevokeInternal();
    }

    private bool RegisterForLocation(IntPtr hwnd, IntPtr pidl)
    {
        RevokeInternal();

        var size = ILGetSize(pidl);
        if (size == 0)
            return false;

        var clsid = ClsidShellWindows;
        var iid = IidIShellWindows;
        var hr = CoCreateInstance(ref clsid, IntPtr.Zero, CLSCTX_ALL, ref iid, out var shellWindows);
        if (hr < 0 || shellWindows == IntPtr.Zero)
            return false;

        _shellWindowsPtr = shellWindows;
        _windowObject = new ShellWindowObject(this, hwnd);
        _windowComPtr = _wrappers.GetOrCreateComInterfaceForObject(_windowObject, CreateComInterfaceFlags.None);
        hr = Marshal.QueryInterface(_windowComPtr, IidIDispatch, out _dispatchComPtr);
        if (hr < 0 || _dispatchComPtr == IntPtr.Zero)
        {
            RevokeInternal();
            return false;
        }

        var psa = SafeArrayCreateVector(VT_UI1, 0, size);
        if (psa == IntPtr.Zero)
        {
            RevokeInternal();
            return false;
        }

        var variant = new VARIANT
        {
            vt = (ushort)(VT_ARRAY | VT_UI1),
            data1 = psa
        };

        try
        {
            if (SafeArrayAccessData(psa, out var pData) < 0 || pData == IntPtr.Zero)
            {
                RevokeInternal();
                return false;
            }
            try
            {
                Buffer.MemoryCopy((void*)pidl, (void*)pData, size, size);
            }
            finally
            {
                SafeArrayUnaccessData(psa);
            }

            var vtbl = *(IntPtr**)_shellWindowsPtr;
            var registerFn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int, int, out int, int>)vtbl[10];
            var revokeFn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[12];
            var onNavigateFn = (delegate* unmanaged[Stdcall]<IntPtr, int, ref VARIANT, int>)vtbl[13];

            hr = registerFn(_shellWindowsPtr, _dispatchComPtr, unchecked((int)hwnd.ToInt64()), SWC_BROWSER, out var cookie);
            if (hr < 0 || cookie == 0)
            {
                RevokeInternal();
                return false;
            }

            _cookie = cookie;
            _registeredHwnd = hwnd;
            var navHr = onNavigateFn(_shellWindowsPtr, _cookie, ref variant);
            if (navHr < 0)
                return false;

            // SHOpenFolderAndSelectItems wakes up on DShellWindowsEvents::WindowRegistered (fired by Register,
            // NOT by OnNavigate). Trigger a brief register/revoke pulse AFTER OnNavigate has populated pvarLoc
            // so a cold SHOpenFolderAndSelectItems call wakes up and finds our cookie immediately.
            var pingHr = registerFn(_shellWindowsPtr, _dispatchComPtr, unchecked((int)hwnd.ToInt64()), SWC_BROWSER, out var pingCookie);
            if (pingHr >= 0 && pingCookie != 0)
                revokeFn(_shellWindowsPtr, pingCookie);
            return true;
        }
        finally
        {
            VariantClear(ref variant);
        }
    }

    private void ReplaceCurrentFolderPidl(IntPtr newPidl, string fullDir)
    {
        var old = _currentFolderPidl;
        _currentFolderPidl = newPidl;
        _currentFolderPath = fullDir;
        if (old != IntPtr.Zero)
            ILFree(old);
    }

    private void RevokeInternal()
    {
        if (_shellWindowsPtr != IntPtr.Zero && _cookie != 0)
        {
            try
            {
                var vtbl = *(IntPtr**)_shellWindowsPtr;
                var revokeFn = (delegate* unmanaged[Stdcall]<IntPtr, int, int>)vtbl[12];
                revokeFn(_shellWindowsPtr, _cookie);
            }
            catch { }
        }

        _cookie = 0;
        _registeredHwnd = IntPtr.Zero;
        _currentFolderPath = null;

        if (_currentFolderPidl != IntPtr.Zero)
        {
            try { ILFree(_currentFolderPidl); } catch { }
            _currentFolderPidl = IntPtr.Zero;
        }

        if (_dispatchComPtr != IntPtr.Zero)
        {
            try { Marshal.Release(_dispatchComPtr); } catch { }
            _dispatchComPtr = IntPtr.Zero;
        }

        if (_windowComPtr != IntPtr.Zero)
        {
            try { Marshal.Release(_windowComPtr); } catch { }
            _windowComPtr = IntPtr.Zero;
        }

        _windowObject = null;

        if (_shellWindowsPtr != IntPtr.Zero)
        {
            try { Marshal.Release(_shellWindowsPtr); } catch { }
            _shellWindowsPtr = IntPtr.Zero;
        }
    }

    private void HandleSelectPidl(IntPtr pidlItem)
    {
        if (_disposed || pidlItem == IntPtr.Zero)
            return;

        var fullPath = ResolveFullPathFromPidl(pidlItem);
        if (string.IsNullOrWhiteSpace(fullPath))
            return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                _onSelectPath(fullPath);
        });
    }

    private string? ResolveFullPathFromPidl(IntPtr pidlItem)
    {
        // Try combining with the registered folder PIDL first (standard child PIDL from IShellView::SelectItem).
        if (_currentFolderPidl != IntPtr.Zero)
        {
            var combined = ILCombine(_currentFolderPidl, pidlItem);
            if (combined != IntPtr.Zero)
            {
                try
                {
                    var path = GetPathFromPidl(combined);
                    if (!string.IsNullOrWhiteSpace(path))
                        return path;
                }
                finally
                {
                    ILFree(combined);
                }
            }
        }

        // Fallback: caller may have passed an absolute PIDL directly.
        return GetPathFromPidl(pidlItem);
    }

    private static string? GetPathFromPidl(IntPtr pidl)
    {
        if (pidl == IntPtr.Zero)
            return null;

        if (SHGetNameFromIDList(pidl, 0x80058000 /* SIGDN_FILESYSPATH */, out var namePtr) >= 0 && namePtr != IntPtr.Zero)
        {
            try
            {
                var path = Marshal.PtrToStringUni(namePtr);
                if (!string.IsNullOrWhiteSpace(path))
                    return path;
            }
            finally
            {
                Marshal.FreeCoTaskMem(namePtr);
            }
        }

        var buffer = stackalloc char[1024];
        if (SHGetPathFromIDListEx(pidl, buffer, 1024, 0))
        {
            var path = new string(buffer);
            if (!string.IsNullOrWhiteSpace(path))
                return path;
        }

        return null;
    }

    private sealed class ShellWindowObject
    {
        public WindowsShellWindowsBridge Bridge { get; }
        public IntPtr Hwnd { get; }

        public ShellWindowObject(WindowsShellWindowsBridge bridge, IntPtr hwnd)
        {
            Bridge = bridge;
            Hwnd = hwnd;
        }
    }

    private sealed class ShellWindowComWrappers : ComWrappers
    {
        private static readonly ComInterfaceEntry* s_entries;

        static ShellWindowComWrappers()
        {
            GetIUnknownImpl(out var fpQi, out var fpAddRef, out var fpRelease);

            // IDispatch (7 slots)
            var dispVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(ShellWindowComWrappers), sizeof(IntPtr) * 7);
            dispVtbl[0] = fpQi;
            dispVtbl[1] = fpAddRef;
            dispVtbl[2] = fpRelease;
            dispVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)&DispGetTypeInfoCount;
            dispVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, int>)&DispGetTypeInfo;
            dispVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, uint, uint, int*, int>)&DispGetIDsOfNames;
            dispVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, uint, ushort, IntPtr, IntPtr, IntPtr, uint*, int>)&DispInvoke;

            // IServiceProvider (4 slots)
            var spVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(ShellWindowComWrappers), sizeof(IntPtr) * 4);
            spVtbl[0] = fpQi;
            spVtbl[1] = fpAddRef;
            spVtbl[2] = fpRelease;
            spVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, Guid*, IntPtr*, int>)&SpQueryService;

            // IShellBrowser (18 slots; inherits IOleWindow)
            var sbVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(ShellWindowComWrappers), sizeof(IntPtr) * 18);
            sbVtbl[0] = fpQi;
            sbVtbl[1] = fpAddRef;
            sbVtbl[2] = fpRelease;
            sbVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&OleGetWindow;
            sbVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int;
            sbVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)&Stub2Ptr;
            sbVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, int>)&Stub3Ptr;
            sbVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr;
            sbVtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr;
            sbVtbl[9] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int;
            sbVtbl[10] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, ushort, int>)&StubPtrUShort;
            sbVtbl[11] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)&StubPtrUInt;
            sbVtbl[12] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)&StubUIntPtrOut;
            sbVtbl[13] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)&StubUIntPtrOut;
            sbVtbl[14] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr, IntPtr, IntPtr*, int>)&StubSendControlMsg;
            sbVtbl[15] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&SbQueryActiveShellView;
            sbVtbl[16] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr;
            sbVtbl[17] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, int>)&StubPtrUIntUInt;

            // IShellView (16 slots; inherits IOleWindow)
            var svVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(ShellWindowComWrappers), sizeof(IntPtr) * 16);
            svVtbl[0] = fpQi;
            svVtbl[1] = fpAddRef;
            svVtbl[2] = fpRelease;
            svVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&OleGetWindow;
            svVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int;
            svVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr;
            svVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int;
            svVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, int>)&StubOkUInt;
            svVtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubOk0;
            svVtbl[9] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr*, int>)&StubCreateViewWindow;
            svVtbl[10] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubNotImpl0;
            svVtbl[11] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr;
            svVtbl[12] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr, IntPtr, int>)&StubUIntPtrPtr;
            svVtbl[13] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubOk0;
            svVtbl[14] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, int>)&SvSelectItem;
            svVtbl[15] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)&StubGetItemObject;

            // IFolderView (17 slots)
            var fvVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(ShellWindowComWrappers), sizeof(IntPtr) * 17);
            fvVtbl[0] = fpQi;
            fvVtbl[1] = fpAddRef;
            fvVtbl[2] = fpRelease;
            fvVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)&StubUIntOut;
            fvVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, int>)&Stub1UInt;
            fvVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&StubGuidPtrOut;
            fvVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, IntPtr*, int>)&StubIntPtrOut;
            fvVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, int*, int>)&StubUIntIntOut;
            fvVtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, Guid*, IntPtr*, int>)&StubGetItemObject;
            fvVtbl[9] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&StubIntOut;
            fvVtbl[10] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&StubIntOut;
            fvVtbl[11] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)&Stub2Ptr;
            fvVtbl[12] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr;
            fvVtbl[13] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr;
            fvVtbl[14] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubNotImpl0;
            fvVtbl[15] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, uint, int>)&StubIntUInt;
            fvVtbl[16] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, IntPtr, uint, int>)&FvSelectAndPositionItems;

            // IWebBrowserApp (52 slots; inherits IWebBrowser -> IDispatch -> IUnknown)
            var wbaVtbl = (IntPtr*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(ShellWindowComWrappers), sizeof(IntPtr) * 52);
            wbaVtbl[0] = fpQi;
            wbaVtbl[1] = fpAddRef;
            wbaVtbl[2] = fpRelease;
            wbaVtbl[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint*, int>)&DispGetTypeInfoCount;
            wbaVtbl[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint, uint, IntPtr*, int>)&DispGetTypeInfo;
            wbaVtbl[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, uint, uint, int*, int>)&DispGetIDsOfNames;
            wbaVtbl[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, Guid*, uint, ushort, IntPtr, IntPtr, IntPtr, uint*, int>)&DispInvoke;
            wbaVtbl[7] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubNotImpl0; // GoBack
            wbaVtbl[8] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubNotImpl0; // GoForward
            wbaVtbl[9] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubNotImpl0; // GoHome
            wbaVtbl[10] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubNotImpl0; // GoSearch
            wbaVtbl[11] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, int>)&Stub5Ptr; // Navigate
            wbaVtbl[12] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubOk0; // Refresh
            wbaVtbl[13] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr; // Refresh2
            wbaVtbl[14] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubOk0; // Stop
            wbaVtbl[15] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&WbaReturnSelfDispatch; // get_Application
            wbaVtbl[16] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&WbaReturnSelfDispatch; // get_Parent
            wbaVtbl[17] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_Container
            wbaVtbl[18] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&WbaGetDocument; // get_Document
            wbaVtbl[19] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short*, int>)&WbaGetTrue; // get_TopLevelContainer
            wbaVtbl[20] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_Type
            wbaVtbl[21] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&StubIntOut; // get_Left
            wbaVtbl[22] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int; // put_Left
            wbaVtbl[23] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&StubIntOut; // get_Top
            wbaVtbl[24] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int; // put_Top
            wbaVtbl[25] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&StubIntOut; // get_Width
            wbaVtbl[26] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int; // put_Width
            wbaVtbl[27] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&StubIntOut; // get_Height
            wbaVtbl[28] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int; // put_Height
            wbaVtbl[29] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_LocationName
            wbaVtbl[30] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_LocationURL
            wbaVtbl[31] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short*, int>)&WbaGetFalse; // get_Busy
            wbaVtbl[32] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&StubOk0; // Quit
            wbaVtbl[33] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int*, int>)&Stub2IntPtr; // ClientToWindow
            wbaVtbl[34] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, VARIANT, int>)&WbaPutProperty; // PutProperty
            wbaVtbl[35] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, VARIANT*, int>)&WbaGetProperty; // GetProperty
            wbaVtbl[36] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_Name
            wbaVtbl[37] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&WbaGetHwnd; // get_HWND
            wbaVtbl[38] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_FullName
            wbaVtbl[39] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_Path
            wbaVtbl[40] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short*, int>)&WbaGetTrue; // get_Visible
            wbaVtbl[41] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short, int>)&WbaPutVisible; // put_Visible
            wbaVtbl[42] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short*, int>)&WbaGetFalse; // get_StatusBar
            wbaVtbl[43] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short, int>)&StubOkShort; // put_StatusBar
            wbaVtbl[44] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)&StubPtrOut; // get_StatusText
            wbaVtbl[45] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, IntPtr, int>)&Stub1Ptr; // put_StatusText
            wbaVtbl[46] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&StubIntOut; // get_ToolBar
            wbaVtbl[47] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int, int>)&Stub1Int; // put_ToolBar
            wbaVtbl[48] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short*, int>)&WbaGetFalse; // get_MenuBar
            wbaVtbl[49] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short, int>)&StubOkShort; // put_MenuBar
            wbaVtbl[50] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short*, int>)&WbaGetFalse; // get_FullScreen
            wbaVtbl[51] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, short, int>)&StubOkShort; // put_FullScreen

            s_entries = (ComInterfaceEntry*)RuntimeHelpers.AllocateTypeAssociatedMemory(typeof(ShellWindowComWrappers), sizeof(ComInterfaceEntry) * 7);
            s_entries[0] = new ComInterfaceEntry { IID = IidIDispatch, Vtable = (IntPtr)dispVtbl };
            s_entries[1] = new ComInterfaceEntry { IID = IidIWebBrowserApp, Vtable = (IntPtr)wbaVtbl };
            s_entries[2] = new ComInterfaceEntry { IID = IidIServiceProvider, Vtable = (IntPtr)spVtbl };
            s_entries[3] = new ComInterfaceEntry { IID = IidIOleWindow, Vtable = (IntPtr)sbVtbl };
            s_entries[4] = new ComInterfaceEntry { IID = IidIShellBrowser, Vtable = (IntPtr)sbVtbl };
            s_entries[5] = new ComInterfaceEntry { IID = IidIShellView, Vtable = (IntPtr)svVtbl };
            s_entries[6] = new ComInterfaceEntry { IID = IidIFolderView, Vtable = (IntPtr)fvVtbl };
        }

        protected override ComInterfaceEntry* ComputeVtables(object obj, CreateComInterfaceFlags flags, out int count)
        {
            if (obj is ShellWindowObject)
            {
                count = 7;
                return s_entries;
            }
            count = 0;
            return null;
        }

        protected override object? CreateObject(IntPtr externalComObject, CreateObjectFlags flags) => null;
        protected override void ReleaseObjects(System.Collections.IEnumerable objects) { }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DispGetTypeInfoCount(IntPtr thisPtr, uint* pctinfo)
        {
            if (pctinfo != null) *pctinfo = 0;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DispGetTypeInfo(IntPtr thisPtr, uint iTInfo, uint lcid, IntPtr* ppTInfo)
        {
            if (ppTInfo != null) *ppTInfo = IntPtr.Zero;
            return E_NOTIMPL;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DispGetIDsOfNames(IntPtr thisPtr, Guid* riid, IntPtr* rgszNames, uint cNames, uint lcid, int* rgDispId) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int DispInvoke(IntPtr thisPtr, int dispIdMember, Guid* riid, uint lcid, ushort wFlags, IntPtr pDispParams, IntPtr pVarResult, IntPtr pExcepInfo, uint* puArgErr) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int SpQueryService(IntPtr thisPtr, Guid* guidService, Guid* riid, IntPtr* ppvObject)
        {
            if (ppvObject == null) return unchecked((int)0x80004003);
            *ppvObject = IntPtr.Zero;
            if (guidService == null || riid == null) return E_NOINTERFACE;

            if (*guidService == SidSTopLevelBrowser
                || *guidService == IidIShellBrowser
                || *guidService == IidIFolderView
                || *riid == IidIShellBrowser
                || *riid == IidIShellView
                || *riid == IidIFolderView)
            {
                var hr = Marshal.QueryInterface(thisPtr, *riid, out var target);
                if (hr >= 0)
                {
                    *ppvObject = target;
                    return S_OK;
                }
                return hr;
            }
            return E_NOINTERFACE;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int OleGetWindow(IntPtr thisPtr, IntPtr* phwnd)
        {
            if (phwnd == null) return unchecked((int)0x80004003);
            try
            {
                var obj = ComInterfaceDispatch.GetInstance<ShellWindowObject>((ComInterfaceDispatch*)thisPtr);
                *phwnd = obj.Hwnd;
                return S_OK;
            }
            catch
            {
                *phwnd = IntPtr.Zero;
                return E_FAIL;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int SbQueryActiveShellView(IntPtr thisPtr, IntPtr* ppshv)
        {
            if (ppshv == null) return unchecked((int)0x80004003);
            *ppshv = IntPtr.Zero;
            var hr = Marshal.QueryInterface(thisPtr, IidIShellView, out var viewPtr);
            if (hr < 0) return hr;
            *ppshv = viewPtr;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int SvSelectItem(IntPtr thisPtr, IntPtr pidlItem, uint uFlags)
        {
            try
            {
                if (pidlItem != IntPtr.Zero)
                {
                    var obj = ComInterfaceDispatch.GetInstance<ShellWindowObject>((ComInterfaceDispatch*)thisPtr);
                    obj.Bridge.HandleSelectPidl(pidlItem);
                }
                return S_OK;
            }
            catch
            {
                return S_OK;
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int FvSelectAndPositionItems(IntPtr thisPtr, uint cidl, IntPtr* apidl, IntPtr apt, uint dwFlags)
        {
            try
            {
                if (cidl > 0 && apidl != null && apidl[0] != IntPtr.Zero)
                {
                    var obj = ComInterfaceDispatch.GetInstance<ShellWindowObject>((ComInterfaceDispatch*)thisPtr);
                    obj.Bridge.HandleSelectPidl(apidl[0]);
                }
                return S_OK;
            }
            catch
            {
                return S_OK;
            }
        }

        private static int GetWindowCore(IntPtr thisPtr, IntPtr* phwnd)
        {
            if (phwnd == null) return unchecked((int)0x80004003);
            try
            {
                var obj = ComInterfaceDispatch.GetInstance<ShellWindowObject>((ComInterfaceDispatch*)thisPtr);
                *phwnd = obj.Hwnd;
                return S_OK;
            }
            catch
            {
                *phwnd = IntPtr.Zero;
                return E_FAIL;
            }
        }

        private static int ReturnSelfDispatchCore(IntPtr thisPtr, IntPtr* ppDisp)
        {
            if (ppDisp == null) return unchecked((int)0x80004003);
            *ppDisp = IntPtr.Zero;
            var hr = Marshal.QueryInterface(thisPtr, IidIDispatch, out var disp);
            if (hr < 0) return hr;
            *ppDisp = disp;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaGetHwnd(IntPtr thisPtr, IntPtr* phwnd)
            => GetWindowCore(thisPtr, phwnd);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaGetDocument(IntPtr thisPtr, IntPtr* ppDisp)
            => ReturnSelfDispatchCore(thisPtr, ppDisp);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaReturnSelfDispatch(IntPtr thisPtr, IntPtr* ppDisp)
            => ReturnSelfDispatchCore(thisPtr, ppDisp);

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaGetTrue(IntPtr thisPtr, short* pBool)
        {
            if (pBool != null) *pBool = -1;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaGetFalse(IntPtr thisPtr, short* pBool)
        {
            if (pBool != null) *pBool = 0;
            return S_OK;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaPutVisible(IntPtr thisPtr, short value) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaPutProperty(IntPtr thisPtr, IntPtr prop, VARIANT val) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int WbaGetProperty(IntPtr thisPtr, IntPtr prop, VARIANT* pVal) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubOkShort(IntPtr thisPtr, short a) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubPtrOut(IntPtr thisPtr, IntPtr* a)
        {
            if (a != null) *a = IntPtr.Zero;
            return E_NOTIMPL;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Stub2IntPtr(IntPtr thisPtr, int* a, int* b) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Stub5Ptr(IntPtr thisPtr, IntPtr a, IntPtr b, IntPtr c, IntPtr d, IntPtr e) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubOk0(IntPtr thisPtr) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubOkUInt(IntPtr thisPtr, uint a) => S_OK;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubNotImpl0(IntPtr thisPtr) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Stub1Int(IntPtr thisPtr, int a) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Stub1UInt(IntPtr thisPtr, uint a) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Stub1Ptr(IntPtr thisPtr, IntPtr a) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Stub2Ptr(IntPtr thisPtr, IntPtr a, IntPtr b) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int Stub3Ptr(IntPtr thisPtr, IntPtr a, IntPtr b, IntPtr c) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubPtrUShort(IntPtr thisPtr, IntPtr a, ushort b) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubPtrUInt(IntPtr thisPtr, IntPtr a, uint b) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubIntUInt(IntPtr thisPtr, int a, uint b) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubPtrUIntUInt(IntPtr thisPtr, IntPtr a, uint b, uint c) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubUIntPtrOut(IntPtr thisPtr, uint a, IntPtr* b)
        {
            if (b != null) *b = IntPtr.Zero;
            return E_NOTIMPL;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubIntPtrOut(IntPtr thisPtr, int a, IntPtr* b)
        {
            if (b != null) *b = IntPtr.Zero;
            return E_NOTIMPL;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubGuidPtrOut(IntPtr thisPtr, Guid* a, IntPtr* b)
        {
            if (b != null) *b = IntPtr.Zero;
            return E_NOTIMPL;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubUIntOut(IntPtr thisPtr, uint* a) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubIntOut(IntPtr thisPtr, int* a) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubUIntIntOut(IntPtr thisPtr, uint a, int* b) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubUIntPtrPtr(IntPtr thisPtr, uint a, IntPtr b, IntPtr c) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubSendControlMsg(IntPtr thisPtr, uint id, uint uMsg, IntPtr wParam, IntPtr lParam, IntPtr* pret) => E_NOTIMPL;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubCreateViewWindow(IntPtr thisPtr, IntPtr psvPrevious, IntPtr pfs, IntPtr psb, IntPtr prcView, IntPtr* phWnd)
        {
            if (phWnd != null) *phWnd = IntPtr.Zero;
            return E_NOTIMPL;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
        private static int StubGetItemObject(IntPtr thisPtr, uint uItem, Guid* riid, IntPtr* ppv)
        {
            if (ppv != null) *ppv = IntPtr.Zero;
            return E_NOTIMPL;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct VARIANT
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public IntPtr data1;
        public IntPtr data2;
    }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, IntPtr pUnkOuter, uint dwClsContext, ref Guid riid, out IntPtr ppv);

    [DllImport("oleaut32.dll")]
    private static extern IntPtr SafeArrayCreateVector(ushort vt, int lLbound, uint cElements);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(IntPtr psa, out IntPtr ppvData);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(IntPtr psa);

    [DllImport("oleaut32.dll")]
    private static extern int VariantClear(ref VARIANT pvarg);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ILCreateFromPathW(string pszPath);

    [DllImport("shell32.dll")]
    private static extern uint ILGetSize(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILCombine(IntPtr pidl1, IntPtr pidl2);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetNameFromIDList(IntPtr pidl, uint sigdnName, out IntPtr ppszName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(IntPtr pidl, char* pszPath, uint cchPath, uint uOpts);
}
#endif
