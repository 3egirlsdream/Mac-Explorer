using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Threading;
using AwAUI.Platform;
using AwAUI.Svg;
using AwAUI.UI;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// 1:1 Windows top-right caption buttons (Minimize, Maximize/Restore, Close)
/// extracted from Controls/WindowTitleBar.axaml(.cs), Assets/ButtonStyles.axaml,
/// and Assets/ThemeTokens.axaml for AwAUI main shell titlebars.
/// </summary>
public static class WindowsCaptionButtons
{
    public const string ControlsName = "WindowsCaptionControls";
    public const string MinimizeButtonName = "WinMinimizeButton";
    public const string MaximizeButtonName = "WinMaximizeButton";
    public const string CloseButtonName = "WinCloseButton";

    public const string MinimizeGlyphName = "WinMinimizeGlyph";
    public const string MaximizeGlyphName = "WinMaximizeGlyph";
    public const string RestoreGlyphName = "WinRestoreGlyph";
    public const string CloseGlyphName = "WinCloseGlyph";

    public const string MinimizeTooltip = "最小化窗口";
    public const string MaximizeTooltip = "最大化窗口";
    public const string RestoreTooltip = "还原窗口";
    public const string CloseTooltip = "关闭窗口";

    // Exact 256x256 StreamGeometry paths from Controls/WindowTitleBar.axaml.
    internal const string MinimizeGeometry =
        "M224,128 a8,8 0 0 1 -8,8 H40 a8,8 0 0 1 0,-16 H216 A8,8 0 0 1 224,128 Z";

    internal const string MaximizeGeometry =
        "M208,32 H48 A16,16 0 0 0 32,48 V208 a16,16 0 0 0 16,16 H208 a16,16 0 0 0 16,-16 V48 A16,16 0 0 0 208,32 Z m0,176 H48 V48 H208 V208 Z";

    internal const string RestoreGeometry =
        "M216,32 H88 a8,8 0 0 0 -8,8 V80 H40 a8,8 0 0 0 -8,8 V216 a8,8 0 0 0 8,8 H168 a8,8 0 0 0 8,-8 V176 h40 a8,8 0 0 0 8,-8 V40 A8,8 0 0 0 216,32 Z M160,208 H48 V96 H160 Z m48,-48 H176 V88 a8,8 0 0 0 -8,-8 H96 V48 H208 Z";

    internal const string CloseGeometry =
        "M205.66,194.34 a8,8 0 0 1 -11.32,11.32 L128,139.31 L61.66,205.66 a8,8 0 0 1 -11.32,-11.32 L116.69,128 L50.34,61.66 A8,8 0 0 1 61.66,50.34 L128,116.69 l66.34,-66.35 a8,8 0 0 1 11.32,11.32 L139.31,128 Z";

    // Exact Light/Dark theme tokens from WindowTitleBar.axaml & ThemeTokens.axaml.
    internal const string LightGlyphDefault = "#4A505A";
    internal const string DarkGlyphDefault = "#B8BEC8";
    internal const string LightGlyphActive = "#1D1D1F";
    internal const string DarkGlyphActive = "#ECEEF2";
    internal const string LightHoverBg = "#ECEEF2";
    internal const string DarkHoverBg = "#2B3038";
    internal const string LightPressedBg = "#E2E5EC";
    internal const string DarkPressedBg = "#353B45";
    internal const string LightCloseHoverBg = "#BF3B43";
    internal const string DarkCloseHoverBg = "#C42B1C";
    internal const string ClosePressedBg = "#A32E38";
    internal const string CloseActiveGlyph = "#FFFFFF";

    private static readonly ConcurrentDictionary<(CaptionGlyphKind Kind, string Fill), ImageSource> GlyphCache = new();

    public static Node Build(global::AwAUI.UI.Window? window, bool dark)
    {
        var target = window is null ? null : new AwWindowCaptionTarget(window);
        return new WindowsCaptionButtonsView(target, dark)
        {
            Key = BuildKey(window, dark)
        };
    }

    [EditorBrowsable(EditorBrowsableState.Never)]
    public static WindowsCaptionButtonsView CreateForTesting(IWindowCaptionTarget? target, bool dark)
        => new(target, dark)
        {
            Key = $"win-caption-buttons:test:{(dark ? 1 : 0)}"
        };

    public static void ClearGlyphCache() => GlyphCache.Clear();

