using Avalonia;
using Avalonia.Skia;
using MacExplorer.Services;
using MacExplorer.Services.Preview;
using SkiaSharp;
using Xunit;

namespace MacExplorer.UnitTests;

[Trait("Kind", "Unit")]
public sealed class ZeroGcImagePipelineTests
{
    private static readonly object SkiaLock = new();
    private static bool _skiaInitialized;

    private static void EnsureSkia()
    {
        lock (SkiaLock)
        {
            if (!_skiaInitialized && Application.Current == null)
            {
                SkiaPlatform.Initialize();
                _skiaInitialized = true;
            }
        }
    }

    private static void WriteNoisyPng(string path, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        var rng = new Random(42);
        var pixels = new SKColor[width * height];
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = new SKColor((byte)rng.Next(256), (byte)rng.Next(256), (byte)rng.Next(256), 255);
        bitmap.Pixels = pixels;
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        using var fs = File.Create(path);
        encoded.SaveTo(fs);
    }

    [Fact]
    public async Task PortfolioBitmapAndOcrSnapshotSurviveEviction()
    {
        EnsureSkia();
        var root = Directory.CreateTempSubdirectory("mx-snapshot-");
        try
        {
            var source = Path.Combine(root.FullName, "card.png");
            WriteNoisyPng(source, 64, 64);
            var service = new Services.Impl.FolderPhotoCoverService(new LegacyStubThumbnailService(File.ReadAllBytes(source)));
            var ct = TestContext.Current.CancellationToken;
            using var bitmap = await service.CreateBitmapAsync(root.FullName, 128, ct, Models.FolderPhotoCoverStyle.Portfolio);
            Assert.NotNull(bitmap);
            service.ClearPortfolioCache();
            File.Delete(source);
            var path = Path.Combine(root.FullName, "snapshot.png");
            await Views.InfoPanelView.SaveOcrSnapshotAsync(bitmap, path, ct);
            using var decoded = SKBitmap.Decode(path);
            Assert.Equal(128, decoded.Width);
            Assert.True(decoded.GetPixel(64, 64).Alpha > 200);
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyOwnedCacheFilesRetryReadConflictsWithoutDeleting(bool owned)
    {
        var root = Directory.CreateTempSubdirectory("mx-contention-");
        try
        {
            var path = Path.Combine(root.FullName, new string('f', 64) + ".png");
            File.WriteAllText(path, "untouched");
            int attempts = 0;
            using var result = await BoundedImageDecoder.LoadThumbnailAsync<MemoryStream>(
                () => Task.FromResult<string?>(path), null, 32, TestContext.Current.CancellationToken,
                (_, _, _) => ++attempts == 1 ? throw new IOException() : new(new MemoryStream()),
                (_, _, _) => throw new InvalidOperationException(),
                owned ? root.FullName : Path.Combine(root.FullName, "other"));
            Assert.Equal(owned ? 2 : 1, attempts);
            Assert.Equal(owned, result != null);
            Assert.Equal("untouched", File.ReadAllText(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task BlockedPngWritesReleaseBothDecodeSlots()
    {
        var root = Directory.CreateTempSubdirectory("mx-gate-");
        var path = Path.Combine(root.FullName, "input.png");
        WriteNoisyPng(path, 64, 64);
        var ct = TestContext.Current.CancellationToken;
        using var ready = new CountdownEvent(2);
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(10);
        Task<bool> Publish() => Task.Factory.StartNew(() =>
        {
            using var output = new PausedStream(ready, resume);
            return BoundedImageDecoder.EncodePngFileToStream(path, 32, output, ct);
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var writers = Task.WhenAll(Publish(), Publish());
        try
        {
            Assert.True(ready.Wait(timeout, ct));
            Assert.Equal(0, BoundedImageDecoder.Statistics.ReservedBytes);
            using var third = await Task.Run(() => BoundedImageDecoder.DecodeSkiaFromFile(path, 16, ct), ct)
                .WaitAsync(timeout, ct);
            Assert.NotNull(third);
        }
        finally
        {
            resume.Set();
            try { Assert.All(await writers, value => Assert.True(value)); }
            finally { root.Delete(true); }
        }
    }

    private sealed class PausedStream(CountdownEvent ready, ManualResetEventSlim resume) : MemoryStream
    {
        private bool _started;
        public override void Write(byte[] buffer, int offset, int count) => Pause();
        public override void Write(ReadOnlySpan<byte> buffer) => Pause();
        private void Pause()
        {
            if (_started) return;
            _started = true;
            ready.Signal();
            if (!resume.Wait(TimeSpan.FromSeconds(30))) throw new TimeoutException();
        }
    }

    [Fact]
    public void DecodeBitmapFromFile_SupportsUnicodePath_Downscales_AndRetainsOwnPixels()
    {
        EnsureSkia();
        var root = Directory.CreateTempSubdirectory("mx-zgc-图片测试-");
        try
        {
            var path = Path.Combine(root.FullName, "测试原图.png");
            WriteNoisyPng(path, 640, 480);
            var fileLength = new FileInfo(path).Length;
            Assert.True(fileLength > 500_000, $"Expected large PNG, got {fileLength} bytes");

            // Warm up once before measuring steady-state thread allocation.
            using (var warm = BoundedImageDecoder.DecodeBitmapFromFile(path, 128, TestContext.Current.CancellationToken))
                Assert.NotNull(warm);

            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            using var decoded = BoundedImageDecoder.DecodeBitmapFromFile(path, 128, TestContext.Current.CancellationToken);
            var allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

            Assert.NotNull(decoded);
            Assert.Equal(128, decoded!.PixelSize.Width);
            Assert.Equal(96, decoded.PixelSize.Height);
            Assert.True(allocDelta < fileLength / 4,
                $"Expected streaming decode to avoid whole-file buffer allocation: alloc={allocDelta} file={fileLength}");

            // Avalonia Bitmap copies pixels into its own native buffer; deleting source must keep it valid.
            File.Delete(path);
            Assert.Equal(128, decoded.PixelSize.Width);
            Assert.Equal(0, BoundedImageDecoder.Statistics.ReservedBytes);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void DecodeSkiaFromFile_And_EncodePngFileToStream_WorkAndReleaseReservation()
    {
        var root = Directory.CreateTempSubdirectory("mx-zgc-stream-");
        try
        {
            var path = Path.Combine(root.FullName, "source.png");
            WriteNoisyPng(path, 400, 200);

            using var skia = BoundedImageDecoder.DecodeSkiaFromFile(path, 100, TestContext.Current.CancellationToken);
            Assert.NotNull(skia);
            Assert.Equal(100, skia!.Width);
            Assert.Equal(50, skia.Height);

            using var output = new MemoryStream();
            Assert.True(BoundedImageDecoder.EncodePngFileToStream(path, 80, output, TestContext.Current.CancellationToken));
            Assert.True(output.Length > 0);
            output.Position = 0;
            using var redecoded = SKBitmap.Decode(output);
            Assert.NotNull(redecoded);
            Assert.Equal(80, redecoded!.Width);
            Assert.Equal(40, redecoded.Height);

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                BoundedImageDecoder.DecodeSkiaFromFile(path, 80, cts.Token));
            Assert.Equal(0, BoundedImageDecoder.Statistics.ReservedBytes);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public void DecodeFaceCropPngFromFile_CropsQuadrantAndReleasesReservation()
    {
        var root = Directory.CreateTempSubdirectory("mx-zgc-face-");
        try
        {
            var path = Path.Combine(root.FullName, "quads.png");
            using (var bitmap = new SKBitmap(400, 400, SKColorType.Bgra8888, SKAlphaType.Premul))
            using (var canvas = new SKCanvas(bitmap))
            {
                canvas.Clear(new SKColor(0, 0, 255, 255));
                using var red = new SKPaint { Color = new SKColor(255, 0, 0, 255) };
                canvas.DrawRect(0, 0, 200, 200, red);
                using var img = SKImage.FromBitmap(bitmap);
                using var data = img.Encode(SKEncodedImageFormat.Png, 90);
                using var fs = File.Create(path);
                data.SaveTo(fs);
            }

            var cropped = BoundedImageDecoder.DecodeFaceCropPngFromFile(
                path, bx: 0.05f, by: 0.05f, bw: 0.3f, bh: 0.3f, maxPixelSize: 64, TestContext.Current.CancellationToken);
            Assert.NotNull(cropped);
            using var result = SKBitmap.Decode(cropped!);
            Assert.NotNull(result);
            Assert.Equal(64, result!.Width);
            Assert.Equal(64, result.Height);
            var center = result.GetPixel(32, 32);
            Assert.True(center.Red > 200 && center.Blue < 40, $"Expected red quadrant pixel, got {center}");
            Assert.Equal(0, BoundedImageDecoder.Statistics.ReservedBytes);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task DefaultThumbnailInterfaceMethods_StayCompatibleWithLegacyInMemoryStub()
    {
        EnsureSkia();
        using var bmp = new SKBitmap(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bmp)) canvas.Clear(SKColors.Green);
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 90);
        var bytes = data.ToArray();

        IThumbnailService stub = new LegacyStubThumbnailService(bytes);
        var cachePath = await stub.GetThumbnailCachePathAsync("/tmp/demo.png", 32, TestContext.Current.CancellationToken);
        Assert.Equal(string.Empty, cachePath);

        using var decoded = await stub.GetThumbnailBitmapAsync("/tmp/demo.png", 32, TestContext.Current.CancellationToken);
        Assert.NotNull(decoded);
        Assert.Equal(32, decoded!.PixelSize.Width);
        Assert.Equal(32, decoded.PixelSize.Height);
    }

    [Fact]
    public async Task MacThumbnailService_GetThumbnailCachePathAsync_UsesDiskCacheWithoutPopulatingByteCache()
    {
        var root = Directory.CreateTempSubdirectory("mx-zgc-macsvc-");
        try
        {
            var cacheDir = Path.Combine(root.FullName, "cache");
            var sourcePath = Path.Combine(root.FullName, "photo.png");
            WriteNoisyPng(sourcePath, 160, 120);

            var service = new Platforms.MacCatalyst.Services.MacThumbnailService(cacheDir, 16 * 1024 * 1024, 0.8);
            var firstPath = await service.GetThumbnailCachePathAsync(sourcePath, 64, TestContext.Current.CancellationToken);
            Assert.NotNull(firstPath);
            Assert.True(File.Exists(firstPath));

            var diag = ((IMemoryDiagnosticSource)service).GetMemoryState();
            Assert.Equal(0, diag.Entries);
            Assert.Equal(0, diag.Bytes);

            var secondPath = await service.GetThumbnailCachePathAsync(sourcePath, 64, TestContext.Current.CancellationToken);
            Assert.Equal(firstPath, secondPath);
            await File.WriteAllBytesAsync(firstPath!, [1, 2, 3], TestContext.Current.CancellationToken);
            using var repaired = await service.GetThumbnailBitmapAsync(sourcePath, 64, TestContext.Current.CancellationToken);
            Assert.NotNull(repaired);
            Assert.True(new FileInfo(firstPath!).Length > 3);
            Assert.Equal(0, ((IMemoryDiagnosticSource)service).GetMemoryState().Entries);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Fact]
    public async Task OversizedCacheFileIsNeitherDeletedNorRegenerated()
    {
        var root = Directory.CreateTempSubdirectory("mx-oversize-");
        try
        {
            var path = Path.Combine(root.FullName, new string('a', 64) + ".png");
            using (var file = File.Create(path)) file.SetLength(BoundedImageDecoder.MaxEncodedBytes + 1L);
            var requests = 0;
            using var result = await BoundedImageDecoder.LoadThumbnailAsync(
                () => { requests++; return Task.FromResult<string?>(path); },
                null, 32, TestContext.Current.CancellationToken, root.FullName);
            Assert.Null(result);
            Assert.Equal(1, requests);
            Assert.True(File.Exists(path));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task CancelDuringDecodeDisposesUnclaimedResult()
    {
        using var cancellation = new CancellationTokenSource();
        using var image = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            BoundedImageDecoder.LoadThumbnailAsync<MemoryStream>(
                () => Task.FromResult<string?>("image.png"), null, 32, cancellation.Token,
                (_, _, _) => { cancellation.Cancel(); return new(image); },
                (_, _, _) => throw new InvalidOperationException()));
        Assert.False(image.CanRead);
    }

    [Fact]
    public void PngPublicationCanReturnIndependentPixelsWithoutReadingCache()
    {
        EnsureSkia();
        var root = Directory.CreateTempSubdirectory("mx-direct-");
        Avalonia.Media.Imaging.Bitmap? result = null;
        try
        {
            var path = Path.Combine(root.FullName, "photo.png");
            WriteNoisyPng(path, 160, 80);
            using var output = new MemoryStream();
            Assert.True(BoundedImageDecoder.EncodePngFileToStream(path, 64, output,
                TestContext.Current.CancellationToken, bitmap => result = bitmap));
            File.Delete(path);
            Assert.NotNull(result);
            Assert.Equal(new PixelSize(64, 32), result.PixelSize);
            output.Position = 0;
            using var disk = SKBitmap.Decode(output);
            Assert.Equal(result.PixelSize.Width, disk.Width);
            Assert.Equal(result.PixelSize.Height, disk.Height);
        }
        finally { result?.Dispose(); root.Delete(true); }
    }

    [Fact]
    public void NativePageDecodeKeepsPixelsAfterEncodedDataIsReleased()
    {
        EnsureSkia();
        using var source = new SKBitmap(96, 48);
        source.Erase(SKColors.Coral);
        using var png = source.Encode(SKEncodedImageFormat.Png, 90);
        using var stream = new SKDynamicMemoryWStream();
        var bytes = png.ToArray();
        Assert.True(stream.Write(bytes, bytes.Length));
        Avalonia.Media.Imaging.Bitmap? bitmap;
        using (var data = stream.DetachAsData())
            bitmap = BoundedImageDecoder.DecodeNative(data, 48, TestContext.Current.CancellationToken);
        using (bitmap)
        {
            Assert.NotNull(bitmap);
            Assert.Equal(new PixelSize(48, 24), bitmap.PixelSize);
            using var output = new MemoryStream();
            bitmap.Save(output);
            output.Position = 0;
            using var copied = SKBitmap.Decode(output);
            Assert.Equal(SKColors.Coral, copied.GetPixel(20, 10));
        }
    }

    [Fact]
    public async Task PluginPageIsRemovedAndCanBeDecodedAgainFromDiskCache()
    {
        EnsureSkia();
        var root = Directory.CreateTempSubdirectory("mx-plugin-page-");
        try
        {
            var token = TestContext.Current.CancellationToken;
            var output = Directory.CreateDirectory(Path.Combine(root.FullName, "preview", "demo"));
            var path = Path.Combine(output.FullName, "page.png");
            WriteNoisyPng(path, 512, 256);
            var cache = new PreviewDiskCache(Path.Combine(root.FullName, "cache"));
            var source = Path.Combine(root.FullName, "source.test");
            using var first = await PreviewImageLoader.LoadContainedAsync(root.FullName, "demo",
                "/work/preview/demo/page.png", 128, token, data => cache.PutPage("plugin", "key", source, data));
            Assert.False(File.Exists(path));
            Assert.Equal(new PixelSize(128, 64), first.PixelSize);
            using var second = await PreviewImageLoader.LoadCachedAsync(
                () => cache.GetPagePath("plugin", "key", source), 128, token);
            Assert.NotNull(second);
            Assert.Equal(first.PixelSize, second.PixelSize);

            await File.WriteAllBytesAsync(path, [1, 2, 3], token);
            await Assert.ThrowsAsync<InvalidDataException>(() => PreviewImageLoader.LoadContainedAsync(
                root.FullName, "demo", "/work/preview/demo/page.png", 128, token));
            Assert.False(File.Exists(path));
        }
        finally { root.Delete(true); }
    }

    private sealed class LegacyStubThumbnailService(byte[] bytes) : IThumbnailService
    {
        public Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
            => Task.FromResult<ThumbnailResult?>(new ThumbnailResult(bytes, string.Empty));
        public Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(bytes);
        public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default)
            => Task.FromResult<byte[]?>(null);
        public bool IsImageFile(string extension) => true;
        public void EvictFromCache(string filePath) { }
    }
}
