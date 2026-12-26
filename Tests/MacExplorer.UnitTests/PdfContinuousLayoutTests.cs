using MacExplorer.Services.Preview;
using Xunit;

namespace MacExplorer.Tests;

public sealed class PdfContinuousLayoutTests
{
    [Fact]
    public void VisibleRangeTracksMixedPortraitAndLandscapePages()
    {
        var aspects = new[]
        {
            PdfContinuousLayout.DefaultPageAspectRatio,
            612.0 / 792.0,
            1.0,
            PdfContinuousLayout.DefaultPageAspectRatio
        };
        const double viewportWidth = 812;
        var portraitHeight = PdfContinuousLayout.PageHeight(viewportWidth, aspects[0]);
        var firstOffset = PdfContinuousLayout.PageTop(aspects, viewportWidth, 0);
        var secondOffset = PdfContinuousLayout.PageTop(aspects, viewportWidth, 1);
        var thirdOffset = PdfContinuousLayout.PageTop(aspects, viewportWidth, 2);

        Assert.Equal((0, 1), PdfContinuousLayout.VisibleRange(aspects, viewportWidth, firstOffset, 320));
        Assert.Equal((1, 2), PdfContinuousLayout.VisibleRange(
            aspects, viewportWidth, Math.Max(firstOffset + portraitHeight, secondOffset), 120));
        Assert.Equal((2, 3), PdfContinuousLayout.VisibleRange(aspects, viewportWidth, thirdOffset, 120));
    }

    [Fact]
    public void VisibleRangeAddsRequestedOverscan()
    {
        var aspects = Enumerable.Repeat(PdfContinuousLayout.DefaultPageAspectRatio, 10).ToArray();
        const double viewportWidth = 620;
        var offset = PdfContinuousLayout.PageTop(aspects, viewportWidth, 4);

        var exact = PdfContinuousLayout.VisibleRange(aspects, viewportWidth, offset, 160);
        var expanded = PdfContinuousLayout.VisibleRange(aspects, viewportWidth, offset, 160, overscan: 2);

        Assert.Equal((4, 5), exact);
        Assert.Equal((2, 7), expanded);
    }

    [Fact]
    public void InvalidAspectAndEndOfDocumentFallbacksRemainUsable()
    {
        var aspects = new[] { double.NaN, 0, -1, 1.5 };
        const double viewportWidth = 400;

        var normalized = PdfContinuousLayout.NormalizeAspectRatio(double.PositiveInfinity);
        var height = PdfContinuousLayout.PageHeight(viewportWidth, aspects[0]);
        var afterEnd = PdfContinuousLayout.VisibleRange(
            aspects,
            viewportWidth,
            PdfContinuousLayout.PageTop(aspects, viewportWidth, aspects.Length) + 5000,
            300);

        Assert.Equal(PdfContinuousLayout.DefaultPageAspectRatio, normalized);
        Assert.Equal(PdfContinuousLayout.PageWidth(viewportWidth) * PdfContinuousLayout.DefaultPageAspectRatio, height);
        Assert.Equal((3, 4), afterEnd);
    }

    [Fact]
    public void PageWidthCapsToWordPaperWidthOnWideViewportsAndShrinksOnNarrow()
    {
        Assert.Equal(PdfContinuousLayout.MaxPageWidth, PdfContinuousLayout.PageWidth(1440));
        Assert.Equal(PdfContinuousLayout.MaxPageWidth, PdfContinuousLayout.PageWidth(960));
        Assert.Equal(600 - PdfContinuousLayout.HorizontalPageMargin * 2, PdfContinuousLayout.PageWidth(600));
    }
}
