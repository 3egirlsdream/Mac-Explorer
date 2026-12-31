using System;
using System.Diagnostics;
using System.Threading;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Unified scrollbar design tokens shared across all AwAUI self-drawn surfaces,
/// overlay scroll areas, global CSS scrollbars, and native document previews.
/// Idle state is slim and low-contrast; hover and active-drag smoothly expand
/// in width and contrast with continuous exponential damping.
/// </summary>
public static class AppScrollBarTheme
{
    public const float IdleThickness = 4f;
    public const float HoverThickness = 8f;
    public const float PressedThickness = 9f;
    public const float EdgeMargin = 2f;
    public const float TrackPadding = 4f;
    public const float MinThumbLength = 28f;
    public const float HitZoneThickness = 14f;

    // Light palette: faint & unobtrusive when idle -> crisp on hover -> prominent when dragging
    public static readonly Color LightIdle = Color.FromRgba(110, 118, 130, 74);      // ~0.29 alpha
    public static readonly Color LightHover = Color.FromRgba(74, 82, 94, 168);      // ~0.66 alpha
    public static readonly Color LightPressed = Color.FromRgba(48, 56, 68, 216);    // ~0.85 alpha

    // Dark palette: faint & unobtrusive when idle -> crisp on hover -> prominent when dragging
    public static readonly Color DarkIdle = Color.FromRgba(184, 192, 204, 64);      // ~0.25 alpha
    public static readonly Color DarkHover = Color.FromRgba(198, 206, 218, 154);    // ~0.60 alpha
    public static readonly Color DarkPressed = Color.FromRgba(222, 228, 238, 208);  // ~0.82 alpha

    public const uint LightIdleArgb = 0x4A6E7682u;
    public const uint LightHoverArgb = 0xA84A525Eu;
    public const uint LightPressedArgb = 0xD8303844u;
    public const uint DarkIdleArgb = 0x40B8C0CCu;
    public const uint DarkHoverArgb = 0x9AC6CEDAu;
    public const uint DarkPressedArgb = 0xD0DEE4EEu;

    public const string LightIdleCss = "rgba(110, 118, 130, 0.29)";
    public const string LightHoverCss = "rgba(74, 82, 94, 0.66)";
    public const string LightPressedCss = "rgba(48, 56, 68, 0.85)";
    public const string DarkIdleCss = "rgba(184, 192, 204, 0.25)";
    public const string DarkHoverCss = "rgba(198, 206, 218, 0.60)";
    public const string DarkPressedCss = "rgba(222, 228, 238, 0.82)";

    public static float ResolveThickness(float hoverT, float pressT)
    {
        var baseW = Lerp(IdleThickness, HoverThickness, Math.Clamp(hoverT, 0f, 1f));
        return Lerp(baseW, PressedThickness, Math.Clamp(pressT, 0f, 1f));
    }

    public static Color ResolveColor(bool dark, float hoverT, float pressT)
    {
        var idle = dark ? DarkIdle : LightIdle;
        var hover = dark ? DarkHover : LightHover;
        var pressed = dark ? DarkPressed : LightPressed;
        var mid = Color.Lerp(idle, hover, Math.Clamp(hoverT, 0f, 1f));
        return Color.Lerp(mid, pressed, Math.Clamp(pressT, 0f, 1f));
    }

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;
}

public readonly record struct AppScrollBarMetrics(
    bool IsVisible,
    float TrackStart,
    float TrackLength,
    float ThumbStart,
    float ThumbLength,
    float MaxScroll,
    Rect HitRect);

/// <summary>
/// Stateful interactive &amp; smoothly animated scrollbar controller for both self-drawn
/// <see cref="DrawingSurface"/> controls (<see cref="FastFileListView"/>, <see cref="MillerColumnsView"/>)
/// and <see cref="AppScrollArea"/> overlay strips.
/// </summary>
public sealed class AppScrollBarController : IDisposable
{
    private const float DampingTauSeconds = 0.052f; // ~160ms silky C1 exponential ease
    private const int FrameIntervalMs = 16;
    private const float SettleEpsilon = 0.004f;

