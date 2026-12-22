using System.Globalization;
using System.Text.Json;
using SkiaSharp;
using Svg.Skia;

namespace MacExplorer.Services.Plugins.Capabilities;

/// <summary>
/// Declarative SkiaSharp 2D canvas renderer exposed as Host API `canvas.render` & `canvas.measureText`.
/// Enables Wasm plugins (such as Watermark / Collage / Poster) to render high-DPI composited images
/// at full native Skia speed without bundling native graphics libraries inside `.wasm`.
/// </summary>
internal static class PluginCanvasRenderer
{
    public const int MaxDimension = 16384;
    internal const long MaxCanvasPixels = 64_000_000;
    private static readonly SemaphoreSlim RenderGate = new(1, 1);

    public static (int Width, int Height, long Bytes) Render(
        JsonElement payload,
        Func<string, bool, string> resolveVirtualPath,
        CancellationToken token = default)
    {
        var (width, height) = ValidateCanvasDimensions(payload);

        RenderGate.Wait(token);
        try
        {
            return RenderCore(payload, resolveVirtualPath, width, height, token);
        }
        finally { RenderGate.Release(); }
    }

    public static async Task<(int Width, int Height, long Bytes)> RenderAsync(
        JsonElement payload,
        Func<string, bool, string> resolveVirtualPath,
        CancellationToken token = default)
    {
        var (width, height) = ValidateCanvasDimensions(payload);
        await RenderGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            return await Task.Run(
                () => RenderCore(payload, resolveVirtualPath, width, height, token),
                token).ConfigureAwait(false);
        }
        finally { RenderGate.Release(); }
    }

    private static (int Width, int Height) ValidateCanvasDimensions(JsonElement payload)
    {
        int width = GetInt(payload, "width", 0);
        int height = GetInt(payload, "height", 0);
        if (width <= 0 || height <= 0 || width > MaxDimension || height > MaxDimension)
            throw new InvalidDataException($"画布尺寸超出允许范围（1–{MaxDimension}）。");
        if ((long)width * height > MaxCanvasPixels)
            throw new InvalidDataException($"画布总像素超出允许范围（最多 {MaxCanvasPixels:N0} 像素）。");
        return (width, height);
    }

    private static (int Width, int Height, long Bytes) RenderCore(
        JsonElement payload,
        Func<string, bool, string> resolveVirtualPath,
        int width,
        int height,
        CancellationToken token)
    {

        var outputVirtual = GetString(payload, "output")
            ?? throw new InvalidDataException("缺少 canvas.render 输出路径。");
        var outputPath = resolveVirtualPath(outputVirtual, true);
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);

        var bgColor = ParseColor(GetString(payload, "backgroundColor"), SKColors.White);
        var formatStr = (GetString(payload, "format") ?? "jpg").ToLowerInvariant();
        var quality = Math.Clamp(GetInt(payload, "quality", 95), 1, 100);

        var info = new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info)
            ?? throw new InvalidOperationException("无法创建 Skia 渲染画布。");
        var canvas = surface.Canvas;
        canvas.Clear(bgColor);

        if (payload.TryGetProperty("layers", out var layers) && layers.ValueKind == JsonValueKind.Array)
        {
            foreach (var layer in layers.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                DrawLayer(canvas, layer, width, height, resolveVirtualPath, token);
            }
        }

        using var fullSnapshot = surface.Snapshot();
        SKImage finalImage = fullSnapshot;
        SKImage? croppedImage = null;
        int outWidth = width, outHeight = height;
        if (payload.TryGetProperty("crop", out var cropEl) && cropEl.ValueKind == JsonValueKind.Object)
        {
            int cx = Math.Clamp(GetInt(cropEl, "x", 0), 0, Math.Max(0, width - 1));
            int cy = Math.Clamp(GetInt(cropEl, "y", 0), 0, Math.Max(0, height - 1));
            int cw = Math.Clamp(GetInt(cropEl, "width", width - cx), 1, width - cx);
            int ch = Math.Clamp(GetInt(cropEl, "height", height - cy), 1, height - cy);
            croppedImage = fullSnapshot.Subset(SKRectI.Create(cx, cy, cw, ch));
            if (croppedImage != null)
            {
                finalImage = croppedImage;
                outWidth = cw;
                outHeight = ch;
            }
        }
        try
        {
            var encodedFormat = formatStr switch
            {
                "png" => SKEncodedImageFormat.Png,
                "webp" => SKEncodedImageFormat.Webp,
                _ => SKEncodedImageFormat.Jpeg
            };
            using var data = finalImage.Encode(encodedFormat, quality)
                ?? throw new InvalidOperationException("无法编码渲染图像。");
            using (var fs = File.Create(outputPath))
                data.SaveTo(fs);

            return (outWidth, outHeight, data.Size);
        }
        finally
        {
            croppedImage?.Dispose();
        }
    }

    public static (float Width, float Height) MeasureText(
        JsonElement payload,
        Func<string, bool, string> resolveVirtualPath)
    {
        if (payload.TryGetProperty("spans", out var spans) && spans.ValueKind == JsonValueKind.Array)
        {
            return LayoutOrDrawSpans(null, payload, spans, 0f, 0f, resolveVirtualPath);
        }

        var text = GetString(payload, "text") ?? "";
        float fontSize = GetFloat(payload, "fontSize", 24f);
        var family = GetString(payload, "fontFamily");
        var fontPath = GetString(payload, "fontPath");
        var weight = GetString(payload, "fontWeight") ?? "regular";
        bool italic = GetBool(payload, "italic", false);
        float letterSpacing = GetFloat(payload, "letterSpacing", 0f);

        using var typeface = ResolveTypeface(family, fontPath, weight, italic, resolveVirtualPath, out var fileBacked);
        using var font = CreateFont(typeface, fontSize, weight, italic, fileBacked);
        float width = MeasureWithLetterSpacing(font, text, letterSpacing);
        var metrics = font.Metrics;
        float height = metrics.Descent - metrics.Ascent;
        return (width, height);
    }

    internal static void DrawLayer(
        SKCanvas canvas,
        JsonElement layer,
        int canvasWidth,
        int canvasHeight,
        Func<string, bool, string> resolveVirtualPath,
        CancellationToken token = default)
    {
        if (layer.ValueKind != JsonValueKind.Object) return;
        token.ThrowIfCancellationRequested();

        bool hasClip = layer.TryGetProperty("clipRect", out var clipEl) && clipEl.ValueKind == JsonValueKind.Object;
        var blendMode = ParseBlendMode(GetString(layer, "blendMode"));
        bool hasBlend = blendMode != SKBlendMode.SrcOver;
        int saveCount = canvas.SaveCount;

        if (hasClip)
        {
            canvas.Save();
            canvas.ClipRect(SKRect.Create(
                GetFloat(clipEl, "x", 0), GetFloat(clipEl, "y", 0),
                GetFloat(clipEl, "width", canvasWidth), GetFloat(clipEl, "height", canvasHeight)));
        }

        if (hasBlend)
        {
            using var blendPaint = new SKPaint { BlendMode = blendMode };
            canvas.SaveLayer(blendPaint);
        }

        if (layer.TryGetProperty("tile", out var tileEl) && tileEl.ValueKind == JsonValueKind.Object)
        {
            DrawTiledLayer(canvas, layer, tileEl, canvasWidth, canvasHeight, resolveVirtualPath, token);
        }
        else
        {
            DrawTransformedLayer(canvas, layer, resolveVirtualPath, token);
        }

        canvas.RestoreToCount(saveCount);
    }

    private static void DrawTiledLayer(
        SKCanvas canvas,
        JsonElement layer,
        JsonElement tileEl,
        int canvasWidth,
        int canvasHeight,
        Func<string, bool, string> resolveVirtualPath,
        CancellationToken token)
    {
        float spacingX = Math.Max(24f, GetFloat(tileEl, "spacingX", 240f));
        float spacingY = Math.Max(24f, GetFloat(tileEl, "spacingY", 180f));
        float staggerX = GetFloat(tileEl, "staggerX", spacingX * 0.5f);
        float margin = Math.Max(0f, GetFloat(tileEl, "margin", 0f));
        float tileAngle = GetFloat(tileEl, "angle", GetFloat(layer, "rotation", 0f));

        float startX = margin - spacingX * 0.5f;
        float startY = margin - spacingY * 0.5f;
        float endX = canvasWidth - margin + spacingX * 0.5f;
        float endY = canvasHeight - margin + spacingY * 0.5f;

        float baseX = GetFloat(layer, "x", 0f);
        float baseY = GetFloat(layer, "y", 0f);
        var (anchorX, anchorY) = ResolveAnchorPoint(layer, baseX, baseY);

        int drawn = 0;
        const int maxTiles = 256;
        int row = 0;
        for (float y = startY; y <= endY && drawn < maxTiles; y += spacingY, row++)
        {
            float rowOffset = (row % 2 == 0) ? 0f : staggerX;
            for (float x = startX + rowOffset; x <= endX && drawn < maxTiles; x += spacingX)
            {
                token.ThrowIfCancellationRequested();
                canvas.Save();
                canvas.Translate(x - baseX, y - baseY);
                if (Math.Abs(tileAngle) > 0.001f)
                    canvas.RotateDegrees(tileAngle, anchorX, anchorY);
                DrawSingleLayer(canvas, layer, resolveVirtualPath, token);
                canvas.Restore();
                drawn++;
            }
        }
    }

    private static void DrawTransformedLayer(
        SKCanvas canvas,
        JsonElement layer,
        Func<string, bool, string> resolveVirtualPath,
        CancellationToken token)
    {
        float rotation = GetFloat(layer, "rotation", 0f);
        if (Math.Abs(rotation) > 0.001f)
        {
            var (ax, ay) = ResolveAnchorPoint(layer, GetFloat(layer, "x", 0f), GetFloat(layer, "y", 0f));
            canvas.Save();
            canvas.RotateDegrees(rotation, ax, ay);
            DrawSingleLayer(canvas, layer, resolveVirtualPath, token);
            canvas.Restore();
        }
        else
        {
            DrawSingleLayer(canvas, layer, resolveVirtualPath, token);
        }
    }

    private static (float X, float Y) ResolveAnchorPoint(JsonElement layer, float x, float y)
    {
        float w = GetFloat(layer, "width", 0f);
        float h = GetFloat(layer, "height", 0f);
        if (layer.TryGetProperty("anchor", out var anchorEl))
        {
            if (anchorEl.ValueKind == JsonValueKind.String)
            {
                return (anchorEl.GetString() ?? "").ToLowerInvariant() switch
                {
                    "topleft" or "top-left" => (x, y),
                    "center" => (x + w * 0.5f, y + h * 0.5f),
                    _ => (x + w * 0.5f, y + h * 0.5f)
                };
            }
            if (anchorEl.ValueKind == JsonValueKind.Array && anchorEl.GetArrayLength() >= 2)
            {
                float ax = anchorEl[0].ValueKind == JsonValueKind.Number ? (float)anchorEl[0].GetDouble() : 0.5f;
                float ay = anchorEl[1].ValueKind == JsonValueKind.Number ? (float)anchorEl[1].GetDouble() : 0.5f;
                return (x + w * ax, y + h * ay);
            }
        }
        var type = (GetString(layer, "type") ?? "").ToLowerInvariant();
        if (type == "text") return (x, y);
        return (x + w * 0.5f, y + h * 0.5f);
    }

    private static SKBlendMode ParseBlendMode(string? mode) => (mode ?? "").ToLowerInvariant() switch
    {
        "multiply" => SKBlendMode.Multiply,
        "screen" => SKBlendMode.Screen,
        "overlay" => SKBlendMode.Overlay,
        "darken" => SKBlendMode.Darken,
        "lighten" => SKBlendMode.Lighten,
        "softlight" or "soft-light" => SKBlendMode.SoftLight,
        "hardlight" or "hard-light" => SKBlendMode.HardLight,
        "difference" => SKBlendMode.Difference,
        _ => SKBlendMode.SrcOver
    };

    private static void DrawSingleLayer(
        SKCanvas canvas,
        JsonElement layer,
        Func<string, bool, string> resolveVirtualPath,
        CancellationToken token)
    {
        var type = (GetString(layer, "type") ?? "").ToLowerInvariant();
        switch (type)
        {
            case "rect":
                DrawRectLayer(canvas, layer);
                break;
            case "gradient":
                DrawGradientLayer(canvas, layer);
                break;
            case "image":
                DrawImageLayer(canvas, layer, resolveVirtualPath, token);
                break;
            case "svg":
                DrawSvgLayer(canvas, layer, resolveVirtualPath);
                break;
            case "text":
                DrawTextLayer(canvas, layer, resolveVirtualPath);
                break;
            case "line":
                DrawLineLayer(canvas, layer);
                break;
            case "qr":
                DrawQrLayer(canvas, layer);
                break;
        }
    }

    private static void DrawRectLayer(SKCanvas canvas, JsonElement layer)
    {
        var rect = SKRect.Create(GetFloat(layer, "x", 0), GetFloat(layer, "y", 0),
            GetFloat(layer, "width", 0), GetFloat(layer, "height", 0));
        if (rect.Width <= 0 || rect.Height <= 0) return;
        float radius = GetFloat(layer, "cornerRadius", 0);
        float opacity = Math.Clamp(GetFloat(layer, "opacity", 1f), 0f, 1f);

        using var shadowFilter = CreateShadowFilter(layer);
        using var paint = new SKPaint { IsAntialias = true, ImageFilter = shadowFilter };

        if (GetString(layer, "color") is { Length: > 0 } fillStr)
        {
            paint.Style = SKPaintStyle.Fill;
            paint.Color = WithOpacity(ParseColor(fillStr, SKColors.Transparent), opacity);
            if (radius > 0) canvas.DrawRoundRect(rect, radius, radius, paint);
            else canvas.DrawRect(rect, paint);
        }
        if (GetString(layer, "strokeColor") is { Length: > 0 } strokeStr)
        {
            paint.ImageFilter = null;
            paint.Style = SKPaintStyle.Stroke;
            paint.StrokeWidth = GetFloat(layer, "strokeWidth", 1f);
            paint.Color = WithOpacity(ParseColor(strokeStr, SKColors.Transparent), opacity);
            if (radius > 0) canvas.DrawRoundRect(rect, radius, radius, paint);
            else canvas.DrawRect(rect, paint);
        }
    }

    private static void DrawGradientLayer(SKCanvas canvas, JsonElement layer)
    {
        var rect = SKRect.Create(GetFloat(layer, "x", 0), GetFloat(layer, "y", 0),
            GetFloat(layer, "width", 0), GetFloat(layer, "height", 0));
        if (rect.Width <= 0 || rect.Height <= 0) return;
        var startColor = ParseColor(GetString(layer, "startColor"), SKColors.Black);
        var endColor = ParseColor(GetString(layer, "endColor"), SKColors.Transparent);
        var direction = (GetString(layer, "direction") ?? "vertical").ToLowerInvariant();
        var p0 = new SKPoint(rect.Left, rect.Top);
        var p1 = direction == "horizontal" ? new SKPoint(rect.Right, rect.Top) : new SKPoint(rect.Left, rect.Bottom);

        using var shader = SKShader.CreateLinearGradient(p0, p1, [startColor, endColor], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, Shader = shader };
        float radius = GetFloat(layer, "cornerRadius", 0);
        if (radius > 0) canvas.DrawRoundRect(rect, radius, radius, paint);
        else canvas.DrawRect(rect, paint);
    }

    private static void DrawImageLayer(
        SKCanvas canvas,
        JsonElement layer,
        Func<string, bool, string> resolveVirtualPath,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var vpath = GetString(layer, "path");
        if (string.IsNullOrWhiteSpace(vpath)) return;
        var path = resolveVirtualPath(vpath, false);
        if (!File.Exists(path)) return;

        bool hasSrcRect = layer.TryGetProperty("srcRect", out var srcRectEl) && srcRectEl.ValueKind == JsonValueKind.Object;
        float requestedWidth = GetFloat(layer, "width", 0);
        float requestedHeight = GetFloat(layer, "height", 0);
        int maxDecodeWidth = !hasSrcRect && requestedWidth > 0 && requestedHeight > 0
            ? (int)Math.Min(MaxDimension, Math.Ceiling(Math.Max(1d, requestedWidth)))
            : 0;
        int maxDecodeHeight = !hasSrcRect && requestedWidth > 0 && requestedHeight > 0
            ? (int)Math.Min(MaxDimension, Math.Ceiling(Math.Max(1d, requestedHeight)))
            : 0;
        var fit = (GetString(layer, "fit") ?? "contain").ToLowerInvariant();
        using var rawBitmap = DecodeOrientedBitmap(path, maxDecodeWidth, maxDecodeHeight, fit);
        if (rawBitmap == null || rawBitmap.Width <= 0 || rawBitmap.Height <= 0) return;
        using var transparentBitmap = GetBool(layer, "whiteToTransparent", false)
            ? ConvertWhiteToTransparent(rawBitmap)
            : null;
        var bitmap = transparentBitmap ?? rawBitmap;

        var dest = SKRect.Create(GetFloat(layer, "x", 0), GetFloat(layer, "y", 0),
            GetFloat(layer, "width", bitmap.Width), GetFloat(layer, "height", bitmap.Height));
        if (dest.Width <= 0 || dest.Height <= 0) return;

        float radius = GetFloat(layer, "cornerRadius", 0);
        float blur = GetFloat(layer, "blurRadius", 0);
        float opacity = Math.Clamp(GetFloat(layer, "opacity", 1f), 0f, 1f);
        bool flipX = GetBool(layer, "flipX", false);
        bool flipY = GetBool(layer, "flipY", false);

        var (srcRect, drawRect) = hasSrcRect
            ? ComputeCustomSrcFitRects(bitmap.Width, bitmap.Height, srcRectEl, dest, fit)
            : ComputeFitRects(bitmap.Width, bitmap.Height, dest, fit);

        // Draw shadow underneath rounded image before clipping.
        if (layer.TryGetProperty("shadow", out var shadowEl) && shadowEl.ValueKind == JsonValueKind.Object)
        {
            using var shadowFilter = SKImageFilter.CreateDropShadowOnly(
                GetFloat(shadowEl, "dx", 0),
                GetFloat(shadowEl, "dy", 8),
                GetFloat(shadowEl, "blur", 16),
                GetFloat(shadowEl, "blur", 16),
                ParseColor(GetString(shadowEl, "color"), new SKColor(0, 0, 0, 90)));
            using var shadowPaint = new SKPaint
            {
                IsAntialias = true,
                Color = ParseColor(GetString(shadowEl, "color"), new SKColor(0, 0, 0, 90)),
                ImageFilter = shadowFilter
            };
            if (radius > 0) canvas.DrawRoundRect(drawRect, radius, radius, shadowPaint);
            else canvas.DrawRect(drawRect, shadowPaint);
        }

        canvas.Save();
        if (radius > 0)
        {
            using var clipPath = new SKPath();
            clipPath.AddRoundRect(drawRect, radius, radius);
            canvas.ClipPath(clipPath, antialias: true);
        }
        else if (fit == "cover" || hasSrcRect)
        {
            canvas.ClipRect(dest);
        }

        bool hasBlurMask = blur > 0 && layer.TryGetProperty("blurMask", out var blurMaskEl) && blurMaskEl.ValueKind == JsonValueKind.Object;
        if (hasBlurMask)
        {
            canvas.SaveLayer(null);
        }

        if (flipX || flipY)
        {
            canvas.Scale(flipX ? -1f : 1f, flipY ? -1f : 1f, drawRect.MidX, drawRect.MidY);
        }

        using var blurFilter = blur > 0
            ? SKImageFilter.CreateBlur(blur, blur, SKShaderTileMode.Clamp)
            : null;
        using var toneFilter = CreateToneColorFilter(layer, out float vignette);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Color = new SKColor(255, 255, 255, (byte)(opacity * 255))
        };
        if (blurFilter != null) paint.ImageFilter = blurFilter;
        if (toneFilter != null) paint.ColorFilter = toneFilter;
        using var img = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(img, srcRect, drawRect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);

        if (vignette > 0.001f)
        {
            float vr = Math.Max(drawRect.Width, drawRect.Height) * 0.72f;
            byte va = (byte)Math.Clamp(Math.Round(vignette * 185f), 0, 220);
            using var vigShader = SKShader.CreateRadialGradient(
                new SKPoint(drawRect.MidX, drawRect.MidY),
                Math.Max(1f, vr),
                [new SKColor(0, 0, 0, 0), new SKColor(0, 0, 0, va)],
                [0.45f, 1.0f],
                SKShaderTileMode.Clamp);
            using var vigPaint = new SKPaint { IsAntialias = true, Shader = vigShader };
            canvas.DrawRect(drawRect, vigPaint);
        }

        if (hasBlurMask && layer.TryGetProperty("blurMask", out var bmEl))
        {
            ApplyBlurAlphaMask(canvas, drawRect, bmEl);
            canvas.Restore();
        }
        canvas.Restore();
    }

    private static void DrawSvgLayer(SKCanvas canvas, JsonElement layer, Func<string, bool, string> resolveVirtualPath)
    {
        var vpath = GetString(layer, "path");
        var svgText = GetString(layer, "svgText");
        SKSvg? svg;
        if (!string.IsNullOrWhiteSpace(vpath))
        {
            var path = resolveVirtualPath(vpath, false);
            if (!File.Exists(path)) return;
            using var stream = File.OpenRead(path);
            svg = SafeSvgLoader.Load(stream);
        }
        else if (!string.IsNullOrWhiteSpace(svgText))
        {
            svg = SafeSvgLoader.LoadFromText(svgText);
        }
        else return;

        if (svg == null) return;
        using var ownedSvg = svg;

        var picture = ownedSvg.Picture;
        if (picture == null || picture.CullRect.Width <= 0 || picture.CullRect.Height <= 0) return;

        var dest = SKRect.Create(GetFloat(layer, "x", 0), GetFloat(layer, "y", 0),
            GetFloat(layer, "width", picture.CullRect.Width), GetFloat(layer, "height", picture.CullRect.Height));
        float scale = Math.Min(dest.Width / picture.CullRect.Width, dest.Height / picture.CullRect.Height);
        float drawW = picture.CullRect.Width * scale;
        float drawH = picture.CullRect.Height * scale;
        float ox = dest.Left + (dest.Width - drawW) / 2f;
        float oy = dest.Top + (dest.Height - drawH) / 2f;

        float opacity = Math.Clamp(GetFloat(layer, "opacity", 1f), 0f, 1f);
        canvas.Save();
        canvas.Translate(ox, oy);
        canvas.Scale(scale);
        var tintText = GetString(layer, "tintColor");
        using var tintFilter = !string.IsNullOrEmpty(tintText)
            ? SKColorFilter.CreateBlendMode(WithOpacity(ParseColor(tintText, SKColors.Black), opacity), SKBlendMode.SrcIn)
            : null;
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Color = new SKColor(255, 255, 255, (byte)Math.Round(opacity * 255f)),
            ColorFilter = tintFilter
        };
        if (tintFilter != null) paint.Color = SKColors.White;
        canvas.DrawPicture(picture, paint);
        canvas.Restore();
    }

    private static void DrawTextLayer(SKCanvas canvas, JsonElement layer, Func<string, bool, string> resolveVirtualPath)
    {
        float x = GetFloat(layer, "x", 0);
        float y = GetFloat(layer, "y", 0);
        var align = (GetString(layer, "align") ?? "left").ToLowerInvariant();

        if (layer.TryGetProperty("spans", out var spans) && spans.ValueKind == JsonValueKind.Array)
        {
            float drawX = x;
            if (align is "center" or "right")
            {
                var (measuredW, _) = LayoutOrDrawSpans(null, layer, spans, 0f, 0f, resolveVirtualPath);
                drawX = align == "center" ? x - measuredW / 2f : x - measuredW;
            }
            LayoutOrDrawSpans(canvas, layer, spans, drawX, y, resolveVirtualPath);
            return;
        }

        var text = GetString(layer, "text");
        if (string.IsNullOrEmpty(text)) return;

        float maxWidth = GetFloat(layer, "maxWidth", 0);
        float fontSize = GetFloat(layer, "fontSize", 24f);
        var family = GetString(layer, "fontFamily");
        var fontPath = GetString(layer, "fontPath");
        var weight = GetString(layer, "fontWeight") ?? "regular";
        bool italic = GetBool(layer, "italic", false);
        float opacity = Math.Clamp(GetFloat(layer, "opacity", 1f), 0f, 1f);
        float letterSpacing = GetFloat(layer, "letterSpacing", 0f);
        var color = WithOpacity(ParseColor(GetString(layer, "color"), SKColors.Black), opacity);

        using var typeface = ResolveTypeface(family, fontPath, weight, italic, resolveVirtualPath, out var fileBacked);
        using var font = CreateFont(typeface, fontSize, weight, italic, fileBacked);
        using var shadowFilter = CreateShadowFilter(layer);
        using var paint = new SKPaint { IsAntialias = true, Color = color, ImageFilter = shadowFilter };

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

        // Auto-shrink slightly if maxWidth specified and widest line exceeds maxWidth.
        float widest = 0f;
        foreach (var line in lines)
            widest = Math.Max(widest, MeasureWithLetterSpacing(font, line, letterSpacing));
        if (maxWidth > 0 && widest > maxWidth && widest > 0)
        {
            font.Size = Math.Max(8f, fontSize * (maxWidth / widest));
        }

        var metrics = font.Metrics;
        float lineStep = font.Spacing;
        // y is treated as top of text box unless baseline=true.
        float baselineY = GetBool(layer, "baseline", false) ? y : y - metrics.Ascent;
        foreach (var line in lines)
        {
            if (line.Length > 0)
            {
                float measured = MeasureWithLetterSpacing(font, line, letterSpacing);
                float simpleDrawX = align switch
                {
                    "center" => x - measured / 2f,
                    "right" => x - measured,
                    _ => x
                };
                if (Math.Abs(letterSpacing) < 0.001f)
                {
                    canvas.DrawText(line, simpleDrawX, baselineY, SKTextAlign.Left, font, paint);
                }
                else
                {
                    float cx = simpleDrawX;
                    var enumerator = StringInfo.GetTextElementEnumerator(line);
                    bool hasPrev = false;
                    while (enumerator.MoveNext())
                    {
                        var elem = enumerator.GetTextElement();
                        if (hasPrev) cx += letterSpacing;
                        canvas.DrawText(elem, cx, baselineY, SKTextAlign.Left, font, paint);
                        cx += font.MeasureText(elem);
                        hasPrev = true;
                    }
                }
            }
            baselineY += lineStep;
        }
    }

    private static (float Width, float Height) LayoutOrDrawSpans(
        SKCanvas? canvas,
        JsonElement container,
        JsonElement spans,
        float originX,
        float originY,
        Func<string, bool, string> resolveVirtualPath)
    {
        float defaultSize = GetFloat(container, "fontSize", 24f);
        var defaultFamily = GetString(container, "fontFamily");
        var defaultFontPath = GetString(container, "fontPath");
        var defaultWeight = GetString(container, "fontWeight") ?? "regular";
        bool defaultItalic = GetBool(container, "italic", false);
        float defaultOpacity = Math.Clamp(GetFloat(container, "opacity", 1f), 0f, 1f);
        var defaultColor = WithOpacity(ParseColor(GetString(container, "color"), SKColors.Black), defaultOpacity);
        float letterSpacing = GetFloat(container, "letterSpacing", 0f);
        float wrapWidth = GetFloat(container, "wrapWidth", 0f);

        float x = originX;
        float top = originY;
        float maxW = 0f;
        float maxH = 0f;
        bool hasPrev = false;

        foreach (var span in spans.EnumerateArray())
        {
            var text = GetString(span, "text");
            if (string.IsNullOrEmpty(text)) continue;

            float size = GetFloat(span, "fontSize", defaultSize);
            var family = GetString(span, "fontFamily") ?? defaultFamily;
            var fontPath = GetString(span, "fontPath") ?? defaultFontPath;
            var weight = GetString(span, "fontWeight") ?? defaultWeight;
            bool italic = span.TryGetProperty("italic", out _) ? GetBool(span, "italic", defaultItalic) : defaultItalic;
            var colorStr = GetString(span, "color");
            var color = colorStr != null ? WithOpacity(ParseColor(colorStr, defaultColor), defaultOpacity) : defaultColor;

            using var typeface = ResolveTypeface(family, fontPath, weight, italic, resolveVirtualPath, out var fileBacked);
            using var font = CreateFont(typeface, size, weight, italic, fileBacked);
            using var shadowFilter = canvas != null ? CreateShadowFilter(container) : null;
            using var paint = canvas != null
                ? new SKPaint { IsAntialias = true, Color = color, ImageFilter = shadowFilter }
                : null;

            var metrics = font.Metrics;
            float lineHeight = metrics.Descent - metrics.Ascent;
            float fontSpacing = font.Spacing;

            var enumerator = StringInfo.GetTextElementEnumerator(text);
            while (enumerator.MoveNext())
            {
                var elem = enumerator.GetTextElement();
                if (elem is "\r" or "\n" or "\r\n")
                {
                    top += fontSpacing;
                    x = originX;
                    hasPrev = false;
                    continue;
                }

                float elemW = font.MeasureText(elem);
                float leading = hasPrev ? letterSpacing : 0f;
                if (wrapWidth > 0f && hasPrev && x > originX && (x - originX) + leading + elemW > wrapWidth)
                {
                    top += fontSpacing;
                    x = originX;
                    hasPrev = false;
                    leading = 0f;
                    if (string.IsNullOrWhiteSpace(elem)) continue;
                }

                x += leading;
                if (canvas != null && paint != null)
                {
                    canvas.DrawText(elem, x, top - metrics.Ascent, SKTextAlign.Left, font, paint);
                }
                x += elemW;
                maxW = Math.Max(maxW, x - originX);
                maxH = Math.Max(maxH, (top - originY) + lineHeight);
                hasPrev = true;
            }
        }

        return (maxW, maxH);
    }

    private static SKFont CreateFont(SKTypeface typeface, float size, string weight, bool italic, bool fileBacked)
    {
        bool isBold = weight.Equals("bold", StringComparison.OrdinalIgnoreCase);
        var font = new SKFont(typeface, Math.Max(1f, size))
        {
            Subpixel = true,
            Edging = SKFontEdging.Antialias,
            Embolden = fileBacked && isBold && !typeface.IsBold,
            SkewX = fileBacked && italic && !typeface.IsItalic ? -0.25f : 0f
        };
        return font;
    }

    private static float MeasureWithLetterSpacing(SKFont font, string text, float letterSpacing)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        if (Math.Abs(letterSpacing) < 0.001f) return font.MeasureText(text);
        float w = 0f;
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        bool hasPrev = false;
        while (enumerator.MoveNext())
        {
            if (hasPrev) w += letterSpacing;
            w += font.MeasureText(enumerator.GetTextElement());
            hasPrev = true;
        }
        return w;
    }

    private static SKBitmap? ConvertWhiteToTransparent(SKBitmap source)
    {
        var info = source.Info.WithColorType(SKColorType.Rgba8888).WithAlphaType(SKAlphaType.Unpremul);
        var result = new SKBitmap(info);
        using var srcPix = source.PeekPixels();
        using var dstPix = result.PeekPixels();
        if (srcPix?.ReadPixels(dstPix) != true)
        {
            result.Dispose();
            return null;
        }
        var span = dstPix.GetPixelSpan<byte>();
        for (int i = 0; i < span.Length; i += 4)
        {
            if (span[i] == 255 && span[i + 1] == 255 && span[i + 2] == 255)
                span[i + 3] = 0;
        }
        return result;
    }

    private static void DrawLineLayer(SKCanvas canvas, JsonElement layer)
    {
        float opacity = Math.Clamp(GetFloat(layer, "opacity", 1f), 0f, 1f);
        if (opacity <= 0.001f) return;
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = GetFloat(layer, "strokeWidth", 1f),
            Color = WithOpacity(ParseColor(GetString(layer, "color"), SKColors.LightGray), opacity)
        };
        canvas.DrawLine(
            GetFloat(layer, "x1", 0), GetFloat(layer, "y1", 0),
            GetFloat(layer, "x2", 0), GetFloat(layer, "y2", 0), paint);
    }

    private static void DrawQrLayer(SKCanvas canvas, JsonElement layer)
    {
        var data = GetString(layer, "data") ?? GetString(layer, "text");
        if (string.IsNullOrEmpty(data)) return;
        var matrix = PluginQrEncoder.Encode(data);
        if (matrix == null) return;

        int n = matrix.GetLength(0);
        int quiet = Math.Clamp(GetInt(layer, "quietZone", 2), 0, 6);
        int total = n + quiet * 2;
        float x = GetFloat(layer, "x", 0);
        float y = GetFloat(layer, "y", 0);
        float w = GetFloat(layer, "width", 160);
        float h = GetFloat(layer, "height", w);
        float side = Math.Min(w, h);
        if (side <= 2) return;
        float ox = x + (w - side) / 2f;
        float oy = y + (h - side) / 2f;
        float cell = side / total;
        float opacity = Math.Clamp(GetFloat(layer, "opacity", 1f), 0f, 1f);

        var bgStr = GetString(layer, "backgroundColor");
        if (!string.IsNullOrWhiteSpace(bgStr))
        {
            using var bgPaint = new SKPaint { IsAntialias = false, Color = WithOpacity(ParseColor(bgStr, SKColors.White), opacity) };
            canvas.DrawRect(SKRect.Create(ox, oy, side, side), bgPaint);
        }
        using var fgPaint = new SKPaint { IsAntialias = false, Color = WithOpacity(ParseColor(GetString(layer, "color"), SKColors.Black), opacity) };
        for (int r = 0; r < n; r++)
        {
            for (int c = 0; c < n; c++)
            {
                if (!matrix[r, c]) continue;
                canvas.DrawRect(SKRect.Create(ox + (c + quiet) * cell, oy + (r + quiet) * cell, cell + 0.05f, cell + 0.05f), fgPaint);
            }
        }
    }

    private static (SKRect Src, SKRect Dst) ComputeCustomSrcFitRects(
        int imgW, int imgH, JsonElement srcEl, SKRect dest, string fit)
    {
        float sx = GetFloat(srcEl, "x", 0);
        float sy = GetFloat(srcEl, "y", 0);
        float sw = GetFloat(srcEl, "width", 1);
        float sh = GetFloat(srcEl, "height", 1);
        bool normalized = GetBool(srcEl, "normalized", sx <= 1.01f && sy <= 1.01f && sw <= 1.01f && sh <= 1.01f);
        if (normalized)
        {
            sx *= imgW; sy *= imgH; sw *= imgW; sh *= imgH;
        }
        sx = Math.Clamp(sx, 0, Math.Max(0, imgW - 1));
        sy = Math.Clamp(sy, 0, Math.Max(0, imgH - 1));
        sw = Math.Clamp(sw, 1, imgW - sx);
        sh = Math.Clamp(sh, 1, imgH - sy);
        var baseSrc = SKRect.Create(sx, sy, sw, sh);
        if (fit == "fill") return (baseSrc, dest);
        float srcRatio = sw / sh;
        float dstRatio = dest.Width / dest.Height;
        if (fit == "cover")
        {
            if (srcRatio > dstRatio)
            {
                float cw = sh * dstRatio;
                return (SKRect.Create(sx + (sw - cw) / 2f, sy, cw, sh), dest);
            }
            float ch = sw / dstRatio;
            return (SKRect.Create(sx, sy + (sh - ch) / 2f, sw, ch), dest);
        }
        float scale = Math.Min(dest.Width / sw, dest.Height / sh);
        float dw = sw * scale;
        float dh = sh * scale;
        return (baseSrc, SKRect.Create(dest.Left + (dest.Width - dw) / 2f, dest.Top + (dest.Height - dh) / 2f, dw, dh));
    }

    private static SKColorFilter? CreateToneColorFilter(JsonElement layer, out float vignette)
    {
        vignette = 0f;
        if (!layer.TryGetProperty("tone", out var t) || t.ValueKind != JsonValueKind.Object) return null;
        bool grayscale = GetBool(t, "grayscale", false);
        float warmth = Math.Clamp(GetFloat(t, "warmth", 0f), -1f, 1f);
        float contrast = Math.Clamp(GetFloat(t, "contrast", 0f), -1f, 1f);
        vignette = Math.Clamp(GetFloat(t, "vignette", 0f), 0f, 1f);
        if (!grayscale && Math.Abs(warmth) < 0.001f && Math.Abs(contrast) < 0.001f) return null;

        float[] m =
        [
            1, 0, 0, 0, 0,
            0, 1, 0, 0, 0,
            0, 0, 1, 0, 0,
            0, 0, 0, 1, 0
        ];
        if (grayscale)
        {
            m =
            [
                0.299f, 0.587f, 0.114f, 0, 0,
                0.299f, 0.587f, 0.114f, 0, 0,
                0.299f, 0.587f, 0.114f, 0, 0,
                0, 0, 0, 1, 0
            ];
        }
        if (Math.Abs(warmth) > 0.001f)
        {
            float wr = 1f + warmth * 0.16f;
            float wb = 1f - warmth * 0.16f;
            m[0] *= wr; m[1] *= wr; m[2] *= wr;
            m[10] *= wb; m[11] *= wb; m[12] *= wb;
        }
        if (Math.Abs(contrast) > 0.001f)
        {
            float c = Math.Max(0.2f, 1f + contrast * 0.75f);
            float off = 0.5f * (1f - c);
            for (int r = 0; r < 3; r++)
            {
                m[r * 5] *= c; m[r * 5 + 1] *= c; m[r * 5 + 2] *= c;
                m[r * 5 + 4] = m[r * 5 + 4] * c + off;
            }
        }
        return SKColorFilter.CreateColorMatrix(m);
    }

    private static void ApplyBlurAlphaMask(SKCanvas canvas, SKRect rect, JsonElement bm)
    {
        var type = (GetString(bm, "type") ?? "linear").ToLowerInvariant();
        float start = Math.Clamp(GetFloat(bm, "startOffset", 0f), 0f, 1f);
        float end = Math.Clamp(GetFloat(bm, "endOffset", 1f), start + 0.001f, 1f);
        bool invert = GetBool(bm, "invert", false);
        var c0 = new SKColor(255, 255, 255, invert ? (byte)255 : (byte)0);
        var c1 = new SKColor(255, 255, 255, invert ? (byte)0 : (byte)255);
        SKShader shader;
        if (type == "radial")
        {
            shader = SKShader.CreateRadialGradient(
                new SKPoint(rect.MidX, rect.MidY),
                Math.Max(1f, Math.Max(rect.Width, rect.Height) * 0.7f),
                [c0, c1], [start, end], SKShaderTileMode.Clamp);
        }
        else
        {
            double rad = GetFloat(bm, "angle", 90f) * Math.PI / 180.0;
            float dx = (float)Math.Cos(rad) * rect.Width * 0.5f;
            float dy = (float)Math.Sin(rad) * rect.Height * 0.5f;
            shader = SKShader.CreateLinearGradient(
                new SKPoint(rect.MidX - dx, rect.MidY - dy),
                new SKPoint(rect.MidX + dx, rect.MidY + dy),
                [c0, c1], [start, end], SKShaderTileMode.Clamp);
        }
        using var owned = shader;
        using var maskPaint = new SKPaint { Shader = owned, BlendMode = SKBlendMode.DstIn };
        canvas.DrawRect(rect, maskPaint);
    }

    public static string[] ExtractPalette(string path, int count = 5)
    {
        count = Math.Clamp(count, 1, 8);
        using var bmp = DecodeOrientedBitmap(path, 96, 96, "contain");
        if (bmp == null || bmp.Width <= 0 || bmp.Height <= 0) return [];
        var buckets = new Dictionary<int, (long Count, long R, long G, long B)>();
        var pixels = bmp.Pixels;
        foreach (var px in pixels)
        {
            if (px.Alpha < 128) continue;
            int key = ((px.Red >> 4) << 8) | ((px.Green >> 4) << 4) | (px.Blue >> 4);
            buckets.TryGetValue(key, out var cur);
            buckets[key] = (cur.Count + 1, cur.R + px.Red, cur.G + px.Green, cur.B + px.Blue);
        }
        var ranked = buckets.Values
            .Select(v =>
            {
                int r = (int)(v.R / v.Count);
                int g = (int)(v.G / v.Count);
                int b = (int)(v.B / v.Count);
                int mx = Math.Max(r, Math.Max(g, b));
                int mn = Math.Min(r, Math.Min(g, b));
                double sat = mx == 0 ? 0 : (mx - mn) / (double)mx;
                double lum = (0.299 * r + 0.587 * g + 0.114 * b) / 255.0;
                bool isExtremeNeutral = (lum > 0.91 && sat < 0.18) || (lum < 0.08 && sat < 0.25);
                double toneWeight = 1.0 - Math.Abs(lum - 0.52) * 0.55;
                double score = v.Count * (0.25 + sat * 2.2) * toneWeight;
                return (R: r, G: g, B: b, IsExtremeNeutral: isExtremeNeutral, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .ToList();

        var preferred = ranked.Where(x => !x.IsExtremeNeutral).ToList();
        var picked = new List<(int R, int G, int B)>();
        void CollectDistinct(List<(int R, int G, int B, bool IsExtremeNeutral, double Score)> source, int minDistSq)
        {
            foreach (var cand in source)
            {
                if (picked.Count >= count) return;
                bool farEnough = picked.All(p =>
                {
                    int dr = p.R - cand.R, dg = p.G - cand.G, db = p.B - cand.B;
                    return dr * dr + dg * dg + db * db >= minDistSq;
                });
                if (farEnough) picked.Add((cand.R, cand.G, cand.B));
            }
        }
        CollectDistinct(preferred, 46 * 46);
        CollectDistinct(ranked, 46 * 46);
        CollectDistinct(preferred, 24 * 24);
        foreach (var cand in ranked)
        {
            if (picked.Count >= count) break;
            if (!picked.Contains((cand.R, cand.G, cand.B)))
                picked.Add((cand.R, cand.G, cand.B));
        }
        return picked.Select(p => $"#{p.R:X2}{p.G:X2}{p.B:X2}").ToArray();
    }

    private static SKBitmap? DecodeOrientedBitmap(
        string path,
        int maxWidth = 0,
        int maxHeight = 0,
        string fit = "contain")
    {
        using var codec = SKCodec.Create(path);
        if (codec == null) return SKBitmap.Decode(path);
        SKBitmap? bitmap = null;
        float scale = ComputeDecodeScale(
            codec.Info.Width,
            codec.Info.Height,
            codec.EncodedOrigin,
            maxWidth,
            maxHeight,
            fit);
        if (scale < 0.999f)
        {
            var scaled = codec.GetScaledDimensions(scale);
            var scaledInfo = new SKImageInfo(
                Math.Max(1, scaled.Width),
                Math.Max(1, scaled.Height),
                SKColorType.Bgra8888,
                SKAlphaType.Premul);
            bitmap = SKBitmap.Decode(codec, scaledInfo);
        }
        bitmap ??= SKBitmap.Decode(codec);
        if (bitmap == null) return null;

        var origin = codec.EncodedOrigin;
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return bitmap;

        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        int w = swap ? bitmap.Height : bitmap.Width;
        int h = swap ? bitmap.Width : bitmap.Height;
        var rotated = new SKBitmap(w, h, bitmap.ColorType, bitmap.AlphaType);
        using var canvas = new SKCanvas(rotated);
        switch (origin)
        {
            case SKEncodedOrigin.BottomRight:
                canvas.RotateDegrees(180, w / 2f, h / 2f);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(w, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, h);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.TopRight:
                canvas.Scale(-1, 1, w / 2f, h / 2f);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Scale(1, -1, w / 2f, h / 2f);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(w, h);
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(90);
                break;
        }
        canvas.DrawBitmap(bitmap, 0, 0);
        bitmap.Dispose();
        return rotated;
    }

    internal static float ComputeDecodeScale(
        int encodedWidth,
        int encodedHeight,
        SKEncodedOrigin origin,
        int requestedWidth,
        int requestedHeight,
        string fit)
    {
        if (encodedWidth <= 0 || encodedHeight <= 0) return 1f;
        bool swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        double displayWidth = swap ? encodedHeight : encodedWidth;
        double displayHeight = swap ? encodedWidth : encodedHeight;
        double scale = 1d;
        if (requestedWidth > 0 && requestedHeight > 0)
        {
            double widthScale = requestedWidth / displayWidth;
            double heightScale = requestedHeight / displayHeight;
            scale = fit is "cover" or "fill"
                ? Math.Max(widthScale, heightScale)
                : Math.Min(widthScale, heightScale);
        }
        scale = Math.Min(1d, scale);
        double maxEncodedEdge = Math.Max(encodedWidth, encodedHeight);
        if (maxEncodedEdge * scale > MaxDimension)
            scale = MaxDimension / maxEncodedEdge;
        double pixels = (double)encodedWidth * encodedHeight;
        if (pixels * scale * scale > MaxCanvasPixels)
            scale = Math.Sqrt(MaxCanvasPixels / pixels);
        return (float)Math.Max(0.000001d, scale);
    }

    private static (SKRect Src, SKRect Dst) ComputeFitRects(int imgW, int imgH, SKRect dest, string fit)
    {
        if (fit == "fill")
            return (new SKRect(0, 0, imgW, imgH), dest);

        float imgRatio = (float)imgW / imgH;
        float dstRatio = dest.Width / dest.Height;

        if (fit == "cover")
        {
            if (imgRatio > dstRatio)
            {
                float cropW = imgH * dstRatio;
                float ox = (imgW - cropW) / 2f;
                return (new SKRect(ox, 0, ox + cropW, imgH), dest);
            }
            else
            {
                float cropH = imgW / dstRatio;
                float oy = (imgH - cropH) / 2f;
                return (new SKRect(0, oy, imgW, oy + cropH), dest);
            }
        }

        // contain
        float scale = Math.Min(dest.Width / imgW, dest.Height / imgH);
        float drawW = imgW * scale;
        float drawH = imgH * scale;
        float dx = dest.Left + (dest.Width - drawW) / 2f;
        float dy = dest.Top + (dest.Height - drawH) / 2f;
        return (new SKRect(0, 0, imgW, imgH), SKRect.Create(dx, dy, drawW, drawH));
    }

    private static SKTypeface ResolveTypeface(string? family, string? fontPath, string weight, bool italic,
        Func<string, bool, string> resolveVirtualPath, out bool fileBacked)
    {
        fileBacked = false;
        if (!string.IsNullOrWhiteSpace(fontPath))
        {
            try
            {
                var resolved = resolveVirtualPath(fontPath, false);
                if (File.Exists(resolved))
                {
                    var loaded = SKTypeface.FromFile(resolved);
                    if (loaded != null)
                    {
                        fileBacked = true;
                        return loaded;
                    }
                }
            }
            catch { /* fall back to system family */ }
        }
        var skWeight = weight.ToLowerInvariant() switch
        {
            "bold" => SKFontStyleWeight.Bold,
            "semibold" => SKFontStyleWeight.SemiBold,
            "medium" => SKFontStyleWeight.Medium,
            "light" => SKFontStyleWeight.Light,
            _ => SKFontStyleWeight.Normal
        };
        var slant = italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright;
        var style = new SKFontStyle(skWeight, SKFontStyleWidth.Normal, slant);
        if (!string.IsNullOrWhiteSpace(family))
        {
            var matched = SKTypeface.FromFamilyName(family, style);
            if (matched != null) return matched;
        }
        if (OperatingSystem.IsWindows())
        {
            return SKTypeface.FromFamilyName("Microsoft YaHei UI", style)
                ?? SKTypeface.FromFamilyName("Segoe UI", style)
                ?? SKTypeface.Default;
        }
        return SKTypeface.FromFamilyName("PingFang SC", style)
            ?? SKTypeface.FromFamilyName("Helvetica Neue", style)
            ?? SKTypeface.Default;
    }

    private static SKImageFilter? CreateShadowFilter(JsonElement layer)
    {
        if (!layer.TryGetProperty("shadow", out var s) || s.ValueKind != JsonValueKind.Object) return null;
        float dx = GetFloat(s, "dx", 0);
        float dy = GetFloat(s, "dy", 4);
        float blur = GetFloat(s, "blur", 8);
        var color = ParseColor(GetString(s, "color"), new SKColor(0, 0, 0, 80));
        return GetBool(s, "only", false)
            ? SKImageFilter.CreateDropShadowOnly(dx, dy, blur, blur, color)
            : SKImageFilter.CreateDropShadow(dx, dy, blur, blur, color);
    }

    private static SKColor WithOpacity(SKColor color, float opacity) =>
        new(color.Red, color.Green, color.Blue, (byte)(color.Alpha * opacity));

    internal static SKColor ParseColor(string? hex, SKColor fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        var s = hex.Trim().TrimStart('#');
        if (s.Length == 3 &&
            uint.TryParse($"{s[0]}{s[0]}{s[1]}{s[1]}{s[2]}{s[2]}", NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb3))
            return new SKColor((byte)(rgb3 >> 16), (byte)(rgb3 >> 8), (byte)rgb3, 255);
        if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb))
            return new SKColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb, 255);
        if (s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var argb))
            return new SKColor((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb, (byte)(argb >> 24));
        return fallback;
    }

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement el, string name, int fallback) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : fallback;

    private static float GetFloat(JsonElement el, string name, float fallback) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? (float)d : fallback;

    private static bool GetBool(JsonElement el, string name, bool fallback) =>
        el.TryGetProperty(name, out var v) && (v.ValueKind is JsonValueKind.True or JsonValueKind.False) ? v.GetBoolean() : fallback;
}
