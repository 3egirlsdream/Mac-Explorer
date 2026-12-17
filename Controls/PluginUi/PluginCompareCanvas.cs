using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MacExplorer.Services;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Composable native zoom + pan viewport for A2UI surfaces (`zoom_viewport`).
/// Mouse wheel zooms smoothly around cursor; drag pans; double-click resets view.
/// </summary>
public sealed class PluginZoomViewport : Border
{
    private readonly Panel _stage = new() { ClipToBounds = false };
    private readonly MatrixTransform _transform = new(Matrix.Identity);
    private double _zoom = 1.0;
    private double _offsetX;
    private double _offsetY;
    private double _minZoom = 0.2;
    private double _maxZoom = 16.0;
    private bool _panning;
    private Point _lastPointer;

    public event Action<double>? ZoomChanged;

    public double Zoom => _zoom;

    public Control? ViewportChild
    {
        get => _stage.Children.Count > 0 ? _stage.Children[0] : null;
        set
        {
            _stage.Children.Clear();
            if (value != null) _stage.Children.Add(value);
        }
    }

    public PluginZoomViewport(double minZoom = 0.2, double maxZoom = 16.0)
    {
        _minZoom = Math.Clamp(minZoom, 0.05, 1.0);
        _maxZoom = Math.Clamp(maxZoom, 1.0, 32.0);
        ClipToBounds = true;
        Background = Brushes.Transparent;
        _stage.RenderTransformOrigin = RelativePoint.TopLeft;
        _stage.RenderTransform = _transform;
        Child = _stage;
    }

    public void SetZoom(double zoom, bool resetOffsetIfOne = false)
    {
        var clamped = Math.Clamp(zoom, _minZoom, _maxZoom);
        if (Math.Abs(clamped - _zoom) < 0.0005 && !(resetOffsetIfOne && Math.Abs(clamped - 1.0) < 0.001))
            return;
        var center = new Point(Bounds.Width * 0.5, Bounds.Height * 0.5);
        if (resetOffsetIfOne && Math.Abs(clamped - 1.0) < 0.001)
        {
            _zoom = 1.0;
            _offsetX = 0;
            _offsetY = 0;
        }
        else
        {
            ZoomAround(center, clamped);
        }
        ApplyTransform();
    }

    public void ResetView()
    {
        _zoom = 1.0;
        _offsetX = 0;
        _offsetY = 0;
        ApplyTransform();
        ZoomChanged?.Invoke(_zoom);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Math.Abs(e.Delta.Y) < 0.001) return;
        double factor = e.Delta.Y > 0 ? 1.15 : 1.0 / 1.15;
        double next = Math.Clamp(_zoom * factor, _minZoom, _maxZoom);
        var pos = e.GetPosition(this);
        ZoomAround(pos, next);
        ApplyTransform();
        ZoomChanged?.Invoke(_zoom);
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (e.Handled) return;
        var pt = e.GetCurrentPoint(this);
        if (pt.Properties.IsLeftButtonPressed)
        {
            if (e.ClickCount >= 2)
            {
                ResetView();
                e.Handled = true;
                return;
            }
            if (_zoom > 1.001 || Math.Abs(_offsetX) > 0.5 || Math.Abs(_offsetY) > 0.5)
            {
                _panning = true;
                _lastPointer = pt.Position;
                e.Pointer.Capture(this);
                Cursor = new Cursor(StandardCursorType.SizeAll);
                e.Handled = true;
            }
        }
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_panning) return;
        var pos = e.GetPosition(this);
        _offsetX += pos.X - _lastPointer.X;
        _offsetY += pos.Y - _lastPointer.Y;
        _lastPointer = pos;
        ApplyTransform();
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_panning) return;
        _panning = false;
        e.Pointer.Capture(null);
        Cursor = Cursor.Default;
        e.Handled = true;
    }

    private void ZoomAround(Point focal, double nextZoom)
    {
        if (Math.Abs(_zoom) < 1e-6) _zoom = 1.0;
        double ratio = nextZoom / _zoom;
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

    private void ApplyTransform()
    {
        _transform.Matrix = new Matrix(_zoom, 0, 0, _zoom, _offsetX, _offsetY);
    }
}

