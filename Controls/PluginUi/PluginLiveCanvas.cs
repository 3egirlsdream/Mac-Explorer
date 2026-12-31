using System.Text.Json;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.Services;
using MacExplorer.Services.Plugins.Capabilities;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls.PluginUi;

/// <summary>
/// Real-time declarative vector preview canvas backed by the exact same SkiaSharp
/// <see cref="PluginCanvasRenderer.DrawLayer"/> grammar used by <c>canvas.render</c>.
/// Supports 60fps throttled layer previews, normalized pointer callbacks, checkerboard backdrop,
/// fit modes (<c>contain</c>/<c>cover</c>/<c>fill</c>), and legacy <see cref="Source"/> image fallback.
/// </summary>
public sealed class PluginLiveCanvas : global::AwAUI.UI.Component, IDisposable
{
    public const int MaxPreviewEdge = 2048;

    private readonly Func<string?, string?> _resolvePath;
    private readonly DispatcherTimer _throttleTimer;
    private global::AwAUI.Graphics.Bitmap? _bitmap;
    private global::AwAUI.Graphics.Bitmap? _fallbackBitmap;
    private string? _lastFallbackSource;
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
    private bool _mounted;
    private int _paintVersion;
    private string? _lastLayersSignature;
    private bool _configured;

    public string? Source { get; set; }
    public float RequestedWidth { get; set; }
    public float RequestedHeight { get; set; }
    public float FallbackMinHeight { get; set; }

    public event Action<double, double, bool>? PointerNormalized;

    internal void ClearPointerListeners() => PointerNormalized = null;

    public PluginLiveCanvas()
        : this(static path => !string.IsNullOrWhiteSpace(path) && File.Exists(path) ? path : null)
    {
    }

    public PluginLiveCanvas(Func<string?, string?> resolvePath)
    {
        _resolvePath = resolvePath ?? throw new ArgumentNullException(nameof(resolvePath));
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
        var nextW = Math.Clamp(width <= 0 ? 800 : width, 1, 16384);
        var nextH = Math.Clamp(height <= 0 ? 600 : height, 1, 16384);
        var nextBg = string.IsNullOrWhiteSpace(backgroundColor) ? "#FFFFFFFF" : backgroundColor;
        var nextFit = string.IsNullOrWhiteSpace(fit) ? "contain" : fit.ToLowerInvariant();
        if (_configured &&
            _logicalWidth == nextW &&
            _logicalHeight == nextH &&
            string.Equals(_backgroundColor, nextBg, StringComparison.Ordinal) &&
            string.Equals(_fit, nextFit, StringComparison.Ordinal) &&
            _showCheckerboard == checkerboard)
        {
            return;
        }
        _configured = true;
        _logicalWidth = nextW;
        _logicalHeight = nextH;
        _backgroundColor = nextBg;
        _fit = nextFit;
        _showCheckerboard = checkerboard;
        ScheduleRender();
    }

    public void SetLayers(JsonElement[] layers)
    {
        var nextLayers = layers ?? [];
        var sig = ComputeLayersSignature(nextLayers);
        if (_lastLayersSignature != null && string.Equals(_lastLayersSignature, sig, StringComparison.Ordinal))
            return;
        _lastLayersSignature = sig;
        _layers = nextLayers;
        if (_layers.Length > 0)
        {
            _fallbackBitmap?.Dispose();
            _fallbackBitmap = null;
            _lastFallbackSource = null;
        }
        ScheduleRender();
    }

    private static string ComputeLayersSignature(JsonElement[] layers)
    {
        if (layers.Length == 0) return string.Empty;
        var sb = new System.Text.StringBuilder(layers.Length * 128);
        for (var i = 0; i < layers.Length; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(layers[i].GetRawText());
        }
        return sb.ToString();
    }

