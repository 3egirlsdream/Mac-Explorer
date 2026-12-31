using System.Globalization;

namespace MacExplorer.Services.Impl;

internal static class PdfConversionEngine
{
    internal static bool IsPdfTargetFormat(FileConversionFormat format)
        => format is FileConversionFormat.ImagesToPdf or FileConversionFormat.PdfMerge
            or FileConversionFormat.PdfCompress or FileConversionFormat.PdfToPng
            or FileConversionFormat.PdfToJpg or FileConversionFormat.PdfToTxt
            or FileConversionFormat.PdfToMarkdown;

    internal static async Task<FileConversionResult> ConvertAsync(
        FileConversionService service,
        FileConversionRequest request,
        string outputDirectory,
        string work,
        List<string> warnings,
        Action<double>? onProgress,
        CancellationToken token)
    {
        var options = request.Options;
        Directory.CreateDirectory(outputDirectory);

        switch (request.Format)
        {
            case FileConversionFormat.ImagesToPdf:
            {
                var sources = ResolveOrderedSources(request);
                var prepared = new List<string>(sources.Count);
                for (var i = 0; i < sources.Count; i++)
                {
                    prepared.Add(await ImageConversionEngine.EnsurePdfCompatibleImageAsync(
                        service, sources[i], work, i, warnings, token));
                }
                var layout = options?.PdfPageLayout?.ToLowerInvariant() == "a4" ? "a4" : "fit-image";
                var tempPdf = Path.Combine(work, "merged-images.pdf");
                if (FileConversionService.UseSkiaFallback(service.HasNativeHelper))
                {
                    await WindowsPdfConversionEngine.ImagesToPdfAsync(prepared, tempPdf, layout, onProgress, token);
                }
                else
                {
                    var args = new List<string> { "images-to-pdf", tempPdf, layout };
                    args.AddRange(prepared);
                    await service.RunHelperAsync(args, token, onProgress);
                }
                var finalPath = Path.Combine(outputDirectory, "result.pdf");
                File.Move(tempPdf, finalPath, true);
                return new FileConversionResult(finalPath, warnings.Distinct().ToArray());
            }

            case FileConversionFormat.PdfMerge:
            {
                var sources = ResolveOrderedSources(request);
                if (sources.Count < 2)
                    throw new InvalidOperationException(ConversionLocalization.Get("合并 PDF 至少需要两个 PDF 文件。"));
                var tempPdf = Path.Combine(work, "merged.pdf");
                var args = new List<string> { "pdf-merge", tempPdf };
                args.AddRange(sources);
                await service.RunHelperAsync(args, token, onProgress);
                var finalPath = Path.Combine(outputDirectory, "result.pdf");
                File.Move(tempPdf, finalPath, true);
                return new FileConversionResult(finalPath, warnings.Distinct().ToArray());
            }

            case FileConversionFormat.PdfCompress:
            {
                var level = options?.PdfCompressionLevel?.ToLowerInvariant() switch
                {
                    "light" => "light",
                    "small" => "small",
                    _ => "balanced"
                };
                var tempPdf = Path.Combine(work, "compressed.pdf");
                var stdout = await service.RunHelperAsync(["pdf-compress", request.SourcePath, tempPdf, level], token, onProgress);
                if (stdout.Contains("already-optimal", StringComparison.OrdinalIgnoreCase))
                    warnings.Add(ConversionLocalization.Get("原 PDF 体积已经非常紧凑，压缩未能进一步减小，已保留原样副本。"));
                var finalPath = Path.Combine(outputDirectory, "result.pdf");
                File.Move(tempPdf, finalPath, true);
                return new FileConversionResult(finalPath, warnings.Distinct().ToArray());
            }

            case FileConversionFormat.PdfToPng:
            case FileConversionFormat.PdfToJpg:
            {
                var ext = request.Format == FileConversionFormat.PdfToJpg ? "jpg" : "png";
                var dpi = Math.Clamp(options?.PdfDpi ?? 144, 72, 400);
                var range = string.IsNullOrWhiteSpace(options?.PageRange) ? "all" : options!.PageRange!.Trim();
                var quality = Math.Clamp(options?.Quality ?? 90, 10, 100);
                var qualityArg = (quality / 100.0).ToString("0.###", CultureInfo.InvariantCulture);
                var pagesDir = Path.Combine(work, "pages");
                string[] pageNames;
                if (FileConversionService.UseSkiaFallback(service.HasNativeHelper) && FileConversionService.PlatformPdfToImages is { } renderer)
                {
                    pageNames = await renderer(request.SourcePath, pagesDir, ext, dpi, range, quality / 100.0, onProgress, token);
                }
                else
                {
                    var stdout = await service.RunHelperAsync(
                        ["pdf-to-images", request.SourcePath, pagesDir, ext, dpi.ToString(CultureInfo.InvariantCulture), range, qualityArg],
                        token, onProgress);
                    pageNames = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => s.Trim())
                        .Where(s => s.Length > 0)
                        .ToArray();
                }
                if (pageNames.Length == 0)
                    throw new IOException(ConversionLocalization.Get("转换未生成有效文件。"));
                var useSubfolder = options?.OutputToSubfolder ?? (pageNames.Length > 1);
                var baseName = Path.GetFileNameWithoutExtension(request.SourcePath);
                var subDirName = useSubfolder ? $"{baseName}_{ext.ToUpperInvariant()}" : null;
                var outputs = new List<ConversionOutputFile>(pageNames.Length);
                foreach (var pageName in pageNames)
                {
                    var srcFile = Path.Combine(pagesDir, pageName);
                    if (!File.Exists(srcFile)) continue;
                    var destFile = Path.Combine(outputDirectory, pageName);
                    File.Move(srcFile, destFile, true);
                    var suggested = useSubfolder ? pageName : $"{baseName}-{pageName}";
                    outputs.Add(new ConversionOutputFile(destFile, suggested, subDirName));
                }
                if (outputs.Count == 0)
                    throw new IOException(ConversionLocalization.Get("转换未生成有效文件。"));
                return new FileConversionResult(outputs[0].Path, warnings.Distinct().ToArray())
                {
                    OutputFiles = outputs,
                    OutputSubdirectory = subDirName
                };
            }

            case FileConversionFormat.PdfToTxt:
            case FileConversionFormat.PdfToMarkdown:
            {
                var isMd = request.Format == FileConversionFormat.PdfToMarkdown;
                var ext = isMd ? "md" : "txt";
                var useOcr = options?.EnableOcr ?? true;
                var tempOut = Path.Combine(work, "extracted." + ext);
                var stdout = await service.RunHelperAsync(
                    ["pdf-extract-text", request.SourcePath, tempOut, ext, useOcr ? "true" : "false"],
                    token, onProgress);
                foreach (var line in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.StartsWith("ocr-pages:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line["ocr-pages:".Length..], out var ocrPages) && ocrPages > 0)
                        warnings.Add(ConversionLocalization.Get("其中 {0} 页通过本地 OCR 自动识别了文字。", ocrPages));
                }
                var finalPath = Path.Combine(outputDirectory, "result." + ext);
                File.Move(tempOut, finalPath, true);
                return new FileConversionResult(finalPath, warnings.Distinct().ToArray());
            }

            default:
                throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"));
        }
    }

    private static IReadOnlyList<string> ResolveOrderedSources(FileConversionRequest request)
    {
        IReadOnlyList<string> sources = request.SourcePaths is { Count: > 0 } paths
            ? paths
            : [request.SourcePath];
        return ValidateOrder(sources, request.Options?.OrderedSourcePaths);
    }

    internal static IReadOnlyList<string> ValidateOrder(IReadOnlyList<string> sources, string[]? ordered)
    {
        if (ordered == null || ordered.Length != sources.Count)
            return sources;

        var remaining = new HashSet<string>(sources, StringComparer.Ordinal);
        return ordered.All(remaining.Remove) ? ordered : sources;
    }
}
