using System;
using System.Threading;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text;
using AwAUI.UI;
using MacExplorer.Services;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using AwFontWeight = global::AwAUI.Graphics.Text.FontWeight;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Pixel-accurate file name label for <see cref="FileGalleryView"/> matching legacy
/// <c>Controls/FileNameText.cs</c> and <c>Views/FileGalleryView.axaml</c>:
/// measures rendered glyph widths via AwAUI <see cref="TextEngine"/>, applies grapheme-safe
/// middle ellipsis (preserving file extensions) or end ellipsis according to
/// <c>file_name_truncation_mode</c>, reacts live to settings/typography/theme changes,
/// and adapts immediately to container resize and filmstrip height zoom.
/// </summary>
public sealed class GalleryFileName : global::AwAUI.UI.Component
{
    public enum TruncationMode
    {
        Middle,
        End
    }

    internal const string TruncationSettingKey = "file_name_truncation_mode";

    private readonly record struct LayoutCacheKey(
        string Text,
        int FontSizeHalfPx,
        int WidthPx,
        AwFontWeight Weight,
        bool MiddleMode);

    private readonly record struct CachedLayout(
        string FittedText,
        TextLayout Layout,
        float FullWidth);

    private static WeakReference<TextEngine>? s_lastTextEngineRef;

    public string Text { get; set; } = string.Empty;
    public float FontSize { get; set; } = 13f;
    public float LineHeight { get; set; }
    public AwFontWeight FontWeight { get; set; } = AwFontWeight.Normal;
    public Color Color { get; set; } = Color.FromRgb(29, 29, 31);
    public TextAlign TextAlign { get; set; } = TextAlign.Left;
    public float MaxWidth { get; set; } = 360f;
    public bool StretchWidth { get; set; } = true;
    public TruncationMode? ModeOverride { get; set; }
    public ISettingsService? Settings { get; set; }
    public ITypographyService? Typography { get; set; }

    private readonly Ref<Element> _surfaceRef = new();
    private readonly BoundedLruDictionary<LayoutCacheKey, CachedLayout> _layoutCache = new(16);
    private TextEngine? _cacheEngine;
    private TextEngine? _lastTextEngine;
    private ISettingsService? _subscribedSettings;
    private ITypographyService? _subscribedTypography;
    private Action<bool>? _themeChangedHandler;
    private TruncationMode _appliedMode = TruncationMode.Middle;
    private FontSizePreset _appliedTypographyPreset = FontSizePreset.Standard;
    private float _builtDesiredWidth;
    private float _measuredDesiredWidth;
    private int _paintVersion;
    private int _widthResyncPosted;

    internal string LastRenderedText { get; private set; } = string.Empty;
    internal float LastMeasuredWidth { get; private set; }
    internal float LastAppliedFontSize { get; private set; }
    internal TruncationMode LastAppliedMode { get; private set; } = TruncationMode.Middle;
    internal int PaintVersionForTest => _paintVersion;
    internal int CacheCountForTest => _layoutCache.Count;

    public static TruncationMode ParseTruncationMode(string? raw)
        => string.Equals(raw?.Trim(), "End", StringComparison.OrdinalIgnoreCase)
            ? TruncationMode.End
            : TruncationMode.Middle;

    internal static float ResolveTypographyScale(FontSizePreset preset) => preset switch
    {
        FontSizePreset.Small => 0.9f,
        FontSizePreset.Large => 1.15f,
        _ => 1f
    };

