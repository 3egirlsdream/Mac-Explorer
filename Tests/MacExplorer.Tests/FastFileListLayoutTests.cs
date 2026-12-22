using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Smoke", "UI")]
[Trait("Area", "FileList")]
public sealed class FastFileListLayoutTests
{
    [AvaloniaTheory]
    [Trait("Kind", "UI")]
    [InlineData(32)]
    [InlineData(56)]
    [InlineData(96)]
    [InlineData(128)]
    public void GridZoomUsesOneSizeForCellAndHitTarget(int size)
    {
        using var theme = new FastListTestTheme();
        var list = new FastFileList { IsGrid = true, GridIconSize = size };
        var rows = Enumerable.Range(0, 30).Select(FastFileListTests.Entry).ToArray();
        list.SetRows(rows);
        list.Measure(new Size(450, 460));
        list.Arrange(new Rect(0, 0, 450, 460));
        var icon = list.GridIconTargetBounds(0);
        Assert.Equal(size + 16, icon.Width);
        Assert.Equal(size + 64, list.RowBounds(0).Width);
        Assert.True(list.NameBounds(0).Top > icon.Bottom);
        Assert.Same(rows[0], list.EntryAt(icon.Center, contentOnly: true));
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void LargeGridDoesNotShapeOffscreenNamesAndReservesTwoLines()
    {
        using var theme = new FastListTestTheme();
        var list = new FastFileList { IsGrid = true, DetailFontSize = 18 };
        var rows = Enumerable.Range(0, 100_000).Select(i => new FileSystemEntry
        {
            Name = i == 0 ? "短名" : $"文件-{i:D6}-long-name-性能验证.txt",
            FullPath = $"/grid/{i}"
        }).ToArray();
        list.SetRows(rows);
        Assert.Equal(0, list.CachedGridNameCount);
        list.Measure(new Size(900, 280));
        list.Arrange(new Rect(0, 0, 900, 280));
        using var drawing = new DrawingGroup().Open();
        list.Render(drawing);
        Assert.InRange(list.CachedGridNameCount, 1, list.LastRenderedRowCount);
        var shortCell = list.RowBounds(0);
        var longCell = list.RowBounds(1);
        Assert.Equal(shortCell.Height, longCell.Height);
        Assert.True(list.NameBounds(1).Bottom + 10 <= longCell.Bottom);
        list.ScrollToEntry(rows[^1]);
        Assert.Same(rows[^1], list.EntryAt(list.RowBounds(rows.Length - 1).Center));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Kind", "UI")]
    public void GroupHeadersHitTestingScrollingAndResizeShareFileGeometry(bool grid)
    {
        using var theme = new FastListTestTheme();
        var list = new FastFileList { IsGrid = grid };
        var rows = Enumerable.Range(0, 100_000).Select(FastFileListTests.Entry).ToArray();
        list.SetRows(rows, [new("First", 5), new("Large", 99_990), new("Last", 5)]);
        var host = new ScrollViewer { Content = list };
        var window = new Window { Width = 860, Height = 600, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(list.EntryAt(new Point(20, 15)));
            Assert.Equal(34, list.RowBounds(0).Top);
            Assert.Equal(grid ? 7 : 1, list.GridColumns);
            using var target = new RenderTargetBitmap(new PixelSize(860, 600));
            foreach (var index in new[] { 0, 4, 5, 999, 45_678, 99_994, 99_999 })
            {
                list.ScrollToEntry(rows[index]);
                Dispatcher.UIThread.RunJobs();
                var cell = list.RowBounds(index);
                Assert.Same(rows[index], list.EntryAt(cell.Center));
                target.Render(list);
                Assert.InRange(list.LastRenderedRowCount, 1, grid ? 49 : 21);
                Assert.InRange(list.ObservedRowCount, 1, list.LastRenderedRowCount);
                Assert.InRange(list.CachedTextCount, 1, 1024);
                Assert.Empty(list.GetVisualChildren());
            }
            list.ScrollToEntry(rows[45_678], 0);
            var anchor = list.Rows[list.VisibleRange.First];
            var anchorY = list.RowBounds(list.IndexOf(anchor)).Y;
            window.Width = 620;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(anchorY, list.RowBounds(list.IndexOf(anchor)).Y);
            Assert.Equal(grid ? 5 : 1, list.GridColumns);
            list.ScrollToOffset(0);
            Dispatcher.UIThread.RunJobs();
            var first = list.RowBounds(0);
            var second = list.RowBounds(1);
            var rectangle = new Rect(first.Center, second.Center);
            Assert.Equal(rows.Take(2), list.EntriesInRectangle(rectangle));
            target.Render(list);
            Assert.True(list.LastRenderedHeaderCount > 0);
        }
        finally { window.Close(); }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void VariableGridRowsKeepHeadersGapsAndViewportBoundariesAligned()
    {
        var layout = new FastFileListLayout();
        double[] heights = [120, 140, 120, 120, 125, 145, 120, 120, 130];
        layout.Build(9, [new("A", 5), new("B", 4)], true, 500, false, i => heights[i]);
        Assert.Equal(new Rect(0, 34, 120, 140), layout.Bounds(0));
        Assert.Equal(new Rect(0, 174, 120, 125), layout.Bounds(4));
        Assert.Equal(new Rect(0, 333, 120, 145), layout.Bounds(5));
        Assert.Equal(478, layout.Height);
        Assert.Equal(4, layout.IndexAt(new Point(20, 298)));
        Assert.Equal(-1, layout.IndexAt(new Point(140, 298)));
        Assert.Equal(-1, layout.IndexAt(new Point(20, 299)));
        Assert.Equal(5, layout.IndexAt(new Point(20, 333)));
        Assert.Equal(-1, layout.IndexAt(new Point(20, 478)));
        Assert.Equal((4, 9), layout.VisibleRange(290, 340));
        Assert.Equal((5, 5), layout.VisibleRange(299, 333));
        Assert.Equal((0, 4), layout.VisibleRange(34, 174));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void GridVerticalNavigationCrossesPartialGroupRowsWithoutSelectingHeaders()
    {
        var layout = new FastFileListLayout();
        layout.Build(15, [new("A", 5), new("B", 10)], true, 500, false);
        Assert.Equal(4, layout.Columns);
        Assert.Equal(4, layout.MoveVertical(2, 1));
        Assert.Equal(5, layout.MoveVertical(4, 1));
        Assert.Equal(4, layout.MoveVertical(7, -1));
        Assert.Equal(13, layout.MoveVertical(5, 2));
        Assert.Equal(14, layout.MoveVertical(7, 20));
        Assert.Equal(-1, layout.IndexAt(new Point(30, 34 + 116 * 2 + 15)));
        Assert.Equal(-1, layout.IndexAt(new Point(380, 34 + 116 + 15)));
        Assert.Equal(-1, layout.IndexAt(new Point(495, 50)));
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task VirtualCoverLoadsWithoutCallingLocalThumbnailProviderForSentinelPaths()
    {
        var images = new FastFileListImages();
        using var bitmap = new SkiaSharp.SKBitmap(8, 8);
        bitmap.Erase(SkiaSharp.SKColors.Blue);
        using var png = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var cover = new FileSystemEntry
        {
            Name = "People", FullPath = "__ai_face__/1", IsVirtual = true, IsDirectory = true,
            ThumbnailUrl = "data:image/png;base64," + Convert.ToBase64String(png.ToArray())
        };
        var calls = 0;
        images.ThumbnailProvider = (_, _, _) => { calls++; return Task.FromResult<MacExplorer.Services.ThumbnailResult?>(null); };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        images.Changed += () => { if (images.CachedBytes > 0) loaded.TrySetResult(); };
        try
        {
            images.UpdateVisible([cover, new FileSystemEntry { FullPath = "remote://server/file.png", Extension = ".png" }], 128);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(images.Get(cover));
            Assert.Equal(0, calls);
        }
        finally { images.Clear(); }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public async Task GridZoomUsesCachedThumbnailUntilLargerImageIsReady()
    {
        var images = new FastFileListImages();
        var entry = new FileSystemEntry { Name = "picture.png", FullPath = "/grid/picture.png" };
        using var source = new SkiaSharp.SKBitmap(256, 256);
        using var png = source.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        var bytes = png.ToArray();
        var requests = new List<int>();
        images.ThumbnailProvider = (_, pixels, _) =>
        {
            lock (requests) requests.Add(pixels);
            return Task.FromResult<MacExplorer.Services.ThumbnailResult?>(new(bytes, string.Empty));
        };
        var smallReady = new TaskCompletionSource<Bitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        var largeReady = new TaskCompletionSource<Bitmap>(TaskCreationOptions.RunContinuationsAsynchronously);
        images.Changed += () =>
        {
            var bitmap = images.Get(entry, folderCoversEnabled: false, out var isThumbnail);
            if (!isThumbnail || bitmap == null) return;
            if (!smallReady.Task.IsCompleted) smallReady.TrySetResult(bitmap);
            else if (!ReferenceEquals(bitmap, smallReady.Task.Result)) largeReady.TrySetResult(bitmap);
        };
        try
        {
            images.UpdateVisible([entry], 128, reuseSizes: true);
            var small = await smallReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            images.UpdateVisible([entry], 256, reuseSizes: true);
            Assert.Same(small, images.Get(entry));
            var large = await largeReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(large, images.Get(entry));
            images.UpdateVisible([entry], 96, reuseSizes: true);
            Assert.Same(small, images.Get(entry));
            Assert.Equal(0, images.PendingCount);
            lock (requests) Assert.Equal([128, 256], requests);
        }
        finally { images.Clear(); }
    }

    [Theory]
    [Trait("Kind", "Unit")]
    [InlineData(GridDensity.UltraCompact, 0)]
    [InlineData(GridDensity.Compact, 4)]
    [InlineData(GridDensity.Comfortable, 8)]
    public void CompactGridLayoutAppliesDensityGapsAndFillsInnerWidth(GridDensity density, double expectedGap)
    {
        var layout = new FastFileListLayout();
        layout.BuildCardGrid(20, [], GridLayoutStyle.CompactGrid, density, 616, 140);

        Assert.True(layout.IsCardGrid);
        Assert.False(layout.IsWaterfall);
        Assert.Equal(expectedGap, layout.Gap);
        Assert.True(layout.Columns >= 4);

        var first = layout.Bounds(0);
        var second = layout.Bounds(1);
        var lastInFirstRow = layout.Bounds(layout.Columns - 1);
        var nextRowFirst = layout.Bounds(layout.Columns);

        Assert.Equal(first.Width, first.Height, precision: 2);
        Assert.Equal(expectedGap, second.Left - first.Right, precision: 2);
        Assert.Equal(expectedGap, nextRowFirst.Top - first.Bottom, precision: 2);
        Assert.Equal(FastFileListLayout.CardSidePadding, first.Left, precision: 2);
        Assert.Equal(616 - FastFileListLayout.CardSidePadding, lastInFirstRow.Right, precision: 2);
        Assert.Equal(0, layout.IndexAt(first.Center));
        Assert.Equal(layout.Columns, layout.MoveVertical(0, 1));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void WaterfallLayoutJustifiesRowsKeepsEqualHeightAndNavigatesByCenterX()
    {
        var ratios = new[] { 2.0, 0.75, 1.5, 1.0, 2.2, 0.8, 1.33, 1.2 };
        var layout = new FastFileListLayout();
        layout.BuildCardGrid(ratios.Length, [new("Photos", 5), new("More", 3)],
            GridLayoutStyle.Waterfall, GridDensity.Compact, 616, 140, headerHeight: 34,
            aspectRatioProvider: i => ratios[i]);

        Assert.True(layout.IsWaterfall);
        Assert.Equal(4, layout.Gap);
        for (var i = 0; i < ratios.Length; i++)
            Assert.Equal(140, layout.Bounds(i).Height, precision: 2);

        // First row of first section must justify cleanly to the inner width.
        var row0Last = 0;
        while (row0Last + 1 < 5 && Math.Abs(layout.Bounds(row0Last + 1).Top - layout.Bounds(0).Top) < 0.5)
            row0Last++;
        Assert.True(row0Last < 4);
        Assert.Equal(FastFileListLayout.CardSidePadding, layout.Bounds(0).Left, precision: 2);
        Assert.Equal(616 - FastFileListLayout.CardSidePadding, layout.Bounds(row0Last).Right, precision: 2);

        // Every item must hit-test back to itself and remain within VisibleRange.
        for (var i = 0; i < ratios.Length; i++)
            Assert.Equal(i, layout.IndexAt(layout.Bounds(i).Center));

        var down = layout.MoveVertical(0, 1);
        Assert.True(down > row0Last);
        var (first, end) = layout.VisibleRange(0, layout.Height);
        Assert.Equal(0, first);
        Assert.Equal(ratios.Length, end);
    }

    [AvaloniaTheory]
    [Trait("Kind", "UI")]
    [InlineData(GridLayoutStyle.CompactGrid, GridDensity.UltraCompact, 56)]
    [InlineData(GridLayoutStyle.CompactGrid, GridDensity.Comfortable, 220)]
    [InlineData(GridLayoutStyle.Waterfall, GridDensity.Compact, 280)]
    public void CardGridAndWaterfallRenderAndHitTestAcrossContinuousSizes(GridLayoutStyle style, GridDensity density, int size)
    {
        using var theme = new FastListTestTheme();
        var list = new FastFileList
        {
            IsGrid = true,
            GridLayoutStyle = style,
            GridDensity = density,
            GridIconSize = size
        };
        var rows = Enumerable.Range(0, 18).Select(i => new FileSystemEntry
        {
            Name = i % 3 == 0 ? $"Folder-{i}" : $"Photo-{i}.png",
            FullPath = $"/cards/{i}",
            IsDirectory = i % 3 == 0,
            Extension = i % 3 == 0 ? "" : ".png"
        }).ToArray();
        list.SetRows(rows);
        using var thumbSource = new SkiaSharp.SKBitmap(120, 80);
        using var thumbPng = thumbSource.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
        using var thumbStream = new MemoryStream(thumbPng.ToArray());
        using var thumbBitmap = new Bitmap(thumbStream);
        list.Images.SeedBitmap(rows[1], thumbBitmap);
        var window = new Window { Width = 640, Height = 480, Content = list };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(size, list.GridIconSize);
            using var target = new RenderTargetBitmap(new PixelSize(640, 480));
            target.Render(list);
            Assert.True(list.LastRenderedRowCount > 0);
            var card = list.CardBounds(0);
            Assert.Same(rows[0], list.EntryAt(card.Center, contentOnly: true));
            // Hovering a directory card in CompactGrid/Waterfall must activate Portfolio live hover.
            list.FolderIconStyle = FolderPhotoCoverStyle.Portfolio;
            list.PortfolioCardsProvider = (_, _, _) => Task.FromResult<IReadOnlyList<FrostedFolderCard>?>([]);
            list.UpdatePointerPosition(card.Center);
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.IsPortfolioHoverExpanded);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    [Trait("Kind", "UI")]
    public void TopInsetOffsetsRowsWithoutOcclusionAndScrollToEntryClearsHeader()
    {
        using var theme = new FastListTestTheme();
        var list = new FastFileList { TopInset = 44 };
        var rows = Enumerable.Range(0, 40).Select(FastFileListTests.Entry).ToArray();
        list.SetRows(rows);
        var host = new ScrollViewer { Content = list };
        var window = new Window { Width = 640, Height = 300, Content = host };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(44, list.RowBounds(0).Top);
            Assert.Null(list.EntryAt(new Point(20, 20)));
            Assert.Same(rows[0], list.EntryAt(new Point(20, 50)));
            Assert.Equal(44 + rows.Length * FastFileList.RowHeight, host.Extent.Height);

            list.ScrollToEntry(rows[20]);
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.Offset.Y > 0);
            list.ScrollToEntry(rows[5]);
            Dispatcher.UIThread.RunJobs();
            Assert.True(list.RowBounds(5).Top >= 44);
        }
        finally { window.Close(); }
    }

}
