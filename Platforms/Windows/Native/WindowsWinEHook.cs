using System;
using System.Runtime.InteropServices;

namespace MacExplorer.Platforms.Windows.Native;

/// <summary>
/// Lightweight Win32 WH_KEYBOARD_LL hook that intercepts Win+E when MExplorer is set as
/// the default file manager, and unhooks immediately on toggle-off or shutdown.
/// </summary>
internal sealed class WindowsWinEHook : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;

    private const int VK_E = 0x45;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_CONTROL = 0x11;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_MENU = 0x12; // Alt
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;
    private const int VK_SHIFT = 0x10;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const byte VK_MASK_DUMMY = 0xFF;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const int SW_RESTORE = 9;
    private const uint ASFW_ANY = 0xFFFFFFFF;

    private readonly Action _onWinEPressed;
    private readonly LowLevelKeyboardProc _proc;
    private IntPtr _hookHandle;
    private bool _lWinDown;
    private bool _rWinDown;
    private bool _swallowedE;
    private bool _disposed;

    public WindowsWinEHook(Action onWinEPressed)
    {
        _onWinEPressed = onWinEPressed ?? throw new ArgumentNullException(nameof(onWinEPressed));
        _proc = HookCallback;
    }

    public bool IsActive => _hookHandle != IntPtr.Zero;

    public bool Install()
    {
        if (_disposed || _hookHandle != IntPtr.Zero)
            return _hookHandle != IntPtr.Zero;

        var hMod = GetModuleHandleW(null);
        _hookHandle = SetWindowsHookExW(WH_KEYBOARD_LL, _proc, hMod, 0);
        return _hookHandle != IntPtr.Zero;
    }

    public void Uninstall()
    {
        _lWinDown = false;
        _rWinDown = false;
        _swallowedE = false;
        if (_hookHandle == IntPtr.Zero)
            return;

        UnhookWindowsHookEx(_hookHandle);
        _hookHandle = IntPtr.Zero;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0)
        {
            var msg = (int)wParam;
            var vkCode = Marshal.ReadInt32(lParam);

            if (msg is WM_KEYDOWN or WM_SYSKEYDOWN)
            {
                if (vkCode == VK_LWIN) _lWinDown = true;
                else if (vkCode == VK_RWIN) _rWinDown = true;
                else if (vkCode == VK_E && IsWinKeyDown() && !IsOtherModifierDown())
                {
                    _swallowedE = true;
                    // Send a harmless unassigned keystroke so releasing Win does not trigger the Start Menu.
                    SuppressStartMenuOnWinRelease();
                    try { _onWinEPressed(); }
                    catch { }
                    return (IntPtr)1;
                }
            }
            else if (msg is WM_KEYUP or WM_SYSKEYUP)
            {
                if (vkCode == VK_LWIN) _lWinDown = false;
                else if (vkCode == VK_RWIN) _rWinDown = false;
                else if (vkCode == VK_E && _swallowedE)
                {
                    _swallowedE = false;
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    private bool IsWinKeyDown()
        => _lWinDown || _rWinDown
        || (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
        || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;

    private static bool IsOtherModifierDown()
        => (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
        || (GetAsyncKeyState(VK_LCONTROL) & 0x8000) != 0
        || (GetAsyncKeyState(VK_RCONTROL) & 0x8000) != 0
        || (GetAsyncKeyState(VK_MENU) & 0x8000) != 0
        || (GetAsyncKeyState(VK_LMENU) & 0x8000) != 0
        || (GetAsyncKeyState(VK_RMENU) & 0x8000) != 0
        || (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0
        || (GetAsyncKeyState(VK_LSHIFT) & 0x8000) != 0
        || (GetAsyncKeyState(VK_RSHIFT) & 0x8000) != 0;

    private static void SuppressStartMenuOnWinRelease()
    {
        try
        {
            keybd_event(VK_MASK_DUMMY, 0, 0, UIntPtr.Zero);
            keybd_event(VK_MASK_DUMMY, 0, KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch { }
    }

    /// <summary>
    /// Reliably brings a top-level window to the foreground on Windows even when another
    /// application currently owns foreground activation (e.g. Win+E or single-instance IPC).
    /// </summary>
    public static void BringWindowToFront(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            if (IsIconic(hwnd))
                ShowWindow(hwnd, SW_RESTORE);

            AllowSetForegroundWindow(ASFW_ANY);
            var fgHwnd = GetForegroundWindow();
            var fgThread = fgHwnd != IntPtr.Zero ? GetWindowThreadProcessId(fgHwnd, out _) : 0;
            var curThread = GetCurrentThreadId();
            var attached = false;
            try
            {
                if (fgThread != 0 && fgThread != curThread)
                    attached = AttachThreadInput(fgThread, curThread, true);

                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                    AttachThreadInput(fgThread, curThread, false);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Uninstall();
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint dwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