/// <summary>
/// Zero-allocation interactive curtain / split-line overlay control (`compare_slider`).
/// Renders divider line + draggable knob using cached static brushes/pens and updates split fraction [0..1]
/// synchronously on the UI thread in the exact same compositor frame as the clipped image.
/// </summary>
public sealed class PluginCurtainHandle : Control
{
    // Refined Apple/Figma-style hairline divider + frosted white pill grip (zero per-frame allocations)
    private static readonly IPen LineHaloPen = new Pen(new SolidColorBrush(Color.FromArgb(46, 0, 0, 0)), 3.0);
    private static readonly IPen LinePen = new Pen(new SolidColorBrush(Color.FromArgb(245, 255, 255, 255)), 1.5);
    private static readonly IPen LineActivePen = new Pen(new SolidColorBrush(Color.FromArgb(245, 0, 122, 255)), 1.75);

    private static readonly IBrush PillShadowOuter = new SolidColorBrush(Color.FromArgb(22, 0, 0, 0));
    private static readonly IBrush PillShadowInner = new SolidColorBrush(Color.FromArgb(38, 0, 0, 0));
    private static readonly IBrush PillFill = new SolidColorBrush(Color.FromArgb(245, 255, 255, 255));
    private static readonly IBrush PillHoverFill = Brushes.White;
    private static readonly IPen PillBorder = new Pen(new SolidColorBrush(Color.FromArgb(34, 0, 0, 0)), 1.0);
    private static readonly IPen PillActiveBorder = new Pen(new SolidColorBrush(Color.FromArgb(190, 0, 122, 255)), 1.25);
    private static readonly IPen ChevronPen = new Pen(new SolidColorBrush(Color.FromArgb(215, 48, 48, 54)), 1.45, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
    private static readonly IPen ChevronActivePen = new Pen(new SolidColorBrush(Color.FromArgb(240, 0, 122, 255)), 1.55, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static readonly Cursor HorizontalResizeCursor = new(StandardCursorType.SizeWestEast);
    private static readonly Cursor VerticalResizeCursor = new(StandardCursorType.SizeNorthSouth);

    private double _split = 0.5;
    private bool _vertical = true;
    private bool _dragging;
    private bool _hovering;

    public event Action<double>? SplitChanged;

    public double Split
    {
        get => _split;
        set
        {
            var clamped = Math.Clamp(value, 0.0, 1.0);
            if (Math.Abs(clamped - _split) < 0.0001) return;
            _split = clamped;
            InvalidateVisual();
        }
    }

    public bool Vertical
    {
        get => _vertical;
        set
        {
            if (_vertical == value) return;
            _vertical = value;
            Cursor = _vertical ? HorizontalResizeCursor : VerticalResizeCursor;
            InvalidateVisual();
        }
    }

    public PluginCurtainHandle()
    {
        Cursor = HorizontalResizeCursor;
    }

    protected override void OnPointerEntered(PointerEventArgs e)
    {
        base.OnPointerEntered(e);
        _hovering = true;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        _hovering = false;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var pt = e.GetCurrentPoint(this);
        if (!pt.Properties.IsLeftButtonPressed) return;
        _dragging = true;
        e.Pointer.Capture(this);
        UpdateSplitFromPoint(pt.Position);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        UpdateSplitFromPoint(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
        InvalidateVisual();
        e.Handled = true;
    }

    private void UpdateSplitFromPoint(Point p)
    {
        double next = _vertical
            ? (Bounds.Width > 1 ? p.X / Bounds.Width : 0.5)
            : (Bounds.Height > 1 ? p.Y / Bounds.Height : 0.5);
        next = Math.Clamp(next, 0.0, 1.0);
        if (Math.Abs(next - _split) < 0.0001) return;
        _split = next;
        InvalidateVisual();
        SplitChanged?.Invoke(_split);
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width <= 2 || Bounds.Height <= 2) return;

        // Transparent hit-test fill across viewport so pointer press anywhere on the stage responds immediately.
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));

        bool active = _dragging;
        var mainLinePen = active ? LineActivePen : LinePen;
        var pillBg = (_hovering || active) ? PillHoverFill : PillFill;
        var pillStroke = active ? PillActiveBorder : PillBorder;
        var arrowPen = active ? ChevronActivePen : ChevronPen;

        if (_vertical)
        {
            double x = Math.Round(Bounds.Width * _split) + 0.5;
            double cy = Bounds.Height * 0.5;
            const double pillW = 24;
            const double pillH = 34;
            double topEnd = Math.Max(0, cy - pillH * 0.5 - 1);
            double botStart = Math.Min(Bounds.Height, cy + pillH * 0.5 + 1);

            if (topEnd > 0)
            {
                context.DrawLine(LineHaloPen, new Point(x, 0), new Point(x, topEnd));
                context.DrawLine(mainLinePen, new Point(x, 0), new Point(x, topEnd));
            }
            if (botStart < Bounds.Height)
            {
                context.DrawLine(LineHaloPen, new Point(x, botStart), new Point(x, Bounds.Height));
                context.DrawLine(mainLinePen, new Point(x, botStart), new Point(x, Bounds.Height));
            }

            var pillRect = new Rect(x - pillW * 0.5, cy - pillH * 0.5, pillW, pillH);
            context.DrawRectangle(PillShadowOuter, null, new RoundedRect(pillRect.Inflate(2.5).Translate(new Vector(0, 1.5)), 14.5));
            context.DrawRectangle(PillShadowInner, null, new RoundedRect(pillRect.Inflate(1.0).Translate(new Vector(0, 1.0)), 13));
            context.DrawRectangle(pillBg, pillStroke, new RoundedRect(pillRect, 12));

            // Clean minimalist < > chevrons
            context.DrawLine(arrowPen, new Point(x - 2.5, cy - 3.5), new Point(x - 6.0, cy));
            context.DrawLine(arrowPen, new Point(x - 6.0, cy), new Point(x - 2.5, cy + 3.5));
            context.DrawLine(arrowPen, new Point(x + 2.5, cy - 3.5), new Point(x + 6.0, cy));
            context.DrawLine(arrowPen, new Point(x + 6.0, cy), new Point(x + 2.5, cy + 3.5));
        }
        else
        {
            double y = Math.Round(Bounds.Height * _split) + 0.5;
            double cx = Bounds.Width * 0.5;
            const double pillW = 34;
            const double pillH = 24;
            double leftEnd = Math.Max(0, cx - pillW * 0.5 - 1);
            double rightStart = Math.Min(Bounds.Width, cx + pillW * 0.5 + 1);

            if (leftEnd > 0)
            {
                context.DrawLine(LineHaloPen, new Point(0, y), new Point(leftEnd, y));
                context.DrawLine(mainLinePen, new Point(0, y), new Point(leftEnd, y));
            }
            if (rightStart < Bounds.Width)
            {
                context.DrawLine(LineHaloPen, new Point(rightStart, y), new Point(Bounds.Width, y));
                context.DrawLine(mainLinePen, new Point(rightStart, y), new Point(Bounds.Width, y));
            }

            var pillRect = new Rect(cx - pillW * 0.5, y - pillH * 0.5, pillW, pillH);
            context.DrawRectangle(PillShadowOuter, null, new RoundedRect(pillRect.Inflate(2.5).Translate(new Vector(0, 1.5)), 14.5));
            context.DrawRectangle(PillShadowInner, null, new RoundedRect(pillRect.Inflate(1.0).Translate(new Vector(0, 1.0)), 13));
            context.DrawRectangle(pillBg, pillStroke, new RoundedRect(pillRect, 12));

            context.DrawLine(arrowPen, new Point(cx - 3.5, y - 2.5), new Point(cx, y - 6.0));
            context.DrawLine(arrowPen, new Point(cx, y - 6.0), new Point(cx + 3.5, y - 2.5));
            context.DrawLine(arrowPen, new Point(cx - 3.5, y + 2.5), new Point(cx, y + 6.0));
            context.DrawLine(arrowPen, new Point(cx, y + 6.0), new Point(cx + 3.5, y + 2.5));
        }
    }
}

