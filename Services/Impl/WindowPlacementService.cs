using System;
using System.Collections.Generic;
using System.Linq;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using AwWindow = global::AwAUI.UI.Window;

namespace MacExplorer.AwAUI.Services;

internal readonly record struct BrowserWindowRect(
    double X,
    double Y,
    double Width,
    double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public bool IsValid => Width > 0 && Height > 0;

    public bool ContainsPoint(double x, double y)
        => IsValid && x >= X && x < Right && y >= Y && y < Bottom;
}

internal readonly record struct BrowserScreenInfo(
    BrowserWindowRect WorkingArea,
    BrowserWindowRect Bounds,
    double CoordinateScale,
    bool IsPrimary)
{
    public BrowserWindowRect EffectiveBounds => Bounds.IsValid ? Bounds : WorkingArea;
    public BrowserWindowRect EffectiveWorkingArea => WorkingArea.IsValid ? WorkingArea : Bounds;
    public double EffectiveScale => CoordinateScale > 0 ? CoordinateScale : 1.0;
}

internal readonly record struct BrowserWindowPlacement(
    double NormalWidth,
    double NormalHeight,
    double PositionX,
    double PositionY,
    bool IsMaximized,
    bool HasExplicitPosition);

internal interface IBrowserWindowHost
{
    AwWindow? NativeWindow { get; }
    bool IsVisible { get; }
    bool IsClosed { get; }
    bool IsActive { get; }
    WindowState WindowState { get; }
    (double X, double Y) GetPosition();
    void SetPosition(double x, double y);
    (double Width, double Height) GetClientSize();
    BrowserScreenInfo? GetCurrentScreen();
    IReadOnlyList<BrowserScreenInfo> GetScreens();
    void Show();
    void Close();

    event Action? Activated;
    event Action<bool>? IsActiveChanged;
    event Action? PositionChanged;
    event Action? Closed;
}

internal static class BrowserWindowPlacementMath
{
    public const double DefaultWidth = 1280.0;
    public const double DefaultHeight = 800.0;
    public const double DefaultMinWidth = 640.0;
    public const double DefaultMinHeight = 400.0;
    public const double CascadeOffsetDip = 24.0;

    public static BrowserWindowPlacement Center(
        double width,
        double height,
        bool maximized,
        BrowserWindowRect workingArea,
        double scaling,
        double minWidth = DefaultMinWidth,
        double minHeight = DefaultMinHeight)
    {
        var scale = scaling > 0 ? scaling : 1.0;
        var maxWidth = workingArea.Width / scale;
        var maxHeight = workingArea.Height / scale;
        width = Math.Min(maxWidth, Math.Max(Math.Min(minWidth, maxWidth), width));
        height = Math.Min(maxHeight, Math.Max(Math.Min(minHeight, maxHeight), height));
        var scaledWidth = Math.Round(width * scale);
        var scaledHeight = Math.Round(height * scale);
        return new BrowserWindowPlacement(
            width,
            height,
            workingArea.X + Math.Floor((workingArea.Width - scaledWidth) / 2.0),
            workingArea.Y + Math.Floor((workingArea.Height - scaledHeight) / 2.0),
            maximized,
            HasExplicitPosition: true);
    }

    public static BrowserWindowPlacement Clamp(
        BrowserWindowPlacement placement,
        BrowserWindowRect workingArea,
        double scaling,
        double minWidth = DefaultMinWidth,
        double minHeight = DefaultMinHeight)
    {
        var scale = scaling > 0 ? scaling : 1.0;
        var sized = Center(
            placement.NormalWidth,
            placement.NormalHeight,
            placement.IsMaximized,
            workingArea,
            scale,
            minWidth,
            minHeight);
        var scaledWidth = Math.Round(sized.NormalWidth * scale);
        var scaledHeight = Math.Round(sized.NormalHeight * scale);
        var maxX = Math.Max(workingArea.X, workingArea.Right - scaledWidth);
        var maxY = Math.Max(workingArea.Y, workingArea.Bottom - scaledHeight);
        var x = Math.Clamp(placement.PositionX, workingArea.X, maxX);
        var y = Math.Clamp(placement.PositionY, workingArea.Y, maxY);
        return sized with { PositionX = x, PositionY = y, HasExplicitPosition = true };
    }

    public static bool FitsWithinWorkingArea(
        BrowserWindowPlacement placement,
        BrowserWindowRect workingArea,
        double scaling)
    {
        var scale = scaling > 0 ? scaling : 1.0;
        var scaledWidth = Math.Round(placement.NormalWidth * scale);
        var scaledHeight = Math.Round(placement.NormalHeight * scale);
        return placement.PositionX >= workingArea.X
               && placement.PositionY >= workingArea.Y
               && placement.PositionX + scaledWidth <= workingArea.Right
               && placement.PositionY + scaledHeight <= workingArea.Bottom;
    }

