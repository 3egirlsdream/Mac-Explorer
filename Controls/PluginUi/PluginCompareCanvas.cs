using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.Services;
using MacExplorer.Styles;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls.PluginUi;

public enum CompareCanvasMode { Curtain, Overlay, SideBySide, Diff, Blink }

/// <summary>
/// Composable native zoom + pan viewport for A2UI surfaces (<c>zoom_viewport</c>).
/// Mouse wheel zooms smoothly around cursor; drag pans when zoomed/offset; double-click resets view.
/// </summary>
public sealed class PluginZoomViewport : global::AwAUI.UI.Component
{
    private readonly Ref<Element> _rootRef = new();
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private double _minZoom = 0.2;
    private double _maxZoom = 16.0;
    private bool _panning;
    private Point _lastPointer;

    public event Action<double>? ZoomChanged;

    public double MinZoom
    {
        get => _minZoom;
        set => _minZoom = Math.Clamp(value, 0.05, 1.0);
    }

    public double MaxZoom
    {
        get => _maxZoom;
        set => _maxZoom = Math.Clamp(value, 1.0, 32.0);
    }

    public double Zoom => _zoom;

    private Node? _viewportChild;
    public Node? ViewportChild
    {
        get => _viewportChild;
        set
        {
            if (ReferenceEquals(_viewportChild, value)) return;
            _viewportChild = value;
            InvalidateOnUi();
        }
    }

    public PluginZoomViewport() : this(0.2, 16.0) { }

    public PluginZoomViewport(double minZoom, double maxZoom)
    {
        _minZoom = Math.Clamp(minZoom, 0.05, 1.0);
        _maxZoom = Math.Clamp(maxZoom, 1.0, 32.0);
    }

    public void SetZoom(double zoom, bool resetOffsetIfOne = false)
    {
        var clamped = Math.Clamp(zoom, _minZoom, _maxZoom);
        if (Math.Abs(clamped - _zoom) < 0.0005 && !(resetOffsetIfOne && Math.Abs(clamped - 1.0) < 0.001))
            return;

        if (resetOffsetIfOne && Math.Abs(clamped - 1.0) < 0.001)
        {
            _zoom = 1.0;
            _offsetX = 0;
            _offsetY = 0;
        }
        else
        {
            var r = _rootRef.Current?.GetBoundingClientRect() ?? default;
            var center = new Point(r.Width * 0.5f, r.Height * 0.5f);
            ZoomAround(center, clamped);
        }
        InvalidateOnUi();
    }

    public void ResetView()
    {
        _zoom = 1.0;
        _offsetX = 0;
        _offsetY = 0;
        InvalidateOnUi();
        ZoomChanged?.Invoke(_zoom);
    }

    protected override Node Build()
    {
        var cursor = _panning
            ? "grabbing"
            : (_zoom > 1.001 || Math.Abs(_offsetX) > 0.5 || Math.Abs(_offsetY) > 0.5 ? "grab" : "default");

        var root = new Div
        {
            Ref = _rootRef,
            Style = $"position:relative;width:100%;height:100%;overflow:hidden;background:transparent;cursor:{cursor};",
            OnWheel = HandleWheel,
            OnPointerDown = HandlePointerDown,
            OnPointerMove = HandlePointerMove,
            OnPointerUp = HandlePointerUp,
            OnPointerCancel = HandlePointerUp,
            OnDoubleClick = _ => ResetView()
        };

        var stage = new Div
        {
            Style = $"display:flex;flex-direction:column;min-width:0;min-height:0;width:100%;height:100%;transform-origin:0 0;transform:translate({_offsetX:0.##}px,{_offsetY:0.##}px) scale({_zoom:0.####});"
        };
        if (_viewportChild != null)
            stage.Children.Add(_viewportChild);
        root.Children.Add(stage);
        return root;
    }

    private void HandleWheel(WheelEvent e)
    {
        if (Math.Abs(e.DeltaY) < 0.001f) return;
        e.PreventDefault();
        e.StopPropagation();

        var r = e.CurrentTarget?.GetBoundingClientRect() ?? _rootRef.Current?.GetBoundingClientRect() ?? default;
        var viewportH = r.Height > 1f ? r.Height : 400f;
        var deltaPx = e.DeltaMode switch
        {
            WheelDeltaMode.Line => e.DeltaY * 40f,
            WheelDeltaMode.Page => e.DeltaY * viewportH * 0.85f,
            _ => e.DeltaY
        };
        if (Math.Abs(deltaPx) < 0.01f) return;

        // Scroll up (negative DeltaY in AwAUI/DOM) zooms in; scroll down zooms out.
        var step = Math.Min(3.0, Math.Abs(deltaPx) / 40.0);
        var factor = deltaPx < 0 ? Math.Pow(1.15, step) : 1.0 / Math.Pow(1.15, step);
        var next = Math.Clamp(_zoom * factor, _minZoom, _maxZoom);
        var localPos = PluginCurtainHandle.ToLocalPoint(e.CurrentTarget ?? _rootRef.Current, e.Position);
        ZoomAround(localPos, next);
        InvalidateOnUi();
        ZoomChanged?.Invoke(_zoom);
    }

    private void HandlePointerDown(PointerEvent e)
    {
        if (e.Button != PointerButtons.Left) return;
        if (e.ClickCount >= 2)
        {
            e.StopPropagation();
            ResetView();
            return;
        }
        if (_zoom > 1.001 || Math.Abs(_offsetX) > 0.5 || Math.Abs(_offsetY) > 0.5)
        {
            _panning = true;
            _lastPointer = PluginCurtainHandle.ToLocalPoint(e.CurrentTarget ?? _rootRef.Current, e.Position);
            e.CurrentTarget?.SetPointerCapture(e.PointerId);
            e.StopPropagation();
            InvalidateOnUi();
        }
    }

    private void HandlePointerMove(PointerEvent e)
    {
        if (!_panning) return;
        var pos = PluginCurtainHandle.ToLocalPoint(e.CurrentTarget ?? _rootRef.Current, e.Position);
        _offsetX += pos.X - _lastPointer.X;
        _offsetY += pos.Y - _lastPointer.Y;
        _lastPointer = pos;
        e.StopPropagation();
        InvalidateOnUi();
    }

    private void HandlePointerUp(PointerEvent e)
    {
        if (!_panning) return;
        _panning = false;
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        e.StopPropagation();
        InvalidateOnUi();
    }

    private void ZoomAround(Point focal, double nextZoom)
    {
        if (Math.Abs(_zoom) < 1e-6) _zoom = 1.0;
        var ratio = nextZoom / _zoom;
        _offsetX = focal.X - (focal.X - _offsetX) * ratio;
        _offsetY = focal.Y - (focal.Y - _offsetY) * ratio;
        _zoom = nextZoom;
        if (Math.Abs(_zoom - 1.0) < 0.01)
        {
            _zoom = 1.0;
            _offsetX = 0;
            _offsetY = 0;
        }
    }