    private readonly bool _horizontal;
    private readonly Action _requestRepaint;
    private readonly object _timerLock = new();

    private Timer? _animTimer;
    private long _lastTickTimestamp;
    private bool _disposed;

    private bool _isHovered;
    private bool _isDragging;
    private long _dragPointerId = -1;
    private float _dragGrabOffset;

    private float _hoverT;
    private float _pressT;

    public AppScrollBarController(Action requestRepaint, bool horizontal = false)
    {
        _requestRepaint = requestRepaint ?? throw new ArgumentNullException(nameof(requestRepaint));
        _horizontal = horizontal;
    }

    public bool IsHovered => _isHovered;
    public bool IsDragging => _isDragging;
    public float HoverProgress => _hoverT;
    public float PressProgress => _pressT;
    public float CurrentThickness => AppScrollBarTheme.ResolveThickness(_hoverT, _pressT);

    public AppScrollBarMetrics ComputeMetrics(
        float viewWidth,
        float viewHeight,
        float trackLeadInset,
        float crossTrailingInset,
        float scrollOffset,
        float contentLength)
    {
        var viewportLength = _horizontal ? viewWidth : viewHeight;
        var maxScroll = MathF.Max(0f, contentLength - viewportLength);
        if (maxScroll <= 1f || contentLength <= 0f || viewportLength <= 0f)
            return default;

        var startPad = trackLeadInset + AppScrollBarTheme.TrackPadding;
        var endPad = AppScrollBarTheme.TrackPadding;
        var trackLength = MathF.Max(1f, viewportLength - startPad - endPad);
        var ratio = Math.Clamp(viewportLength / contentLength, 0f, 1f);
        var thumbLength = Math.Min(trackLength, MathF.Max(AppScrollBarTheme.MinThumbLength, trackLength * ratio));
        var travel = MathF.Max(0f, trackLength - thumbLength);
        var progress = Math.Clamp(scrollOffset / maxScroll, 0f, 1f);
        var thumbStart = startPad + travel * progress;

        Rect hitRect;
        if (_horizontal)
        {
            var hitTop = MathF.Max(0f, viewHeight - crossTrailingInset - AppScrollBarTheme.HitZoneThickness);
            hitRect = new Rect(startPad, hitTop, trackLength, AppScrollBarTheme.HitZoneThickness);
        }
        else
        {
            var hitLeft = MathF.Max(0f, viewWidth - crossTrailingInset - AppScrollBarTheme.HitZoneThickness);
            hitRect = new Rect(hitLeft, startPad, AppScrollBarTheme.HitZoneThickness, trackLength);
        }

        return new AppScrollBarMetrics(true, startPad, trackLength, thumbStart, thumbLength, maxScroll, hitRect);
    }

    public bool IsPointInTrack(
        Point local,
        float viewWidth,
        float viewHeight,
        float trackLeadInset,
        float crossTrailingInset,
        float scrollOffset,
        float contentLength)
    {
        var m = ComputeMetrics(viewWidth, viewHeight, trackLeadInset, crossTrailingInset, scrollOffset, contentLength);
        return m.IsVisible && m.HitRect.Contains(local);
    }

    public bool HandlePointerDown(
        PointerEvent e,
        Point local,
        float viewWidth,
        float viewHeight,
        float trackLeadInset,
        float crossTrailingInset,
        float scrollOffset,
        float contentLength,
        Action<float> setScrollOffset)
    {
        if (e.Button != PointerButtons.Left) return false;
        var m = ComputeMetrics(viewWidth, viewHeight, trackLeadInset, crossTrailingInset, scrollOffset, contentLength);
        if (!m.IsVisible || !m.HitRect.Contains(local))
            return false;

        var pointerCoord = _horizontal ? local.X : local.Y;
        var onThumb = pointerCoord >= m.ThumbStart && pointerCoord <= m.ThumbStart + m.ThumbLength;
        if (onThumb)
        {
            _dragGrabOffset = pointerCoord - m.ThumbStart;
        }
        else
        {
            _dragGrabOffset = m.ThumbLength * 0.5f;
            var travel = MathF.Max(1f, m.TrackLength - m.ThumbLength);
            var targetThumbStart = Math.Clamp(pointerCoord - _dragGrabOffset - m.TrackStart, 0f, travel);
            var next = (targetThumbStart / travel) * m.MaxScroll;
            setScrollOffset(Math.Clamp(next, 0f, m.MaxScroll));
        }

        _isDragging = true;
        _isHovered = true;
        _dragPointerId = e.PointerId;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
        e.StopPropagation();
        EnsureAnimating();
        _requestRepaint();
        return true;
    }

