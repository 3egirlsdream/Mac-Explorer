using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class BreadcrumbParityTests
{
    private static BreadcrumbSegment Seg(string name, string fullPath, bool hasDropdown = true) => new()
    {
        Name = name,
        DisplayName = name,
        FullPath = fullPath,
        HasDropdown = hasDropdown
    };

    private static BreadcrumbSegment[] CreateDeepFixturePath() =>
    [
        Seg("Macintosh HD", "/"),
        Seg("Users", "/Users"),
        Seg("dev", "/Users/dev"),
        Seg("Library", "/Users/dev/Library"),
        Seg("Application Support", "/Users/dev/Library/Application Support"),
        Seg("01a2c1f8-9b3e-4d7a-8c2e-5f1a9e0b3c4d", "/Users/dev/Library/Application Support/01a2c1f8-9b3e-4d7a-8c2e-5f1a9e0b3c4d"),
        Seg("old-profile", "/Users/dev/Library/Application Support/01a2c1f8-9b3e-4d7a-8c2e-5f1a9e0b3c4d/old-profile"),
        Seg("columns-fixture", "/Users/dev/Library/Application Support/01a2c1f8-9b3e-4d7a-8c2e-5f1a9e0b3c4d/old-profile/columns-fixture"),
        Seg("FKFinder", "/Users/dev/Library/Application Support/01a2c1f8-9b3e-4d7a-8c2e-5f1a9e0b3c4d/old-profile/columns-fixture/FKFinder")
    ];

    private static IEnumerable<Div> WalkDivs(Node root)
    {
        if (root is MacExplorer.AwAUI.Controls.AwBackdropGlassSurface { Child: { } content }) root = content;
        if (root is not Div div) yield break;
        yield return div;
        foreach (var child in div.Children)
        {
            foreach (var sub in WalkDivs(child))
                yield return sub;
        }
    }

    private static IEnumerable<Input> WalkInputs(Node root)
    {
        if (root is Input input)
        {
            yield return input;
            yield break;
        }
        if (root is MacExplorer.AwAUI.Controls.AwBackdropGlassSurface { Child: { } content }) root = content;
        if (root is not Div div) yield break;
        foreach (var child in div.Children)
        {
            foreach (var sub in WalkInputs(child))
                yield return sub;
        }
    }

    private static Div? FindByName(Node root, string name)
        => WalkDivs(root).FirstOrDefault(d => d.Attributes["name"] == name);

    private static List<Div> FindSegments(Node root)
        => WalkDivs(root).Where(d => d.Attributes["name"]?.StartsWith("BreadcrumbSegment_", StringComparison.Ordinal) == true).ToList();

    [Fact]
    public void DeepPathAtDesktopWidth_FoldsLeftOverflowOnly_AndKeepsTrailingSegmentsIntact()
    {
        var segments = CreateDeepFixturePath();
        // Realistic breadcrumb segments area width at 1240px window (~620px).
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 620f
        };

        var root = view.BuildNodeForTesting();

        var overflowBtn = FindByName(root, "OverflowButton");
        Assert.NotNull(overflowBtn);
        Assert.Contains("overflow", overflowBtn!.Class.Text);
        // Old Avalonia BreadcrumbBar places no static chevron after OverflowButton.
        Assert.DoesNotContain(WalkDivs(root), d => d.Class.Text.Contains("breadcrumb-separator", StringComparison.Ordinal));

        var visibleSegments = FindSegments(root);
        Assert.Equal(4, visibleSegments.Count);
        Assert.Equal(
            ["01a2c1f8-9b3e-4d7a-8c2e-5f1a9e0b3c4d", "old-profile", "columns-fixture", "FKFinder"],
            visibleSegments.Select(d => d.Attributes["data-label"]).ToArray());
        Assert.Equal(5, view.HiddenSegmentCount);
        Assert.Null(view.LastSegmentLabelMaxWidth);

        // None of the visible trailing segments should shrink or get artificially truncated.
        foreach (var seg in visibleSegments)
        {
            Assert.Contains("flex-shrink:0;", seg.Style.Text);
            Assert.DoesNotContain("max-width:", seg.Style.Text);
            Assert.DoesNotContain("text-overflow:ellipsis", seg.Style.Text);
        }

        // Last segment must not render a trailing dropdown chevron.
        Assert.Null(FindByName(root, $"BreadcrumbDropdown_{segments.Length - 1}"));
        Assert.NotNull(FindByName(root, "BreadcrumbDropdown_5"));
        Assert.NotNull(FindByName(root, "BreadcrumbDropdown_6"));
        Assert.NotNull(FindByName(root, "BreadcrumbDropdown_7"));

        // Guaranteed 24px right-edge click target remains present.
        var trailingBlank = FindByName(root, "BreadcrumbTrailingBlank");
        Assert.NotNull(trailingBlank);
        Assert.Contains("width:24px;", trailingBlank!.Style.Text);
    }

    [Fact]
    public void ShortPathOrWideBar_ShowsAllSegmentsWithoutOverflowButton()
    {
        var segments = new[]
        {
            Seg("Macintosh HD", "/"),
            Seg("Users", "/Users"),
            Seg("demo", "/Users/demo")
        };
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 600f
        };

        var root = view.BuildNodeForTesting();

        Assert.Null(FindByName(root, "OverflowButton"));
        Assert.Equal(0, view.HiddenSegmentCount);
        var visibleSegments = FindSegments(root);
        Assert.Equal(["Macintosh HD", "Users", "demo"], visibleSegments.Select(d => d.Attributes["data-label"]).ToArray());
        foreach (var seg in visibleSegments)
        {
            Assert.Contains("flex-shrink:0;", seg.Style.Text);
            Assert.DoesNotContain("max-width:", seg.Style.Text);
        }
    }

    [Fact]
    public void VeryNarrowWidth_FoldsParentsAndTruncatesOnlyLastSegment()
    {
        var segments = new[]
        {
            Seg("Macintosh HD", "/"),
            Seg("Users", "/Users"),
            Seg("super-long-final-folder-name-exceeding-narrow-bar", "/Users/super-long-final-folder-name-exceeding-narrow-bar")
        };
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 140f
        };

        var root = view.BuildNodeForTesting();

        Assert.NotNull(FindByName(root, "OverflowButton"));
        Assert.Equal(2, view.HiddenSegmentCount);
        var visibleSegments = FindSegments(root);
        var last = Assert.Single(visibleSegments);
        Assert.Equal("super-long-final-folder-name-exceeding-narrow-bar", last.Attributes["data-label"]);
        Assert.Contains("current", last.Class.Text);
        Assert.Contains("text-overflow:ellipsis;", last.Style.Text);
        Assert.NotNull(view.LastSegmentLabelMaxWidth);
        Assert.Equal(140f - BreadcrumbOverflowLayout.OverflowSlotWidth - BreadcrumbOverflowLayout.LabelHorizontalPadding,
            view.LastSegmentLabelMaxWidth!.Value, precision: 2);
        Assert.NotNull(FindByName(root, "BreadcrumbTrailingBlank"));
    }

    [Fact]
    public void SingleLongSegment_DoesNotShowOverflowButtonAndEllipsizesCleanly()
    {
        var segments = new[]
        {
            Seg("a-very-long-single-root-virtual-location-title-that-overflows", "virtual://long")
        };
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 120f
        };

        var root = view.BuildNodeForTesting();

        Assert.Null(FindByName(root, "OverflowButton"));
        Assert.Equal(0, view.HiddenSegmentCount);
        var only = Assert.Single(FindSegments(root));
        Assert.Contains("text-overflow:ellipsis;", only.Style.Text);
        Assert.Equal(120f - BreadcrumbOverflowLayout.LabelHorizontalPadding, view.LastSegmentLabelMaxWidth!.Value, precision: 2);
    }

    [Fact]
    public void SegmentClick_NavigatesToTargetPath_WithoutEnteringEditMode()
    {
        string? navigatedPath = null;
        var segments = CreateDeepFixturePath();
        var view = new BreadcrumbBarView(onNavigate: path => navigatedPath = path)
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 620f
        };

        var root = view.BuildNodeForTesting();
        var seg6 = FindByName(root, "BreadcrumbSegment_6");
        Assert.NotNull(seg6);

        seg6!.OnClick?.Invoke(null!);

        Assert.Equal(segments[6].FullPath, navigatedPath);
        Assert.False(view.IsEditing);
    }

    [Fact]
    public void BlankAreaClick_EntersEditModeWithCurrentPath_AndCloseTransientUiExits()
    {
        var segments = CreateDeepFixturePath();
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 620f
        };

        var browseRoot = view.BuildNodeForTesting();
        var bar = FindByName(browseRoot, "BreadcrumbBar");
        Assert.NotNull(bar);

        // Clicking blank area bubbles to bar.OnClick and enters inline editing.
        bar!.OnClick?.Invoke(null!);
        Assert.True(view.IsEditing);

        var editRoot = view.BuildNodeForTesting();
        var editBar = FindByName(editRoot, "BreadcrumbBar");
        Assert.NotNull(editBar);
        Assert.Contains("path-editing", editBar!.Class.Text);
        var input = Assert.Single(WalkInputs(editRoot));
        Assert.Equal("PathInput", input.Attributes["name"]);
        Assert.Equal(segments[^1].FullPath, input.Value);

        view.CloseTransientUi();
        Assert.False(view.IsEditing);
        var restoredRoot = view.BuildNodeForTesting();
        Assert.NotNull(FindByName(restoredRoot, "BrowseModePanel"));
    }

    [Fact]
    public void OverflowButtonClick_OpensScrollablePopupWithHiddenAncestors_AndNavigates()
    {
        string? navigatedPath = null;
        var segments = CreateDeepFixturePath();
        var view = new BreadcrumbBarView(onNavigate: path => navigatedPath = path)
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 620f
        };

        var root = view.BuildNodeForTesting();
        var overflowBtn = FindByName(root, "OverflowButton");
        Assert.NotNull(overflowBtn);

        overflowBtn!.OnClick?.Invoke(null!);
        Assert.True(view.IsOverflowOpen);

        var openRoot = view.BuildNodeForTesting();
        var popup = FindByName(openRoot, "HiddenBreadcrumbPopup");
        Assert.NotNull(popup);
        Assert.Contains("overflow-y:auto;", popup!.Style.Text);

        var hiddenItems = WalkDivs(openRoot)
            .Where(d => d.Class.Text.Contains("breadcrumb-overflow-item", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(5, hiddenItems.Count);
        Assert.Equal(
            ["Macintosh HD", "Users", "dev", "Library", "Application Support"],
            hiddenItems.Select(d => d.Attributes["data-label"]).ToArray());

        hiddenItems[3].OnClick?.Invoke(null!);
        Assert.Equal("/Users/dev/Library", navigatedPath);
        Assert.False(view.IsOverflowOpen);
    }

    [Fact]
    public async Task ChevronDropdown_LoadsSiblingDirectories_TogglesOpenClose_AndNavigatesOnClick()
    {
        string? navigatedPath = null;
        var segments = CreateDeepFixturePath();
        var view = new BreadcrumbBarView(onNavigate: path => navigatedPath = path)
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 620f,
            LoadDirectoriesOverride = (path, _) => Task.FromResult<IReadOnlyList<BreadcrumbSegment>>(
            [
                Seg("alpha-dir", path + "/alpha-dir"),
                Seg("beta-dir", path + "/beta-dir")
            ])
        };

        var root = view.BuildNodeForTesting();
        var chevron = FindByName(root, "BreadcrumbDropdown_6");
        Assert.NotNull(chevron);

        chevron!.OnClick?.Invoke(null!);
        Assert.Equal(segments[6].FullPath, view.OpenDropdownPath);
        if (view.PendingDirectoryLoadTask != null)
            await view.PendingDirectoryLoadTask;

        var openRoot = view.BuildNodeForTesting();
        var openChevron = FindByName(openRoot, "BreadcrumbDropdown_6");
        Assert.NotNull(openChevron);
        Assert.Contains("open", openChevron!.Class.Text);

        var popup = FindByName(openRoot, "DirectoryDropdownPopup");
        Assert.NotNull(popup);
        var list = FindByName(openRoot, "DirectoryDropdownList");
        Assert.NotNull(list);
        Assert.Contains("overflow-y:auto;", list!.Style.Text);

        var items = WalkDivs(openRoot)
            .Where(d => d.Class.Text.Contains("breadcrumb-directory-item", StringComparison.Ordinal))
            .ToList();
        Assert.Equal(["alpha-dir", "beta-dir"], items.Select(d => d.Attributes["data-label"]).ToArray());

        // Clicking an item navigates and closes the dropdown.
        items[1].OnClick?.Invoke(null!);
        Assert.Equal(segments[6].FullPath + "/beta-dir", navigatedPath);
        Assert.Null(view.OpenDropdownPath);

        // Re-open and click the same chevron again to toggle closed.
        var rootAgain = view.BuildNodeForTesting();
        FindByName(rootAgain, "BreadcrumbDropdown_6")!.OnClick?.Invoke(null!);
        Assert.Equal(segments[6].FullPath, view.OpenDropdownPath);
        var openAgain = view.BuildNodeForTesting();
        FindByName(openAgain, "BreadcrumbDropdown_6")!.OnClick?.Invoke(null!);
        Assert.Null(view.OpenDropdownPath);
    }

    [Fact]
    public void ResizingWider_ClearsOverflowAndClosesOpenOverflowPopup()
    {
        var segments = CreateDeepFixturePath();
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 620f
        };

        var narrowRoot = view.BuildNodeForTesting();
        FindByName(narrowRoot, "OverflowButton")!.OnClick?.Invoke(null!);
        Assert.True(view.IsOverflowOpen);

        // Widen enough for all segments to fit.
        view.AvailableWidthOverride = 1600f;
        var wideRoot = view.BuildNodeForTesting();

        Assert.Equal(0, view.HiddenSegmentCount);
        Assert.False(view.IsOverflowOpen);
        Assert.Null(FindByName(wideRoot, "OverflowButton"));
        Assert.Equal(segments.Length, FindSegments(wideRoot).Count);
    }

    [Fact]
    public void MediumNarrowWidth_FoldsLongParentAndKeepsRemainingTailUntruncated()
    {
        var segments = CreateDeepFixturePath();
        // 360px fits overflow(28) + old-profile(95) + columns-fixture(126) + FKFinder(69) = 318px,
        // while the 267px UUID parent folds into overflow instead of shrinking visible labels.
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 360f
        };

        var root = view.BuildNodeForTesting();

        Assert.Equal(6, view.HiddenSegmentCount);
        Assert.Null(view.LastSegmentLabelMaxWidth);
        var visibleSegments = FindSegments(root);
        Assert.Equal(
            ["old-profile", "columns-fixture", "FKFinder"],
            visibleSegments.Select(d => d.Attributes["data-label"]).ToArray());
        foreach (var seg in visibleSegments)
        {
            Assert.Contains("flex-shrink:0;", seg.Style.Text);
            Assert.DoesNotContain("text-overflow:ellipsis", seg.Style.Text);
        }
    }

    [Fact]
    public void OverflowLayout_RespectsMeasuredSegmentWidths()
    {
        var segments = new[]
        {
            Seg("A", "/A"),
            Seg("B", "/A/B"),
            Seg("C", "/A/B/C")
        };
        float[] measured = [120f, 150f, 100f];

        // Available 290: overflow(28) + B(150) + C(100) = 278 <= 290, A(120) hidden.
        var res = BreadcrumbOverflowLayout.Compute(segments, 290f, idx => measured[idx]);
        Assert.Equal(1, res.HiddenCount);
        Assert.True(res.ShowOverflowButton);
        Assert.Null(res.LastSegmentLabelMaxWidth);

        // Available 260: overflow(28) + C(100) = 128, remaining 132 < B(150), so A & B hidden.
        var narrower = BreadcrumbOverflowLayout.Compute(segments, 260f, idx => measured[idx]);
        Assert.Equal(2, narrower.HiddenCount);
        Assert.True(narrower.ShowOverflowButton);
        Assert.Null(narrower.LastSegmentLabelMaxWidth);
    }

    [Fact]
    public void NonDropdownSegment_RendersStaticSeparatorInsteadOfChevronButton()
    {
        var segments = new[]
        {
            Seg("归档", "archive:///demo.zip", hasDropdown: false),
            Seg("src", "archive:///demo.zip!/src/", hasDropdown: false)
        };
        var view = new BreadcrumbBarView
        {
            SegmentsOverride = segments,
            AvailableWidthOverride = 400f
        };

        var root = view.BuildNodeForTesting();
        Assert.Null(FindByName(root, "BreadcrumbDropdown_0"));
        Assert.NotNull(FindByName(root, "BreadcrumbSeparator_0"));
        Assert.Null(FindByName(root, "BreadcrumbSeparator_1"));
    }
}
