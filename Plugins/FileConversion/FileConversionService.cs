using System.Diagnostics;
using System.IO.Compression;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SkiaSharp;
using Svg.Skia;

namespace MacExplorer.Services.Impl;

public sealed class FileConversionService
{
    public delegate Task<string[]> PlatformPdfToImagesDelegate(
        string pdfPath,
        string pagesDir,
        string ext,
        int dpi,
        string pageRange,
        double quality01,
        Action<double>? onProgress,
        CancellationToken token);

    /// <summary>
    /// Optional zero-dependency platform renderer (e.g. WinRT Windows.Data.Pdf on Windows)
    /// used when the macOS Swift helper binary is unavailable.
    /// </summary>
    public static PlatformPdfToImagesDelegate? PlatformPdfToImages { get; set; }

    private readonly string _helperPath;
    private readonly TimeSpan _timeout;
    private readonly Action<ProcessStartInfo>? _configureHelper;

    public FileConversionService() : this(Path.Combine(AppContext.BaseDirectory, "MacExplorer.FileConversion"), TimeSpan.FromMinutes(3)) { }
    public FileConversionService(Action<ProcessStartInfo>? configureHelper) : this() { _configureHelper = configureHelper; }
    internal FileConversionService(string helperPath, TimeSpan timeout) { _helperPath = helperPath; _timeout = timeout; }

