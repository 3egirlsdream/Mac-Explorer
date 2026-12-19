using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using SkiaSharp;

namespace MacExplorer.Controls;

internal static class SidebarAppearance
{
    internal const int BackdropTextureWidth = 130;
    internal const int BackdropTextureHeight = 110;

    private static readonly Color DefaultLightSurfaceColor = Color.Parse("#66FFFFFF");
    private static readonly Color DefaultDarkSurfaceColor = Color.Parse("#CC30302F");
    private static readonly SolidColorBrush DefaultLightRimBrush = new(Color.Parse("#80FFFFFF"));
    private static readonly SolidColorBrush DefaultDarkRimBrush = new(Color.Parse("#1AFFFFFF"));
    private static readonly BoxShadows DefaultPopupGlassShadow = BoxShadows.Parse("0 2 9 0 #24000000");

    public static void Apply(BackdropGlassSurface surface, bool dark)
        => Apply(surface, dark, useLiveBackdropBlur: true);

    public static void Apply(BackdropGlassSurface surface, bool dark, bool useLiveBackdropBlur)
    {
        var variant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        surface.SurfaceColor = TryGetResource(surface, variant, "PopupGlassColor", out Color color)
            ? color
            : (dark ? DefaultDarkSurfaceColor : DefaultLightSurfaceColor);
        var blurRadius = TryGetResource(surface, variant, "PopupGlassBlur", out double blur)
            ? blur
            : (dark ? 24 : 18);
        surface.BlurRadius = useLiveBackdropBlur ? blurRadius : 0;
        surface.BorderBrush = TryGetResource<IBrush>(surface, variant, "PopupGlassRimBrush", out var rim)
            ? rim
            : (dark ? DefaultDarkRimBrush : DefaultLightRimBrush);
        surface.BorderThickness = new Thickness(0.5);
        surface.BoxShadow = TryGetResource(surface, variant, "PopupGlassShadow", out BoxShadows shadow)
            ? shadow
            : DefaultPopupGlassShadow;
    }

    private static bool TryGetResource<T>(Control control, ThemeVariant variant, string key, out T value)
    {
        if (control.TryFindResource(key, variant, out var raw) && raw is T typed)
        {
            value = typed;
            return true;
        }
        value = default!;
        return false;
    }

    public static byte[] CreateBackdrop(bool dark, int width, int height)
    {
        using var bitmap = RenderBackdropBitmap(dark, width, height);
        using var image = SKImage.FromBitmap(bitmap);
        using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
        return encoded.ToArray();
    }

    internal static Bitmap CreateBackdropBitmap(bool dark, int width = BackdropTextureWidth, int height = BackdropTextureHeight)
    {
        using var skBitmap = RenderBackdropBitmap(dark, width, height);
        return new Bitmap(
            skBitmap.ColorType == SKColorType.Rgba8888 ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888,
            AlphaFormat.Premul,
            skBitmap.GetPixels(),
            new PixelSize(skBitmap.Width, skBitmap.Height),
            new Vector(96, 96),
            skBitmap.RowBytes);
    }

    internal static SKBitmap RenderBackdropBitmap(bool dark, int width = BackdropTextureWidth, int height = BackdropTextureHeight)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var raw = new SKBitmap(info);
        using (var canvas = new SKCanvas(raw))
        {
            canvas.Clear(SKColor.Parse(dark ? "#252625" : "#F7F8FA"));
            canvas.Scale(width / 520f, height / 440f);
            if (dark)
                Glow(canvas, new SKPoint(40, 75), 600, "#084B4D48");
            else
            {
                Glow(canvas, new SKPoint(40, 75), 430, "#55C8D5E4");
                Glow(canvas, new SKPoint(520, 450), 390, "#38E8D9C7");
                Glow(canvas, new SKPoint(380, -130), 310, "#20DAD4E7");
            }
        }

        // Pre-blur the static backdrop texture once on CPU so the default sidebar needs no live GPU blur pass.
        var radius = dark ? 24f : 18f;
        var sigmaX = Math.Max(0.5f, radius * 0.5f * (width / 520f));
        var sigmaY = Math.Max(0.5f, radius * 0.5f * (height / 440f));
        var blurred = new SKBitmap(info);
        using (var canvas = new SKCanvas(blurred))
        using (var filter = SKImageFilter.CreateBlur(sigmaX, sigmaY, SKShaderTileMode.Clamp))
        using (var paint = new SKPaint { ImageFilter = filter })
        {
            canvas.DrawBitmap(raw, 0, 0, paint);
        }
        return blurred;
    }

    private static void Glow(SKCanvas canvas, SKPoint center, float radius, string color)
    {
        var tint = SKColor.Parse(color);
        using var shader = SKShader.CreateRadialGradient(center, radius,
            [tint, tint.WithAlpha((byte)(tint.Alpha * 0.45)), tint.WithAlpha(0)],
            [0f, 0.5f, 1f], SKShaderTileMode.Clamp);
        using var paint = new SKPaint { IsAntialias = true, IsDither = true, Shader = shader };
        canvas.DrawRect(new SKRect(0, 0, 520, 440), paint);
    }
}
