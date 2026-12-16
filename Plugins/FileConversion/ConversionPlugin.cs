using System.Text.Json;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.FileConversion.Plugin;

public sealed class ConversionPlugin : IFileActionPlugin
{
    private readonly FileConversionService _service;
    public ConversionPlugin() : this(null) { }
    public ConversionPlugin(Action<System.Diagnostics.ProcessStartInfo>? configureHelper)
        => _service = new FileConversionService(configureHelper);

    private static FileConversionFormat? TryFixedFormat(string commandId) => commandId switch
    {
        "to-docx" => FileConversionFormat.Docx,
        "to-pdf" => FileConversionFormat.Pdf,
        "to-png" => FileConversionFormat.Png,
        "to-jpg" => FileConversionFormat.Jpg,
        "to-webp" => FileConversionFormat.Webp,
        "to-heic" => FileConversionFormat.Heic,
        "images-to-pdf" => FileConversionFormat.ImagesToPdf,
        "merge-pdf" => FileConversionFormat.PdfMerge,
        "pdf-to-png" => FileConversionFormat.PdfToPng,
        "pdf-to-txt" => FileConversionFormat.PdfToTxt,
        "compress-pdf" => FileConversionFormat.PdfCompress,
        "to-md" => FileConversionFormat.Markdown,
        "to-html" => FileConversionFormat.Html,
        "to-csv" => FileConversionFormat.Csv,
        "to-xlsx" => FileConversionFormat.Xlsx,
        "to-json" => FileConversionFormat.Json,
        "to-yaml" => FileConversionFormat.Yaml,
        "to-xml" => FileConversionFormat.Xml,
        "to-utf8" => FileConversionFormat.Utf8,
        "to-mp4" => FileConversionFormat.Mp4,
        "extract-audio" => FileConversionFormat.M4a,
        "to-gif" => FileConversionFormat.Gif,
        "to-m4a" => FileConversionFormat.M4a,
        "to-wav" => FileConversionFormat.Wav,
        _ => null
    };

    private FileConversionFormat ResolveFormat(PluginInvocation invocation)
    {
        if (invocation.CommandId == "configure")
        {
            if (invocation.Parameters is { } parameters &&
                parameters.TryGetValue("targetFormat", out var raw) &&
                Enum.TryParse<FileConversionFormat>(raw.GetString(), ignoreCase: true, out var parsed))
                return parsed;
            throw new InvalidOperationException(L("conversion.unknown_command"));
        }
        return TryFixedFormat(invocation.CommandId)
            ?? throw new InvalidOperationException(L("conversion.unknown_command"));
    }

    private void ValidateFilesExist(PluginInvocation invocation)
    {
        if (invocation.Files.Length == 0) throw new InvalidOperationException(L("conversion.select_local_file"));
        foreach (var file in invocation.Files)
        {
            if (file.Source != "local" || file.IsDirectory) throw new InvalidOperationException(L("conversion.local_only"));
            if (!File.Exists(file.Path)) throw new FileNotFoundException(L("conversion.source_missing"), file.Path);
        }
    }

    private void ValidateForFormat(PluginInvocation invocation, FileConversionFormat format)
    {
        ValidateFilesExist(invocation);
        if (format == FileConversionFormat.PdfMerge && invocation.Files.Length < 2)
            throw new InvalidOperationException(ConversionLocalization.Get("合并 PDF 至少需要两个 PDF 文件。"));
        foreach (var file in invocation.Files)
        {
            if (!_service.GetAvailableFormats(file.Path).Contains(format))
                throw new InvalidOperationException(L("conversion.unsupported_file", Path.GetFileName(file.Path)));
        }
    }

    private List<FileConversionFormat> IntersectAvailableFormats(PluginFile[] files)
    {
        var common = _service.GetAvailableFormats(files[0].Path).ToList();
        for (var i = 1; i < files.Length; i++)
        {
            var next = _service.GetAvailableFormats(files[i].Path).ToHashSet();
            common.RemoveAll(f => !next.Contains(f));
        }
        if (files.Length < 2) common.Remove(FileConversionFormat.PdfMerge);
        return common;
    }

