using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.UI;
using MacExplorer.Styles;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

public enum ShadowPreset
{
    SettingsSurface,
    ControlSurface,
    WorkspacePanelCard,
    PopupGlass,
    SurfaceCard,
    WorkspaceActive,
    Window
}

/// <summary>
/// Renders outer-only cleared-interior 9-slice drop shadows (identical technique to
/// Platforms/MacOS/WindowShadow.mm). Zero shadow pixels are ever drawn beneath the card
/// interior, eliminating black dirty edges around translucent / backdrop-blurred rounded cards.
/// </summary>
public static class OuterShadowSurface
{
    private readonly record struct ShadowLayerSpec(
        float OffsetX,
        float OffsetY,
        float BlurRadius,
        float Spread,
        byte Alpha);

    private readonly record struct SliceCacheKey(
        ShadowPreset Preset,
        bool Dark,
        int RadiusPx);

    private sealed class EightSliceShadow
    {
        public required float Margin { get; init; }
        public required float Corner { get; init; }
        public required global::AwAUI.Graphics.Bitmap TopLeft { get; init; }
        public required global::AwAUI.Graphics.Bitmap Top { get; init; }
        public required global::AwAUI.Graphics.Bitmap TopRight { get; init; }
        public required global::AwAUI.Graphics.Bitmap Left { get; init; }
        public required global::AwAUI.Graphics.Bitmap Right { get; init; }
        public required global::AwAUI.Graphics.Bitmap BottomLeft { get; init; }
        public required global::AwAUI.Graphics.Bitmap Bottom { get; init; }
        public required global::AwAUI.Graphics.Bitmap BottomRight { get; init; }
    }

    private static readonly ConcurrentDictionary<SliceCacheKey, EightSliceShadow> Cache = new();

    private static (ShadowLayerSpec[] Layers, float Margin) GetSpec(ShadowPreset preset, bool dark) => preset switch
    {
        // ThemeTokens.axaml:
        // Light SettingsSurfaceShadow: 0 0 6 0 #14000000, 0 0 1 0 #10000000
        // Dark  SettingsSurfaceShadow: 0 0 8 0 #2E000000
        ShadowPreset.SettingsSurface => dark
            ? ([new(0, 0, 8f, 0f, 0x2E)], 16f)
            : ([new(0, 0, 6f, 0f, 0x14), new(0, 0, 1f, 0f, 0x10)], 14f),

        // Light ControlSurfaceShadow: 0 0 4 0 #16000000, 0 0 1 0 #14000000
        // Dark  ControlSurfaceShadow: 0 0 5 0 #66000000, 0 0 1 0 #24FFFFFF (white rim drawn on card)
        ShadowPreset.ControlSurface => dark
            ? ([new(0, 0, 5f, 0f, 0x66)], 12f)
            : ([new(0, 0, 4f, 0f, 0x16), new(0, 0, 1f, 0f, 0x14)], 10f),

        // Light WorkspacePanelCardShadow: 0 0 6 0 #10000000
        // Dark  WorkspacePanelCardShadow: 0 0 6 0 #24000000 (0.5px rim drawn on card)
        ShadowPreset.WorkspacePanelCard => dark
            ? ([new(0, 0, 6f, 0f, 0x24)], 14f)
            : ([new(0, 0, 6f, 0f, 0x10)], 14f),

        // PopupGlassShadow: 0 2 9 0 #24000000 (Light & Dark)
        ShadowPreset.PopupGlass => ([new(0, 2f, 9f, 0f, 0x24)], 18f),

        // Light SurfaceCardShadow: 0 0 8 -3 #2E000000, 0 0 3 -1 #20000000
        // Dark  SurfaceCardShadow: 0 0 8 -3 #70000000, 0 0 3 -1 #58000000
        ShadowPreset.SurfaceCard => dark
            ? ([new(0, 0, 8f, -3f, 0x70), new(0, 0, 3f, -1f, 0x58)], 14f)
            : ([new(0, 0, 8f, -3f, 0x2E), new(0, 0, 3f, -1f, 0x20)], 14f),

        // Light WorkspaceActiveShadow: 0 0 6 0 #1A000000
        // Dark  WorkspaceActiveShadow: 0 0 6 0 #80000000 (0.5px rim drawn on card)
        ShadowPreset.WorkspaceActive => dark
            ? ([new(0, 0, 6f, 0f, 0x80)], 14f)
            : ([new(0, 0, 6f, 0f, 0x1A)], 14f),

        // WindowShadow.mm: ambient (0, 3, blur 11, alpha 0.24) + contact (0, 1, blur 3, alpha 0.108)
        ShadowPreset.Window => ([new(0, 3f, 11f, 0f, 0x3D), new(0, 1f, 3f, 0f, 0x1B)], 26f),

        _ => ([new(0, 0, 6f, 0f, 0x14)], 14f)
    };