    private void InvalidateOnUi()
    {
        if (Dispatcher.UIThread.CheckAccess()) Invalidate();
        else Dispatcher.UIThread.Post(Invalidate);
    }
}

/// <summary>
/// Zero-allocation interactive curtain / split-line overlay control (<c>compare_slider</c>).
/// Renders the hairline divider and frosted white pill grip using cached static colors and strokes,
/// updating split fraction [0..1] synchronously in the same compositor frame as the clipped image.
/// </summary>
public sealed class PluginCurtainHandle : global::AwAUI.UI.Component
{
    private static readonly Color LineHaloColor = Color.FromRgba(0, 0, 0, 46);
    private static readonly Color LineColor = Color.FromRgba(255, 255, 255, 245);
    private static readonly Color LineActiveColor = Color.FromRgba(0, 122, 255, 245);
    private static readonly Stroke LineHaloStroke = new(3.0f);
    private static readonly Stroke LineStroke = new(1.5f);
    private static readonly Stroke LineActiveStroke = new(1.75f);

    private static readonly Color PillShadowOuter = Color.FromRgba(0, 0, 0, 22);
    private static readonly Color PillShadowInner = Color.FromRgba(0, 0, 0, 38);
    private static readonly Color PillFill = Color.FromRgba(255, 255, 255, 245);
    private static readonly Color PillHoverFill = Color.FromRgb(255, 255, 255);
    private static readonly Color PillBorderColor = Color.FromRgba(0, 0, 0, 34);
    private static readonly Color PillActiveBorderColor = Color.FromRgba(0, 122, 255, 190);
    private static readonly Stroke PillBorderStroke = new(1.0f);
    private static readonly Stroke PillActiveBorderStroke = new(1.25f);
    private static readonly Color ChevronColor = Color.FromRgba(48, 48, 54, 215);
    private static readonly Color ChevronActiveColor = Color.FromRgba(0, 122, 255, 240);
    private static readonly Stroke ChevronStroke = new(1.45f, StrokeCap.Round);
    private static readonly Stroke ChevronActiveStroke = new(1.55f, StrokeCap.Round);

    private double _split = 0.5;
    private bool _vertical = true;
    private bool _dragging;
    private bool _hovering;
    private int _paintVersion;
    private float _lastWidth;
    private float _lastHeight;

    public event Action<double>? SplitChanged;

    public double Split
    {
        get => _split;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - _split) < 0.0001) return;
            _split = clamped;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public bool Vertical
    {
        get => _vertical;
        set
        {
            if (_vertical == value) return;
            _vertical = value;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    protected override Node Build()
    {
        var cursor = _vertical ? "ew-resize" : "ns-resize";
        return new DrawingSurface
        {
            Style = $"position:absolute;inset:0;width:100%;height:100%;cursor:{cursor};",
            ClipToBounds = false,
            PaintVersion = _paintVersion,
            Draw = ctx =>
            {
                _lastWidth = ctx.ContentBox.Width;
                _lastHeight = ctx.ContentBox.Height;
                PaintHandle(ctx.DrawingContext, ctx.ContentBox, _split, _vertical, _hovering, _dragging);
            },
            OnPointerEnter = _ =>
            {
                _hovering = true;
                _paintVersion++;
                InvalidateOnUi();
            },
            OnPointerLeave = _ =>
            {
                _hovering = false;
                _paintVersion++;
                InvalidateOnUi();
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left) return;
                _dragging = true;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                UpdateSplitFromEvent(e);
                _paintVersion++;
                InvalidateOnUi();
                e.StopPropagation();
            },
            OnPointerMove = e =>
            {
                if (!_dragging) return;
                UpdateSplitFromEvent(e);
                e.StopPropagation();
            },
            OnPointerUp = e =>
            {
                if (!_dragging) return;
                _dragging = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                _paintVersion++;
                InvalidateOnUi();
                e.StopPropagation();
            },
            OnPointerCancel = e =>
            {
                if (!_dragging) return;
                _dragging = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                _paintVersion++;
                InvalidateOnUi();
            }
        };
    }

    private void UpdateSplitFromEvent(PointerEvent e)
    {
        var rect = e.CurrentTarget?.GetBoundingClientRect() ?? default;
        var w = rect.Width > 1f ? rect.Width : _lastWidth;
        var h = rect.Height > 1f ? rect.Height : _lastHeight;
        var local = ToLocalPoint(e.CurrentTarget, e.Position);
        var next = _vertical
            ? (w > 1f ? local.X / w : 0.5)
            : (h > 1f ? local.Y / h : 0.5);
        next = Math.Clamp(next, 0.0, 1.0);
        if (Math.Abs(next - _split) < 0.0001) return;
        _split = next;
        _paintVersion++;
        InvalidateOnUi();
        SplitChanged?.Invoke(_split);
    }

    internal static Point ToLocalPoint(Element? target, Point windowPos)
    {
        if (target != null)
        {
            var r = target.GetBoundingClientRect();
            if (r.Width > 0f || r.Height > 0f || r.X != 0f || r.Y != 0f)
                return new Point(windowPos.X - r.X, windowPos.Y - r.Y);
        }
        return windowPos;
    }

    internal static void PaintHandle(
        DrawingContext dc,
        Rect box,
        double split,
        bool vertical,
        bool hovering,
        bool dragging)
    {
        if (box.Width <= 2f || box.Height <= 2f) return;

        var active = dragging;
        var mainColor = active ? LineActiveColor : LineColor;
        var mainStroke = active ? LineActiveStroke : LineStroke;
        var pillBg = hovering || active ? PillHoverFill : PillFill;
        var pillBorderColor = active ? PillActiveBorderColor : PillBorderColor;
        var pillBorderStroke = active ? PillActiveBorderStroke : PillBorderStroke;
        var arrowColor = active ? ChevronActiveColor : ChevronColor;
        var arrowStroke = active ? ChevronActiveStroke : ChevronStroke;

        if (vertical)
        {
            var x = MathF.Round(box.Width * (float)Math.Clamp(split, 0.0, 1.0)) + 0.5f;
            var cy = box.Height * 0.5f;
            const float pillW = 24f;
            const float pillH = 34f;
            var topEnd = MathF.Max(0f, cy - pillH * 0.5f - 1f);
            var botStart = MathF.Min(box.Height, cy + pillH * 0.5f + 1f);

            if (topEnd > 0f)
            {
                dc.DrawLine(new Point(x, 0f), new Point(x, topEnd), LineHaloColor, LineHaloStroke);
                dc.DrawLine(new Point(x, 0f), new Point(x, topEnd), mainColor, mainStroke);
            }
            if (botStart < box.Height)
            {
                dc.DrawLine(new Point(x, botStart), new Point(x, box.Height), LineHaloColor, LineHaloStroke);
                dc.DrawLine(new Point(x, botStart), new Point(x, box.Height), mainColor, mainStroke);
            }

            var pillRect = new Rect(x - pillW * 0.5f, cy - pillH * 0.5f, pillW, pillH);
            var outerRr = new RoundRect(new Rect(pillRect.X - 2.5f, pillRect.Y - 1.0f, pillRect.Width + 5.0f, pillRect.Height + 5.0f), 14.5f);
            var innerRr = new RoundRect(new Rect(pillRect.X - 1.0f, pillRect.Y, pillRect.Width + 2.0f, pillRect.Height + 2.0f), 13f);
            var bodyRr = new RoundRect(pillRect, 12f);

            dc.FillRoundRect(in outerRr, PillShadowOuter);
            dc.FillRoundRect(in innerRr, PillShadowInner);
            dc.FillRoundRect(in bodyRr, pillBg);
            dc.StrokeRoundRect(in bodyRr, pillBorderColor, pillBorderStroke);

            // Clean minimalist < > chevrons
            dc.DrawLine(new Point(x - 2.5f, cy - 3.5f), new Point(x - 6.0f, cy), arrowColor, arrowStroke);
            dc.DrawLine(new Point(x - 6.0f, cy), new Point(x - 2.5f, cy + 3.5f), arrowColor, arrowStroke);
            dc.DrawLine(new Point(x + 2.5f, cy - 3.5f), new Point(x + 6.0f, cy), arrowColor, arrowStroke);
            dc.DrawLine(new Point(x + 6.0f, cy), new Point(x + 2.5f, cy + 3.5f), arrowColor, arrowStroke);
        }
        else
        {
            var y = MathF.Round(box.Height * (float)Math.Clamp(split, 0.0, 1.0)) + 0.5f;
            var cx = box.Width * 0.5f;
            const float pillW = 34f;
            const float pillH = 24f;
            var leftEnd = MathF.Max(0f, cx - pillW * 0.5f - 1f);
            var rightStart = MathF.Min(box.Width, cx + pillW * 0.5f + 1f);

            if (leftEnd > 0f)
            {
                dc.DrawLine(new Point(0f, y), new Point(leftEnd, y), LineHaloColor, LineHaloStroke);
                dc.DrawLine(new Point(0f, y), new Point(leftEnd, y), mainColor, mainStroke);
            }
            if (rightStart < box.Width)
            {
                dc.DrawLine(new Point(rightStart, y), new Point(box.Width, y), LineHaloColor, LineHaloStroke);
                dc.DrawLine(new Point(rightStart, y), new Point(box.Width, y), mainColor, mainStroke);
            }

            var pillRect = new Rect(cx - pillW * 0.5f, y - pillH * 0.5f, pillW, pillH);
            var outerRr = new RoundRect(new Rect(pillRect.X - 2.5f, pillRect.Y - 1.0f, pillRect.Width + 5.0f, pillRect.Height + 5.0f), 14.5f);
            var innerRr = new RoundRect(new Rect(pillRect.X - 1.0f, pillRect.Y, pillRect.Width + 2.0f, pillRect.Height + 2.0f), 13f);
            var bodyRr = new RoundRect(pillRect, 12f);

            dc.FillRoundRect(in outerRr, PillShadowOuter);
            dc.FillRoundRect(in innerRr, PillShadowInner);
            dc.FillRoundRect(in bodyRr, pillBg);
            dc.StrokeRoundRect(in bodyRr, pillBorderColor, pillBorderStroke);

            // Clean minimalist ^ v chevrons
            dc.DrawLine(new Point(cx - 3.5f, y - 2.5f), new Point(cx, y - 6.0f), arrowColor, arrowStroke);
            dc.DrawLine(new Point(cx, y - 6.0f), new Point(cx + 3.5f, y - 2.5f), arrowColor, arrowStroke);
            dc.DrawLine(new Point(cx - 3.5f, y + 2.5f), new Point(cx, y + 6.0f), arrowColor, arrowStroke);
            dc.DrawLine(new Point(cx, y + 6.0f), new Point(cx + 3.5f, y + 2.5f), arrowColor, arrowStroke);
        }
    }

    private void InvalidateOnUi()
    {
        if (Dispatcher.UIThread.CheckAccess()) Invalidate();
        else Dispatcher.UIThread.Post(Invalidate);
    }
}

