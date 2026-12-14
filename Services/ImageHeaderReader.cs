using SkiaSharp;

namespace MacExplorer.Services;

/// <summary>Reads image display aspect ratios from file headers without decoding pixels.</summary>
internal static class ImageHeaderReader
{
    internal static double? TryReadDisplayRatio(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;
        try
        {
            if (!File.Exists(path))
                return null;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096);
            using var codec = SKCodec.Create(stream);
            if (codec == null || codec.EncodedFormat == SKEncodedImageFormat.Dng)
                return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0)
                return null;
            var ratio = codec.EncodedOrigin is >= SKEncodedOrigin.LeftTop and <= SKEncodedOrigin.LeftBottom
                ? (double)info.Height / info.Width
                : (double)info.Width / info.Height;
            return double.IsFinite(ratio) && ratio > 0 ? ratio : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}
