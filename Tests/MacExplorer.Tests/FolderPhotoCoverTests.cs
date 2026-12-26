using MacExplorer.Controls;
using Avalonia.Headless.XUnit;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using SkiaSharp;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "FolderPhotoCover")]
public sealed class FolderPhotoCoverTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("FolderPhotoCover_").FullName;

    [AvaloniaFact]
    public async Task PortfolioSharesCardsAndKeepsLiveImagesAfterEviction()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Cards")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "a.png"), [1]);
        var thumbnails = new StubThumbnails();
        var service = new FolderPhotoCoverService(thumbnails);
        var ct = TestContext.Current.CancellationToken;
        using var bitmap = await service.CreateBitmapAsync(folder, 128, ct, Models.FolderPhotoCoverStyle.Portfolio);
        Assert.NotNull(bitmap);
        var cards = await service.LoadPortfolioCardsAsync(folder, 128, ct);
        Assert.NotNull(cards);
        service.ClearPortfolioCache();
        try
        {
            using var encoded = Assert.Single(cards).Image!.Encode(SKEncodedImageFormat.Png, 100);
            Assert.True(encoded.Size > 0);
            Assert.Single(thumbnails.Requested);
        }
        finally { foreach (var card in cards) card.Image?.Dispose(); }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void OrdinaryFolderStylesHaveDistinctTransparentArtworkAtEveryIconSize()
    {
        foreach (var size in new[] { 16, 48, 128, 256 })
        {
            var original = SvgIconCache.RenderFolderPng(size);
            Assert.Equal(original, SvgIconCache.RenderFolderPng(size, Models.FolderPhotoCoverStyle.Default));
            var variants = new[] { Models.FolderPhotoCoverStyle.Frosted, Models.FolderPhotoCoverStyle.Skeuomorphic }
                .Select(style => SvgIconCache.RenderFolderPng(size, style)).ToArray();
            Assert.False(variants[0].SequenceEqual(variants[1]));
            foreach (var artwork in variants)
            {
                Assert.False(original.SequenceEqual(artwork));
                using var bitmap = SKBitmap.Decode(artwork);
                Assert.Equal(size, bitmap.Width);
                Assert.Equal(size, bitmap.Height);
                Assert.Equal(0, bitmap.GetPixel(0, 0).Alpha);
                Assert.Equal(255, bitmap.GetPixel(size / 2, size / 2).Alpha);
            }
        }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task PairedStyleRefreshesCachedFoldersWithoutReloadingFileArtwork()
    {
        var folder = new Models.FileSystemEntry { FullPath = "/tmp/folder", Name = "folder", IsDirectory = true };
        var file = new Models.FileSystemEntry { FullPath = "/tmp/file.pdf", Name = "file.pdf" };
        var images = new FastFileListImages();
        try
        {
            images.UpdateVisible([folder, file], 64);
            await WaitForImages();
            var originalFolder = images.Get(folder);
            var originalFile = images.Get(file);
            images.FolderStyle = Models.FolderPhotoCoverStyle.Frosted;
            images.UpdateVisible([folder, file], 64);
            await WaitForImages();
            Assert.NotSame(originalFolder, images.Get(folder));
            Assert.Same(originalFile, images.Get(file));
            images.FolderStyle = Models.FolderPhotoCoverStyle.Default;
            images.UpdateVisible([folder, file], 64);
            await WaitForImages();
            Assert.Same(originalFolder, images.Get(folder));
        }
        finally { images.Clear(); }

        async Task WaitForImages()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (images.Get(folder) == null || images.Get(file) == null) await Task.Delay(10, timeout.Token);
        }
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [Trait("Kind", "Unit")]
    public async Task FrostedStyleUsesAtMostTwoValidPhotosAndRequestedOutputSize(int count, bool brokenFirst)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Frosted")).FullName;
        foreach (var name in new[] { "a.png", "b.png", "c.png" }.Take(count))
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        var thumbnails = new StubThumbnails();
        if (brokenFirst) thumbnails.BrokenNames.Add("a.png");
        var result = await new FolderPhotoCoverService(thumbnails).CreateAsync(folder, 112,
            CancellationToken.None, Models.FolderPhotoCoverStyle.Frosted);
        Assert.NotNull(result);
        using var bitmap = SKBitmap.Decode(result.Bytes);
        Assert.Equal(112, bitmap.Width);
        Assert.Equal(112, bitmap.Height);
        Assert.Equal(Math.Min(count, brokenFirst ? 3 : 2), thumbnails.Requested.Count);
    }

    [Theory]
    [InlineData(1, 32)]
    [InlineData(2, 64)]
    [InlineData(3, 128)]
    [InlineData(3, 256)]
    [Trait("Kind", "Unit")]
    public async Task PaperStyleKeepsPhotosClearAndUsesAnOpaqueWarmPocket(int count, int pixels)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "Paper")).FullName;
        foreach (var name in new[] { "a.png", "b.png", "c.png" }.Take(count))
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        var thumbnails = new StubThumbnails();
        var result = await new FolderPhotoCoverService(thumbnails).CreateAsync(folder, pixels,
            CancellationToken.None, Models.FolderPhotoCoverStyle.Skeuomorphic);
        Assert.NotNull(result);
        Assert.Equal(count, thumbnails.Requested.Count);
        using var bitmap = SKBitmap.Decode(result.Bytes);
        Assert.Equal(pixels, bitmap.Width);
        Assert.Equal(0, bitmap.GetPixel(0, 0).Alpha);
        Assert.Equal(SKColors.Red, bitmap.GetPixel(pixels / 2, pixels / 2));
        var photoPixels = from y in Enumerable.Range(0, pixels)
                          from x in Enumerable.Range(0, pixels)
                          let color = bitmap.GetPixel(x, y)
                          where color.Red > 200 && color.Green < 50 && color.Blue < 50
                          select (X: x, Y: y);
        var visiblePhoto = photoPixels.ToArray();
        var photoWidth = visiblePhoto.Max(p => p.X) - visiblePhoto.Min(p => p.X) + 1;
        var photoHeight = visiblePhoto.Max(p => p.Y) - visiblePhoto.Min(p => p.Y) + 1;
        // Small icons lose up to a pixel at antialiased paper and pocket edges.
        var targetPhotoRatio = 266f / 152.5f;
        Assert.InRange(Math.Abs(photoHeight - photoWidth / targetPhotoRatio), 0, 1.5f);
        if (pixels >= 64)
        {
            var backplate = bitmap.GetPixel((int)(pixels * 16f / 320), (int)(pixels * 160f / 320));
            Assert.Equal(255, backplate.Alpha);
            Assert.True(Math.Abs(backplate.Red - backplate.Green) < 6 && backplate.Green > backplate.Blue + 8,
                "The sage backplate remains visible without a separate warm grey folded side strip.");
        }
        var pocket = bitmap.GetPixel(pixels / 2, (int)(pixels * .84));
        Assert.Equal(255, pocket.Alpha);
        Assert.True(pocket.Red > pocket.Green && pocket.Green > pocket.Blue);
        if (count > 1)
        {
            var green = 0; var magenta = 0;
            foreach (var color in bitmap.Pixels)
            {
                if (color.Green > 190 && color.Red < 80 && color.Blue < 80) green++;
                if (color.Red > 190 && color.Blue > 190 && color.Green < 80) magenta++;
            }
            Assert.True(green > 5, "The left rear photo is visible above the main photo.");
            if (count > 2) Assert.True(magenta > 5, "The right rear photo is visible above the main photo.");
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void WidePaperFolderPreservesPhotoGeometry()
    {
        using var photo = new SKBitmap(300, 200);
        photo.Erase(SKColors.Red);
        using (var canvas = new SKCanvas(photo))
        using (var paint = new SKPaint { IsAntialias = true, Color = SKColors.Blue })
            canvas.DrawCircle(150, 100, 35, paint);
        using var rendered = SKBitmap.Decode(SkeuomorphicFolderRenderer.RenderPng(256, [photo]));
        var blue = (from y in Enumerable.Range(0, rendered.Height)
                    from x in Enumerable.Range(0, rendered.Width)
                    let color = rendered.GetPixel(x, y)
                    where color.Blue > 200 && color.Red < 50 && color.Green < 50
                    select (X: x, Y: y)).ToArray();
        Assert.NotEmpty(blue);
        var width = blue.Max(p => p.X) - blue.Min(p => p.X) + 1;
        var height = blue.Max(p => p.Y) - blue.Min(p => p.Y) + 1;
        Assert.InRange(Math.Abs(width - height), 0, 2);
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PortfolioPrefersPhotosThenOtherFilesAndLeavesEmptyFoldersPlain()
    {
        var service = new FolderPhotoCoverService(new StubThumbnails());
        var photos = Directory.CreateDirectory(Path.Combine(_root, "PortfolioPhotos")).FullName;
        foreach (var name in new[] { "a.png", "clip.mp4", "notes.txt" }) File.WriteAllBytes(Path.Combine(photos, name), [1]);
        var others = Directory.CreateDirectory(Path.Combine(_root, "PortfolioFiles")).FullName;
        foreach (var name in new[] { ".hidden", "clip.mp4", "notes.txt" }) File.WriteAllBytes(Path.Combine(others, name), [1]);
        var empty = Directory.CreateDirectory(Path.Combine(_root, "PortfolioEmpty")).FullName;
        Directory.CreateDirectory(Path.Combine(empty, "Nested"));

        var thumbnails = new StubThumbnails();
        var photoCover = await new FolderPhotoCoverService(thumbnails).CreateAsync(photos, 128, CancellationToken.None,
            Models.FolderPhotoCoverStyle.Portfolio);
        Assert.NotNull(photoCover);
        Assert.Equal(new[] { "a.png" }, thumbnails.Requested.Select(Path.GetFileName));

        thumbnails = new StubThumbnails();
        var fileCover = await new FolderPhotoCoverService(thumbnails).CreateAsync(others, 128, CancellationToken.None,
            Models.FolderPhotoCoverStyle.Portfolio);
        Assert.NotNull(fileCover);
        Assert.Equal(new[] { "clip.mp4", "notes.txt" }, thumbnails.Requested.Select(Path.GetFileName));

        Assert.Null(await service.CreateAsync(empty, 128, CancellationToken.None, Models.FolderPhotoCoverStyle.Portfolio));
        var plain = SvgIconCache.RenderFolderPng(128, Models.FolderPhotoCoverStyle.Portfolio);
        foreach (var artwork in new[] { photoCover.Bytes, fileCover.Bytes, plain })
        {
            using var bitmap = SKBitmap.Decode(artwork);
            Assert.Equal(128, bitmap.Width);
            Assert.Equal(0, bitmap.GetPixel(0, 0).Alpha);
            Assert.True(bitmap.GetPixel(64, 64).Alpha > 200);
        }
        Assert.False(plain.SequenceEqual(photoCover.Bytes));
        Assert.False(plain.SequenceEqual(fileCover.Bytes));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PortfolioColorVariantsReuseRendererWithDistinctMacBlueAndWindowsYellowTints()
    {
        var variants = new[]
        {
            Models.FolderPhotoCoverStyle.Portfolio,
            Models.FolderPhotoCoverStyle.PortfolioMacBlue,
            Models.FolderPhotoCoverStyle.PortfolioWindowsYellow
        };

        var rendered = new Dictionary<Models.FolderPhotoCoverStyle, byte[]>();
        foreach (var style in variants)
        {
            Assert.True(FolderPhotoCoverStyles.IsPortfolio(style));
            Assert.Equal(style, FolderPhotoCoverStyles.Read(new StubSettings(FolderPhotoCoverStyles.Value(style))));
            var bytes = SvgIconCache.RenderFolderPng(128, style);
            rendered[style] = bytes;
            using var bmp = SKBitmap.Decode(bytes);
            Assert.Equal(128, bmp.Width);
            Assert.Equal(0, bmp.GetPixel(0, 0).Alpha);
            Assert.True(bmp.GetPixel(64, 64).Alpha > 200);
        }

        Assert.False(rendered[Models.FolderPhotoCoverStyle.Portfolio].SequenceEqual(rendered[Models.FolderPhotoCoverStyle.PortfolioMacBlue]));
        Assert.False(rendered[Models.FolderPhotoCoverStyle.Portfolio].SequenceEqual(rendered[Models.FolderPhotoCoverStyle.PortfolioWindowsYellow]));
        Assert.False(rendered[Models.FolderPhotoCoverStyle.PortfolioMacBlue].SequenceEqual(rendered[Models.FolderPhotoCoverStyle.PortfolioWindowsYellow]));

        var (macR, _, macB) = AverageOpaqueRgb(rendered[Models.FolderPhotoCoverStyle.PortfolioMacBlue]);
        var (winR, winG, winB) = AverageOpaqueRgb(rendered[Models.FolderPhotoCoverStyle.PortfolioWindowsYellow]);
        Assert.True(macB > macR + 40, $"Expected MAC blue folder to be blue-dominant (R={macR}, B={macB}).");
        Assert.True(winR > winB + 60 && winG > winB + 40, $"Expected Windows yellow folder to be yellow-dominant (R={winR}, G={winG}, B={winB}).");

        Assert.Equal(FrostedFolderTheme.Warm, FolderPhotoCoverStyles.ToFrostedTheme(Models.FolderPhotoCoverStyle.Portfolio));
        Assert.Equal(FrostedFolderTheme.MacBlue, FolderPhotoCoverStyles.ToFrostedTheme(Models.FolderPhotoCoverStyle.PortfolioMacBlue));
        Assert.Equal(FrostedFolderTheme.WindowsYellow, FolderPhotoCoverStyles.ToFrostedTheme(Models.FolderPhotoCoverStyle.PortfolioWindowsYellow));
        Assert.Equal(FolderPhotoCoverStyles.DefaultForPlatform, FolderPhotoCoverStyles.Read(new StubSettings(string.Empty)));
        Assert.Equal(Models.FolderPhotoCoverStyle.Default, FolderPhotoCoverStyles.Read(new StubSettings("default")));
        Assert.Equal(
            OperatingSystem.IsWindows() ? Models.FolderPhotoCoverStyle.PortfolioWindowsYellow : Models.FolderPhotoCoverStyle.PortfolioMacBlue,
            FolderPhotoCoverStyles.DefaultForPlatform);

        using var photo = new SKBitmap(96, 96);
        photo.Erase(new SKColor(40, 120, 90));
        var warmCover = FolderPhotoCoverService.ComposeStyle([photo], 128, Models.FolderPhotoCoverStyle.Portfolio);
        var blueCover = FolderPhotoCoverService.ComposeStyle([photo], 128, Models.FolderPhotoCoverStyle.PortfolioMacBlue);
        var yellowCover = FolderPhotoCoverService.ComposeStyle([photo], 128, Models.FolderPhotoCoverStyle.PortfolioWindowsYellow);
        Assert.False(warmCover.SequenceEqual(blueCover));
        Assert.False(warmCover.SequenceEqual(yellowCover));
        Assert.False(blueCover.SequenceEqual(yellowCover));

        static (double R, double G, double B) AverageOpaqueRgb(byte[] png)
        {
            using var bitmap = SKBitmap.Decode(png);
            double r = 0, g = 0, b = 0;
            var count = 0;
            for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                var p = bitmap.GetPixel(x, y);
                if (p.Alpha < 180) continue;
                r += p.Red; g += p.Green; b += p.Blue; count++;
            }
            return (r / count, g / count, b / count);
        }
    }

    private sealed class StubSettings(string value) : Services.ISettingsService
    {
        public event Action<string>? SettingChanged { add { } remove { } }
        public string? Get(string key) => key == FolderPhotoCoverStyles.SettingKey ? value : null;
        public T Get<T>(string key, T defaultValue) => defaultValue;
        public void Set(string key, string value) => throw new NotSupportedException();
        public void Set<T>(string key, T value) => throw new NotSupportedException();
        public Dictionary<string, string> GetAll() => new() { [FolderPhotoCoverStyles.SettingKey] = value };
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void PortfolioRestingIconAlignsTopAndBottomWithFileIcon()
    {
        const int size = 192;
        using var fileIcon = SKBitmap.Decode(SvgIconCache.RenderFileIconPng("file-code", ".diff", size));
        var fileBounds = OpaqueBounds(fileIcon, 200);

        using var cardBitmap = new SKBitmap(64, 64);
        cardBitmap.Erase(new SKColor(28, 36, 56));
        using var cardImage = SKImage.FromBitmap(cardBitmap);
        var cards = new[]
        {
            new FrostedFolderCard { Image = cardImage },
            new FrostedFolderCard { Image = cardImage },
            new FrostedFolderCard { Image = cardImage }
        };
        using var rest = SKBitmap.Decode(FrostedFolderControl.RenderIconPng(size, cards));
        var restBounds = OpaqueBounds(rest, 200);

        // Resting folder matches the file icon's 28/32 vertical top/bottom edges and stays centred.
        Assert.InRange(Math.Abs(restBounds.Top - fileBounds.Top), 0, 3);
        Assert.InRange(Math.Abs(restBounds.Bottom - fileBounds.Bottom), 0, 3);
        Assert.InRange(Math.Abs(restBounds.Height - fileBounds.Height), 0, 4);
        Assert.InRange(Math.Abs(restBounds.MidX - size / 2f), 0, 3);
        Assert.InRange(Math.Abs(restBounds.MidY - size / 2f), 0, 3);

        static SKRectI OpaqueBounds(SKBitmap bitmap, byte minAlpha)
        {
            var minX = bitmap.Width; var minY = bitmap.Height;
            var maxX = -1; var maxY = -1;
            for (var y = 0; y < bitmap.Height; y++)
            for (var x = 0; x < bitmap.Width; x++)
            {
                if (bitmap.GetPixel(x, y).Alpha < minAlpha) continue;
                if (x < minX) minX = x;
                if (y < minY) minY = y;
                if (x > maxX) maxX = x;
                if (y > maxY) maxY = y;
            }
            return new SKRectI(minX, minY, maxX + 1, maxY + 1);
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void SelectsOnlyFirstThreeDirectImagesByFileName()
    {
        var folder = Path.Combine(_root, "Album");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "d.png", "B.JPG", "a.png", "c.png", "notes.txt" })
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        var nested = Path.Combine(folder, "Nested");
        Directory.CreateDirectory(nested);
        File.WriteAllBytes(Path.Combine(nested, "00.png"), [1]);

        var paths = FolderPhotoCoverService.SelectPhotoPaths(folder,
            extension => extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase), CancellationToken.None);

        Assert.Equal(new[] { "a.png", "B.JPG", "c.png" }, paths.Select(Path.GetFileName));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task EmptyMissingAndBrokenPhotosFallBackWithoutReadingBeyondFirstThree()
    {
        var folder = Path.Combine(_root, "Album");
        Directory.CreateDirectory(folder);
        var thumbnails = new StubThumbnails();
        var service = new FolderPhotoCoverService(thumbnails);
        Assert.Null(await service.CreateAsync(folder, 64, CancellationToken.None));
        Assert.Null(await service.CreateAsync(Path.Combine(_root, "missing"), 64, CancellationToken.None));

        foreach (var name in new[] { "a.png", "b.png", "c.png", "d.png" })
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        thumbnails.BrokenNames.Add("b.png");
        var result = await service.CreateAsync(folder, 64, CancellationToken.None);

        Assert.NotNull(result);
        using var bitmap = SKBitmap.Decode(result.Bytes);
        Assert.Equal(64, bitmap.Width);
        Assert.Equal(64, bitmap.Height);
        Assert.Equal(new[] { "a.png", "b.png", "c.png" }, thumbnails.Requested.Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(1, 64)]
    [InlineData(2, 64)]
    [InlineData(3, 64)]
    [InlineData(3, 112)]
    [Trait("Kind", "Unit")]
    public async Task OneToThreePhotosRemainVisibleInsideTheFolder(int count, int pixels)
    {
        var folder = Path.Combine(_root, $"Album-{count}");
        Directory.CreateDirectory(folder);
        foreach (var name in new[] { "a.png", "b.png", "c.png" }.Take(count))
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        var thumbnails = new StubThumbnails();

        var result = await new FolderPhotoCoverService(thumbnails).CreateAsync(folder, pixels, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(count, thumbnails.Requested.Count);
        // Photo overlays must preserve the ordinary folder artwork outside the cards.
        using var folderImage = SKImage.FromEncodedData(SvgIconCache.RenderFolderPng(256));
        using var expectedSurface = SKSurface.Create(new SKImageInfo(pixels, pixels, SKColorType.Bgra8888, SKAlphaType.Premul));
        expectedSurface.Canvas.Clear(SKColors.Transparent);
        using var paint = new SKPaint { IsAntialias = true };
        expectedSurface.Canvas.DrawImage(folderImage, new SKRect(0, 0, pixels, pixels),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        using var expectedImage = expectedSurface.Snapshot();
        using var expected = SKBitmap.FromImage(expectedImage);
        using var bitmap = SKBitmap.Decode(result.Bytes);
        Assert.Equal(pixels, bitmap.Width);
        Assert.Equal(pixels, bitmap.Height);
        for (var y = 0; y < pixels; y++)
        {
            if (y >= pixels * 0.15 && y <= pixels * 0.9) continue;
            for (var x = 0; x < pixels; x++)
                Assert.Equal(expected.GetPixel(x, y), bitmap.GetPixel(x, y));
        }
        var colors = new int[3];
        var lowerPhotoPixels = 0;
        for (var y = 0; y < bitmap.Height; y++)
        for (var x = 0; x < bitmap.Width; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            var isPhoto = false;
            if (pixel.Red > 190 && pixel.Green < 80 && pixel.Blue < 80) { colors[0]++; isPhoto = true; }
            if (pixel.Green > 190 && pixel.Red < 80 && pixel.Blue < 80) { colors[1]++; isPhoto = true; }
            if (pixel.Red > 190 && pixel.Blue > 190 && pixel.Green < 80) { colors[2]++; isPhoto = true; }
            if (isPhoto && y >= pixels * 0.60 && y < pixels * 0.68) lowerPhotoPixels++;
        }
        Assert.All(colors.Take(count), pixels => Assert.True(pixels > 10));
        Assert.True(lowerPhotoPixels > pixels / 2, "Photos should fill the lower part of the folder pocket.");
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task CoverRequestsRunOnlyWhenEnabledAndCancelWhenNoLongerVisible()
    {
        var folder = Path.Combine(_root, "Album");
        Directory.CreateDirectory(folder);
        var entry = new MacExplorer.Models.FileSystemEntry
        {
            FullPath = folder, Name = "Album", IsDirectory = true
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var images = new FastFileListImages
        {
            FolderCoverProvider = async (_, _, token) =>
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); }
                return null;
            }
        };
        try
        {
            images.UpdateVisible([entry], 64, folderCoversEnabled: false);
            Assert.Equal(0, images.PendingCount);
            images.UpdateVisible([entry], 64, folderCoversEnabled: true);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            images.UpdateVisible([], 64, folderCoversEnabled: true);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, images.PendingCount);
        }
        finally { images.Clear(); }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task RapidViewportChangesDoNotQueuePerFolderCoverRequests()
    {
        var started = 0;
        var images = new FastFileListImages
        {
            FolderCoverProvider = (_, _, _) =>
            {
                Interlocked.Increment(ref started);
                return Task.FromResult<ThumbnailResult?>(null);
            }
        };
        try
        {
            for (var i = 0; i < 200; i++)
            {
                var entry = new MacExplorer.Models.FileSystemEntry
                {
                    FullPath = Path.Combine(_root, $"Album-{i}"), Name = $"Album-{i}", IsDirectory = true
                };
                images.UpdateVisible([entry], 64, folderCoversEnabled: true);
                Assert.Equal(0, images.PendingCount);
            }
            images.UpdateVisible([], 64, folderCoversEnabled: true);
            await Task.Delay(220);
            Assert.Equal(0, started);
        }
        finally { images.Clear(); }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void ApplicationLinksVirtualAndUnreadableFoldersDoNotRequestCovers()
    {
        var entries = new[]
        {
            new MacExplorer.Models.FileSystemEntry { FullPath = Path.Combine(_root, "App.app"), Name = "App.app", IsDirectory = true },
            new MacExplorer.Models.FileSystemEntry { FullPath = Path.Combine(_root, "Link"), Name = "Link", IsDirectory = true, IsSymbolicLink = true },
            new MacExplorer.Models.FileSystemEntry { FullPath = Path.Combine(_root, "Virtual"), Name = "Virtual", IsDirectory = true, IsVirtual = true },
            new MacExplorer.Models.FileSystemEntry { FullPath = Path.Combine(_root, "Unreadable"), Name = "Unreadable", IsDirectory = true, IsReadable = false }
        };
        var requests = 0;
        var images = new FastFileListImages
        {
            FolderCoverProvider = (_, _, _) =>
            {
                requests++;
                return Task.FromResult<ThumbnailResult?>(null);
            }
        };
        try
        {
            images.UpdateVisible(entries, 64, folderCoversEnabled: true);
            Assert.Equal(0, images.PendingCount);
            Assert.Equal(0, requests);
        }
        finally { images.Clear(); }
    }

    [AvaloniaFact(Explicit = true)]
    [Trait("Kind", "UI")]
    public async Task RefreshInvalidatesCachedCoverWithoutDiscardingFolderIcon()
    {
        var folder = Path.Combine(_root, "Album");
        Directory.CreateDirectory(folder);
        var entry = new MacExplorer.Models.FileSystemEntry
        {
            FullPath = folder, Name = "Album", IsDirectory = true
        };
        using var sample = new SKBitmap(32, 32);
        sample.Erase(SKColors.Red);
        using var encoded = sample.Encode(SKEncodedImageFormat.Png, 100);
        var images = new FastFileListImages
        {
            FolderCoverProvider = (_, _, _) => Task.FromResult<ThumbnailResult?>(
                new ThumbnailResult(encoded.ToArray(), folder))
        };
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var iconLoaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        images.Changed += () =>
        {
            if (images.CachedBytes > 0) loaded.TrySetResult();
            if (images.Get(entry, false) != null) iconLoaded.TrySetResult();
        };
        try
        {
            images.UpdateVisible([entry], 64, folderCoversEnabled: true);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await iconLoaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var folderIcon = images.Get(entry, false);
            var cover = images.Get(entry, true);
            Assert.NotNull(cover);
            images.CancelFolderCoverRequests();
            images.UpdateVisible([entry], 64, folderCoversEnabled: false);
            Assert.Same(cover, images.Get(entry, true));
            images.UpdateVisible([entry], 64, folderCoversEnabled: true);
            Assert.Same(cover, images.Get(entry, true));
            images.InvalidateFolderCovers();
            Assert.Equal(0, images.CachedBytes);
            Assert.Same(folderIcon, images.Get(entry, false));
            Assert.Same(folderIcon, images.Get(entry, true));
        }
        finally { images.Clear(); }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task PortfolioHoverReusesCachedCardsFromCoverWithoutRequeryingThumbnails()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "PortfolioCache")).FullName;
        foreach (var name in new[] { "a.cs", "b.md", "c.txt", "d.cs" })
            File.WriteAllBytes(Path.Combine(folder, name), [1]);
        var thumbnails = new StubThumbnails();
        var service = new FolderPhotoCoverService(thumbnails);

        var cover = await service.CreateAsync(folder, 192, CancellationToken.None, Models.FolderPhotoCoverStyle.Portfolio);
        Assert.NotNull(cover);
        Assert.Equal(new[] { "a.cs", "b.md", "c.txt" }, thumbnails.Requested.Select(Path.GetFileName));

        var cards = await service.LoadPortfolioCardsAsync(folder, 192, CancellationToken.None);
        try
        {
            Assert.NotNull(cards);
            Assert.Equal(3, cards.Count);
            Assert.All(cards, card => Assert.NotNull(card.Image));
            Assert.Equal(3, thumbnails.Requested.Count);
        }
        finally
        {
            if (cards != null) foreach (var card in cards) card.Image?.Dispose();
        }

        service.ClearPortfolioCache();
        var reloaded = await service.LoadPortfolioCardsAsync(folder, 192, CancellationToken.None);
        try
        {
            Assert.NotNull(reloaded);
            Assert.Equal(3, reloaded.Count);
            Assert.Equal(6, thumbnails.Requested.Count);
        }
        finally
        {
            if (reloaded != null) foreach (var card in reloaded) card.Image?.Dispose();
        }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void NativeHelperAttemptPreventsQlManageFallback()
    {
        Assert.False(MacExplorer.Platforms.MacCatalyst.Services.MacThumbnailService.ShouldFallbackToQlManage(
            helperAttempted: true, allowQlManageFallback: true, isAppStore: false));
        Assert.True(MacExplorer.Platforms.MacCatalyst.Services.MacThumbnailService.ShouldFallbackToQlManage(
            helperAttempted: false, allowQlManageFallback: true, isAppStore: false));
        Assert.False(MacExplorer.Platforms.MacCatalyst.Services.MacThumbnailService.ShouldFallbackToQlManage(
            helperAttempted: false, allowQlManageFallback: true, isAppStore: true));
        Assert.False(MacExplorer.Platforms.MacCatalyst.Services.MacThumbnailService.ShouldFallbackToQlManage(
            helperAttempted: false, allowQlManageFallback: false, isAppStore: false));
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public async Task FolderCoverRequestsDoNotStarveRegularFileThumbnailQueue()
    {
        var folders = Enumerable.Range(0, 12).Select(i =>
        {
            var path = Directory.CreateDirectory(Path.Combine(_root, $"Dir-{i:D2}")).FullName;
            return new MacExplorer.Models.FileSystemEntry { FullPath = path, Name = $"Dir-{i:D2}", IsDirectory = true };
        }).ToList();
        var filePath = Path.Combine(_root, "sample.png");
        File.WriteAllBytes(filePath, [1]);
        var fileEntry = new MacExplorer.Models.FileSystemEntry { FullPath = filePath, Name = "sample.png" };

        var coversStarted = 0;
        var allCoversStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fileRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var images = new FastFileListImages
        {
            FolderCoverProvider = async (_, _, token) =>
            {
                if (Interlocked.Increment(ref coversStarted) == folders.Count)
                    allCoversStarted.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { }
                return null;
            },
            ThumbnailProvider = (_, _, _) =>
            {
                fileRequested.TrySetResult();
                return Task.FromResult<ThumbnailResult?>(null);
            }
        };
        try
        {
            images.UpdateVisible(folders, 64, folderCoversEnabled: true);
            await allCoversStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var combined = folders.Concat([fileEntry]).ToArray();
            images.UpdateVisible(combined, 64, folderCoversEnabled: true);
            await fileRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { images.Clear(); }
    }

    [Fact]
    [Trait("Kind", "Unit")]
    public void LargeStandardGridUsesSamePixelBucketForCoversAndPortfolioHover()
    {
        var expected = FileThumbnailSizing.GetGridThumbnailPixelSize(160, 2.0, isCardGrid: false);
        Assert.Equal(expected, FastFileList.ComputeGridThumbnailPixelSize(160, isCardGrid: false, 2.0));
        Assert.True(expected > FileThumbnailSizing.GetPixelSize(160, 2.0));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private sealed class StubThumbnails : IThumbnailService
    {
        public List<string> Requested { get; } = [];
        public HashSet<string> BrokenNames { get; } = [];

        public Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize,
            CancellationToken ct = default)
        {
            Requested.Add(filePath);
            if (filePath.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult<ThumbnailResult?>(null);
            if (BrokenNames.Contains(Path.GetFileName(filePath)))
                return Task.FromResult<ThumbnailResult?>(new ThumbnailResult([1, 2, 3], filePath));
            using var bitmap = new SKBitmap(32, 32);
            bitmap.Erase(Path.GetFileName(filePath) switch
            {
                "a.png" => SKColors.Red,
                "b.png" => SKColors.Lime,
                _ => SKColors.Magenta
            });
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            return Task.FromResult<ThumbnailResult?>(new ThumbnailResult(encoded.ToArray(), filePath));
        }

        public async Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
            => (await GetThumbnailResultAsync(filePath, maxPixelSize, ct))?.Bytes;
        public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh,
            int maxPixelSize = 128, CancellationToken ct = default) => Task.FromResult<byte[]?>(null);
        public bool IsImageFile(string extension) => extension.Equals(".png", StringComparison.OrdinalIgnoreCase);
        public void EvictFromCache(string filePath) { }
    }

}
