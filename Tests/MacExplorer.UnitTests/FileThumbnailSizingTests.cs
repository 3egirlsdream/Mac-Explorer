using MacExplorer.Services;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Thumbnail")]
public sealed class FileThumbnailSizingTests
{
    [Theory]
    [InlineData(56, 1, 64)]
    [InlineData(56, 2, 128)]
    [InlineData(56, 3, 192)]
    [InlineData(56, 8, 256)]
    [InlineData(-1, -1, 64)]
    public void ThumbnailRequestUsesPhysicalSize(double size, double scale, int expected)
        => Assert.Equal(expected, FileThumbnailSizing.GetPixelSize(size, scale));

    [Fact]
    public void NonFiniteThumbnailInputDoesNotOverflow()
    {
        Assert.Equal(64, FileThumbnailSizing.GetPixelSize(double.NaN, double.NaN));
        Assert.Equal(256, FileThumbnailSizing.GetPixelSize(double.MaxValue, double.MaxValue));
    }

    [Theory]
    [InlineData(0, 32)]
    [InlineData(1, 56)]
    [InlineData(2, 96)]
    [InlineData(3, 128)]
    [InlineData(32, 32)]
    [InlineData(56, 56)]
    [InlineData(144, 144)]
    [InlineData(280, 280)]
    [InlineData(12, 32)]
    [InlineData(999, 280)]
    public void NormalizeGridSizeSupportsLegacyLevelsAndContinuousRange(int raw, int expected)
        => Assert.Equal(expected, FileThumbnailSizing.NormalizeGridSize(raw));

    [Theory]
    [InlineData(56, 1, false, 64)]
    [InlineData(56, 2, true, 256)]
    [InlineData(144, 2, false, 384)]
    [InlineData(144, 2, true, 512)]
    [InlineData(200, 2, true, 640)]
    [InlineData(280, 2, false, 640)]
    public void GridThumbnailPixelSizeScalesForLargeAndWaterfallCards(double size, double scale, bool cardGrid, int expected)
        => Assert.Equal(expected, FileThumbnailSizing.GetGridThumbnailPixelSize(size, scale, cardGrid));

}
