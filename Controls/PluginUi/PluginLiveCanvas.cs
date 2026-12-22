using System.Runtime.InteropServices;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using MacExplorer.Services.Plugins.Capabilities;
using SkiaSharp;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Real-time declarative vector preview canvas backed by the exact same SkiaSharp
/// <see cref="PluginCanvasRenderer.DrawLayer"/> grammar used by `canvas.render`.
/// Enables 60fps WYSIWYG watermark/frame previews with zero Wasm round-trips.
/// </summary>
public sealed class PluginLiveCanvas : Control, IDisposable
{
    public const int MaxPreviewEdge = 2048;

    private readonly Func<string?, string?> _resolvePath;
    private readonly DispatcherTimer _throttleTimer;
    private WriteableBitmap? _bitmap;
    private int _logicalWidth = 800;
    private int _logicalHeight = 600;
    private string _backgroundColor = "#FFFFFFFF";
    private string _fit = "contain";
    private bool _showCheckerboard;
    private JsonElement[] _layers = [];
    private Rect _lastDrawRect;
    private bool _dirty;
    private bool _dragging;
    private bool _disposed;

    public event Action<double, double, bool>? PointerNormalized;

    public PluginLiveCanvas(Func<string?, string?> resolvePath)
    {
        _resolvePath = resolvePath;
        ClipToBounds = true;
        _throttleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _throttleTimer.Tick += (_, _) =>
        {
            _throttleTimer.Stop();
            if (!_disposed && _dirty)
                RenderToBitmap();
        };
    }

    public void Configure(int width, int height, string? backgroundColor, string? fit, bool checkerboard)
    {
        _logicalWidth = Math.Clamp(width <= 0 ? 800 : width, 1, 16384);
        _logicalHeight = Math.Clamp(height <= 0 ? 600 : height, 1, 16384);
        _backgroundColor = string.IsNullOrWhiteSpace(backgroundColor) ? "#FFFFFFFF" : backgroundColor;
        _fit = string.IsNullOrWhiteSpace(fit) ? "contain" : fit.ToLowerInvariant();
        _showCheckerboard = checkerboard;
        ScheduleRender();
    }

    public void SetLayers(JsonElement[] layers)
    {
        _layers = layers;
        ScheduleRender();
    }

    public void ScheduleRender()
    {
        if (_disposed) return;
        _dirty = true;
        if (!_throttleTimer.IsEnabled)
            _throttleTimer.Start();
    }

    public void RenderNow()
    {
        if (_disposed) return;
        _throttleTimer.Stop();
        RenderToBitmap();
    }

    private void RenderToBitmap()
    {
        _dirty = false;
        double scale = Math.Min(1.0, Math.Min((double)MaxPreviewEdge / _logicalWidth, (double)MaxPreviewEdge / _logicalHeight));
        int pxW = Math.Max(1, (int)Math.Round(_logicalWidth * scale));
        int pxH = Math.Max(1, (int)Math.Round(_logicalHeight * scale));

        var info = new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface == null) return;
        var canvas = surface.Canvas;
        var bg = PluginCanvasRenderer.ParseColor(_backgroundColor, SKColors.Transparent);
        canvas.Clear(bg);
        canvas.Save();
        canvas.Scale((float)scale, (float)scale);

        string Resolve(string vpath, bool forWrite)
        {
            if (forWrite) return "";
            return _resolvePath(vpath) ?? "";
        }

        foreach (var layer in _layers)
        {
            if (_disposed) return;
            try
            {
                PluginCanvasRenderer.DrawLayer(canvas, layer, _logicalWidth, _logicalHeight, Resolve);
            }
            catch { /* isolate bad layer so remaining layers stay visible */ }
        }
        canvas.Restore();

        if (_bitmap == null || _bitmap.PixelSize.Width != pxW || _bitmap.PixelSize.Height != pxH)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(pxW, pxH), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        }

        using (var fb = _bitmap.Lock())
        {
            surface.ReadPixels(info, fb.Address, fb.RowBytes, 0, 0);
        }

        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var bounds = new Rect(Bounds.Size);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;

        var dest = ComputeDrawRect(bounds, _logicalWidth, _logicalHeight, _fit);
        _lastDrawRect = dest;

        if (_showCheckerboard)
            DrawCheckerboard(context, dest);

        if (_bitmap != null)
            context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height), dest);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        double w = double.IsFinite(availableSize.Width) ? availableSize.Width : _logicalWidth;
        double h = double.IsFinite(availableSize.Height) ? availableSize.Height : _logicalHeight;
        return new Size(Math.Max(0, w), Math.Max(0, h));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _dragging = true;
        e.Pointer.Capture(this);
        EmitPointer(e.GetPosition(this), isDrag: false);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging) return;
        EmitPointer(e.GetPosition(this), isDrag: true);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging) return;
        _dragging = false;
        e.Pointer.Capture(null);
    }

    private void EmitPointer(Point pos, bool isDrag)
    {
        if (_lastDrawRect.Width <= 0 || _lastDrawRect.Height <= 0) return;
        double nx = Math.Clamp((pos.X - _lastDrawRect.X) / _lastDrawRect.Width, 0.0, 1.0);
        double ny = Math.Clamp((pos.Y - _lastDrawRect.Y) / _lastDrawRect.Height, 0.0, 1.0);
        PointerNormalized?.Invoke(nx, ny, isDrag);
    }

    private static Rect ComputeDrawRect(Rect bounds, double srcW, double srcH, string fit)
    {
        if (srcW <= 0 || srcH <= 0) return bounds;
        if (fit == "fill") return bounds;
        double sx = bounds.Width / srcW;
        double sy = bounds.Height / srcH;
        double s = fit == "cover" ? Math.Max(sx, sy) : Math.Min(sx, sy);
        double w = srcW * s;
        double h = srcH * s;
        return new Rect(bounds.X + (bounds.Width - w) / 2, bounds.Y + (bounds.Height - h) / 2, w, h);
    }

    private static void DrawCheckerboard(DrawingContext context, Rect rect)
    {
        var light = new SolidColorBrush(Color.FromRgb(235, 235, 238));
        var dark = new SolidColorBrush(Color.FromRgb(208, 208, 214));
        const double cell = 10;
        context.FillRectangle(light, rect);
        using (context.PushClip(rect))
        {
            for (double y = rect.Y; y < rect.Bottom; y += cell)
            {
                int row = (int)((y - rect.Y) / cell);
                for (double x = rect.X + (row % 2 == 0 ? cell : 0); x < rect.Right; x += cell * 2)
                {
                    context.FillRectangle(dark, new Rect(x, y, cell, cell));
                }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _throttleTimer.Stop();
        _bitmap?.Dispose();
        _bitmap = null;
    }
}