    internal static ImageSource GetGlyphImage(CaptionGlyphKind kind, string fillColor)
        => GlyphCache.GetOrAdd((kind, fillColor), static key =>
        {
            var path = key.Kind switch
            {
                CaptionGlyphKind.Minimize => MinimizeGeometry,
                CaptionGlyphKind.Maximize => MaximizeGeometry,
                CaptionGlyphKind.Restore => RestoreGeometry,
                CaptionGlyphKind.Close => CloseGeometry,
                _ => CloseGeometry
            };
            var svg =
                $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"15\" height=\"15\" viewBox=\"0 0 256 256\">" +
                $"<path d=\"{path}\" fill=\"{key.Fill}\"/></svg>";
            return ImageSource.FromSvg(SvgDocument.Parse(svg));
        });

    private static string BuildKey(global::AwAUI.UI.Window? window, bool dark)
        => $"win-caption-buttons:{(dark ? 1 : 0)}:{(window is null ? 0 : RuntimeHelpers.GetHashCode(window))}";
}

internal enum CaptionGlyphKind
{
    Minimize,
    Maximize,
    Restore,
    Close
}

[EditorBrowsable(EditorBrowsableState.Never)]
public enum CaptionButtonKind
{
    None,
    Minimize,
    Maximize,
    Close
}

[EditorBrowsable(EditorBrowsableState.Never)]
public interface IWindowCaptionTarget
{
    global::AwAUI.Platform.WindowState WindowState { get; }
    bool IsActive { get; }
    bool RequiresPolling { get; }
    void Minimize();
    void ToggleMaximize();
    void Close();
}