    public async Task<PluginPreparation> PrepareAsync(PluginInvocation invocation, CancellationToken cancellationToken)
    {
        using var culture = ConversionLocalization.Use(invocation.Culture);
        ValidateFilesExist(invocation);

        if (invocation.CommandId == "configure")
        {
            var common = IntersectAvailableFormats(invocation.Files);
            if (common.Count == 0)
                throw new InvalidOperationException(L("conversion.unsupported_file", Path.GetFileName(invocation.Files[0].Path)));
            var category = _service.GetCategory(invocation.Files[0].Path) ?? ConversionCategory.Text;
            var defaultFormat = PickDefaultFormat(invocation.Files, common, category);
            int? width = null, height = null;
            if (category == ConversionCategory.Image && invocation.Files.Length == 1)
            {
                try
                {
                    var size = await _service.GetImageSizeAsync(invocation.Files[0].Path, cancellationToken);
                    width = size.Width;
                    height = size.Height;
                }
                catch { /* RAW fallback will decode on execute */ }
            }
            var payload = new ConversionDialogPayload
            {
                Category = CategoryKey(category),
                AvailableFormats = common.Select(f => f.ToString()).ToArray(),
                DefaultFormat = defaultFormat.ToString(),
                FileNames = invocation.Files.Select(f => Path.GetFileName(f.Path)).ToArray(),
                FilePaths = invocation.Files.Select(f => f.Path).ToArray(),
                ImageWidth = width,
                ImageHeight = height,
                CanReorder = invocation.Files.Length > 1 && category is ConversionCategory.Image or ConversionCategory.Pdf,
                DefaultSubfolder = defaultFormat is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg
            };
            var optionsElement = JsonSerializer.SerializeToElement(payload, PluginJsonContext.Default.ConversionDialogPayload);
            return new(new("conversion-options", ConversionLocalization.Get("文件转换"), width ?? 0, height ?? 0, defaultFormat.ToString())
            {
                Options = optionsElement
            });
        }

        var format = ResolveFormat(invocation);
        ValidateForFormat(invocation, format);
        // Preserve legacy single-file SVG/ICO/ICNS/WebP dimension dialog behavior for compatibility,
        // while letting batch image conversions & modern formats run immediately with smart defaults.
        if (format is FileConversionFormat.Png or FileConversionFormat.Jpg && invocation.Files.Length == 1)
        {
            var ext = Path.GetExtension(invocation.Files[0].Path).ToLowerInvariant();
            if (ext is ".svg" or ".ico" or ".icns" or ".webp")
            {
                var size = await _service.GetImageSizeAsync(invocation.Files[0].Path, cancellationToken);
                return new(new("image-size", L("conversion.to_format", format.ToString().ToUpperInvariant()), size.Width, size.Height, format.ToString()));
            }
        }
        return new();
    }

