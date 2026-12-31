using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using AwAUI.UI;
using Icons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Styles;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class FreshGallerySidebarVisualParityTests
{
    [Theory]
    [InlineData(false, "#2463D4", "#1D1D1F")]
    [InlineData(true, "#8AB4FF", "#E5E7EB")]
    public void GalleryActionBar_ActiveAndInactiveIconColors_ResolveConcreteHexInLightAndDarkThemes(
        bool dark,
        string expectedActiveHex,
        string expectedInactiveHex)
    {
        var previousDark = ThemeStylesheet.IsDark;
        var previousBackdrop = ThemeStylesheet.IsThemedBackdrop;
        var tempPath = Path.Combine(Path.GetTempPath(), $"fresh-gallery-parity-{Guid.NewGuid():N}.png");

        try
        {
            WriteTinyPng(tempPath);
            ThemeStylesheet.Apply(dark, themedBackdrop: false);

            var entry = new FileSystemEntry
            {
                Name = Path.GetFileName(tempPath),
                FullPath = tempPath,
                Extension = ".png",
                Size = new FileInfo(tempPath).Length,
                LastModified = File.GetLastWriteTimeUtc(tempPath),
                IsDirectory = false,
                IsVirtual = false,
                IsWritable = true
            };

            var view = new FileGalleryView
            {
                Entries = [entry],
                SelectedEntry = entry,
                CurrentDirectoryPath = Path.GetDirectoryName(tempPath),
                IsInfoPanelOpen = false
            };

            // Initial render: checkerboard active by default, zoom and info inactive.
            var initialTree = view.RenderNodeTree();
            AssertActionButtonIcon(
                initialTree,
                actionId: "checkerboard",
                iconPath: Icons.Checkerboard,
                expectedActive: true,
                expectedHex: expectedActiveHex);
            AssertActionButtonIcon(
                initialTree,
                actionId: "zoom",
                iconPath: Icons.Resize,
                expectedActive: false,
                expectedHex: expectedInactiveHex);
            AssertActionButtonIcon(
                initialTree,
                actionId: "info",
                iconPath: Icons.Info,
                expectedActive: false,
                expectedHex: expectedInactiveHex);

            // Toggle checkerboard off, zoom on, info panel open.
            Assert.True(view.DispatchKey("c"));
            Assert.True(view.DispatchKey("z"));
            view.IsInfoPanelOpen = true;

            var toggledTree = view.RenderNodeTree();
            AssertActionButtonIcon(
                toggledTree,
                actionId: "checkerboard",
                iconPath: Icons.Checkerboard,
                expectedActive: false,
                expectedHex: expectedInactiveHex);
            AssertActionButtonIcon(
                toggledTree,
                actionId: "zoom",
                iconPath: Icons.Resize,
                expectedActive: true,
                expectedHex: expectedActiveHex);
            AssertActionButtonIcon(
                toggledTree,
                actionId: "info",
                iconPath: Icons.Info,
                expectedActive: true,
                expectedHex: expectedActiveHex);
        }
        finally
        {
            ThemeStylesheet.Apply(previousDark, previousBackdrop);
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public void SidebarSectionHeader_AvoidsVerticalPaddingBloatWhilePreservingScrollRowAndFooterMetrics()
    {
        var scrollRule = ExtractCssRuleBody(FinderSidebarView.SidebarStylesCss, ".fsb-scroll");
        Assert.Contains("padding: 8px 4px 6px 4px;", scrollRule, StringComparison.Ordinal);

        var headerRule = ExtractCssRuleBody(FinderSidebarView.SidebarStylesCss, ".fsb-section-header");
        Assert.Contains("min-height: 24px;", headerRule, StringComparison.Ordinal);
        Assert.Contains("padding: 0 6px 0 10px;", headerRule, StringComparison.Ordinal);

        var toggleRule = ExtractCssRuleBody(FinderSidebarView.SidebarStylesCss, ".fsb-toggle-btn");
        Assert.Contains("height: 22px;", toggleRule, StringComparison.Ordinal);

        var itemRule = ExtractCssRuleBody(FinderSidebarView.SidebarStylesCss, ".fsb-item");
        Assert.Contains("min-height: 28px;", itemRule, StringComparison.Ordinal);

        var footerRule = ExtractCssRuleBody(FinderSidebarView.SidebarStylesCss, ".fsb-footer");
        Assert.Contains("padding: 6px 4px;", footerRule, StringComparison.Ordinal);
    }

    private static void WriteTinyPng(string path)
    {
        using var bmp = new SKBitmap(2, 2);
        using var img = SKImage.FromBitmap(bmp);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        encoded.SaveTo(fs);
    }

    private static void AssertActionButtonIcon(
        Node root,
        string actionId,
        string iconPath,
        bool expectedActive,
        string expectedHex)
    {
        var button = FindActionButton(root, actionId);
        Assert.NotNull(button);

        var classText = button!.Class.Text ?? string.Empty;
        if (expectedActive)
            Assert.Contains("active", classText, StringComparison.Ordinal);
        else
            Assert.DoesNotContain("active", classText, StringComparison.Ordinal);

        var actualColor = button.Attributes["data-icon-color"];
        Assert.NotNull(actualColor);
        Assert.Equal(expectedHex, actualColor);
        Assert.DoesNotContain("var(", actualColor!, StringComparison.Ordinal);

        var iconImage = FindFirstImage(button);
        Assert.NotNull(iconImage);

        var expectedImage = FluentIcon.Create(iconPath, 16, expectedHex);
        Assert.Same(expectedImage.Source, iconImage!.Source);
    }

    private static Div? FindActionButton(Node? node, string actionId)
    {
        foreach (var current in EnumerateNodes(node))
        {
            if (current is Div div
                && string.Equals(div.Attributes["data-action"], actionId, StringComparison.Ordinal))
            {
                return div;
            }
        }
        return null;
    }

    private static Image? FindFirstImage(Node? node)
    {
        foreach (var current in EnumerateNodes(node))
        {
            if (current is Image image)
                return image;
        }
        return null;
    }

    private static IEnumerable<Node> EnumerateNodes(Node? root)
    {
        if (root == null) yield break;
        var stack = new Stack<Node>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            yield return current;

            if (current is Div div)
            {
                for (var i = div.Children.Count - 1; i >= 0; i--)
                    stack.Push(div.Children[i]);
            }
            else if (current is AwBackdropGlassSurface glass && glass.Child != null)
            {
                stack.Push(glass.Child);
            }
        }
    }

    private static string ExtractCssRuleBody(string css, string selector)
    {
        var pattern = $@"(?m)^{Regex.Escape(selector)}\s*\{{([^}}]*)\}}";
        var match = Regex.Match(css, pattern);
        Assert.True(match.Success, $"Expected CSS rule '{selector}' in FinderSidebarView.SidebarStylesCss.");
        return match.Groups[1].Value;
    }
}
