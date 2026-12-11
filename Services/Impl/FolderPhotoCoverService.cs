using SkiaSharp;
using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

/// <summary>Builds a folder-sized cover from the first three direct child photos.</summary>
internal sealed class FolderPhotoCoverService(IThumbnailService thumbnails)
{
    private static readonly SemaphoreSlim CoverGate = new(2);
    private static readonly Lazy<SKImage> FolderArtwork = new(LoadFolderArtwork);

    public async Task<ThumbnailResult?> CreateAsync(string folderPath, int pixels, CancellationToken cancellationToken,
        FolderPhotoCoverStyle style = FolderPhotoCoverStyle.Default)
    {
        if (!Path.IsPathFullyQualified(folderPath) || !DirectoryAccess.Current.CanAccess(folderPath)) return null;
        await CoverGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (style == FolderPhotoCoverStyle.Portfolio)
                return await CreatePortfolioAsync(folderPath, pixels, cancellationToken).ConfigureAwait(false);
            var paths = SelectPhotoPaths(folderPath, thumbnails.IsImageFile, cancellationToken);
            if (paths.Length == 0) return null;

            var photos = new List<SKBitmap>(paths.Length);
            try
            {
                foreach (var path in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var result = await thumbnails.GetThumbnailResultAsync(path, pixels, cancellationToken).ConfigureAwait(false);
                        if (result?.Bytes is not { Length: > 0 } bytes) continue;
                        var bitmap = BoundedImageDecoder.DecodeSkia(bytes, pixels, cancellationToken);
                        if (bitmap != null) photos.Add(bitmap);
                        if (style == FolderPhotoCoverStyle.Frosted && photos.Count == 2) break;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        // A broken photo does not prevent the remaining cards from appearing.
                    }
                }
                if (photos.Count == 0) return null;
                cancellationToken.ThrowIfCancellationRequested();
                return new ThumbnailResult(ComposeStyle(photos, pixels, style, cancellationToken), folderPath);
            }
            finally
            {
                foreach (var photo in photos) photo.Dispose();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally { CoverGate.Release(); }
    }

    /// <summary>Portfolio covers render the shared cards; empty folders return null and keep the plain icon.</summary>
    private async Task<ThumbnailResult?> CreatePortfolioAsync(string folderPath, int pixels, CancellationToken token)
    {
        var cards = await LoadPortfolioCardsAsync(folderPath, pixels, token).ConfigureAwait(false);
        if (cards is not { Count: > 0 }) return null;
        try { return new ThumbnailResult(Controls.FrostedFolderControl.RenderIconPng(pixels, cards, token), folderPath); }
        finally { foreach (var card in cards) card.Image?.Dispose(); }
    }

    /// <summary>
    /// Cards prefer up to three photos, then other files' thumbnails with type icons as fallback; an empty folder
    /// yields no cards. Callers that keep the cards for live drawing must not dispose images still being rendered.
    /// </summary>
    internal async Task<IReadOnlyList<Controls.FrostedFolderCard>?> LoadPortfolioCardsAsync(string folderPath, int pixels,
        CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(folderPath) || !DirectoryAccess.Current.CanAccess(folderPath)) return null;
        string[] paths;
        bool hasPhotos;
        try
        {
            paths = SelectPhotoPaths(folderPath, thumbnails.IsImageFile, token);
            hasPhotos = paths.Length > 0;
            if (!hasPhotos) paths = SelectPreviewPaths(folderPath, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        var cards = new List<Controls.FrostedFolderCard>(paths.Length);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            SKBitmap? bitmap = null;
            try
            {
                var result = await thumbnails.GetThumbnailResultAsync(path, pixels, token).ConfigureAwait(false);
                if (result?.Bytes is { Length: > 0 } bytes) bitmap = BoundedImageDecoder.DecodeSkia(bytes, pixels, token);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Unreadable files fall back to their type icon instead of hiding the card.
            }
            var isTypeIcon = false;
            if (bitmap == null)
            {
                if (hasPhotos) continue;
                bitmap = RenderFileTypeIcon(path, pixels);
                isTypeIcon = true;
            }
            if (bitmap == null) continue;
            using (bitmap)
                cards.Add(new Controls.FrostedFolderCard { Image = SKImage.FromBitmap(bitmap), FitImage = isTypeIcon });
        }
        return cards;
    }

    private static SKBitmap? RenderFileTypeIcon(string path, int pixels)
    {
        var extension = Path.GetExtension(path);
        var iconKey = FileIconResolver.ResolveIconKey(extension, Path.GetFileName(path));
        return SKBitmap.Decode(SvgIconCache.RenderFileIconPng(iconKey, extension, Math.Clamp(pixels, 32, 256)));
    }

    internal static string[] SelectPreviewPaths(string folderPath, CancellationToken token)
        => SelectFirstPaths(folderPath, path => !Path.GetFileName(path).StartsWith('.'), token);

    internal static string[] SelectPhotoPaths(string folderPath, Func<string, bool> isImageFile, CancellationToken token)
        => SelectFirstPaths(folderPath, path => isImageFile(Path.GetExtension(path)), token);