/// <summary>
/// High-performance direct-render image control (`image` catalog node).
/// Uses direct `DrawingContext.PushClip(Rect)` + `DrawImage` with zero per-frame geometry allocation,
/// zero layout invalidation, and cached tiled checkerboard brush for 120fps curtain & opacity dragging.
/// </summary>
public sealed class PluginVisualImage : Control
{
    private static readonly DrawingBrush CheckerBrush = CreateCheckerBrush();

    private IImage? _source;
    private Stretch _stretch = Stretch.Uniform;
    private double _clipLeft;
    private double _clipRight = 1.0;
    private double _cornerRadius;
    private bool _checkerboard;

    public PluginVisualImage()
    {
        IsHitTestVisible = false;
    }

    public Stretch Stretch
    {
        get => _stretch;
        set
        {
            if (_stretch == value) return;
            _stretch = value;
            InvalidateVisual();
        }
    }

    public IImage? Source
    {
        get => _source;
        set
        {
            if (ReferenceEquals(_source, value)) return;
            _source = value;
            InvalidateVisual();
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
            InvalidateVisual();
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
            InvalidateVisual();
        }
    }

    public double CornerRadiusValue
    {
        get => _cornerRadius;
        set
        {
            if (Math.Abs(_cornerRadius - value) < 0.1) return;
            _cornerRadius = Math.Max(0, value);
            InvalidateVisual();
        }
    }

