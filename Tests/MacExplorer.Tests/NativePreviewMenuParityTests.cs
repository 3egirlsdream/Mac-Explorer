using System;
using System.Collections.Generic;
using System.Linq;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Platform.MacOS;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class NativePreviewMenuParityTests
{
    [Fact]
    public void FileMenuFixture_MatchesOldVisibleCardGeometry190x494()
    {
        var items = BuildStandardFileMenuFixture();

        var quickCount = items.Count(e => e.IsQuickAction && !e.IsSeparator);
        var rowCount = items.Count(e => !e.IsQuickAction && !e.IsSeparator);
        var separatorCount = items.Count(e => e.IsSeparator);
        Assert.Equal(3, quickCount);
        Assert.Equal(12, rowCount);
        Assert.Equal(5, separatorCount);

        var (width, height) = AwContextMenuView.EstimateMenuDimensions(items, isSubmenu: false);

        Assert.Equal(190f, width);
        Assert.Equal(494f, height);
        Assert.Equal(56f, AwContextMenuView.QuickRowHeight);
        Assert.Equal(31f, AwContextMenuView.MenuRowHeight);
        Assert.Equal(190f, AwContextMenuView.ComputeMenuMinWidth(items, isSubmenu: false));
    }

    [Fact]
    public void NativeMenuPosition_OffsetsVisibleCardBy12_AndClampsToScreen()
    {
        var screen = new global::AwAUI.Rect(0f, 25f, 1920f, 1055f);

        var (x, y) = MacNativeContextMenuHost.ComputeContextMenuPosition(
            screen,
            clickX: 372f,
            clickY: 223f,
            contentWidth: 190f,
            contentHeight: 494f);

        Assert.Equal(384f, x);
        Assert.Equal(235f, y);

        var (clampedX, clampedY) = MacNativeContextMenuHost.ComputeContextMenuPosition(
            screen,
            clickX: 1915f,
            clickY: 1070f,
            contentWidth: 190f,
            contentHeight: 494f);

        Assert.Equal(1920f - 190f - 8f, clampedX);
        Assert.Equal(1080f - 494f - 8f, clampedY);
    }

    [Fact]
    public void NativePreviewRectNormalization_MapsAppKitFramesToTopLeftClientCoordinates()
    {
        var nonFlipped = MacWindowChromeBridge.NormalizeNativePreviewClientRect(
            frameX: 100, frameY: 200, frameWidth: 50, frameHeight: 40,
            rootX: 0, rootY: 0, rootWidth: 400, rootHeight: 300, rootFlipped: false);
        Assert.Equal(100f, nonFlipped.X);
        Assert.Equal(60f, nonFlipped.Y);
        Assert.Equal(50f, nonFlipped.Width);
        Assert.Equal(40f, nonFlipped.Height);

        var flipped = MacWindowChromeBridge.NormalizeNativePreviewClientRect(
            frameX: 100, frameY: 200, frameWidth: 50, frameHeight: 40,
            rootX: 0, rootY: 0, rootWidth: 400, rootHeight: 300, rootFlipped: true);
        Assert.Equal(200f, flipped.Y);

        var clipped = MacWindowChromeBridge.NormalizeNativePreviewClientRect(
            frameX: -20, frameY: 280, frameWidth: 50, frameHeight: 40,
            rootX: 0, rootY: 0, rootWidth: 400, rootHeight: 300, rootFlipped: false);
        Assert.Equal(0f, clipped.X);
        Assert.Equal(0f, clipped.Y);
        Assert.Equal(30f, clipped.Width);
        Assert.Equal(20f, clipped.Height);
    }

    [Fact]
    public void VisibleNativePreviewRect_RespectsAncestorAlphaClippingAndFlip()
    {
        var root = Geometry(0, 0, 1200, 800, 1200, 800, flipped: false, hidden: false, alpha: 1.0);

        var wrapper = Geometry(100, 350, 300, 200, 300, 200, flipped: false, hidden: false, alpha: 1.0);
        var preview = Geometry(10, 20, 280, 160, 280, 160, flipped: false, hidden: false, alpha: 1.0);
        Assert.Equal(
            new global::AwAUI.Rect(110f, 270f, 280f, 160f),
            MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([preview, wrapper, root]));

        var flippedWrapper = wrapper with { Flipped = true };
        var flippedPreview = preview with { FrameY = 40 };
        Assert.Equal(
            new global::AwAUI.Rect(110f, 290f, 280f, 160f),
            MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([flippedPreview, flippedWrapper, root]));

        var clippedWrapper = Geometry(100, 650, 200, 100, 200, 100, flipped: false, hidden: false, alpha: 1.0);
        var clippedPreview = Geometry(-50, 20, 300, 60, 300, 60, flipped: false, hidden: false, alpha: 1.0);
        Assert.Equal(
            new global::AwAUI.Rect(100f, 70f, 200f, 60f),
            MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([clippedPreview, clippedWrapper, root]));

        var halfWrapper = wrapper with { Alpha = 0.5 };
        var halfPreview = preview with { Alpha = 0.5 };
        Assert.Equal(
            new global::AwAUI.Rect(110f, 270f, 280f, 160f),
            MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([halfPreview, halfWrapper, root]));

        var faintPreview = preview with { Alpha = 0.2 };
        var faintWrapper = wrapper with { Alpha = 0.04 };
        Assert.Equal(default, MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([faintPreview, faintWrapper, root]));

        var hiddenWrapper = wrapper with { Hidden = true };
        Assert.Equal(default, MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([preview, hiddenWrapper, root]));

        var hiddenPreview = preview with { Hidden = true };
        Assert.Equal(default, MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([hiddenPreview, wrapper, root]));

        var clip = Geometry(100, 350, 300, 200, 300, 200, flipped: false, hidden: false, alpha: 1.0);
        var subWrapper = Geometry(10, 20, 280, 160, 280, 160, flipped: false, hidden: false, alpha: 1.0);
        var deepPreview = Geometry(5, 5, 200, 100, 200, 100, flipped: false, hidden: false, alpha: 1.0);
        Assert.Equal(
            new global::AwAUI.Rect(115f, 325f, 200f, 100f),
            MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([deepPreview, subWrapper, clip, root]));
    }

    [Fact]
    public void HiddenOrOccludedPreview_IsSkipped_SoVisibleContentIsNotSanitized()
    {
        var root = Geometry(0, 0, 1200, 800, 1200, 800, flipped: false, hidden: false, alpha: 1.0);
        var wrapper = Geometry(100, 350, 300, 200, 300, 200, flipped: false, hidden: false, alpha: 1.0);
        var preview = Geometry(10, 20, 280, 160, 280, 160, flipped: false, hidden: true, alpha: 1.0);

        var hiddenRect = MacWindowChromeBridge.ComputeVisibleNativePreviewClientRect([preview, wrapper, root]);
        Assert.Equal(default, hiddenRect);

        var background = new SKColor(18, 52, 86, 255);
        using var snapshot = CreateSnapshot(400, 300, background);
        FillRect(snapshot, 100, 80, 300, 200, new SKColor(192, 44, 103, 255));

        var filled = MacNativeContextMenuHost.SanitizeNativePreviewRegions(
            snapshot,
            400,
            300,
            [],
            isDark: false,
            isThemedBackdrop: false);
        Assert.Equal(0, filled);
        Assert.Equal(new SKColor(192, 44, 103, 255), snapshot.GetPixel(200, 140));
        Assert.Equal(background, snapshot.GetPixel(10, 10));
    }

    [Fact]
    public void SnapshotPixelMapping_HandlesRetinaScale()
    {
        var pixelRect = MacNativeContextMenuHost.MapClientRectToSnapshotPixels(
            new global::AwAUI.Rect(100f, 20f, 50f, 40f),
            clientWidth: 400f,
            clientHeight: 300f,
            snapshotWidth: 800,
            snapshotHeight: 600);

        Assert.Equal(200, pixelRect.Left);
        Assert.Equal(40, pixelRect.Top);
        Assert.Equal(300, pixelRect.Right);
        Assert.Equal(120, pixelRect.Bottom);

        var fractional = MacNativeContextMenuHost.MapClientRectToSnapshotPixels(
            new global::AwAUI.Rect(100f, 20f, 50f, 40f),
            clientWidth: 400f,
            clientHeight: 300f,
            snapshotWidth: 600,
            snapshotHeight: 450);
        Assert.Equal(150, fractional.Left);
        Assert.Equal(30, fractional.Top);
        Assert.Equal(225, fractional.Right);
        Assert.Equal(90, fractional.Bottom);

        var clamped = MacNativeContextMenuHost.MapClientRectToSnapshotPixels(
            new global::AwAUI.Rect(-10f, 290f, 500f, 50f),
            clientWidth: 400f,
            clientHeight: 300f,
            snapshotWidth: 800,
            snapshotHeight: 600);
        Assert.Equal(0, clamped.Left);
        Assert.Equal(580, clamped.Top);
        Assert.Equal(800, clamped.Right);
        Assert.Equal(600, clamped.Bottom);

        Assert.Equal(default, MacNativeContextMenuHost.MapClientRectToSnapshotPixels(
            new global::AwAUI.Rect(10f, 10f, 20f, 20f),
            clientWidth: 0f,
            clientHeight: 300f,
            snapshotWidth: 800,
            snapshotHeight: 600));
    }

    [Fact]
    public void NativePreviewExclusion_RemovesPinkGhostFromMenuBackdrop()
    {
        const int parentWidth = 1240;
        const int parentHeight = 760;
        var parentScreenRect = new global::AwAUI.Rect(0f, 0f, parentWidth, parentHeight);
        var menuRect = new global::AwAUI.Rect(12f, 12f, 190f, 494f);
        var previewRect = new global::AwAUI.Rect(180f, 2f, 500f, 165f);
        var background = new SKColor(18, 52, 86, 255);

        using var snapshot = CreateSnapshot(parentWidth, parentHeight, background);
        FillRect(snapshot, 201, 15, 600, 155, new SKColor(192, 44, 103, 255));

        using (var before = MacNativeContextMenuHost.BuildMenuBackdropSlice(
            snapshot, parentScreenRect, menuRect, isDark: false, out _))
        {
            Assert.NotNull(before);
            Assert.True(MaxPinkDelta(before!) >= 12, "fixture must reproduce marker pink bleed before sanitizing");
        }

        var filled = MacNativeContextMenuHost.SanitizeNativePreviewRegions(
            snapshot,
            parentWidth,
            parentHeight,
            [previewRect],
            isDark: false,
            isThemedBackdrop: false);
        Assert.Equal(1, filled);

        var safePixel = snapshot.GetPixel(240, 60);
        Assert.Equal(243, safePixel.Red);
        Assert.Equal(244, safePixel.Green);
        Assert.Equal(246, safePixel.Blue);
        Assert.Equal(255, safePixel.Alpha);

        var outsidePixel = snapshot.GetPixel(100, 60);
        Assert.Equal(18, outsidePixel.Red);
        Assert.Equal(52, outsidePixel.Green);
        Assert.Equal(86, outsidePixel.Blue);
        Assert.NotEqual(MacNativeContextMenuHost.LightNativePreviewFallback, outsidePixel);

        snapshot.SetImmutable();
        using var after = MacNativeContextMenuHost.BuildMenuBackdropSlice(
            snapshot, parentScreenRect, menuRect, isDark: false, out _);
        Assert.NotNull(after);
        Assert.True(MaxPinkDelta(after!) < 4, $"sanitized slice still has pink bleed R-G={MaxPinkDelta(after!)}");
    }

    [Fact]
    public void MultiplePreviewRects_AreAllSanitized_AndOutsidePixelsUntouched()
    {
        var background = new SKColor(18, 52, 86, 255);
        using var snapshot = CreateSnapshot(500, 300, background);
        FillRect(snapshot, 40, 40, 140, 140, new SKColor(192, 44, 103, 255));
        FillRect(snapshot, 260, 120, 420, 240, new SKColor(192, 44, 103, 255));

        var filled = MacNativeContextMenuHost.SanitizeNativePreviewRegions(
            snapshot,
            500,
            300,
            [
                new global::AwAUI.Rect(40f, 40f, 100f, 100f),
                new global::AwAUI.Rect(260f, 120f, 160f, 120f)
            ],
            isDark: false,
            isThemedBackdrop: false);

        Assert.Equal(2, filled);
        Assert.Equal(MacNativeContextMenuHost.LightNativePreviewFallback, snapshot.GetPixel(80, 80));
        Assert.Equal(MacNativeContextMenuHost.LightNativePreviewFallback, snapshot.GetPixel(320, 180));
        Assert.Equal(background, snapshot.GetPixel(20, 20));
        Assert.Equal(background, snapshot.GetPixel(200, 150));
        Assert.Equal(background, snapshot.GetPixel(480, 280));
    }

    [Fact]
    public void DarkAndThemedBackdrop_UseActualCompositedThemeColor()
    {
        var background = new SKColor(18, 52, 86, 255);
        using (var darkSnapshot = CreateSnapshot(400, 300, background))
        {
            FillRect(darkSnapshot, 100, 80, 300, 200, new SKColor(192, 44, 103, 255));
            var filled = MacNativeContextMenuHost.SanitizeNativePreviewRegions(
                darkSnapshot,
                400,
                300,
                [new global::AwAUI.Rect(100f, 80f, 200f, 120f)],
                isDark: true,
                isThemedBackdrop: false);
            Assert.Equal(1, filled);
            Assert.Equal(MacNativeContextMenuHost.DarkNativePreviewFallback, darkSnapshot.GetPixel(200, 140));
            Assert.Equal(background, darkSnapshot.GetPixel(10, 10));
        }

        var wallpaper = new SKColor(30, 90, 160, 255);
        using (var themedLight = CreateSnapshot(400, 300, wallpaper))
        {
            FillRect(themedLight, 100, 80, 300, 200, new SKColor(192, 44, 103, 255));
            var fill = MacNativeContextMenuHost.ResolveNativePreviewFallbackColor(
                themedLight,
                new SKRectI(100, 80, 300, 200),
                isDark: false,
                isThemedBackdrop: true,
                renderScale: 1f,
                allPreviewPixelRects: [new SKRectI(100, 80, 300, 200)]);
            Assert.Equal(wallpaper, fill);
            Assert.NotEqual(MacNativeContextMenuHost.LightNativePreviewFallback, fill);
        }

        using (var themedDark = CreateSnapshot(400, 300, new SKColor(10, 20, 30, 255)))
        {
            FillRect(themedDark, 100, 80, 300, 200, new SKColor(192, 44, 103, 255));
            var fill = MacNativeContextMenuHost.ResolveNativePreviewFallbackColor(
                themedDark,
                new SKRectI(100, 80, 300, 200),
                isDark: true,
                isThemedBackdrop: true,
                renderScale: 1f,
                allPreviewPixelRects: [new SKRectI(100, 80, 300, 200)]);
            Assert.Equal(new SKColor(10, 20, 30, 255), fill);
            Assert.NotEqual(MacNativeContextMenuHost.DarkNativePreviewFallback, fill);
        }

        using (var rounded = CreateSnapshot(400, 300, wallpaper))
        {
            FillRect(rounded, 100, 80, 300, 200, new SKColor(192, 44, 103, 255));
            foreach (var (x, y) in new[] { (102, 82), (297, 82), (102, 197), (297, 197) })
                rounded.SetPixel(x, y, new SKColor(40, 120, 200, 255));
            var fill = MacNativeContextMenuHost.ResolveNativePreviewFallbackColor(
                rounded,
                new SKRectI(100, 80, 300, 200),
                isDark: false,
                isThemedBackdrop: true,
                renderScale: 1f,
                allPreviewPixelRects: [new SKRectI(100, 80, 300, 200)]);
            Assert.Equal(new SKColor(40, 120, 200, 255), fill);
        }

        using (var square = CreateSnapshot(400, 300, wallpaper))
        {
            FillRect(square, 100, 80, 300, 200, new SKColor(192, 44, 103, 255));
            var fill = MacNativeContextMenuHost.ResolveNativePreviewFallbackColor(
                square,
                new SKRectI(100, 80, 300, 200),
                isDark: false,
                isThemedBackdrop: true,
                renderScale: 1f,
                allPreviewPixelRects: [new SKRectI(100, 80, 300, 200)]);
            Assert.Equal(wallpaper, fill);
        }

        using (var full = CreateSnapshot(100, 100, new SKColor(192, 44, 103, 255)))
        {
            var lightFill = MacNativeContextMenuHost.ResolveNativePreviewFallbackColor(
                full, new SKRectI(0, 0, 100, 100), isDark: false, isThemedBackdrop: true);
            var expectedLight = MacNativeContextMenuHost.CompositeOver(
                MacNativeContextMenuHost.ThemedLightNativePreviewToken,
                MacNativeContextMenuHost.LightNativePreviewFallback);
            Assert.Equal(expectedLight, lightFill);

            var darkFill = MacNativeContextMenuHost.ResolveNativePreviewFallbackColor(
                full, new SKRectI(0, 0, 100, 100), isDark: true, isThemedBackdrop: true);
            var expectedDark = MacNativeContextMenuHost.CompositeOver(
                MacNativeContextMenuHost.ThemedDarkNativePreviewToken,
                MacNativeContextMenuHost.DarkNativePreviewFallback);
            Assert.Equal(expectedDark, darkFill);
            Assert.NotEqual(MacNativeContextMenuHost.DarkNativePreviewFallback, darkFill);
        }
    }

    [Fact]
    public void OpenWithRootAndSubmenuWidths_AdaptToContent_NotHardLimitedTo190()
    {
        var standard = BuildStandardFileMenuFixture();
        Assert.Equal(190f, AwContextMenuView.EstimateMenuDimensions(standard, isSubmenu: false).Width);
        Assert.Equal(190f, AwContextMenuView.ComputeMenuMinWidth(standard, isSubmenu: false));

        var longRoot = new List<ContextMenuEntry>
        {
            new("拷贝", null, () => { }, IsQuickAction: true),
            new("在 Visual Studio Code 中打开", null, () => { }),
            new("打开方式", null, () => { }, SubMenuItems:
            [
                new("Visual Studio Code", null, () => { }, IconBase64: "aWNvbg=="),
                new("Adobe Photoshop 2026", null, () => { }, IconBase64: "aWNvbg==")
            ])
        };
        var (rootWidth, _) = AwContextMenuView.EstimateMenuDimensions(longRoot, isSubmenu: false);
        Assert.True(rootWidth > 190f, $"Open With root must grow with its label, got {rootWidth}");
        Assert.True(AwContextMenuView.ComputeMenuMinWidth(longRoot, isSubmenu: false) > 190f);

        var openWithSubmenu = longRoot[2].SubMenuItems!;
        var (submenuWidth, _) = AwContextMenuView.EstimateMenuDimensions(openWithSubmenu, isSubmenu: true);
        Assert.True(submenuWidth > 190f, $"Open With submenu must grow with app names, got {submenuWidth}");
        Assert.True(submenuWidth <= 320f);
        Assert.NotEqual(190f, submenuWidth);
        Assert.Equal(submenuWidth, AwContextMenuView.ComputeMenuMinWidth(openWithSubmenu, isSubmenu: true));
    }

    private static MacWindowChromeBridge.NativePreviewViewGeometry Geometry(
        double frameX,
        double frameY,
        double frameW,
        double frameH,
        double boundsW,
        double boundsH,
        bool flipped,
        bool hidden,
        double alpha)
        => new(frameX, frameY, frameW, frameH, boundsW, boundsH, flipped, hidden, alpha);

    private static SKBitmap CreateSnapshot(int width, int height, SKColor background)
    {
        var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(background);
        return bitmap;
    }

    private static void FillRect(SKBitmap bitmap, int left, int top, int right, int bottom, SKColor color)
    {
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = color, Style = SKPaintStyle.Fill };
        canvas.DrawRect(new SKRect(left, top, right, bottom), paint);
        canvas.Flush();
    }

    private static List<ContextMenuEntry> BuildStandardFileMenuFixture()
        => [
            new("拷贝", null, () => { }, IsQuickAction: true, Shortcut: "⌘C"),
            new("剪切", null, () => { }, IsQuickAction: true, Shortcut: "⌘X"),
            new("删除", null, () => { }, IsQuickAction: true, Shortcut: "⌘⌫"),
            new("打开", null, () => { }),
            new("打开方式", null, () => { }, SubMenuItems: [new("预览", null, () => { })]),
            ContextMenuEntry.Separator(),
            new("重命名", null, () => { }, Shortcut: "↩"),
            new("移动到", null, () => { }, SubMenuItems: [new("桌面", null, () => { })]),
            new("发送", null, () => { }, SubMenuItems: [new("AirDrop", null, () => { })]),
            ContextMenuEntry.Separator(),
            new("文件转换", null, () => { }, SubMenuItems: [new("PDF", null, () => { })]),
            new("压缩", null, () => { }),
            ContextMenuEntry.Separator(),
            new("复制路径", null, () => { }, Shortcut: "⇧⌘C"),
            ContextMenuEntry.Separator(),
            new("在 Finder 中显示", null, () => { }),
            new("在终端中打开", null, () => { }),
            new("标签", null, () => { }, SubMenuItems: [new("红色", null, () => { })]),
            ContextMenuEntry.Separator(),
            new("查看文件信息", null, () => { }, Shortcut: "⌘I")
        ];

    private static int MaxPinkDelta(global::AwAUI.Graphics.Bitmap bitmap)
    {
        var max = 0;
        for (var y = 0; y < bitmap.Height; y += 2)
        {
            for (var x = 0; x < bitmap.Width; x += 2)
            {
                var pixel = bitmap.GetPixel(x, y);
                max = Math.Max(max, (int)MathF.Round((pixel.R - pixel.G) * 255f));
            }
        }
        return max;
    }
}
