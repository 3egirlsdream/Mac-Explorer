using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Windows host for File Delivery ("文件速递"):
/// - System Tray Icon (Avalonia TrayIcon) with click-to-toggle flyout & right-click menu
/// - Screen-edge floating drop shelf (WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW)
///   that accepts external & internal file drops without stealing focus.
/// </summary>
internal sealed class WindowsFileDeliveryHost : IDisposable
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOPMOST = 0x00000008L;
    private const long WS_EX_TOOLWINDOW = 0x00000080L;
    private const long WS_EX_NOACTIVATE = 0x08000000L;

    private TrayIcon? _trayIcon;
    private bool _disposed;

    public event Action? Clicked;
    public event Action? ToggleDropShelfRequested;

    public WindowsFileDeliveryHost()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Dispatcher.UIThread.Post(CreateTrayIcon);
    }

    private void CreateTrayIcon()
    {
        if (_disposed || _trayIcon != null || Application.Current == null)
            return;

        try
        {
            WindowIcon? icon = null;
            try
            {
                using var stream = AssetLoader.Open(new Uri("avares://MacExplorer/Assets/appicon.ico"));
                icon = new WindowIcon(stream);
            }
            catch { }

            var menu = new NativeMenu();

            var openDelivery = new NativeMenuItem("打开文件速递");
            openDelivery.Click += (_, _) => Clicked?.Invoke();
            menu.Add(openDelivery);

            var toggleShelf = new NativeMenuItem("显示/隐藏边缘悬浮拖放舱");
            toggleShelf.Click += (_, _) => ToggleDropShelfRequested?.Invoke();
            menu.Add(toggleShelf);

            menu.Add(new NativeMenuItemSeparator());

            var openMain = new NativeMenuItem("打开 MExplorer 主窗口");
            openMain.Click += (_, _) => App.ShowMainWindow();
            menu.Add(openMain);

            _trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = "MExplorer · 文件速递",
                Menu = menu,
                IsVisible = true
            };
            _trayIcon.Clicked += (_, _) => Clicked?.Invoke();

            var icons = TrayIcon.GetIcons(Application.Current) ?? new TrayIcons();
            icons.Add(_trayIcon);
            TrayIcon.SetIcons(Application.Current, icons);
        }
        catch { }
    }

    public static void PrepareFlyoutWindow(Window window)
    {
        window.Topmost = true;
        window.ShowInTaskbar = false;
    }

    public static void PlaceFlyoutWindow(Window window)
    {
        var screen = window.Screens.Primary ?? window.Screens.All.FirstOrDefault();
        if (screen == null) return;

        var work = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var widthPx = (int)Math.Round(window.Width * scale);
        var heightPx = (int)Math.Round(window.Height * scale);
        var marginPx = (int)Math.Round(12 * scale);

        var x = Math.Max(work.X + marginPx, work.Right - widthPx - marginPx);
        var y = Math.Max(work.Y + marginPx, work.Bottom - heightPx - marginPx);
        window.Position = new PixelPoint(x, y);
    }

    public static void PrepareEdgeDropShelf(Window window)
    {
        window.Topmost = true;
        window.ShowInTaskbar = false;
        window.ShowActivated = false;

        if (window.TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != IntPtr.Zero)
            ApplyFloatingNoActivateStyle(hwnd);
        else
            window.Opened += OnShelfOpened;
    }

    public static void PlaceEdgeDropShelf(Window window)
    {
        var screen = window.Screens.Primary ?? window.Screens.All.FirstOrDefault();
        if (screen == null) return;

        var work = screen.WorkingArea;
        var scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        var widthPx = (int)Math.Round((window.Width > 0 ? window.Width : 240) * scale);
        var heightPx = (int)Math.Round((window.Height > 0 ? window.Height : 140) * scale);
        var marginPx = (int)Math.Round(12 * scale);

        var x = Math.Max(work.X + marginPx, work.Right - widthPx - marginPx);
        var y = work.Y + Math.Max(marginPx, (work.Height - heightPx) / 3);
        window.Position = new PixelPoint(x, y);
    }

    public static string[] ExtractDroppedLocalPaths(DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files == null) return [];

        return files
            .Select(item => item.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && (File.Exists(path) || Directory.Exists(path)))
            .Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void OnShelfOpened(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            window.Opened -= OnShelfOpened;
            if (window.TryGetPlatformHandle() is { Handle: var hwnd } && hwnd != IntPtr.Zero)
                ApplyFloatingNoActivateStyle(hwnd);
        }
    }

    private static void ApplyFloatingNoActivateStyle(IntPtr hwnd)
    {
        try
        {
            var exStyle = GetWindowLongPtrW(hwnd, GWL_EXSTYLE).ToInt64();
            var updated = exStyle | WS_EX_NOACTIVATE | WS_EX_TOPMOST | WS_EX_TOOLWINDOW;
            if (updated != exStyle)
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, new IntPtr(updated));
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var tray = _trayIcon;
        _trayIcon = null;
        if (tray == null) return;

        void Remove()
        {
            try
            {
                tray.IsVisible = false;
                if (Application.Current != null && TrayIcon.GetIcons(Application.Current) is { } icons)
                    icons.Remove(tray);
                tray.Dispose();
            }
            catch { }
        }

        if (Dispatcher.UIThread.CheckAccess()) Remove();
        else Dispatcher.UIThread.Post(Remove);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtrW(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
