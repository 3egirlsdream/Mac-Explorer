using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;
using Svg.Skia;

namespace MacExplorer.Services.Impl;

/// <summary>Immutable source shared by render jobs; replacement releases it after the last job finishes.</summary>
internal sealed class BackgroundThemeArtwork(SKBitmap? texture, Bitmap preview, byte[] png, Bitmap? darkPreview = null, bool isPreviewOnly = false) : IDisposable
{
    private int _references = 1;
    public SKBitmap? Texture { get; } = texture;
    public bool IsPreviewOnly { get; } = isPreviewOnly;
    private Bitmap? _preview = preview;
    public Bitmap? Preview => _preview;
    private Bitmap? _darkPreview = darkPreview;
    public Bitmap? DarkPreview => _darkPreview ?? _preview;
    public bool HasDistinctDarkPreview => _darkPreview != null;
    public byte[] Png { get; private set; } = png;
    public void ReleaseEncoded() => Png = [];
    public BackgroundThemeArtwork Retain() { Interlocked.Increment(ref _references); return this; }

    /// <summary>Moves UI-thread preview bitmaps into a preview-only instance so the full texture can be disposed independently.</summary>
    public BackgroundThemeArtwork? DetachPreviewOnly()
    {
        var preview = _preview;
        if (preview == null) return null;
        var darkPreview = _darkPreview;
        _preview = null;
        _darkPreview = null;
        return new BackgroundThemeArtwork(null, preview, [], darkPreview, isPreviewOnly: true);
    }

    internal static BackgroundThemeArtwork LoadFile(string path, bool previewOnly, CancellationToken token)
    {
        if (previewOnly)
            return new(null, BoundedImageDecoder.DecodeBitmapFromFile(path, 512, token)
                ?? throw new InvalidDataException(), [], isPreviewOnly: true);
        var decoded = BoundedImageDecoder.DecodeSkiaFromFile(path, 2048, token) ?? throw new InvalidDataException();
        try { return new(decoded, CreateThumbnail(decoded), []); }
        catch { decoded.Dispose(); throw; }
    }

    internal static BackgroundThemeArtwork Import(Stream source, string path, CancellationToken token)
    {
        var decoded = BoundedImageDecoder.DecodeSeekableStream(source, 2048, token) ?? throw new InvalidDataException();
        try
        {
            using var encoded = decoded.Encode(SKEncodedImageFormat.Png, 90) ?? throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            using (var output = File.Create(path)) encoded.SaveTo(output);
            return new(decoded, CreateThumbnail(decoded), []);
        }
        catch { decoded.Dispose(); throw; }
    }

    public static BackgroundThemeArtwork Decode(byte[] bytes, CancellationToken token)
    {
        var decoded = BoundedImageDecoder.DecodeSkia(bytes, 2048, token) ?? throw new InvalidDataException();
        try
        {
            using var encoded = decoded.Encode(SKEncodedImageFormat.Png, 90);
            return new(decoded, CreateThumbnail(decoded), encoded.ToArray());
        }
        catch { decoded.Dispose(); throw; }
    }

    public static BackgroundThemeArtwork DecodePreviewOnly(byte[] bytes, CancellationToken token)
    {
        using var decoded = BoundedImageDecoder.DecodeSkia(bytes, 512, token) ?? throw new InvalidDataException();
        return new(null, ToBitmap(decoded), [], isPreviewOnly: true);
    }

    public static SKBitmap DecodePresetPreview(string asset, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stream = AssetLoader.Open(new Uri("avares://MacExplorer/Assets/BackgroundThemes/Previews/" + Path.ChangeExtension(asset, ".png")));
        return SKBitmap.Decode(stream) ?? throw new InvalidDataException();
    }

    public static SKBitmap DecodePresetTexture(string asset, CancellationToken token, int maxWidth = 4096, int maxHeight = 1280)
    {
        using var stream = AssetLoader.Open(new Uri("avares://MacExplorer/Assets/BackgroundThemes/" + asset));
        if (!asset.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
        {
            using var data = new MemoryStream();
            stream.CopyTo(data);
            return BoundedImageDecoder.DecodeSkia(data.ToArray(), 2048, token) ?? throw new InvalidDataException();
        }
        // Only packaged SVGs use this path; imported files retain bounded raster decoding.
        using var svg = new SKSvg();
        svg.Load(stream);
        if (svg.Picture is not { } picture || picture.CullRect.Width <= 0 || picture.CullRect.Height <= 0)
            throw new InvalidDataException();
        // Wide vectors need enough vertical pixels for height-based scaling.
        // Cap both dimensions: at most 4096 × 1280 (20 MiB), independent of the window.
        var scale = Math.Min(maxWidth / picture.CullRect.Width, maxHeight / picture.CullRect.Height);
        var bitmap = new SKBitmap(new SKImageInfo((int)Math.Ceiling(picture.CullRect.Width * scale),
            (int)Math.Ceiling(picture.CullRect.Height * scale), SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(scale);
        canvas.Translate(-picture.CullRect.Left, -picture.CullRect.Top);
        canvas.DrawPicture(picture);
        return bitmap;
    }

    public static Bitmap ToBitmap(SKBitmap bitmap) => new(
        bitmap.ColorType == SKColorType.Rgba8888 ? PixelFormat.Rgba8888 : PixelFormat.Bgra8888, AlphaFormat.Premul,
        bitmap.GetPixels(), new PixelSize(bitmap.Width, bitmap.Height), new Vector(96, 96), bitmap.RowBytes);

    private static Bitmap CreateThumbnail(SKBitmap source)
    {
        var size = BoundedImageDecoder.Fit(source.Width, source.Height, 512);
        using var small = source.Resize(new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, SKAlphaType.Premul), new SKSamplingOptions(SKFilterMode.Linear));
        return ToBitmap(small);
    }

    public void UpdatePreviews(Models.BackgroundThemeOptions options)
    {
        using var light = BackgroundThemeComposition.Render(Texture, options, 360, 240, false, CancellationToken.None);
        using var dark = BackgroundThemeComposition.Render(Texture, options, 360, 240, true, CancellationToken.None);
        var nextLight = ToBitmap(light);
        Bitmap nextDark;
        try { nextDark = ToBitmap(dark); }
        catch { nextLight.Dispose(); throw; }
        var oldLight = _preview; var oldDark = _darkPreview;
        _preview = nextLight; _darkPreview = nextDark;
        oldLight?.Dispose(); oldDark?.Dispose();
    }

    public void Dispose()
    {
        if (Interlocked.Decrement(ref _references) != 0) return;
        _preview?.Dispose(); _darkPreview?.Dispose(); Texture?.Dispose();
    }
}
