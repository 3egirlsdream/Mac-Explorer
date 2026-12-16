using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace MacExplorer.Services.Impl;

internal static class ImageConversionEngine
{
    internal static readonly HashSet<string> StandardImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".heic", ".heif", ".webp", ".tif", ".tiff", ".bmp", ".gif", ".svg", ".ico", ".icns"
    };

    internal static readonly HashSet<string> RawImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".raf", ".orf", ".rw2", ".pef", ".srw", ".rwl"
    };

    internal static bool IsImageExtension(string ext)
        => StandardImageExtensions.Contains(ext) || RawImageExtensions.Contains(ext);

    internal static bool IsRawExtension(string ext)
        => RawImageExtensions.Contains(ext);

    internal static bool IsImageTargetFormat(FileConversionFormat format)
        => format is FileConversionFormat.Png or FileConversionFormat.Jpg or FileConversionFormat.Webp
            or FileConversionFormat.Heic or FileConversionFormat.Tiff or FileConversionFormat.Ico or FileConversionFormat.Icns;

    internal static ConversionImageSize ComputeTargetSize(
        ConversionImageSize original,
        ConversionImageSize? explicitSize,
        ConversionOptions? options)
    {
        if (explicitSize != null)
        {
            explicitSize.Validate();
            return explicitSize;
        }
        var mode = options?.ResizeMode?.ToLowerInvariant() ?? "original";
        ConversionImageSize computed;
        if (mode == "scale" && options?.ScalePercent is int percent)
        {
            var factor = Math.Clamp(percent, 10, 200) / 100.0;
            computed = new(Math.Max(1, (int)Math.Round(original.Width * factor)),
                Math.Max(1, (int)Math.Round(original.Height * factor)));
        }
        else if (mode == "max-edge" && options?.MaxEdge is int maxEdge)
        {
            var limit = Math.Clamp(maxEdge, 64, 8192);
            var longest = Math.Max(original.Width, original.Height);
            if (longest <= limit) computed = original;
            else
            {
                var factor = (double)limit / longest;
                computed = new(Math.Max(1, (int)Math.Round(original.Width * factor)),
                    Math.Max(1, (int)Math.Round(original.Height * factor)));
            }
        }
        else
        {
            var clamp = Math.Min(1.0, Math.Min(8192.0 / Math.Max(original.Width, original.Height),
                Math.Sqrt(32_000_000.0 / ((double)original.Width * original.Height))));
            computed = clamp < 1.0
                ? new(Math.Max(1, (int)Math.Floor(original.Width * clamp)), Math.Max(1, (int)Math.Floor(original.Height * clamp)))
                : original;
        }
        computed.Validate();
        return computed;
    }

    internal static async Task ConvertAsync(
        FileConversionService service,
        FileConversionRequest request,
        string work,
        string temporaryOutput,
        List<string> warnings,
        CancellationToken token)
    {
        var sourcePath = request.SourcePath;
        var sourceExt = Path.GetExtension(sourcePath).ToLowerInvariant();
        var options = request.Options;
        var quality = Math.Clamp(options?.Quality ?? (request.Format is FileConversionFormat.Webp or FileConversionFormat.Heic ? 85 : 90), 10, 100);
        var strip = options?.StripMetadata == true;

        // Decode RAW via native ImageIO first; if unsupported camera RAW, fall back to bundled libraw.dylib.
        string effectiveInput = sourcePath;
        string effectiveExt = sourceExt;
        ConversionImageSize originalSize;
        if (sourceExt == ".svg")
        {
            originalSize = await Task.Run(() => FileConversionService.ReadSvg(sourcePath).Size, token);
        }
        else
        {
            try
            {
                originalSize = await service.GetImageSizeAsync(sourcePath, token);
            }
            catch when (IsRawExtension(sourceExt))
            {
                var decodedPng = Path.Combine(work, "raw-decoded.png");
                var rawSize = await Task.Run(() => DecodeRawToPng(sourcePath, decodedPng, token), token)
                    ?? throw new InvalidDataException(ConversionLocalization.Get("无法解码相机 RAW 图像。"));
                effectiveInput = decodedPng;
                effectiveExt = ".png";
                originalSize = rawSize;
            }
        }

        if (request.Format is FileConversionFormat.Ico or FileConversionFormat.Icns)
        {
            var rasterPng = Path.Combine(work, "icon-source.png");
            await RasterizeToPngAsync(service, effectiveInput, effectiveExt, rasterPng,
                new ConversionImageSize(Math.Min(1024, Math.Max(256, originalSize.Width)), Math.Min(1024, Math.Max(256, originalSize.Height))),
                warnings, token);
            await Task.Run(() =>
            {
                if (request.Format == FileConversionFormat.Ico)
                    WriteIco(rasterPng, temporaryOutput);
                else
                    WriteIcns(rasterPng, temporaryOutput);
            }, token);
            return;
        }

        var targetSize = ComputeTargetSize(originalSize, request.ImageSize, options);

        if (request.Format == FileConversionFormat.Webp)
        {
            var stagingPng = Path.Combine(work, "webp-stage.png");
            await RasterizeToPngAsync(service, effectiveInput, effectiveExt, stagingPng, targetSize, warnings, token);
            await Task.Run(() => EncodeWebp(stagingPng, temporaryOutput, quality), token);
            return;
        }

        if (effectiveExt == ".svg")
        {
            if (request.Format is FileConversionFormat.Png or FileConversionFormat.Jpg)
            {
                await Task.Run(() => FileConversionService.RenderSvg(
                    effectiveInput, temporaryOutput, targetSize, request.Format == FileConversionFormat.Jpg, quality), token);
            }
            else
            {
                var stagingPng = Path.Combine(work, "svg-stage.png");
                await Task.Run(() => FileConversionService.RenderSvg(effectiveInput, stagingPng, targetSize, false, 100), token);
                await RunNativeImageConvertAsync(service, stagingPng, temporaryOutput, targetSize, quality, strip, ".png", warnings, token);
            }
            return;
        }

        try
        {
            await RunNativeImageConvertAsync(service, effectiveInput, temporaryOutput, targetSize, quality, strip, effectiveExt, warnings, token);
        }
        catch when (IsRawExtension(effectiveExt))
        {
            var decodedPng = Path.Combine(work, "raw-fallback.png");
            var rawSize = await Task.Run(() => DecodeRawToPng(sourcePath, decodedPng, token), token)
                ?? throw new InvalidDataException(ConversionLocalization.Get("无法解码相机 RAW 图像。"));
            var fallbackSize = ComputeTargetSize(rawSize, request.ImageSize, options);
            await RunNativeImageConvertAsync(service, decodedPng, temporaryOutput, fallbackSize, quality, strip, ".png", warnings, token);
        }
    }

    internal static async Task<string> EnsurePdfCompatibleImageAsync(
        FileConversionService service,
        string sourcePath,
        string work,
        int index,
        List<string> warnings,
        CancellationToken token)
    {
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (ext == ".svg")
        {
            var size = await Task.Run(() => FileConversionService.ReadSvg(sourcePath).Size, token);
            var outPng = Path.Combine(work, $"pdf-img-{index}.png");
            await Task.Run(() => FileConversionService.RenderSvg(sourcePath, outPng, ComputeTargetSize(size, null, null), false, 100), token);
            return outPng;
        }
        if (IsRawExtension(ext))
        {
            try
            {
                _ = await service.GetImageSizeAsync(sourcePath, token);
                return sourcePath;
            }
            catch
            {
                var outPng = Path.Combine(work, $"pdf-raw-{index}.png");
                _ = await Task.Run(() => DecodeRawToPng(sourcePath, outPng, token), token)
                    ?? throw new InvalidDataException(ConversionLocalization.Get("无法解码相机 RAW 图像。"));
                return outPng;
            }
        }
        return sourcePath;
    }

    private static async Task RasterizeToPngAsync(
        FileConversionService service,
        string input,
        string inputExt,
        string pngOutput,
        ConversionImageSize size,
        List<string> warnings,
        CancellationToken token)
    {
        if (inputExt == ".svg")
        {
            await Task.Run(() => FileConversionService.RenderSvg(input, pngOutput, size, false, 100), token);
            return;
        }
        await RunNativeImageConvertAsync(service, input, pngOutput, size, 100, true, inputExt, warnings, token);
    }

    private static async Task RunNativeImageConvertAsync(
        FileConversionService service,
        string input,
        string output,
        ConversionImageSize size,
        int quality,
        bool stripMetadata,
        string sourceExt,
        List<string> warnings,
        CancellationToken token)
    {
        var qualityArg = (Math.Clamp(quality, 10, 100) / 100.0).ToString("0.###", CultureInfo.InvariantCulture);
        var metadataArg = stripMetadata ? "strip" : "keep";
        var helperOutput = await service.RunHelperAsync(
            ["image", input, output, size.Width.ToString(CultureInfo.InvariantCulture),
             size.Height.ToString(CultureInfo.InvariantCulture), qualityArg, metadataArg],
            token);
        if (sourceExt == ".webp" && helperOutput.Trim() == "webp-first-frame")
            warnings.Add(ConversionLocalization.Get("WebP 动画仅导出第一帧，本次转换不保留动画。"));
    }

    private static void EncodeWebp(string sourcePng, string webpOutput, int quality)
    {
        using var bitmap = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidDataException(ConversionLocalization.Get("无法读取图像文件。"));
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Webp, Math.Clamp(quality, 10, 100))
            ?? throw new IOException(ConversionLocalization.Get("无法编码 WebP 图像。"));
        using var file = File.Create(webpOutput);
        data.SaveTo(file);
    }

    private static byte[] RenderSquarePngFrame(SKBitmap source, int size)
    {
        using var surface = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul))
            ?? throw new IOException(ConversionLocalization.Get("无法创建图像。"));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        var scale = Math.Min((float)size / Math.Max(1, source.Width), (float)size / Math.Max(1, source.Height));
        var drawW = source.Width * scale;
        var drawH = source.Height * scale;
        var dest = new SKRect((size - drawW) / 2f, (size - drawH) / 2f, (size + drawW) / 2f, (size + drawH) / 2f);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, dest, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var snapshot = surface.Snapshot();
        using var encoded = snapshot.Encode(SKEncodedImageFormat.Png, 100)
            ?? throw new IOException(ConversionLocalization.Get("无法创建图像。"));
        return encoded.ToArray();
    }

    internal static void WriteIco(string sourcePng, string icoOutput)
    {
        using var bitmap = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidDataException(ConversionLocalization.Get("无法读取图像文件。"));
        int[] sizes = [16, 32, 48, 64, 128, 256];
        var frames = sizes.Select(s => (Size: s, Bytes: RenderSquarePngFrame(bitmap, s))).ToArray();

        using var stream = File.Create(icoOutput);
        using var writer = new BinaryWriter(stream);
        writer.Write((ushort)0); // reserved
        writer.Write((ushort)1); // type = ICO
        writer.Write((ushort)frames.Length);

        var offset = 6 + frames.Length * 16;
        foreach (var (size, bytes) in frames)
        {
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)(size >= 256 ? 0 : size));
            writer.Write((byte)0); // palette
            writer.Write((byte)0); // reserved
            writer.Write((ushort)1); // planes
            writer.Write((ushort)32); // bpp
            writer.Write((uint)bytes.Length);
            writer.Write((uint)offset);
            offset += bytes.Length;
        }
        foreach (var (_, bytes) in frames)
            writer.Write(bytes);
    }

    internal static void WriteIcns(string sourcePng, string icnsOutput)
    {
        using var bitmap = SKBitmap.Decode(sourcePng)
            ?? throw new InvalidDataException(ConversionLocalization.Get("无法读取图像文件。"));
        (string Tag, int Size)[] slots =
        [
            ("icp4", 16), ("icp5", 32), ("icp6", 64),
            ("ic07", 128), ("ic08", 256), ("ic09", 512), ("ic10", 1024)
        ];
        var chunks = slots.Select(slot => (slot.Tag, Bytes: RenderSquarePngFrame(bitmap, slot.Size))).ToArray();
        var totalLength = 8 + chunks.Sum(c => 8 + c.Bytes.Length);

        using var stream = File.Create(icnsOutput);
        Span<byte> header = stackalloc byte[8];
        header[0] = (byte)'i'; header[1] = (byte)'c'; header[2] = (byte)'n'; header[3] = (byte)'s';
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)totalLength);
        stream.Write(header);

        Span<byte> chunkHeader = stackalloc byte[8];
        foreach (var (tag, bytes) in chunks)
        {
            for (var i = 0; i < 4; i++) chunkHeader[i] = (byte)tag[i];
            BinaryPrimitives.WriteUInt32BigEndian(chunkHeader[4..], (uint)(8 + bytes.Length));
            stream.Write(chunkHeader);
            stream.Write(bytes);
        }
    }

    private const string LibRawLibrary = "libraw.dylib";

    private static ConversionImageSize? DecodeRawToPng(string rawPath, string pngOutput, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        IntPtr context = IntPtr.Zero;
        IntPtr image = IntPtr.Zero;
        try
        {
            context = RawInit(0);
            if (context == IntPtr.Zero) return null;
            if (RawOpenFile(context, rawPath) != 0) return null;
            if (RawUnpack(context) != 0) return null;
            RawSetOutputColor(context, 1);
            RawSetOutputBits(context, 8);
            if (RawProcess(context) != 0) return null;
            image = RawMakeMemImage(context, out var error);
            if (image == IntPtr.Zero || error != 0) return null;

            var type = Marshal.ReadInt32(image);
            var height = (ushort)Marshal.ReadInt16(image, 4);
            var width = (ushort)Marshal.ReadInt16(image, 6);
            var colors = (ushort)Marshal.ReadInt16(image, 8);
            var bits = (ushort)Marshal.ReadInt16(image, 10);
            var length = (uint)Marshal.ReadInt32(image, 12);
            if (type != 2 || (colors != 1 && colors != 3) || bits != 8 || width == 0 || height == 0 || (long)width * height * colors != length)
                return null;

            var scale = Math.Min(1.0, Math.Min(8192.0 / Math.Max(width, height), Math.Sqrt(32_000_000.0 / ((double)width * height))));
            var outW = Math.Max(1, (int)Math.Floor(width * scale));
            var outH = Math.Max(1, (int)Math.Floor(height * scale));
            using var bitmap = new SKBitmap(new SKImageInfo(outW, outH, SKColorType.Rgba8888, SKAlphaType.Opaque));
            var dst = bitmap.GetPixels();
            if (dst == IntPtr.Zero) return null;
            unsafe
            {
                var rgb = (byte*)image + 16;
                var rgba = (byte*)dst;
                for (var y = 0; y < outH; y++)
                {
                    token.ThrowIfCancellationRequested();
                    var sy = Math.Clamp((int)((y + 0.5) * height / outH), 0, height - 1);
                    var row = rgba + y * bitmap.RowBytes;
                    for (var x = 0; x < outW; x++)
                    {
                        var sx = Math.Clamp((int)((x + 0.5) * width / outW), 0, width - 1);
                        var srcIdx = ((long)sy * width + sx) * colors;
                        var px = row + x * 4;
                        px[0] = rgb[srcIdx];
                        px[1] = rgb[srcIdx + (colors == 3 ? 1 : 0)];
                        px[2] = rgb[srcIdx + (colors == 3 ? 2 : 0)];
                        px[3] = 255;
                    }
                }
            }
            using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded == null) return null;
            using var file = File.Create(pngOutput);
            encoded.SaveTo(file);
            return new ConversionImageSize(outW, outH);
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        catch (BadImageFormatException) { return null; }
        finally
        {
            if (image != IntPtr.Zero) RawClearMem(image);
            if (context != IntPtr.Zero) RawClose(context);
        }
    }

    [DllImport(LibRawLibrary, EntryPoint = "libraw_init")]
    private static extern IntPtr RawInit(uint flags);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_open_file", CharSet = CharSet.Ansi)]
    private static extern int RawOpenFile(IntPtr data, string fileName);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_unpack")]
    private static extern int RawUnpack(IntPtr data);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_set_output_color")]
    private static extern void RawSetOutputColor(IntPtr data, int value);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_set_output_bps")]
    private static extern void RawSetOutputBits(IntPtr data, int value);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_dcraw_process")]
    private static extern int RawProcess(IntPtr data);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_dcraw_make_mem_image")]
    private static extern IntPtr RawMakeMemImage(IntPtr data, out int errc);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_dcraw_clear_mem")]
    private static extern void RawClearMem(IntPtr image);
    [DllImport(LibRawLibrary, EntryPoint = "libraw_close")]
    private static extern void RawClose(IntPtr data);
}