/// <summary>
/// High-performance direct-render image control (<c>image</c> catalog node).
/// Paints directly through <see cref="DrawingSurface"/> with cached tiled checkerboard,
/// aspect-ratio preserving stretch modes, corner radius clipping, and fractional horizontal/vertical
/// curtain clipping with <c>pointer-events:none</c> so overlay curtain handles receive input cleanly.
/// </summary>
public sealed class PluginVisualImage : global::AwAUI.UI.Component
{
    private const int CheckerTileSize = 240;
    private const int MaxDifferenceEdge = 2048;
    private static readonly SemaphoreSlim DifferenceComputeGate = new(1, 1);

    private static readonly Lazy<global::AwAUI.Graphics.Bitmap?> SubtleCheckerTile = new(() =>
        CreateCheckerTile(CheckerTileSize, 12, new SKColor(180, 180, 185, 40), new SKColor(90, 90, 96, 24)));

    private static readonly Lazy<global::AwAUI.Graphics.Bitmap?> OpaqueCheckerTile = new(() =>
        CreateCheckerTile(200, 10, new SKColor(235, 235, 238, 255), new SKColor(208, 208, 214, 255)));

    private global::AwAUI.Graphics.Bitmap? _source;
    private ImageSource? _imageSourceOverride;
    private string _stretch = "uniform";
    private double _clipLeft;
    private double _clipRight = 1.0;
    private double _clipTop;
    private double _clipBottom = 1.0;
    private double _cornerRadius;
    private bool _showCheckerboard;
    private double _opacity = 1.0;
    private double? _widthPx;
    private double? _heightPx;
    private int _paintVersion;