    public bool HandlePointerMove(
        PointerEvent e,
        Point local,
        float viewWidth,
        float viewHeight,
        float trackLeadInset,
        float crossTrailingInset,
        float scrollOffset,
        float contentLength,
        Action<float> setScrollOffset)
    {
        var m = ComputeMetrics(viewWidth, viewHeight, trackLeadInset, crossTrailingInset, scrollOffset, contentLength);
        if (_isDragging && e.PointerId == _dragPointerId)
        {
            if (m.IsVisible)
            {
                var pointerCoord = _horizontal ? local.X : local.Y;
                var travel = MathF.Max(1f, m.TrackLength - m.ThumbLength);
                var targetThumbStart = Math.Clamp(pointerCoord - _dragGrabOffset - m.TrackStart, 0f, travel);
                var next = (targetThumbStart / travel) * m.MaxScroll;
                setScrollOffset(Math.Clamp(next, 0f, m.MaxScroll));
            }
            e.StopPropagation();
            return true;
        }

        var hoveredNow = m.IsVisible && m.HitRect.Contains(local);
        if (hoveredNow != _isHovered)
        {
            _isHovered = hoveredNow;
            EnsureAnimating();
            _requestRepaint();
        }
        return hoveredNow;
    }

    public bool HandlePointerUp(
        PointerEvent e,
        Point local,
        float viewWidth,
        float viewHeight,
        float trackLeadInset,
        float crossTrailingInset,
        float scrollOffset,
        float contentLength)
    {
        if (!_isDragging || e.PointerId != _dragPointerId)
            return false;

        if (e.CurrentTarget != null && e.CurrentTarget.HasPointerCapture(e.PointerId))
            e.CurrentTarget.ReleasePointerCapture(e.PointerId);

        _isDragging = false;
        _dragPointerId = -1;
        var m = ComputeMetrics(viewWidth, viewHeight, trackLeadInset, crossTrailingInset, scrollOffset, contentLength);
        _isHovered = m.IsVisible && m.HitRect.Contains(local);
        e.StopPropagation();
        EnsureAnimating();
        _requestRepaint();
        return true;
    }

    public bool HandlePointerCancel(PointerEvent e)
    {
        if (!_isDragging || e.PointerId != _dragPointerId)
            return false;

        if (e.CurrentTarget != null && e.CurrentTarget.HasPointerCapture(e.PointerId))
            e.CurrentTarget.ReleasePointerCapture(e.PointerId);

        _isDragging = false;
        _dragPointerId = -1;
        _isHovered = false;
        EnsureAnimating();
        _requestRepaint();
        return true;
    }

    public void HandlePointerLeave()
    {
        if (_isDragging || !_isHovered) return;
        _isHovered = false;
        EnsureAnimating();
        _requestRepaint();
    }

    public void Paint(
        DrawingContext dc,
        float viewWidth,
        float viewHeight,
        float trackLeadInset,
        float crossTrailingInset,
        float scrollOffset,
        float contentLength,
        bool dark)
    {
        var m = ComputeMetrics(viewWidth, viewHeight, trackLeadInset, crossTrailingInset, scrollOffset, contentLength);
        if (!m.IsVisible) return;

        var thickness = AppScrollBarTheme.ResolveThickness(_hoverT, _pressT);
        var radius = thickness * 0.5f;
        var color = AppScrollBarTheme.ResolveColor(dark, _hoverT, _pressT);

        Rect thumbRect;
        if (_horizontal)
        {
            var y = viewHeight - crossTrailingInset - AppScrollBarTheme.EdgeMargin - thickness;
            thumbRect = new Rect(m.ThumbStart, y, m.ThumbLength, thickness);
        }
        else
        {
            var x = viewWidth - crossTrailingInset - AppScrollBarTheme.EdgeMargin - thickness;
            thumbRect = new Rect(x, m.ThumbStart, thickness, m.ThumbLength);
        }

        var rr = new RoundRect(thumbRect, radius);
        dc.FillRoundRect(in rr, color);
    }

