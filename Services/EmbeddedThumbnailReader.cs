using SkiaSharp;
using SharpCompress.Archives.Zip;

namespace MacExplorer.Services;

internal static class EmbeddedThumbnailReader
{
    private const int MaxEntries = 512;
    private const int MaxPreviewBytes = 8 * 1024 * 1024;

    internal static bool Supports(string extension) => extension is ".kra" or ".krz" or ".ora" or ".emmx";

    internal static Task<Avalonia.Media.Imaging.Bitmap?> ReadBitmapAsync(string path, string extension, int size, CancellationToken ct)
        => Task.Run(() =>
        {
            using var bitmap = ReadSkia(path, extension, size, ct);
            return bitmap == null ? null : BoundedImageDecoder.CopyBitmap(bitmap);
        }, ct);

    internal static unsafe SKBitmap? ReadSkia(string path, string extension, int maxPixelSize, CancellationToken ct)
    {
        string[] previewNames = extension switch
        {
            ".ora" => ["Thumbnails/thumbnail.png", "mergedimage.png"],
            ".emmx" => ["thumbnail.png"],
            _ => ["preview.png", "mergedimage.png"]
        };
        try
        {
            using var file = File.OpenRead(path);
            using var archive = ZipArchive.OpenArchive(file);
            var entries = archive.Entries.Take(MaxEntries);
            foreach (var name in previewNames)
            {
                var entry = entries.FirstOrDefault(candidate =>
                {
                    ct.ThrowIfCancellationRequested();
                    return candidate.Key == name;
                });
                if (entry is not { IsDirectory: false, IsEncrypted: false, Size: > 0 and <= MaxPreviewBytes })
                    continue;

                // Read the known preview entry in memory. Paths inside the container
                // never become file system paths and layers are never decompressed.
                using var stream = entry.OpenEntryStream();
                using var data = SKData.Create((int)entry.Size);
                if (data == null || data.Size != entry.Size || data.Data == IntPtr.Zero) return null;
                var remaining = new Span<byte>((void*)data.Data, (int)entry.Size);
                while (!remaining.IsEmpty)
                {
                    ct.ThrowIfCancellationRequested();
                    var count = stream.Read(remaining[..Math.Min(remaining.Length, 65536)]);
                    if (count == 0) throw new EndOfStreamException();
                    remaining = remaining[count..];
                }
                if (BoundedImageDecoder.DecodeNativeSkia(data, maxPixelSize, ct).Image is { } bitmap)
                    return bitmap;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { /* Invalid containers fall back to their file type icon. */ }
        return null;
    }
}
