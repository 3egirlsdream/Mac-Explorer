using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class InfoPanelTextPreviewParityTests
{
    private const string SampleSha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    [Fact]
    public void Stylesheet_DefinesTextPreviewMonospacePrimaryStyle_AndExifNoDataLineHeight()
    {
        var css = InfoPanelView.StylesheetCss;

        var textHostRule = ExtractCssBlock(css, ".info-preview-text-host");
        Assert.Contains("position: absolute;", textHostRule, StringComparison.Ordinal);
        Assert.Contains("inset: 0;", textHostRule, StringComparison.Ordinal);
        Assert.Contains("padding: 32px 12px 12px 12px;", textHostRule, StringComparison.Ordinal);
        Assert.Contains("overflow: auto;", textHostRule, StringComparison.Ordinal);

        var textContentRule = ExtractCssBlock(css, ".info-preview-text-content");
        Assert.Contains("font-family: Menlo, Monaco, \"Cascadia Mono\", Consolas, monospace;", textContentRule, StringComparison.Ordinal);
        Assert.DoesNotContain("var(--font-mono)", textContentRule, StringComparison.Ordinal);
        Assert.Contains("font-size: 12px;", textContentRule, StringComparison.Ordinal);
        Assert.Contains("line-height: 14px;", textContentRule, StringComparison.Ordinal);
        Assert.Contains("color: var(--text-primary);", textContentRule, StringComparison.Ordinal);
        Assert.DoesNotContain("var(--text-secondary)", textContentRule, StringComparison.Ordinal);
        Assert.Contains("white-space: pre;", textContentRule, StringComparison.Ordinal);
        Assert.Contains("display: block;", textContentRule, StringComparison.Ordinal);

        var noDataRule = ExtractCssBlock(css, ".info-exif-no-data");
        Assert.Contains("font-size: 12px;", noDataRule, StringComparison.Ordinal);
        Assert.Contains("line-height: 17px;", noDataRule, StringComparison.Ordinal);
        Assert.Contains("color: var(--text-muted);", noDataRule, StringComparison.Ordinal);

        // Keep already-aligned metadata (28px) and ready hash (39px) rules intact.
        var baseRowRule = ExtractCssBlock(css, ".info-field-row");
        Assert.Contains("min-height: 28px;", baseRowRule, StringComparison.Ordinal);
        var readyHashRowRule = ExtractCssBlock(css, ".info-field-row.hash-row.hash-ready");
        Assert.Contains("min-height: 39px;", readyHashRowRule, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TextPreview_ReadyState_AppliesExplicitMonospaceFontPrimaryForegroundAndBaselineOnSpan()
    {
        var entry = CreateLocalTextEntry("notes.txt", 128);
        var textLoadedTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new InfoPanelView(entry);
        view.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => Task.FromResult<string?>(SampleSha256),
            textSnippetLoader: (_, _) => Task.FromResult<string?>("Project notes\nSecond line"),
            onInvalidated: () =>
            {
                if (!view.IsPreviewLoadingForTesting && view.CurrentTextSnippetForTesting != null)
                    textLoadedTcs.TrySetResult(true);
            });

        view.MountForTesting();
        try
        {
            await textLoadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var tree = view.BuildForTesting();

            var previewSurface = Assert.IsType<Div>(FindPreviewSurface(tree));
            Assert.Equal("text", previewSurface.Attributes["data-preview-state"]);

            var textHost = Assert.Single(
                previewSurface.Children.OfType<Div>(),
                child => HasClass(child, "info-preview-text-host"));
            var hostStyle = ExtractStyleText(textHost.Style);
            Assert.Contains("padding:32px 12px 12px 12px;", hostStyle, StringComparison.Ordinal);
            Assert.Contains("overflow:auto;", hostStyle, StringComparison.Ordinal);
            Assert.DoesNotContain("var(--font-mono)", hostStyle, StringComparison.Ordinal);
            Assert.DoesNotContain("var(--text-secondary)", hostStyle, StringComparison.Ordinal);

            var textSpan = Assert.Single(
                textHost.Children.OfType<Span>(),
                child => HasClass(child, "info-preview-text-content"));
            Assert.Equal("true", textSpan.Attributes["data-preview-text"]);

            var spanStyle = ExtractStyleText(textSpan.Style);
            Assert.Contains($"font-family:{InfoPanelView.TextPreviewMonoFontFamily};", spanStyle, StringComparison.Ordinal);
            Assert.DoesNotContain("var(--font-mono)", spanStyle, StringComparison.Ordinal);
            Assert.Contains("font-size:12px;", spanStyle, StringComparison.Ordinal);
            Assert.Contains("line-height:14px;", spanStyle, StringComparison.Ordinal);
            Assert.DoesNotContain("line-height:1.45", spanStyle, StringComparison.Ordinal);
            Assert.Contains("color:var(--text-primary);", spanStyle, StringComparison.Ordinal);
            Assert.DoesNotContain("var(--text-secondary)", spanStyle, StringComparison.Ordinal);
            Assert.Contains("white-space:pre;", spanStyle, StringComparison.Ordinal);
            Assert.Contains("display:block;", spanStyle, StringComparison.Ordinal);
            Assert.Contains("text-align:left;", spanStyle, StringComparison.Ordinal);

            // Top-left TXT kind badge remains rendered alongside the preview host.
            Assert.Single(previewSurface.Children.OfType<Span>());
        }
        finally
        {
            view.UnmountForTesting();
        }
    }

    [Fact]
    public async Task TextPreview_LoadingAndFailureStates_KeepLoadingAndFallbackContracts()
    {
        var pendingText = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fallbackTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = CreateLocalTextEntry("broken.txt", 64);
        var view = new InfoPanelView(entry);
        view.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => Task.FromResult<string?>(SampleSha256),
            textSnippetLoader: (_, _) => pendingText.Task,
            onInvalidated: () =>
            {
                if (!view.IsPreviewLoadingForTesting && view.CurrentTextSnippetForTesting == null)
                    fallbackTcs.TrySetResult(true);
            });

        view.MountForTesting();
        try
        {
            // While text snippet is loading, preview remains in loading state without a text span.
            var loadingTree = view.BuildForTesting();
            var loadingSurface = Assert.IsType<Div>(FindPreviewSurface(loadingTree));
            Assert.Equal("loading", loadingSurface.Attributes["data-preview-state"]);
            Assert.Empty(CollectSpans(loadingSurface).Where(span => HasClass(span, "info-preview-text-content")));

            // On text load failure, preview falls back cleanly.
            pendingText.TrySetException(new IOException("unreadable text"));
            await fallbackTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var fallbackTree = view.BuildForTesting();
            var fallbackSurface = Assert.IsType<Div>(FindPreviewSurface(fallbackTree));
            Assert.Equal("fallback", fallbackSurface.Attributes["data-preview-state"]);
            Assert.Empty(CollectSpans(fallbackSurface).Where(span => HasClass(span, "info-preview-text-content")));
        }
        finally
        {
            pendingText.TrySetCanceled();
            view.UnmountForTesting();
        }
    }

    [Fact]
    public async Task ExifNoDataLabel_AppliesExplicitLineHeight_WithoutAlteringMetadataOrHashRows()
    {
        var entry = CreateLocalTextEntry("exif-empty.txt", 256);
        var readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var view = new InfoPanelView(entry);
        view.ConfigureForTesting(
            uiPost: static action => action(),
            hashCalculator: (_, _, _) => Task.FromResult<string?>(SampleSha256),
            textSnippetLoader: (_, _) => Task.FromResult<string?>("Project notes"),
            onInvalidated: () =>
            {
                if (view.IsHashReady)
                    readyTcs.TrySetResult(true);
            });

        view.MountForTesting();
        try
        {
            await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var tree = view.BuildForTesting();

            var noDataSpan = Assert.Single(
                CollectSpans(tree),
                span => HasClass(span, "info-exif-no-data"));
            Assert.Equal("true", noDataSpan.Attributes["data-exif-empty"]);

            var noDataStyle = ExtractStyleText(noDataSpan.Style);
            Assert.Contains("font-size:12px;", noDataStyle, StringComparison.Ordinal);
            Assert.Contains("line-height:17px;", noDataStyle, StringComparison.Ordinal);
            Assert.Contains("color:var(--text-muted);", noDataStyle, StringComparison.Ordinal);

            // Metadata (6x 28px) and ready hash (39px) row structure remains untouched.
            var rows = CollectDivs(tree).Where(div => HasClass(div, "info-field-row")).ToList();
            Assert.Equal(7, rows.Count);
            Assert.True(HasClass(rows[0], "first-row"));
            Assert.True(HasClass(rows[6], "hash-row"));
            Assert.True(HasClass(rows[6], "hash-ready"));
        }
        finally
        {
            view.UnmountForTesting();
        }
    }

    private static FileSystemEntry CreateLocalTextEntry(string name, long size) => new()
    {
        Name = name,
        FullPath = Path.Combine(Path.GetTempPath(), $"awaui-info-panel-text-parity-{name}"),
        Extension = ".txt",
        Size = size,
        IsDirectory = false,
        Created = new DateTime(2026, 1, 2, 10, 20, 0, DateTimeKind.Local),
        LastModified = new DateTime(2026, 1, 3, 11, 30, 0, DateTimeKind.Local)
    };

    private static Div? FindPreviewSurface(Node root)
        => CollectDivs(root).FirstOrDefault(div => HasClass(div, "info-preview-surface"));

    private static List<Div> CollectDivs(Node? node)
    {
        var results = new List<Div>();
        VisitDivs(node, results);
        return results;
    }

    private static void VisitDivs(Node? node, List<Div> results)
    {
        if (node is Div div)
        {
            results.Add(div);
            foreach (var child in div.Children)
                VisitDivs(child, results);
        }
        else if (node is AwBackdropGlassSurface glass)
        {
            VisitDivs(glass.Child, results);
        }
    }

    private static List<Span> CollectSpans(Node? node)
    {
        var results = new List<Span>();
        VisitSpans(node, results);
        return results;
    }

    private static void VisitSpans(Node? node, List<Span> results)
    {
        if (node is Span span)
        {
            results.Add(span);
        }
        else if (node is Div div)
        {
            foreach (var child in div.Children)
                VisitSpans(child, results);
        }
        else if (node is AwBackdropGlassSurface glass)
        {
            VisitSpans(glass.Child, results);
        }
    }

    private static bool HasClass(Div div, string className)
        => HasClassText(div.Class.Text, className);

    private static bool HasClass(Span span, string className)
        => HasClassText(span.Class.Text, className);

    private static bool HasClassText(string? classText, string className)
        => !string.IsNullOrWhiteSpace(classText)
           && classText
               .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
               .Contains(className, StringComparer.Ordinal);

    private static string ExtractStyleText(object? style)
    {
        if (style is null) return string.Empty;
        if (style is string s) return s;
        var type = style.GetType();
        foreach (var propName in new[] { "Text", "CssText", "Value", "Raw" })
        {
            var prop = type.GetProperty(propName);
            if (prop?.GetValue(style) is string value)
                return value;
        }
        return style.ToString() ?? string.Empty;
    }

    private static string ExtractCssBlock(string css, string selector)
    {
        var pattern = $@"(?m)^{Regex.Escape(selector)}\s*\{{(?<body>[^}}]*)\}}";
        var match = Regex.Match(css, pattern);
        Assert.True(match.Success, $"Expected CSS selector '{selector}' in InfoPanelView.StylesheetCss.");
        return match.Groups["body"].Value;
    }
}