    public void ScheduleRender()
    {
        if (_disposed) return;
        _dirty = true;
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (!_throttleTimer.IsEnabled)
                _throttleTimer.Start();
        }
        else
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && _dirty && !_throttleTimer.IsEnabled)
                    _throttleTimer.Start();
            });
        }
    }

    public void RenderNow()
    {
        if (_disposed) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            _throttleTimer.Stop();
            RenderToBitmap();
        }
        else
        {
            Dispatcher.UIThread.Invoke(() =>
            {
                if (_disposed) return;
                _throttleTimer.Stop();
                RenderToBitmap();
            });
        }
    }

    protected override void OnMount()
    {
        base.OnMount();
        _mounted = true;
        if (!_disposed && _layers.Length > 0 && (_dirty || _bitmap == null))
        {
            // Render the first frame synchronously so mounting or remounting never flashes blank.
            _throttleTimer.Stop();
            RenderToBitmap(notify: false);
        }
    }

    protected override void OnUnmount()
    {
        _mounted = false;
        _throttleTimer.Stop();
        _bitmap?.Dispose();
        _bitmap = null;
        _fallbackBitmap?.Dispose();
        _fallbackBitmap = null;
        _lastFallbackSource = null;
        if (_layers.Length > 0)
            _dirty = true;
        base.OnUnmount();
    }

    private void RenderToBitmap(bool notify = true)
    {
        if (_disposed) return;
        _dirty = false;

        var scale = Math.Min(1.0, Math.Min((double)MaxPreviewEdge / _logicalWidth, (double)MaxPreviewEdge / _logicalHeight));
        var pxW = Math.Max(1, (int)Math.Round(_logicalWidth * scale));
        var pxH = Math.Max(1, (int)Math.Round(_logicalHeight * scale));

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
            catch
            {
                // Isolate bad layer so remaining layers stay visible.
            }
        }
        canvas.Restore();
        canvas.Flush();

        if (_bitmap == null || _bitmap.Width != pxW || _bitmap.Height != pxH)
        {
            _bitmap?.Dispose();
            _bitmap = new global::AwAUI.Graphics.Bitmap(new PixelSize(pxW, pxH), PixelFormat.Bgra8888);
        }

        using var pix = surface.PeekPixels();
        if (pix != null)
        {
            PluginVisualImage.CopySkBgraRowsToAw(pix.GetPixels(), pix.RowBytes, _bitmap, pxW, pxH);
        }
        else
        {
            using var readback = new SKBitmap(info);
            if (surface.ReadPixels(info, readback.GetPixels(), readback.RowBytes, 0, 0))
                PluginVisualImage.CopySkBgraRowsToAw(readback.GetPixels(), readback.RowBytes, _bitmap, pxW, pxH);
        }

        _paintVersion++;
        if (notify && _mounted)
            Invalidate();
    }

    private void EnsureFallbackBitmap()
    {
        if (_layers.Length > 0) return;
        if (string.Equals(_lastFallbackSource, Source, StringComparison.Ordinal)) return;
        _fallbackBitmap?.Dispose();
        _fallbackBitmap = null;
        _lastFallbackSource = Source;
        if (string.IsNullOrWhiteSpace(Source)) return;
        try
        {
            var resolved = Source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                ? Source
                : (_resolvePath(Source) ?? (File.Exists(Source) ? Source : null));
            if (string.IsNullOrWhiteSpace(resolved)) return;
            using var sk = BoundedImageDecoder.DecodeSkiaSource(resolved, MaxPreviewEdge, CancellationToken.None);
            _fallbackBitmap = PluginVisualImage.CopySkToAwBitmap(sk);
            _paintVersion++;
        }
        catch
        {
            _fallbackBitmap = null;
        }
    }

    protected override Node Build()
    {
        EnsureFallbackBitmap();
        var fixedW = RequestedWidth > 0f;
        var fixedH = RequestedHeight > 0f;

        var surface = new DrawingSurface
        {
            Style = fixedW && fixedH
                ? $"width:{RequestedWidth:0.#}px;height:{RequestedHeight:0.#}px;flex-shrink:0;border-radius:8px;background:transparent;"
                : "position:absolute;inset:0;width:100%;height:100%;background:transparent;",
            ClipToBounds = true,
            PaintVersion = _paintVersion,
            Draw = Paint,
            OnPointerDown = e =>
            {
                if (e.Button != PointerButtons.Left) return;
                _dragging = true;
                e.CurrentTarget?.SetPointerCapture(e.PointerId);
                EmitPointer(e, isDrag: false);
                e.StopPropagation();
            },
            OnPointerMove = e =>
            {
                if (!_dragging) return;
                EmitPointer(e, isDrag: true);
                e.StopPropagation();
            },
            OnPointerUp = e =>
            {
                if (!_dragging) return;
                _dragging = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
                e.StopPropagation();
            },
            OnPointerCancel = e =>
            {
                if (!_dragging) return;
                _dragging = false;
                e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
            }
        };

        if (fixedW && fixedH)
            return surface;

        var wCss = fixedW ? $"width:{RequestedWidth:0.#}px;flex-shrink:0;" : "width:100%;min-width:0;";
        var hCss = fixedH
            ? $"height:{RequestedHeight:0.#}px;flex-shrink:0;"
            : $"flex:1;height:100%;min-height:{(FallbackMinHeight > 0f ? $"{FallbackMinHeight:0.#}px" : "0")};";
        return new Div
        {
            Style = $"position:relative;{wCss}{hCss}border-radius:8px;background:transparent;overflow:hidden;",
            Children = { surface }
        };
    }

    private void Paint(DrawingSurfacePaintContext ctx)
    {
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        if (box.Width <= 0f || box.Height <= 0f) return;

        if (_layers.Length > 0 && _bitmap == null && !_disposed)
        {
            _throttleTimer.Stop();
            RenderToBitmap(notify: false);
        }
        var activeBmp = _layers.Length > 0 ? _bitmap : (_bitmap ?? _fallbackBitmap);
        var srcW = _layers.Length > 0 ? _logicalWidth : (activeBmp?.Width ?? _logicalWidth);
        var srcH = _layers.Length > 0 ? _logicalHeight : (activeBmp?.Height ?? _logicalHeight);
        var dest = ComputeDrawRect(box, srcW, srcH, _fit);
        _lastDrawRect = dest;

        if (_showCheckerboard)
            PluginVisualImage.DrawTiledCheckerboard(dc, dest, opaque: true);

        if (activeBmp != null && activeBmp.Width > 0 && activeBmp.Height > 0)
            dc.DrawImage(activeBmp, dest, ImageSampling.Linear, 1f);
    }

    private void EmitPointer(PointerEvent e, bool isDrag)
    {
        if (_lastDrawRect.Width <= 0f || _lastDrawRect.Height <= 0f) return;
        var pos = PluginCurtainHandle.ToLocalPoint(e.CurrentTarget, e.Position);
        var nx = Math.Clamp((pos.X - _lastDrawRect.X) / _lastDrawRect.Width, 0.0, 1.0);
        var ny = Math.Clamp((pos.Y - _lastDrawRect.Y) / _lastDrawRect.Height, 0.0, 1.0);
        PointerNormalized?.Invoke(nx, ny, isDrag);
    }

    private static Rect ComputeDrawRect(Rect bounds, float srcW, float srcH, string fit)
    {
        if (srcW <= 0f || srcH <= 0f) return bounds;
        if (fit == "fill") return bounds;
        var sx = bounds.Width / srcW;
        var sy = bounds.Height / srcH;
        var s = fit == "cover" ? MathF.Max(sx, sy) : MathF.Min(sx, sy);
        var w = srcW * s;
        var h = srcH * s;
        return new Rect(bounds.X + (bounds.Width - w) * 0.5f, bounds.Y + (bounds.Height - h) * 0.5f, w, h);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _throttleTimer.Stop();
        _throttleTimer.Dispose();
        _bitmap?.Dispose();
        _bitmap = null;
        _fallbackBitmap?.Dispose();
        _fallbackBitmap = null;
    }
}
