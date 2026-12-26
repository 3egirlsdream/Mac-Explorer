using Avalonia.Media.Imaging;

namespace MacExplorer.Services;

public sealed record ThumbnailResult(byte[] Bytes, string CachePath);

public interface IThumbnailService
{
    Task<ThumbnailResult?> GetThumbnailResultAsync(
        string filePath,
        int maxPixelSize,
        CancellationToken ct = default);
    Task<byte[]?> GetThumbnailAsync(string filePath, int maxPixelSize, CancellationToken ct = default);
    Task<string?> GetThumbnailCachePathAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
        => Task.FromResult<string?>(string.Empty);
    async Task<Bitmap?> GetThumbnailBitmapAsync(string filePath, int maxPixelSize, CancellationToken ct = default)
    {
        var result = await GetThumbnailResultAsync(filePath, maxPixelSize, ct).ConfigureAwait(false);
        if (result == null) return null;
        if (result.Bytes is { Length: > 0 })
            return BoundedImageDecoder.Decode(result.Bytes, maxPixelSize, ct);
        return !string.IsNullOrEmpty(result.CachePath) && File.Exists(result.CachePath)
            ? BoundedImageDecoder.DecodeBitmapFromFile(result.CachePath, maxPixelSize, ct)
            : null;
    }
    Task<byte[]?> GetFaceCropAsync(string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken ct = default);
    bool IsImageFile(string extension);
    void EvictFromCache(string filePath);
}
