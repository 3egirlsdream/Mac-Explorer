using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using MacExplorer.Controls;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Exact SkiaSharp 3D frosted PP portfolio folder renderer ported verbatim from
/// <c>Controls/FrostedFolderControl.cs</c>. Shares the same 4x4 perspective projection,
/// dual shadows, staggered 3-card fan-out, real-time downsampled Gaussian backdrop blur,
/// Perlin noise micro-grain, specular sheen, left spine crease, twin metallic rivets,
/// and cubic-bezier hover animation timing.
/// </summary>
public static class FrostedFolderRenderer
{
    private const double StageAspect = 0.82;
    private const double PerspectiveDistance = 950.0;
    private const float IconCanvasSize = 213f;
    private const float IconFolderWidth = 200f;

    /// <summary>Generous bleed ratios matching FrostedFolderControl so expanded cards, flap, and shadows never clip.</summary>
    public const float LiveBleedLeft = 0.22f;
    public const float LiveBleedTop = 0.28f;
    public const float LiveBleedRight = 0.38f;
    public const float LiveBleedBottom = 0.24f;

    private static readonly Lazy<SKImage?> CachedGrainImage = new(CreateGrainTexture);
    private static readonly Lazy<SKShader?> CachedGrainShader = new(() =>
        CachedGrainImage.Value?.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat));
    private static readonly SKColorFilter Saturation115Filter = SKColorFilter.CreateColorMatrix(CreateSaturationMatrix(1.15f));
    private static readonly SKPathEffect DashedBackStitch = SKPathEffect.CreateDash([3.5f, 3f], 0);
    private static readonly Lazy<SKTypeface> FlapLabelTypeface = new(CreateFlapLabelTypeface);
    private static readonly ConditionalWeakTable<Bitmap, SKImage> BitmapImageCache = new();
    private static readonly ConcurrentDictionary<(int Size, FrostedFolderTheme Theme), byte[]> PngCache = new();

    /// <summary>
    /// Backwards-compatible cached resting PNG renderer delegating to <see cref="RenderIconPng"/>.
    /// </summary>
    public static byte[] RenderPng(int size, FrostedFolderTheme theme = FrostedFolderTheme.Warm)
    {
        size = Math.Clamp(size, 16, 1024);
        return PngCache.GetOrAdd((size, theme), static key => RenderIconPng(key.Size, theme: key.Theme));
    }

    /// <summary>
    /// Backwards-compatible resting image renderer delegating to <see cref="RenderIconImage"/>.
    /// </summary>
    public static SKImage RenderImage(
        int size,
        IEnumerable<FrostedFolderCard>? cards = null,
        SKImage? badgeImage = null,
        FrostedFolderTheme theme = FrostedFolderTheme.Warm)
    {
        var cardList = cards as IReadOnlyList<FrostedFolderCard> ?? cards?.ToArray();
        return RenderIconImage(size, cardList, default, default, theme);
    }

    /// <summary>
    /// Renders the folder icon PNG using the exact same drawing path as the live Avalonia control.
    /// Cards are ordered front to back.
    /// </summary>
    public static byte[] RenderIconPng(
        int pixels,
        IReadOnlyList<FrostedFolderCard>? cards = null,
        CancellationToken token = default,
        FrostedFolderPose pose = default,
        FrostedFolderTheme theme = FrostedFolderTheme.Warm)
    {
        using var image = RenderIconImage(pixels, cards, token, pose, theme);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        token.ThrowIfCancellationRequested();
        return data.ToArray();
    }

    /// <summary>
    /// Renders the folder icon as an <see cref="SKImage"/> at the specified hover pose.
    /// </summary>
    public static SKImage RenderIconImage(
        int pixels,
        IReadOnlyList<FrostedFolderCard>? cards = null,
        CancellationToken token = default,
        FrostedFolderPose pose = default,
        FrostedFolderTheme theme = FrostedFolderTheme.Warm)
    {
        token.ThrowIfCancellationRequested();
        pixels = Math.Clamp(pixels, 16, 1024);
        using var surface = SKSurface.Create(new SKImageInfo(pixels, pixels, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Unable to allocate folder icon surface.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(pixels / IconCanvasSize);
        new FolderDrawer(IconState(cards, pose, theme)).Draw(canvas, surface);
        token.ThrowIfCancellationRequested();
        canvas.Flush();
        return surface.Snapshot();
    }

    /// <summary>
    /// Renders the folder icon into an oversized bleed surface so lifted top cards,
    /// fanned right cards, hinged front flap, and soft drop shadows never clip at any pose.
    /// </summary>
    public static SKImage RenderLiveIconImage(
        int iconPixels,
        IReadOnlyList<FrostedFolderCard>? cards = null,
        CancellationToken token = default,
        FrostedFolderPose pose = default,
        FrostedFolderTheme theme = FrostedFolderTheme.Warm)
    {
        token.ThrowIfCancellationRequested();
        iconPixels = Math.Clamp(iconPixels, 16, 1024);
        var width = (int)Math.Ceiling(iconPixels * (1f + LiveBleedLeft + LiveBleedRight));
        var height = (int)Math.Ceiling(iconPixels * (1f + LiveBleedTop + LiveBleedBottom));
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul))
            ?? throw new InvalidOperationException("Unable to allocate live folder icon surface.");
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(iconPixels / IconCanvasSize);
        canvas.Translate(IconCanvasSize * LiveBleedLeft, IconCanvasSize * LiveBleedTop);
        new FolderDrawer(IconState(cards, pose, theme)).Draw(canvas, surface);
        token.ThrowIfCancellationRequested();
        canvas.Flush();
        return surface.Snapshot();
    }

    private static FolderRenderState IconState(
        IReadOnlyList<FrostedFolderCard>? cards,
        FrostedFolderPose pose,
        FrostedFolderTheme theme)
    {
        var folderHeight = IconFolderWidth * (float)StageAspect;
        // Align the resting folder's top and bottom edges with the 28/32 file-icon visual box (centred vertically).
        var left = (IconCanvasSize - IconFolderWidth) * 0.5f - 4.4f;
        var top = (IconCanvasSize - folderHeight) * 0.5f + 0.3f;
        var item = new FrostedFolderItem
        {
            Id = string.Empty,
            Name = string.Empty,
            Subtitle = string.Empty,
            Code = string.Empty,
            Cards = cards ?? []
        };
        return new FolderRenderState(
            StageRect: new SKRect(left, top, left + IconFolderWidth, top + folderHeight),
            Palette: FrostedFolderPalette.ForTheme(theme),
            Item: item,
            BlurAmount: 11f,
            Spread: 1f,
            FolderPose: pose.Folder,
            ViewTilt: 1,
            Card1: pose.Card1,
            Card2: pose.Card2,
            Card3: pose.Card3,
            Flap: pose.Flap,
            HideMissingCards: true);
    }

    /// <summary>Hover open/close timing shared with the live control: flap and cards with 25/45ms stagger.</summary>
    public class HoverMotion
    {
        private readonly AnimatedChannel folder = new(0, 460);
        private readonly AnimatedChannel card1 = new(0, 420);
        private readonly AnimatedChannel card2 = new(0, 420);
        private readonly AnimatedChannel card3 = new(0, 420);
        private readonly AnimatedChannel flap = new(0, 420);

        public bool IsExpanded { get; private set; }
        public FrostedFolderPose Pose => new((float)folder.Value, (float)card1.Value, (float)card2.Value, (float)card3.Value, (float)flap.Value);
        public bool IsSettled => folder.IsSettled && card1.IsSettled && card2.IsSettled && card3.IsSettled && flap.IsSettled;
        public bool IsAtRest => !IsExpanded && IsSettled;

        public void SetExpanded(bool expanded, bool snap)
        {
            IsExpanded = expanded;
            var target = expanded ? 1.0 : 0.0;
            if (snap)
            {
                folder.Snap(target);
                card1.Snap(target);
                card2.Snap(target);
                card3.Snap(target);
                flap.Snap(target);
                return;
            }
            folder.SetTarget(target, 0);
            card1.SetTarget(target, 0);
            card2.SetTarget(target, expanded ? 25 : 0);
            card3.SetTarget(target, expanded ? 45 : 0);
            flap.SetTarget(target, 0);
        }

        public void Advance(double dtMs)
        {
            folder.Advance(dtMs);
            card1.Advance(dtMs);
            card2.Advance(dtMs);
            card3.Advance(dtMs);
            flap.Advance(dtMs);
        }
    }

    private readonly record struct FolderRenderState(
        SKRect StageRect,
        FrostedFolderPalette Palette,
        FrostedFolderItem? Item,
        float BlurAmount,
        float Spread,
        float FolderPose,
        float ViewTilt,
        float Card1,
        float Card2,
        float Card3,
        float Flap,
        bool HideMissingCards);

    private readonly struct FolderDrawer(FolderRenderState s)
    {
        public void Draw(SKCanvas canvas, SKSurface? surface)
        {
            var saveRoot = canvas.Save();
            try
            {
                DrawFolder3D(canvas, surface);
            }
            finally
            {
                canvas.RestoreToCount(saveRoot);
            }
        }

        private void DrawFolder3D(SKCanvas canvas, SKSurface? surface)
        {
            var stage = s.StageRect;
            var w = stage.Width;
            var h = stage.Height;
            var cx = w * 0.5;
            var cy = h * 0.5;

            // Perspective projection centered at the folder stage center (950px)
            var persp = Mat4.Translate(stage.Left + cx, stage.Top + cy, 0)
                      * Mat4.Perspective(PerspectiveDistance)
                      * Mat4.Translate(-cx, -cy, 0);

            // Folder container 3D pose: smoothly blends flat <-> tilted and tilted hover lift
            var tilt = s.ViewTilt;
            var pose = s.FolderPose;
            var rx = tilt * Lerp(12.0, 8.0, pose);
            var ry = tilt * Lerp(-14.0, -8.0, pose);
            var rz = tilt * Lerp(-5.0, -2.0, pose);
            var ty = tilt * Lerp(0.0, -4.0, pose);

            var folderTransform = Mat4.Translate(cx, cy, 0)
                                * Mat4.RotateX(rx)
                                * Mat4.RotateY(ry)
                                * Mat4.RotateZ(rz)
                                * Mat4.Translate(0, ty, 0)
                                * Mat4.Translate(-cx, -cy, 0);

            var folderMvp = persp * folderTransform;

            // Layer 1: Semi-transparent Frosted PP Back Plate (z=1)
            DrawBackPlate(canvas, folderMvp.ToProjectiveSkMatrix(), w, h);

            // Layer 2: Three overlapping preview cards (z=2..4, back to front)
            var cards = s.Item?.Cards;
            var cardW = w * 0.68f;
            var cardH = h * 0.82f;
            var cardLeft = w * 0.22f;
            var cardTop = h * 0.09f;

            // Card 3 (back, index 2)
            DrawCard(canvas, folderMvp, cardLeft, cardTop, cardW, cardH,
                card: cards is { Count: > 2 } ? cards[2] : null,
                progress: s.Card3,
                restTxPct: 0.08, restTyPct: 0.01, restRot: 3.5, restScale: 0.95,
                hoverTxPct: 0.28 * s.Spread, hoverTyPct: -0.10 * s.Spread, hoverTz: 2.0, hoverRot: 17.0 * s.Spread, hoverScale: 1.00,
                hoverShadowY: 14f, hoverShadowBlur: 24f, hoverShadowAlpha: 51);

            // Card 2 (middle, index 1)
            DrawCard(canvas, folderMvp, cardLeft, cardTop, cardW, cardH,
                card: cards is { Count: > 1 } ? cards[1] : null,
                progress: s.Card2,
                restTxPct: 0.03, restTyPct: 0.00, restRot: 1.0, restScale: 0.97,
                hoverTxPct: 0.12 * s.Spread, hoverTyPct: -0.22 * s.Spread, hoverTz: 8.0, hoverRot: 4.0 * s.Spread, hoverScale: 1.02,
                hoverShadowY: 16f, hoverShadowBlur: 26f, hoverShadowAlpha: 56);

            // Card 1 (front, index 0)
            DrawCard(canvas, folderMvp, cardLeft, cardTop, cardW, cardH,
                card: cards is { Count: > 0 } ? cards[0] : null,
                progress: s.Card1,
                restTxPct: -0.04, restTyPct: 0.01, restRot: -1.5, restScale: 1.00,
                hoverTxPct: -0.10 * s.Spread, hoverTyPct: -0.18 * s.Spread, hoverTz: 14.0, hoverRot: -11.0 * s.Spread, hoverScale: 1.03,
                hoverShadowY: 18f, hoverShadowBlur: 28f, hoverShadowAlpha: 61);

            // Layer 3: Front Frosted PP Flap (z=10, hinged on left center)
            var flapW = w * 0.60f;
            var flapH = h;
            var flapAngle = -26.0 * s.Spread * s.Flap;
            var flapTz = 6.0 * s.Flap;

            var flapLocal = Mat4.Translate(0, flapH * 0.5, 0)
                          * Mat4.RotateY(flapAngle)
                          * Mat4.Translate(0, 0, flapTz)
                          * Mat4.Translate(0, -flapH * 0.5, 0);

            var flapMvp = folderMvp * flapLocal;
            DrawFrontFlap(canvas, surface, flapMvp.ToProjectiveSkMatrix(), flapW, flapH);
        }

        private void DrawBackPlate(SKCanvas canvas, SKMatrix homography, float w, float h)
        {
            var save = canvas.Save();
            try
            {
                canvas.Concat(in homography);
                var rect = new SKRect(0, 0, w, h);
                const float radius = 14f;

                // Interpolated outer dual drop shadows
                var mainShadow = LerpShadow(s.Palette.BackShadowMainRest, s.Palette.BackShadowMainHover, s.FolderPose);
                var contactShadow = LerpShadow(s.Palette.BackShadowContactRest, s.Palette.BackShadowContactHover, s.FolderPose);
                DrawRoundRectDropShadow(canvas, rect, radius, mainShadow);
                DrawRoundRectDropShadow(canvas, rect, radius, contactShadow);

                // Semi-transparent PP back gradient (145deg)
                var (gStart, gEnd) = CssGradientPoints(rect, 145f);
                using (var bgPaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                    Shader = SKShader.CreateLinearGradient(gStart, gEnd,
                        [s.Palette.BackGradientStart, s.Palette.BackGradientEnd], SKShaderTileMode.Clamp)
                })
                {
                    canvas.DrawRoundRect(rect, radius, radius, bgPaint);
                }

                // Inner bevels + dashed embossed border clipped inside the back plate
                var innerClip = canvas.Save();
                using (var rrect = new SKRoundRect(rect, radius))
                    canvas.ClipRoundRect(rrect, antialias: true);

                // Top 1px white inset highlight (0.7 -> 0.85 on hover)
                var topAlpha = (byte)Math.Round(Lerp(178.5, 216.75, s.FolderPose));
                using (var topHighlight = new SKPaint { Color = new SKColor(255, 255, 255, topAlpha), IsAntialias = true, StrokeWidth = 1f })
                    canvas.DrawLine(radius * 0.5f, 0.75f, w - radius * 0.5f, 0.75f, topHighlight);

                // Bottom 1px subtle dark inset shadow
                using (var bottomShade = new SKPaint { Color = new SKColor(0, 0, 0, 13), IsAntialias = true, StrokeWidth = 1f })
                    canvas.DrawLine(radius * 0.5f, h - 0.75f, w - radius * 0.5f, h - 0.75f, bottomShade);

                // Dashed embossed inner stitch line (inset 4px, radius 10px)
                var dashRect = new SKRect(4.5f, 4.5f, w - 4.5f, h - 4.5f);
                using (var dashPaint = new SKPaint
                {
                    Color = s.Palette.BackStitchColor,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1f,
                    PathEffect = DashedBackStitch
                })
                {
                    canvas.DrawRoundRect(dashRect, 10f, 10f, dashPaint);
                }

                canvas.RestoreToCount(innerClip);

                // 1px outer rim border
                var borderRect = new SKRect(0.5f, 0.5f, w - 0.5f, h - 0.5f);
                using var borderPaint = new SKPaint
                {
                    Color = s.Palette.BackBorder,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1f
                };
                canvas.DrawRoundRect(borderRect, radius - 0.5f, radius - 0.5f, borderPaint);
            }
            finally
            {
                canvas.RestoreToCount(save);
            }
        }

        private void DrawCard(
            SKCanvas canvas,
            Mat4 folderMvp,
            float left, float top, float cardW, float cardH,
            FrostedFolderCard? card,
            float progress,
            double restTxPct, double restTyPct, double restRot, double restScale,
            double hoverTxPct, double hoverTyPct, double hoverTz, double hoverRot, double hoverScale,
            float hoverShadowY, float hoverShadowBlur, byte hoverShadowAlpha)
        {
            if (card is null && s.HideMissingCards) return;
            var tx = Lerp(restTxPct, hoverTxPct, progress) * cardW;
            var ty = Lerp(restTyPct, hoverTyPct, progress) * cardH;
            var tz = Lerp(0.0, hoverTz, progress);
            var rot = Lerp(restRot, hoverRot, progress);
            var scale = Lerp(restScale, hoverScale, progress);

            // transform-origin: 25% 85%
            var ox = cardW * 0.25;
            var oy = cardH * 0.85;

            var cardLocal = Mat4.Translate(left, top, 0)
                          * Mat4.Translate(ox, oy, 0)
                          * Mat4.Translate(tx, ty, tz)
                          * Mat4.RotateZ(rot)
                          * Mat4.Scale(scale, scale, 1.0)
                          * Mat4.Translate(-ox, -oy, 0);

            var homography = (folderMvp * cardLocal).ToProjectiveSkMatrix();

            var save = canvas.Save();
            try
            {
                canvas.Concat(in homography);
                var cardRect = new SKRect(0, 0, cardW, cardH);

                // Dual layered card shadows interpolated rest -> hover
                var mainShadow = new FrostedShadowSpec(
                    0,
                    (float)Lerp(4, hoverShadowY, progress),
                    (float)Lerp(12, hoverShadowBlur, progress),
                    (float)Lerp(0, -8, progress),
                    new SKColor(0, 0, 0, (byte)Math.Round(Lerp(31, hoverShadowAlpha, progress))));

                var contactShadow = new FrostedShadowSpec(
                    0,
                    (float)Lerp(1, 4, progress),
                    (float)Lerp(2, 8, progress),
                    0,
                    new SKColor(0, 0, 0, (byte)Math.Round(Lerp(20, 24, progress))));

                DrawRoundRectDropShadow(canvas, cardRect, 8f, mainShadow);
                DrawRoundRectDropShadow(canvas, cardRect, 8f, contactShadow);

                // White photographic mat frame (border-radius 8px, padding 4px)
                using (var matPaint = new SKPaint { Color = SKColors.White, IsAntialias = true, Style = SKPaintStyle.Fill })
                    canvas.DrawRoundRect(cardRect, 8f, 8f, matPaint);

                // Inner artwork clipped to 5px rounded rect
                var innerRect = new SKRect(4f, 4f, cardW - 4f, cardH - 4f);
                if (innerRect.Width > 1 && innerRect.Height > 1)
                {
                    var innerSave = canvas.Save();
                    using (var rrect = new SKRoundRect(innerRect, 5f))
                        canvas.ClipRoundRect(rrect, antialias: true);

                    using (var placeholder = new SKPaint { Color = new SKColor(241, 241, 238), IsAntialias = true })
                        canvas.DrawRect(innerRect, placeholder);

                    if (ResolveCardImage(card) is { } image)
                    {
                        if (card!.FitImage) DrawImageFit(canvas, image, innerRect, 0.62f);
                        else DrawImageCover(canvas, image, innerRect);
                    }
                    else
                        card?.VectorRenderer?.Invoke(canvas, innerRect);

                    canvas.RestoreToCount(innerSave);
                }
            }
            finally
            {
                canvas.RestoreToCount(save);
            }
        }

        private void DrawFrontFlap(SKCanvas canvas, SKSurface? surface, SKMatrix homography, float flapW, float flapH)
        {
            using var flapPath = BuildFlapPath(flapW, flapH);

            // Step 1: Capture clean backdrop snapshot BEFORE drawing the flap's own drop shadow
            // so the frosted glass diffuses the bright cards/backplate rather than its own cast shadow.
            SKImage? backdropSnapshot = null;
            SKRectI snapshotArea = default;
            var baseMatrix = canvas.TotalMatrix;
            var dpiScale = (float)Math.Sqrt(baseMatrix.ScaleX * baseMatrix.ScaleX + baseMatrix.SkewY * baseMatrix.SkewY);
            if (!float.IsFinite(dpiScale) || dpiScale <= 0) dpiScale = 1f;

            var sigma = s.BlurAmount;
            if (surface is not null && sigma > 0.1f)
            {
                var devMatrix = SKMatrix.Concat(baseMatrix, homography);
                var devBounds = MapQuadBounds(devMatrix, flapW, flapH);
                var outset = (float)Math.Ceiling(sigma * dpiScale * 2.5f) + 2f;
                devBounds.Inflate(outset, outset);

                var avail = canvas.DeviceClipBounds;
                var left = Math.Max(avail.Left, (int)Math.Floor(devBounds.Left));
                var top = Math.Max(avail.Top, (int)Math.Floor(devBounds.Top));
                var right = Math.Min(avail.Right, (int)Math.Ceiling(devBounds.Right));
                var bottom = Math.Min(avail.Bottom, (int)Math.Ceiling(devBounds.Bottom));

                if (right > left && bottom > top)
                {
                    snapshotArea = new SKRectI(left, top, right, bottom);
                    backdropSnapshot = surface.Snapshot(snapshotArea);
                }
            }

            try
            {
                // Step 2: Single-pass soft silhouette shadow (SKMaskFilter avoids offscreen render target allocation)
                var shadowDx = (float)Lerp(4, 10, s.Flap);
                var shadowDy = (float)Lerp(6, 10, s.Flap);
                var shadowBlurSigma = (float)Lerp(10, 14, s.Flap) * 0.5f;
                var shadowAlpha = (byte)Math.Round(Lerp(26, 36, s.Flap));

                var shadowSave = canvas.Save();
                canvas.Concat(in homography);
                canvas.Translate(shadowDx, shadowDy);
                using (var maskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, shadowBlurSigma))
                using (var shadowPaint = new SKPaint { IsAntialias = true, MaskFilter = maskFilter, Color = new SKColor(0, 0, 0, shadowAlpha) })
                {
                    canvas.DrawPath(flapPath, shadowPaint);
                }
                canvas.RestoreToCount(shadowSave);

                // Step 3: Draw the frosted PP flap clipped to its 3D-projected finger-notch silhouette
                var flapSave = canvas.Save();
                canvas.Concat(in homography);
                canvas.ClipPath(flapPath, antialias: true);

                // 3a. High-speed downsampled backdrop-filter: blur(var(--blur-amount)) saturate(115%)
                // Blurring at 0.5x logical resolution cuts Gaussian pixel work by ~16-40x on Retina with identical smoothness.
                if (backdropSnapshot is not null)
                {
                    var blurScale = Math.Clamp(0.5f / dpiScale, 0.25f, 0.5f);
                    var smallW = Math.Max(4, (int)Math.Ceiling(snapshotArea.Width * blurScale));
                    var smallH = Math.Max(4, (int)Math.Ceiling(snapshotArea.Height * blurScale));
                    var actualScaleX = (float)smallW / snapshotArea.Width;
                    var actualScaleY = (float)smallH / snapshotArea.Height;
                    var blurSigmaX = Math.Max(0.5f, sigma * dpiScale * actualScaleX);
                    var blurSigmaY = Math.Max(0.5f, sigma * dpiScale * actualScaleY);

                    using var scratch = SKSurface.Create(new SKImageInfo(smallW, smallH, SKColorType.Bgra8888, SKAlphaType.Premul));
                    if (scratch is not null)
                    {
                        var sc = scratch.Canvas;
                        sc.Clear(SKColors.Transparent);
                        using var blurFilter = SKImageFilter.CreateBlur(blurSigmaX, blurSigmaY, SKShaderTileMode.Clamp);
                        using var combinedFilter = SKImageFilter.CreateColorFilter(Saturation115Filter, blurFilter);
                        using var downPaint = new SKPaint { IsAntialias = true, ImageFilter = combinedFilter };
                        sc.DrawImage(backdropSnapshot,
                            new SKRect(0, 0, snapshotArea.Width, snapshotArea.Height),
                            new SKRect(0, 0, smallW, smallH),
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                            downPaint);
                        using var blurred = scratch.Snapshot();

                        var blurSave = canvas.Save();
                        canvas.ResetMatrix();
                        using var upPaint = new SKPaint { IsAntialias = true };
                        canvas.DrawImage(blurred,
                            new SKRect(0, 0, smallW, smallH),
                            new SKRect(snapshotArea.Left, snapshotArea.Top, snapshotArea.Right, snapshotArea.Bottom),
                            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
                            upPaint);
                        canvas.RestoreToCount(blurSave);
                    }
                }

                var flapRect = new SKRect(0, 0, flapW, flapH);

                // 3b. Translucent PP frosted gradient (125deg, 3 stops)
                var (fgStart, fgEnd) = CssGradientPoints(flapRect, 125f);
                using (var flapBgPaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                    Shader = SKShader.CreateLinearGradient(
                        fgStart, fgEnd,
                        [s.Palette.FlapGradientStart, s.Palette.FlapGradientMid, s.Palette.FlapGradientEnd],
                        [0f, s.Palette.FlapGradientMidOffset, 1f],
                        SKShaderTileMode.Clamp)
                })
                {
                    canvas.DrawRect(flapRect, flapBgPaint);
                }

                // 3c. Micro-grain frosted texture (cached Perlin fractal noise shader, overlay, opacity 0.22)
                if (CachedGrainShader.Value is { } grainShader)
                {
                    using var grainPaint = new SKPaint
                    {
                        IsAntialias = true,
                        Shader = grainShader,
                        Color = SKColors.White.WithAlpha(56), // ~0.22 opacity
                        BlendMode = SKBlendMode.Overlay
                    };
                    canvas.DrawRect(flapRect, grainPaint);
                }

                // 3d. Specular glass sheen (118deg)
                var (specStart, specEnd) = CssGradientPoints(flapRect, 118f);
                using (var specPaint = new SKPaint
                {
                    IsAntialias = true,
                    Shader = SKShader.CreateLinearGradient(
                        specStart, specEnd,
                        [
                            new SKColor(255, 255, 255, 140),
                            new SKColor(255, 255, 255, 31),
                            new SKColor(255, 255, 255, 0),
                            new SKColor(255, 255, 255, 46)
                        ],
                        [0f, 0.28f, 0.52f, 1f],
                        SKShaderTileMode.Clamp)
                })
                {
                    canvas.DrawRect(flapRect, specPaint);
                }

                // 3e. Left spine crease line (left: 15%, top: 4%..96%, width: 2px)
                var creaseX = flapW * 0.15f;
                var creaseRect = new SKRect(creaseX, flapH * 0.04f, creaseX + 2f, flapH * 0.96f);
                using (var creasePaint = new SKPaint
                {
                    IsAntialias = true,
                    Shader = SKShader.CreateLinearGradient(
                        new SKPoint(creaseRect.Left, 0),
                        new SKPoint(creaseRect.Right, 0),
                        [new SKColor(0, 0, 0, 20), new SKColor(255, 255, 255, 166), new SKColor(0, 0, 0, 8)],
                        [0f, 0.55f, 1f],
                        SKShaderTileMode.Clamp)
                })
                {
                    canvas.DrawRect(creaseRect, creasePaint);
                }

                // 3f. Twin metallic silver rivets (left: 7.5%, top: 28% & bottom: 28%, 7px diameter)
                var rivetX = flapW * 0.075f;
                var rivetRadius = Math.Clamp(flapW * 0.029f, 2.8f, 4.4f); // 3.5px at default 200px folder (120px flap)
                DrawRivet(canvas, rivetX, flapH * 0.28f, rivetRadius);
                DrawRivet(canvas, rivetX, flapH * 0.72f, rivetRadius);

                // 3g. Micro-printed code label (bottom: 8%, left: 22%, 7px SemiBold, tracking 0.12em)
                if (!string.IsNullOrWhiteSpace(s.Item?.Code))
                {
                    var labelSize = Math.Clamp(flapW * 0.058f, 5.8f, 9.2f); // ~7px at 200px folder
                    DrawTrackedText(
                        canvas,
                        s.Item.Code.ToUpperInvariant(),
                        flapW * 0.22f,
                        flapH * 0.92f,
                        labelSize,
                        labelSize * 0.12f,
                        FlapLabelTypeface.Value,
                        s.Palette.FlapLabelColor);
                }

                canvas.RestoreToCount(flapSave);

                // 3h. Crisp glass rim highlight along exact finger-notch silhouette (stroke 1.4px)
                var rimSave = canvas.Save();
                canvas.Concat(in homography);
                using (var rimPaint = new SKPaint
                {
                    Color = s.Palette.FlapRimColor,
                    IsAntialias = true,
                    Style = SKPaintStyle.Stroke,
                    StrokeWidth = 1.4f,
                    StrokeJoin = SKStrokeJoin.Round
                })
                {
                    canvas.DrawPath(flapPath, rimPaint);
                }
                canvas.RestoreToCount(rimSave);
            }
            finally
            {
                backdropSnapshot?.Dispose();
            }
        }

        private static void DrawRivet(SKCanvas canvas, float cx, float cy, float r)
        {
            // Fast single-pass soft shadow: 0 1px 2px rgba(0,0,0,0.28)
            using (var shadowMask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 1.0f))
            using (var shadowPaint = new SKPaint { IsAntialias = true, MaskFilter = shadowMask, Color = new SKColor(0, 0, 0, 72) })
                canvas.DrawCircle(cx, cy + 1f, r, shadowPaint);

            // Metallic radial gradient centered at 32%, 30%
            var gradCenter = new SKPoint(cx - r * 0.36f, cy - r * 0.40f);
            using (var fillPaint = new SKPaint
            {
                IsAntialias = true,
                Shader = SKShader.CreateRadialGradient(
                    gradCenter, r * 1.65f,
                    [
                        SKColor.Parse("#FFFFFF"),
                        SKColor.Parse("#D4D7DD"),
                        SKColor.Parse("#8A909B"),
                        SKColor.Parse("#686D76")
                    ],
                    [0f, 0.45f, 0.85f, 1f],
                    SKShaderTileMode.Clamp)
            })
                canvas.DrawCircle(cx, cy, r, fillPaint);

            // Subtle top-left inner highlight rim
            using var rimPaint = new SKPaint
            {
                Color = new SKColor(255, 255, 255, 210),
                IsAntialias = true,
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 0.6f
            };
            using var arcPath = new SKPath();
            arcPath.AddArc(new SKRect(cx - r + 0.4f, cy - r + 0.4f, cx + r - 0.4f, cy + r - 0.4f), 195, 110);
            canvas.DrawPath(arcPath, rimPaint);
        }

        private static void DrawTrackedText(
            SKCanvas canvas, string text, float x, float baselineY, float fontSize, float letterSpacing, SKTypeface typeface, SKColor color)
        {
            using var font = new SKFont(typeface, fontSize) { Subpixel = true, Edging = SKFontEdging.SubpixelAntialias };
            using var paint = new SKPaint { Color = color, IsAntialias = true };
            var cursor = x;
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text.Substring(i, 1);
                canvas.DrawText(ch, cursor, baselineY, SKTextAlign.Left, font, paint);
                cursor += font.MeasureText(ch) + letterSpacing;
            }
        }

        private static void DrawRoundRectDropShadow(SKCanvas canvas, SKRect rect, float radius, FrostedShadowSpec spec)
        {
            if (spec.Color.Alpha == 0) return;
            var shadowRect = rect;
            shadowRect.Inflate(spec.Spread, spec.Spread);
            if (shadowRect.Width <= 0 || shadowRect.Height <= 0) return;
            shadowRect.Offset(spec.OffsetX, spec.OffsetY);
            var shadowRadius = Math.Max(0, radius + spec.Spread);
            var sigma = Math.Max(0.25f, spec.BlurRadius * 0.5f);
            using var mask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, sigma);
            using var paint = new SKPaint { IsAntialias = true, MaskFilter = mask, Color = spec.Color };
            canvas.DrawRoundRect(shadowRect, shadowRadius, shadowRadius, paint);
        }

        private static SKPath BuildFlapPath(float w, float h)
        {
            var path = new SKPath();
            path.MoveTo(0f, 0.085f * h);
            path.QuadTo(0f, 0f, 0.08f * w, 0f);
            path.LineTo(0.90f * w, 0f);
            path.QuadTo(w, 0f, w, 0.085f * h);
            path.LineTo(w, 0.34f * h);
            path.CubicTo(w, 0.40f * h, 0.85f * w, 0.42f * h, 0.85f * w, 0.50f * h);
            path.CubicTo(0.85f * w, 0.58f * h, w, 0.60f * h, w, 0.66f * h);
            path.LineTo(w, 0.915f * h);
            path.QuadTo(w, h, 0.90f * w, h);
            path.LineTo(0.08f * w, h);
            path.QuadTo(0f, h, 0f, 0.915f * h);
            path.Close();
            return path;
        }

        private static (SKPoint Start, SKPoint End) CssGradientPoints(SKRect rect, float angleDeg)
        {
            var rad = angleDeg * (MathF.PI / 180f);
            var dx = MathF.Sin(rad);
            var dy = -MathF.Cos(rad);
            var halfLen = (MathF.Abs(rect.Width * dx) + MathF.Abs(rect.Height * dy)) * 0.5f;
            var cx = rect.MidX;
            var cy = rect.MidY;
            return (new SKPoint(cx - dx * halfLen, cy - dy * halfLen), new SKPoint(cx + dx * halfLen, cy + dy * halfLen));
        }

        private static SKRect MapQuadBounds(SKMatrix matrix, float w, float h)
        {
            var p0 = matrix.MapPoint(0, 0);
            var p1 = matrix.MapPoint(w, 0);
            var p2 = matrix.MapPoint(w, h);
            var p3 = matrix.MapPoint(0, h);
            var minX = Math.Min(Math.Min(p0.X, p1.X), Math.Min(p2.X, p3.X));
            var minY = Math.Min(Math.Min(p0.Y, p1.Y), Math.Min(p2.Y, p3.Y));
            var maxX = Math.Max(Math.Max(p0.X, p1.X), Math.Max(p2.X, p3.X));
            var maxY = Math.Max(Math.Max(p0.Y, p1.Y), Math.Max(p2.Y, p3.Y));
            return new SKRect(minX, minY, maxX, maxY);
        }

        private static FrostedShadowSpec LerpShadow(FrostedShadowSpec a, FrostedShadowSpec b, float t) => new(
            (float)Lerp(a.OffsetX, b.OffsetX, t),
            (float)Lerp(a.OffsetY, b.OffsetY, t),
            (float)Lerp(a.BlurRadius, b.BlurRadius, t),
            (float)Lerp(a.Spread, b.Spread, t),
            new SKColor(
                (byte)Math.Round(Lerp(a.Color.Red, b.Color.Red, t)),
                (byte)Math.Round(Lerp(a.Color.Green, b.Color.Green, t)),
                (byte)Math.Round(Lerp(a.Color.Blue, b.Color.Blue, t)),
                (byte)Math.Round(Lerp(a.Color.Alpha, b.Color.Alpha, t))));

        private static SKColor ToSkColor(Avalonia.Media.Color c) => new(c.R, c.G, c.B, c.A);
        private static double Lerp(double a, double b, double t) => a + (b - a) * t;
    }

    private static float[] CreateSaturationMatrix(float s)
    {
        const float lumR = 0.2126f;
        const float lumG = 0.7152f;
        const float lumB = 0.0722f;
        var sr = (1f - s) * lumR;
        var sg = (1f - s) * lumG;
        var sb = (1f - s) * lumB;
        return
        [
            sr + s, sg,     sb,     0, 0,
            sr,     sg + s, sb,     0, 0,
            sr,     sg,     sb + s, 0, 0,
            0,      0,      0,      1, 0
        ];
    }

    /// <summary>Resolves a card's <see cref="SKImage"/> directly or by copying pixels from its Avalonia bitmap.</summary>
    public static SKImage? ResolveCardImage(FrostedFolderCard? card)
    {
        if (card is null) return null;
        if (card.Image is not null) return card.Image;
        if (card.Bitmap is not { } bitmap) return null;
        if (BitmapImageCache.TryGetValue(bitmap, out var cached)) return cached;
        var created = CreateSkImageFromBitmap(bitmap);
        if (created is null) return null;
        BitmapImageCache.AddOrUpdate(bitmap, created);
        return created;
    }

    private static SKImage? CreateSkImageFromBitmap(Bitmap bitmap)
    {
        try
        {
            var size = bitmap.PixelSize;
            if (size.Width <= 0 || size.Height <= 0) return null;
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var skBitmap = new SKBitmap(info);
            var pixels = skBitmap.GetPixels();
            if (pixels == IntPtr.Zero) return null;
            bitmap.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), pixels, info.BytesSize, info.RowBytes);
            return SKImage.FromBitmap(skBitmap);
        }
        catch
        {
            return null;
        }
    }

    private static void DrawImageFit(SKCanvas canvas, SKImage image, SKRect dest, float fill)
    {
        if (image.Width <= 0 || image.Height <= 0) return;
        var scale = Math.Min(dest.Width / image.Width, dest.Height / image.Height) * fill;
        var w = image.Width * scale;
        var h = image.Height * scale;
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(image, SKRect.Create(dest.MidX - w / 2, dest.MidY - h / 2, w, h),
            new SKSamplingOptions(SKCubicResampler.CatmullRom), paint);
    }

    /// <summary>Draws an image cropped to cover <paramref name="dest"/> using Catmull-Rom resampling.</summary>
    public static void DrawImageCover(SKCanvas canvas, SKImage image, SKRect dest)
    {
        if (image.Width <= 0 || image.Height <= 0 || dest.Width <= 0 || dest.Height <= 0) return;
        var scale = Math.Max(dest.Width / image.Width, dest.Height / image.Height);
        var srcW = dest.Width / scale;
        var srcH = dest.Height / scale;
        var srcX = (image.Width - srcW) * 0.5f;
        var srcY = (image.Height - srcH) * 0.5f;
        using var paint = new SKPaint { IsAntialias = true };
        canvas.DrawImage(image, new SKRect(srcX, srcY, srcX + srcW, srcY + srcH), dest,
            new SKSamplingOptions(SKCubicResampler.CatmullRom), paint);
    }

    private static SKImage? CreateGrainTexture()
    {
        try
        {
            var info = new SKImageInfo(160, 160, SKColorType.Rgba8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null) return null;
            using var shader = SKShader.CreatePerlinNoiseFractalNoise(0.85f, 0.85f, 3, 19f, new SKPointI(160, 160));
            using var paint = new SKPaint { Shader = shader };
            surface.Canvas.DrawRect(0, 0, 160, 160, paint);
            return surface.Snapshot();
        }
        catch
        {
            return null;
        }
    }

    private static SKTypeface CreateFlapLabelTypeface() =>
        ResolveTypeface(SKFontStyleWeight.SemiBold);

    private static SKTypeface ResolveTypeface(SKFontStyleWeight weight)
    {
        var style = new SKFontStyle(weight, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        string[] candidates = OperatingSystem.IsMacOS()
            ? ["PingFang SC", "Helvetica Neue", "Inter", "SF Pro Text"]
            : ["Microsoft YaHei UI", "Segoe UI", "Inter", "Arial"];

        foreach (var family in candidates)
        {
            var tf = SKTypeface.FromFamilyName(family, style);
            if (tf is not null) return tf;
        }
        return SKTypeface.Default;
    }

    /// <summary>
    /// Smoothly retargetable CSS cubic-bezier channel matching Chromium's transition reversing shortening.
    /// </summary>
    private sealed class AnimatedChannel(double initialValue, double baseDurationMs, bool useSpringCurve = true)
    {
        private readonly double baseDuration = baseDurationMs;
        private double startValue = initialValue;
        private double currentValue = initialValue;
        private double targetValue = initialValue;
        private double elapsedMs;
        private double delayMs;
        private double durationMs = baseDurationMs;

        public double Value => currentValue;
        public bool IsSettled => Math.Abs(currentValue - targetValue) < 0.0005 && elapsedMs >= delayMs + durationMs;

        public void Snap(double value)
        {
            startValue = currentValue = targetValue = value;
            delayMs = 0;
            elapsedMs = durationMs;
        }

        public void SetTarget(double newTarget, double newDelayMs)
        {
            if (Math.Abs(newTarget - targetValue) < 0.0005) return;
            startValue = currentValue;
            targetValue = newTarget;
            delayMs = Math.Max(0, newDelayMs);
            elapsedMs = 0;
            var distance = Math.Abs(targetValue - startValue);
            // Reversing shortening factor so mid-flight hover-out stays crisp without jumping
            durationMs = Math.Max(140.0, baseDuration * Math.Clamp(distance, 0.25, 1.0));
        }

        public void Advance(double dtMs)
        {
            if (IsSettled) return;
            elapsedMs += dtMs;
            if (elapsedMs <= delayMs) return;

            var t = Math.Clamp((elapsedMs - delayMs) / durationMs, 0.0, 1.0);
            var eased = useSpringCurve
                ? EvaluateCubicBezier(t, 0.22, 1.0, 0.36, 1.0)
                : EvaluateCubicBezier(t, 0.25, 0.1, 0.25, 1.0);

            currentValue = startValue + (targetValue - startValue) * eased;
            if (t >= 1.0)
                currentValue = targetValue;
        }

        private static double EvaluateCubicBezier(double x, double x1, double y1, double x2, double y2)
        {
            if (x <= 0) return 0;
            if (x >= 1) return 1;

            // Solve B_x(u) = x via Newton-Raphson with bracketed bisection safety
            var lo = 0.0;
            var hi = 1.0;
            var u = x;
            for (var i = 0; i < 8; i++)
            {
                var bx = SampleBezier(u, x1, x2) - x;
                if (Math.Abs(bx) < 1e-6) break;
                if (bx > 0) hi = u; else lo = u;
                var d = SampleBezierDerivative(u, x1, x2);
                var next = d > 1e-6 ? u - bx / d : (lo + hi) * 0.5;
                u = (next > lo && next < hi) ? next : (lo + hi) * 0.5;
            }
            return SampleBezier(u, y1, y2);
        }

        private static double SampleBezier(double u, double p1, double p2)
        {
            var inv = 1.0 - u;
            return 3.0 * inv * inv * u * p1 + 3.0 * inv * u * u * p2 + u * u * u;
        }

        private static double SampleBezierDerivative(double u, double p1, double p2)
        {
            var inv = 1.0 - u;
            return 3.0 * inv * inv * p1 + 6.0 * inv * u * (p2 - p1) + 3.0 * u * u * (1.0 - p2);
        }
    }

    /// <summary>4x4 double-precision column-vector transformation matrix matching W3C CSS Transforms Level 2.</summary>
    private readonly struct Mat4
    {
        public readonly double M00, M01, M02, M03;
        public readonly double M10, M11, M12, M13;
        public readonly double M20, M21, M22, M23;
        public readonly double M30, M31, M32, M33;

        public Mat4(
            double m00, double m01, double m02, double m03,
            double m10, double m11, double m12, double m13,
            double m20, double m21, double m22, double m23,
            double m30, double m31, double m32, double m33)
        {
            M00 = m00; M01 = m01; M02 = m02; M03 = m03;
            M10 = m10; M11 = m11; M12 = m12; M13 = m13;
            M20 = m20; M21 = m21; M22 = m22; M23 = m23;
            M30 = m30; M31 = m31; M32 = m32; M33 = m33;
        }

        public static Mat4 Translate(double x, double y, double z) => new(
            1, 0, 0, x,
            0, 1, 0, y,
            0, 0, 1, z,
            0, 0, 0, 1);

        public static Mat4 Scale(double x, double y, double z) => new(
            x, 0, 0, 0,
            0, y, 0, 0,
            0, 0, z, 0,
            0, 0, 0, 1);

        public static Mat4 Perspective(double d) => new(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, 1, 0,
            0, 0, -1.0 / d, 1);

        public static Mat4 RotateX(double deg)
        {
            var r = deg * (Math.PI / 180.0);
            var c = Math.Cos(r);
            var s = Math.Sin(r);
            return new(
                1, 0, 0, 0,
                0, c, -s, 0,
                0, s, c, 0,
                0, 0, 0, 1);
        }

        public static Mat4 RotateY(double deg)
        {
            var r = deg * (Math.PI / 180.0);
            var c = Math.Cos(r);
            var s = Math.Sin(r);
            return new(
                c, 0, s, 0,
                0, 1, 0, 0,
                -s, 0, c, 0,
                0, 0, 0, 1);
        }

        public static Mat4 RotateZ(double deg)
        {
            var r = deg * (Math.PI / 180.0);
            var c = Math.Cos(r);
            var s = Math.Sin(r);
            return new(
                c, -s, 0, 0,
                s, c, 0, 0,
                0, 0, 1, 0,
                0, 0, 0, 1);
        }

        public static Mat4 operator *(Mat4 a, Mat4 b) => new(
            a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20 + a.M03 * b.M30,
            a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21 + a.M03 * b.M31,
            a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22 + a.M03 * b.M32,
            a.M00 * b.M03 + a.M01 * b.M13 + a.M02 * b.M23 + a.M03 * b.M33,

            a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20 + a.M13 * b.M30,
            a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21 + a.M13 * b.M31,
            a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22 + a.M13 * b.M32,
            a.M10 * b.M03 + a.M11 * b.M13 + a.M12 * b.M23 + a.M13 * b.M33,

            a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20 + a.M23 * b.M30,
            a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21 + a.M23 * b.M31,
            a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22 + a.M23 * b.M32,
            a.M20 * b.M03 + a.M21 * b.M13 + a.M22 * b.M23 + a.M23 * b.M33,

            a.M30 * b.M00 + a.M31 * b.M10 + a.M32 * b.M20 + a.M33 * b.M30,
            a.M30 * b.M01 + a.M31 * b.M11 + a.M32 * b.M21 + a.M33 * b.M31,
            a.M30 * b.M02 + a.M31 * b.M12 + a.M32 * b.M22 + a.M33 * b.M32,
            a.M30 * b.M03 + a.M31 * b.M13 + a.M32 * b.M23 + a.M33 * b.M33);

        /// <summary>Projects points on the local plane z=0 into 2D projective coordinates for Skia.</summary>
        public SKMatrix ToProjectiveSkMatrix() => new(
            (float)M00, (float)M01, (float)M03,
            (float)M10, (float)M11, (float)M13,
            (float)M30, (float)M31, (float)M33);
    }
}
