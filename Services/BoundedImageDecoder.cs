using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace MacExplorer.Services;

/// <summary>Checks codec dimensions before allocating pixels. Shared by every raster preview.</summary>
internal static class BoundedImageDecoder
{
    internal const int MaxEncodedBytes = 32 * 1024 * 1024;
    internal const int MaxOutputEdge = 2048;
    internal const long MaxWorkingBytes = 128L * 1024 * 1024;
    // At most two decoders, each with a 128 MiB estimated working-set allowance.
    // This includes decoded pixels, resize/output copies and encoded input; native codecs
    // can have additional internal allocations, so it is not a process memory limit.
    // Acquire before decoding for publication: at most two owned images may wait on
    // compression / disk, and neither occupies a decode slot once pixels are ready.
    private static readonly SemaphoreSlim PngGate = new(2);
    internal readonly record struct DecodeOutcome<T>(T? Image, bool Rejected = false) where T : class;
    private static readonly SemaphoreSlim Gate = new(2);
    private static int _active, _waiting;
    private static long _reserved, _decoded, _rejected;
    internal static ImageDecodeStatistics Statistics => new ImageDecodeStatistics(Volatile.Read(ref _active),
            Volatile.Read(ref _waiting), Interlocked.Read(ref _reserved), Interlocked.Read(ref _decoded),
            Interlocked.Read(ref _rejected));

    public static Bitmap? Decode(byte[] bytes, int maxEdge, CancellationToken token = default)
        => DecodeCore(bytes, bytes.Length, maxEdge, token, CopyBitmap);

    // The caller retains the encoded data until this synchronous decode returns.
    internal static Bitmap? DecodeNative(SKData data, int maxEdge, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var length = data.Size;
        if (length <= 0 || length > MaxEncodedBytes) return null;
        long reservation = 0;
        return DecodeWithGate(token, () =>
        {
            using var codec = SKCodec.Create(data);
            return DecodeFromCodec(codec, length, length, maxEdge, token, out reservation, out _, CopyBitmap);
        }, () => reservation);
    }

    internal static Bitmap CopyBitmap(SKBitmap bitmap)
        => new(PixelFormat.Bgra8888, AlphaFormat.Premul, bitmap.GetPixels(),
            new PixelSize(bitmap.Width, bitmap.Height), new Vector(96, 96), bitmap.RowBytes);

    /// <summary>
    /// Streams a local image source directly from disk via FileStream(64 KB) + SKManagedStream
    /// without renting or allocating a whole-file buffer on the .NET heap or ArrayPool.
    /// Data URIs continue to decode from memory within <see cref="MaxEncodedBytes"/>.
    /// </summary>
    public static Task<Bitmap?> DecodeSourceAsync(string source, int maxEdge, CancellationToken token = default)
        => Task.Run(() => DecodeSource(source, maxEdge, token), token);

    internal static Bitmap? DecodeSource(string source, int maxEdge, CancellationToken token)
        => source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? ReadDataUri(source, token) is { } bytes ? Decode(bytes, maxEdge, token) : null
            : DecodeBitmapFromFile(source, maxEdge, token);

    internal static SKBitmap? DecodeSkiaSource(string source, int maxEdge, CancellationToken token)
        => source.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? ReadDataUri(source, token) is { } bytes ? DecodeSkia(bytes, maxEdge, token) : null
            : DecodeSkiaFromFile(source, maxEdge, token);

    internal static Task<Bitmap?> LoadThumbnailAsync(Func<Task<string?>>? path, Func<Task<byte[]?>>? bytes,
        int pixels, CancellationToken token, string? cacheDirectory = null)
        => LoadThumbnailAsync(path, bytes, pixels, token, DecodeCachedBitmap, Decode, cacheDirectory);

    internal static async Task<T?> LoadThumbnailAsync<T>(Func<Task<string?>>? path, Func<Task<byte[]?>>? bytes,
        int pixels, CancellationToken token, Func<string, int, CancellationToken, DecodeOutcome<T>> fromFile,
        Func<byte[], int, CancellationToken, T?> fromBytes, string? cacheDirectory = null) where T : class, IDisposable
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            token.ThrowIfCancellationRequested();
            string? file = path == null ? "" : await path().ConfigureAwait(false);
            if (file == null) return null;
            T? image;
            if (file.Length == 0)
            {
                var encoded = bytes == null ? null : await bytes().ConfigureAwait(false);
                if (encoded is not { Length: > 0 }) return null;
                image = fromBytes(encoded, pixels, token);
            }
            else
            {
                try
                {
                    var result = fromFile(file, pixels, token);
                    if (result.Rejected) return null;
                    image = result.Image;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A sharing violation is not evidence of corruption. Never delete on I/O errors.
                    if (attempt != 0 || !IsCacheFile(file, cacheDirectory)) return null;
                    await Task.Delay(20, token).ConfigureAwait(false);
                    continue;
                }
                if (image == null && attempt == 0 && IsCacheFile(file, cacheDirectory))
                {
                    token.ThrowIfCancellationRequested();
                    try { File.Delete(file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    continue;
                }
            }
            if (token.IsCancellationRequested)
            {
                image?.Dispose();
                token.ThrowIfCancellationRequested();
            }
            return image;
        }
        return null;
    }