    public ConversionCategory? GetCategory(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Directory.Exists(path)) return null;
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ImageConversionEngine.IsImageExtension(ext)) return ConversionCategory.Image;
        if (ext == ".pdf") return ConversionCategory.Pdf;
        if (MediaConversionEngine.IsVideoExtension(ext)) return ConversionCategory.Video;
        if (MediaConversionEngine.IsAudioExtension(ext)) return ConversionCategory.Audio;
        if (SpreadsheetConversionEngine.IsSpreadsheetExtension(ext)) return ConversionCategory.Spreadsheet;
        if (StructuredTextConversionEngine.IsStructuredDataExtension(ext)) return ConversionCategory.StructuredText;
        if (ext is ".doc" or ".docx" || DocumentConversionEngine.IsRichDocumentExtension(ext)) return ConversionCategory.Document;
        if (TextFileTypes.IsText(path)) return ConversionCategory.Text;
        return null;
    }

    public IReadOnlyList<FileConversionFormat> GetAvailableFormats(string path)
    {
        if (!Path.IsPathFullyQualified(path) || Directory.Exists(path)) return [];
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var winNoHelper = UseSkiaFallback(HasNativeHelper);
        if (ImageConversionEngine.IsImageExtension(ext))
        {
            return winNoHelper
                ? [
                    FileConversionFormat.Png, FileConversionFormat.Jpg, FileConversionFormat.Webp,
                    FileConversionFormat.Tiff, FileConversionFormat.Ico, FileConversionFormat.Icns,
                    FileConversionFormat.ImagesToPdf
                ]
                : [
                    FileConversionFormat.Png, FileConversionFormat.Jpg, FileConversionFormat.Webp,
                    FileConversionFormat.Heic, FileConversionFormat.Tiff, FileConversionFormat.Ico,
                    FileConversionFormat.Icns, FileConversionFormat.ImagesToPdf
                ];
        }
        if (ext == ".pdf")
        {
            if (winNoHelper)
            {
                return PlatformPdfToImages != null
                    ? [FileConversionFormat.PdfToPng, FileConversionFormat.PdfToJpg]
                    : [];
            }
            return [
                FileConversionFormat.PdfToPng, FileConversionFormat.PdfToJpg,
                FileConversionFormat.PdfToTxt, FileConversionFormat.PdfToMarkdown,
                FileConversionFormat.PdfCompress, FileConversionFormat.PdfMerge
            ];
        }
        if (MediaConversionEngine.IsVideoExtension(ext))
        {
            if (winNoHelper) return [];
            return [
                FileConversionFormat.Mp4, FileConversionFormat.M4a, FileConversionFormat.Wav,
                FileConversionFormat.Gif, FileConversionFormat.VideoFramePng
            ];
        }
        if (MediaConversionEngine.IsAudioExtension(ext))
            return winNoHelper ? [] : [FileConversionFormat.M4a, FileConversionFormat.Wav];
        if (ext == ".xlsx")
            return [FileConversionFormat.Csv, FileConversionFormat.Tsv, FileConversionFormat.Json];
        if (ext is ".csv" or ".tsv")
            return [FileConversionFormat.Xlsx, FileConversionFormat.Json, FileConversionFormat.Csv, FileConversionFormat.Tsv, FileConversionFormat.Docx, FileConversionFormat.Pdf, FileConversionFormat.Utf8];
        if (ext == ".json")
            return [FileConversionFormat.Yaml, FileConversionFormat.Xml, FileConversionFormat.Docx, FileConversionFormat.Pdf, FileConversionFormat.Utf8];
        if (ext is ".yaml" or ".yml")
            return [FileConversionFormat.Json, FileConversionFormat.Xml, FileConversionFormat.Docx, FileConversionFormat.Pdf, FileConversionFormat.Utf8];
        if (ext == ".xml")
            return [FileConversionFormat.Json, FileConversionFormat.Yaml, FileConversionFormat.Docx, FileConversionFormat.Pdf, FileConversionFormat.Utf8];
        if (ext == ".docx")
            return winNoHelper
                ? [FileConversionFormat.Markdown, FileConversionFormat.Txt]
                : [FileConversionFormat.Pdf, FileConversionFormat.Markdown, FileConversionFormat.Txt];
        if (ext == ".doc")
            return winNoHelper ? [] : [FileConversionFormat.Pdf, FileConversionFormat.Docx, FileConversionFormat.Txt];
        if (DocumentConversionEngine.IsRichDocumentExtension(ext))
            return winNoHelper ? [] : [FileConversionFormat.Pdf, FileConversionFormat.Docx, FileConversionFormat.Txt];
        if (ext is ".md" or ".markdown")
            return [FileConversionFormat.Docx, FileConversionFormat.Pdf, FileConversionFormat.Html, FileConversionFormat.Utf8];
        if (TextFileTypes.IsText(path))
            return [FileConversionFormat.Docx, FileConversionFormat.Pdf, FileConversionFormat.Utf8];
        return [];
    }

    public static string OutputExtension(FileConversionFormat format) => format switch
    {
        FileConversionFormat.Docx => "docx",
        FileConversionFormat.Pdf or FileConversionFormat.ImagesToPdf or FileConversionFormat.PdfMerge or FileConversionFormat.PdfCompress => "pdf",
        FileConversionFormat.Png or FileConversionFormat.PdfToPng or FileConversionFormat.VideoFramePng => "png",
        FileConversionFormat.Jpg or FileConversionFormat.PdfToJpg => "jpg",
        FileConversionFormat.Webp => "webp",
        FileConversionFormat.Heic => "heic",
        FileConversionFormat.Tiff => "tiff",
        FileConversionFormat.Ico => "ico",
        FileConversionFormat.Icns => "icns",
        FileConversionFormat.Html => "html",
        FileConversionFormat.Markdown or FileConversionFormat.PdfToMarkdown => "md",
        FileConversionFormat.Txt or FileConversionFormat.PdfToTxt or FileConversionFormat.Utf8 => "txt",
        FileConversionFormat.Xlsx => "xlsx",
        FileConversionFormat.Csv => "csv",
        FileConversionFormat.Tsv => "tsv",
        FileConversionFormat.Json => "json",
        FileConversionFormat.Yaml => "yaml",
        FileConversionFormat.Xml => "xml",
        FileConversionFormat.Mp4 => "mp4",
        FileConversionFormat.M4a => "m4a",
        FileConversionFormat.Wav => "wav",
        FileConversionFormat.Gif => "gif",
        _ => format.ToString().ToLowerInvariant()
    };

    internal bool HasNativeHelper => File.Exists(_helperPath);

    internal static bool UseSkiaFallback(bool hasNativeHelper)
        => !hasNativeHelper && OperatingSystem.IsWindows();

    public async Task<ConversionImageSize> GetImageSizeAsync(string path, CancellationToken cancellationToken = default)
    {
        if (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase))
            return await Task.Run(() => ReadSvg(path).Size, cancellationToken);
        if (UseSkiaFallback(HasNativeHelper))
            return await Task.Run(() => ImageConversionEngine.ReadImageSizeWithSkia(path), cancellationToken);
        var output = await RunHelperAsync(["image-info", path], cancellationToken);
        var parts = output.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var width) || !int.TryParse(parts[1], out var height))
            throw new InvalidDataException(ConversionLocalization.Get("无法确定图像尺寸。"));
        return new(width, height);
    }

    public Task<FileConversionResult> ConvertAsync(FileConversionRequest request, string outputDirectory, CancellationToken cancellationToken = default)
        => ConvertAsync(request, outputDirectory, null, cancellationToken);

    public async Task<FileConversionResult> ConvertAsync(
        FileConversionRequest request,
        string outputDirectory,
        Action<double>? onProgress,
        CancellationToken cancellationToken = default)
    {
        if (!GetAvailableFormats(request.SourcePath).Contains(request.Format))
            throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"));
        if (!File.Exists(request.SourcePath))
            throw new FileNotFoundException(ConversionLocalization.Get("源文件不存在。"), request.SourcePath);

        var work = Path.Combine(outputDirectory, ".conversion-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var extension = OutputExtension(request.Format);
            var sourceExtension = Path.GetExtension(request.SourcePath).ToLowerInvariant();
            var warnings = new List<string>();

            if (PdfConversionEngine.IsPdfTargetFormat(request.Format))
                return await PdfConversionEngine.ConvertAsync(this, request, outputDirectory, work, warnings, onProgress, cancellationToken);

            if (SpreadsheetConversionEngine.IsSpreadsheetExtension(sourceExtension) &&
                request.Format is FileConversionFormat.Xlsx or FileConversionFormat.Csv or FileConversionFormat.Tsv or FileConversionFormat.Json)
                return await SpreadsheetConversionEngine.ConvertAsync(this, request, outputDirectory, work, warnings, cancellationToken);

            var temporaryOutput = Path.Combine(work, "result." + extension);

            if (ImageConversionEngine.IsImageTargetFormat(request.Format))
            {
                await ImageConversionEngine.ConvertAsync(this, request, work, temporaryOutput, warnings, cancellationToken);
            }
            else if (MediaConversionEngine.IsMediaTargetFormat(request.Format))
            {
                await MediaConversionEngine.ConvertAsync(this, request, temporaryOutput, warnings, onProgress, cancellationToken);
            }
            else if (request.Format == FileConversionFormat.Utf8)
            {
                await StructuredTextConversionEngine.ConvertToUtf8Async(
                    this, request.SourcePath, temporaryOutput, work, request.Options?.NormalizeLineEndings ?? true, cancellationToken);
            }
            else if (StructuredTextConversionEngine.IsStructuredDataExtension(sourceExtension) &&
                     request.Format is FileConversionFormat.Json or FileConversionFormat.Yaml or FileConversionFormat.Xml)
            {
                await StructuredTextConversionEngine.ConvertStructuredDataAsync(
                    this, request.SourcePath, request.Format, temporaryOutput, work, cancellationToken);
            }
            else if (sourceExtension == ".docx" && request.Format is FileConversionFormat.Markdown or FileConversionFormat.Txt)
            {
                await DocumentConversionEngine.ConvertDocxToTextOrMarkdownAsync(
                    request.SourcePath, temporaryOutput, request.Format == FileConversionFormat.Markdown, cancellationToken);
            }
            else if (sourceExtension is ".md" or ".markdown" && request.Format == FileConversionFormat.Html)
            {
                await DocumentConversionEngine.ConvertMarkdownToStandaloneHtmlAsync(
                    request.SourcePath, work, temporaryOutput, warnings, cancellationToken);
            }
            else if (DocumentConversionEngine.IsRichDocumentExtension(sourceExtension) ||
                     (sourceExtension == ".doc" && request.Format is FileConversionFormat.Docx or FileConversionFormat.Txt))
            {
                await DocumentConversionEngine.ConvertRichDocumentAsync(
                    this, request.SourcePath, request.Format, temporaryOutput, cancellationToken);
            }
            else if (sourceExtension is ".doc" or ".docx")
            {
                var input = request.SourcePath;
                string? attachments = null;
                if (sourceExtension == ".docx")
                {
                    input = Path.Combine(work, "input.docx");
                    File.Copy(request.SourcePath, input);
                    try { attachments = await Task.Run(() => WordPdfPreparation.Prepare(input, work, warnings, cancellationToken), cancellationToken); }
                    catch (Exception ex) when (ex is InvalidDataException or FileFormatException or DocumentFormat.OpenXml.Packaging.OpenXmlPackageException)
                    { throw new IOException(ConversionLocalization.Get("Word 文件损坏、已加密或格式无效。"), ex); }
                }
                await RunHelperAsync(attachments == null ? ["word-pdf", input, temporaryOutput] : ["word-pdf", input, temporaryOutput, attachments], cancellationToken);
                warnings.Add(ConversionLocalization.Get("已按基础文档转换；复杂分页、浮动对象和页眉页脚可能与 Word 不同。"));
            }
            else
            {
                await Task.Run(async () =>
                {
                    var text = ReadText(request.SourcePath);
                    if (sourceExtension is not (".md" or ".markdown")) text = WrapLiteralText(text);
                    var document = new MarkdownConversionDocument(text, request.SourcePath, work, warnings, cancellationToken);
                    if (request.Format == FileConversionFormat.Docx) document.WriteDocx(temporaryOutput);
                    else if (UseSkiaFallback(HasNativeHelper))
                        await WindowsPdfConversionEngine.TextToPdfAsync(text, sourceExtension is ".md" or ".markdown", temporaryOutput, cancellationToken);
                    else
                    {
                        var html = Path.Combine(work, "document.html");
                        await File.WriteAllTextAsync(html, document.ToHtml(), cancellationToken);
                        await RunHelperAsync(["html-pdf", html, temporaryOutput], cancellationToken);
                    }
                }, cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(temporaryOutput) || new FileInfo(temporaryOutput).Length == 0)
                throw new IOException(ConversionLocalization.Get("转换未生成有效文件。"));
            Directory.CreateDirectory(outputDirectory);
            var output = Path.Combine(outputDirectory, "result." + extension);
            File.Move(temporaryOutput, output, true);
            return new(output, warnings.Distinct().ToArray());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(ConversionLocalization.Get("转换超时，请尝试更小或更简单的文件。"));
        }
        finally
        {
            if (Directory.Exists(work)) Directory.Delete(work, true);
        }
    }

    internal static void NormalizeDocxRelationships(string path)
    {
        // AppKit rejects package-absolute OOXML relationship targets, including
        // styles and images. Normalize only the temporary copy, never the source.
        using var zip = ZipFile.Open(path, ZipArchiveMode.Update);
        if (zip.GetEntry("_rels/.rels") == null) throw new InvalidDataException(ConversionLocalization.Get("Word 文档缺少根关系文件。"));
        foreach (var entry in zip.Entries.Where(entry => entry.FullName.EndsWith(".rels", StringComparison.Ordinal)).ToArray())
        {
            XDocument relationships;
            using (var stream = entry.Open()) relationships = XDocument.Load(stream);
            var directory = Path.GetDirectoryName(Path.GetDirectoryName(entry.FullName)!)?.Replace('\\', '/') ?? "";
            var baseUri = new Uri("https://package/" + (directory.Length == 0 ? "" : directory + "/"));
            var changed = false;
            foreach (var relationship in relationships.Root!.Elements())
            {
                var target = relationship.Attribute("Target");
                if (target?.Value.StartsWith('/') == true && (string?)relationship.Attribute("TargetMode") != "External")
                {
                    target.Value = baseUri.MakeRelativeUri(new Uri("https://package" + target.Value)).OriginalString;
                    changed = true;
                }
            }
            if (!changed) continue;
            var name = entry.FullName;
            entry.Delete();
            using var output = zip.CreateEntry(name).Open();
            relationships.Save(output);
        }
    }

    internal static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        Encoding encoding = new UTF8Encoding(false, true);
        var skip = 0;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe, 0, 0 })) { encoding = new UTF32Encoding(false, true, true); skip = 4; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0, 0, 0xfe, 0xff })) { encoding = new UTF32Encoding(true, true, true); skip = 4; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })) { encoding = new UnicodeEncoding(false, true, true); skip = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xfe, 0xff })) { encoding = new UnicodeEncoding(true, true, true); skip = 2; }
        else if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) skip = 3;
        try
        {
            var text = encoding.GetString(bytes, skip, bytes.Length - skip);
            if (text.Contains('\0')) throw new InvalidDataException(ConversionLocalization.Get("文件包含二进制内容，无法作为文本转换。"));
            return text;
        }
        catch (DecoderFallbackException ex) { throw new InvalidDataException(ConversionLocalization.Get("无法解码文本，请先保存为 UTF-8 或带 BOM 的 Unicode 文本。"), ex); }
    }

    internal static string WrapLiteralText(string text)
    {
        var fenceLength = Math.Max(3, Regex.Matches(text, "`+").Select(m => m.Length + 1).DefaultIfEmpty(3).Max());
        var fence = new string('`', fenceLength);
        return fence + "\n" + text.Replace("\r\n", "\n").Replace('\r', '\n') + "\n" + fence;
    }

    internal Task<string> RunHelperAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken)
        => RunHelperAsync(arguments, cancellationToken, null);

    internal async Task<string> RunHelperAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        Action<double>? onProgress)
    {
        if (!File.Exists(_helperPath))
        {
            if (OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException(ConversionLocalization.Get("当前 Windows 版本暂不支持此转换操作。"));
            throw new FileNotFoundException(ConversionLocalization.Get("缺少内置转换组件，请重新安装应用。"), _helperPath);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        var info = new ProcessStartInfo(_helperPath) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        _configureHelper?.Invoke(info);
        info.Environment["MACEXPLORER_CONVERSION_LANGUAGE"] = CultureInfo.CurrentUICulture.Name;
        using var process = Process.Start(info) ?? throw new IOException(ConversionLocalization.Get("无法启动转换组件。"));
        using var trackedProcess = MacExplorer.PluginSdk.PluginChildProcesses.Track(process);
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var errors = new StringBuilder();
        var stderrTask = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(timeout.Token).ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith("PROGRESS ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 3 && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var done) &&
                        double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var total) && total > 0)
                    {
                        timeout.CancelAfter(_timeout);
                        onProgress?.Invoke(Math.Clamp(done * 100.0 / total, 0, 100));
                    }
                }
                else if (errors.Length < 8192)
                {
                    if (errors.Length > 0) errors.AppendLine();
                    errors.Append(line);
                }
            }
        }, CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(stdoutTask, stderrTask);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
            await process.WaitForExitAsync(CancellationToken.None);
            try { await Task.WhenAll(stdoutTask, stderrTask); } catch { }
            if (!cancellationToken.IsCancellationRequested) throw new TimeoutException(ConversionLocalization.Get("转换组件运行超时。"));
            throw;
        }
        var error = errors.ToString();
        if (process.ExitCode != 0) throw new IOException(string.IsNullOrWhiteSpace(error) ? ConversionLocalization.Get("转换组件执行失败。") : error.Trim());
        return await stdoutTask;
    }

    internal static (string Xml, ConversionImageSize Size) ReadSvg(string path)
    {
        using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var doc = XDocument.Load(reader);
        var root = doc.Root;
        if (root?.Name.LocalName != "svg") throw new InvalidDataException(ConversionLocalization.Get("无效的 SVG 文件。"));
        foreach (var element in root.DescendantsAndSelf())
        {
            if (element.Name.LocalName is "script" or "foreignObject") throw new InvalidDataException(ConversionLocalization.Get("SVG 包含不支持的脚本或嵌入网页。"));
            foreach (var attribute in element.Attributes())
                if (attribute.Name.LocalName == "href" && !attribute.Value.StartsWith('#') && !attribute.Value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(ConversionLocalization.Get("SVG 引用了外部资源，请先将资源嵌入文件。"));
        }
        var xml = doc.ToString();
        if (xml.Contains("@import", StringComparison.OrdinalIgnoreCase)
            || Regex.Matches(xml, @"url\(([^)]*)\)", RegexOptions.IgnoreCase)
                .Any(match => !match.Groups[1].Value.Trim().Trim('\'', '"').StartsWith('#')))
            throw new InvalidDataException(ConversionLocalization.Get("SVG 包含外部样式资源。"));
        var viewBox = ((string?)root.Attribute("viewBox") ?? "").Split([' ', ',', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
        double vw = 512, vh = 512;
        if (viewBox.Length == 4 && double.TryParse(viewBox[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedWidth)
            && double.TryParse(viewBox[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedHeight) && parsedWidth > 0 && parsedHeight > 0)
        { vw = parsedWidth; vh = parsedHeight; }
        var width = SvgLength((string?)root.Attribute("width"));
        var height = SvgLength((string?)root.Attribute("height"));
        width ??= height.HasValue ? height * vw / vh : vw;
        height ??= width * vh / vw;
        if (!double.IsFinite(width.Value) || !double.IsFinite(height.Value) || width > int.MaxValue || height > int.MaxValue)
            throw new InvalidDataException(ConversionLocalization.Get("SVG 尺寸无效。"));
        root.SetAttributeValue("width", width.Value.ToString(CultureInfo.InvariantCulture));
        root.SetAttributeValue("height", height.Value.ToString(CultureInfo.InvariantCulture));
        return (doc.ToString(), new(Math.Max(1, (int)Math.Ceiling(width.Value)), Math.Max(1, (int)Math.Ceiling(height.Value))));
    }

    private static double? SvgLength(string? value)
    {
        if (value == null) return null;
        var match = Regex.Match(value.Trim(), @"^([0-9]*\.?[0-9]+)(px|pt|pc|in|cm|mm)?$", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        var length = double.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * (match.Groups[2].Value.ToLowerInvariant() switch
        { "pt" => 96d / 72, "pc" => 16, "in" => 96, "cm" => 96 / 2.54, "mm" => 96 / 25.4, _ => 1 });
        return length > 0 ? length : null;
    }

    internal static void RenderSvg(string input, string output, ConversionImageSize size, bool jpeg = false, int quality = 90)
    {
        size.Validate();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(ReadSvg(input).Xml));
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var document = Svg.SvgDocument.Open<Svg.SvgDocument>(reader)
            ?? throw new InvalidDataException(ConversionLocalization.Get("无法渲染 SVG。"));
        SanitizeSelfReferentialColors(document);
        using var svg = new SKSvg();
        svg.Settings.EnableJavaScript = false;
        svg.Settings.EnableExternalJavaScript = false;
        svg.FromSvgDocument(document);
        var picture = svg.Picture ?? throw new InvalidDataException(ConversionLocalization.Get("无法渲染 SVG。"));
        var bounds = picture.CullRect;
        if (bounds.Width <= 0 || bounds.Height <= 0) throw new InvalidDataException(ConversionLocalization.Get("SVG 画布为空。"));
        using var surface = SKSurface.Create(new SKImageInfo(size.Width, size.Height)) ?? throw new IOException(ConversionLocalization.Get("无法创建图像。"));
        surface.Canvas.Clear(jpeg ? SKColors.White : SKColors.Transparent);
        surface.Canvas.Scale(size.Width / bounds.Width, size.Height / bounds.Height);
        surface.Canvas.Translate(-bounds.Left, -bounds.Top);
        surface.Canvas.DrawPicture(picture);
        using var image = surface.Snapshot();
        using var data = image.Encode(jpeg ? SKEncodedImageFormat.Jpeg : SKEncodedImageFormat.Png, jpeg ? Math.Clamp(quality, 10, 100) : 100);
        using var file = File.Create(output);
        data.SaveTo(file);
    }

    private static void SanitizeSelfReferentialColors(Svg.SvgDocument document)
    {
        var stack = new Stack<Svg.SvgElement>();
        stack.Push(document);
        while (stack.Count > 0)
        {
            var element = stack.Pop();
            if (element.TryGetAttribute("color", out var rawColor) && !string.IsNullOrWhiteSpace(rawColor))
            {
                var trimmed = rawColor.AsSpan().Trim();
                const string important = "!important";
                if (trimmed.EndsWith(important, StringComparison.OrdinalIgnoreCase))
                    trimmed = trimmed[..^important.Length].TrimEnd();
                if (trimmed.Equals("currentColor", StringComparison.OrdinalIgnoreCase))
                    element.Color = Svg.SvgPaintServer.Inherit;
            }
            foreach (var child in element.Children)
                stack.Push(child);
        }
    }
}