    /// <summary>
    /// Truncates <paramref name="name"/> to fit within <paramref name="maxWidth"/> using
    /// grapheme-cluster boundaries (safe for CJK, emoji, surrogate pairs, and combining marks).
    /// Reuses <see cref="MillerColumnsView.FormatEntryName"/> for 1:1 parity with <c>Controls/FileNameText.cs</c>.
    /// </summary>
    public static string FitText(
        string name,
        float maxWidth,
        Func<string, float> measureWidth,
        TruncationMode mode)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        return MillerColumnsView.FormatEntryName(
            name,
            maxWidth,
            measureWidth,
            middleMode: mode == TruncationMode.Middle);
    }

    internal TruncationMode ResolveTruncationMode()
    {
        if (ModeOverride.HasValue)
            return ModeOverride.Value;
        var settings = ResolveSettings();
        return ParseTruncationMode(settings?.Get(TruncationSettingKey));
    }

    internal FontSizePreset ResolveTypographyPreset()
        => ResolveTypography()?.CurrentPreset ?? FontSizePreset.Standard;

    internal float ResolveEffectiveFontSize()
    {
        var scale = ResolveTypographyScale(ResolveTypographyPreset());
        return MathF.Max(8f, MathF.Round(MathF.Max(1f, FontSize) * scale * 2f) * 0.5f);
    }

    private ISettingsService? ResolveSettings()
        => Settings ?? App.Services?.GetService<ISettingsService>();

    private ITypographyService? ResolveTypography()
        => Typography ?? App.Services?.GetService<ITypographyService>();

    protected override bool CanAdoptProps(global::AwAUI.UI.Component next)
        => next is GalleryFileName;

    protected override bool PropsEqual(global::AwAUI.UI.Component next)
    {
        if (next is not GalleryFileName o) return false;
        return string.Equals(Text, o.Text, StringComparison.Ordinal)
            && MathF.Abs(FontSize - o.FontSize) < 0.01f
            && MathF.Abs(LineHeight - o.LineHeight) < 0.01f
            && FontWeight.Equals(o.FontWeight)
            && Color.R == o.Color.R && Color.G == o.Color.G && Color.B == o.Color.B && Color.A == o.Color.A
            && TextAlign == o.TextAlign
            && MathF.Abs(MaxWidth - o.MaxWidth) < 0.25f
            && StretchWidth == o.StretchWidth
            && ModeOverride == o.ModeOverride
            && ReferenceEquals(Settings, o.Settings)
            && ReferenceEquals(Typography, o.Typography);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component next)
    {
        if (next is not GalleryFileName o) return;
        var metricsChanged = !string.Equals(Text, o.Text, StringComparison.Ordinal)
            || MathF.Abs(FontSize - o.FontSize) >= 0.01f
            || MathF.Abs(LineHeight - o.LineHeight) >= 0.01f
            || !FontWeight.Equals(o.FontWeight)
            || MathF.Abs(MaxWidth - o.MaxWidth) >= 0.25f
            || StretchWidth != o.StretchWidth
            || ModeOverride != o.ModeOverride;
        var settingsChanged = !ReferenceEquals(Settings, o.Settings);
        var typographyChanged = !ReferenceEquals(Typography, o.Typography);

        Text = o.Text;
        FontSize = o.FontSize;
        LineHeight = o.LineHeight;
        FontWeight = o.FontWeight;
        Color = o.Color;
        TextAlign = o.TextAlign;
        MaxWidth = o.MaxWidth;
        StretchWidth = o.StretchWidth;
        ModeOverride = o.ModeOverride;
        Settings = o.Settings;
        Typography = o.Typography;

        if (metricsChanged)
            _measuredDesiredWidth = 0f;

        if (settingsChanged && _subscribedSettings != null)
            RebindSettingsSubscription();
        if (typographyChanged && _subscribedTypography != null)
            RebindTypographySubscription();

        _appliedMode = ResolveTruncationMode();
        _appliedTypographyPreset = ResolveTypographyPreset();
        _paintVersion++;
        if (IsMounted)
            Invalidate();
    }

    protected override void OnMount()
    {
        base.OnMount();
        RebindSettingsSubscription();
        RebindTypographySubscription();
        _themeChangedHandler = _ =>
        {
            _paintVersion++;
            PostPaintOrInvalidate(needsLayout: false);
        };
        ThemeStylesheet.Changed += _themeChangedHandler;

        var mode = ResolveTruncationMode();
        var preset = ResolveTypographyPreset();
        if (mode != _appliedMode || preset != _appliedTypographyPreset)
        {
            var layoutChanged = preset != _appliedTypographyPreset;
            _appliedMode = mode;
            _appliedTypographyPreset = preset;
            _layoutCache.Clear();
            if (layoutChanged) _measuredDesiredWidth = 0f;
            _paintVersion++;
            if (IsMounted) Invalidate();
        }
    }

    protected override void OnUnmount()
    {
        DetachSettingsSubscription();
        DetachTypographySubscription();
        if (_themeChangedHandler != null)
        {
            ThemeStylesheet.Changed -= _themeChangedHandler;
            _themeChangedHandler = null;
        }
        _layoutCache.Clear();
        _cacheEngine = null;
        _lastTextEngine = null;
        Interlocked.Exchange(ref _widthResyncPosted, 0);
        base.OnUnmount();
    }

    private void RebindSettingsSubscription()
    {
        DetachSettingsSubscription();
        var settings = ResolveSettings();
        if (settings == null) return;
        _subscribedSettings = settings;
        settings.SettingChanged += OnSettingChanged;
    }

    private void DetachSettingsSubscription()
    {
        if (_subscribedSettings == null) return;
        _subscribedSettings.SettingChanged -= OnSettingChanged;
        _subscribedSettings = null;
    }

    private void RebindTypographySubscription()
    {
        DetachTypographySubscription();
        var typography = ResolveTypography();
        if (typography == null) return;
        _subscribedTypography = typography;
        typography.TypographyChanged += OnTypographyChanged;
    }

    private void DetachTypographySubscription()
    {
        if (_subscribedTypography == null) return;
        _subscribedTypography.TypographyChanged -= OnTypographyChanged;
        _subscribedTypography = null;
    }

    private void OnSettingChanged(string key)
    {
        if (!string.Equals(key, TruncationSettingKey, StringComparison.OrdinalIgnoreCase))
            return;
        var nextMode = ResolveTruncationMode();
        if (nextMode == _appliedMode)
            return;
        _appliedMode = nextMode;
        _layoutCache.Clear();
        _paintVersion++;
        PostPaintOrInvalidate(needsLayout: false);
    }

    private void OnTypographyChanged(object? sender, TypographyChangedEventArgs e)
    {
        _appliedTypographyPreset = e.Preset;
        _layoutCache.Clear();
        _measuredDesiredWidth = 0f;
        _paintVersion++;
        PostPaintOrInvalidate(needsLayout: true);
    }

    private void PostPaintOrInvalidate(bool needsLayout)
    {
        if (!IsMounted) return;
        void Apply()
        {
            if (!IsMounted) return;
            if (!needsLayout && _surfaceRef.Current is { } el)
            {
                el.MarkDirty(ElementDirtyFlags.Paint);
                return;
            }
            Invalidate();
        }

        if (Dispatcher.UIThread.CheckAccess())
            Apply();
        else
            Dispatcher.UIThread.Post(Apply);
    }

    protected override Node Build()
    {
        _appliedMode = ResolveTruncationMode();
        _appliedTypographyPreset = ResolveTypographyPreset();

        var effectiveFont = ResolveEffectiveFontSize();
        var scale = effectiveFont / MathF.Max(1f, FontSize);
        var effectiveHeight = LineHeight > 0f
            ? MathF.Ceiling(LineHeight * scale)
            : MathF.Ceiling(effectiveFont * 1.35f);
        var clampedMaxW = MathF.Max(1f, MaxWidth);

        string widthCss;
        if (StretchWidth)
        {
            _builtDesiredWidth = 0f;
            widthCss = $"width:100%;max-width:{clampedMaxW:0.#}px;min-width:0;";
        }
        else
        {
            var desiredW = ComputeDesiredWidth(Text, effectiveFont, FontWeight, clampedMaxW);
            _builtDesiredWidth = desiredW;
            widthCss = $"width:{desiredW:0.#}px;max-width:100%;min-width:0;flex-shrink:1;";
        }

        var surface = new DrawingSurface
        {
            Ref = _surfaceRef,
            Style = $"{widthCss}height:{effectiveHeight:0.#}px;min-height:{effectiveHeight:0.#}px;display:block;",
            ClipToBounds = true,
            AlwaysRepaint = false,
            PaintVersion = _paintVersion,
            Draw = Paint
        };
        if (!string.IsNullOrEmpty(Text))
            surface.Attributes["title"] = Text;
        return surface;
    }

    private float ComputeDesiredWidth(string text, float fontSize, AwFontWeight weight, float maxWidth)
    {
        if (string.IsNullOrEmpty(text)) return 1f;
        if (_measuredDesiredWidth > 0.5f)
            return MathF.Min(maxWidth, _measuredDesiredWidth);

        var engine = _lastTextEngine;
        if (engine == null && s_lastTextEngineRef != null)
            s_lastTextEngineRef.TryGetTarget(out engine);

        if (engine != null)
        {
            try
            {
                var fullW = MeasureFullWidth(engine, text, fontSize, weight);
                var desired = MathF.Max(1f, MathF.Min(maxWidth, MathF.Ceiling(fullW) + 2f));
                _measuredDesiredWidth = desired;
                return desired;
            }
            catch
            {
                // Fall back to deterministic estimate if the text engine is unavailable before first paint.
            }
        }

        return MathF.Max(1f, MathF.Min(maxWidth, MathF.Ceiling(EstimateTextWidth(text, fontSize, weight)) + 2f));
    }

    private void Paint(DrawingSurfacePaintContext ctx)
        => PaintCore(ctx.TextEngine, ctx.DrawingContext, ctx.ContentBox.Width, ctx.ContentBox.Height);

    internal string PaintCore(TextEngine engine, DrawingContext dc, float width, float height)
    {
        _lastTextEngine = engine;
        s_lastTextEngineRef = new WeakReference<TextEngine>(engine);

        if (width <= 0.5f || height <= 0.5f || string.IsNullOrEmpty(Text))
        {
            LastRenderedText = string.Empty;
            LastMeasuredWidth = MathF.Max(0f, width);
            return string.Empty;
        }

        var mode = ResolveTruncationMode();
        var fontSize = ResolveEffectiveFontSize();
        _appliedMode = mode;
        _appliedTypographyPreset = ResolveTypographyPreset();
        var cached = GetOrCreateLayout(engine, Text, fontSize, FontWeight, width, mode);

        LastRenderedText = cached.FittedText;
        LastMeasuredWidth = width;
        LastAppliedFontSize = fontSize;
        LastAppliedMode = mode;

        if (!StretchWidth && _builtDesiredWidth > 0f)
        {
            var targetW = MathF.Max(1f, MathF.Min(MathF.Max(1f, MaxWidth), MathF.Ceiling(cached.FullWidth) + 2f));
            if (MathF.Abs(targetW - _builtDesiredWidth) > 1.5f)
            {
                _measuredDesiredWidth = targetW;
                ScheduleWidthResync();
            }
        }

        dc.Save();
        dc.ClipRect(new Rect(0f, 0f, width, height), true);
        try
        {
            var layout = cached.Layout;
            var drawW = MathF.Min(width, layout.Width);
            var drawX = TextAlign switch
            {
                TextAlign.Center => MathF.Max(0f, MathF.Round((width - drawW) * 0.5f)),
                TextAlign.Right => MathF.Max(0f, MathF.Round(width - drawW)),
                _ => 0f
            };
            var drawY = MathF.Max(0f, MathF.Round((height - layout.Height) * 0.5f));
            layout.Paint(dc, new Point(drawX, drawY), Color);
        }
        finally
        {
            dc.Restore();
        }

        return cached.FittedText;
    }

    private void ScheduleWidthResync()
    {
        if (!IsMounted) return;
        if (Interlocked.CompareExchange(ref _widthResyncPosted, 1, 0) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _widthResyncPosted, 0);
            if (IsMounted) Invalidate();
        });
    }

    private CachedLayout GetOrCreateLayout(
        TextEngine engine,
        string text,
        float fontSize,
        AwFontWeight weight,
        float availableWidth,
        TruncationMode mode)
    {
        if (!ReferenceEquals(_cacheEngine, engine))
        {
            _layoutCache.Clear();
            _cacheEngine = engine;
        }

        var fontHalf = Math.Max(2, (int)MathF.Round(fontSize * 2f));
        var actualFont = fontHalf * 0.5f;
        var widthPx = Math.Max(1, (int)MathF.Floor(availableWidth));
        var middleMode = mode == TruncationMode.Middle;
        var key = new LayoutCacheKey(text, fontHalf, widthPx, weight, middleMode);

        if (_layoutCache.TryGetValue(key, out var cached))
            return cached;

        var measureStyle = new ParagraphStyle
        {
            TextAlign = TextAlign.Left,
            MaxLines = 1,
            Ellipsis = null,
            TextStyle = new TextStyle
            {
                FontSize = actualFont,
                FontWeight = weight,
                Color = Color.FromRgb(0, 0, 0)
            }
        };

        var fullLayout = engine.CreateLayout(text, measureStyle, 100000f);
        var fullWidth = fullLayout.Width;

        string fitted;
        TextLayout drawLayout;
        if (fullWidth <= widthPx + 0.01f)
        {
            fitted = text;
            drawLayout = fullLayout;
        }
        else
        {
            fitted = FitText(
                text,
                widthPx,
                candidate => engine.CreateLayout(candidate, measureStyle, 100000f).Width,
                mode);

            var fittedLayout = engine.CreateLayout(fitted, measureStyle, 100000f);
            if (fittedLayout.Width > widthPx + 0.01f)
            {
                // Extreme narrow width where even "…" + extension exceeds the box:
                // let TextEngine ellipsize cleanly at the exact pixel boundary.
                var fallbackStyle = new ParagraphStyle
                {
                    TextAlign = TextAlign.Left,
                    MaxLines = 1,
                    Ellipsis = "…",
                    TextStyle = new TextStyle
                    {
                        FontSize = actualFont,
                        FontWeight = weight,
                        Color = Color.FromRgb(0, 0, 0)
                    }
                };
                drawLayout = engine.CreateLayout(fitted, fallbackStyle, widthPx);
            }
            else
            {
                drawLayout = fittedLayout;
            }
        }

        cached = new CachedLayout(fitted, drawLayout, fullWidth);
        _layoutCache.Set(key, cached);
        return cached;
    }

    private static float MeasureFullWidth(TextEngine engine, string text, float fontSize, AwFontWeight weight)
    {
        var style = new ParagraphStyle
        {
            TextAlign = TextAlign.Left,
            MaxLines = 1,
            Ellipsis = null,
            TextStyle = new TextStyle
            {
                FontSize = fontSize,
                FontWeight = weight,
                Color = Color.FromRgb(0, 0, 0)
            }
        };
        return engine.CreateLayout(text, style, 100000f).Width;
    }

    private static float EstimateTextWidth(string text, float fontSize, AwFontWeight weight)
    {
        var weightScale = weight.Equals(AwFontWeight.SemiBold) ? 1.06f
            : weight.Equals(AwFontWeight.Medium) ? 1.03f
            : 1.0f;
        var total = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsLowSurrogate(ch)) continue;
            var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is System.Globalization.UnicodeCategory.NonSpacingMark
                or System.Globalization.UnicodeCategory.EnclosingMark)
                continue;
            if (ch >= 0x2E80 || char.IsHighSurrogate(ch)) total += fontSize * 1.02f;
            else if (char.IsUpper(ch) || ch is 'm' or 'w' or '@' or '%') total += fontSize * 0.72f;
            else if (ch is 'i' or 'l' or 'I' or 't' or 'f' or '.' or ',' or ':' or ' ') total += fontSize * 0.34f;
            else total += fontSize * 0.58f;
        }
        return total * weightScale;
    }
}
