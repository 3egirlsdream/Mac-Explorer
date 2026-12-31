using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Services;
using MacExplorer.Services.Preview;
using SkiaSharp;

namespace MacExplorer.AwAUI.Services.Preview;

/// <summary>
/// Safe image loader for both WASM preview plugin outputs and built-in SuperPreview formats:
/// - Strictly confines plugin outputs to &lt;workDirectory&gt;/preview/&lt;sessionId&gt;/, rejects data: URIs
///   and symlink/reparse-point segments, reads bounded (&lt;= 32 MiB), deletes temp files, and enforces timeout.
/// - Decodes built-in preview images across RAW (LibRaw), SVG/SVGZ (Svg.Skia), embedded container thumbs
///   (.kra/.krz/.ora/.emmx), standard rasters (BoundedImageDecoder with EXIF orientation), and macOS
///   native fallback (IThumbnailService for HEIC/HEIF/AVIF/PSD/ICNS/TIFF).
/// </summary>
public static class AwPreviewImageLoader
{
    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dng", ".cr2", ".cr3", ".crw", ".nef", ".nrw", ".arw", ".srf", ".sr2",
        ".orf", ".rw2", ".rwl", ".raf", ".pef", ".srw", ".raw", ".3fr", ".erf",
        ".kdc", ".mef", ".mos", ".mrw", ".x3f"
    };

    private static readonly HashSet<string> DirectRasterExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jpe", ".jfif", ".webp", ".gif", ".bmp"
    };

    private static readonly HashSet<string> ExtendedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".avif", ".psd", ".icns", ".ico", ".tif", ".tiff", ".jp2", ".jxl", ".tga", ".exr", ".hdr"
    };

    public static bool IsRawExtension(string extension) => RawExtensions.Contains(extension);

    public static bool IsDirectRasterExtension(string extension) => DirectRasterExtensions.Contains(extension);

    public static bool IsAnyImageExtension(string extension)
        => DirectRasterExtensions.Contains(extension)
           || ExtendedImageExtensions.Contains(extension)
           || RawExtensions.Contains(extension)
           || SvgThumbnailRenderer.Supports(extension)
           || EmbeddedThumbnailReader.Supports(extension);

    public static async Task<Bitmap?> LoadPreviewImageAsync(
        string filePath,
        string extension,
        int maxPixels,
        IThumbnailService? thumbnailService,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return null;

        var ext = string.IsNullOrEmpty(extension) ? Path.GetExtension(filePath).ToLowerInvariant() : extension.ToLowerInvariant();
        var edge = Math.Clamp(maxPixels, 64, BoundedImageDecoder.MaxOutputEdge);

        if (EmbeddedThumbnailReader.Supports(ext))
        {
            return await EmbeddedThumbnailReader.ReadBitmapAsync(filePath, ext, edge, token).ConfigureAwait(false);
        }

        if (SvgThumbnailRenderer.Supports(ext))
        {
            var bmp = await Task.Run(() =>
            {
                try
                {
                    using var data = SvgThumbnailRenderer.RenderFile(filePath, ext == ".svgz", edge, token);
                    return data == null ? null : BoundedImageDecoder.DecodeNative(data, edge, token);
                }
                catch (OperationCanceledException) { throw; }
                catch { return null; }
            }, token).ConfigureAwait(false);
            if (bmp != null) return bmp;
        }

        if (RawExtensions.Contains(ext))
        {
            if (OperatingSystem.IsMacOS())
            {
                var rawBmp = await Task.Run(() =>
                {
                    try
                    {
                        var bytes = LibRawThumbnailDecoder.Decode(filePath, edge, token);
                        return bytes is { Length: > 0 } ? BoundedImageDecoder.Decode(bytes, edge, token) : null;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { return null; }
                }, token).ConfigureAwait(false);
                if (rawBmp != null) return rawBmp;
            }
            if (thumbnailService != null)
            {
                var fallback = await thumbnailService.GetThumbnailBitmapAsync(filePath, edge, token).ConfigureAwait(false);
                if (fallback != null) return fallback;
            }
            return null;
        }

        if (DirectRasterExtensions.Contains(ext))
        {
            try
            {
                var decoded = await Task.Run(() => BoundedImageDecoder.DecodeBitmapFromFile(filePath, edge, token), token)
                    .ConfigureAwait(false);
                if (decoded != null) return decoded;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        if (thumbnailService != null)
        {
            try
            {
                var thumb = await thumbnailService.GetThumbnailBitmapAsync(filePath, edge, token).ConfigureAwait(false);
                if (thumb != null) return thumb;
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        if (!DirectRasterExtensions.Contains(ext))
        {
            try
            {
                return await Task.Run(() => BoundedImageDecoder.DecodeBitmapFromFile(filePath, edge, token), token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch { }
        }

        return null;
    }

    public static byte[] RotatePngBytes(byte[] pngBytes, int degrees)
    {
        var normalized = ((degrees % 360) + 360) % 360;
        if (normalized == 0) return pngBytes;
        using var src = SKBitmap.Decode(pngBytes);
        if (src == null) return pngBytes;
        var swapped = normalized is 90 or 270;
        var w = swapped ? src.Height : src.Width;
        var h = swapped ? src.Width : src.Height;
        using var dst = new SKBitmap(w, h, src.ColorType, src.AlphaType);
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.Transparent);
        canvas.Translate(w / 2f, h / 2f);
        canvas.RotateDegrees(normalized);
        canvas.Translate(-src.Width / 2f, -src.Height / 2f);
        canvas.DrawBitmap(src, 0, 0);
        using var img = SKImage.FromBitmap(dst);
        using var encoded = img.Encode(SKEncodedImageFormat.Png, 100);
        return encoded?.ToArray() ?? pngBytes;
    }

    public static async Task<Bitmap> LoadContainedAsync(
        string workDirectory,
        string sessionId,
        string? returnedVirtualPath,
        int maxPixels,
        CancellationToken token,
        Action<SKData>? cachePage = null)
    {
        var fullPath = ResolveContainedOutputPath(workDirectory, sessionId, returnedVirtualPath);
        EnsureNoReparsePointSegments(
            Path.GetFullPath(Path.Combine(workDirectory, "preview", sessionId)),
            fullPath);

        var data = ReadOutput(fullPath, token);
        return await DecodeAsync(ct =>
        {
            using (data)
            {
                var bitmap = BoundedImageDecoder.DecodeNative(
                    data,
                    Math.Clamp(maxPixels, 64, BoundedImageDecoder.MaxOutputEdge),
                    ct) ?? throw new InvalidDataException("预览输出图片无法解码或超出像素限制。");
                try
                {
                    ct.ThrowIfCancellationRequested();
                    cachePage?.Invoke(data);
                    return bitmap;
                }
                catch
                {
                    bitmap.Dispose();
                    throw;
                }
            }
        }, token).ConfigureAwait(false) ?? throw new InvalidDataException("预览输出图片无法解码。");
    }

    public static Task<Bitmap?> LoadCachedAsync(Func<string?> getPath, int maxPixels, CancellationToken token)
        => DecodeAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            var path = getPath();
            if (path == null) return null;
            try { return BoundedImageDecoder.DecodeBitmapFromFile(path, maxPixels, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }, token);

    private static SKData ReadOutput(string fullPath, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            var length = stream.Length;
            if (length <= 0) throw new InvalidDataException("预览输出图片为空。");
            if (length > PreviewLimits.MaxEncodedImageBytes)
                throw new InvalidDataException("预览输出图片超过 32 MiB 限制。");
            var data = SKData.Create(stream, (int)length);
            try
            {
                if (data == null || data.Size != length || stream.Length != length)
                    throw new InvalidDataException("预览生成期间文件大小发生变化。");
                return data;
            }
            catch
            {
                data?.Dispose();
                throw;
            }
        }
        finally { TryDeleteTempFile(fullPath); }
    }

    private static async Task<Bitmap?> DecodeAsync(Func<CancellationToken, Bitmap?> work, CancellationToken token)
    {
        var decode = CancellationTokenSource.CreateLinkedTokenSource(token);
        var task = Task.Run(() => work(decode.Token), CancellationToken.None);
        try
        {
            var result = await task.WaitAsync(PreviewLimits.ImageDecodeTimeout, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            decode.Dispose();
            return result;
        }
        catch
        {
            decode.Cancel();
            _ = task.ContinueWith(static (completed, state) =>
            {
                try
                {
                    if (completed.IsCompletedSuccessfully) completed.Result?.Dispose();
                    else _ = completed.Exception;
                }
                finally { ((CancellationTokenSource)state!).Dispose(); }
            }, decode, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }
    }

    public static string ResolveContainedOutputPath(string workDirectory, string sessionId, string? returnedVirtualPath)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Contains('/') || sessionId.Contains('\\') || sessionId.Contains(".."))
            throw new UnauthorizedAccessException("无效的预览会话标识。");

        if (string.IsNullOrWhiteSpace(returnedVirtualPath))
            throw new InvalidDataException("预览插件未返回输出图片路径。");

        var trimmed = returnedVirtualPath.Trim();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("预览插件禁止返回 Base64 data: 图片。");

        var normalized = trimmed.Replace('\\', '/');
        var requiredPrefix = $"/work/preview/{sessionId}/";
        if (!normalized.StartsWith(requiredPrefix, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("预览输出路径必须位于本次会话的 /work/preview 目录内。");

        var relative = normalized[requiredPrefix.Length..];
        if (string.IsNullOrWhiteSpace(relative))
            throw new InvalidDataException("预览输出路径不能指向目录。");

        var segments = relative.Split('/');
        if (segments.Any(s => string.IsNullOrEmpty(s) || s is "." or ".." || s.Contains(':')))
            throw new UnauthorizedAccessException("预览输出路径包含非法段。");

        var allowedRoot = PlatformPath.Normalize(Path.Combine(workDirectory, "preview", sessionId));
        var rootWithSep = PlatformPath.EnsureTrailingSeparator(allowedRoot);
        var combined = Path.GetFullPath(Path.Combine(rootWithSep, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.StartsWith(rootWithSep, PlatformPath.Comparison))
            throw new UnauthorizedAccessException("预览输出路径超出允许范围。");

        return combined;
    }

    public static void EnsureNoReparsePointSegments(string allowedRoot, string targetFilePath)
    {
        var normalizedRoot = PlatformPath.Normalize(allowedRoot);
        var normalizedTarget = Path.GetFullPath(targetFilePath);
        if (Directory.Exists(normalizedRoot) && (File.GetAttributes(normalizedRoot) & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("预览输出目录不能为符号链接。");

        var relative = Path.GetRelativePath(normalizedRoot, normalizedTarget);
        var current = normalizedRoot;
        foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var attrs = File.GetAttributes(current);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException("预览输出路径不允许包含符号链接或重解析点。");
        }
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }
}
