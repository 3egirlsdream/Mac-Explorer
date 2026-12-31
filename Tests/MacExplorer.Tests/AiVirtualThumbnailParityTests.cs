using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.Graphics;
using AwAUI.Text.Testing;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class AiVirtualThumbnailParityTests : IDisposable
{
    private readonly string _tempRoot;

    public AiVirtualThumbnailParityTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"MacExplorer.AiVirtualThumb.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private sealed class RejectingThumbnailService : IThumbnailService
    {
        private int _calls;
        public int CallCount => Volatile.Read(ref _calls);

        public Task<ThumbnailResult?> GetThumbnailResultAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException($"Virtual sentinel path must never call GetThumbnailResultAsync: {filePath}");
        }

        public Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException($"Virtual sentinel path must never call GetThumbnailAsync: {filePath}");
        }

        public Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _calls);
            throw new InvalidOperationException($"UI list/column views must never call GetFaceCropAsync: {filePath}");
        }

        public bool IsImageFile(string extension) => true;

        public void EvictFromCache(string filePath)
        {
            Interlocked.Increment(ref _calls);
        }
    }

    private static byte[] CreateSyntheticPng32x32(
        byte bgR, byte bgG, byte bgB,
        byte centerR, byte centerG, byte centerB)
    {
        var info = new SKImageInfo(32, 32, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bmp = new SKBitmap(info);
        using (var canvas = new SKCanvas(bmp))
        {
            canvas.Clear(new SKColor(bgR, bgG, bgB, 255));
            using var paint = new SKPaint
            {
                Color = new SKColor(centerR, centerG, centerB, 255),
                IsAntialias = false
            };
            canvas.DrawRect(new SKRect(8, 8, 24, 24), paint);
        }
        using var image = SKImage.FromBitmap(bmp);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    private static string CreateSyntheticPngDataUri(
        byte bgR, byte bgG, byte bgB,
        byte centerR, byte centerG, byte centerB)
        => $"data:image/png;base64,{Convert.ToBase64String(CreateSyntheticPng32x32(bgR, bgG, bgB, centerR, centerG, centerB))}";

    private static FileSystemEntry CreateAiFaceEntry(
        int clusterId,
        string name = "Synthetic Person",
        string? thumbnailUrl = null,
        string? iconUrl = null,
        int faceCount = 7) => new()
    {
        FullPath = $"{VirtualPath.AiFacePrefix}{clusterId}",
        Name = name,
        IsDirectory = true,
        IconKey = "ai-face",
        ThumbnailUrl = thumbnailUrl,
        IconUrl = iconUrl,
        Size = faceCount,
        IsVirtual = true,
        VirtualFolderType = "face",
        VirtualFolderKey = clusterId.ToString(),
        VirtualItemCount = faceCount
    };

    private static async Task<Avalonia.Media.Imaging.Bitmap> WaitForDecodedBitmapAsync(
        Func<Avalonia.Media.Imaging.Bitmap> getter,
        Avalonia.Media.Imaging.Bitmap genericFallback,
        int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        var current = getter();
        while (ReferenceEquals(current, genericFallback) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
            current = getter();
        }
        return current;
    }

    private static (int R, int G, int B, int A) ReadCenterRgba(Avalonia.Media.Imaging.Bitmap bitmap)
    {
        var native = bitmap.NativeBitmap ?? throw new InvalidOperationException("Expected NativeBitmap on decoded image.");
        var rgba = native.ToRgbaUnpremultiplied();
        var cx = native.Width / 2;
        var cy = native.Height / 2;
        var offset = (cy * native.Width + cx) * 4;
        return (rgba[offset], rgba[offset + 1], rgba[offset + 2], rgba[offset + 3]);
    }

    [Fact]
    public async Task ProvidedDataUriThumbnail_RendersActualSyntheticBitmap_InFastFileListAndMillerColumns_WithoutTouchingSentinelPath()
    {
        var rejectingThumbs = new RejectingThumbnailService();
        var dataUri = CreateSyntheticPngDataUri(24, 96, 180, 220, 48, 64);
        var entry = CreateAiFaceEntry(101, "Cluster 101", thumbnailUrl: dataUri, faceCount: 14);

        var listView = new FastFileListView
        {
            Mode = ViewMode.Grid,
            Entries = [entry],
            ThumbnailService = rejectingThumbs
        };

        var genericGrid = SvgIconCache.GetAiIcon("ai-face", 128);
        var decodedGrid = await WaitForDecodedBitmapAsync(
            () => listView.GetDisplayBitmapForTest(entry, 128, out _),
            genericGrid);

        Assert.False(ReferenceEquals(decodedGrid, genericGrid));
        Assert.Equal(32, decodedGrid.PixelSize.Width);
        Assert.Equal(32, decodedGrid.PixelSize.Height);
        var gridCenter = ReadCenterRgba(decodedGrid);
        Assert.Equal((220, 48, 64, 255), gridCenter);

        // Cached drag/preview lookup also returns the decoded synthetic bitmap.
        var cachedDrag = listView.TryGetCachedDisplayBitmapForTest(entry, 128);
        Assert.Same(decodedGrid, cachedDrag);

        // MillerColumnsView also renders the actual provided synthetic thumbnail and drag icon.
        var millerView = new MillerColumnsView
        {
            Columns =
            [
                new MillerColumnState
                {
                    Index = 0,
                    DirectoryPath = VirtualPath.AiPeople,
                    Entries = [entry]
                }
            ],
            ThumbnailService = rejectingThumbs
        };

        var genericMiller = SvgIconCache.GetAiIcon("ai-face", 36);
        var decodedMiller = await WaitForDecodedBitmapAsync(
            () => millerView.GetDisplayBitmapForTest(entry, 36, out _),
            genericMiller);

        Assert.False(ReferenceEquals(decodedMiller, genericMiller));
        Assert.Equal(32, decodedMiller.PixelSize.Width);
        Assert.Equal(32, decodedMiller.PixelSize.Height);
        Assert.Equal((220, 48, 64, 255), ReadCenterRgba(decodedMiller));
        Assert.False(ReferenceEquals(millerView.ResolveDragIconForTest(entry), SvgIconCache.GetAiIcon("ai-face", 96)));

        // Virtual sentinel FullPath must never trigger native/disk ThumbnailService calls.
        Assert.Equal(0, rejectingThumbs.CallCount);
    }

    [Fact]
    public async Task ProvidedLocalPngPathAndFileUri_RendersActualSyntheticBitmap_InBothViews()
    {
        var rejectingThumbs = new RejectingThumbnailService();
        var pngPath = Path.Combine(_tempRoot, "synthetic-face-32.png");
        await File.WriteAllBytesAsync(pngPath, CreateSyntheticPng32x32(16, 140, 88, 240, 200, 32));

        var pathEntry = CreateAiFaceEntry(102, "Local Path Face", thumbnailUrl: pngPath, faceCount: 5);
        var uriEntry = CreateAiFaceEntry(103, "File Uri Face", iconUrl: new Uri(pngPath).AbsoluteUri, faceCount: 3);

        var listView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [pathEntry, uriEntry],
            ThumbnailService = rejectingThumbs
        };
        var millerView = new MillerColumnsView
        {
            Columns =
            [
                new MillerColumnState
                {
                    Index = 0,
                    DirectoryPath = VirtualPath.AiPeople,
                    Entries = [pathEntry, uriEntry]
                }
            ],
            ThumbnailService = rejectingThumbs
        };

        var genericList = SvgIconCache.GetAiIcon("ai-face", 48);
        var decodedPath = await WaitForDecodedBitmapAsync(
            () => listView.GetDisplayBitmapForTest(pathEntry, 48, out _),
            genericList);
        Assert.False(ReferenceEquals(decodedPath, genericList));
        Assert.Equal((240, 200, 32, 255), ReadCenterRgba(decodedPath));

        var genericMiller = SvgIconCache.GetAiIcon("ai-face", 36);
        var decodedUri = await WaitForDecodedBitmapAsync(
            () => millerView.GetDisplayBitmapForTest(uriEntry, 36, out _),
            genericMiller);
        Assert.False(ReferenceEquals(decodedUri, genericMiller));
        Assert.Equal((240, 200, 32, 255), ReadCenterRgba(decodedUri));

        Assert.Equal(0, rejectingThumbs.CallCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("__ai:face:999")]
    [InlineData("https://example.invalid/face.png")]
    [InlineData("http://127.0.0.1/face.png")]
    [InlineData("relative/face.png")]
    [InlineData("data:text/plain;base64,SGVsbG8=")]
    [InlineData("data:image/png;base64,")]
    [InlineData("data:image/png;base64,%%%INVALID_BASE64%%%")]
    [InlineData("data:image/png;base64,AAECAwQF")]
    public async Task MissingOrInvalidThumbnailSource_FallsBackToGenericAiSvg_InBothViews(string? badSource)
    {
        var rejectingThumbs = new RejectingThumbnailService();
        var entry = CreateAiFaceEntry(200, "Fallback Face", thumbnailUrl: badSource, faceCount: 4);

        var listView = new FastFileListView
        {
            Mode = ViewMode.Grid,
            Entries = [entry],
            ThumbnailService = rejectingThumbs
        };
        var millerView = new MillerColumnsView
        {
            Columns =
            [
                new MillerColumnState
                {
                    Index = 0,
                    DirectoryPath = VirtualPath.AiPeople,
                    Entries = [entry]
                }
            ],
            ThumbnailService = rejectingThumbs
        };

        var genericList = SvgIconCache.GetAiIcon("ai-face", 128);
        var genericMiller = SvgIconCache.GetAiIcon("ai-face", 36);

        var firstList = listView.GetDisplayBitmapForTest(entry, 128, out var listPhotoThumb);
        var firstMiller = millerView.GetDisplayBitmapForTest(entry, 36, out var millerPhotoThumb);

        Assert.Same(genericList, firstList);
        Assert.Same(genericMiller, firstMiller);
        Assert.False(listPhotoThumb);
        Assert.False(millerPhotoThumb);

        // Allow any rejected decode attempt to finish and confirm fallback stays generic.
        await Task.Delay(60);

        Assert.Same(genericList, listView.GetDisplayBitmapForTest(entry, 128, out _));
        Assert.Same(genericMiller, millerView.GetDisplayBitmapForTest(entry, 36, out _));
        Assert.Equal(0, rejectingThumbs.CallCount);
    }

    [Fact]
    public async Task NonExistentLocalThumbnailFile_FallsBackToGenericAiSvg_WithoutThrowing()
    {
        var missingPath = Path.Combine(_tempRoot, "does-not-exist-face.png");
        var entry = CreateAiFaceEntry(205, "Missing Local File", thumbnailUrl: missingPath);

        var listView = new FastFileListView { Mode = ViewMode.List, Entries = [entry] };
        var millerView = new MillerColumnsView
        {
            Columns = [new MillerColumnState { Index = 0, DirectoryPath = VirtualPath.AiPeople, Entries = [entry] }]
        };

        var genericList = SvgIconCache.GetAiIcon("ai-face", 48);
        var genericMiller = SvgIconCache.GetAiIcon("ai-face", 36);

        Assert.Same(genericList, listView.GetDisplayBitmapForTest(entry, 48, out _));
        Assert.Same(genericMiller, millerView.GetDisplayBitmapForTest(entry, 36, out _));

        await Task.Delay(60);

        Assert.Same(genericList, listView.GetDisplayBitmapForTest(entry, 48, out _));
        Assert.Same(genericMiller, millerView.GetDisplayBitmapForTest(entry, 36, out _));
    }

    [Fact]
    public async Task LateAsyncThumbnailUrlChange_RepaintsWithoutFullDataScan_AndUpdatesRenderedBitmap_InBothViews()
    {
        var rejectingThumbs = new RejectingThumbnailService();
        var entry = CreateAiFaceEntry(301, "Async Face", thumbnailUrl: null, faceCount: 11);

        var listView = new FastFileListView
        {
            Mode = ViewMode.Grid,
            Entries = [entry],
            ThumbnailService = rejectingThumbs
        };
        listView.ObserveEntriesForTest();

        var millerView = new MillerColumnsView
        {
            Columns =
            [
                new MillerColumnState
                {
                    Index = 0,
                    DirectoryPath = VirtualPath.AiPeople,
                    Entries = [entry]
                }
            ],
            ThumbnailService = rejectingThumbs
        };
        millerView.ObserveEntriesForTest();

        // Initially no ThumbnailUrl -> generic AI face icon.
        var genericList = SvgIconCache.GetAiIcon("ai-face", 128);
        var genericMiller = SvgIconCache.GetAiIcon("ai-face", 36);
        Assert.Same(genericList, listView.GetDisplayBitmapForTest(entry, 128, out _));
        Assert.Same(genericMiller, millerView.GetDisplayBitmapForTest(entry, 36, out _));

        var listPaintBefore = listView.PaintVersionForTest;
        var listBuildBefore = listView.BuildCount;
        var millerPaintBefore = millerView.PaintVersionForTest;

        // Simulate late async ResolveFaceThumbnailsAsync arrival (matches AiViewModel.cs:629-634).
        var firstUri = CreateSyntheticPngDataUri(10, 20, 30, 44, 188, 92);
        entry.ThumbnailUrl = firstUri;
        entry.RaiseIconBindingChanged();

        // Repaint triggered immediately via PropertyChanged without Build/data-scan churn.
        Assert.True(listView.PaintVersionForTest > listPaintBefore);
        Assert.Equal(listBuildBefore, listView.BuildCount);
        Assert.True(millerView.PaintVersionForTest > millerPaintBefore);

        var listAfterFirst = await WaitForDecodedBitmapAsync(
            () => listView.GetDisplayBitmapForTest(entry, 128, out _),
            genericList);
        var millerAfterFirst = await WaitForDecodedBitmapAsync(
            () => millerView.GetDisplayBitmapForTest(entry, 36, out _),
            genericMiller);

        Assert.Equal((44, 188, 92, 255), ReadCenterRgba(listAfterFirst));
        Assert.Equal((44, 188, 92, 255), ReadCenterRgba(millerAfterFirst));

        // Second ThumbnailUrl update swaps cleanly to the new bitmap (no stale path-key hit).
        var listPaintBeforeSecond = listView.PaintVersionForTest;
        var millerPaintBeforeSecond = millerView.PaintVersionForTest;
        var secondUri = CreateSyntheticPngDataUri(50, 60, 70, 210, 95, 190);
        entry.ThumbnailUrl = secondUri;
        entry.RaiseIconBindingChanged();

        Assert.True(listView.PaintVersionForTest > listPaintBeforeSecond);
        Assert.True(millerView.PaintVersionForTest > millerPaintBeforeSecond);

        var deadline = Environment.TickCount64 + 3000;
        var listAfterSecond = listView.GetDisplayBitmapForTest(entry, 128, out _);
        while (ReferenceEquals(listAfterSecond, genericList) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(15);
            listAfterSecond = listView.GetDisplayBitmapForTest(entry, 128, out _);
        }
        Assert.Equal((210, 95, 190, 255), ReadCenterRgba(listAfterSecond));

        // Clearing ThumbnailUrl falls back immediately to the generic AI SVG.
        entry.ThumbnailUrl = null;
        entry.RaiseIconBindingChanged();
        Assert.Same(genericList, listView.GetDisplayBitmapForTest(entry, 128, out _));
        Assert.Same(genericMiller, millerView.GetDisplayBitmapForTest(entry, 36, out _));
        Assert.Equal(0, rejectingThumbs.CallCount);
    }

    [Fact]
    public void VirtualFolderMetadata_PreservesListSizeCount_KindText_AndStandardGridVirtualCountLayout()
    {
        var faceEntry = CreateAiFaceEntry(401, "Alice", faceCount: 12);
        var sceneEntry = new FileSystemEntry
        {
            FullPath = $"{VirtualPath.AiScenePrefix}beach",
            Name = "beach",
            IsDirectory = true,
            IconKey = "ai-scene",
            Size = 9,
            IsVirtual = true,
            VirtualFolderType = "scene",
            VirtualFolderKey = "scene:beach",
            VirtualItemCount = 9
        };
        var regularDir = new FileSystemEntry
        {
            FullPath = Path.Combine(_tempRoot, "normal-folder"),
            Name = "normal-folder",
            IsDirectory = true,
            Size = 4096
        };

        // List row Size column preserves virtual item count instead of flattening virtual directories to "--".
        Assert.Equal(LocalizationText.Get("{0} 项", 12), FastFileListView.ResolveListSizeCellText(faceEntry));
        Assert.Equal(LocalizationText.Get("{0} 项", 9), FastFileListView.ResolveListSizeCellText(sceneEntry));
        Assert.Equal("--", FastFileListView.ResolveListSizeCellText(regularDir));

        // KindText & VirtualCountText metadata remain intact.
        Assert.Equal(LocalizationText.Get("人物"), faceEntry.KindText);
        Assert.Equal(LocalizationText.Get("场景"), sceneEntry.KindText);
        Assert.Equal(LocalizationText.Get("{0} 张照片", 12), faceEntry.VirtualCountText);

        // Standard Grid reserves extra cell height for VirtualCountText when virtual entries are shown.
        var normalGridView = new FastFileListView { Mode = ViewMode.Grid, Entries = [regularDir] };
        var virtualGridView = new FastFileListView { Mode = ViewMode.Grid, Entries = [faceEntry, sceneEntry] };
        Assert.True(virtualGridView.StandardGridCellHeightForTest > normalGridView.StandardGridCellHeightForTest);

        // List & Standard Grid paint cleanly with virtual entries via TestTextEngine.
        var engine = new TestTextEngine();
        var listView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [faceEntry, sceneEntry]
        };
        var listDc = new DrawingContext(256);
        listView.PaintCore(engine, listDc, 800f, 300f);

        var gridDc = new DrawingContext(256);
        virtualGridView.PaintCore(engine, gridDc, 800f, 300f);
    }

    [Fact]
    public void AiPlatformRestriction_MatchesLegacyMacOnlySupport()
    {
        Assert.Equal(!OperatingSystem.IsWindows(), AiViewModel.IsSupportedOnCurrentPlatform);
    }
}
