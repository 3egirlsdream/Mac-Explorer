using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace MacExplorer.AwAUI.Platform.Windows;

/// <summary>
/// Win32 Shell_NotifyIconW backend hosted on a dedicated STA thread with a hidden top-level
/// message window so tray icons, popup menus, and Explorer restarts never touch the main WndProc.
/// </summary>
internal sealed class AwWindowsTrayWin32Backend : IAwWindowsTrayBackend
{
    private const uint WsPopup = 0x80000000;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;

    private const uint WmNull = 0x0000;
    private const uint WmDestroy = 0x0002;
    private const uint WmClose = 0x0010;
    private const uint WmCancelMode = 0x001F;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmNoNotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;

    private const uint ImageIcon = 1;
    private const uint LrDefaultColor = 0x00000000;
    private const uint LrLoadFromFile = 0x00000010;

    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;
    private const int ErrorClassAlreadyExists = 1410;
    private const uint TrayIconId = 1;

    private static readonly IntPtr IdiApplication = new(32512);
    private static readonly object ClassRegistrationGate = new();
    private static readonly string WindowClassName = $"MacExplorer.AwAUI.TrayWindow.{Environment.ProcessId}";
    private static readonly WndProcDelegate StaticWndProc = WindowProc;
    private static readonly ConcurrentDictionary<IntPtr, AwWindowsTrayWin32Backend> Instances = new();
    private static bool _classRegistered;

    private readonly object _stateGate = new();
    private AwWindowsTrayLabels _labels;
    private Action<AwWindowsTrayAction>? _onAction;
    private Thread? _messageThread;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _iconAdded;
    private bool _menuOpen;
    private uint _taskbarCreatedMessage;
    private volatile bool _closing;