    public async Task<PluginResult> ExecuteAsync(PluginInvocation invocation, IProgress<PluginProgress> progress,
        CancellationToken cancellationToken)
    {
        using var culture = ConversionLocalization.Use(invocation.Culture);
        var format = ResolveFormat(invocation);
        ValidateForFormat(invocation, format);

        var (explicitSize, options) = ParseParameters(invocation.Parameters);
        var isMultiInputMerge = format is FileConversionFormat.PdfMerge or FileConversionFormat.ImagesToPdf;
        var showInTaskPanel = invocation.Files.Length > 1 || MediaConversionEngine.IsMediaTargetFormat(format)
            || format is FileConversionFormat.PdfToPng or FileConversionFormat.PdfToJpg or FileConversionFormat.PdfCompress
                or FileConversionFormat.PdfToTxt or FileConversionFormat.PdfToMarkdown or FileConversionFormat.PdfMerge
                or FileConversionFormat.ImagesToPdf;

        if (isMultiInputMerge)
        {
            var orderedPaths = options?.OrderedSourcePaths is { Length: > 0 } ordered
                ? ordered.Where(p => invocation.Files.Any(f => string.Equals(f.Path, p, StringComparison.Ordinal))).ToArray()
                : invocation.Files.Select(f => f.Path).ToArray();
            if (orderedPaths.Length != invocation.Files.Length)
                orderedPaths = invocation.Files.Select(f => f.Path).ToArray();

            var anchorPath = orderedPaths[0];
            var anchorName = Path.GetFileNameWithoutExtension(anchorPath);
            progress.Report(new(L("conversion.processing", Path.GetFileName(anchorPath)), 0) { ShowInTaskPanel = showInTaskPanel });
            var req = new FileConversionRequest(anchorPath, format, explicitSize)
            {
                Options = options,
                SourcePaths = orderedPaths
            };
            var result = await _service.ConvertAsync(req, Path.Combine(invocation.WorkDirectory, "merged"),
                pct => progress.Report(new(L("conversion.processing", Path.GetFileName(anchorPath)), pct) { ShowInTaskPanel = showInTaskPanel }),
                cancellationToken);
            var suggested = invocation.Files.Length > 1
                ? $"{anchorName}_{ConversionLocalization.Get("合并")}.pdf"
                : $"{anchorName}.pdf";
            var subDir = options?.OutputToSubfolder == true ? $"{anchorName}_PDF" : null;
            return new([new PluginOutput(result.OutputPath, suggested) { SourcePath = anchorPath, Subdirectory = subDir }],
                result.Warnings.ToArray());
        }

        var extension = FileConversionService.OutputExtension(format);
        var batch = invocation.Files.Length > 1;
        var outputs = new List<PluginOutput>();
        var warnings = new List<string>();
        var batchSubDir = options?.OutputToSubfolder == true && batch
            ? $"{ConversionLocalization.Get("转换结果")}_{extension.ToUpperInvariant()}"
            : null;

        for (var index = 0; index < invocation.Files.Length; index++)
        {
            var file = invocation.Files[index];
            var name = Path.GetFileName(file.Path);
            var basePercent = index * 100.0 / invocation.Files.Length;
            var slicePercent = 100.0 / invocation.Files.Length;
            var label = batch ? L("conversion.processing_batch", name, index + 1, invocation.Files.Length) : L("conversion.processing", name);
            progress.Report(new(label, basePercent) { ShowInTaskPanel = showInTaskPanel });

            var req = new FileConversionRequest(file.Path, format, explicitSize) { Options = options };
            var result = await _service.ConvertAsync(req, Path.Combine(invocation.WorkDirectory, index.ToString()),
                pct => progress.Report(new(label, basePercent + pct * slicePercent / 100.0) { ShowInTaskPanel = showInTaskPanel }),
                cancellationToken);

            if (result.OutputFiles is { Count: > 0 } multiOutputs)
            {
                foreach (var item in multiOutputs)
                {
                    outputs.Add(new PluginOutput(item.Path, item.SuggestedName)
                    {
                        SourcePath = file.Path,
                        Subdirectory = item.Subdirectory ?? batchSubDir
                    });
                }
            }
            else
            {
                var suggestedName = SuggestedFileName(file.Path, format, extension);
                var subDir = result.OutputSubdirectory
                    ?? batchSubDir
                    ?? (options?.OutputToSubfolder == true ? $"{Path.GetFileNameWithoutExtension(file.Path)}_{extension.ToUpperInvariant()}" : null);
                outputs.Add(new PluginOutput(result.OutputPath, suggestedName)
                {
                    SourcePath = file.Path,
                    Subdirectory = subDir
                });
            }
            warnings.AddRange(result.Warnings);
        }
        return new(outputs.ToArray(), warnings.Distinct().ToArray());
    }

    private static string SuggestedFileName(string sourcePath, FileConversionFormat format, string extension)
    {
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        if (format == FileConversionFormat.Utf8)
        {
            var srcExt = Path.GetExtension(sourcePath);
            return string.IsNullOrEmpty(srcExt) ? stem + "_utf8.txt" : stem + "_utf8" + srcExt;
        }
        if (format == FileConversionFormat.PdfCompress)
            return stem + "_" + ConversionLocalization.Get("压缩") + ".pdf";
        if (format == FileConversionFormat.VideoFramePng)
            return stem + "_" + ConversionLocalization.Get("封面") + ".png";
        return stem + "." + extension;
    }

    private static FileConversionFormat PickDefaultFormat(PluginFile[] files, List<FileConversionFormat> common, ConversionCategory category)
    {
        if (category == ConversionCategory.Pdf && files.Length > 1 && common.Contains(FileConversionFormat.PdfMerge))
            return FileConversionFormat.PdfMerge;
        var ext = Path.GetExtension(files[0].Path).ToLowerInvariant();
        var preferred = category switch
        {
            ConversionCategory.Image => ext is ".jpg" or ".jpeg" ? FileConversionFormat.Png : FileConversionFormat.Jpg,
            ConversionCategory.Pdf => FileConversionFormat.PdfToPng,
            ConversionCategory.Video => ext == ".mp4" ? FileConversionFormat.M4a : FileConversionFormat.Mp4,
            ConversionCategory.Audio => ext == ".m4a" ? FileConversionFormat.Wav : FileConversionFormat.M4a,
            ConversionCategory.Spreadsheet => ext == ".xlsx" ? FileConversionFormat.Csv : FileConversionFormat.Xlsx,
            ConversionCategory.StructuredText => ext == ".json" ? FileConversionFormat.Yaml : FileConversionFormat.Json,
            _ => FileConversionFormat.Pdf
        };
        return common.Contains(preferred) ? preferred : common[0];
    }

