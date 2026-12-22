using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Markdown;

namespace MacExplorer.Services.Preview;

/// <summary>
/// Single source of truth for classifying previewable files across SuperPreview, InfoPanel, Gallery, and ContentMatch.
/// </summary>
internal static class PreviewFileClassifier
{
    private static readonly HashSet<string> DocumentExtensions = new(StringComparer.Ordinal)
    {
        ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx",
        ".odt", ".ods", ".odp", ".pages", ".numbers", ".key", ".rtf"
    };

    private static readonly HashSet<string> TransparentImageExtensions = new(StringComparer.Ordinal)
    {
        ".png", ".ico", ".svg", ".svgz", ".webp", ".gif", ".icns", ".tif", ".tiff"
    };

    public static string GetExtension(FileSystemEntry entry)
        => PreviewExtensionHelper.NormalizeFromFileName(entry.Name);

    public static string GetExtension(string fileNameOrPath)
        => PreviewExtensionHelper.NormalizeFromFileName(fileNameOrPath);

    public static bool IsPdf(string extension)
        => string.Equals(extension, ".pdf", StringComparison.Ordinal);

    public static bool IsDocument(string extension)
        => DocumentExtensions.Contains(extension);

    public static bool IsMindMap(string extension)
        => MindMapReader.Supports(extension);

    public static bool IsEmbeddedMindMapThumb(string extension)
        => string.Equals(extension, ".emmx", StringComparison.Ordinal);

    public static bool IsMarkdown(FileSystemEntry entry)
        => MarkdownDocument.IsMarkdown(entry.Name);

    public static bool IsDiff(FileSystemEntry entry)
        => DiffPreviewDocument.IsDiff(entry.Name);

    public static bool IsText(FileSystemEntry entry)
        => TextFileTypes.IsText(entry.Name);

    public static bool IsVideo(FileSystemEntry entry)
        => FileIconResolver.ResolveIconKey(GetExtension(entry), entry.Name) == "file-video";

    public static bool IsAudio(FileSystemEntry entry)
        => FileIconResolver.ResolveIconKey(GetExtension(entry), entry.Name) == "file-audio";

    public static bool IsImage(FileSystemEntry entry)
        => FileIconResolver.ResolveIconKey(GetExtension(entry), entry.Name) == "file-image";

    public static bool IsTransparentImage(string extension)
        => TransparentImageExtensions.Contains(extension);

    public static NativePreviewCategory GetNativeCategory(FileSystemEntry entry, string extension)
    {
        if (IsPdf(extension)) return NativePreviewCategory.Pdf;
        if (IsDocument(extension)) return NativePreviewCategory.Document;
        if (IsVideo(entry)) return NativePreviewCategory.Video;
        if (IsAudio(entry)) return NativePreviewCategory.Audio;
        return NativePreviewCategory.Other;
    }
}