    public bool Show(AwWindowsTrayLabels labels, Action<AwWindowsTrayAction> onAction)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        lock (_stateGate)
        {
            _labels = labels;
            _onAction = onAction;
            if (_messageThread is { IsAlive: true } && _hwnd != IntPtr.Zero && !_closing)
                return true;

            _closing = false;
        }

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() => RunMessageLoop(ready))
        {
            IsBackground = true,
            Name = "AwWindowsTrayMessageLoop"
        };

        if (OperatingSystem.IsWindows())
            thread.SetApartmentState(ApartmentState.STA);

        lock (_stateGate)
            _messageThread = thread;

        thread.Start();

        var signaled = ready.Task.Wait(TimeSpan.FromSeconds(5));
        if (signaled && ready.Task.Result)
            return true;

        Hide();
        return false;
    }

    public void UpdateLabels(AwWindowsTrayLabels labels)
    {
        IntPtr hwnd;
        lock (_stateGate)
        {
            _labels = labels;
            hwnd = _hwnd;
        }

        if (hwnd != IntPtr.Zero && !_closing && OperatingSystem.IsWindows())
            PostMessageW(hwnd, AwWindowsTrayMessageMap.WmAppUpdateLabels, UIntPtr.Zero, IntPtr.Zero);
    }

    public void Hide()
    {
        Thread? thread;
        IntPtr hwnd;
        lock (_stateGate)
        {
            _closing = true;
            thread = _messageThread;
            hwnd = _hwnd;
        }

        if (OperatingSystem.IsWindows() && hwnd != IntPtr.Zero)
        {
            PostMessageW(hwnd, WmCancelMode, UIntPtr.Zero, IntPtr.Zero);
            PostMessageW(hwnd, WmClose, UIntPtr.Zero, IntPtr.Zero);
        }

        if (thread != null && thread.IsAlive && Environment.CurrentManagedThreadId != thread.ManagedThreadId)
        {
            try { thread.Join(TimeSpan.FromSeconds(2)); }
            catch { }
        }

        lock (_stateGate)
        {
            if (ReferenceEquals(_messageThread, thread))
                _messageThread = null;
            _onAction = null;
        }
    }

    public void Dispose() => Hide();

    private void RunMessageLoop(TaskCompletionSource<bool> ready)
    {
        var hwnd = IntPtr.Zero;
        try
        {
            var hInstance = GetModuleHandleW(null);
            if (!EnsureWindowClassRegistered(hInstance))
            {
                ready.TrySetResult(false);
                return;
            }

            _taskbarCreatedMessage = RegisterWindowMessageW("TaskbarCreated");

            hwnd = CreateWindowExW(
                WsExToolWindow | WsExNoActivate,
                WindowClassName,
                WindowClassName,
                WsPopup,
                0, 0, 0, 0,
                IntPtr.Zero,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                ready.TrySetResult(false);
                return;
            }

            (_hIcon, _ownsIcon) = LoadTrayIcon(hInstance);
            Instances[hwnd] = this;
            lock (_stateGate)
                _hwnd = hwnd;

            if (!AddNotifyIcon(hwnd))
            {
                Instances.TryRemove(hwnd, out _);
                lock (_stateGate)
                    _hwnd = IntPtr.Zero;
                DestroyWindow(hwnd);
                hwnd = IntPtr.Zero;
                ready.TrySetResult(false);
                return;
            }

            ready.TrySetResult(true);

            while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch
        {
            ready.TrySetResult(false);
        }
        finally
        {
            if (hwnd != IntPtr.Zero)
            {
                DeleteNotifyIcon(hwnd);
                Instances.TryRemove(hwnd, out _);
                lock (_stateGate)
                {
                    if (_hwnd == hwnd)
                        _hwnd = IntPtr.Zero;
                }
            }

            ReleaseIcon();
        }
    }

    private IntPtr HandleMessage(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        if (msg == AwWindowsTrayMessageMap.WmAppTrayCallback)
        {
            if (!_closing)
            {
                var action = AwWindowsTrayMessageMap.ClassifyTrayCallbackMessage(lParam);
                if (action == AwWindowsTrayAction.ShowContextMenu)
                    ShowContextMenu(hWnd);
                else if (action != AwWindowsTrayAction.None)
                    DispatchAction(action);
            }
            return IntPtr.Zero;
        }

        if (msg == AwWindowsTrayMessageMap.WmAppUpdateLabels)
        {
            if (!_closing)
                UpdateNotifyIconTooltip(hWnd);
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMessage != 0 && msg == _taskbarCreatedMessage)
        {
            if (!_closing)
                AddNotifyIcon(hWnd);
            return IntPtr.Zero;
        }

        if (msg == WmClose)
        {
            _closing = true;
            DeleteNotifyIcon(hWnd);
            DestroyWindow(hWnd);
            return IntPtr.Zero;
        }

        if (msg == WmDestroy)
        {
            _closing = true;
            DeleteNotifyIcon(hWnd);
            Instances.TryRemove(hWnd, out _);
            lock (_stateGate)
            {
                if (_hwnd == hWnd)
                    _hwnd = IntPtr.Zero;
            }
            PostQuitMessage(0);
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu(IntPtr hWnd)
    {
        if (_menuOpen || _closing)
            return;

        _menuOpen = true;
        var hMenu = IntPtr.Zero;
        try
        {
            AwWindowsTrayLabels labels;
            lock (_stateGate)
                labels = _labels;

            hMenu = CreatePopupMenu();
            if (hMenu == IntPtr.Zero)
                return;

            AppendMenuW(hMenu, MfString, new UIntPtr(AwWindowsTrayMessageMap.CmdOpen), labels.OpenText);
            AppendMenuW(hMenu, MfString, new UIntPtr(AwWindowsTrayMessageMap.CmdNewWindow), labels.NewWindowText);
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, new UIntPtr(AwWindowsTrayMessageMap.CmdQuit), labels.QuitText);
            SetMenuDefaultItem(hMenu, AwWindowsTrayMessageMap.CmdOpen, 0);

            if (!GetCursorPos(out var pt))
                return;

            SetForegroundWindow(hWnd);
            var selected = TrackPopupMenuEx(
                hMenu,
                TpmRightButton | TpmNoNotify | TpmReturnCmd,
                pt.X,
                pt.Y,
                hWnd,
                IntPtr.Zero);
            PostMessageW(hWnd, WmNull, UIntPtr.Zero, IntPtr.Zero);

            var action = AwWindowsTrayMessageMap.ClassifyMenuCommand(selected);
            if (action != AwWindowsTrayAction.None)
                DispatchAction(action);
        }
        finally
        {
            if (hMenu != IntPtr.Zero)
                DestroyMenu(hMenu);
            _menuOpen = false;
        }
    }

    private void DispatchAction(AwWindowsTrayAction action)
    {
        Action<AwWindowsTrayAction>? callback;
        lock (_stateGate)
            callback = _onAction;

        if (callback == null || _closing)
            return;

        // Invoke off the STA tray message thread so synchronous Hide()/Dispose() inside quit() never deadlocks.
        ThreadPool.QueueUserWorkItem(static state =>
        {
            var (cb, act) = ((Action<AwWindowsTrayAction>, AwWindowsTrayAction))state!;
            try { cb(act); }
            catch { }
        }, (callback, action));
    }

    private bool AddNotifyIcon(IntPtr hWnd)
    {
        AwWindowsTrayLabels labels;
        lock (_stateGate)
            labels = _labels;

        var data = CreateNotifyIconData(hWnd);
        data.uFlags = NifMessage | NifTip | (_hIcon != IntPtr.Zero ? NifIcon : 0u);
        data.uCallbackMessage = AwWindowsTrayMessageMap.WmAppTrayCallback;
        data.hIcon = _hIcon;
        data.szTip = AwWindowsTrayMessageMap.FormatTooltip(labels.Tooltip);

        _iconAdded = Shell_NotifyIconW(NimAdd, ref data);
        return _iconAdded;
    }

    private void UpdateNotifyIconTooltip(IntPtr hWnd)
    {
        if (!_iconAdded)
            return;

        AwWindowsTrayLabels labels;
        lock (_stateGate)
            labels = _labels;

        var data = CreateNotifyIconData(hWnd);
        data.uFlags = NifTip;
        data.szTip = AwWindowsTrayMessageMap.FormatTooltip(labels.Tooltip);
        Shell_NotifyIconW(NimModify, ref data);
    }

    private void DeleteNotifyIcon(IntPtr hWnd)
    {
        if (!_iconAdded)
            return;

        _iconAdded = false;
        var data = CreateNotifyIconData(hWnd);
        Shell_NotifyIconW(NimDelete, ref data);
    }

    private static NOTIFYICONDATAW CreateNotifyIconData(IntPtr hWnd) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = hWnd,
        uID = TrayIconId,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private static (IntPtr Icon, bool OwnsIcon) LoadTrayIcon(IntPtr hInstance)
    {
        var cx = GetSystemMetrics(SmCxSmIcon);
        var cy = GetSystemMetrics(SmCySmIcon);
        if (cx <= 0) cx = 16;
        if (cy <= 0) cy = 16;

        // 1. Embedded PE ApplicationIcon resource (#32512).
        if (hInstance != IntPtr.Zero)
        {
            var icon = LoadImageW(hInstance, IdiApplication, ImageIcon, cx, cy, LrDefaultColor);
            if (icon != IntPtr.Zero)
                return (icon, true);
        }

        // 2. Fallback: extract first small icon from the running executable.
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            if (ExtractIconExW(processPath, 0, IntPtr.Zero, out var smallIcon, 1) > 0 && smallIcon != IntPtr.Zero)
                return (smallIcon, true);
        }

        // 3. Fallback: loose Assets/appicon.ico next to the app binary.
        var assetPath = Path.Combine(AppContext.BaseDirectory, "Assets", "appicon.ico");
        if (File.Exists(assetPath))
        {
            var fileIcon = LoadImageW(IntPtr.Zero, assetPath, ImageIcon, cx, cy, LrLoadFromFile | LrDefaultColor);
            if (fileIcon != IntPtr.Zero)
                return (fileIcon, true);
        }

        // 4. Last resort: shared system application icon (must not be destroyed).
        return (LoadIconW(IntPtr.Zero, IdiApplication), false);
    }

    private void ReleaseIcon()
    {
        var icon = _hIcon;
        var owns = _ownsIcon;
        _hIcon = IntPtr.Zero;
        _ownsIcon = false;
        if (icon != IntPtr.Zero && owns && OperatingSystem.IsWindows())
            DestroyIcon(icon);
    }

    private static bool EnsureWindowClassRegistered(IntPtr hInstance)
    {
        lock (ClassRegistrationGate)
        {
            if (_classRegistered)
                return true;

            var wndClass = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticWndProc),
                hInstance = hInstance,
                lpszClassName = WindowClassName
            };

            if (RegisterClassExW(ref wndClass) != 0 || Marshal.GetLastWin32Error() == ErrorClassAlreadyExists)
            {
                _classRegistered = true;
                return true;
            }

            return false;
        }
    }

    private static IntPtr WindowProc(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam)
    {
        if (Instances.TryGetValue(hWnd, out var backend))
            return backend.HandleMessage(hWnd, msg, wParam, lParam);
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public UIntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, UIntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(
        IntPtr hmenu,
        uint fuFlags,
        int x,
        int y,
        IntPtr hwnd,
        IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst,
        IntPtr lpszName,
        uint uType,
        int cxDesired,
        int cyDesired,
        uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst,
        string lpszName,
        uint uType,
        int cxDesired,
        int cyDesired,
        uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        IntPtr phiconLarge,
        out IntPtr phiconSmall,
        uint nIcons);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);
}
