using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MacExplorer.Styles;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// GPU-accelerated frosted backdrop glass surface using AwAUI DrawingSurface + DrawingContext.DrawBackdrop
/// (blur + tint + 0.5px glass rim), optionally paired with an outer-only cleared-interior
/// <see cref="OuterShadowSurface"/> layer so zero shadow pixels ever darken rounded glass corners.
/// When a background wallpaper is active, non-popup cards (and surfaces opting into
/// <see cref="PreferClampedWallpaper"/>) sample a pre-blurred wallpaper cached with
/// <see cref="SKShaderTileMode.Clamp"/> so edges near window bounds never bleed black.
/// </summary>
public sealed class AwBackdropGlassSurface : global::AwAUI.UI.Component
{
    private static readonly object WallpaperLock = new();
    private static int _wallpaperVersion = -1;
    private static bool _wallpaperDark;
    private static float _wallpaperOpacity = -1f;
    private static global::AwAUI.Graphics.Bitmap? _clampedBlurredWallpaper;
    private static int _clampedW;
    private static int _clampedH;
    private static global::AwAUI.Graphics.Bitmap? _rawWallpaper;
    private static SKBitmap? _rawWallpaperSk;
    private static int _rawW;
    private static int _rawH;

    /// <summary>
    /// Raised whenever the cached wallpaper bitmap changes or clears so mounted
    /// glass surfaces immediately re-sample instead of showing stale/unblurred frames.
    /// </summary>
    public static event Action? WallpaperChanged;

    internal static float LegacyBlurRadiusToSigma(float radius)
        => radius <= 0f ? 0f : 0.288675f * radius + 0.5f;

    internal static float SizeClampedWallpaperSigma(
        bool dark,
        int cacheWidth,
        int cacheHeight,
        float logicalWidth,
        float logicalHeight)
    {
        var sigma = LegacyBlurRadiusToSigma(dark ? 24f : 18f);
        if (logicalWidth <= 0.5f || logicalHeight <= 0.5f || cacheWidth <= 0 || cacheHeight <= 0)
            return MathF.Max(0.25f, sigma);
        var coverScale = MathF.Max(logicalWidth / cacheWidth, logicalHeight / cacheHeight);
        return MathF.Max(0.25f, sigma / MathF.Max(0.01f, coverScale));
    }

    internal sealed class PreparedWallpaperCache(
        global::AwAUI.Graphics.Bitmap rawWallpaper,
        SKBitmap rawWallpaperSk,
        int rawW,
        int rawH,
        global::AwAUI.Graphics.Bitmap clampedBlurredWallpaper,
        int clampedW,
        int clampedH,
        bool dark,
        float opacity) : IDisposable
    {
        private bool _applied;
        private bool _disposed;

        internal global::AwAUI.Graphics.Bitmap RawWallpaper { get; } = rawWallpaper;
        internal SKBitmap RawWallpaperSk { get; } = rawWallpaperSk;
        internal int RawW { get; } = rawW;
        internal int RawH { get; } = rawH;
        internal global::AwAUI.Graphics.Bitmap ClampedBlurredWallpaper { get; } = clampedBlurredWallpaper;
        internal int ClampedW { get; } = clampedW;
        internal int ClampedH { get; } = clampedH;
        internal bool Dark { get; } = dark;
        internal float Opacity { get; } = opacity;

        internal void MarkApplied() => _applied = true;

        public void Dispose()
        {
            if (_disposed || _applied) return;
            _disposed = true;
            RawWallpaper.Dispose();
            RawWallpaperSk.Dispose();
            ClampedBlurredWallpaper.Dispose();
        }
    }