    /// <summary>Advances animation deterministically by <paramref name="deltaSeconds"/> (also used by unit tests).</summary>
    public bool StepAnimation(float deltaSeconds)
    {
        var targetHover = (_isHovered || _isDragging) ? 1f : 0f;
        var targetPress = _isDragging ? 1f : 0f;

        if (MotionHelpers.PrefersReducedMotion || deltaSeconds <= 0f)
        {
            var changed = MathF.Abs(_hoverT - targetHover) > 0.0001f || MathF.Abs(_pressT - targetPress) > 0.0001f;
            _hoverT = targetHover;
            _pressT = targetPress;
            return changed;
        }

        var alpha = 1f - MathF.Exp(-Math.Min(deltaSeconds, 0.1f) / DampingTauSeconds);
        _hoverT += (targetHover - _hoverT) * alpha;
        _pressT += (targetPress - _pressT) * alpha;

        if (MathF.Abs(_hoverT - targetHover) < SettleEpsilon) _hoverT = targetHover;
        if (MathF.Abs(_pressT - targetPress) < SettleEpsilon) _pressT = targetPress;

        return _hoverT != targetHover || _pressT != targetPress;
    }

    private void EnsureAnimating()
    {
        var targetHover = (_isHovered || _isDragging) ? 1f : 0f;
        var targetPress = _isDragging ? 1f : 0f;

        if (MotionHelpers.PrefersReducedMotion)
        {
            _hoverT = targetHover;
            _pressT = targetPress;
            StopTimer();
            return;
        }

        if (MathF.Abs(_hoverT - targetHover) < SettleEpsilon && MathF.Abs(_pressT - targetPress) < SettleEpsilon)
        {
            _hoverT = targetHover;
            _pressT = targetPress;
            StopTimer();
            return;
        }

        lock (_timerLock)
        {
            if (_disposed || _animTimer != null) return;
            _lastTickTimestamp = Stopwatch.GetTimestamp();
            _animTimer = new Timer(_ => OnTimerTick(), null, FrameIntervalMs, FrameIntervalMs);
        }
    }

    private void OnTimerTick()
    {
        if (_disposed) return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var now = Stopwatch.GetTimestamp();
            var dt = (float)Stopwatch.GetElapsedTime(_lastTickTimestamp, now).TotalSeconds;
            _lastTickTimestamp = now;
            var keepGoing = StepAnimation(Math.Clamp(dt, 0.004f, 0.05f));
            _requestRepaint();
            if (!keepGoing) StopTimer();
        });
    }

    private void StopTimer()
    {
        lock (_timerLock)
        {
            _animTimer?.Dispose();
            _animTimer = null;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        StopTimer();
    }
}

/// <summary>
/// Wraps any scrollable <see cref="Div"/> in a plain host <see cref="Div"/> (preserving direct DOM
/// child traversal and native AwAUI wheel/trackpad scrolling) paired with a stateful
/// <see cref="AppScrollBarOverlay"/> sibling that renders the unified smoothly animated scrollbar
/// (4px faint idle -> 8px vivid hover -> 9px prominent drag) while hiding rigid built-in thumbs.
/// </summary>
public static class AppScrollArea
{
    public static Div Wrap(
        Div scrollDiv,
        string? hostStyle = null,
        string? hostClass = null,
        bool vertical = true,
        bool horizontal = false,
        ScrollController? controller = null,
        string? key = null)
    {
        var targetRef = scrollDiv.Ref ?? new Ref<Element>();
        scrollDiv.Ref = targetRef;
        if (controller != null)
        {
            controller.ScrollbarWidth = ScrollbarWidth.None;
            scrollDiv.ScrollController = controller;
        }

        var existingClass = scrollDiv.Class.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(existingClass))
            scrollDiv.Class = "app-scroll-inner";
        else if (!existingClass.Contains("app-scroll-inner", StringComparison.Ordinal))
            scrollDiv.Class = existingClass + " app-scroll-inner";

