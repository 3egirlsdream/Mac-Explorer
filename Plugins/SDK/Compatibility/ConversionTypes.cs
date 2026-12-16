namespace MacExplorer.Services;

public enum FileConversionFormat
{
    Docx,
    Pdf,
    Png,
    Jpg,
    Webp,
    Heic,
    Tiff,
    Ico,
    Icns,
    ImagesToPdf,
    PdfMerge,
    PdfCompress,
    PdfToPng,
    PdfToJpg,
    PdfToTxt,
    PdfToMarkdown,
    Html,
    Markdown,
    Txt,
    Xlsx,
    Csv,
    Tsv,
    Json,
    Yaml,
    Xml,
    Utf8,
    Mp4,
    M4a,
    Wav,
    Gif,
    VideoFramePng
}

public enum ConversionCategory
{
    Image,
    Pdf,
    Document,
    Spreadsheet,
    StructuredText,
    Text,
    Video,
    Audio
}

public record ConversionImageSize(int Width, int Height)
{
    public void Validate()
    {
        if (Width is < 1 or > 8192 || Height is < 1 or > 8192 || (long)Width * Height > 32_000_000)
            throw new InvalidOperationException(System.Globalization.CultureInfo.CurrentUICulture.Name.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                ? "Dimensions must be 1–8192 pixels, with no more than 32 million pixels in total."
                : "尺寸须在 1–8192 像素之间，且总像素不超过 3200 万。");
    }
}

public sealed record ConversionOptions
{
    public int? Quality { get; init; }
    public string? ResizeMode { get; init; }
    public int? ScalePercent { get; init; }
    public int? MaxEdge { get; init; }
    public bool StripMetadata { get; init; }
    public string? PageRange { get; init; }
    public int? PdfDpi { get; init; }
    public string? PdfCompressionLevel { get; init; }
    public bool EnableOcr { get; init; }
    public string? PdfPageLayout { get; init; }
    public string[]? OrderedSourcePaths { get; init; }
    public bool ExportAllSheets { get; init; }
    public bool NormalizeLineEndings { get; init; }
    public string? VideoPreset { get; init; }
    public string? VideoCodec { get; init; }
    public int? GifFps { get; init; }
    public int? GifMaxWidth { get; init; }
    public int? GifMaxSeconds { get; init; }
    public int? AudioBitrateKbps { get; init; }
    public bool OutputToSubfolder { get; init; }
}

public record FileConversionRequest(string SourcePath, FileConversionFormat Format, ConversionImageSize? ImageSize = null)
{
    public ConversionOptions? Options { get; init; }
    public IReadOnlyList<string>? SourcePaths { get; init; }
}

public record FileConversionResult(string OutputPath, IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<ConversionOutputFile>? OutputFiles { get; init; }
    public string? OutputSubdirectory { get; init; }
}

public sealed record ConversionOutputFile(string Path, string SuggestedName, string? Subdirectory = null);

public interface IFileConversionService
{
    IReadOnlyList<FileConversionFormat> GetAvailableFormats(string path);
    Task<ConversionImageSize> GetImageSizeAsync(string path, CancellationToken cancellationToken = default);
    Task<FileConversionResult> ConvertAsync(FileConversionRequest request, CancellationToken cancellationToken = default);
}
