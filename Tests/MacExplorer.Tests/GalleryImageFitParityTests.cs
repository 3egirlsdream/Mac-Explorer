using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class GalleryImageFitParityTests : IDisposable
{
    private readonly string _tempDir;

    public GalleryImageFitParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"fkfinder-gallery-fit-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public void PureGeometry_320x220_UpscalesTo526x362_MatchingLegacyGalleryImageCanvas()
    {
        // Height-constrained stage matching legacy GalleryPreviewHost height 390 (availH = 390 - 28 = 362).
        var heightBound = GalleryImageFitLayout.Calculate(320, 220, 960, 390);
        Assert.NotNull(heightBound);
        var hb = heightBound!.Value;
        Assert.Equal(362.0 / 220.0, hb.Scale, precision: 6);
        Assert.Equal(320.0 * (362.0 / 220.0), hb.DisplayWidth, precision: 4);
        Assert.Equal(362.0, hb.DisplayHeight, precision: 4);
        Assert.InRange(hb.DisplayWidth, 526.0, 527.0);
        Assert.Equal(hb.DisplayWidth, hb.BitmapWidth, precision: 4);
        Assert.Equal(hb.DisplayHeight, hb.BitmapHeight, precision: 4);
        Assert.Equal(320.0 / 220.0, hb.DisplayWidth / hb.DisplayHeight, precision: 6);
        Assert.Equal(8.0, hb.CornerRadius, precision: 4);
        Assert.Equal(0, hb.NormalizedRotation);
        Assert.False(hb.IsZoomed);

        // Width-constrained stage where availW = 554 - 28 = 526 -> 526 × 361.625.
        var widthBound = GalleryImageFitLayout.Calculate(320, 220, 554, 600);
        Assert.NotNull(widthBound);
        var wb = widthBound!.Value;
        Assert.Equal(526.0, wb.DisplayWidth, precision: 4);
        Assert.Equal(220.0 * (526.0 / 320.0), wb.DisplayHeight, precision: 4);
        Assert.InRange(wb.DisplayHeight, 361.5, 362.0);
    }

    [Fact]
    public void PureGeometry_TinyImagesBelow64_CapUpscaleAt4x_AndBoundary64IsUncapped()
    {
        var tiny16 = GalleryImageFitLayout.Calculate(16, 16, 960, 500);
        Assert.NotNull(tiny16);
        Assert.Equal(4.0, tiny16!.Value.Scale, precision: 6);
        Assert.Equal(64.0, tiny16.Value.DisplayWidth, precision: 4);
        Assert.Equal(64.0, tiny16.Value.DisplayHeight, precision: 4);

        var tiny32x24 = GalleryImageFitLayout.Calculate(32, 24, 960, 500);
        Assert.NotNull(tiny32x24);
        Assert.Equal(4.0, tiny32x24!.Value.Scale, precision: 6);
        Assert.Equal(128.0, tiny32x24.Value.DisplayWidth, precision: 4);
        Assert.Equal(96.0, tiny32x24.Value.DisplayHeight, precision: 4);

        var tiny63x40 = GalleryImageFitLayout.Calculate(63, 40, 960, 500);
        Assert.NotNull(tiny63x40);
        Assert.Equal(4.0, tiny63x40!.Value.Scale, precision: 6);
        Assert.Equal(252.0, tiny63x40.Value.DisplayWidth, precision: 4);
        Assert.Equal(160.0, tiny63x40.Value.DisplayHeight, precision: 4);

        // Corner radius clamps to min(drawW, drawH) / 6 just like GalleryImageCanvas.cs:94.
        var tiny4x4 = GalleryImageFitLayout.Calculate(4, 4, 960, 500);
        Assert.NotNull(tiny4x4);
        Assert.Equal(16.0, tiny4x4!.Value.DisplayWidth, precision: 4);
        Assert.Equal(16.0 / 6.0, tiny4x4.Value.CornerRadius, precision: 4);

        // Boundary max(effW, effH) == 64 is NOT < 64, so it upscales beyond 4x to fit viewport.
        var edge64 = GalleryImageFitLayout.Calculate(64, 40, 960, 390);
        Assert.NotNull(edge64);
        Assert.True(edge64!.Value.Scale > 4.0);
        Assert.Equal(362.0, edge64.Value.DisplayHeight, precision: 4);

        // Tiny image in an even smaller viewport still shrinks below 4x so it never overflows.
        var smallViewport = GalleryImageFitLayout.Calculate(32, 24, 80, 80);
        Assert.NotNull(smallViewport);
        Assert.Equal(52.0 / 32.0, smallViewport!.Value.Scale, precision: 6);
        Assert.Equal(52.0, smallViewport.Value.DisplayWidth, precision: 4);
        Assert.Equal(39.0, smallViewport.Value.DisplayHeight, precision: 4);
    }

    [Fact]
    public void PureGeometry_PortraitAndRotation_SwapsEffectiveDimensionsAt90And270()
    {
        // Portrait 220×320 at 0° in 960×390 (availW=932, availH=362).
        var portrait0 = GalleryImageFitLayout.Calculate(220, 320, 960, 390, rotationDegrees: 0);
        Assert.NotNull(portrait0);
        Assert.Equal(362.0 / 320.0, portrait0!.Value.Scale, precision: 6);
        Assert.Equal(220.0 * (362.0 / 320.0), portrait0.Value.DisplayWidth, precision: 4);
        Assert.Equal(362.0, portrait0.Value.DisplayHeight, precision: 4);
        Assert.Equal(portrait0.Value.DisplayWidth, portrait0.Value.BitmapWidth, precision: 4);
        Assert.Equal(portrait0.Value.DisplayHeight, portrait0.Value.BitmapHeight, precision: 4);

        // Portrait 220×320 rotated 90° becomes effective 320×220 -> expands to 526.55 × 362.
        var portrait90 = GalleryImageFitLayout.Calculate(220, 320, 960, 390, rotationDegrees: 90);
        Assert.NotNull(portrait90);
        Assert.Equal(90, portrait90!.Value.NormalizedRotation);
        Assert.Equal(362.0 / 220.0, portrait90.Value.Scale, precision: 6);
        Assert.Equal(320.0 * (362.0 / 220.0), portrait90.Value.DisplayWidth, precision: 4);
        Assert.Equal(362.0, portrait90.Value.DisplayHeight, precision: 4);
        // Unrotated bitmap dimensions are swapped relative to post-rotation display slot.
        Assert.Equal(portrait90.Value.DisplayHeight, portrait90.Value.BitmapWidth, precision: 4);
        Assert.Equal(portrait90.Value.DisplayWidth, portrait90.Value.BitmapHeight, precision: 4);

        // -90° normalizes to 270° and produces identical footprint.
        var portraitNeg90 = GalleryImageFitLayout.Calculate(220, 320, 960, 390, rotationDegrees: -90);
        Assert.NotNull(portraitNeg90);
        Assert.Equal(270, portraitNeg90!.Value.NormalizedRotation);
        Assert.Equal(portrait90.Value.DisplayWidth, portraitNeg90.Value.DisplayWidth, precision: 4);
        Assert.Equal(portrait90.Value.DisplayHeight, portraitNeg90.Value.DisplayHeight, precision: 4);

        // 180° does not swap dimensions.
        var portrait180 = GalleryImageFitLayout.Calculate(220, 320, 960, 390, rotationDegrees: 180);
        Assert.NotNull(portrait180);
        Assert.Equal(180, portrait180!.Value.NormalizedRotation);
        Assert.Equal(portrait0.Value.DisplayWidth, portrait180.Value.DisplayWidth, precision: 4);
        Assert.Equal(portrait0.Value.DisplayHeight, portrait180.Value.DisplayHeight, precision: 4);

        // Landscape 320×220 rotated 90° becomes effective 220×320 -> 248.88 × 362 (fits without clipping).
        var landscape90 = GalleryImageFitLayout.Calculate(320, 220, 960, 390, rotationDegrees: 90);
        Assert.NotNull(landscape90);
        Assert.Equal(220.0 * (362.0 / 320.0), landscape90!.Value.DisplayWidth, precision: 4);
        Assert.Equal(362.0, landscape90.Value.DisplayHeight, precision: 4);
        Assert.Equal(362.0, landscape90.Value.BitmapWidth, precision: 4);
        Assert.Equal(landscape90.Value.DisplayWidth, landscape90.Value.BitmapHeight, precision: 4);
    }

    [Theory]
    [InlineData(320, 220, 300, 600, 272.0, 187.0)]      // narrow viewport (width constrained)
    [InlineData(320, 220, 1200, 300, 395.6364, 272.0)]  // wide short viewport (height constrained)
    [InlineData(4000, 3000, 960, 390, 482.6667, 362.0)] // large photo downscale
    [InlineData(1000, 1000, 500, 500, 472.0, 472.0)]    // square viewport
    public void PureGeometry_DifferentViewports_FitWithinMarginAndPreserveAspectRatio(
        int pxW, int pxH, double vpW, double vpH, double expectedW, double expectedH)
    {
        var result = GalleryImageFitLayout.Calculate(pxW, pxH, vpW, vpH);
        Assert.NotNull(result);
        var r = result!.Value;
        Assert.Equal(expectedW, r.DisplayWidth, precision: 3);
        Assert.Equal(expectedH, r.DisplayHeight, precision: 3);
        Assert.True(r.DisplayWidth <= vpW - GalleryImageFitLayout.DefaultInnerMargin * 2 + 0.01);
        Assert.True(r.DisplayHeight <= vpH - GalleryImageFitLayout.DefaultInnerMargin * 2 + 0.01);
        Assert.Equal((double)pxW / pxH, r.DisplayWidth / r.DisplayHeight, precision: 5);
    }

    [Fact]
    public void PureGeometry_VerySmallViewport_ClampsSafelyToAtLeast1Px()
    {
        var clamped = GalleryImageFitLayout.Calculate(320, 220, 20, 20);
        Assert.NotNull(clamped);
        Assert.True(clamped!.Value.DisplayWidth >= 1.0);
        Assert.True(clamped.Value.DisplayHeight >= 1.0);
        Assert.True(double.IsFinite(clamped.Value.Scale));
    }

    [Fact]
    public void PureGeometry_UnknownDimensionsOrInvalidViewport_ReturnsNull_AndMetaFallsBackToKind()
    {
        Assert.Null(GalleryImageFitLayout.Calculate(0, 220, 960, 390));
        Assert.Null(GalleryImageFitLayout.Calculate(320, 0, 960, 390));
        Assert.Null(GalleryImageFitLayout.Calculate(-320, 220, 960, 390));
        Assert.Null(GalleryImageFitLayout.Calculate(320, 220, 0, 390));
        Assert.Null(GalleryImageFitLayout.Calculate(320, 220, 960, 1));
        Assert.Null(GalleryImageFitLayout.Calculate(320, 220, double.NaN, 390));
        Assert.Null(GalleryImageFitLayout.Calculate(320, 220, 960, double.PositiveInfinity));

        // Unknown pixel size preserves Kind fallback.
        Assert.Equal(
            "PNG 图像 · 157.14 KB",
            GalleryImageFitLayout.BuildImageMetaText(null, "157.14 KB", 0, "PNG 图像"));
        Assert.Equal(
            "PNG 图像 · 157.14 KB · 90°",
            GalleryImageFitLayout.BuildImageMetaText(new GalleryImagePixelSize(0, 0), "157.14 KB", 90, "PNG 图像"));

        // Known pixel size prioritizes original dimensions over Kind, keeping original W × H on rotation.
        Assert.Equal(
            "320 × 220 · 157.14 KB",
            GalleryImageFitLayout.BuildImageMetaText(new GalleryImagePixelSize(320, 220), "157.14 KB", 0, "PNG 图像"));
        Assert.Equal(
            "320 × 220 · 157.14 KB · 90°",
            GalleryImageFitLayout.BuildImageMetaText(new GalleryImagePixelSize(320, 220), "157.14 KB", 90, "PNG 图像"));
    }

    [Fact]
    public void PureGeometry_FitVsZoom_ScalesUpPreservingAspectRatioAcrossRotations()
    {
        var fit0 = GalleryImageFitLayout.Calculate(320, 220, 960, 390, rotationDegrees: 0, zoomed: false);
        var zoom0 = GalleryImageFitLayout.Calculate(320, 220, 960, 390, rotationDegrees: 0, zoomed: true);
        Assert.NotNull(fit0);
        Assert.NotNull(zoom0);
        Assert.True(zoom0!.Value.IsZoomed);
        Assert.True(zoom0.Value.Scale > fit0!.Value.Scale * 2.0);
        Assert.Equal(2.0 * (390.0 / 220.0), zoom0.Value.Scale, precision: 6);
        Assert.Equal(320.0 / 220.0, zoom0.Value.DisplayWidth / zoom0.Value.DisplayHeight, precision: 6);

        var fit90 = GalleryImageFitLayout.Calculate(320, 220, 960, 390, rotationDegrees: 90, zoomed: false);
        var zoom90 = GalleryImageFitLayout.Calculate(320, 220, 960, 390, rotationDegrees: 90, zoomed: true);
        Assert.NotNull(fit90);
        Assert.NotNull(zoom90);
        Assert.True(zoom90!.Value.DisplayWidth > fit90!.Value.DisplayWidth);
        Assert.True(zoom90.Value.DisplayHeight > fit90.Value.DisplayHeight);
        Assert.Equal(220.0 / 320.0, zoom90.Value.DisplayWidth / zoom90.Value.DisplayHeight, precision: 6);
        Assert.Equal(zoom90.Value.DisplayHeight, zoom90.Value.BitmapWidth, precision: 4);
        Assert.Equal(zoom90.Value.DisplayWidth, zoom90.Value.BitmapHeight, precision: 4);
    }

    [Fact]
    public async Task FileGalleryView_Synthetic320x220Png_FitsActively_ShowsPixels_Rotates_Zooms_AndResizes()
    {
        var imgPath = WriteSyntheticPng("sample-320x220.png", 320, 220);
        var entry = MakeEntry(imgPath, ".png");

        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry
        };
        view.SetStageViewportForTests(960f, 390f);

        // First render must stay non-blocking (async header probe), falling back cleanly until ready.
        var initial = view.RenderNodeTree();
        var initialMeta = FindElementByKey(initial, "gallery-bar-meta");
        Assert.NotNull(initialMeta);
        Assert.Contains(entry.KindText, CollectText(initialMeta!), StringComparison.Ordinal);

        // Wait for async header-only pixel size resolution.
        var fitted = await BuildUntilAsync(view, tree =>
            FindElementByKey(tree, $"hero-img-slot:{imgPath}") is { } s
            && GetAttr(s, "data-fit-mode") == "fit");

        Assert.Equal(new GalleryImagePixelSize(320, 220), view.ActiveImagePixelSizeForTests);

        var metaSpan = FindElementByKey(fitted, "gallery-bar-meta");
        Assert.NotNull(metaSpan);
        Assert.Equal($"320 × 220 · {entry.FormattedSize}", CollectText(metaSpan!));

        var slot = FindElementByKey(fitted, $"hero-img-slot:{imgPath}");
        var frame = FindElementByKey(fitted, $"hero-img-frame:{imgPath}");
        Assert.NotNull(slot);
        Assert.NotNull(frame);
        Assert.Equal("320", GetAttr(slot!, "data-pixel-width"));
        Assert.Equal("220", GetAttr(slot!, "data-pixel-height"));
        Assert.Contains("width:526.55px;height:362px;", slot!.Style.Text, StringComparison.Ordinal);
        Assert.Contains("width:526.55px;height:362px;", frame!.Style.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("width:100%;", frame.Style.Text, StringComparison.Ordinal);

        // Rotate 90°: slot swaps to 248.88×362, frame stays unrotated bitmap size 362×248.88 with rotate(90deg),
        // and metadata keeps original 320 × 220 while appending · 90°.
        Assert.True(view.DispatchKey("r"));
        var rotated = view.RenderNodeTree();
        var rotMeta = FindElementByKey(rotated, "gallery-bar-meta");
        Assert.NotNull(rotMeta);
        Assert.Equal($"320 × 220 · {entry.FormattedSize} · 90°", CollectText(rotMeta!));

        var rotSlot = FindElementByKey(rotated, $"hero-img-slot:{imgPath}");
        var rotFrame = FindElementByKey(rotated, $"hero-img-frame:{imgPath}");
        Assert.NotNull(rotSlot);
        Assert.NotNull(rotFrame);
        Assert.Contains("width:248.88px;height:362px;", rotSlot!.Style.Text, StringComparison.Ordinal);
        Assert.Contains("width:362px;height:248.88px;", rotFrame!.Style.Text, StringComparison.Ordinal);
        Assert.Contains("transform:rotate(90deg);", rotFrame.Style.Text, StringComparison.Ordinal);

        // Rotate back to 0° (Shift+R) and toggle zoom (Z).
        Assert.True(view.DispatchKey("r", global::AwAUI.Platform.KeyModifiers.Shift));
        Assert.True(view.DispatchKey("z"));
        var zoomed = view.RenderNodeTree();
        var zoomSlot = FindElementByKey(zoomed, $"hero-img-slot:{imgPath}");
        Assert.NotNull(zoomSlot);
        Assert.Equal("zoom", GetAttr(zoomSlot!, "data-fit-mode"));
        Assert.Contains("width:1134.55px;height:780px;", zoomSlot!.Style.Text, StringComparison.Ordinal);

        // Exit zoom and simulate window/stage resize to 600×300 (availW=572, availH=272 -> 395.64×272).
        Assert.True(view.DispatchKey("z"));
        view.ObserveStageViewportSizeForTests(600f, 300f);
        var resized = view.RenderNodeTree();
        var resizedSlot = FindElementByKey(resized, $"hero-img-slot:{imgPath}");
        Assert.NotNull(resizedSlot);
        Assert.Equal("fit", GetAttr(resizedSlot!, "data-fit-mode"));
        Assert.Contains("width:395.64px;height:272px;", resizedSlot!.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileGalleryView_SelectionChange_DiscardsStaleAsyncMetadata()
    {
        var pathA = WriteRawBytes("first.png", [0x01, 0x02, 0x03]);
        var pathB = WriteRawBytes("second.png", [0x04, 0x05, 0x06]);
        var entryA = MakeEntry(pathA, ".png");
        var entryB = MakeEntry(pathB, ".png");

        var metadataService = new DeferredMetadataService();
        var view = new FileGalleryView
        {
            Entries = [entryA, entryB],
            SelectedEntry = entryA,
            MetadataService = metadataService
        };
        view.SetStageViewportForTests(960f, 390f);

        // Start async metadata lookup for A (still pending).
        _ = view.RenderNodeTree();
        await metadataService.WaitForRequestAsync(pathA);

        // Switch to B before A resolves.
        view.SelectFilmstripEntry(entryB);
        var treeBInitial = view.RenderNodeTree();
        await metadataService.WaitForRequestAsync(pathB);
        Assert.Null(view.ActiveImagePixelSizeForTests);
        Assert.Contains(entryB.KindText, CollectText(FindElementByKey(treeBInitial, "gallery-bar-meta")!), StringComparison.Ordinal);

        // Complete A's stale metadata AFTER selection moved to B.
        metadataService.Complete(pathA, 800, 600);
        await Task.Delay(80);

        var treeBAfterStaleA = view.RenderNodeTree();
        Assert.Null(view.ActiveImagePixelSizeForTests);
        var metaAfterStale = CollectText(FindElementByKey(treeBAfterStaleA, "gallery-bar-meta")!);
        Assert.DoesNotContain("800 × 600", metaAfterStale, StringComparison.Ordinal);
        Assert.Contains(entryB.KindText, metaAfterStale, StringComparison.Ordinal);

        // Now complete B's metadata -> B adopts 400 × 300 cleanly.
        metadataService.Complete(pathB, 400, 300);
        var treeBReady = await BuildUntilAsync(view, tree =>
            FindElementByKey(tree, $"hero-img-slot:{pathB}") is { } s
            && GetAttr(s, "data-pixel-width") == "400");

        Assert.Equal(new GalleryImagePixelSize(400, 300), view.ActiveImagePixelSizeForTests);
        var metaB = CollectText(FindElementByKey(treeBReady, "gallery-bar-meta")!);
        Assert.Equal($"400 × 300 · {entryB.FormattedSize}", metaB);
        var slotB = FindElementByKey(treeBReady, $"hero-img-slot:{pathB}");
        Assert.NotNull(slotB);
        Assert.Contains("width:482.67px;height:362px;", slotB!.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FileGalleryView_UnknownDimensions_KeepsKindFallbackAndNoStretch_AndNonImagesUnchanged()
    {
        var corruptImgPath = WriteRawBytes("broken.png", [0xDE, 0xAD, 0xBE, 0xEF]);
        var txtPath = Path.Combine(_tempDir, "notes.txt");
        File.WriteAllText(txtPath, "Plain text note", Encoding.UTF8);
        var cloudImgPath = WriteSyntheticPng("cloud-photo.png", 320, 220);

        var corruptEntry = MakeEntry(corruptImgPath, ".png");
        var txtEntry = MakeEntry(txtPath, ".txt");
        var cloudEntry = MakeEntry(cloudImgPath, ".png", isCloudOnly: true);

        var metadataService = new DeferredMetadataService(autoReturnEmpty: true);
        var view = new FileGalleryView
        {
            Entries = [corruptEntry, txtEntry, cloudEntry],
            SelectedEntry = corruptEntry,
            MetadataService = metadataService
        };
        view.SetStageViewportForTests(960f, 390f);

        _ = view.RenderNodeTree();
        await metadataService.WaitForRequestAsync(corruptImgPath);
        await Task.Delay(60);

        var corruptTree = view.RenderNodeTree();
        Assert.Null(view.ActiveImagePixelSizeForTests);
        Assert.Null(FindElementByKey(corruptTree, $"hero-img-slot:{corruptImgPath}"));

        var corruptMeta = CollectText(FindElementByKey(corruptTree, "gallery-bar-meta")!);
        Assert.Equal($"{corruptEntry.KindText} · {corruptEntry.FormattedSize}", corruptMeta);

        var fallbackImg = FindElementByKey(corruptTree, $"hero-img:{corruptImgPath}");
        Assert.NotNull(fallbackImg);
        Assert.Equal("fallback", GetAttr(fallbackImg!, "data-fit-mode"));
        Assert.Contains("max-width:100%;max-height:100%;object-fit:contain;", fallbackImg!.Style.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("width:100%", (fallbackImg.Style.Text ?? "").Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

        // Non-image entry keeps KindText · FormattedSize and never queries image metadata.
        view.SelectFilmstripEntry(txtEntry);
        var txtTree = await BuildUntilAsync(view, tree =>
            FindElementByKey(tree, $"hero-text:{txtPath}") is { } el
            && GetAttr(el, "data-gallery-preview") == "text");
        var txtMeta = CollectText(FindElementByKey(txtTree, "gallery-bar-meta")!);
        Assert.Equal($"{txtEntry.KindText} · {txtEntry.FormattedSize}", txtMeta);
        Assert.DoesNotContain(txtPath, metadataService.RequestedPaths);

        // Cloud-only image never reads disk or queries metadata service.
        view.SelectFilmstripEntry(cloudEntry);
        var cloudTree = view.RenderNodeTree();
        await Task.Delay(80);
        cloudTree = view.RenderNodeTree();
        Assert.NotNull(FindElementByKey(cloudTree, $"hero-placeholder:{cloudImgPath}"));
        Assert.DoesNotContain(cloudImgPath, metadataService.RequestedPaths);
    }

    private string WriteSyntheticPng(string fileName, int width, int height)
    {
        var path = Path.Combine(_tempDir, fileName);
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        bitmap.Erase(SKColors.CornflowerBlue);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, encoded.ToArray());
        return path;
    }

    private string WriteRawBytes(string fileName, byte[] bytes)
    {
        var path = Path.Combine(_tempDir, fileName);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static FileSystemEntry MakeEntry(string fullPath, string extension, bool isCloudOnly = false)
    {
        var info = File.Exists(fullPath) ? new FileInfo(fullPath) : null;
        return new FileSystemEntry
        {
            FullPath = fullPath,
            Name = Path.GetFileName(fullPath),
            Extension = extension,
            IsDirectory = false,
            IsReadable = true,
            IsWritable = true,
            IsCloudOnly = isCloudOnly,
            Size = info?.Length ?? 0,
            LastModified = info?.LastWriteTimeUtc ?? DateTime.UtcNow,
            IconKey = extension == ".png" ? "file-image" : "file-text"
        };
    }

    private static async Task<Node> BuildUntilAsync(FileGalleryView view, Func<Node, bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        Node latest = view.RenderNodeTree();
        while (!predicate(latest) && Environment.TickCount64 < deadline)
        {
            await Task.Delay(20);
            latest = view.RenderNodeTree();
        }
        return latest;
    }

    private static ElementNode? FindElementByKey(Node root, string key)
        => FindElements(root).FirstOrDefault(el => string.Equals(el.Key?.ToString(), key, StringComparison.Ordinal));

    private static List<ElementNode> FindElements(Node root)
    {
        var results = new List<ElementNode>();
        Walk(root, results);
        return results;
    }

    private static void Walk(Node? node, List<ElementNode> results)
    {
        if (node == null) return;
        if (node is ElementNode el)
        {
            results.Add(el);
            for (var i = 0; i < el.Children.Count; i++)
                Walk(el.Children[i], results);
            return;
        }

        var type = node.GetType();
        var walkedNested = false;
        if (type.GetProperty("Child")?.GetValue(node) is Node child)
        {
            walkedNested = true;
            Walk(child, results);
        }
        if (type.GetProperty("Content")?.GetValue(node) is Node content)
        {
            walkedNested = true;
            Walk(content, results);
        }
        if (type.GetProperty("Children")?.GetValue(node) is IEnumerable<Node> children)
        {
            walkedNested = true;
            foreach (var c in children)
                Walk(c, results);
        }
        if (!walkedNested && type.Name == "AppScrollArea"
            && type.GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic) is { } buildMethod
            && buildMethod.Invoke(node, null) is Node built)
        {
            Walk(built, results);
        }
    }

    private static string CollectText(Node? node)
    {
        var sb = new StringBuilder();
        CollectTextCore(node, sb);
        return sb.ToString();
    }

    private static void CollectTextCore(Node? node, StringBuilder sb)
    {
        if (node == null) return;
        var type = node.GetType();
        if (type.GetProperty("Text")?.GetValue(node) is string text && text.Length > 0)
            sb.Append(text);
        else if (type.GetProperty("Value")?.GetValue(node) is string val && val.Length > 0)
            sb.Append(val);

        if (node is ElementNode el)
        {
            for (var i = 0; i < el.Children.Count; i++)
                CollectTextCore(el.Children[i], sb);
            return;
        }

        if (type.GetProperty("Child")?.GetValue(node) is Node child)
            CollectTextCore(child, sb);
        if (type.GetProperty("Content")?.GetValue(node) is Node content)
            CollectTextCore(content, sb);
    }

    private static string? GetAttr(ElementNode el, string key)
    {
        try
        {
            return el.Attributes[key];
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private sealed class DeferredMetadataService(bool autoReturnEmpty = false) : IMetadataService
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<FileMetadata>> _pending = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _requested = new(StringComparer.Ordinal);
        private readonly ConcurrentQueue<string> _paths = new();

        public IReadOnlyList<string> RequestedPaths => _paths.ToArray();

        public Task<FileMetadata> GetMetadataAsync(string path)
        {
            _paths.Enqueue(path);
            _requested.GetOrAdd(path, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously))
                .TrySetResult(true);

            if (autoReturnEmpty)
            {
                return Task.FromResult(new FileMetadata
                {
                    FullPath = path,
                    Name = Path.GetFileName(path),
                    ImageInfo = null
                });
            }

            var tcs = _pending.GetOrAdd(path, _ => new TaskCompletionSource<FileMetadata>(TaskCreationOptions.RunContinuationsAsynchronously));
            return tcs.Task;
        }

        public async Task WaitForRequestAsync(string path, int timeoutMs = 2000)
        {
            var tcs = _requested.GetOrAdd(path, _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
            using var cts = new CancellationTokenSource(timeoutMs);
            await tcs.Task.WaitAsync(cts.Token);
        }

        public void Complete(string path, int width, int height)
        {
            var tcs = _pending.GetOrAdd(path, _ => new TaskCompletionSource<FileMetadata>(TaskCreationOptions.RunContinuationsAsynchronously));
            tcs.TrySetResult(new FileMetadata
            {
                FullPath = path,
                Name = Path.GetFileName(path),
                ImageInfo = new ImageMetadata
                {
                    PixelWidth = width,
                    PixelHeight = height
                }
            });
        }
    }
}