        var existingStyle = scrollDiv.Style.Text ?? string.Empty;
        if (!existingStyle.Contains("scrollbar-width", StringComparison.OrdinalIgnoreCase))
            scrollDiv.Style = existingStyle.Length == 0
                ? "scrollbar-width:none;"
                : (existingStyle.EndsWith(';') ? existingStyle + "scrollbar-width:none;" : existingStyle + ";scrollbar-width:none;");

        var host = new Div
        {
            Style = string.IsNullOrWhiteSpace(hostStyle)
                ? "position:relative;flex:1;min-height:0;min-width:0;display:flex;flex-direction:column;overflow:hidden;"
                : (hostStyle.Contains("position:", StringComparison.OrdinalIgnoreCase)
                    ? hostStyle
                    : "position:relative;" + hostStyle)
        };
        if (!string.IsNullOrWhiteSpace(hostClass))
            host.Class = hostClass;
        if (!string.IsNullOrEmpty(key))
            host.Key = key;

        host.Children.Add(scrollDiv);

        if (vertical)
        {
            host.Children.Add(new AppScrollBarOverlay
            {
                Key = string.IsNullOrEmpty(key) ? "app-sb-v" : $"{key}:v",
                TargetRef = targetRef,
                ExternalController = controller,
                Horizontal = false
            });
        }
        if (horizontal)
        {
            host.Children.Add(new AppScrollBarOverlay
            {
                Key = string.IsNullOrEmpty(key) ? "app-sb-h" : $"{key}:h",
                TargetRef = targetRef,
                ExternalController = controller,
                Horizontal = true
            });
        }

        return host;
    }
}

/// <summary>
/// Stateful 14px edge overlay component that tracks a sibling scrollable <see cref="Element"/>'s
/// <see cref="ScrollController"/> and renders/drives <see cref="AppScrollBarController"/>.
/// </summary>
public sealed class AppScrollBarOverlay : Component
{
    public Ref<Element>? TargetRef { get; set; }
    public ScrollController? ExternalController { get; set; }
    public bool Horizontal { get; set; }

    private AppScrollBarController? _bar;
    private ScrollController? _boundController;
    private Action<ScrollEvent>? _scrolledHandler;
    private Action<bool>? _themeHandler;
    private readonly Ref<Element> _surfaceRef = new();
    private int _paintVersion;
    private bool _hasOverflow;
    private bool _overflowSyncQueued;
    private bool _disposed;

    private ScrollController? ResolveController()
    {
        var sc = ExternalController ?? TargetRef?.Current?.ScrollController;
        if (sc != null)
        {
            sc.ScrollbarWidth = ScrollbarWidth.None;
            if (!ReferenceEquals(_boundController, sc))
            {
                DetachController();
                _boundController = sc;
                _scrolledHandler = _ => RequestRepaint();
                sc.Scrolled += _scrolledHandler;
            }
        }
        return sc;
    }

    protected override bool CanAdoptProps(Component next) => next is AppScrollBarOverlay;

    protected override bool PropsEqual(Component next)
        => next is AppScrollBarOverlay o
           && ReferenceEquals(TargetRef, o.TargetRef)
           && ReferenceEquals(ExternalController, o.ExternalController)
           && Horizontal == o.Horizontal;

    protected override void AdoptProps(Component next)
    {
        if (next is not AppScrollBarOverlay o) return;
        TargetRef = o.TargetRef;
        ExternalController = o.ExternalController;
        Horizontal = o.Horizontal;
        ResolveController();
        RequestRepaint();
    }

