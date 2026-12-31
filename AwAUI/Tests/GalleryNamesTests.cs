using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text;
using AwAUI.Text.Testing;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using Xunit;
using AwFontWeight = global::AwAUI.Graphics.Text.FontWeight;

namespace MacExplorer.AwAUI.Tests;

public sealed class GalleryNamesTests
{
    private sealed class InMemorySettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public event Action<string>? SettingChanged;

        public string? Get(string key)
            => _values.TryGetValue(key, out var v) ? v : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            if (typeof(T) == typeof(double) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return (T)(object)d;
            if (typeof(T) == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
                return (T)(object)i;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b))
                return (T)(object)b;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            var changed = !_values.TryGetValue(key, out var prev) || !string.Equals(prev, value, StringComparison.Ordinal);
            _values[key] = value;
            if (changed) SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
            => Set(key, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.OrdinalIgnoreCase);
    }

    private sealed class FakeTypographyService : ITypographyService
    {
        public FontSizePreset CurrentPreset { get; private set; } = FontSizePreset.Standard;
        public event EventHandler<TypographyChangedEventArgs>? TypographyChanged;

        public void Initialize() { }

        public void SetPreset(FontSizePreset preset)
        {
            if (CurrentPreset == preset) return;
            CurrentPreset = preset;
            TypographyChanged?.Invoke(this, new TypographyChangedEventArgs { Preset = preset });
        }
    }

    private static Node InvokeBuild(global::AwAUI.UI.Component component)
    {
        var method = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Build method not found on {component.GetType().Name}.");
        return (Node)method.Invoke(component, null)!;
    }

    private static void InvokeLifecycle(global::AwAUI.UI.Component component, string methodName)
    {
        var method = typeof(global::AwAUI.UI.Component).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{methodName} method not found on {component.GetType().Name}.");
        method.Invoke(component, null);
    }

    private static void SetField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    private static void FindAll<T>(Node? node, List<T> results) where T : Node
    {
        if (node == null) return;
        if (node is T match) results.Add(match);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                FindAll(child, results);
        }
        else if (node is AwBackdropGlassSurface glass)
        {
            FindAll(glass.Child, results);
        }
        else if (node is global::AwAUI.UI.Component comp && node is not GalleryFileName)
        {
            FindAll(InvokeBuild(comp), results);
        }
    }

    private static FileSystemEntry MakeEntry(string name, bool isDirectory = false)
    {
        var ext = isDirectory ? string.Empty : System.IO.Path.GetExtension(name);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = "/tmp/gallery-test/" + name,
            IsDirectory = isDirectory,
            Extension = ext,
            Size = isDirectory ? 0 : 4096,
            LastModified = new DateTime(2026, 6, 15, 10, 30, 0)
        };
    }

    private static float MeasureWithTestEngine(TextEngine engine, string text, float fontSize, AwFontWeight weight)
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

    private static float MeasureProportionalPixels(string text)
    {
        var total = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (char.IsLowSurrogate(ch)) continue;
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark or UnicodeCategory.Format)
                continue;
            if (ch == '…') total += 10f;
            else if (char.IsHighSurrogate(ch)) total += 16f;
            else if (ch >= 0x2E80) total += 14f;
            else if (ch is 'W' or 'M' or 'm' or 'w') total += 10f;
            else if (ch is 'i' or 'l' or 'I' or '.' or '_') total += 4f;
            else total += 7.5f;
        }
        return total;
    }

    private static bool IsValidUtf16(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                    return false;
                i++;
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return false;
            }
        }
        return true;
    }

    private static bool HasOrphanCombiningMark(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(value[i]);
            if (cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)
            {
                if (i == 0 || value[i - 1] == '…')
                    return true;
            }
        }
        return false;
    }

    [Fact]
    public void GalleryFileName_MiddleEllipsis_PreservesExtensionByActualPixelWidth()
    {
        var settings = new InMemorySettingsService(); // unset defaults to Middle
        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        const string longName = "quarterly_product_roadmap_presentation_final_v2.pdf";

        var label = new GalleryFileName
        {
            Text = longName,
            FontSize = 15f,
            FontWeight = AwFontWeight.SemiBold,
            MaxWidth = 360f,
            Settings = settings
        };

        var fullWidth = MeasureWithTestEngine(engine, longName, 15f, AwFontWeight.SemiBold);
        var wideRendered = label.PaintCore(engine, dc, fullWidth + 40f, 24f);
        Assert.Equal(longName, wideRendered);

        var mediumWidth = MathF.Max(80f, fullWidth * 0.55f);
        var narrowWidth = MathF.Max(50f, fullWidth * 0.30f);

        var mediumRendered = label.PaintCore(engine, dc, mediumWidth, 24f);
        var narrowRendered = label.PaintCore(engine, dc, narrowWidth, 24f);

        Assert.Contains("…", mediumRendered, StringComparison.Ordinal);
        Assert.EndsWith(".pdf", mediumRendered, StringComparison.Ordinal);
        Assert.StartsWith("quart", mediumRendered, StringComparison.Ordinal);
        Assert.True(MeasureWithTestEngine(engine, mediumRendered, 15f, AwFontWeight.SemiBold) <= mediumWidth + 0.5f);

        Assert.Contains("…", narrowRendered, StringComparison.Ordinal);
        Assert.EndsWith(".pdf", narrowRendered, StringComparison.Ordinal);
        Assert.True(MeasureWithTestEngine(engine, narrowRendered, 15f, AwFontWeight.SemiBold) <= narrowWidth + 0.5f);
        Assert.True(mediumRendered.Length > narrowRendered.Length,
            $"Expected wider pixel budget ({mediumWidth}) to keep more chars than narrow ({narrowWidth}): '{mediumRendered}' vs '{narrowRendered}'");
    }

    [Fact]
    public void GalleryFileName_EndEllipsis_TruncatesTrailingWhenSettingIsEnd()
    {
        var settings = new InMemorySettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        const string longName = "quarterly_product_roadmap_presentation_final_v2.pdf";

        var label = new GalleryFileName
        {
            Text = longName,
            FontSize = 15f,
            FontWeight = AwFontWeight.SemiBold,
            MaxWidth = 360f,
            Settings = settings
        };

        var fullWidth = MeasureWithTestEngine(engine, longName, 15f, AwFontWeight.SemiBold);
        var targetWidth = MathF.Max(60f, fullWidth * 0.45f);
        var rendered = label.PaintCore(engine, dc, targetWidth, 24f);

        Assert.Equal(GalleryFileName.TruncationMode.End, label.LastAppliedMode);
        Assert.EndsWith("…", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain(".pdf", rendered, StringComparison.Ordinal);
        Assert.StartsWith("quart", rendered, StringComparison.Ordinal);
        Assert.True(MeasureWithTestEngine(engine, rendered, 15f, AwFontWeight.SemiBold) <= targetWidth + 0.5f);
    }

    [Fact]
    public void GalleryFileName_RuntimeSettingSwitch_ReactsLiveAndUnsubscribesOnUnmount()
    {
        var settings = new InMemorySettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");
        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        const string longName = "annual_financial_summary_report_2026_final.docx";

        var label = new GalleryFileName
        {
            Text = longName,
            FontSize = 14f,
            FontWeight = AwFontWeight.Medium,
            MaxWidth = 360f,
            Settings = settings
        };

        InvokeLifecycle(label, "OnMount");

        var fullWidth = MeasureWithTestEngine(engine, longName, 14f, AwFontWeight.Medium);
        var boxWidth = MathF.Max(70f, fullWidth * 0.45f);

        var middleRendered = label.PaintCore(engine, dc, boxWidth, 22f);
        Assert.Equal(GalleryFileName.TruncationMode.Middle, label.LastAppliedMode);
        Assert.Contains("…", middleRendered, StringComparison.Ordinal);
        Assert.EndsWith(".docx", middleRendered, StringComparison.Ordinal);
        Assert.Equal(1, label.CacheCountForTest);

        var versionBeforeSwitch = label.PaintVersionForTest;
        settings.Set(GalleryFileName.TruncationSettingKey, "End");

        Assert.True(label.PaintVersionForTest > versionBeforeSwitch);
        Assert.Equal(0, label.CacheCountForTest);

        var endRendered = label.PaintCore(engine, dc, boxWidth, 22f);
        Assert.Equal(GalleryFileName.TruncationMode.End, label.LastAppliedMode);
        Assert.EndsWith("…", endRendered, StringComparison.Ordinal);
        Assert.DoesNotContain(".docx", endRendered, StringComparison.Ordinal);

        // Switch back to Middle at runtime
        var versionBeforeRestore = label.PaintVersionForTest;
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");
        Assert.True(label.PaintVersionForTest > versionBeforeRestore);

        var restoredMiddle = label.PaintCore(engine, dc, boxWidth, 22f);
        Assert.Equal(middleRendered, restoredMiddle);

        // Unmount cleanly detaches SettingChanged subscription
        InvokeLifecycle(label, "OnUnmount");
        var versionAfterUnmount = label.PaintVersionForTest;
        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        Assert.Equal(versionAfterUnmount, label.PaintVersionForTest);
    }

    [Fact]
    public void GalleryFileName_TypographyZoomAndFilmstripResize_AdaptPixelTruncation()
    {
        var settings = new InMemorySettingsService();
        var typography = new FakeTypographyService();
        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        const string longName = "summer_vacation_mountain_panorama_2026.jpeg";

        var label = new GalleryFileName
        {
            Text = longName,
            FontSize = 18f,
            LineHeight = 26f,
            FontWeight = AwFontWeight.SemiBold,
            MaxWidth = 360f,
            Settings = settings,
            Typography = typography
        };
        InvokeLifecycle(label, "OnMount");

        var fullStdWidth = MeasureWithTestEngine(engine, longName, 18f, AwFontWeight.SemiBold);
        var boxWidth = MathF.Max(90f, fullStdWidth * 0.55f);

        var stdRendered = label.PaintCore(engine, dc, boxWidth, 26f);
        Assert.Equal(18f, label.LastAppliedFontSize);

        var verBeforeLarge = label.PaintVersionForTest;
        typography.SetPreset(FontSizePreset.Large);
        Assert.True(label.PaintVersionForTest > verBeforeLarge);
        Assert.Equal(0, label.CacheCountForTest);

        var largeRendered = label.PaintCore(engine, dc, boxWidth, 30f);
        Assert.True(label.LastAppliedFontSize > 18f);
        Assert.EndsWith(".jpeg", largeRendered, StringComparison.Ordinal);

        typography.SetPreset(FontSizePreset.Small);
        var smallRendered = label.PaintCore(engine, dc, boxWidth, 24f);
        Assert.True(label.LastAppliedFontSize < 18f);
        Assert.EndsWith(".jpeg", smallRendered, StringComparison.Ordinal);
        Assert.True(smallRendered.Length >= stdRendered.Length && stdRendered.Length >= largeRendered.Length,
            $"Expected Small ({smallRendered.Length}) >= Standard ({stdRendered.Length}) >= Large ({largeRendered.Length})");

        InvokeLifecycle(label, "OnUnmount");

        // Filmstrip height zoom (84 -> 108 -> 168) updates GalleryFileName MaxWidth on every tile
        var entry = MakeEntry(longName);
        var gallery = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            Settings = settings,
            Typography = typography
        };

        float BuildFilmstripTileMaxWidth(float stripHeight)
        {
            SetField(gallery, "_filmstripHeight", stripHeight);
            var tree = InvokeBuild(gallery);
            var names = new List<GalleryFileName>();
            FindAll(tree, names);
            var tileName = names.Single(n => Equals(n.Key, $"gallery-tile-name:{entry.FullPath}"));
            return tileName.MaxWidth;
        }

        var wMin = BuildFilmstripTileMaxWidth(84f);
        var wDef = BuildFilmstripTileMaxWidth(108f);
        var wMax = BuildFilmstripTileMaxWidth(168f);

        Assert.True(wMin < wDef && wDef < wMax, $"Expected tile width to scale with filmstrip zoom: {wMin} < {wDef} < {wMax}");

        var tileLabel = new GalleryFileName
        {
            Text = longName,
            FontSize = 10.5f,
            Settings = settings
        };
        var fitMin = tileLabel.PaintCore(engine, dc, wMin, 14f);
        var fitMax = tileLabel.PaintCore(engine, dc, wMax, 14f);
        Assert.EndsWith(".jpeg", fitMin, StringComparison.Ordinal);
        Assert.EndsWith(".jpeg", fitMax, StringComparison.Ordinal);
        Assert.True(fitMax.Length > fitMin.Length,
            $"Expected zoomed filmstrip ({wMax}px -> '{fitMax}') to retain more text than compact ({wMin}px -> '{fitMin}')");
    }

    [Fact]
    public void GalleryFileName_NonAsciiCombiningCharsAndSurrogates_NeverBreakGraphemes()
    {
        // 1. CJK filename preserves extension and fits pixel width
        const string cjk = "2026年春季产品发布会视觉设计规范最终确认稿.pdf";
        var cjkFitted = GalleryFileName.FitText(cjk, 180f, MeasureProportionalPixels, GalleryFileName.TruncationMode.Middle);
        Assert.Contains("…", cjkFitted, StringComparison.Ordinal);
        Assert.EndsWith(".pdf", cjkFitted, StringComparison.Ordinal);
        Assert.True(MeasureProportionalPixels(cjkFitted) <= 180.01f);
        Assert.True(IsValidUtf16(cjkFitted));

        // 2. NFD combining diacritics (macOS APFS decomposed UTF-8) never separate base + combining mark
        const string nfd = "cafe\u0301_re\u0301sume\u0301_e\u0301cole_na\u0069\u0308ve_presentation_2026.docx";
        for (var width = 70f; width <= 260f; width += 11f)
        {
            var mid = GalleryFileName.FitText(nfd, width, MeasureProportionalPixels, GalleryFileName.TruncationMode.Middle);
            Assert.EndsWith(".docx", mid, StringComparison.Ordinal);
            Assert.True(IsValidUtf16(mid));
            Assert.False(HasOrphanCombiningMark(mid), $"Middle mode orphaned combining mark at width {width}: '{mid}'");
            Assert.True(MeasureProportionalPixels(mid) <= width + 0.01f);

            var end = GalleryFileName.FitText(nfd, width, MeasureProportionalPixels, GalleryFileName.TruncationMode.End);
            Assert.True(IsValidUtf16(end));
            Assert.False(HasOrphanCombiningMark(end), $"End mode orphaned combining mark at width {width}: '{end}'");
            Assert.True(MeasureProportionalPixels(end) <= width + 0.01f);
        }

        // 3. Surrogate pairs & ZWJ emoji sequences stay valid UTF-16 and preserve extension
        const string emoji = "👨‍👩‍👧‍👦🎉🚀_family_summer_vacation_highlights_2026.heic";
        for (var width = 80f; width <= 260f; width += 15f)
        {
            var mid = GalleryFileName.FitText(emoji, width, MeasureProportionalPixels, GalleryFileName.TruncationMode.Middle);
            Assert.EndsWith(".heic", mid, StringComparison.Ordinal);
            Assert.True(IsValidUtf16(mid), $"Broken UTF-16 surrogate pair in middle mode at width {width}");
            Assert.True(MeasureProportionalPixels(mid) <= width + 0.01f);

            var end = GalleryFileName.FitText(emoji, width, MeasureProportionalPixels, GalleryFileName.TruncationMode.End);
            Assert.True(IsValidUtf16(end), $"Broken UTF-16 surrogate pair in end mode at width {width}");
            Assert.True(MeasureProportionalPixels(end) <= width + 0.01f);
        }

        // 4. Multi-dot archive preserves final extension; leading-dot hidden file truncates balanced middle
        var multiDot = GalleryFileName.FitText("release.2026.04.final.archive.tar.gz", 120f, MeasureProportionalPixels, GalleryFileName.TruncationMode.Middle);
        Assert.EndsWith(".gz", multiDot, StringComparison.Ordinal);
        Assert.Contains("…", multiDot, StringComparison.Ordinal);

        var dotFile = GalleryFileName.FitText(".gitignore_very_long_repository_configuration", 120f, MeasureProportionalPixels, GalleryFileName.TruncationMode.Middle);
        Assert.StartsWith(".git", dotFile, StringComparison.Ordinal);
        Assert.Contains("…", dotFile, StringComparison.Ordinal);
        Assert.EndsWith("tion", dotFile, StringComparison.Ordinal);

        // 5. Extreme narrow width where even "… + extension" overflows does not crash
        var engine = new TestTextEngine();
        var dc = new DrawingContext(128);
        var tinyLabel = new GalleryFileName
        {
            Text = "a.superlongcustomextensionname",
            FontSize = 14f,
            ModeOverride = GalleryFileName.TruncationMode.Middle
        };
        var tinyResult = tinyLabel.PaintCore(engine, dc, 24f, 20f);
        Assert.NotEmpty(tinyResult);
        Assert.True(IsValidUtf16(tinyResult));
    }

    [Fact]
    public void FileGalleryView_FolderPlaceholderBarAndFilmstrip_UseGalleryFileNameWithExpectedConfigs()
    {
        var settings = new InMemorySettingsService();
        var typography = new FakeTypographyService();
        var folder = MakeEntry("2026年产品发布会设计资产汇总归档目录", isDirectory: true);
        var doc = MakeEntry("2026年季度财务审计汇总报告_最终确认版.pdf", isDirectory: false);

        // 1. Folder selected -> Folder card (FileGalleryView.axaml:34) + Action bar + Filmstrip
        var folderGallery = new FileGalleryView
        {
            Entries = [folder, doc],
            SelectedEntry = folder,
            Settings = settings,
            Typography = typography
        };
        var folderTree = InvokeBuild(folderGallery);
        var folderNames = new List<GalleryFileName>();
        FindAll(folderTree, folderNames);

        var folderCardName = Assert.Single(folderNames, n => Equals(n.Key, "gallery-folder-name"));
        Assert.Equal(folder.DisplayName, folderCardName.Text);
        Assert.Equal(360f, folderCardName.MaxWidth);
        Assert.Equal(TextAlign.Center, folderCardName.TextAlign);
        Assert.Equal(AwFontWeight.SemiBold, folderCardName.FontWeight);
        Assert.Same(settings, folderCardName.Settings);
        Assert.Same(typography, folderCardName.Typography);

        var barName = Assert.Single(folderNames, n => Equals(n.Key, "gallery-bar-name"));
        Assert.Equal(folder.DisplayName, barName.Text);
        Assert.Equal(190f, barName.MaxWidth);
        Assert.Equal(TextAlign.Left, barName.TextAlign);
        Assert.False(barName.StretchWidth);

        var tileNames = folderNames.Where(n => n.Key is string key && key.StartsWith("gallery-tile-name:", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, tileNames.Count);
        Assert.All(tileNames, t =>
        {
            Assert.True(t.StretchWidth);
            Assert.Equal(TextAlign.Center, t.TextAlign);
            Assert.Same(settings, t.Settings);
        });

        // Verify no raw Span displays the folder display name with trailing ellipsis
        var folderSpans = new List<Span>();
        FindAll(folderTree, folderSpans);
        Assert.DoesNotContain(folderSpans, s => s.Children.OfType<TextNode>().Any(t => string.Equals(t.Text, folder.DisplayName, StringComparison.Ordinal)));

        // 2. Non-image file selected -> Placeholder card (FileGalleryView.axaml:59) + Action bar + Filmstrip
        var docGallery = new FileGalleryView
        {
            Entries = [folder, doc],
            SelectedEntry = doc,
            Settings = settings,
            Typography = typography
        };
        var docTree = InvokeBuild(docGallery);
        var docNames = new List<GalleryFileName>();
        FindAll(docTree, docNames);

        var placeholderName = Assert.Single(docNames, n => Equals(n.Key, "gallery-placeholder-name"));
        Assert.Equal(doc.DisplayName, placeholderName.Text);
        Assert.Equal(360f, placeholderName.MaxWidth);
        Assert.Equal(TextAlign.Center, placeholderName.TextAlign);
        Assert.Equal(AwFontWeight.SemiBold, placeholderName.FontWeight);
        Assert.Same(settings, placeholderName.Settings);
        Assert.Same(typography, placeholderName.Typography);

        var docSpans = new List<Span>();
        FindAll(docTree, docSpans);
        Assert.DoesNotContain(docSpans, s => s.Children.OfType<TextNode>().Any(t => string.Equals(t.Text, doc.DisplayName, StringComparison.Ordinal)));

        // Verify DrawingSurface build produces tooltip title with full untruncated filename
        var builtSurface = Assert.IsType<DrawingSurface>(InvokeBuild(placeholderName));
        Assert.Equal(doc.DisplayName, builtSurface.Attributes["title"]);
    }

    [Fact]
    public void GalleryFileName_LayoutCache_ReusesIdenticalKeyAndSeparatesWidths()
    {
        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        var label = new GalleryFileName
        {
            Text = "design_system_tokens_specification_v4.json",
            FontSize = 13f,
            ModeOverride = GalleryFileName.TruncationMode.Middle
        };

        var first = label.PaintCore(engine, dc, 140f, 20f);
        var second = label.PaintCore(engine, dc, 140f, 20f);
        Assert.Equal(first, second);
        Assert.Equal(1, label.CacheCountForTest);

        var wider = label.PaintCore(engine, dc, 220f, 20f);
        Assert.Equal(2, label.CacheCountForTest);
        Assert.True(wider.Length >= first.Length);
    }
}
