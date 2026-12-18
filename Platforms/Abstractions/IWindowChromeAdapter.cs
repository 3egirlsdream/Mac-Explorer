using Avalonia.Controls;

namespace MacExplorer.Platforms.Abstractions;

/// <summary>
/// Platform window chrome hooks (traffic lights / shadow on macOS, DWM / Snap on Windows).
/// </summary>
public interface IWindowChromeAdapter
{
    bool PrefersReducedMotion { get; }
    bool UsesRightSideWindowControls { get; }
    double GetDisplayRefreshRate(Window? window);
    void PrepareWindow(Window window);
    void ApplyChrome(Window window);
    bool TryToggleMaximize(Window window, bool currentlyMaximized, bool animate, System.Action<bool>? onCompleted = null);
}