    public global::AwAUI.Graphics.Bitmap? Source
    {
        get => _source;
        set
        {
            if (ReferenceEquals(_source, value)) return;
            _source = value;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public ImageSource? ImageSourceOverride
    {
        get => _imageSourceOverride;
        set
        {
            if (ReferenceEquals(_imageSourceOverride, value)) return;
            _imageSourceOverride = value;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public string Stretch
    {
        get => _stretch;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "uniform" : value;
            if (string.Equals(_stretch, normalized, StringComparison.OrdinalIgnoreCase)) return;
            _stretch = normalized;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double ClipLeft
    {
        get => _clipLeft;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - _clipLeft) < 0.0001) return;
            _clipLeft = clamped;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double ClipRight
    {
        get => _clipRight;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - _clipRight) < 0.0001) return;
            _clipRight = clamped;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double ClipTop
    {
        get => _clipTop;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - _clipTop) < 0.0001) return;
            _clipTop = clamped;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double ClipBottom
    {
        get => _clipBottom;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - _clipBottom) < 0.0001) return;
            _clipBottom = clamped;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double CornerRadiusValue
    {
        get => _cornerRadius;
        set
        {
            var next = Math.Max(0.0, value);
            if (Math.Abs(_cornerRadius - next) < 0.1) return;
            _cornerRadius = next;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public bool ShowCheckerboard
    {
        get => _showCheckerboard;
        set
        {
            if (_showCheckerboard == value) return;
            _showCheckerboard = value;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double OpacityValue
    {
        get => _opacity;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(_opacity - clamped) < 0.001) return;
            _opacity = clamped;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double? WidthPx
    {
        get => _widthPx;
        set
        {
            if (_widthPx == value) return;
            _widthPx = value;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    public double? HeightPx
    {
        get => _heightPx;
        set
        {
            if (_heightPx == value) return;
            _heightPx = value;
            _paintVersion++;
            InvalidateOnUi();
        }
    }

    protected override Node Build()
    {
        var sizeStyle = BuildSizeStyle();

        // Fallback HTML-style Image element when only an ImageSource override is supplied
        if (_source == null && _imageSourceOverride != null)
        {
            var objectFit = _stretch.ToLowerInvariant() switch
            {
                "fill" => "fill",
                "uniformtofill" or "cover" => "cover",
                "none" => "none",
                _ => "contain"
            };
            var radiusCss = _cornerRadius > 0.1 ? $"border-radius:{_cornerRadius:0.#}px;" : "";
            var host = new Div
            {
                Style = $"position:relative;overflow:hidden;pointer-events:none;{sizeStyle}{radiusCss}"
            };

            if (_showCheckerboard)
            {
                host.Children.Add(new DrawingSurface
                {
                    Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;",
                    ClipToBounds = true,
                    PaintVersion = _paintVersion,
                    Draw = ctx => DrawTiledCheckerboard(ctx.DrawingContext, ctx.ContentBox, opaque: false)
                });
            }

            var hasClip = _clipLeft > 0.0001 || _clipRight < 0.9999 || _clipTop > 0.0001 || _clipBottom < 0.9999;
            var leftPct = _clipLeft * 100.0;
            var rightPct = (1.0 - Math.Max(_clipLeft, _clipRight)) * 100.0;
            var topPct = _clipTop * 100.0;
            var botPct = (1.0 - Math.Max(_clipTop, _clipBottom)) * 100.0;

            var img = new global::AwAUI.UI.Image
            {
                Source = _imageSourceOverride,
                Style = $"width:100%;height:100%;object-fit:{objectFit};opacity:{_opacity:0.###};pointer-events:none;"
            };

            if (hasClip)
            {
                var clipWrap = new Div
                {
                    Style = $"position:absolute;left:{leftPct:0.###}%;right:{rightPct:0.###}%;top:{topPct:0.###}%;bottom:{botPct:0.###}%;overflow:hidden;pointer-events:none;"
                };
                var visW = Math.Max(0.0001, Math.Max(_clipLeft, _clipRight) - _clipLeft);
                var visH = Math.Max(0.0001, Math.Max(_clipTop, _clipBottom) - _clipTop);
                var inner = new Div
                {
                    Style = $"position:absolute;left:{(-_clipLeft / visW * 100.0):0.###}%;top:{(-_clipTop / visH * 100.0):0.###}%;width:{(100.0 / visW):0.###}%;height:{(100.0 / visH):0.###}%;pointer-events:none;"
                };
                inner.Children.Add(img);
                clipWrap.Children.Add(inner);
                host.Children.Add(clipWrap);
            }
            else
            {
                host.Children.Add(img);
            }
            return host;
        }

        return new DrawingSurface
        {
            Style = $"{sizeStyle}pointer-events:none;",
            ClipToBounds = true,
            PaintVersion = _paintVersion,
            Draw = ctx => Paint(ctx.DrawingContext, ctx.ContentBox)
        };
    }

    private string BuildSizeStyle()
    {
        var w = _widthPx is > 0 ? $"width:{_widthPx.Value:0.#}px;" : "width:100%;min-width:0;";
        var h = _heightPx is > 0 ? $"height:{_heightPx.Value:0.#}px;" : "height:100%;min-height:0;flex:1;";
        return w + h;
    }

    private void Paint(DrawingContext dc, Rect bounds)
    {
        if (bounds.Width <= 0f || bounds.Height <= 0f) return;

        var hasClip = _clipLeft > 0.0001 || _clipRight < 0.9999 || _clipTop > 0.0001 || _clipBottom < 0.9999;
        var clipRect = hasClip
            ? new Rect(
                bounds.Width * (float)_clipLeft,
                bounds.Height * (float)_clipTop,
                MathF.Max(0f, bounds.Width * (float)(Math.Max(_clipLeft, _clipRight) - _clipLeft)),
                MathF.Max(0f, bounds.Height * (float)(Math.Max(_clipTop, _clipBottom) - _clipTop)))
            : bounds;
        if (hasClip && (clipRect.Width <= 0.01f || clipRect.Height <= 0.01f)) return;

        dc.Save();
        if (hasClip)
            dc.ClipRect(clipRect, true);
        if (_cornerRadius > 0.1)
        {
            var rr = new RoundRect(bounds, (float)_cornerRadius);
            dc.ClipRoundRect(in rr, true);
        }

        if (_showCheckerboard)
            DrawTiledCheckerboard(dc, bounds, opaque: false);

        if (_source != null && _source.Width > 0 && _source.Height > 0 && _opacity > 0.001)
        {
            var dest = ComputeDestRect(bounds, _source.Width, _source.Height, _stretch);
            dc.DrawImage(_source, dest, ImageSampling.Linear, (float)_opacity);
        }

        dc.Restore();
    }

    internal static Rect ComputeDestRect(Rect viewport, float srcW, float srcH, string? stretch)
    {
        if (srcW <= 0f || srcH <= 0f) return viewport;
        var mode = string.IsNullOrWhiteSpace(stretch) ? "uniform" : stretch.ToLowerInvariant();
        return mode switch
        {
            "fill" => viewport,
            "none" => new Rect(
                viewport.X + (viewport.Width - srcW) * 0.5f,
                viewport.Y + (viewport.Height - srcH) * 0.5f,
                srcW,
                srcH),
            "uniformtofill" or "cover" => FitScaled(viewport, srcW, srcH, MathF.Max(viewport.Width / srcW, viewport.Height / srcH)),
            _ => FitScaled(viewport, srcW, srcH, MathF.Min(viewport.Width / srcW, viewport.Height / srcH))
        };
    }

    private static Rect FitScaled(Rect viewport, float srcW, float srcH, float scale)
    {
        var w = srcW * scale;
        var h = srcH * scale;
        return new Rect(
            viewport.X + (viewport.Width - w) * 0.5f,
            viewport.Y + (viewport.Height - h) * 0.5f,
            w,
            h);
    }

    internal static void DrawTiledCheckerboard(DrawingContext dc, Rect target, bool opaque)
    {
        if (target.Width <= 0f || target.Height <= 0f) return;
        var tile = opaque ? OpaqueCheckerTile.Value : SubtleCheckerTile.Value;
        if (tile == null || tile.Width <= 0 || tile.Height <= 0) return;

        dc.Save();
        dc.ClipRect(target, false);
        float tw = tile.Width;
        float th = tile.Height;
        for (var y = target.Y; y < target.Bottom; y += th)
        {
            for (var x = target.X; x < target.Right; x += tw)
                dc.DrawImage(tile, new Rect(x, y, tw, th), ImageSampling.Nearest, 1f);
        }
        dc.Restore();
    }

    private static global::AwAUI.Graphics.Bitmap? CreateCheckerTile(int size, int cell, SKColor light, SKColor dark)
    {
        try
        {
            var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface == null) return null;
            var canvas = surface.Canvas;
            canvas.Clear(light);
            using var paint = new SKPaint { Color = dark, IsAntialias = false };
            for (var y = 0; y < size; y += cell)
            {
                var row = y / cell;
                for (var x = (row % 2 == 0 ? cell : 0); x < size; x += cell * 2)
                    canvas.DrawRect(x, y, cell, cell, paint);
            }
            canvas.Flush();
            return CopySkSurfaceToAwBitmap(surface, info);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Converts an <see cref="SKBitmap"/> to an <see cref="global::AwAUI.Graphics.Bitmap"/> in
    /// premultiplied <see cref="PixelFormat.Bgra8888"/>, matching <see cref="SKColorType.Bgra8888"/>
    /// byte order exactly (no red/blue swap).
    /// </summary>
    internal static global::AwAUI.Graphics.Bitmap? CopySkToAwBitmap(SKBitmap? source)
    {
        if (source == null || source.Width <= 0 || source.Height <= 0) return null;
        var w = source.Width;
        var h = source.Height;
        var targetInfo = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        SKBitmap? converted = null;
        var src = source;
        if (source.ColorType != SKColorType.Bgra8888 || source.AlphaType is not (SKAlphaType.Premul or SKAlphaType.Opaque))
        {
            converted = new SKBitmap(targetInfo);
            using (var canvas = new SKCanvas(converted))
            {
                canvas.Clear(SKColors.Transparent);
                using var img = SKImage.FromBitmap(source);
                canvas.DrawImage(
                    img,
                    new SKRect(0, 0, w, h),
                    new SKRect(0, 0, w, h),
                    new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None));
            }
            src = converted;
        }
        try
        {
            var aw = new global::AwAUI.Graphics.Bitmap(new PixelSize(w, h), PixelFormat.Bgra8888);
            CopySkBgraRowsToAw(src.GetPixels(), src.RowBytes, aw, w, h);
            return aw;
        }
        finally
        {
            converted?.Dispose();
        }
    }

    internal static global::AwAUI.Graphics.Bitmap? CopySkSurfaceToAwBitmap(SKSurface surface, SKImageInfo info)
    {
        if (info.Width <= 0 || info.Height <= 0) return null;
        using var pix = surface.PeekPixels();
        if (pix != null)
        {
            var aw = new global::AwAUI.Graphics.Bitmap(new PixelSize(info.Width, info.Height), PixelFormat.Bgra8888);
            CopySkBgraRowsToAw(pix.GetPixels(), pix.RowBytes, aw, info.Width, info.Height);
            return aw;
        }
        using var fallback = new SKBitmap(info);
        if (!surface.ReadPixels(info, fallback.GetPixels(), fallback.RowBytes, 0, 0))
            return null;
        return CopySkToAwBitmap(fallback);
    }

    internal static unsafe void CopySkBgraRowsToAw(
        IntPtr srcBase,
        int srcStride,
        global::AwAUI.Graphics.Bitmap destination,
        int width,
        int height)
    {
        if (srcBase == IntPtr.Zero || width <= 0 || height <= 0) return;
        var rowBytes = width * 4;
        var copyBytes = Math.Min(rowBytes, Math.Min(srcStride, destination.RowBytes));
        for (var row = 0; row < height; row++)
        {
            var dstSpan = destination.GetRow(row);
            var srcPtr = IntPtr.Add(srcBase, row * srcStride);
            Buffer.MemoryCopy(
                (void*)srcPtr,
                Unsafe.AsPointer(ref MemoryMarshal.GetReference(dstSpan)),
                dstSpan.Length,
                copyBytes);
        }
        destination.Invalidate();
    }

    internal readonly record struct DifferencePixelBuffer(byte[] Pixels, int Width, int Height);

    /// <summary>
    /// Computes an amplified pixel-difference bitmap off the UI thread with bounded source decoding.
    /// </summary>
    public static async Task<global::AwAUI.Graphics.Bitmap?> CreateDifferenceBitmapAsync(
        string pathA,
        string pathB,
        int amplify = 3,
        CancellationToken token = default)
    {
        try
        {
            var buffer = await Task.Run(() => ComputeDifferencePixels(pathA, pathB, amplify, token), token)
                .ConfigureAwait(false);
            if (buffer is not { } pixels) return null;
            if (!Dispatcher.UIThread.CheckAccess())
                return await Dispatcher.UIThread.InvokeAsync(() => CreateDifferenceBitmap(pixels));
            return CreateDifferenceBitmap(pixels);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    internal static DifferencePixelBuffer? ComputeDifferencePixels(
        string pathA,
        string pathB,
        int amplify,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        DifferenceComputeGate.Wait(token);
        try
        {
            using var decodedA = BoundedImageDecoder.DecodeSkiaSource(pathA, MaxDifferenceEdge, token);
            if (decodedA == null) return null;
            using var decodedB = BoundedImageDecoder.DecodeSkiaSource(pathB, MaxDifferenceEdge, token);
            if (decodedB == null) return null;
            var w = Math.Max(1, Math.Max(decodedA.Width, decodedB.Width));
            var h = Math.Max(1, Math.Max(decodedA.Height, decodedB.Height));
            if (w <= 0 || h <= 0) return null;

            var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var targetA = new SKBitmap(info);
            using var targetB = new SKBitmap(info);
            DrawScaled(decodedA, targetA, w, h);
            DrawScaled(decodedB, targetB, w, h);
            token.ThrowIfCancellationRequested();

            using var pixA = targetA.PeekPixels();
            using var pixB = targetB.PeekPixels();
            if (pixA == null || pixB == null) return null;
            var srcA = pixA.GetPixelSpan<byte>();
            var srcB = pixB.GetPixelSpan<byte>();
            var output = new byte[w * h * 4];
            for (var y = 0; y < h; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                var rowA = y * pixA.RowBytes;
                var rowB = y * pixB.RowBytes;
                var dstRow = y * w * 4;
                for (var x = 0; x < w; x++)
                {
                    var sa = rowA + x * 4;
                    var sb = rowB + x * 4;
                    var di = dstRow + x * 4;
                    var db = Math.Abs(srcA[sa] - srcB[sb]);
                    var dg = Math.Abs(srcA[sa + 1] - srcB[sb + 1]);
                    var dr = Math.Abs(srcA[sa + 2] - srcB[sb + 2]);
                    var da = Math.Abs(srcA[sa + 3] - srcB[sb + 3]);
                    var delta = Math.Max(Math.Max(dr, dg), Math.Max(db, da));
                    if (delta <= 2)
                    {
                        output[di] = (byte)(srcA[sa] / 4);
                        output[di + 1] = (byte)(srcA[sa + 1] / 4);
                        output[di + 2] = (byte)(srcA[sa + 2] / 4);
                        output[di + 3] = 255;
                    }
                    else
                    {
                        var boost = Math.Min(255, delta * amplify + 60);
                        output[di] = (byte)Math.Min(255, db * amplify + 40);
                        output[di + 1] = (byte)Math.Min(255, dg * amplify / 2);
                        output[di + 2] = (byte)boost;
                        output[di + 3] = 255;
                    }
                }
            }
            return new DifferencePixelBuffer(output, w, h);
        }
        finally { DifferenceComputeGate.Release(); }
    }

    private static void DrawScaled(SKBitmap source, SKBitmap target, int width, int height)
    {
        using var canvas = new SKCanvas(target);
        canvas.Clear(SKColors.Transparent);
        using var image = SKImage.FromBitmap(source);
        using var paint = new SKPaint { IsAntialias = false, IsDither = true };
        canvas.DrawImage(
            image,
            new SKRect(0, 0, source.Width, source.Height),
            new SKRect(0, 0, width, height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
            paint);
    }

    private static global::AwAUI.Graphics.Bitmap CreateDifferenceBitmap(DifferencePixelBuffer buffer)
    {
        var bitmap = new global::AwAUI.Graphics.Bitmap(
            new PixelSize(buffer.Width, buffer.Height),
            PixelFormat.Bgra8888);
        var sourceRowBytes = buffer.Width * 4;
        var copyBytes = Math.Min(sourceRowBytes, bitmap.RowBytes);
        for (var y = 0; y < buffer.Height; y++)
        {
            var dst = bitmap.GetRow(y);
            buffer.Pixels.AsSpan(y * sourceRowBytes, copyBytes).CopyTo(dst);
        }
        bitmap.Invalidate();
        return bitmap;
    }

    private void InvalidateOnUi()
    {
        if (Dispatcher.UIThread.CheckAccess()) Invalidate();
        else Dispatcher.UIThread.Post(Invalidate);
    }
}

/// <summary>
/// Self-contained interactive image comparison surface backed by AwAUI <see cref="DrawingSurface"/>.
/// Supports Curtain (vertical or horizontal frosted pill divider), Overlay (with opacity slider),
/// Side-by-Side, async Pixel Diff, and auto-ticking Blink modes with bounded off-thread decoding.
/// </summary>
public sealed class PluginCompareCanvas : global::AwAUI.UI.Component
{
    private const int MaxDecodeEdge = 2048;
    private const int BlinkIntervalMs = 650;

    public string? BeforePath { get; set; }
    public string? AfterPath { get; set; }
    public CompareCanvasMode Mode { get; set; } = CompareCanvasMode.Curtain;
    public float SplitRatio { get; set; } = 0.5f;
    public float OverlayOpacity { get; set; } = 0.5f;
    public bool VerticalSplit { get; set; } = true;
    public Func<string?, string?>? ResolveImagePath { get; set; }

    private global::AwAUI.Graphics.Bitmap? _beforeBmp;
    private global::AwAUI.Graphics.Bitmap? _afterBmp;
    private global::AwAUI.Graphics.Bitmap? _diffBmp;
    private string? _loadedBefore;
    private string? _loadedAfter;
    private string? _diffKey;
    private bool _diffComputing;
    private bool _blinkShowAfter;
    private DispatcherTimer? _blinkTimer;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _diffCts;
    private bool _draggingCurtain;
    private bool _hoveringCurtain;
    private bool _draggingOpacity;
    private int _paintVersion;
    private float _lastWidth = 600f;
    private float _lastHeight = 320f;
    private bool _mounted;

    protected override void OnMount()
    {
        base.OnMount();
        _mounted = true;
        EnsureLoadedAsync();
        SyncBlinkTimer();
        SyncDiffComputation();
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        _blinkTimer?.Dispose();
        _blinkTimer = null;
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _diffCts?.Cancel();
        _diffCts?.Dispose();
        _diffCts = null;
        _beforeBmp?.Dispose();
        _beforeBmp = null;
        _afterBmp?.Dispose();
        _afterBmp = null;
        _diffBmp?.Dispose();
        _diffBmp = null;
        _loadedBefore = null;
        _loadedAfter = null;
        _diffKey = null;
        base.OnUnmount();
    }

    private string? ResolveSource(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return raw;
        if (ResolveImagePath != null)
        {
            var resolved = ResolveImagePath(raw);
            if (!string.IsNullOrWhiteSpace(resolved)) return resolved;
        }
        return File.Exists(raw) ? raw : null;
    }

    private void EnsureLoadedAsync()
    {
        var resolvedBefore = ResolveSource(BeforePath);
        var resolvedAfter = ResolveSource(AfterPath);
        var beforeChanged = !string.Equals(_loadedBefore, resolvedBefore, StringComparison.Ordinal);
        var afterChanged = !string.Equals(_loadedAfter, resolvedAfter, StringComparison.Ordinal);
        if (!beforeChanged && !afterChanged) return;

        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;

        if (beforeChanged)
        {
            _loadedBefore = resolvedBefore;
            _beforeBmp?.Dispose();
            _beforeBmp = null;
            _diffBmp?.Dispose();
            _diffBmp = null;
            _diffKey = null;
        }
        if (afterChanged)
        {
            _loadedAfter = resolvedAfter;
            _afterBmp?.Dispose();
            _afterBmp = null;
            _diffBmp?.Dispose();
            _diffBmp = null;
            _diffKey = null;
        }
        _paintVersion++;

        var captureBefore = beforeChanged ? resolvedBefore : null;
        var captureAfter = afterChanged ? resolvedAfter : null;

        _ = Task.Run(() =>
        {
            global::AwAUI.Graphics.Bitmap? bmpA = null;
            global::AwAUI.Graphics.Bitmap? bmpB = null;
            try
            {
                if (captureBefore != null)
                {
                    using var skA = BoundedImageDecoder.DecodeSkiaSource(captureBefore, MaxDecodeEdge, token);
                    bmpA = PluginVisualImage.CopySkToAwBitmap(skA);
                }
                if (captureAfter != null)
                {
                    using var skB = BoundedImageDecoder.DecodeSkiaSource(captureAfter, MaxDecodeEdge, token);
                    bmpB = PluginVisualImage.CopySkToAwBitmap(skB);
                }
            }
            catch (OperationCanceledException)
            {
                bmpA?.Dispose();
                bmpB?.Dispose();
                return;
            }
            catch
            {
                bmpA?.Dispose();
                bmpB?.Dispose();
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (token.IsCancellationRequested || !_mounted)
                {
                    bmpA?.Dispose();
                    bmpB?.Dispose();
                    return;
                }
                if (beforeChanged)
                {
                    _beforeBmp?.Dispose();
                    _beforeBmp = bmpA;
                }
                if (afterChanged)
                {
                    _afterBmp?.Dispose();
                    _afterBmp = bmpB;
                }
                _paintVersion++;
                Invalidate();
                SyncDiffComputation();
            });
        }, token);
    }

    private void SyncDiffComputation()
    {
        if (Mode != CompareCanvasMode.Diff)
        {
            _diffCts?.Cancel();
            _diffComputing = false;
            return;
        }
        var pathA = _loadedBefore;
        var pathB = _loadedAfter;
        if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
        {
            _diffComputing = false;
            return;
        }
        var key = $"{pathA}\0{pathB}";
        if (string.Equals(_diffKey, key, StringComparison.Ordinal) && (_diffBmp != null || _diffComputing))
            return;

        _diffCts?.Cancel();
        _diffCts?.Dispose();
        _diffCts = new CancellationTokenSource();
        var token = _diffCts.Token;
        _diffKey = key;
        _diffComputing = true;
        _paintVersion++;
        if (_mounted) Invalidate();

        _ = Task.Run(async () =>
        {
            try
            {
                var diff = await PluginVisualImage.CreateDifferenceBitmapAsync(pathA, pathB, amplify: 3, token)
                    .ConfigureAwait(false);
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested || !_mounted)
                    {
                        diff?.Dispose();
                        return;
                    }
                    _diffBmp?.Dispose();
                    _diffBmp = diff;
                    _diffComputing = false;
                    _paintVersion++;
                    Invalidate();
                });
            }
            catch (OperationCanceledException) { }
            catch
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (token.IsCancellationRequested) return;
                    _diffComputing = false;
                    _paintVersion++;
                    if (_mounted) Invalidate();
                });
            }
        }, token);
    }

    private void SyncBlinkTimer()
    {
        if (!_mounted || Mode != CompareCanvasMode.Blink)
        {
            StopBlinkTimer();
            return;
        }
        if (_blinkTimer == null)
        {
            _blinkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(BlinkIntervalMs) };
            _blinkTimer.Tick += (_, _) =>
            {
                if (!_mounted || Mode != CompareCanvasMode.Blink)
                {
                    StopBlinkTimer();
                    return;
                }
                _blinkShowAfter = !_blinkShowAfter;
                _paintVersion++;
                Invalidate();
            };
        }
        if (!_blinkTimer.IsEnabled)
            _blinkTimer.Start();
    }

    private void StopBlinkTimer()
    {
        if (_blinkTimer != null)
            _blinkTimer.Stop();
    }

    protected override Node Build()
    {
        if (_mounted)
        {
            EnsureLoadedAsync();
            SyncBlinkTimer();
            SyncDiffComputation();
        }

        var root = new Div { Style = "display:flex;flex-direction:column;gap:8px;flex:1;min-height:240px;width:100%;" };

        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;flex-wrap:wrap;"
        };
        header.Children.Add(GlobalControls.SegmentedBar(
            [
                (CompareCanvasMode.Curtain, "拉帘", null, null),
                (CompareCanvasMode.Overlay, "叠图", null, null),
                (CompareCanvasMode.SideBySide, "并排", null, null),
                (CompareCanvasMode.Diff, "差值", null, null),
                (CompareCanvasMode.Blink, "闪烁", null, null)
            ],
            Mode,
            m =>
            {
                if (Mode == m) return;
                Mode = m;
                _paintVersion++;
                SyncBlinkTimer();
                SyncDiffComputation();
                Invalidate();
            }));

        if (Mode == CompareCanvasMode.Curtain)
        {
            header.Children.Add(GlobalControls.Button(
                VerticalSplit ? "左右" : "上下",
                () =>
                {
                    VerticalSplit = !VerticalSplit;
                    _paintVersion++;
                    Invalidate();
                },
                variant: "secondary",
                compact: true,
                title: VerticalSplit ? "切换为上下拉帘" : "切换为左右拉帘"));
        }
        else if (Mode == CompareCanvasMode.Blink)
        {
            header.Children.Add(new Span(_blinkShowAfter ? "对比后" : "对比前")
            {
                Style = "font-size:11.5px;color:var(--text-muted);padding:0 6px;font-variant-numeric:tabular-nums;"
            });
        }

        root.Children.Add(header);

        var stage = new Div
        {
            Style = "position:relative;flex:1;width:100%;min-height:220px;border-radius:8px;background:var(--surface-muted);overflow:hidden;"
        };
        var surfaceCursor = Mode == CompareCanvasMode.Curtain
            ? (VerticalSplit ? "ew-resize" : "ns-resize")
            : "default";

        var surface = new DrawingSurface
        {
            Style = $"width:100%;height:100%;min-height:220px;cursor:{surfaceCursor};",
            ClipToBounds = true,
            PaintVersion = _paintVersion,
            Draw = Paint,
            OnPointerEnter = _ =>
            {
                if (Mode != CompareCanvasMode.Curtain) return;
                _hoveringCurtain = true;
                _paintVersion++;
                Invalidate();
            },
            OnPointerLeave = _ =>
            {
                if (!_hoveringCurtain) return;
                _hoveringCurtain = false;
                _paintVersion++;
                Invalidate();
            },
            OnPointerDown = e =>
            {
                if (Mode != CompareCanvasMode.Curtain || e.Button != PointerButtons.Left) return;
                _draggingCurtain = true;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                UpdateSplitFromEvent(e);
                e.StopPropagation();
            },
            OnPointerMove = e =>
            {
                if (!_draggingCurtain || Mode != CompareCanvasMode.Curtain) return;
                UpdateSplitFromEvent(e);
                e.StopPropagation();
            },
            OnPointerUp = e =>
            {
                if (!_draggingCurtain) return;
                _draggingCurtain = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                _paintVersion++;
                Invalidate();
                e.StopPropagation();
            },
            OnPointerCancel = e =>
            {
                if (!_draggingCurtain) return;
                _draggingCurtain = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                _paintVersion++;
                Invalidate();
            }
        };
        stage.Children.Add(surface);

        if (Mode == CompareCanvasMode.Diff && _diffComputing)
        {
            stage.Children.Add(new Div
            {
                Style = "position:absolute;inset:0;display:flex;align-items:center;justify-content:center;background:rgba(0,0,0,0.18);pointer-events:none;",
                Children =
                {
                    new Span("正在计算像素差值…")
                    {
                        Style = "font-size:12px;color:#FFFFFF;padding:5px 10px;border-radius:6px;background:rgba(0,0,0,0.55);"
                    }
                }
            });
        }

        root.Children.Add(stage);

        if (Mode == CompareCanvasMode.Overlay)
            root.Children.Add(BuildOverlayOpacitySlider());

        return root;
    }

    private Div BuildOverlayOpacitySlider()
    {
        var dark = ThemeStylesheet.IsDark;
        var row = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:10px;height:24px;padding:0 2px;"
        };
        row.Children.Add(new Span("透明度")
        {
            Style = "font-size:12px;color:var(--text-muted);flex-shrink:0;"
        });

        var sliderSurface = new DrawingSurface
        {
            Style = "flex:1;height:20px;min-width:80px;cursor:pointer;",
            ClipToBounds = false,
            PaintVersion = (int)Math.Round(OverlayOpacity * 1000f) * 2 + (dark ? 1 : 0),
            Draw = ctx =>
            {
                var dc = ctx.DrawingContext;
                var box = ctx.ContentBox;
                if (box.Width <= 8f) return;
                var cy = box.Height * 0.5f;
                const float railH = 4f;
                const float knobR = 7f;
                var railLeft = knobR;
                var railW = MathF.Max(1f, box.Width - knobR * 2f);
                var railRr = new RoundRect(new Rect(railLeft, cy - railH * 0.5f, railW, railH), railH * 0.5f);
                var railColor = dark ? Color.FromRgb(69, 75, 86) : Color.FromRgb(226, 228, 233);
                var fillColor = Color.FromRgb(55, 120, 245);
                dc.FillRoundRect(in railRr, railColor);

                var clamped = Math.Clamp(OverlayOpacity, 0f, 1f);
                var knobX = railLeft + railW * clamped;
                if (clamped > 0.001f)
                {
                    var fillRr = new RoundRect(new Rect(railLeft, cy - railH * 0.5f, MathF.Max(railH, knobX - railLeft), railH), railH * 0.5f);
                    dc.FillRoundRect(in fillRr, fillColor);
                }

                dc.FillCircle(new Point(knobX, cy + 1f), knobR + 0.5f, Color.FromRgba(0, 0, 0, (byte)(dark ? 110 : 42)));
                dc.FillCircle(new Point(knobX, cy), knobR, Color.FromRgb(255, 255, 255));
            },
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left) return;
                _draggingOpacity = true;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                UpdateOpacityFromEvent(e);
                e.StopPropagation();
            },
            OnPointerMove = e =>
            {
                if (!_draggingOpacity) return;
                UpdateOpacityFromEvent(e);
                e.StopPropagation();
            },
            OnPointerUp = e =>
            {
                if (!_draggingOpacity) return;
                _draggingOpacity = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                e.StopPropagation();
            },
            OnPointerCancel = e =>
            {
                if (!_draggingOpacity) return;
                _draggingOpacity = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
            }
        };
        row.Children.Add(sliderSurface);
        row.Children.Add(new Span($"{(int)Math.Round(Math.Clamp(OverlayOpacity, 0f, 1f) * 100f)}%")
        {
            Style = "font-size:11.5px;color:var(--text-muted);width:36px;text-align:right;font-variant-numeric:tabular-nums;flex-shrink:0;"
        });
        return row;
    }

    private void UpdateSplitFromEvent(PointerEvent e)
    {
        var rect = e.CurrentTarget?.GetBoundingClientRect() ?? default;
        var w = rect.Width > 1f ? rect.Width : _lastWidth;
        var h = rect.Height > 1f ? rect.Height : _lastHeight;
        var local = PluginCurtainHandle.ToLocalPoint(e.CurrentTarget, e.Position);
        var next = VerticalSplit
            ? Math.Clamp(local.X / MathF.Max(1f, w), 0f, 1f)
            : Math.Clamp(local.Y / MathF.Max(1f, h), 0f, 1f);
        if (MathF.Abs(next - SplitRatio) < 0.0005f) return;
        SplitRatio = next;
        _paintVersion++;
        Invalidate();
    }

    private void UpdateOpacityFromEvent(PointerEvent e)
    {
        var rect = e.CurrentTarget?.GetBoundingClientRect() ?? default;
        var w = rect.Width > 1f ? rect.Width : 200f;
        var local = PluginCurtainHandle.ToLocalPoint(e.CurrentTarget, e.Position);
        const float knobR = 7f;
        var next = Math.Clamp((local.X - knobR) / MathF.Max(1f, w - knobR * 2f), 0f, 1f);
        if (MathF.Abs(next - OverlayOpacity) < 0.002f) return;
        OverlayOpacity = next;
        _paintVersion++;
        Invalidate();
    }

    private void Paint(DrawingSurfacePaintContext ctx)
    {
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        if (box.Width <= 1f || box.Height <= 1f) return;

        _lastWidth = box.Width;
        _lastHeight = box.Height;

        dc.Save();
        dc.ClipRect(new Rect(0f, 0f, box.Width, box.Height), true);
        PluginVisualImage.DrawTiledCheckerboard(dc, new Rect(0f, 0f, box.Width, box.Height), opaque: false);

        if (Mode == CompareCanvasMode.SideBySide)
        {
            const float gap = 2f;
            var half = MathF.Max(0f, (box.Width - gap) * 0.5f);
            DrawFitted(dc, _beforeBmp, new Rect(0f, 0f, half, box.Height), 1f);
            DrawFitted(dc, _afterBmp, new Rect(half + gap, 0f, half, box.Height), 1f);
            var sepColor = ThemeStylesheet.IsDark ? Color.FromRgba(255, 255, 255, 36) : Color.FromRgba(0, 0, 0, 28);
            dc.FillRect(new Rect(half, 0f, gap, box.Height), sepColor);
        }
        else if (Mode == CompareCanvasMode.Overlay)
        {
            var full = new Rect(0f, 0f, box.Width, box.Height);
            DrawFitted(dc, _beforeBmp, full, 1f);
            DrawFitted(dc, _afterBmp, full, Math.Clamp(OverlayOpacity, 0f, 1f));
        }
        else if (Mode == CompareCanvasMode.Diff)
        {
            var full = new Rect(0f, 0f, box.Width, box.Height);
            DrawFitted(dc, _diffBmp ?? _beforeBmp ?? _afterBmp, full, 1f);
        }
        else if (Mode == CompareCanvasMode.Blink)
        {
            var full = new Rect(0f, 0f, box.Width, box.Height);
            var bmp = _blinkShowAfter ? (_afterBmp ?? _beforeBmp) : (_beforeBmp ?? _afterBmp);
            DrawFitted(dc, bmp, full, 1f);
        }
        else
        {
            var full = new Rect(0f, 0f, box.Width, box.Height);
            DrawFitted(dc, _beforeBmp, full, 1f);
            if (_afterBmp != null)
            {
                var split = Math.Clamp(SplitRatio, 0f, 1f);
                var clip = VerticalSplit
                    ? new Rect(box.Width * split, 0f, MathF.Max(0f, box.Width * (1f - split)), box.Height)
                    : new Rect(0f, box.Height * split, box.Width, MathF.Max(0f, box.Height * (1f - split)));
                dc.Save();
                dc.ClipRect(clip, true);
                DrawFitted(dc, _afterBmp, full, 1f);
                dc.Restore();
            }
            PluginCurtainHandle.PaintHandle(dc, full, SplitRatio, VerticalSplit, _hoveringCurtain, _draggingCurtain);
        }

        dc.Restore();
    }

    private static void DrawFitted(DrawingContext dc, global::AwAUI.Graphics.Bitmap? bmp, Rect viewport, float opacity)
    {
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0 || opacity <= 0.001f) return;
        var dest = PluginVisualImage.ComputeDestRect(viewport, bmp.Width, bmp.Height, "uniform");
        dc.DrawImage(bmp, dest, ImageSampling.Linear, opacity);
    }
}
