using System.Globalization;

namespace MacExplorer.Services.Impl;

internal static class MediaConversionEngine
{
    internal static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mov", ".mp4", ".m4v"
    };

    internal static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".aiff", ".aif", ".caf", ".flac", ".mp3", ".m4a", ".aac"
    };

    internal static bool IsVideoExtension(string ext) => VideoExtensions.Contains(ext);
    internal static bool IsAudioExtension(string ext) => AudioExtensions.Contains(ext);

    internal static bool IsMediaTargetFormat(FileConversionFormat format)
        => format is FileConversionFormat.Mp4 or FileConversionFormat.M4a or FileConversionFormat.Wav
            or FileConversionFormat.Gif or FileConversionFormat.VideoFramePng;

    internal static async Task ConvertAsync(
        FileConversionService service,
        FileConversionRequest request,
        string temporaryOutput,
        List<string> warnings,
        Action<double>? onProgress,
        CancellationToken token)
    {
        var sourceExt = Path.GetExtension(request.SourcePath).ToLowerInvariant();
        var options = request.Options;

        switch (request.Format)
        {
            case FileConversionFormat.Mp4:
            {
                if (!IsVideoExtension(sourceExt))
                    throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"));
                var preset = options?.VideoPreset?.ToLowerInvariant() switch
                {
                    "high" => "high",
                    "small" => "small",
                    _ => "balanced"
                };
                var codec = options?.VideoCodec?.ToLowerInvariant() == "hevc" ? "hevc" : "h264";
                await service.RunHelperAsync(["video-to-mp4", request.SourcePath, temporaryOutput, preset, codec], token, onProgress);
                break;
            }

            case FileConversionFormat.M4a:
            case FileConversionFormat.Wav:
            {
                var ext = request.Format == FileConversionFormat.Wav ? "wav" : "m4a";
                var bitrate = Math.Clamp(options?.AudioBitrateKbps ?? 192, 64, 320);
                var mode = IsVideoExtension(sourceExt) ? "video-to-audio" : "audio-convert";
                await service.RunHelperAsync([mode, request.SourcePath, temporaryOutput, ext, bitrate.ToString(CultureInfo.InvariantCulture)], token, onProgress);
                break;
            }

            case FileConversionFormat.Gif:
            {
                if (!IsVideoExtension(sourceExt))
                    throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"));
                var fps = Math.Clamp(options?.GifFps ?? 10, 5, 20);
                var maxWidth = Math.Clamp(options?.GifMaxWidth ?? 640, 160, 1280);
                var maxSeconds = Math.Clamp(options?.GifMaxSeconds ?? 30, 3, 60);
                var stdout = await service.RunHelperAsync(
                    ["video-to-gif", request.SourcePath, temporaryOutput,
                     fps.ToString(CultureInfo.InvariantCulture),
                     maxWidth.ToString(CultureInfo.InvariantCulture),
                     maxSeconds.ToString(CultureInfo.InvariantCulture)],
                    token, onProgress);
                if (stdout.Contains("gif-truncated", StringComparison.OrdinalIgnoreCase))
                    warnings.Add(ConversionLocalization.Get("视频超过时长上限，GIF 仅截取前 {0} 秒。", maxSeconds));
                break;
            }

            case FileConversionFormat.VideoFramePng:
            {
                if (!IsVideoExtension(sourceExt))
                    throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"));
                await service.RunHelperAsync(["video-frame", request.SourcePath, temporaryOutput], token, onProgress);
                break;
            }

            default:
                throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"));
        }
    }
}