    public static BrowserScreenInfo? FindScreenForPoint(
        IReadOnlyList<BrowserScreenInfo> screens,
        double x,
        double y)
    {
        for (var i = 0; i < screens.Count; i++)
        {
            if (screens[i].EffectiveBounds.ContainsPoint(x, y))
                return screens[i];
        }
        for (var i = 0; i < screens.Count; i++)
        {
            if (screens[i].EffectiveWorkingArea.ContainsPoint(x, y))
                return screens[i];
        }
        return null;
    }

    public static BrowserScreenInfo? FindPrimaryScreen(IReadOnlyList<BrowserScreenInfo> screens)
    {
        for (var i = 0; i < screens.Count; i++)
        {
            if (screens[i].IsPrimary)
                return screens[i];
        }
        return screens.Count > 0 ? screens[0] : null;
    }
}

internal sealed class BrowserWindowPlacementTracker
{
    private readonly Dictionary<IBrowserWindowHost, BrowserWindowPlacement> _normalPlacements = [];

    public void Clear() => _normalPlacements.Clear();

    public void Remove(IBrowserWindowHost host) => _normalPlacements.Remove(host);

    public bool TryGetNormal(IBrowserWindowHost host, out BrowserWindowPlacement placement)
        => _normalPlacements.TryGetValue(host, out placement);

    public void RecordInitial(IBrowserWindowHost host, BrowserWindowPlacement? knownPlacement = null)
    {
        if (knownPlacement is { } placement && placement.NormalWidth > 0 && placement.NormalHeight > 0)
        {
            _normalPlacements[host] = placement with { IsMaximized = false };
        }

        if (!CaptureNormal(host) && !_normalPlacements.ContainsKey(host))
        {
            var screens = SafeGetScreens(host);
            var screen = SafeGetCurrentScreen(host) ?? BrowserWindowPlacementMath.FindPrimaryScreen(screens);
            var fallback = screen is { EffectiveWorkingArea.IsValid: true } validScreen
                ? BrowserWindowPlacementMath.Center(
                    BrowserWindowPlacementMath.DefaultWidth,
                    BrowserWindowPlacementMath.DefaultHeight,
                    maximized: false,
                    validScreen.EffectiveWorkingArea,
                    validScreen.EffectiveScale)
                : new BrowserWindowPlacement(
                    BrowserWindowPlacementMath.DefaultWidth,
                    BrowserWindowPlacementMath.DefaultHeight,
                    0,
                    0,
                    IsMaximized: false,
                    HasExplicitPosition: false);
            _normalPlacements[host] = fallback;
        }
    }

