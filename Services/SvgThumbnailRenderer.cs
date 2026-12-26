using System.IO.Compression;
using SkiaSharp;

namespace MacExplorer.Services;

internal static class SvgThumbnailRenderer
{
    private const int MaxCompressedSvgBytes = 8 * 1024 * 1024;

    internal static bool Supports(string extension) => extension is ".svg" or ".svgz";

    internal static SKData? RenderFile(string path, bool compressed, int maxPixelSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var input = File.OpenRead(path);
        var limit = compressed ? MaxCompressedSvgBytes : BoundedImageDecoder.MaxEncodedBytes;
        if (input.Length <= 0 || input.Length > limit) return null;
        using var gzip = compressed ? new GZipStream(input, CompressionMode.Decompress) : null;
        using var bounded = new LimitedInput((Stream?)gzip ?? input, limit, ct);
        return Render(bounded, maxPixelSize, ct);
    }

    // Count decompressed bytes independently of the XML character limit.
    private sealed class LimitedInput(Stream source, int limit, CancellationToken token) : Stream
    {
        private int _remaining = limit;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            token.ThrowIfCancellationRequested();
            int read = source.Read(buffer[..Math.Min(buffer.Length, _remaining + 1)]);
            if (read > _remaining) throw new InvalidDataException();
            _remaining -= read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal static byte[]? RenderPng(byte[] source, int maxPixelSize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (source.Length == 0 || source.Length > BoundedImageDecoder.MaxEncodedBytes) return null;
        using var stream = new MemoryStream(source, writable: false);
        using var data = Render(stream, maxPixelSize, ct);
        return data?.ToArray();
    }

    private static SKData? Render(Stream source, int maxPixelSize, CancellationToken ct)
    {
        try
        {
            using var svg = SafeSvgLoader.Load(source);
            ct.ThrowIfCancellationRequested();
            if (svg?.SourceDocument is not { } document || document.Width.Value <= 0 || document.Height.Value <= 0)
                return null;
            if (svg.Picture is not { } picture) return null;
            var bounds = picture.CullRect;
            if (!float.IsFinite(bounds.Width) || !float.IsFinite(bounds.Height)
                || bounds.Width <= 0 || bounds.Height <= 0) return null;

            var edge = Math.Clamp(maxPixelSize, 1, BoundedImageDecoder.MaxOutputEdge);
            var scale = edge / Math.Max(bounds.Width, bounds.Height);
            var width = Math.Clamp((int)Math.Ceiling(bounds.Width * scale), 1, edge);
            var height = Math.Clamp((int)Math.Ceiling(bounds.Height * scale), 1, edge);
            using var surface = SKSurface.Create(new SKImageInfo(width, height));
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.Scale(scale);
            surface.Canvas.Translate(-bounds.Left, -bounds.Top);
            surface.Canvas.DrawPicture(picture);
            ct.ThrowIfCancellationRequested();
            using var snapshot = surface.Snapshot();
            return snapshot.Encode(SKEncodedImageFormat.Png, 100);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }
}