    private static string CategoryKey(ConversionCategory category) => category switch
    {
        ConversionCategory.Image => "image",
        ConversionCategory.Pdf => "pdf",
        ConversionCategory.Document => "document",
        ConversionCategory.Spreadsheet => "spreadsheet",
        ConversionCategory.StructuredText => "structured",
        ConversionCategory.Video => "video",
        ConversionCategory.Audio => "audio",
        _ => "text"
    };

    private static (ConversionImageSize? Size, ConversionOptions? Options) ParseParameters(Dictionary<string, JsonElement>? parameters)
    {
        if (parameters == null || parameters.Count == 0) return (null, null);
        ConversionImageSize? size = null;
        if (parameters.TryGetValue("width", out var width) && parameters.TryGetValue("height", out var height))
        {
            size = new(width.GetInt32(), height.GetInt32());
            size.Validate();
        }
        var options = new ConversionOptions
        {
            Quality = TryGetInt(parameters, "quality"),
            ResizeMode = TryGetString(parameters, "resizeMode"),
            ScalePercent = TryGetInt(parameters, "scalePercent"),
            MaxEdge = TryGetInt(parameters, "maxEdge"),
            StripMetadata = TryGetBool(parameters, "stripMetadata") ?? false,
            PageRange = TryGetString(parameters, "pageRange"),
            PdfDpi = TryGetInt(parameters, "pdfDpi"),
            PdfCompressionLevel = TryGetString(parameters, "pdfCompressionLevel"),
            EnableOcr = TryGetBool(parameters, "enableOcr") ?? true,
            PdfPageLayout = TryGetString(parameters, "pdfPageLayout"),
            OrderedSourcePaths = TryGetStringArray(parameters, "orderedSourcePaths"),
            ExportAllSheets = TryGetBool(parameters, "exportAllSheets") ?? false,
            NormalizeLineEndings = TryGetBool(parameters, "normalizeLineEndings") ?? true,
            VideoPreset = TryGetString(parameters, "videoPreset"),
            VideoCodec = TryGetString(parameters, "videoCodec"),
            GifFps = TryGetInt(parameters, "gifFps"),
            GifMaxWidth = TryGetInt(parameters, "gifMaxWidth"),
            GifMaxSeconds = TryGetInt(parameters, "gifMaxSeconds"),
            AudioBitrateKbps = TryGetInt(parameters, "audioBitrateKbps"),
            OutputToSubfolder = TryGetBool(parameters, "outputToSubfolder") ?? false
        };
        return (size, options);
    }

    private static int? TryGetInt(Dictionary<string, JsonElement> dict, string key)
        => dict.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out var i) ? i : null;

    private static bool? TryGetBool(Dictionary<string, JsonElement> dict, string key)
        => dict.TryGetValue(key, out var val) && val.ValueKind is JsonValueKind.True or JsonValueKind.False ? val.GetBoolean() : null;

    private static string? TryGetString(Dictionary<string, JsonElement> dict, string key)
        => dict.TryGetValue(key, out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;

    private static string[]? TryGetStringArray(Dictionary<string, JsonElement> dict, string key)
    {
        if (!dict.TryGetValue(key, out var val) || val.ValueKind != JsonValueKind.Array) return null;
        var list = new List<string>();
        foreach (var item in val.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) list.Add(s);
        return list.Count > 0 ? list.ToArray() : null;
    }

    private static string L(string key, params object?[] arguments)
    {
        var chinese = key switch
        {
            "conversion.unknown_command" => "未知的转换命令。",
            "conversion.select_local_file" => "请至少选择一个本地文件。",
            "conversion.image_single_file" => "图像转换每次只能处理一个文件。",
            "conversion.local_only" => "文件转换仅支持本地文件。",
            "conversion.source_missing" => "源文件不存在。",
            "conversion.unsupported_file" => "此文件不支持所选转换格式：{0}",
            "conversion.to_format" => "转为 {0}",
            "conversion.processing" => "正在转换 {0}",
            "conversion.processing_batch" => "正在转换 {0}（{1}/{2}）",
            _ => key
        };
        return ConversionLocalization.Get(chinese, arguments);
    }
}