    private static bool IsCacheFile(string file, string? cacheDirectory)
    {
        var name = Path.GetFileName(file);
        if (name.Length != 68 || !name.EndsWith(".png", StringComparison.Ordinal) ||
            name.AsSpan(0, 64).IndexOfAnyExcept("0123456789ABCDEFabcdef") >= 0) return false;
        var directory = cacheDirectory ?? Path.Combine(RuntimePaths.CacheDirectory,
            OperatingSystem.IsWindows() ? "thumbnails" : "thumbnail-cache");
        return Platforms.Abstractions.PlatformPath.PathsEqual(Path.GetDirectoryName(file), directory);
    }

    internal static async Task<Bitmap?> LoadOrGenerateBitmapAsync(
        Func<Action<Bitmap>, Task<string?>> getPath, int pixels, CancellationToken token, string directory)
    {
        Bitmap? generated = null;
        try
        {
            return await LoadThumbnailAsync<Bitmap>(() => getPath(bitmap => generated = bitmap), null,
                pixels, token, (path, edge, ct) =>
                {
                    if (generated == null) return DecodeCachedBitmap(path, edge, ct);
                    var image = generated;
                    generated = null;
                    return new(image);
                }, Decode, directory).ConfigureAwait(false);
        }
        finally { generated?.Dispose(); }
    }

    public static Bitmap? DecodeBitmapFromFile(string filePath, int maxEdge, CancellationToken token = default)
        => DecodeFromFile(filePath, maxEdge, token, CopyBitmap).Image;

    internal static DecodeOutcome<Bitmap> DecodeCachedBitmap(string path, int pixels, CancellationToken token)
        => DecodeFromFile(path, pixels, token, CopyBitmap, cache: true);

    internal static DecodeOutcome<SKBitmap> DecodeCachedSkia(string path, int pixels, CancellationToken token)
        => DecodeFromFile(path, pixels, token, static bitmap => bitmap, cache: true);

    public static SKBitmap? DecodeSkiaFromFile(string filePath, int maxEdge, CancellationToken token = default)
        => DecodeFromFile(filePath, maxEdge, token, static bitmap => bitmap).Image;