    internal static PreparedWallpaperCache? PrepareClampedWallpaper(
        SKBitmap? decoded,
        bool dark,
        float opacity = 1f,
        float logicalWidth = 0f,
        float logicalHeight = 0f)
    {
        if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            return null;

        var baseColor = dark
            ? new SKColor(0x17, 0x19, 0x1D, 0xFF) // Dark --window-bg
            : new SKColor(0xF3, 0xF4, 0xF6, 0xFF); // Light --window-bg
        var alphaByte = (byte)Math.Clamp((int)MathF.Round(opacity * 255f), 0, 255);

        // Unblurred composited wallpaper (capped at 1920px for crisp HiDPI active-tab continuity).
        const int rawMaxDim = 1920;
        var rawScale = MathF.Min(1f, (float)rawMaxDim / Math.Max(decoded.Width, decoded.Height));
        var rawW = Math.Max(1, (int)MathF.Round(decoded.Width * rawScale));
        var rawH = Math.Max(1, (int)MathF.Round(decoded.Height * rawScale));
        var rawInfo = new SKImageInfo(rawW, rawH, SKColorType.Bgra8888, SKAlphaType.Premul);
        var rawComposited = new SKBitmap(rawInfo);
        using (var c = new SKCanvas(rawComposited))
        {
            c.Clear(baseColor);
            using var imgPaint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(255, 255, 255, alphaByte)
            };
            c.DrawBitmap(decoded, new SKRect(0, 0, rawW, rawH), imgPaint);
        }
        rawComposited.SetImmutable();
        var rawAwBmp = CopyToAwBitmap(rawComposited);