    /// <summary>
    /// Creates an absolute-positioned non-interactive DrawingSurface that renders an outer-only
    /// 8-slice shadow strictly outside the parent's rounded rectangle. Place after the clipped
    /// card body inside a <c>position:relative;overflow:visible</c> host container so backdrop
    /// blur layers never sample the shadow inward.
    /// </summary>
    public static DrawingSurface CreateLayer(
        ShadowPreset preset,
        float cornerRadius = 10f,
        int paintVersion = 0,
        bool? isDarkOverride = null,
        int zIndex = 2)
    {
        var dark = isDarkOverride ?? ThemeStylesheet.IsDark;
        var radiusPx = Math.Max(0, (int)MathF.Round(cornerRadius));
        var (_, margin) = GetSpec(preset, dark);
        var m = margin;
        return new DrawingSurface
        {
            Style = $"position:absolute;left:{-m:0.#}px;top:{-m:0.#}px;right:{-m:0.#}px;bottom:{-m:0.#}px;pointer-events:none;z-index:{zIndex};",
            ClipToBounds = false,
            PaintVersion = paintVersion * 31 + (dark ? 1 : 0) + radiusPx * 7 + (int)preset * 131,
            Draw = ctx => DrawShadow(ctx, preset, dark, radiusPx)
        };
    }

    private static void DrawShadow(
        DrawingSurfacePaintContext ctx,
        ShadowPreset preset,
        bool dark,
        int radiusPx)
    {
        var box = ctx.ContentBox;
        var slices = Cache.GetOrAdd(new SliceCacheKey(preset, dark, radiusPx), static key => BuildSlices(key));
        var m = slices.Margin;
        var c = slices.Corner;
        var w = box.Width;
        var h = box.Height;
        if (w <= c * 0.5f || h <= c * 0.5f)
            return;

        // If the card is smaller than 2*corner - 2*margin, clamp corner smoothly.
        var drawCornerX = MathF.Min(c, w * 0.5f);
        var drawCornerY = MathF.Min(c, h * 0.5f);
        var midW = MathF.Max(0f, w - drawCornerX * 2f);
        var midH = MathF.Max(0f, h - drawCornerY * 2f);
        var rightX = w - drawCornerX;
        var bottomY = h - drawCornerY;
        var dc = ctx.DrawingContext;

        dc.DrawImage(slices.TopLeft, new Rect(0f, 0f, drawCornerX, drawCornerY), ImageSampling.Linear, 1f);
        dc.DrawImage(slices.TopRight, new Rect(rightX, 0f, drawCornerX, drawCornerY), ImageSampling.Linear, 1f);
        dc.DrawImage(slices.BottomLeft, new Rect(0f, bottomY, drawCornerX, drawCornerY), ImageSampling.Linear, 1f);
        dc.DrawImage(slices.BottomRight, new Rect(rightX, bottomY, drawCornerX, drawCornerY), ImageSampling.Linear, 1f);

        if (midW > 0.1f)
        {
            dc.DrawImage(slices.Top, new Rect(drawCornerX, 0f, midW, drawCornerY), ImageSampling.Linear, 1f);
            dc.DrawImage(slices.Bottom, new Rect(drawCornerX, bottomY, midW, drawCornerY), ImageSampling.Linear, 1f);
        }
        if (midH > 0.1f)
        {
            dc.DrawImage(slices.Left, new Rect(0f, drawCornerY, drawCornerX, midH), ImageSampling.Linear, 1f);
            dc.DrawImage(slices.Right, new Rect(rightX, drawCornerY, drawCornerX, midH), ImageSampling.Linear, 1f);
        }
        // Center intentionally skipped: 100% transparent so nothing ever darkens translucent cards.
        _ = m;
    }

