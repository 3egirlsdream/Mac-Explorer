using System;
using System.Threading;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using SkiaSharp;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class WallpaperRenderParityTests
{
    [Fact]
    public void CustomWallpaperCompositionUsesStrength40AndHeightTiling()
    {
        using var source = new SKBitmap(640, 400);
        using (var canvas = new SKCanvas(source))
        {
            canvas.Clear(SKColor.Parse("#80A4B3"));
            using var paint = new SKPaint { Color = SKColor.Parse("#B6D1A2") };
            canvas.DrawRect(new SKRect(40, 40, 600, 360), paint);
        }

        using var artwork = Decode(source);
        using var frame = MainShellView.ComposeWallpaperFrame(artwork,
            new BackgroundThemeOptions { Strength = 40 }, 1240, 760, dark: false, scale: 1, CancellationToken.None);
        var bmp = Assert.IsType<global::AwAUI.Graphics.Bitmap>(frame.Image.NativeBitmap);
        Assert.Equal(1240, bmp.Width);
        Assert.Equal(760, bmp.Height);

        AssertColor(226, 237, 218, bmp, 300, 100);
        AssertColor(204, 219, 225, bmp, 20, 100);
        AssertColor(226, 237, 218, bmp, 300, 80);
        AssertColor(204, 219, 225, bmp, 300, 70);
        AssertColor(226, 237, 218, bmp, 1100, 600);
        AssertColor(204, 219, 225, bmp, 300, 700);
        AssertColor(204, 219, 225, bmp, 1150, 100);

        using var hidpi = MainShellView.ComposeWallpaperFrame(artwork,
            new BackgroundThemeOptions { Strength = 40 }, 1240, 760, dark: false, scale: 2, CancellationToken.None);
        var hidpiBitmap = Assert.IsType<global::AwAUI.Graphics.Bitmap>(hidpi.Image.NativeBitmap);
        Assert.Equal(2048, hidpiBitmap.Width);
        Assert.Equal(1255, hidpiBitmap.Height);
    }

    [Fact]
    public void SolidPhotoTitlePaletteUsesComposedColorAndFifteenPercentWhiteLift()
    {
        using var source = new SKBitmap(2, 1);
        source.Erase(SKColors.Red);
        using var artwork = Decode(source);
        using var frame = MainShellView.ComposeWallpaperFrame(artwork,
            new BackgroundThemeOptions { Strength = 40 }, 200, 100, dark: false, scale: 1, CancellationToken.None);
        var bmp = Assert.IsType<global::AwAUI.Graphics.Bitmap>(frame.Image.NativeBitmap);
        AssertColor(255, 153, 153, bmp, 100, 50);
        foreach (var color in frame.TitleColors)
        {
            Assert.InRange(Math.Abs(color.R - 255), 0, 1);
            Assert.InRange(Math.Abs(color.G - 168), 0, 1);
            Assert.InRange(Math.Abs(color.B - 168), 0, 1);
        }
    }

    [Fact]
    public void TitleBarBackgroundUsesThreeStopCompositionGradientWithoutBlackOverlay()
    {
        var css = MainShellView.FormatTitleBarBackground(
        [
            global::Avalonia.Media.Color.FromRgb(10, 20, 30),
            global::Avalonia.Media.Color.FromRgb(40, 50, 60),
            global::Avalonia.Media.Color.FromRgb(70, 80, 90)
        ]);

        Assert.Equal(
            "background:linear-gradient(90deg, #0A141E 0%, #28323C 50%, #46505A 100%);",
            css);
        Assert.DoesNotContain("rgba(0,0,0", css);
        Assert.Equal("background:var(--titlebar-bg);", MainShellView.FormatTitleBarBackground(null));
    }

    [Fact]
    public void WallpaperReplacementWhileStillActiveInvalidatesTabStrip()
    {
        using var firstBitmap = new global::AwAUI.Graphics.Bitmap(
            new global::AwAUI.PixelSize(8, 8), global::AwAUI.Graphics.PixelFormat.Bgra8888);
        using var secondBitmap = new global::AwAUI.Graphics.Bitmap(
            new global::AwAUI.PixelSize(8, 8), global::AwAUI.Graphics.PixelFormat.Bgra8888);
        var tabs = new[]
        {
            new ChromiumTabItem("settings", "设置", "", IsActive: true, CanClose: true)
        };

        var strip = new ChromiumTabStripSurface
        {
            Tabs = tabs,
            HasWallpaper = true,
            WallpaperRevision = 1,
            WallpaperBitmap = firstBitmap
        };
        var next = new ChromiumTabStripSurface
        {
            Tabs = tabs,
            HasWallpaper = true,
            WallpaperRevision = 2,
            WallpaperBitmap = secondBitmap
        };

        Assert.False(strip.PropsEqualForTest(next));
        var before = strip.PaintSeqForTest;
        strip.AdoptPropsForTest(next);
        Assert.True(strip.PaintSeqForTest > before);
        Assert.Equal(2, strip.WallpaperRevision);
        Assert.Same(secondBitmap, strip.WallpaperBitmap);

        var same = new ChromiumTabStripSurface
        {
            Tabs = tabs,
            HasWallpaper = true,
            WallpaperRevision = 2,
            WallpaperBitmap = secondBitmap
        };
        Assert.True(strip.PropsEqualForTest(same));
        var painted = strip.PaintSeqForTest;
        strip.AdoptPropsForTest(same);
        Assert.Equal(painted, strip.PaintSeqForTest);
    }

    private static BackgroundThemeArtwork Decode(SKBitmap bitmap)
    {
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new InvalidOperationException("PNG encode failed.");
        return BackgroundThemeArtwork.Decode(encoded.ToArray(), CancellationToken.None);
    }

    private static void AssertColor(byte red, byte green, byte blue,
        global::AwAUI.Graphics.Bitmap bitmap, int x, int y)
    {
        var row = bitmap.GetRow(y);
        Assert.InRange(Math.Abs(row[x * 4 + 2] - red), 0, 1);
        Assert.InRange(Math.Abs(row[x * 4 + 1] - green), 0, 1);
        Assert.InRange(Math.Abs(row[x * 4 + 0] - blue), 0, 1);
    }
}
