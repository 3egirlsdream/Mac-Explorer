using SkiaSharp;
using MacExplorer.Models;

namespace MacExplorer.Services.Impl;

/// <summary>Builds a folder-sized cover from the first three direct child photos.</summary>
internal sealed class FolderPhotoCoverService(IThumbnailService thumbnails)
{
    private const int PortfolioCardCacheLimit = 32;
    private static readonly SemaphoreSlim CoverGate = new(3);
    private static readonly Lazy<SKImage> FolderArtwork = new(LoadFolderArtwork);
    private readonly object _portfolioCacheSync = new();
    private readonly Dictionary<PortfolioCacheKey, LinkedListNode<CachedPortfolioEntry>> _portfolioCache = [];
    private readonly LinkedList<CachedPortfolioEntry> _portfolioCacheLru = new();

    private readonly record struct PortfolioCacheKey(string FolderPath, int Pixels, long LastWriteTicks);
    private readonly record struct CachedPortfolioCard(byte[] PngBytes, bool FitImage);
    private sealed record CachedPortfolioEntry(PortfolioCacheKey Key, CachedPortfolioCard[] Cards);

    internal void ClearPortfolioCache()
    {
        lock (_portfolioCacheSync)
        {
            _portfolioCache.Clear();
            _portfolioCacheLru.Clear();
        }
    }

    public async Task<ThumbnailResult?> CreateAsync(string folderPath, int pixels, CancellationToken cancellationToken,
        FolderPhotoCoverStyle style = FolderPhotoCoverStyle.Default)
    {
        if (!Path.IsPathFullyQualified(folderPath) || !DirectoryAccess.Current.CanAccess(folderPath)) return null;
        await CoverGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (FolderPhotoCoverStyles.IsPortfolio(style))
                return await CreatePortfolioAsync(folderPath, pixels, style, cancellationToken).ConfigureAwait(false);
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
    private async Task<ThumbnailResult?> CreatePortfolioAsync(string folderPath, int pixels, FolderPhotoCoverStyle style,
        CancellationToken token)
    {
        var cards = await LoadPortfolioCardsAsync(folderPath, pixels, token).ConfigureAwait(false);
        if (cards is not { Count: > 0 }) return null;
        try
        {
            return new ThumbnailResult(Controls.FrostedFolderControl.RenderIconPng(pixels, cards, token,
                theme: FolderPhotoCoverStyles.ToFrostedTheme(style)), folderPath);
        }
        finally { foreach (var card in cards) card.Image?.Dispose(); }
    }

    /// <summary>
    /// Cards prefer up to three photos, then other files' thumbnails with type icons as fallback; an empty folder
    /// yields no cards. Callers that keep the cards for live drawing must not dispose images still being rendered.
    /// </summary>
    internal Task<IReadOnlyList<Controls.FrostedFolderCard>?> LoadPortfolioCardsAsync(string folderPath, int pixels,
        CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(folderPath) || !DirectoryAccess.Current.CanAccess(folderPath))
            return Task.FromResult<IReadOnlyList<Controls.FrostedFolderCard>?>(null);
        return Task.Run(() => LoadPortfolioCardsCoreAsync(folderPath, pixels, token), token);
    }