    private static EightSliceShadow BuildSlices(SliceCacheKey key)
    {
        var (layers, margin) = GetSpec(key.Preset, key.Dark);
        const int scale = 2; // Crisp HiDPI 2x slices
        var corner = MathF.Ceiling(margin + key.RadiusPx + 2f);
        const float midLogical = 8f;
        var totalLogical = corner * 2f + midLogical;
        var pxW = Math.Max(1, (int)MathF.Round(totalLogical * scale));
        var pxH = pxW;
        var cPx = Math.Max(1, (int)MathF.Round(corner * scale));
        var mPx = Math.Max(1, pxW - cPx * 2);

        var info = new SKImageInfo(pxW, pxH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var full = new SKBitmap(info);
        using (var canvas = new SKCanvas(full))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(scale, scale);

            var body = new SKRect(margin, margin, totalLogical - margin, totalLogical - margin);
            var r = key.RadiusPx;

            foreach (var layer in layers)
            {
                var casterRect = SKRect.Inflate(body, layer.Spread, layer.Spread);
                var casterR = MathF.Max(0f, r + layer.Spread);
                var sigma = MathF.Max(0.25f, layer.BlurRadius * 0.5f);
                using var filter = SKImageFilter.CreateDropShadowOnly(
                    layer.OffsetX, layer.OffsetY, sigma, sigma,
                    new SKColor(0, 0, 0, layer.Alpha));
                using var paint = new SKPaint
                {
                    IsAntialias = true,
                    Color = SKColors.Black,
                    ImageFilter = filter
                };
                canvas.DrawRoundRect(casterRect, casterR, casterR, paint);
            }

            // Erase the entire rounded card interior (+0.35px outward anti-alias cleanup)
            // so ZERO shadow pixels ever touch or darken the 0.5px rim or rounded interior
            // when painted on top at z-index: 2.
            using var clearPaint = new SKPaint
            {
                IsAntialias = true,
                BlendMode = SKBlendMode.Clear
            };
            var clearRect = SKRect.Inflate(body, 0.35f, 0.35f);
            var clearR = MathF.Max(0f, r + 0.35f);
            canvas.DrawRoundRect(clearRect, clearR, clearR, clearPaint);
        }

        return new EightSliceShadow
        {
            Margin = margin,
            Corner = corner,
            TopLeft = SliceToAwBitmap(full, 0, 0, cPx, cPx),
            Top = SliceToAwBitmap(full, cPx, 0, mPx, cPx),
            TopRight = SliceToAwBitmap(full, cPx + mPx, 0, cPx, cPx),
            Left = SliceToAwBitmap(full, 0, cPx, cPx, mPx),
            Right = SliceToAwBitmap(full, cPx + mPx, cPx, cPx, mPx),
            BottomLeft = SliceToAwBitmap(full, 0, cPx + mPx, cPx, cPx),
            Bottom = SliceToAwBitmap(full, cPx, cPx + mPx, mPx, cPx),
            BottomRight = SliceToAwBitmap(full, cPx + mPx, cPx + mPx, cPx, cPx)
        };
    }

    private static global::AwAUI.Graphics.Bitmap SliceToAwBitmap(
        SKBitmap src,
        int x,
        int y,
        int w,
        int h)
    {
        var aw = new global::AwAUI.Graphics.Bitmap(
            new PixelSize(w, h),
            global::AwAUI.Graphics.PixelFormat.Bgra8888);
        var srcBase = src.GetPixels();
        var srcStride = src.RowBytes;
        var rowBytes = w * 4;
        var copyBytes = Math.Min(rowBytes, aw.RowBytes);
        for (var row = 0; row < h; row++)
        {
            var dstSpan = aw.GetRow(row);
            var srcPtr = IntPtr.Add(srcBase, (y + row) * srcStride + x * 4);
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
}
