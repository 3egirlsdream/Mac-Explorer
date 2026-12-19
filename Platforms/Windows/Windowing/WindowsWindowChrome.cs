using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Rendering.Composition;
using Avalonia.Styling;
using Avalonia.Threading;

namespace MacExplorer.Platforms.Windows.Windowing;

/// <summary>
/// Win32 DWM integration for native Windows 11 rounded corners, drop shadow,
/// dark-mode window frame, flicker-free cloaked first-frame reveal, monitor refresh rate,
/// and reduced-motion preference.
/// </summary>
public static class WindowsWindowChrome
{
    private const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    private const int DWMWA_CLOAK = 13;
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWCP_ROUND = 2;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint SPI_GETCLIENTAREAANIMATION = 0x1042;
    private const int CloakWatchdogMs = 250;

    private sealed class CloakState
    {
        public bool Cloaked;
        public bool RevealScheduled;
        public DispatcherTimer? Watchdog;
    }

    private static readonly ConditionalWeakTable<Window, CloakState> CloakStates = new();

    /// <summary>
    /// Applies native chrome and cloaks the HWND before it becomes visible so Windows 11 DWM never
    /// animates an empty/unstyled frame before the first GPU swapchain commit completes.
    /// </summary>
    public static void PrepareToShow(Window window)
    {
        if (!OperatingSystem.IsWindows() || RuntimePaths.TestRoot != null)
            return;

        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        ApplyChrome(window);
        try
        {
            var disableTransitions = 0;
            DwmSetWindowAttribute(hwnd, DWMWA_TRANSITIONS_FORCEDISABLED, ref disableTransitions, sizeof(int));
            var cloak = 1;
            if (DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloak, sizeof(int)) == 0)
            {
                var state = CloakStates.GetOrCreateValue(window);
                state.Cloaked = true;
                state.Watchdog?.Stop();
                state.Watchdog = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(CloakWatchdogMs) };
                state.Watchdog.Tick += (_, _) => RevealWindow(window);
                state.Watchdog.Start();
            }
        }
        catch { }
    }

    /// <summary>
    /// Schedules atomic uncloaking right after the compositor commits the first fully painted frame.
    /// </summary>
    public static void ScheduleRevealAfterFirstFrame(Window window, Action? afterReveal = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            afterReveal?.Invoke();
            return;
        }

        if (!CloakStates.TryGetValue(window, out var state) || !state.Cloaked)
        {
            afterReveal?.Invoke();
            return;
        }
        if (state.RevealScheduled)
            return;
        state.RevealScheduled = true;

        var commit = ElementComposition.GetElementVisual(window)?.Compositor.RequestCommitAsync() ?? Task.CompletedTask;
        _ = RevealWhenCommittedAsync(window, commit, afterReveal);
    }

    private static async Task RevealWhenCommittedAsync(Window window, Task commit, Action? afterReveal)
    {
        try
        {
            await commit.WaitAsync(TimeSpan.FromMilliseconds(CloakWatchdogMs)).ConfigureAwait(false);
        }
        catch { }

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            RevealWindow(window);
            afterReveal?.Invoke();
        }, DispatcherPriority.Send);
    }

    public static void RevealWindow(Window window)
    {
        if (!OperatingSystem.IsWindows())
            return;

        if (!CloakStates.TryGetValue(window, out var state) || !state.Cloaked)
            return;

        state.Cloaked = false;
        state.RevealScheduled = false;
        state.Watchdog?.Stop();
        state.Watchdog = null;

        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            DwmFlush();
            var cloak = 0;
            DwmSetWindowAttribute(hwnd, DWMWA_CLOAK, ref cloak, sizeof(int));
        }
        catch { }
    }

    public static bool PrefersReducedMotion
    {
        get
        {
            if (!OperatingSystem.IsWindows())
                return false;
            try
            {
                var enabled = true;
                if (SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, ref enabled, 0))
                    return !enabled;
            }
            catch { }
            return false;
        }
    }

    public static double GetDisplayRefreshRate(Window? window)
    {
        if (!OperatingSystem.IsWindows())
            return 60.0;

        try
        {
            var hwnd = window?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
            var monitor = hwnd != IntPtr.Zero
                ? MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)
                : IntPtr.Zero;

            string? deviceName = null;
            if (monitor != IntPtr.Zero)
            {
                var info = new MONITORINFOEXW { cbSize = (uint)Marshal.SizeOf<MONITORINFOEXW>() };
                if (GetMonitorInfoW(monitor, ref info))
                    deviceName = info.szDevice;
            }

            var devMode = new DEVMODEW { dmSize = (ushort)Marshal.SizeOf<DEVMODEW>() };
            if (EnumDisplaySettingsW(deviceName, ENUM_CURRENT_SETTINGS, ref devMode) && devMode.dmDisplayFrequency > 1)
                return Math.Clamp(devMode.dmDisplayFrequency, 30.0, 480.0);
        }
        catch { }

        return 60.0;
    }

    public static void ApplyChrome(Window window)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero)
            return;

        try
        {
            var isDark = window.ActualThemeVariant == ThemeVariant.Dark ? 1 : 0;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref isDark, sizeof(int));

            var cornerPreference = window.WindowState is WindowState.Maximized or WindowState.FullScreen
                ? DWMWCP_DONOTROUND
                : DWMWCP_ROUND;
            DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerPreference, sizeof(int));

            var margins = new MARGINS { cxLeftWidth = 1, cxRightWidth = 1, cyTopHeight = 1, cyBottomHeight = 1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS
    {
        public int cxLeftWidth;
        public int cxRightWidth;
        public int cyTopHeight;
        public int cyBottomHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEXW
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS pMarInset);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFOEXW lpmi);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, [MarshalAs(UnmanagedType.Bool)] ref bool pvParam, uint fWinIni);
}