        const int maxDim = 640;
        var scale = MathF.Min(1f, (float)maxDim / Math.Max(decoded.Width, decoded.Height));
        var dstW = Math.Max(1, (int)MathF.Round(decoded.Width * scale));
        var dstH = Math.Max(1, (int)MathF.Round(decoded.Height * scale));
        var info = new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul);

        using var composited = new SKBitmap(info);
        using (var c = new SKCanvas(composited))
        {
            c.Clear(baseColor);
            using var imgPaint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(255, 255, 255, alphaByte)
            };
            c.DrawBitmap(decoded, new SKRect(0, 0, dstW, dstH), imgPaint);
        }

        var sigma = SizeClampedWallpaperSigma(dark, dstW, dstH, logicalWidth, logicalHeight);
        using var blurred = new SKBitmap(info);
        using (var c = new SKCanvas(blurred))
        {
            using var filter = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
            using var paint = new SKPaint { ImageFilter = filter };
            c.DrawBitmap(composited, 0, 0, paint);
        }

        var awBmp = CopyToAwBitmap(blurred);
        return new PreparedWallpaperCache(
            rawAwBmp, rawComposited, rawW, rawH,
            awBmp, dstW, dstH, dark, opacity);
    }

    internal static void ApplyPreparedWallpaper(PreparedWallpaperCache? cache, int version)
    {
        if (cache == null)
        {
            ClearClampedWallpaper();
            return;
        }
        lock (WallpaperLock)
        {
            _rawWallpaper = cache.RawWallpaper;
            _rawWallpaperSk = cache.RawWallpaperSk;
            _rawW = cache.RawW;
            _rawH = cache.RawH;
            _clampedBlurredWallpaper = cache.ClampedBlurredWallpaper;
            _clampedW = cache.ClampedW;
            _clampedH = cache.ClampedH;
            _wallpaperVersion = version;
            _wallpaperDark = cache.Dark;
            _wallpaperOpacity = cache.Opacity;
            cache.MarkApplied();
        }
        WallpaperChanged?.Invoke();
    }

    public static void SetClampedWallpaper(byte[]? imageBytes, int version, bool dark, float opacity = 1f,
        float logicalWidth = 0f, float logicalHeight = 0f)
    {
        if (imageBytes == null || imageBytes.Length == 0)
        {
            ClearClampedWallpaper();
            return;
        }

        lock (WallpaperLock)
        {
            if (_clampedBlurredWallpaper != null
                && _rawWallpaper != null
                && _wallpaperVersion == version
                && _wallpaperDark == dark
                && MathF.Abs(_wallpaperOpacity - opacity) < 0.005f)
            {
                return;
            }
        }

        try
        {
            using var decoded = SKBitmap.Decode(imageBytes);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
                return;
            using var prepared = PrepareClampedWallpaper(decoded, dark, opacity, logicalWidth, logicalHeight);
            if (prepared != null)
                ApplyPreparedWallpaper(prepared, version);
        }
        catch
        {
            // Keep existing fallback on decode failure.
        }
    }

    public static void ClearClampedWallpaper()
    {
        lock (WallpaperLock)
        {
            if (_clampedBlurredWallpaper == null && _rawWallpaper == null && _wallpaperVersion == -1)
                return;
            _clampedBlurredWallpaper = null;
            _clampedW = 0;
            _clampedH = 0;
            _rawWallpaper = null;
            _rawWallpaperSk = null;
            _rawW = 0;
            _rawH = 0;
            _wallpaperVersion = -1;
            _wallpaperOpacity = -1f;
        }
        WallpaperChanged?.Invoke();
    }

    public static (global::AwAUI.Graphics.Bitmap? Bitmap, int Width, int Height, int Version) GetRawWallpaperBitmap()
    {
        lock (WallpaperLock)
        {
            return (_rawWallpaper, _rawW, _rawH, _wallpaperVersion);
        }
    }

    public static (SKBitmap? Bitmap, int Width, int Height, int Version) GetRawWallpaperSkBitmap()
    {
        lock (WallpaperLock)
        {
            return (_rawWallpaperSk, _rawW, _rawH, _wallpaperVersion);
        }
    }

    private static (global::AwAUI.Graphics.Bitmap? Bitmap, int Width, int Height, int Version) GetClampedWallpaper()
    {
        lock (WallpaperLock)
        {
            return (_clampedBlurredWallpaper, _clampedW, _clampedH, _wallpaperVersion);
        }
    }

    private static global::AwAUI.Graphics.Bitmap CopyToAwBitmap(SKBitmap src)
    {
        var w = src.Width;
        var h = src.Height;
        var aw = new global::AwAUI.Graphics.Bitmap(
            new global::AwAUI.PixelSize(w, h),
            global::AwAUI.Graphics.PixelFormat.Bgra8888);
        var srcBase = src.GetPixels();
        var srcStride = src.RowBytes;
        var rowBytes = w * 4;
        var copyBytes = Math.Min(rowBytes, aw.RowBytes);
        for (var row = 0; row < h; row++)
        {
            var dstSpan = aw.GetRow(row);
            var srcPtr = IntPtr.Add(srcBase, row * srcStride);
            unsafe
            {
                Buffer.MemoryCopy(
                    (void*)srcPtr,
                    Unsafe.AsPointer(ref MemoryMarshal.GetReference(dstSpan)),
                    dstSpan.Length,
                    copyBytes);
            }
        }
        aw.Invalidate();
        return aw;
    }

    private float _blurRadius = 18f;
    private bool _hasCustomBlur;
    private readonly global::AwAUI.UI.Ref<global::AwAUI.UI.Element> _clipHostRef = new();

    public float CornerRadius { get; set; } = 10f;

    public float BlurRadius
    {
        get => _blurRadius;
        set
        {
            _blurRadius = value;
            _hasCustomBlur = true;
        }
    }

    public bool IsPopupGlass { get; set; }
    public bool ForceLiveBlur { get; set; }
    public bool PreferClampedWallpaper { get; set; }
    public bool LeftCornersOnly { get; set; }
    public int ExternalPaintVersion { get; set; }
    public ShadowPreset? OuterShadow { get; set; }
    public float RimThickness { get; set; } = 0.5f;
    public bool DrawRim { get; set; } = true;
    public global::AwAUI.Color? TintColor { get; set; }
    public global::AwAUI.Color? RimColor { get; set; }
    public global::AwAUI.UI.Node? Child { get; set; }
    public string? InlineStyle { get; set; }
    public string? ContentStyle { get; set; }

    private int _paintVersion;
    private bool _pendingLayoutRefresh;
    private bool _hasValidPaintBounds;
    private global::AwAUI.Size _lastContentBox;
    private global::AwAUI.Rect _lastHostRect;
    private global::AwAUI.Size _lastViewport;
    private readonly Action<bool> _themeHandler;
    private readonly Action _wallpaperHandler;

    public AwBackdropGlassSurface()
    {
        _themeHandler = _ =>
        {
            _paintVersion++;
            Invalidate();
        };
        _wallpaperHandler = () =>
            global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (!IsMounted) return;
                _paintVersion++;
                Invalidate();
            });
    }

    private void SchedulePostLayoutRefresh()
    {
        if (_pendingLayoutRefresh || !IsMounted) return;
        _pendingLayoutRefresh = true;
        global::Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            _pendingLayoutRefresh = false;
            if (!IsMounted) return;
            var hostRect = _clipHostRef.Current?.GetBoundingClientRect() ?? default;
            var viewport = Root?.ViewportSize ?? default;
            var becameValid = !_hasValidPaintBounds && hostRect.Width > 0.5f && hostRect.Height > 0.5f && viewport.Width > 1f && viewport.Height > 1f;
            var moved = hostRect.Width > 0.5f && hostRect.Height > 0.5f &&
                (MathF.Abs(hostRect.X - _lastHostRect.X) > 0.5f
                 || MathF.Abs(hostRect.Y - _lastHostRect.Y) > 0.5f
                 || MathF.Abs(hostRect.Width - _lastHostRect.Width) > 0.5f
                 || MathF.Abs(hostRect.Height - _lastHostRect.Height) > 0.5f);
            var vpChanged = viewport.Width > 1f && viewport.Height > 1f &&
                (MathF.Abs(viewport.Width - _lastViewport.Width) > 0.5f
                 || MathF.Abs(viewport.Height - _lastViewport.Height) > 0.5f);
            if (becameValid || moved || vpChanged)
            {
                _paintVersion++;
                Invalidate();
            }
        }, global::Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void HandleContentBoxChanged(global::AwAUI.Rect box, float scale)
    {
        _ = scale;
        if (!IsMounted) return;
        if (MathF.Abs(box.Width - _lastContentBox.Width) > 0.5f
            || MathF.Abs(box.Height - _lastContentBox.Height) > 0.5f)
        {
            _lastContentBox = box.Size;
            _paintVersion++;
            Invalidate();
        }
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is AwBackdropGlassSurface;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not AwBackdropGlassSurface o) return false;
        return MathF.Abs(CornerRadius - o.CornerRadius) < 0.01f
            && _hasCustomBlur == o._hasCustomBlur
            && MathF.Abs(_blurRadius - o._blurRadius) < 0.01f
            && IsPopupGlass == o.IsPopupGlass
            && ForceLiveBlur == o.ForceLiveBlur
            && PreferClampedWallpaper == o.PreferClampedWallpaper
            && LeftCornersOnly == o.LeftCornersOnly
            && ExternalPaintVersion == o.ExternalPaintVersion
            && OuterShadow == o.OuterShadow
            && MathF.Abs(RimThickness - o.RimThickness) < 0.01f
            && DrawRim == o.DrawRim
            && Nullable.Equals(TintColor, o.TintColor)
            && Nullable.Equals(RimColor, o.RimColor)
            && string.Equals(InlineStyle, o.InlineStyle, StringComparison.Ordinal)
            && string.Equals(ContentStyle, o.ContentStyle, StringComparison.Ordinal)
            && ReferenceEquals(Child, o.Child);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not AwBackdropGlassSurface o) return;
        CornerRadius = o.CornerRadius;
        _blurRadius = o._blurRadius;
        _hasCustomBlur = o._hasCustomBlur;
        IsPopupGlass = o.IsPopupGlass;
        ForceLiveBlur = o.ForceLiveBlur;
        PreferClampedWallpaper = o.PreferClampedWallpaper;
        LeftCornersOnly = o.LeftCornersOnly;
        ExternalPaintVersion = o.ExternalPaintVersion;
        OuterShadow = o.OuterShadow;
        RimThickness = o.RimThickness;
        DrawRim = o.DrawRim;
        TintColor = o.TintColor;
        RimColor = o.RimColor;
        Child = o.Child;
        InlineStyle = o.InlineStyle;
        ContentStyle = o.ContentStyle;
        _paintVersion++;
        if (IsMounted) Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeHandler;
        WallpaperChanged += _wallpaperHandler;
        SchedulePostLayoutRefresh();
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeHandler;
        WallpaperChanged -= _wallpaperHandler;
        _pendingLayoutRefresh = false;
        base.OnUnmount();
    }

    protected override global::AwAUI.UI.Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var radius = Math.Max(0f, CornerRadius);
        var effectiveBlur = Math.Max(0f, _hasCustomBlur ? _blurRadius : (dark ? 24f : 18f));
        var isPopup = IsPopupGlass;
        var forceLiveBlur = ForceLiveBlur;
        var preferClamped = PreferClampedWallpaper;
        var leftCornersOnly = LeftCornersOnly;
        var externalPaintVersion = ExternalPaintVersion;
        var tintOverride = TintColor;
        var rimOverride = RimColor;
        var rimThickness = Math.Max(0f, RimThickness);
        var drawRim = DrawRim;
        var extra = string.IsNullOrEmpty(InlineStyle) ? "" : InlineStyle;
        var contentExtra = string.IsNullOrEmpty(ContentStyle) ? "" : ContentStyle;
        var overflowMode = OuterShadow.HasValue ? "visible" : "hidden";
        var (_, _, _, wpVer) = GetClampedWallpaper();
        var borderRadiusCss = leftCornersOnly
            ? $"{radius:0.#}px 0 0 {radius:0.#}px"
            : $"{radius:0.#}px";

        var root = new global::AwAUI.UI.Div
        {
            Style = $"position:relative;border-radius:{borderRadiusCss};overflow:{overflowMode};display:flex;flex-direction:column;{extra}"
        };

        var clipHost = new global::AwAUI.UI.Div
        {
            Ref = _clipHostRef,
            Style = $"position:relative;z-index:1;flex:1;min-height:0;min-width:0;width:100%;height:100%;border-radius:{borderRadiusCss};overflow:hidden;display:flex;flex-direction:column;"
        };

        var paintKey = _paintVersion * 37
            + externalPaintVersion * 67
            + (dark ? 1 : 0)
            + (themed ? 2 : 0)
            + (forceLiveBlur ? 4 : 0)
            + (isPopup ? 8 : 0)
            + (drawRim ? 16 : 0)
            + (preferClamped ? 32 : 0)
            + (leftCornersOnly ? 64 : 0)
            + wpVer * 53
            + (int)MathF.Round(effectiveBlur * 10f) * 31
            + (int)MathF.Round(radius * 10f) * 13;

        clipHost.Children.Add(new global::AwAUI.UI.DrawingSurface
        {
            Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;z-index:0;",
            ClipToBounds = false,
            PaintVersion = paintKey,
            OnContentBoxChanged = HandleContentBoxChanged,
            Draw = ctx => PaintGlass(ctx, this, _clipHostRef, Root?.ViewportSize ?? default, radius, leftCornersOnly, effectiveBlur, isPopup, forceLiveBlur, preferClamped, tintOverride, rimOverride, rimThickness, drawRim)
        });

        if (Child != null)
        {
            var contentWrap = new global::AwAUI.UI.Div
            {
                Style = $"position:relative;z-index:1;flex:1;min-height:0;min-width:0;width:100%;height:100%;display:flex;flex-direction:column;{contentExtra}"
            };
            contentWrap.Children.Add(Child);
            clipHost.Children.Add(contentWrap);
        }

        root.Children.Add(clipHost);

        if (OuterShadow is { } shadowPreset)
        {
            root.Children.Add(OuterShadowSurface.CreateLayer(shadowPreset, radius, _paintVersion, dark, zIndex: 2));
        }

        return root;
    }

    public static global::AwAUI.UI.Div CreatePopupHost(
        global::AwAUI.UI.Node child,
        string hostStyle,
        float cornerRadius = 12f,
        bool? isDarkOverride = null)
    {
        var dark = isDarkOverride ?? ThemeStylesheet.IsDark;
        var host = new global::AwAUI.UI.Div
        {
            Style = $"{hostStyle}overflow:visible;",
            OnClick = e => e.StopPropagation()
        };
        host.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = cornerRadius,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            InlineStyle = "width:100%;",
            Child = child
        });
        return host;
    }

    private static void PaintGlass(
        global::AwAUI.UI.DrawingSurfacePaintContext ctx,
        AwBackdropGlassSurface owner,
        global::AwAUI.UI.Ref<global::AwAUI.UI.Element> clipHostRef,
        global::AwAUI.Size viewport,
        float radius,
        bool leftCornersOnly,
        float blur,
        bool isPopup,
        bool forceLiveBlur,
        bool preferClamped,
        global::AwAUI.Color? tintOverride,
        global::AwAUI.Color? rimOverride,
        float rimThickness,
        bool drawRim)
    {
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        if (box.Width <= 0.5f || box.Height <= 0.5f)
        {
            owner._hasValidPaintBounds = false;
            owner.SchedulePostLayoutRefresh();
            return;
        }

        var hostEl = clipHostRef.Current;
        var hostRect = hostEl?.GetBoundingClientRect() ?? default;
        var hasBounds = hostRect.Width > 0.5f && hostRect.Height > 0.5f && viewport.Width > 1f && viewport.Height > 1f;
        owner._lastContentBox = box.Size;
        if (hasBounds)
        {
            owner._hasValidPaintBounds = true;
            owner._lastHostRect = hostRect;
            owner._lastViewport = viewport;
        }
        else
        {
            owner._hasValidPaintBounds = false;
            owner.SchedulePostLayoutRefresh();
        }

        var dark = ThemeStylesheet.IsDark;
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var rect = new global::AwAUI.Rect(0f, 0f, box.Width, box.Height);
        var shape = leftCornersOnly
            ? new global::AwAUI.RoundRect(rect, radius, 0f, 0f, radius)
            : new global::AwAUI.RoundRect(rect, radius);

        if ((themed || forceLiveBlur) && blur > 0.1f)
        {
            var drewClamped = false;
            if (themed && (preferClamped || (!isPopup && !forceLiveBlur)))
            {
                var (wpBmp, wpW, wpH, _) = GetClampedWallpaper();
                if (wpBmp != null && wpW > 0 && wpH > 0 && hasBounds)
                {
                    // Match position:fixed;inset:0;object-fit:cover wallpaper alignment in window space.
                    var scale = MathF.Max(viewport.Width / wpW, viewport.Height / wpH);
                    var drawW = wpW * scale;
                    var drawH = wpH * scale;
                    var offsetX = (viewport.Width - drawW) * 0.5f - hostRect.X;
                    var offsetY = (viewport.Height - drawH) * 0.5f - hostRect.Y;

                    dc.Save();
                    dc.ClipRoundRect(in shape, true);
                    dc.DrawImage(
                        wpBmp,
                        new global::AwAUI.Rect(offsetX, offsetY, drawW, drawH),
                        global::AwAUI.Graphics.ImageSampling.Linear,
                        1f);
                    dc.Restore();
                    drewClamped = true;
                }
            }

            if (!drewClamped)
            {
                var baseSigma = MathF.Max(0.5f, LegacyBlurRadiusToSigma(blur));
                var sigmaX = baseSigma;
                var sigmaY = baseSigma;
                if (hasBounds && isPopup)
                {
                    var distX = MathF.Min(hostRect.Left, viewport.Width - hostRect.Right);
                    var distY = MathF.Min(hostRect.Top, viewport.Height - hostRect.Bottom);
                    if (distX < baseSigma * 2.5f)
                        sigmaX = MathF.Min(baseSigma, MathF.Max(1.5f, distX * 0.42f));
                    if (distY < baseSigma * 2.5f)
                        sigmaY = MathF.Min(baseSigma, MathF.Max(1.5f, distY * 0.42f));
                }
                var filter = new global::AwAUI.Graphics.Filter(
                    new global::AwAUI.Graphics.FilterOperation[]
                    {
                        new global::AwAUI.Graphics.BlurFilterOperation(sigmaX, sigmaY)
                    });
                dc.DrawBackdrop(in shape, filter, 1f);
            }

            var tint = tintOverride ?? (isPopup
                ? (dark
                    ? global::AwAUI.Color.FromRgba(48, 48, 47, 204)    // Dark PopupGlassColor #CC30302F
                    : global::AwAUI.Color.FromRgba(255, 255, 255, 102)) // Light PopupGlassColor #66FFFFFF
                : (dark
                    ? global::AwAUI.Color.FromRgba(36, 39, 46, 184)    // Dark ThemedCardGlassColor #B824272E
                    : global::AwAUI.Color.FromRgba(255, 255, 255, 61))); // Light ThemedCardGlassColor #3DFFFFFF
            dc.FillRoundRect(in shape, tint);

            if (drawRim && rimThickness > 0f)
            {
                var rim = rimOverride ?? (dark
                    ? global::AwAUI.Color.FromRgba(255, 255, 255, 26)   // #1AFFFFFF
                    : global::AwAUI.Color.FromRgba(255, 255, 255, 128)); // #80FFFFFF
                var half = rimThickness * 0.5f;
                var rimRect = new global::AwAUI.Rect(
                    half,
                    half,
                    Math.Max(0f, box.Width - rimThickness),
                    Math.Max(0f, box.Height - rimThickness));
                var rimR = Math.Max(0f, radius - half);
                var rimShape = leftCornersOnly
                    ? new global::AwAUI.RoundRect(rimRect, rimR, 0f, 0f, rimR)
                    : new global::AwAUI.RoundRect(rimRect, rimR);
                dc.StrokeRoundRect(in rimShape, rim, new global::AwAUI.Graphics.Stroke(rimThickness));
            }
            return;
        }

        // Solid/translucent fallback when themed backdrop is disabled and live blur is not forced.
        var fallbackFill = tintOverride ?? (dark
            ? global::AwAUI.Color.FromRgb(34, 37, 44)     // Dark HomeCardBrush #22252C
            : global::AwAUI.Color.FromRgb(247, 248, 250)); // Light HomeCardBrush #F7F8FA
        dc.FillRoundRect(in shape, fallbackFill);

        if (drawRim && rimThickness > 0f && (rimOverride.HasValue || isPopup))
        {
            var rim = rimOverride ?? (dark
                ? global::AwAUI.Color.FromRgba(255, 255, 255, 26)
                : global::AwAUI.Color.FromRgba(255, 255, 255, 128));
            var half = rimThickness * 0.5f;
            var rimRect = new global::AwAUI.Rect(
                half,
                half,
                Math.Max(0f, box.Width - rimThickness),
                Math.Max(0f, box.Height - rimThickness));
            var rimR = Math.Max(0f, radius - half);
            var rimShape = leftCornersOnly
                ? new global::AwAUI.RoundRect(rimRect, rimR, 0f, 0f, rimR)
                : new global::AwAUI.RoundRect(rimRect, rimR);
            dc.StrokeRoundRect(in rimShape, rim, new global::AwAUI.Graphics.Stroke(rimThickness));
        }
    }
}