internal sealed class AwWindowCaptionTarget(global::AwAUI.UI.Window window) : IWindowCaptionTarget
{
    public global::AwAUI.Platform.WindowState WindowState => window.WindowState;
    public bool IsActive => window.IsActive;
    public bool RequiresPolling => true;
    public void Minimize() => window.Minimize();
    public void ToggleMaximize() => window.ToggleMaximize();
    public void Close() => window.Close();
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class WindowsCaptionButtonsView : ReactiveViewComponent, IDisposable
{
    private static readonly TimeSpan StatePollInterval = TimeSpan.FromMilliseconds(180);

    private IWindowCaptionTarget? _target;
    private readonly bool _dark;
    private CaptionButtonKind _hovered = CaptionButtonKind.None;
    private CaptionButtonKind _pressed = CaptionButtonKind.None;
    private bool _lastMaximized;
    private bool _lastActive = true;
    private DispatcherTimer? _stateWatcher;
    private bool _disposed;

    public WindowsCaptionButtonsView(IWindowCaptionTarget? target, bool dark)
    {
        _target = target;
        _dark = dark;
        SyncWindowState(invalidateOnChange: false);
    }

    public bool IsDisposed => _disposed;
    public CaptionButtonKind HoveredButton => _hovered;
    public CaptionButtonKind PressedButton => _pressed;

    protected override Node Build()
    {
        EnsureStateWatcher();
        return RenderTree();
    }

    public Div RenderTree()
    {
        if (!_disposed)
            SyncWindowState(invalidateOnChange: false);

        var isMaximized = _lastMaximized;
        var isActive = _lastActive;

        var container = new Div
        {
            Class = "win-caption-controls",
            Style = "display:flex;flex-direction:row;align-items:center;gap:12px;margin:0 11px 0 6px;flex-shrink:0;position:relative;z-index:2;",
            OnPointerDown = e => e.StopPropagation(),
            OnPointerLeave = _ => ClearPointerStates()
        };
        container.Attributes["name"] = WindowsCaptionButtons.ControlsName;

        container.Children.Add(BuildButton(
            CaptionButtonKind.Minimize,
            WindowsCaptionButtons.MinimizeButtonName,
            WindowsCaptionButtons.MinimizeTooltip,
            CaptionGlyphKind.Minimize,
            WindowsCaptionButtons.MinimizeGlyphName,
            isClose: false,
            isMaximized: false,
            isActive: isActive,
            onInvoke: InvokeMinimize));

        container.Children.Add(BuildButton(
            CaptionButtonKind.Maximize,
            WindowsCaptionButtons.MaximizeButtonName,
            isMaximized ? WindowsCaptionButtons.RestoreTooltip : WindowsCaptionButtons.MaximizeTooltip,
            isMaximized ? CaptionGlyphKind.Restore : CaptionGlyphKind.Maximize,
            isMaximized ? WindowsCaptionButtons.RestoreGlyphName : WindowsCaptionButtons.MaximizeGlyphName,
            isClose: false,
            isMaximized: isMaximized,
            isActive: isActive,
            onInvoke: InvokeToggleMaximize));

        container.Children.Add(BuildButton(
            CaptionButtonKind.Close,
            WindowsCaptionButtons.CloseButtonName,
            WindowsCaptionButtons.CloseTooltip,
            CaptionGlyphKind.Close,
            WindowsCaptionButtons.CloseGlyphName,
            isClose: true,
            isMaximized: false,
            isActive: isActive,
            onInvoke: InvokeClose));

        return container;
    }

    private Div BuildButton(
        CaptionButtonKind kind,
        string name,
        string tooltip,
        CaptionGlyphKind glyphKind,
        string glyphName,
        bool isClose,
        bool isMaximized,
        bool isActive,
        Action onInvoke)
    {
        var isHovered = _hovered == kind;
        var isPressed = _pressed == kind;
        var (background, foreground) = ResolveColors(isClose, isHovered, isPressed);
        var opacity = !isActive && !isHovered ? "0.6" : "1";

        var classes = isClose ? "win-caption-btn win-caption-close" : "win-caption-btn";
        if (kind == CaptionButtonKind.Maximize && isMaximized)
            classes += " is-maximized";
        if (isHovered)
            classes += " is-hovered";
        if (isPressed)
            classes += " is-pressed";
        if (!isActive)
            classes += " is-inactive";

        var button = new Div
        {
            Class = classes,
            Style =
                $"width:32px;min-width:32px;height:32px;min-height:32px;padding:0;border:none;border-radius:5px;" +
                $"background:{background};color:{foreground};opacity:{opacity};cursor:default;" +
                $"display:flex;align-items:center;justify-content:center;flex-shrink:0;box-sizing:border-box;",
            OnPointerEnter = _ => SetHovered(kind),
            OnPointerLeave = _ => ClearButtonPointerState(kind),
            OnPointerDown = e =>
            {
                e.StopPropagation();
                if (e.Button == PointerButtons.Left)
                    SetPressed(kind);
            },
            OnPointerUp = e =>
            {
                e.StopPropagation();
                ClearPressed(kind);
            },
            OnClick = e =>
            {
                e.StopPropagation();
                ClearPressed(kind);
                onInvoke();
            }
        };
        button.Attributes["name"] = name;
        button.Attributes["title"] = tooltip;
        button.Attributes["aria-label"] = tooltip;

        var glyphClasses = kind == CaptionButtonKind.Maximize
            ? (isMaximized ? "win-caption-glyph win-maximize-symbol is-restore" : "win-caption-glyph win-maximize-symbol")
            : "win-caption-glyph";

        var glyph = new Image
        {
            Class = glyphClasses,
            Source = WindowsCaptionButtons.GetGlyphImage(glyphKind, foreground),
            Width = 15,
            Height = 15,
            Style = "width:15px;height:15px;pointer-events:none;"
        };
        glyph.Attributes["name"] = glyphName;
        button.Children.Add(glyph);

        return button;
    }

    private (string Background, string Foreground) ResolveColors(bool isClose, bool isHovered, bool isPressed)
    {
        if (isClose)
        {
            if (isPressed)
                return (WindowsCaptionButtons.ClosePressedBg, WindowsCaptionButtons.CloseActiveGlyph);
            if (isHovered)
                return (_dark ? WindowsCaptionButtons.DarkCloseHoverBg : WindowsCaptionButtons.LightCloseHoverBg,
                    WindowsCaptionButtons.CloseActiveGlyph);
            return ("transparent", _dark ? WindowsCaptionButtons.DarkGlyphDefault : WindowsCaptionButtons.LightGlyphDefault);
        }

        if (isPressed)
            return (_dark ? WindowsCaptionButtons.DarkPressedBg : WindowsCaptionButtons.LightPressedBg,
                _dark ? WindowsCaptionButtons.DarkGlyphActive : WindowsCaptionButtons.LightGlyphActive);
        if (isHovered)
            return (_dark ? WindowsCaptionButtons.DarkHoverBg : WindowsCaptionButtons.LightHoverBg,
                _dark ? WindowsCaptionButtons.DarkGlyphActive : WindowsCaptionButtons.LightGlyphActive);

        return ("transparent", _dark ? WindowsCaptionButtons.DarkGlyphDefault : WindowsCaptionButtons.LightGlyphDefault);
    }

    private void InvokeMinimize()
    {
        if (_disposed || _target is null)
            return;

        ClearPointerStates();
        try
        {
            _target.Minimize();
        }
        catch
        {
            // Ignore platform teardown races.
        }
    }

    private void InvokeToggleMaximize()
    {
        if (_disposed || _target is null)
            return;

        try
        {
            _target.ToggleMaximize();
        }
        catch
        {
            return;
        }

        SyncWindowState(invalidateOnChange: true);

        if (IsMounted)
        {
            try
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || !IsMounted)
                        return;
                    SyncWindowState(invalidateOnChange: true);
                });
            }
            catch
            {
                // Ignore during shutdown or headless test runs.
            }
        }
    }

    private void InvokeClose()
    {
        if (_disposed || _target is null)
            return;

        ClearPointerStates();
        try
        {
            _target.Close();
        }
        catch
        {
            // Ignore platform teardown races.
        }
    }

    private void SetHovered(CaptionButtonKind kind)
    {
        if (_disposed || _hovered == kind)
            return;

        _hovered = kind;
        RequestRedraw();
    }

    private void SetPressed(CaptionButtonKind kind)
    {
        if (_disposed || _pressed == kind)
            return;

        _pressed = kind;
        RequestRedraw();
    }

    private void ClearPressed(CaptionButtonKind kind)
    {
        if (_pressed != kind)
            return;

        _pressed = CaptionButtonKind.None;
        RequestRedraw();
    }

    private void ClearButtonPointerState(CaptionButtonKind kind)
    {
        var changed = false;
        if (_hovered == kind)
        {
            _hovered = CaptionButtonKind.None;
            changed = true;
        }
        if (_pressed == kind)
        {
            _pressed = CaptionButtonKind.None;
            changed = true;
        }
        if (changed)
            RequestRedraw();
    }

    private void ClearPointerStates()
    {
        if (_hovered == CaptionButtonKind.None && _pressed == CaptionButtonKind.None)
            return;

        _hovered = CaptionButtonKind.None;
        _pressed = CaptionButtonKind.None;
        RequestRedraw();
    }

    private void SyncWindowState(bool invalidateOnChange)
    {
        if (_disposed || _target is null)
            return;

        bool maximized;
        bool active;
        try
        {
            maximized = _target.WindowState == global::AwAUI.Platform.WindowState.Maximized;
            active = _target.IsActive;
        }
        catch
        {
            Cleanup();
            return;
        }

        if (maximized == _lastMaximized && active == _lastActive)
            return;

        _lastMaximized = maximized;
        _lastActive = active;
        if (invalidateOnChange)
            RequestRedraw();
    }

    private void EnsureStateWatcher()
    {
        if (_disposed || !IsMounted || _stateWatcher is not null || _target is not { RequiresPolling: true })
            return;

        try
        {
            var timer = new DispatcherTimer { Interval = StatePollInterval };
            timer.Tick += OnStateWatcherTick;
            timer.Start();
            _stateWatcher = timer;
        }
        catch
        {
            // Ignore when no Avalonia dispatcher is initialized.
        }
    }

    private void OnStateWatcherTick(object? sender, EventArgs e)
    {
        if (_disposed || !IsMounted || _target is null)
        {
            Cleanup();
            return;
        }

        SyncWindowState(invalidateOnChange: true);
    }

    private void StopStateWatcher()
    {
        if (_stateWatcher is null)
            return;

        var timer = _stateWatcher;
        _stateWatcher = null;
        try
        {
            timer.Tick -= OnStateWatcherTick;
            timer.Stop();
        }
        catch
        {
            // Ignore teardown errors.
        }
    }

    private void RequestRedraw()
    {
        if (!_disposed && IsMounted)
            Invalidate();
    }

    public void Cleanup()
    {
        if (_disposed)
            return;

        _disposed = true;
        StopStateWatcher();
        _hovered = CaptionButtonKind.None;
        _pressed = CaptionButtonKind.None;
        _target = null;
    }

    void IDisposable.Dispose() => Cleanup();
}
