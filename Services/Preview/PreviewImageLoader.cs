using Avalonia.Media.Imaging;
using MacExplorer.Platforms.Abstractions;
using SkiaSharp;

namespace MacExplorer.Services.Preview;

/// <summary>
/// Safely loads rendered preview images emitted by WASM preview plugins.
/// Strictly confines paths to &lt;workDirectory&gt;/preview/&lt;sessionId&gt;/, rejects data: URIs
/// and host paths, verifies no reparse-point/symlink segment exists, reads via a single
/// bounded stream (&lt;= 32 MiB), deletes the temp file, and enforces a decode timeout.
/// </summary>
internal static class PreviewImageLoader
{
    internal static async Task<Bitmap> LoadContainedAsync(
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

        // The decode task owns the data even if the caller times out. Never reopen
        // a plugin-controlled path to populate the cache after validating its pixels.
        var data = ReadOutput(fullPath, token);
        return await DecodeAsync(ct =>
        {
            using (data)
            {
                var bitmap = BoundedImageDecoder.DecodeNative(data,
                    Math.Clamp(maxPixels, 64, BoundedImageDecoder.MaxOutputEdge), ct)
                    ?? throw new InvalidDataException("预览输出图片无法解码或超出像素限制。");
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
            catch { data?.Dispose(); throw; }
        }
        finally { TryDeleteTempFile(fullPath); }
    }

    internal static Task<Bitmap?> LoadCachedAsync(Func<string?> getPath, int maxPixels, CancellationToken token)
        => DecodeAsync(ct =>
        {
            ct.ThrowIfCancellationRequested();
            var path = getPath();
            if (path == null) return null;
            try { return BoundedImageDecoder.DecodeBitmapFromFile(path, maxPixels, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        }, token);

    private static async Task<Bitmap?> DecodeAsync(Func<CancellationToken, Bitmap?> work, CancellationToken token)
    {
        var decode = CancellationTokenSource.CreateLinkedTokenSource(token);
        // Always enter work so that captured native buffers are released on early cancellation.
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
            // The task can complete between timeout and cleanup. Always observe it.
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
