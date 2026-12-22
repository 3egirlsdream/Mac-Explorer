using Avalonia.Media.Imaging;
using MacExplorer.Platforms.Abstractions;

namespace MacExplorer.Services.Preview;

/// <summary>
/// Safely loads rendered preview images emitted by WASM preview plugins.
/// Strictly confines paths to &lt;workDirectory&gt;/preview/&lt;sessionId&gt;/, rejects data: URIs
/// and host paths, verifies no reparse-point/symlink segment exists, reads via a single
/// bounded stream (&lt;= 32 MiB), deletes the temp file, and enforces a decode timeout.
/// </summary>
internal static class PreviewImageLoader
{
    internal sealed record LoadedPreviewImage(Bitmap Bitmap, byte[] EncodedBytes);

    internal static async Task<LoadedPreviewImage> LoadContainedAsync(
        string workDirectory,
        string sessionId,
        string? returnedVirtualPath,
        int maxPixels,
        CancellationToken token)
    {
        var fullPath = ResolveContainedOutputPath(workDirectory, sessionId, returnedVirtualPath);
        EnsureNoReparsePointSegments(
            Path.GetFullPath(Path.Combine(workDirectory, "preview", sessionId)),
            fullPath);

        byte[] bytes;
        try
        {
            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 64 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            if (stream.Length <= 0)
                throw new InvalidDataException("预览输出图片为空。");
            if (stream.Length > PreviewLimits.MaxEncodedImageBytes)
                throw new InvalidDataException("预览输出图片超过 32 MiB 限制。");

            using var memory = new MemoryStream((int)Math.Min(stream.Length, PreviewLimits.MaxEncodedImageBytes));
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
            {
                if (memory.Length + read > PreviewLimits.MaxEncodedImageBytes)
                    throw new InvalidDataException("预览输出图片超过 32 MiB 限制。");
                memory.Write(buffer, 0, read);
            }
            bytes = memory.ToArray();
        }
        finally
        {
            TryDeleteTempFile(fullPath);
        }

        var decodeTask = Task.Run(() => BoundedImageDecoder.Decode(bytes, Math.Clamp(maxPixels, 64, BoundedImageDecoder.MaxOutputEdge), token), token);
        var bitmap = await decodeTask.WaitAsync(PreviewLimits.ImageDecodeTimeout, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("预览输出图片无法解码或超出像素限制。");

        return new LoadedPreviewImage(bitmap, bytes);
    }

    internal static string ResolveContainedOutputPath(string workDirectory, string sessionId, string? returnedVirtualPath)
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

    internal static void EnsureNoReparsePointSegments(string allowedRoot, string targetFilePath)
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