    public static bool EncodePngFileToStream(string filePath, int maxEdge, Stream destination,
        CancellationToken token = default, Action<Bitmap>? receiveBitmap = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        PngGate.Wait(token);
        try
        {
            using var bitmap = DecodeSkiaFromFile(filePath, maxEdge, token);
            if (bitmap == null) return false;
            token.ThrowIfCancellationRequested();
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 90);
            if (encoded == null) return false;
            token.ThrowIfCancellationRequested();
            encoded.SaveTo(destination);
            token.ThrowIfCancellationRequested();
            if (receiveBitmap != null)
            {
                var result = CopyBitmap(bitmap);
                try { receiveBitmap(result); }
                catch { result.Dispose(); throw; }
            }
            return true;
        }
        finally { PngGate.Release(); }
    }

    public static byte[]? DecodeFaceCropPngFromFile(
        string filePath, float bx, float by, float bw, float bh, int maxPixelSize = 128, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath)
            || !float.IsFinite(bx) || !float.IsFinite(by) || !float.IsFinite(bw) || !float.IsFinite(bh)
            || bw <= 0 || bh <= 0 || maxPixelSize <= 0 || !CanOpenSource(filePath))
            return null;
        maxPixelSize = Math.Clamp(maxPixelSize, 1, MaxOutputEdge);
        long reservation = 0;
        using var crop = DecodeWithGate(token, () =>
        {
            using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            var length = input.Length;
            if (length <= 0) return null;
            if (length > MaxEncodedBytes) return null;
            using var stream = new SKManagedStream(input, disposeManagedStream: false);
            using var codec = SKCodec.Create(stream);
            if (codec == null || codec.EncodedFormat == SKEncodedImageFormat.Dng) return null;
            var info = codec.Info;
            if (info.Width <= 0 || info.Height <= 0) return null;
            var origin = codec.EncodedOrigin;
            var desiredEdge = (int)Math.Clamp(Math.Ceiling(maxPixelSize / Math.Max(0.05f, Math.Max(bw, bh))), maxPixelSize, MaxOutputEdge);
            var scale = Math.Min(1f, desiredEdge / (float)Math.Max(info.Width, info.Height));
            var sampled = codec.GetScaledDimensions(scale);
            var sampledPixels = (long)Math.Max(0, sampled.Width) * Math.Max(0, sampled.Height);
            const long encodedBufferBytes = 64 * 1024;
            var pixelFactor = origin == SKEncodedOrigin.TopLeft ? 8L : 12L;
            var estimate = sampledPixels > MaxWorkingBytes / pixelFactor ? MaxWorkingBytes + 1
                : sampledPixels * pixelFactor + (long)maxPixelSize * maxPixelSize * 12 + encodedBufferBytes;
            if (sampled.Width <= 0 || sampled.Height <= 0 || estimate > MaxWorkingBytes)
            {
                Interlocked.Increment(ref _rejected);
                MemoryDiagnostics.Record("image.decode_rejected", new ImageDecodeRejection(
                    codec.EncodedFormat.ToString(), info.Width, info.Height, sampled.Width, sampled.Height,
                    (int)Math.Min(length, int.MaxValue), estimate));
                return null;
            }
            reservation = estimate;
            Interlocked.Add(ref _reserved, reservation);
            token.ThrowIfCancellationRequested();
            using var decoded = new SKBitmap(new SKImageInfo(sampled.Width, sampled.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success) return null;
            token.ThrowIfCancellationRequested();
            using var oriented = origin == SKEncodedOrigin.TopLeft ? null : ApplyOrientation(decoded, origin);
            var source = oriented ?? decoded;

            var left = Math.Clamp((int)MathF.Floor(bx * source.Width), 0, source.Width - 1);
            var top = Math.Clamp((int)MathF.Floor(by * source.Height), 0, source.Height - 1);
            var width = Math.Clamp((int)MathF.Ceiling(bw * source.Width), 1, source.Width - left);
            var height = Math.Clamp((int)MathF.Ceiling(bh * source.Height), 1, source.Height - top);
            var outScale = Math.Min(1f, (float)maxPixelSize / Math.Max(width, height));
            var outW = Math.Max(1, (int)MathF.Round(width * outScale));
            var outH = Math.Max(1, (int)MathF.Round(height * outScale));

            using var target = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul));
            using (var canvas = new SKCanvas(target))
            {
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawBitmap(source, new SKRect(left, top, left + width, top + height), new SKRect(0, 0, outW, outH), paint);
            }
            target.SetImmutable();
            Interlocked.Increment(ref _decoded);
            return SKImage.FromBitmap(target);
        }, () => reservation);
        token.ThrowIfCancellationRequested();
        using var data = crop?.Encode(SKEncodedImageFormat.Png, 90);
        return data?.ToArray();
    }

    public static SKBitmap? DecodeSkia(byte[] bytes, int maxEdge, CancellationToken token = default)
        => DecodeCore(bytes, bytes.Length, maxEdge, token, static bitmap => bitmap);

    public static byte[]? DecodePng(byte[] bytes, int maxEdge, CancellationToken token = default)
    {
        using var bitmap = DecodeSkia(bytes, maxEdge, token);
        using var encoded = bitmap?.Encode(SKEncodedImageFormat.Png, 90);
        return encoded?.ToArray();
    }

    public static byte[]? DecodePngFromFile(string filePath, int maxEdge, CancellationToken token = default)
    {
        using var bitmap = DecodeSkiaFromFile(filePath, maxEdge, token);
        using var encoded = bitmap?.Encode(SKEncodedImageFormat.Png, 90);
        return encoded?.ToArray();
    }

    // Reject oversize inputs before waiting for a slot. Check the opened
    // handle again inside the gate because the file can change meanwhile.
    private static bool CanOpenSource(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0) return false;
        return file.Length <= MaxEncodedBytes;
    }

    private static DecodeOutcome<T> DecodeFromFile<T>(string filePath, int maxEdge, CancellationToken token,
        Func<SKBitmap, T?> convert, bool cache = false) where T : class
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(filePath) || (!cache && !CanOpenSource(filePath))) return default;
        long reservation = 0;
        bool rejected = false;
        var result = DecodeWithGate(token, () =>
        {
            // Published files are immutable and replaced via rename. Allow eviction
            // while reading without admitting an in-place writer to this handle.
            using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                cache ? FileShare.Read | FileShare.Delete : FileShare.Read,
                bufferSize: 64 * 1024, FileOptions.SequentialScan);
            var length = input.Length;
            if (length <= 0) return null;
            if (length > MaxEncodedBytes) { rejected = true; return null; }
            using var stream = new SKManagedStream(input, disposeManagedStream: false);
            using var codec = SKCodec.Create(stream);
            return DecodeFromCodec(codec, 64 * 1024, length, maxEdge, token, out reservation, out rejected, convert);
        }, () => reservation);
        return new(result, rejected);
    }

    internal static SKBitmap? DecodeSeekableStream(Stream source, int pixels, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var length = source.Length;
        if (length <= 0 || length > MaxEncodedBytes || source.Position != 0) return null;
        long reservation = 0;
        return DecodeWithGate(token, () =>
        {
            using var stream = new SKManagedStream(source, disposeManagedStream: false);
            using var codec = SKCodec.Create(stream);
            return DecodeFromCodec(codec, 65536, length, pixels, token, out reservation, out _, static b => b);
        }, () => reservation);
    }

    internal static DecodeOutcome<SKBitmap> DecodeNativeSkia(SKData data, int pixels, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var length = data.Size;
        if (length <= 0 || length > MaxEncodedBytes) return new(null, true);
        long reservation = 0;
        bool rejected = false;
        var image = DecodeWithGate(token, () =>
        {
            using var codec = SKCodec.Create(data);
            return DecodeFromCodec(codec, length, length, pixels, token, out reservation, out rejected, static b => b);
        }, () => reservation);
        return new(image, rejected);
    }

    private static byte[]? ReadDataUri(string source, CancellationToken token)
    {
        var comma = source.IndexOf(',');
        if (comma < 0 || source.Length - comma - 1 > MaxEncodedBytes / 3 * 4) return null;
        token.ThrowIfCancellationRequested();
        return Convert.FromBase64String(source[(comma + 1)..]);
    }

    public static async Task<byte[]?> ReadSourceAsync(string source, CancellationToken token = default)
    {
        if (source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return ReadDataUri(source, token);
        if (!File.Exists(source)) return null;
        await using var input = File.OpenRead(source);
        var length = input.Length;
        if (length > MaxEncodedBytes) return null;
        // Read exactly the observed length: a growing file cannot bypass the input bound.
        var bytes = new byte[(int)length];
        await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return bytes;
    }

    internal static SKSizeI Fit(int width, int height, int maxEdge)
    {
        if (width <= 0 || height <= 0) return default;
        var scale = Math.Min(1d, Math.Clamp(maxEdge, 1, MaxOutputEdge) / (double)Math.Max(width, height));
        return new(Math.Max(1, (int)(width * scale)), Math.Max(1, (int)(height * scale)));
    }

    private static unsafe T? DecodeCore<T>(byte[] bytes, int length, int maxEdge, CancellationToken token, Func<SKBitmap, T?> convert) where T : class
    {
        token.ThrowIfCancellationRequested();
        if (length <= 0 || length > bytes.Length) return null;
        if (length > MaxEncodedBytes) return null;
        long reservation = 0;
        return DecodeWithGate(token, () =>
        {
            fixed (byte* ptr = bytes)
            {
                using var data = SKData.Create((IntPtr)ptr, length);
                using var codec = SKCodec.Create(data);
                return DecodeFromCodec(codec, length, length, maxEdge, token, out reservation, out _, convert);
            }
        }, () => reservation);
    }

    private static T? DecodeWithGate<T>(CancellationToken token, Func<T?> work, Func<long> currentReservation) where T : class
    {
        Interlocked.Increment(ref _waiting);
        try { Gate.Wait(token); }
        finally { Interlocked.Decrement(ref _waiting); }
        Interlocked.Increment(ref _active);
        try
        {
            return work();
        }
        finally
        {
            var reserved = currentReservation();
            if (reserved != 0)
                Interlocked.Add(ref _reserved, -reserved);
            Interlocked.Decrement(ref _active);
            Gate.Release();
        }
    }

    private static T? DecodeFromCodec<T>(SKCodec? codec, long encodedBufferBytes, long encodedLength, int maxEdge,
        CancellationToken token, out long reservation, out bool rejected, Func<SKBitmap, T?> convert) where T : class
    {
        reservation = 0;
        rejected = false;
        // DNG's container is not a developed RAW photograph. The native/LibRaw path handles it.
        if (codec == null || codec.EncodedFormat == SKEncodedImageFormat.Dng) return null;
        var info = codec.Info;
        var origin = codec.EncodedOrigin;
        var swaps = SwapsDimensions(origin);
        var orientedWidth = swaps ? info.Height : info.Width;
        var orientedHeight = swaps ? info.Width : info.Height;
        var target = Fit(orientedWidth, orientedHeight, maxEdge);
        if (target.Width == 0) return null;
        var rawTarget = swaps ? new SKSizeI(target.Height, target.Width) : target;
        var scale = Math.Min(1f, Math.Clamp(maxEdge, 1, MaxOutputEdge) / (float)Math.Max(info.Width, info.Height));
        var sampled = codec.GetScaledDimensions(scale);
        // PNG and some other codecs return the original dimensions here. Reject an
        // oversized decode instead of first allocating the original and then resizing.
        var sampledPixels = (long)Math.Max(0, sampled.Width) * Math.Max(0, sampled.Height);
        var estimate = sampledPixels > MaxWorkingBytes / 8 ? MaxWorkingBytes + 1
            : sampledPixels * 8 + (long)target.Width * target.Height * 12 + encodedBufferBytes;
        if (sampled.Width <= 0 || sampled.Height <= 0 || estimate > MaxWorkingBytes)
        {
            rejected = true;
            Interlocked.Increment(ref _rejected);
            MemoryDiagnostics.Record("image.decode_rejected", new ImageDecodeRejection(
                    codec.EncodedFormat.ToString(), info.Width, info.Height, sampled.Width, sampled.Height,
                    (int)Math.Min(encodedLength, int.MaxValue), estimate));
            return null;
        }
        reservation = estimate;
        Interlocked.Add(ref _reserved, reservation);
        token.ThrowIfCancellationRequested();
        SKBitmap? decoded = null;
        SKBitmap? resized = null;
        SKBitmap? oriented = null;
        try
        {
            decoded = new SKBitmap(new SKImageInfo(sampled.Width, sampled.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            var result = codec.GetPixels(decoded.Info, decoded.GetPixels());
            if (result != SKCodecResult.Success) return null;
            token.ThrowIfCancellationRequested();
            if (sampled != rawTarget)
            {
                resized = decoded.Resize(
                    new SKImageInfo(rawTarget.Width, rawTarget.Height, SKColorType.Bgra8888, SKAlphaType.Premul),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
                if (resized == null) return null;
            }
            if (resized != null)
            {
                decoded.Dispose();
                decoded = null;
            }
            var working = resized ?? decoded!;
            if (origin != SKEncodedOrigin.TopLeft)
            {
                oriented = ApplyOrientation(working, origin);
                working = oriented;
            }
            token.ThrowIfCancellationRequested();
            var output = convert(working);
            if (ReferenceEquals(output, working))
            {
                if (ReferenceEquals(working, oriented)) oriented = null;
                else if (ReferenceEquals(working, resized)) resized = null;
                else decoded = null;
            }
            Interlocked.Increment(ref _decoded);
            if (estimate >= 32L * 1024 * 1024)
                MemoryDiagnostics.Record("image.large_decode", new LargeImageDecode(codec.EncodedFormat.ToString(),
                        info.Width, info.Height, target.Width, target.Height, estimate));
            return output;
        }
        finally
        {
            oriented?.Dispose();
            resized?.Dispose();
            decoded?.Dispose();
        }
    }

    private static bool SwapsDimensions(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    private static SKBitmap ApplyOrientation(SKBitmap source, SKEncodedOrigin origin)
    {
        var w = source.Width;
        var h = source.Height;
        var swaps = SwapsDimensions(origin);
        var result = new SKBitmap(new SKImageInfo(swaps ? h : w, swaps ? w : h, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            using var canvas = new SKCanvas(result);
            canvas.Clear(SKColors.Transparent);
            switch (origin)
            {
                case SKEncodedOrigin.TopRight:
                    canvas.Translate(w, 0);
                    canvas.Scale(-1, 1);
                    break;
                case SKEncodedOrigin.BottomRight:
                    canvas.Translate(w, h);
                    canvas.RotateDegrees(180);
                    break;
                case SKEncodedOrigin.BottomLeft:
                    canvas.Translate(0, h);
                    canvas.Scale(1, -1);
                    break;
                case SKEncodedOrigin.LeftTop:
                    canvas.Scale(-1, 1);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightTop:
                    canvas.Translate(h, 0);
                    canvas.RotateDegrees(90);
                    break;
                case SKEncodedOrigin.RightBottom:
                    canvas.Translate(h, w);
                    canvas.Scale(-1, 1);
                    canvas.RotateDegrees(270);
                    break;
                case SKEncodedOrigin.LeftBottom:
                    canvas.Translate(0, w);
                    canvas.RotateDegrees(270);
                    break;
            }
            canvas.DrawBitmap(source, 0, 0);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