    public bool ShowCheckerboard
    {
        get => _checkerboard;
        set
        {
            if (_checkerboard == value) return;
            _checkerboard = value;
            InvalidateVisual();
        }
    }

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        bool hasClip = _clipLeft > 0.0001 || _clipRight < 0.9999;
        var clipRect = hasClip
            ? new Rect(bounds.Width * _clipLeft, 0, Math.Max(0, bounds.Width * (Math.Max(_clipLeft, _clipRight) - _clipLeft)), bounds.Height)
            : bounds;
        if (hasClip && clipRect.Width <= 0.01) return;

        using var clipScope = hasClip ? context.PushClip(clipRect) : default;
        using var radiusScope = _cornerRadius > 0.1
            ? context.PushClip(new RoundedRect(bounds, _cornerRadius))
            : default;

        if (_checkerboard)
            context.FillRectangle(CheckerBrush, bounds);

        if (_source == null) return;
        var srcSize = _source.Size;
        if (srcSize.Width <= 0 || srcSize.Height <= 0) return;

        var destRect = ComputeDestRect(bounds, srcSize, _stretch, out var srcRect);
        context.DrawImage(_source, srcRect, destRect);
    }

    private static Rect ComputeDestRect(Rect viewport, Size source, Stretch stretch, out Rect srcRect)
    {
        srcRect = new Rect(source);
        switch (stretch)
        {
            case Stretch.Fill:
                return viewport;
            case Stretch.None:
                return new Rect(
                    (viewport.Width - source.Width) * 0.5,
                    (viewport.Height - source.Height) * 0.5,
                    source.Width,
                    source.Height);
            case Stretch.UniformToFill:
            {
                double scale = Math.Max(viewport.Width / source.Width, viewport.Height / source.Height);
                double w = source.Width * scale;
                double h = source.Height * scale;
                return new Rect((viewport.Width - w) * 0.5, (viewport.Height - h) * 0.5, w, h);
            }
            default: // Stretch.Uniform
            {
                double scale = Math.Min(viewport.Width / source.Width, viewport.Height / source.Height);
                double w = source.Width * scale;
                double h = source.Height * scale;
                return new Rect((viewport.Width - w) * 0.5, (viewport.Height - h) * 0.5, w, h);
            }
        }
    }

    private static DrawingBrush CreateCheckerBrush()
    {
        var group = new DrawingGroup();
        var light = new SolidColorBrush(Color.FromArgb(40, 180, 180, 185));
        var dark = new SolidColorBrush(Color.FromArgb(24, 90, 90, 96));
        group.Children.Add(new GeometryDrawing { Brush = light, Geometry = new RectangleGeometry(new Rect(0, 0, 12, 12)) });
        group.Children.Add(new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(12, 0, 12, 12)) });
        group.Children.Add(new GeometryDrawing { Brush = dark, Geometry = new RectangleGeometry(new Rect(0, 12, 12, 12)) });
        group.Children.Add(new GeometryDrawing { Brush = light, Geometry = new RectangleGeometry(new Rect(12, 12, 12, 12)) });
        return new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            SourceRect = new RelativeRect(0, 0, 24, 24, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, 24, 24, RelativeUnit.Absolute)
        };
    }

    internal readonly record struct DifferencePixelBuffer(byte[] Pixels, int Width, int Height);
    private const int MaxDifferenceEdge = 2048;
    private static readonly SemaphoreSlim DifferenceComputeGate = new(1, 1);

    /// <summary>
    /// Computes an amplified pixel-difference bitmap off the UI thread with bounded source decoding.
    /// </summary>
    public static async Task<Bitmap?> CreateDifferenceBitmapAsync(
        string pathA,
        string pathB,
        int amplify = 3,
        CancellationToken token = default)
    {
        try
        {
            var buffer = await Task.Run(() => ComputeDifferencePixels(pathA, pathB, amplify, token), token).ConfigureAwait(true);
            if (buffer is not { } pixels) return null;
            if (Application.Current != null && !Dispatcher.UIThread.CheckAccess())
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
            var bytesA = BoundedImageDecoder.ReadSourceAsync(pathA, token).GetAwaiter().GetResult();
            var bytesB = BoundedImageDecoder.ReadSourceAsync(pathB, token).GetAwaiter().GetResult();
            if (bytesA == null || bytesB == null) return null;
            using var decodedA = BoundedImageDecoder.DecodeSkia(bytesA, MaxDifferenceEdge, token);
            using var decodedB = BoundedImageDecoder.DecodeSkia(bytesB, MaxDifferenceEdge, token);
            if (decodedA == null || decodedB == null) return null;
            int w = Math.Max(1, Math.Max(decodedA.Width, decodedB.Width));
            int h = Math.Max(1, Math.Max(decodedA.Height, decodedB.Height));
            if (w <= 0 || h <= 0) return null;

            var info = new SkiaSharp.SKImageInfo(w, h, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
            using var targetA = new SkiaSharp.SKBitmap(info);
            using var targetB = new SkiaSharp.SKBitmap(info);
            DrawScaled(decodedA, targetA, w, h);
            DrawScaled(decodedB, targetB, w, h);
            token.ThrowIfCancellationRequested();

            using var pixA = targetA.PeekPixels();
            using var pixB = targetB.PeekPixels();
            if (pixA == null || pixB == null) return null;
            var srcA = pixA.GetPixelSpan<byte>();
            var srcB = pixB.GetPixelSpan<byte>();
            var output = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                if ((y & 31) == 0) token.ThrowIfCancellationRequested();
                int rowA = y * pixA.RowBytes;
                int rowB = y * pixB.RowBytes;
                int dstRow = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int sa = rowA + x * 4;
                    int sb = rowB + x * 4;
                    int di = dstRow + x * 4;
                    int db = Math.Abs(srcA[sa] - srcB[sb]);
                    int dg = Math.Abs(srcA[sa + 1] - srcB[sb + 1]);
                    int dr = Math.Abs(srcA[sa + 2] - srcB[sb + 2]);
                    int da = Math.Abs(srcA[sa + 3] - srcB[sb + 3]);
                    int delta = Math.Max(Math.Max(dr, dg), Math.Max(db, da));
                    if (delta <= 2)
                    {
                        output[di] = (byte)(srcA[sa] / 4);
                        output[di + 1] = (byte)(srcA[sa + 1] / 4);
                        output[di + 2] = (byte)(srcA[sa + 2] / 4);
                        output[di + 3] = 255;
                    }
                    else
                    {
                        int boost = Math.Min(255, delta * amplify + 60);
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

    private static void DrawScaled(SkiaSharp.SKBitmap source, SkiaSharp.SKBitmap target, int width, int height)
    {
        using var canvas = new SkiaSharp.SKCanvas(target);
        canvas.Clear(SkiaSharp.SKColors.Transparent);
        using var image = SkiaSharp.SKImage.FromBitmap(source);
        using var paint = new SkiaSharp.SKPaint { IsAntialias = false, IsDither = true };
        canvas.DrawImage(
            image,
            new SkiaSharp.SKRect(0, 0, source.Width, source.Height),
            new SkiaSharp.SKRect(0, 0, width, height),
            new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.None),
            paint);
    }

    private static Bitmap CreateDifferenceBitmap(DifferencePixelBuffer buffer)
    {
        var bitmap = new WriteableBitmap(
            new PixelSize(buffer.Width, buffer.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Premul);
        using var frame = bitmap.Lock();
        int sourceRowBytes = buffer.Width * 4;
        if (frame.RowBytes == sourceRowBytes)
        {
            Marshal.Copy(buffer.Pixels, 0, frame.Address, buffer.Pixels.Length);
        }
        else
        {
            for (int y = 0; y < buffer.Height; y++)
                Marshal.Copy(buffer.Pixels, y * sourceRowBytes, frame.Address + y * frame.RowBytes, sourceRowBytes);
        }
        return bitmap;
    }
}
