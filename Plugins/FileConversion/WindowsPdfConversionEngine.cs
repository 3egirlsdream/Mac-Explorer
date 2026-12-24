using SkiaSharp;

namespace MacExplorer.Services.Impl;

internal static class WindowsPdfConversionEngine
{
    private const float A4ShortPt = 595f;
    private const float A4LongPt = 842f;
    private const float MarginPt = 48f;

    internal static Task ImagesToPdfAsync(
        IReadOnlyList<string> sources,
        string outputPath,
        string layout,
        Action<double>? onProgress,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            if (sources.Count == 0)
                throw new InvalidDataException(ConversionLocalization.Get("请至少选择一个本地文件。"));

            var useA4 = string.Equals(layout, "a4", StringComparison.OrdinalIgnoreCase);
            var created = false;
            try
            {
                using var doc = SKDocument.CreatePdf(outputPath)
                    ?? throw new IOException(ConversionLocalization.Get("转换未生成有效文件。"));
                created = true;

                for (var i = 0; i < sources.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    using var bitmap = DecodeOrientedBitmap(sources[i]);
                    if (bitmap == null || bitmap.Width <= 0 || bitmap.Height <= 0)
                        throw new InvalidDataException(ConversionLocalization.Get("无法读取图像文件。"));

                    float pageW;
                    float pageH;
                    SKRect destRect;
                    if (useA4)
                    {
                        var landscape = bitmap.Width > bitmap.Height;
                        pageW = landscape ? A4LongPt : A4ShortPt;
                        pageH = landscape ? A4ShortPt : A4LongPt;
                        var innerW = pageW - MarginPt * 2f;
                        var innerH = pageH - MarginPt * 2f;
                        var scale = Math.Min(innerW / bitmap.Width, innerH / bitmap.Height);
                        var drawW = bitmap.Width * scale;
                        var drawH = bitmap.Height * scale;
                        var left = (pageW - drawW) * 0.5f;
                        var top = (pageH - drawH) * 0.5f;
                        destRect = new SKRect(left, top, left + drawW, top + drawH);
                    }
                    else
                    {
                        pageW = bitmap.Width;
                        pageH = bitmap.Height;
                        destRect = new SKRect(0, 0, pageW, pageH);
                    }

                    using var canvas = doc.BeginPage(pageW, pageH);
                    canvas.Clear(SKColors.White);
                    using var image = SKImage.FromBitmap(bitmap);
                    canvas.DrawImage(image, destRect, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
                    doc.EndPage();
                    onProgress?.Invoke((i + 1) * 100.0 / sources.Count);
                }

                doc.Close();
            }
            catch
            {
                if (created)
                {
                    try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                }
                throw;
            }
        }, token);
    }

    internal static Task TextToPdfAsync(
        string text,
        bool isMarkdown,
        string outputPath,
        CancellationToken token)
    {
        return Task.Run(() =>
        {
            var created = false;
            try
            {
                using var doc = SKDocument.CreatePdf(outputPath)
                    ?? throw new IOException(ConversionLocalization.Get("转换未生成有效文件。"));
                created = true;

                var fonts = new FontPalette();
                try
                {
                    var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
                    var rawLines = normalized.Split('\n');
                    const float contentW = A4ShortPt - MarginPt * 2f;
                    var y = MarginPt;
                    SKCanvas? canvas = null;
                    var pageCount = 0;

                    void StartPage()
                    {
                        if (canvas != null)
                        {
                            doc.EndPage();
                            canvas.Dispose();
                        }
                        canvas = doc.BeginPage(A4ShortPt, A4LongPt);
                        canvas.Clear(SKColors.White);
                        y = MarginPt;
                        pageCount++;
                    }

                    void EnsureSpace(float height)
                    {
                        if (canvas == null || y + height > A4LongPt - MarginPt)
                            StartPage();
                    }

                    StartPage();
                    var inCodeBlock = false;
                    using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0x1E, 0x20, 0x24) };
                    using var rulePaint = new SKPaint { Color = new SKColor(0xD4, 0xD7, 0xDC), StrokeWidth = 0.75f };
                    using var codeBgPaint = new SKPaint { Color = new SKColor(0xF5, 0xF6, 0xF8) };

                    foreach (var rawLine in rawLines)
                    {
                        token.ThrowIfCancellationRequested();

                        if (isMarkdown && rawLine.TrimStart().StartsWith("```", StringComparison.Ordinal))
                        {
                            inCodeBlock = !inCodeBlock;
                            y += 4f;
                            continue;
                        }

                        var line = rawLine.Replace("\t", "    ");
                        var fontSize = 11f;
                        var bold = false;
                        var mono = inCodeBlock;
                        var indent = 0f;
                        var extraBefore = 0f;
                        var extraAfter = 3f;

                        if (isMarkdown && !inCodeBlock)
                        {
                            var trimmed = line.Trim();
                            if (trimmed is "---" or "***" or "___")
                            {
                                EnsureSpace(14f);
                                y += 6f;
                                canvas!.DrawLine(MarginPt, y, A4ShortPt - MarginPt, y, rulePaint);
                                y += 8f;
                                continue;
                            }

                            if (trimmed.Length == 0)
                            {
                                y += 8f;
                                continue;
                            }

                            var headingLevel = CountLeadingHashes(line);
                            if (headingLevel > 0)
                            {
                                line = line[headingLevel..].TrimStart();
                                fontSize = headingLevel switch { 1 => 20f, 2 => 16f, 3 => 13.5f, _ => 12f };
                                bold = true;
                                extraBefore = headingLevel == 1 ? 6f : 10f;
                                extraAfter = 5f;
                            }
                            else if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
                            {
                                line = "• " + trimmed[2..];
                                indent = 12f;
                            }
                        }
                        else if (line.Length == 0)
                        {
                            y += inCodeBlock ? 12f : 8f;
                            continue;
                        }

                        if (mono)
                        {
                            fontSize = 9.5f;
                            extraAfter = 2f;
                            paint.Color = new SKColor(0x24, 0x29, 0x2F);
                        }
                        else
                        {
                            paint.Color = new SKColor(0x1E, 0x20, 0x24);
                        }

                        y += extraBefore;
                        var lineHeight = fontSize * 1.45f;
                        var maxWidth = Math.Max(40f, contentW - indent);
                        var wrapped = WrapLine(line, maxWidth, fontSize, bold, mono, fonts);

                        foreach (var segment in wrapped)
                        {
                            EnsureSpace(lineHeight);
                            var drawX = MarginPt + indent;
                            if (mono)
                            {
                                canvas!.DrawRect(new SKRect(MarginPt, y - 1f, A4ShortPt - MarginPt, y + lineHeight - 1f), codeBgPaint);
                                drawX += 6f;
                            }
                            var baseline = y + fontSize;
                            DrawMixedRuns(canvas!, segment, drawX, baseline, fontSize, bold, mono, fonts, paint);
                            y += lineHeight;
                        }

                        y += extraAfter;
                    }

                    if (canvas != null)
                    {
                        doc.EndPage();
                        canvas.Dispose();
                    }
                    else if (pageCount == 0)
                    {
                        using var empty = doc.BeginPage(A4ShortPt, A4LongPt);
                        empty.Clear(SKColors.White);
                        doc.EndPage();
                    }

                    doc.Close();
                }
                finally
                {
                    fonts.Dispose();
                }
            }
            catch
            {
                if (created)
                {
                    try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                }
                throw;
            }
        }, token);
    }

    private static int CountLeadingHashes(string line)
    {
        var i = 0;
        while (i < line.Length && i < 6 && line[i] == '#') i++;
        return i > 0 && i < line.Length && line[i] == ' ' ? i : 0;
    }

    private static List<string> WrapLine(string line, float maxWidth, float fontSize, bool bold, bool mono, FontPalette fonts)
    {
        var result = new List<string>();
        if (line.Length == 0)
        {
            result.Add("");
            return result;
        }

        var start = 0;
        while (start < line.Length)
        {
            var end = start;
            var width = 0f;
            while (end < line.Length)
            {
                var chLen = char.IsHighSurrogate(line[end]) && end + 1 < line.Length && char.IsLowSurrogate(line[end + 1]) ? 2 : 1;
                var piece = line.Substring(end, chLen);
                var pieceWidth = MeasureMixedText(piece, fontSize, bold, mono, fonts);
                if (end > start && width + pieceWidth > maxWidth)
                    break;
                width += pieceWidth;
                end += chLen;
            }

            // Prefer breaking on whitespace when wrapping English words.
            if (end < line.Length)
            {
                var ws = line.LastIndexOf(' ', end - 1, end - start);
                if (ws > start + 2)
                {
                    result.Add(line[start..ws]);
                    start = ws + 1;
                    continue;
                }
            }

            result.Add(line[start..end]);
            start = end;
        }

        return result;
    }

    private static float MeasureMixedText(string text, float fontSize, bool bold, bool mono, FontPalette fonts)
    {
        var total = 0f;
        foreach (var (tf, run) in SplitRuns(text, bold, mono, fonts))
        {
            using var font = new SKFont(tf, fontSize);
            total += font.MeasureText(run);
        }
        return total;
    }

    private static void DrawMixedRuns(SKCanvas canvas, string text, float x, float baseline, float fontSize, bool bold, bool mono, FontPalette fonts, SKPaint paint)
    {
        var cursor = x;
        foreach (var (tf, run) in SplitRuns(text, bold, mono, fonts))
        {
            using var font = new SKFont(tf, fontSize);
            canvas.DrawText(run, cursor, baseline, SKTextAlign.Left, font, paint);
            cursor += font.MeasureText(run);
        }
    }

    private static List<(SKTypeface Typeface, string Text)> SplitRuns(string text, bool bold, bool mono, FontPalette fonts)
    {
        var runs = new List<(SKTypeface, string)>();
        if (text.Length == 0) return runs;

        var start = 0;
        var current = fonts.Resolve(char.ConvertToUtf32(text, 0), bold, mono);
        var i = char.IsSurrogatePair(text, 0) ? 2 : 1;
        while (i < text.Length)
        {
            var cp = char.ConvertToUtf32(text, i);
            var step = char.IsSurrogatePair(text, i) ? 2 : 1;
            var next = fonts.Resolve(cp, bold, mono);
            if (!ReferenceEquals(next, current))
            {
                runs.Add((current, text[start..i]));
                start = i;
                current = next;
            }
            i += step;
        }
        runs.Add((current, text[start..]));
        return runs;
    }

    private static SKBitmap? DecodeOrientedBitmap(string path)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(ConversionLocalization.Get("源文件不存在。"), path);

        using var codec = SKCodec.Create(path);
        if (codec == null) return SKBitmap.Decode(path);

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        var raw = new SKBitmap(info);
        var status = codec.GetPixels(info, raw.GetPixels());
        if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            raw.Dispose();
            return SKBitmap.Decode(path);
        }

        var origin = codec.EncodedOrigin;
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default)
            return raw;

        var swapped = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var dstW = swapped ? raw.Height : raw.Width;
        var dstH = swapped ? raw.Width : raw.Height;
        var rotated = new SKBitmap(new SKImageInfo(dstW, dstH, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(rotated))
        {
            switch (origin)
            {
                case SKEncodedOrigin.TopRight:
                    canvas.Scale(-1, 1);
                    canvas.Translate(-dstW, 0);
                    break;
                case SKEncodedOrigin.BottomRight:
                    canvas.Translate(dstW, dstH);
                    canvas.RotateDegrees(180);
                    break;
                case SKEncodedOrigin.BottomLeft:
                    canvas.Scale(1, -1);
                    canvas.Translate(0, -dstH);
                    break;
                case SKEncodedOrigin.LeftTop:
                    canvas.Scale(-1, 1);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightTop:
                    canvas.Translate(dstW, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightBottom:
                    canvas.Translate(dstW, dstH);
                    canvas.RotateDegrees(-90);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.LeftBottom:
                    canvas.Translate(0, dstH);
                    canvas.RotateDegrees(-90);
                    break;
            }
            canvas.DrawBitmap(raw, 0, 0);
        }
        raw.Dispose();
        return rotated;
    }

    private sealed class FontPalette : IDisposable
    {
        private readonly SKFontManager _mgr = SKFontManager.Default;
        private readonly SKTypeface _body;
        private readonly SKTypeface _bold;
        private readonly SKTypeface _cjk;
        private readonly SKTypeface _cjkBold;
        private readonly SKTypeface _mono;
        private readonly Dictionary<int, SKTypeface> _fallbackCache = new();
        private readonly List<SKTypeface> _owned = [];

        public FontPalette()
        {
            _body = Track(_mgr.MatchCharacter('A') ?? SKTypeface.Default);
            _bold = Track(_mgr.MatchFamily(_body.FamilyName, SKFontStyle.Bold) ?? _body);
            _cjk = Track(_mgr.MatchCharacter('中') ?? _body);
            _cjkBold = Track(_mgr.MatchFamily(_cjk.FamilyName, SKFontStyle.Bold) ?? _cjk);
            _mono = Track(
                _mgr.MatchFamily("Consolas")
                ?? _mgr.MatchFamily("Cascadia Mono")
                ?? _mgr.MatchFamily("Courier New")
                ?? _body);
        }

        private SKTypeface Track(SKTypeface tf)
        {
            if (!_owned.Any(x => ReferenceEquals(x, tf)) && !ReferenceEquals(tf, SKTypeface.Default))
                _owned.Add(tf);
            return tf;
        }

        public SKTypeface Resolve(int codePoint, bool bold, bool mono)
        {
            if (mono && codePoint < 0x2E80 && _mono.ContainsGlyph(codePoint))
                return _mono;

            var preferred = codePoint >= 0x2E80
                ? (bold ? _cjkBold : _cjk)
                : (bold ? _bold : _body);
            if (preferred.ContainsGlyph(codePoint))
                return preferred;

            if (_cjk.ContainsGlyph(codePoint))
                return bold ? _cjkBold : _cjk;

            if (_fallbackCache.TryGetValue(codePoint, out var cached))
                return cached;

            var matched = _mgr.MatchCharacter(codePoint) ?? preferred;
            if (!ReferenceEquals(matched, preferred) && !ReferenceEquals(matched, SKTypeface.Default))
                Track(matched);
            _fallbackCache[codePoint] = matched;
            return matched;
        }

        public void Dispose()
        {
            foreach (var tf in _owned)
            {
                try { tf.Dispose(); } catch { }
            }
            _owned.Clear();
            _fallbackCache.Clear();
        }
    }
}