    public bool CaptureNormal(IBrowserWindowHost host)
    {
        try
        {
            if (host.IsClosed || host.WindowState != WindowState.Normal)
                return false;

            var (width, height) = host.GetClientSize();
            if (width <= 0 || height <= 0)
                return false;

            var (x, y) = host.GetPosition();
            _normalPlacements[host] = new BrowserWindowPlacement(
                width,
                height,
                x,
                y,
                IsMaximized: false,
                HasExplicitPosition: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public BrowserWindowPlacement ComputeSecondary(IBrowserWindowHost? source)
    {
        if (source != null)
            CaptureNormal(source);

        if (source == null || !_normalPlacements.TryGetValue(source, out var sourcePlacement))
            return CenterOnPrimary(source);

        var screens = SafeGetScreens(source);
        var screen = (sourcePlacement.HasExplicitPosition
                         ? BrowserWindowPlacementMath.FindScreenForPoint(screens, sourcePlacement.PositionX, sourcePlacement.PositionY)
                         : null)
                     ?? SafeGetCurrentScreen(source)
                     ?? BrowserWindowPlacementMath.FindPrimaryScreen(screens);

        if (screen == null || !screen.Value.EffectiveWorkingArea.IsValid)
            return sourcePlacement with { IsMaximized = false };

        var resolvedScreen = screen.Value;
        var workingArea = resolvedScreen.EffectiveWorkingArea;
        var scale = resolvedScreen.EffectiveScale;

        if (!sourcePlacement.HasExplicitPosition)
        {
            return BrowserWindowPlacementMath.Center(
                sourcePlacement.NormalWidth,
                sourcePlacement.NormalHeight,
                maximized: false,
                workingArea,
                scale);
        }

        var offset = Math.Round(BrowserWindowPlacementMath.CascadeOffsetDip * scale);
        var candidate = sourcePlacement with
        {
            PositionX = sourcePlacement.PositionX + offset,
            PositionY = sourcePlacement.PositionY + offset,
            IsMaximized = false,
            HasExplicitPosition = true
        };

        return BrowserWindowPlacementMath.FitsWithinWorkingArea(candidate, workingArea, scale)
            ? BrowserWindowPlacementMath.Clamp(candidate, workingArea, scale)
            : BrowserWindowPlacementMath.Center(
                candidate.NormalWidth,
                candidate.NormalHeight,
                maximized: false,
                workingArea,
                scale);
    }

    private static BrowserWindowPlacement CenterOnPrimary(IBrowserWindowHost? referenceHost)
    {
        var screens = referenceHost != null ? SafeGetScreens(referenceHost) : Array.Empty<BrowserScreenInfo>();
        var screen = BrowserWindowPlacementMath.FindPrimaryScreen(screens)
                     ?? (referenceHost != null ? SafeGetCurrentScreen(referenceHost) : null);

        if (screen is { EffectiveWorkingArea.IsValid: true } validScreen)
        {
            return BrowserWindowPlacementMath.Center(
                BrowserWindowPlacementMath.DefaultWidth,
                BrowserWindowPlacementMath.DefaultHeight,
                maximized: false,
                validScreen.EffectiveWorkingArea,
                validScreen.EffectiveScale);
        }

        return new BrowserWindowPlacement(
            BrowserWindowPlacementMath.DefaultWidth,
            BrowserWindowPlacementMath.DefaultHeight,
            0,
            0,
            IsMaximized: false,
            HasExplicitPosition: false);
    }

    private static IReadOnlyList<BrowserScreenInfo> SafeGetScreens(IBrowserWindowHost host)
    {
        try { return host.GetScreens() ?? Array.Empty<BrowserScreenInfo>(); }
        catch { return Array.Empty<BrowserScreenInfo>(); }
    }

    private static BrowserScreenInfo? SafeGetCurrentScreen(IBrowserWindowHost host)
    {
        try { return host.GetCurrentScreen(); }
        catch { return null; }
    }
}

internal sealed class AwBrowserWindowHost : IBrowserWindowHost
{
    private readonly AwWindow _window;
    private readonly Action<AwWindow> _onActivated;
    private readonly Action<AwWindow, bool> _onIsActiveChanged;
    private readonly Action<AwWindow> _onPositionChanged;
    private readonly Action<AwWindow> _onClosed;
    private bool _isActive;
    private bool _unsubscribed;

    public AwBrowserWindowHost(AwWindow window, bool initiallyActive = false)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _isActive = initiallyActive;

        _onActivated = HandleActivated;
        _onIsActiveChanged = HandleIsActiveChanged;
        _onPositionChanged = HandlePositionChanged;
        _onClosed = HandleClosed;

        _window.Activated += _onActivated;
        _window.IsActiveChanged += _onIsActiveChanged;
        _window.PositionChanged += _onPositionChanged;
        _window.Closed += _onClosed;
    }

    public AwWindow? NativeWindow => _window;
    public bool IsVisible => !_window.IsClosed && _window.IsVisible;
    public bool IsClosed => _window.IsClosed;
    public bool IsActive => !_window.IsClosed && _isActive;
    public WindowState WindowState => _window.WindowState;

    public event Action? Activated;
    public event Action<bool>? IsActiveChanged;
    public event Action? PositionChanged;
    public event Action? Closed;

    public (double X, double Y) GetPosition()
    {
        var pos = _window.Position;
        return ((double)pos.X, (double)pos.Y);
    }

    public void SetPosition(double x, double y)
    {
        _window.Position = new global::AwAUI.Point((float)x, (float)y);
    }

    public (double Width, double Height) GetClientSize()
    {
        var size = _window.ClientSize;
        return ((double)size.Width, (double)size.Height);
    }

    public BrowserScreenInfo? GetCurrentScreen()
        => _window.CurrentScreen is { } current ? DescribeScreen(current) : null;

    public IReadOnlyList<BrowserScreenInfo> GetScreens()
        => _window.Screens?.All.Select(DescribeScreen).ToArray() ?? [];

    // Both Window.Position and Screen.WorkingArea are expressed in logical units.
    // Using the backing scale here would offset a new window twice on Retina displays.
    internal static BrowserScreenInfo DescribeScreen(Screen screen)
    {
        static BrowserWindowRect ConvertRect(global::AwAUI.Rect r) => new(r.X, r.Y, r.Width, r.Height);
        return new BrowserScreenInfo(ConvertRect(screen.WorkingArea), ConvertRect(screen.Bounds), 1, screen.IsPrimary);
    }

    public void Show()
    {
        if (!_window.IsClosed)
            _window.Show();
    }

    public void Close()
    {
        if (!_window.IsClosed)
            _window.Close();
    }

    public void DetachEvents()
    {
        if (_unsubscribed)
            return;
        _unsubscribed = true;
        _window.Activated -= _onActivated;
        _window.IsActiveChanged -= _onIsActiveChanged;
        _window.PositionChanged -= _onPositionChanged;
        _window.Closed -= _onClosed;
    }

    private void HandleActivated(AwWindow _)
    {
        _isActive = true;
        Activated?.Invoke();
    }

    private void HandleIsActiveChanged(AwWindow _, bool isActive)
    {
        _isActive = isActive;
        IsActiveChanged?.Invoke(isActive);
    }

    private void HandlePositionChanged(AwWindow _)
    {
        PositionChanged?.Invoke();
    }

    private void HandleClosed(AwWindow _)
    {
        _isActive = false;
        DetachEvents();
        Closed?.Invoke();
    }
}
