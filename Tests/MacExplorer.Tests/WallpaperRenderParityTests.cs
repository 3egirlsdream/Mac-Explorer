using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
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

    [Fact]
    public void PreparedClampedWallpaperAppliesDirectlyWithoutPngRoundtrip()
    {
        var changedCount = 0;
        void OnChanged() => changedCount++;
        AwBackdropGlassSurface.WallpaperChanged += OnChanged;
        try
        {
            using var sk = new SKBitmap(new SKImageInfo(120, 80, SKColorType.Bgra8888, SKAlphaType.Premul));
            sk.Erase(SKColor.Parse("#4A90E2"));

            using var unused = AwBackdropGlassSurface.PrepareClampedWallpaper(sk, dark: false, opacity: 1f, 1200f, 800f);
            Assert.NotNull(unused);

            using var prepared = AwBackdropGlassSurface.PrepareClampedWallpaper(sk, dark: false, opacity: 1f, 1200f, 800f);
            Assert.NotNull(prepared);
            AwBackdropGlassSurface.ApplyPreparedWallpaper(prepared, version: 901);

            var (rawBmp, rawW, rawH, ver) = AwBackdropGlassSurface.GetRawWallpaperBitmap();
            Assert.NotNull(rawBmp);
            Assert.Equal(120, rawW);
            Assert.Equal(80, rawH);
            Assert.Equal(901, ver);
            Assert.Equal(1, changedCount);
        }
        finally
        {
            AwBackdropGlassSurface.WallpaperChanged -= OnChanged;
            AwBackdropGlassSurface.ClearClampedWallpaper();
        }
    }

    [Fact]
    public async Task TrimMemoryKeepsActiveBackgroundWhileConsumerIsRegistered()
    {
        var settings = new InMemorySettings();
        var consumer = new object();
        var settingsView = new object();

        using var source = new SKBitmap(new SKImageInfo(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul));
        source.Erase(SKColor.Parse("#5E81AC"));
        using var encoded = source.Encode(SKEncodedImageFormat.Png, 90);
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mexp-bg-trim-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var fileBg = new BackgroundThemeService(settings, tempDir);
            fileBg.RegisterConsumer(consumer);
            fileBg.RegisterSettingsConsumer(settingsView);
            using (var ms = new System.IO.MemoryStream(encoded.ToArray()))
                await fileBg.ImportAsync(ms, "test.png");

            Assert.True(fileBg.IsActive);
            Assert.True(fileBg.HasFullArtwork);

            // With settings consumer open, idle trim keeps the full texture.
            fileBg.TrimMemory(DateTime.UtcNow.AddMinutes(1));
            Assert.True(fileBg.IsActive);
            Assert.True(fileBg.HasFullArtwork);

            // Once settings closes, idle trim drops only the raw texture and keeps preview active.
            fileBg.UnregisterSettingsConsumer(settingsView);
            fileBg.TrimMemory(DateTime.UtcNow.AddMinutes(1));
            Assert.True(fileBg.IsActive);
            Assert.False(fileBg.HasFullArtwork);

            // Once the last window consumer unmounts, idle trim releases everything.
            fileBg.UnregisterConsumer(consumer);
            fileBg.TrimMemory(DateTime.UtcNow.AddMinutes(1));
            Assert.False(fileBg.IsActive);
        }
        finally
        {
            try { if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    [Fact]
    public async Task StartupWallpaperCacheRoundTripsAndInvalidatesOnDisableOrReset()
    {
        var settings = new InMemorySettings();
        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mexp-bg-cache-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var bg = new BackgroundThemeService(settings, tempDir);
            using var source = new SKBitmap(new SKImageInfo(900, 500, SKColorType.Bgra8888, SKAlphaType.Premul));
            source.Erase(SKColor.Parse("#3B82F6"));
            using var encoded = source.Encode(SKEncodedImageFormat.Png, 90);
            using (var ms = new System.IO.MemoryStream(encoded.ToArray()))
                await bg.ImportAsync(ms, "wall.png");

            bg.SaveStartupCache(source, dark: false, bg.Options);

            // A brand-new service instance (simulating cold startup before InitializeAsync) loads the cache immediately.
            using var cold = new BackgroundThemeService(settings, tempDir);
            using var loaded = cold.TryLoadStartupCacheBitmap(dark: false);
            Assert.NotNull(loaded);
            Assert.InRange(Math.Max(loaded!.Width, loaded.Height), 1, 640);

            // Disabling the theme deletes the cache so stale wallpaper never flashes.
            bg.Update(enabled: false, strength: bg.Options.Strength);
            Assert.Null(bg.TryLoadStartupCacheBitmap(dark: false));
        }
        finally
        {
            try { if (System.IO.Directory.Exists(tempDir)) System.IO.Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    private sealed class InMemorySettings : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public T Get<T>(string key, T defaultValue) => defaultValue;
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? "");
        public Dictionary<string, string> GetAll() => new(_values);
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