    private static string[] SelectFirstPaths(string folderPath, Func<string, bool> include, CancellationToken token)
    {
        var first = new List<string>(3);
        foreach (var path in Directory.EnumerateFiles(folderPath, "*", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            if (!include(path)) continue;
            var insert = first.FindIndex(existing => CompareNames(path, existing) < 0);
            if (insert < 0) insert = first.Count;
            if (insert >= 3) continue;
            first.Insert(insert, path);
            if (first.Count > 3) first.RemoveAt(3);
        }
        return first.ToArray();
    }

    private static int CompareNames(string left, string right)
    {
        var leftName = Path.GetFileName(left);
        var rightName = Path.GetFileName(right);
        var comparison = StringComparer.OrdinalIgnoreCase.Compare(leftName, rightName);
        return comparison != 0 ? comparison : StringComparer.Ordinal.Compare(leftName, rightName);
    }

    internal static byte[] ComposeStyle(IReadOnlyList<SKBitmap> photos, int pixels, FolderPhotoCoverStyle style,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        pixels = Math.Clamp(pixels, 32, 256);
        return style switch
        {
            FolderPhotoCoverStyle.Frosted => FrostedFolderRenderer.RenderPng(photos[0], photos.Count > 1 ? photos[1] : null, pixels, token: token),
            FolderPhotoCoverStyle.Skeuomorphic => SkeuomorphicFolderRenderer.RenderPng(pixels, photos, token),
            FolderPhotoCoverStyle.Portfolio => ComposePortfolio(photos, pixels, token),
            _ => Compose(photos, pixels)
        };
    }

    private static byte[] ComposePortfolio(IReadOnlyList<SKBitmap> photos, int pixels, CancellationToken token)
    {
        var cards = photos.Take(3).Select(photo => new Controls.FrostedFolderCard { Image = SKImage.FromBitmap(photo) }).ToArray();
        try { return Controls.FrostedFolderControl.RenderIconPng(pixels, cards, token); }
        finally { foreach (var card in cards) card.Image?.Dispose(); }
    }

    private static byte[] Compose(IReadOnlyList<SKBitmap> photos, int pixels)
    {
        pixels = Math.Clamp(pixels, 32, 256);
        using var surface = SKSurface.Create(new SKImageInfo(pixels, pixels, SKColorType.Bgra8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        var bounds = new SKRect(0, 0, pixels, pixels);
        using var imagePaint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        canvas.DrawImage(FolderArtwork.Value, bounds, sampling, imagePaint);

        var scale = pixels / 56f;
        if (photos.Count == 1)
        {
            DrawCard(canvas, photos[0], 28, 29, 23, 35, 0, scale);
        }
        else if (photos.Count == 2)
        {
            DrawCard(canvas, photos[1], 36, 31, 19, 30, 6, scale);
            DrawCard(canvas, photos[0], 22, 29, 21, 35, -5, scale);
        }
        else
        {
            DrawCard(canvas, photos[1], 17, 31, 18, 30, -6, scale);
            DrawCard(canvas, photos[2], 39, 31, 18, 30, 6, scale);
            DrawCard(canvas, photos[0], 28, 29, 20, 35, 0, scale);
        }

        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 90);
        return encoded.ToArray();
    }

    private static void DrawCard(SKCanvas canvas, SKBitmap photo, float centerX, float centerY,
        float width, float height, float angle, float scale)
    {
        canvas.Save();
        canvas.Translate(centerX * scale, centerY * scale);
        canvas.RotateDegrees(angle);
        var frame = new SKRect(-width * scale / 2, -height * scale / 2,
            width * scale / 2, height * scale / 2);
        var radius = 1.6f * scale;
        using (var shadow = new SKPaint { IsAntialias = true, Color = new SKColor(26, 52, 75, 45) })
            canvas.DrawRoundRect(new SKRect(frame.Left, frame.Top + 0.6f * scale, frame.Right, frame.Bottom + 0.6f * scale), radius, radius, shadow);
        using (var border = new SKPaint { IsAntialias = true, Color = new SKColor(255, 255, 255, 220) })
            canvas.DrawRoundRect(frame, radius, radius, border);

        var inset = 0.85f * scale;
        var imageBounds = new SKRect(frame.Left + inset, frame.Top + inset, frame.Right - inset, frame.Bottom - inset);
        canvas.Save();
        canvas.ClipRoundRect(new SKRoundRect(imageBounds, radius - inset));
        var sourceSide = Math.Min(photo.Width, photo.Height * imageBounds.Width / imageBounds.Height);
        var sourceHeight = Math.Min(photo.Height, photo.Width * imageBounds.Height / imageBounds.Width);
        var source = new SKRect((photo.Width - sourceSide) / 2, (photo.Height - sourceHeight) / 2,
            (photo.Width + sourceSide) / 2, (photo.Height + sourceHeight) / 2);
        using (var image = SKImage.FromBitmap(photo))
        using (var paint = new SKPaint { IsAntialias = true })
            canvas.DrawImage(image, source, imageBounds,
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        canvas.Restore();
        canvas.Restore();
    }

    private static SKImage LoadFolderArtwork()
    {
        // Share the ordinary folder's artwork without requiring Avalonia's UI renderer.
        return SKImage.FromEncodedData(SvgIconCache.RenderFolderPng(256));
    }
}