    protected override void OnMount()
    {
        base.OnMount();
        _disposed = false;
        _themeHandler = _ => RequestRepaint();
        ThemeStylesheet.Changed += _themeHandler;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            ResolveController();
            RequestRepaint();
        });
    }

    protected override void OnUnmount()
    {
        _disposed = true;
        DetachController();
        if (_themeHandler != null)
        {
            ThemeStylesheet.Changed -= _themeHandler;
            _themeHandler = null;
        }
        _bar?.Dispose();
        _bar = null;
        base.OnUnmount();
    }

    private void DetachController()
    {
        if (_boundController != null && _scrolledHandler != null)
            _boundController.Scrolled -= _scrolledHandler;
        _boundController = null;
        _scrolledHandler = null;
    }

    private void RequestRepaint()
    {
        if (_disposed) return;
        _paintVersion++;
        if (_surfaceRef.Current is { } el)
            el.MarkDirty(ElementDirtyFlags.Paint);
        else if (IsMounted)
            Invalidate();
    }

    private void SyncOverflowState(bool hasOverflow)
    {
        if (hasOverflow == _hasOverflow) return;
        _hasOverflow = hasOverflow;
        if (_overflowSyncQueued || _disposed || !IsMounted) return;
        _overflowSyncQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _overflowSyncQueued = false;
            if (!_disposed && IsMounted) Invalidate();
        });
    }

    private static Point ToLocal(PointerEvent e)
    {
        if (e.CurrentTarget != null)
        {
            var r = e.CurrentTarget.GetBoundingClientRect();
            if (r.Width > 0 || r.Height > 0 || r.X != 0 || r.Y != 0)
                return new Point(e.Position.X - r.X, e.Position.Y - r.Y);
        }
        return e.Position;
    }

    protected override Node Build()
    {
        _bar ??= new AppScrollBarController(RequestRepaint, horizontal: Horizontal);
        var bar = _bar;
        var posStyle = Horizontal
            ? $"position:absolute;left:0;right:0;bottom:0;height:{AppScrollBarTheme.HitZoneThickness:0}px;z-index:8;pointer-events:{(_hasOverflow ? "auto" : "none")};"
            : $"position:absolute;top:0;right:0;bottom:0;width:{AppScrollBarTheme.HitZoneThickness:0}px;z-index:8;pointer-events:{(_hasOverflow ? "auto" : "none")};";

        return new DrawingSurface
        {
            Key = Horizontal ? "sb-h" : "sb-v",
            Ref = _surfaceRef,
            Style = posStyle,
            PaintVersion = _paintVersion,
            Draw = ctx =>
            {
                var sc = ResolveController();
                if (sc == null)
                {
                    SyncOverflowState(false);
                    return;
                }
                if (Horizontal)
                {
                    var vpW = (float)(sc.ViewportSize.Width > 0 ? sc.ViewportSize.Width : ctx.ContentBox.Width);
                    var maxX = (float)sc.MaxOffset.X;
                    var contentW = MathF.Max((float)sc.ContentSize.Width, vpW + maxX);
                    var hasOverflow = maxX > 1f || contentW > vpW + 1f;
                    SyncOverflowState(hasOverflow);
                    if (!hasOverflow) return;
                    bar.Paint(ctx.DrawingContext, ctx.ContentBox.Width, ctx.ContentBox.Height, 0f, 0f, (float)sc.OffsetX, contentW, ThemeStylesheet.IsDark);
                }
                else
                {
                    var vpH = (float)(sc.ViewportSize.Height > 0 ? sc.ViewportSize.Height : ctx.ContentBox.Height);
                    var maxY = (float)sc.MaxOffset.Y;
                    var contentH = MathF.Max((float)sc.ContentSize.Height, vpH + maxY);
                    var hasOverflow = maxY > 1f || contentH > vpH + 1f;
                    SyncOverflowState(hasOverflow);
                    if (!hasOverflow) return;
                    bar.Paint(ctx.DrawingContext, ctx.ContentBox.Width, ctx.ContentBox.Height, 0f, 0f, (float)sc.OffsetY, contentH, ThemeStylesheet.IsDark);
                }
            },
            OnPointerDown = e =>
            {
                var sc = ResolveController();
                if (sc == null) return;
                var r = e.CurrentTarget?.GetBoundingClientRect() ?? default;
                if (Horizontal)
                {
                    var vpW = (float)(sc.ViewportSize.Width > 0 ? sc.ViewportSize.Width : r.Width);
                    var contentW = MathF.Max((float)sc.ContentSize.Width, vpW + (float)sc.MaxOffset.X);
                    bar.HandlePointerDown(e, ToLocal(e), r.Width, r.Height, 0f, 0f, (float)sc.OffsetX, contentW, next => sc.JumpTo(next, sc.OffsetY));
                }
                else
                {
                    var vpH = (float)(sc.ViewportSize.Height > 0 ? sc.ViewportSize.Height : r.Height);
                    var contentH = MathF.Max((float)sc.ContentSize.Height, vpH + (float)sc.MaxOffset.Y);
                    bar.HandlePointerDown(e, ToLocal(e), r.Width, r.Height, 0f, 0f, (float)sc.OffsetY, contentH, next => sc.JumpTo(sc.OffsetX, next));
                }
            },
            OnPointerMove = e =>
            {
                var sc = ResolveController();
                if (sc == null) return;
                var r = e.CurrentTarget?.GetBoundingClientRect() ?? default;
                if (Horizontal)
                {
                    var vpW = (float)(sc.ViewportSize.Width > 0 ? sc.ViewportSize.Width : r.Width);
                    var contentW = MathF.Max((float)sc.ContentSize.Width, vpW + (float)sc.MaxOffset.X);
                    bar.HandlePointerMove(e, ToLocal(e), r.Width, r.Height, 0f, 0f, (float)sc.OffsetX, contentW, next => sc.JumpTo(next, sc.OffsetY));
                }
                else
                {
                    var vpH = (float)(sc.ViewportSize.Height > 0 ? sc.ViewportSize.Height : r.Height);
                    var contentH = MathF.Max((float)sc.ContentSize.Height, vpH + (float)sc.MaxOffset.Y);
                    bar.HandlePointerMove(e, ToLocal(e), r.Width, r.Height, 0f, 0f, (float)sc.OffsetY, contentH, next => sc.JumpTo(sc.OffsetX, next));
                }
            },
            OnPointerUp = e =>
            {
                var sc = ResolveController();
                if (sc == null) return;
                var r = e.CurrentTarget?.GetBoundingClientRect() ?? default;
                if (Horizontal)
                {
                    var vpW = (float)(sc.ViewportSize.Width > 0 ? sc.ViewportSize.Width : r.Width);
                    var contentW = MathF.Max((float)sc.ContentSize.Width, vpW + (float)sc.MaxOffset.X);
                    bar.HandlePointerUp(e, ToLocal(e), r.Width, r.Height, 0f, 0f, (float)sc.OffsetX, contentW);
                }
                else
                {
                    var vpH = (float)(sc.ViewportSize.Height > 0 ? sc.ViewportSize.Height : r.Height);
                    var contentH = MathF.Max((float)sc.ContentSize.Height, vpH + (float)sc.MaxOffset.Y);
                    bar.HandlePointerUp(e, ToLocal(e), r.Width, r.Height, 0f, 0f, (float)sc.OffsetY, contentH);
                }
            },
            OnPointerCancel = e => bar.HandlePointerCancel(e),
            OnPointerLeave = _ => bar.HandlePointerLeave(),
            OnWheel = e =>
            {
                var sc = ResolveController();
                if (sc == null) return;
                if (Horizontal)
                {
                    var d = Math.Abs(e.DeltaX) > 0.01f ? e.DeltaX : e.DeltaY;
                    if (Math.Abs(d) > 0.01f)
                        sc.JumpTo(Math.Clamp(sc.OffsetX + d, 0, Math.Max(0, sc.MaxOffset.X)), sc.OffsetY);
                }
                else if (Math.Abs(e.DeltaY) > 0.01f)
                {
                    sc.JumpTo(sc.OffsetX, Math.Clamp(sc.OffsetY + e.DeltaY, 0, Math.Max(0, sc.MaxOffset.Y)));
                }
            }
        };
    }
}
