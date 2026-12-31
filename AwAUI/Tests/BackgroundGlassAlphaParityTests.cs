using System;
using System.Collections.Generic;
using System.Reflection;
using AwAUI.Desktop;
using AwAUI.Headless;
using AwAUI.Render;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using Xunit;
using HeadlessWindowHandle = AwAUI.Headless.HeadlessWindow;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class BackgroundGlassAlphaParityTests
{
    [Fact]
    public void LegacyBlurRadiusMapping_MatchesAvaloniaSkiaSigma()
    {
        Assert.InRange(AwBackdropGlassSurface.LegacyBlurRadiusToSigma(18f), 5.69f, 5.70f);
        Assert.InRange(AwBackdropGlassSurface.LegacyBlurRadiusToSigma(24f), 7.42f, 7.44f);
        Assert.Equal(0f, AwBackdropGlassSurface.LegacyBlurRadiusToSigma(0f));

        var cachedSigma = AwBackdropGlassSurface.SizeClampedWallpaperSigma(
            dark: false, cacheWidth: 640, cacheHeight: 392,
            logicalWidth: 1240f, logicalHeight: 760f);
        var coverScale = MathF.Max(1240f / 640f, 760f / 392f);
        Assert.InRange(cachedSigma, 2.93f, 2.95f);
        Assert.InRange(cachedSigma * coverScale, 5.69f, 5.70f);

        var darkSigma = AwBackdropGlassSurface.SizeClampedWallpaperSigma(
            dark: true, cacheWidth: 640, cacheHeight: 392,
            logicalWidth: 1240f, logicalHeight: 760f);
        Assert.InRange(darkSigma, 3.83f, 3.84f);
    }

    [Fact]
    public void WallpaperAlphaBase_RestoresOpaqueComposite_AtBackdropWindowEdge()
    {
        using var wallpaper = MakeWallpaper(400, 300);

        var baseline = RenderBackdropScene(wallpaper, withBase: false);
        Assert.InRange(baseline.Bottom.A, 1, 200);
        Assert.Equal(255, baseline.Interior.A);
        Assert.Equal(255, baseline.Outside.A);
        Assert.Equal((204, 219, 225), Rgb(baseline.Interior));
        Assert.Equal((204, 219, 225), Rgb(baseline.Outside));

        var fixedResult = RenderBackdropScene(wallpaper, withBase: true);
        Assert.Equal(255, fixedResult.Bottom.A);
        Assert.InRange(fixedResult.Bottom.R, 214, 218);
        Assert.InRange(fixedResult.Bottom.G, 226, 230);
        Assert.InRange(fixedResult.Bottom.B, 230, 234);
        Assert.Equal((204, 219, 225), Rgb(fixedResult.Interior));
        Assert.Equal(255, fixedResult.Outside.A);
        Assert.Equal((204, 219, 225), Rgb(fixedResult.Outside));
        Assert.Equal((255, 0, 0), Rgb(fixedResult.Opaque));
    }

    private static (int R, int G, int B) Rgb(Rgba pixel) => (pixel.R, pixel.G, pixel.B);

    private static global::AwAUI.Graphics.Bitmap MakeWallpaper(int width, int height)
    {
        var bitmap = new global::AwAUI.Graphics.Bitmap(
            new global::AwAUI.PixelSize(width, height),
            global::AwAUI.Graphics.PixelFormat.Bgra8888);
        for (var y = 0; y < height; y++)
        {
            var row = bitmap.GetRow(y);
            for (var x = 0; x < width; x++)
            {
                var offset = x * 4;
                row[offset] = 225;
                row[offset + 1] = 219;
                row[offset + 2] = 204;
                row[offset + 3] = 255;
            }
        }
        bitmap.Invalidate();
        return bitmap;
    }

    private static Node BuildScene(global::AwAUI.Graphics.Bitmap wallpaper, bool withBase)
    {
        var shell = new global::AwAUI.UI.Div
        {
            Style = "position:relative;width:100%;height:100%;overflow:hidden;" +
                    "border-radius:14px;background:transparent;"
        };
        var root = new global::AwAUI.UI.Div
        {
            Style = "position:relative;z-index:1;width:100%;height:100%;background:transparent;"
        };
        shell.Children.Add(new DrawingSurface
        {
            Style = "position:absolute;inset:0;width:100%;height:100%;pointer-events:none;z-index:0;",
            Draw = ctx => ctx.DrawingContext.DrawImage(
                wallpaper,
                new global::AwAUI.Rect(0f, 0f, ctx.ContentBox.Width, ctx.ContentBox.Height),
                global::AwAUI.Graphics.ImageSampling.Linear,
                1f)
        });
        root.Children.Add(new global::AwAUI.UI.Div
        {
            Style = "position:absolute;left:20px;bottom:0;width:160px;height:100px;" +
                    "background:rgba(255,255,255,0.24);backdrop-filter:blur(5.7px);"
        });
        root.Children.Add(new global::AwAUI.UI.Div
        {
            Style = "position:absolute;left:40px;bottom:0;width:40px;height:30px;" +
                    "background:rgba(255,0,0,1);z-index:5;"
        });
        shell.Children.Add(root);
        if (withBase)
        {
            shell.Children.Add(MainShellView.CreateWallpaperAlphaBase(
                () => wallpaper,
                revision: 1));
        }
        return shell;
    }

    private static SceneResult RenderBackdropScene(
        global::AwAUI.Graphics.Bitmap wallpaper,
        bool withBase)
    {
        var platform = new HeadlessPlatform();
        var bootstrap = AwAppBuilder.Create()
            .UsePlatform(platform)
            .UseSoftwareRenderer()
            .CreateHost(new global::AwAUI.UI.Div());
        var previousApplication = Application.Current;
        Window? window = null;
        UIHost? host = null;
        try
        {
            var lifetime = new DesktopApplicationLifetime(
                platform,
                new SoftwareRenderBackend(),
                bootstrap.Root.TextEngine!);
            var application = new Application();
            var instance = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(Application).GetField("<Lifetime>k__BackingField", instance)!
                .SetValue(application, lifetime);
            application.WindowManager = new DesktopWindowManager(lifetime);
            typeof(Application).GetField("<Styles>k__BackingField", instance)!
                .SetValue(application, new List<global::AwAUI.Css.StyleSheet>());
            typeof(Application).GetField("_platformServices", instance)!
                .SetValue(application, bootstrap.Platform);
            typeof(Application).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, application);

            window = new Window { Content = BuildScene(wallpaper, withBase) };
            window.Show();
            host = window.Host
                ?? throw new InvalidOperationException("Headless window did not create a UIHost.");
            var headless = (HeadlessWindowHandle)host.Window;
            headless.SetClientSize(new global::AwAUI.Size(400f, 300f));
            host.RunFrame();
            var framebuffer = headless.Framebuffer
                ?? throw new InvalidOperationException("Headless framebuffer was not created.");

            return new SceneResult(
                ReadPixel(framebuffer, 100, 299),
                ReadPixel(framebuffer, 100, 150),
                ReadPixel(framebuffer, 5, 150),
                ReadPixel(framebuffer, 60, 290));
        }
        finally
        {
            if (window != null)
            {
                try { window.Close(); } catch { }
            }
            if (host != null)
            {
                try { host.Dispose(); } catch { }
            }
            try { bootstrap.Dispose(); } catch { }
            typeof(Application).GetField("<Current>k__BackingField", BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, previousApplication);
        }
    }

    private static Rgba ReadPixel(global::AwAUI.Graphics.Bitmap bitmap, int x, int y)
    {
        var row = bitmap.GetRow(y);
        var offset = x * 4;
        return new Rgba(row[offset], row[offset + 1], row[offset + 2], row[offset + 3]);
    }

    private readonly record struct Rgba(int R, int G, int B, int A);

    private readonly record struct SceneResult(Rgba Bottom, Rgba Interior, Rgba Outside, Rgba Opaque);
}