    private async Task<IReadOnlyList<Controls.FrostedFolderCard>?> LoadPortfolioCardsCoreAsync(string folderPath, int pixels,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        long lastWriteTicks;
        try { lastWriteTicks = Directory.GetLastWriteTimeUtc(folderPath).Ticks; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        var cacheKey = new PortfolioCacheKey(folderPath, pixels, lastWriteTicks);
        if (TryGetCachedPortfolioCards(cacheKey) is { } cachedCards)
            return cachedCards;

        string[] paths;
        bool hasPhotos;
        try
        {
            (paths, hasPhotos) = SelectPortfolioPaths(folderPath, thumbnails.IsImageFile, token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }

        if (paths.Length == 0)
        {
            StoreCachedPortfolioCards(cacheKey, []);
            return [];
        }

        // Start in deterministic filename order so synchronous test stubs preserve request ordering,
        // while real async thumbnail lookups run concurrently for up to three cards.
        var loadTasks = new Task<(Controls.FrostedFolderCard Card, CachedPortfolioCard Cached)?>[paths.Length];
        for (var i = 0; i < paths.Length; i++)
            loadTasks[i] = LoadSinglePortfolioCardAsync(paths[i], pixels, hasPhotos, token);

        (Controls.FrostedFolderCard Card, CachedPortfolioCard Cached)?[] loaded;
        try
        {
            loaded = await Task.WhenAll(loadTasks).ConfigureAwait(false);
        }
        catch
        {
            foreach (var task in loadTasks)
                if (task.IsCompletedSuccessfully) task.Result?.Card.Image?.Dispose();
            throw;
        }

        var cards = new List<Controls.FrostedFolderCard>(loaded.Length);
        var cachedEntries = new List<CachedPortfolioCard>(loaded.Length);
        var cacheable = true;
        foreach (var item in loaded)
        {
            if (item is not var (card, cached)) continue;
            cards.Add(card);
            if (cached.PngBytes.Length > 0) cachedEntries.Add(cached);
            else cacheable = false;
        }
        if (cacheable) StoreCachedPortfolioCards(cacheKey, cachedEntries.ToArray());
        return cards;
    }

    private async Task<(Controls.FrostedFolderCard Card, CachedPortfolioCard Cached)?> LoadSinglePortfolioCardAsync(
        string path, int pixels, bool hasPhotos, CancellationToken token)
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
        if (bitmap != null)
        {
            using (bitmap)
            {
                var image = SKImage.FromBitmap(bitmap);
                using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
                return (new Controls.FrostedFolderCard { Image = image, FitImage = false },
                    new CachedPortfolioCard(encoded?.ToArray() ?? [], false));
            }
        }
        if (hasPhotos) return null;
        var iconPng = RenderFileTypeIconPng(path, pixels);
        var iconImage = iconPng is { Length: > 0 } ? SKImage.FromEncodedData(iconPng) : null;
        if (iconImage == null) return null;
        return (new Controls.FrostedFolderCard { Image = iconImage, FitImage = true },
            new CachedPortfolioCard(iconPng!, true));
    }

    private IReadOnlyList<Controls.FrostedFolderCard>? TryGetCachedPortfolioCards(PortfolioCacheKey key)
    {
        CachedPortfolioCard[]? snapshot = null;
        lock (_portfolioCacheSync)
        {
            if (_portfolioCache.TryGetValue(key, out var node))
            {
                _portfolioCacheLru.Remove(node);
                _portfolioCacheLru.AddFirst(node);
                snapshot = node.Value.Cards;
            }
        }
        if (snapshot == null) return null;
        if (snapshot.Length == 0) return [];
        var cards = new List<Controls.FrostedFolderCard>(snapshot.Length);
        foreach (var item in snapshot)
        {
            var image = SKImage.FromEncodedData(item.PngBytes);
            if (image == null)
            {
                foreach (var created in cards) created.Image?.Dispose();
                return null;
            }
            cards.Add(new Controls.FrostedFolderCard { Image = image, FitImage = item.FitImage });
        }
        return cards;
    }

    private void StoreCachedPortfolioCards(PortfolioCacheKey key, CachedPortfolioCard[] cards)
    {
        lock (_portfolioCacheSync)
        {
            if (_portfolioCache.TryGetValue(key, out var existing))
            {
                _portfolioCacheLru.Remove(existing);
                _portfolioCache.Remove(key);
            }
            var node = _portfolioCacheLru.AddFirst(new CachedPortfolioEntry(key, cards));
            _portfolioCache[key] = node;
            while (_portfolioCache.Count > PortfolioCardCacheLimit && _portfolioCacheLru.Last is { } oldest)
            {
                _portfolioCache.Remove(oldest.Value.Key);
                _portfolioCacheLru.RemoveLast();
            }
        }
    }

    private static byte[] RenderFileTypeIconPng(string path, int pixels)
    {
        var extension = Path.GetExtension(path);
        var iconKey = FileIconResolver.ResolveIconKey(extension, Path.GetFileName(path));
        return SvgIconCache.RenderFileIconPng(iconKey, extension, Math.Clamp(pixels, 32, 256));
    }

    internal static (string[] Paths, bool HasPhotos) SelectPortfolioPaths(string folderPath,
        Func<string, bool> isImageFile, CancellationToken token)
    {
        var photos = new List<string>(3);
        var fallback = new List<string>(3);
        foreach (var path in Directory.EnumerateFiles(folderPath, "*", SearchOption.TopDirectoryOnly))
        {
            token.ThrowIfCancellationRequested();
            if (isImageFile(Path.GetExtension(path)))
            {
                InsertTopThree(photos, path);
                continue;
            }
            if (photos.Count == 0 && !Path.GetFileName(path).StartsWith('.'))
                InsertTopThree(fallback, path);
        }
        return photos.Count > 0 ? (photos.ToArray(), true) : (fallback.ToArray(), false);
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
            InsertTopThree(first, path);
        }
        return first.ToArray();
    }

    private static void InsertTopThree(List<string> top, string path)
    {
        var insert = top.FindIndex(existing => CompareNames(path, existing) < 0);
        if (insert < 0) insert = top.Count;
        if (insert >= 3) return;
        top.Insert(insert, path);
        if (top.Count > 3) top.RemoveAt(3);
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
            FolderPhotoCoverStyle.Portfolio or
            FolderPhotoCoverStyle.PortfolioMacBlue or
            FolderPhotoCoverStyle.PortfolioWindowsYellow => ComposePortfolio(photos, pixels, style, token),
            _ => Compose(photos, pixels)
        };
    }

    private static byte[] ComposePortfolio(IReadOnlyList<SKBitmap> photos, int pixels, FolderPhotoCoverStyle style,
        CancellationToken token)
    {
        var cards = photos.Take(3).Select(photo => new Controls.FrostedFolderCard { Image = SKImage.FromBitmap(photo) }).ToArray();
        try
        {
            return Controls.FrostedFolderControl.RenderIconPng(pixels, cards, token,
                theme: FolderPhotoCoverStyles.ToFrostedTheme(style));
        }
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
