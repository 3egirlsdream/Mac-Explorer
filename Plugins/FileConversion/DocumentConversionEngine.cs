using System.Text;
using System.Text.RegularExpressions;
using DocumentFormat.OpenXml.Packaging;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace MacExplorer.Services.Impl;

internal static class DocumentConversionEngine
{
    internal static readonly HashSet<string> RichDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".rtf", ".odt", ".html", ".htm", ".webarchive"
    };

    internal static bool IsRichDocumentExtension(string ext) => RichDocumentExtensions.Contains(ext);

    internal static async Task ConvertDocxToTextOrMarkdownAsync(
        string docxPath,
        string outputPath,
        bool asMarkdown,
        CancellationToken token)
    {
        var content = await Task.Run(() => ExtractDocx(docxPath, asMarkdown, token), token);
        await File.WriteAllTextAsync(outputPath, content, new UTF8Encoding(false), token);
    }

    internal static async Task ConvertMarkdownToStandaloneHtmlAsync(
        string sourcePath,
        string work,
        string outputPath,
        List<string> warnings,
        CancellationToken token)
    {
        var text = FileConversionService.ReadText(sourcePath);
        var document = new MarkdownConversionDocument(text, sourcePath, work, warnings, token);
        var html = document.ToHtml();
        // Inline staged local images as data URIs so the standalone HTML file opens offline anywhere.
        html = Regex.Replace(html, @"src=""(image-[a-f0-9]+\.png)""", match =>
        {
            var imgPath = Path.Combine(work, match.Groups[1].Value);
            if (!File.Exists(imgPath)) return match.Value;
            var base64 = Convert.ToBase64String(File.ReadAllBytes(imgPath));
            return $"src=\"data:image/png;base64,{base64}\"";
        });
        await File.WriteAllTextAsync(outputPath, html, new UTF8Encoding(false), token);
    }

    internal static async Task ConvertRichDocumentAsync(
        FileConversionService service,
        string sourcePath,
        FileConversionFormat targetFormat,
        string outputPath,
        CancellationToken token)
    {
        var sourceExt = Path.GetExtension(sourcePath).ToLowerInvariant();
        if (targetFormat == FileConversionFormat.Pdf && sourceExt is ".html" or ".htm")
        {
            await service.RunHelperAsync(["html-pdf", sourcePath, outputPath], token);
            return;
        }
        var target = targetFormat switch
        {
            FileConversionFormat.Pdf => "pdf",
            FileConversionFormat.Docx => "docx",
            FileConversionFormat.Txt => "txt",
            _ => throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"))
        };
        await service.RunHelperAsync(["rich-convert", sourcePath, outputPath, target], token);
    }

    private static string ExtractDocx(string path, bool asMarkdown, CancellationToken token)
    {
        using var doc = WordprocessingDocument.Open(path, false);
        var body = doc.MainDocumentPart?.Document?.Body
            ?? throw new InvalidDataException(ConversionLocalization.Get("Word 文档缺少正文。"));
        var hyperlinks = doc.MainDocumentPart.HyperlinkRelationships
            .ToDictionary(r => r.Id, r => r.Uri?.ToString() ?? "", StringComparer.Ordinal);

        var sb = new StringBuilder();
        foreach (var child in body.ChildElements)
        {
            token.ThrowIfCancellationRequested();
            if (child is W.Paragraph paragraph)
            {
                var line = FormatParagraph(paragraph, hyperlinks, asMarkdown);
                if (!string.IsNullOrWhiteSpace(line))
                {
                    if (sb.Length > 0) sb.Append("\n\n");
                    sb.Append(line);
                }
            }
            else if (child is W.Table table)
            {
                var tableText = FormatTable(table, hyperlinks, asMarkdown);
                if (!string.IsNullOrWhiteSpace(tableText))
                {
                    if (sb.Length > 0) sb.Append("\n\n");
                    sb.Append(tableText);
                }
            }
        }
        return sb.Append('\n').ToString();
    }

    private static string FormatParagraph(W.Paragraph paragraph, Dictionary<string, string> hyperlinks, bool asMarkdown)
    {
        var content = new StringBuilder();
        foreach (var element in paragraph.ChildElements)
        {
            if (element is W.Run run) content.Append(FormatRun(run, asMarkdown));
            else if (element is W.Hyperlink link)
            {
                var label = string.Concat(link.Elements<W.Run>().Select(r => r.InnerText));
                if (asMarkdown && link.Id?.Value is { } id && hyperlinks.TryGetValue(id, out var uri) && uri.Length > 0)
                    content.Append('[').Append(label).Append("](").Append(uri).Append(')');
                else
                    content.Append(label);
            }
        }
        var text = content.ToString().Trim();
        if (text.Length == 0) return "";
        if (!asMarkdown) return text;

        var styleId = paragraph.ParagraphProperties?.ParagraphStyleId?.Val?.Value ?? "";
        var headingLevel = ParseHeadingLevel(styleId);
        if (headingLevel > 0)
            return new string('#', Math.Clamp(headingLevel, 1, 6)) + " " + text;

        if (paragraph.ParagraphProperties?.NumberingProperties != null)
        {
            var level = (int)(paragraph.ParagraphProperties.NumberingProperties.NumberingLevelReference?.Val?.Value ?? 0);
            var indent = new string(' ', Math.Clamp(level, 0, 5) * 2);
            return $"{indent}- {text}";
        }
        return text;
    }

    private static int ParseHeadingLevel(string styleId)
    {
        if (styleId.StartsWith("Heading", StringComparison.OrdinalIgnoreCase) && int.TryParse(styleId[7..], out var lvl))
            return lvl;
        if (styleId.Equals("Title", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    private static string FormatRun(W.Run run, bool asMarkdown)
    {
        var sb = new StringBuilder();
        foreach (var child in run.ChildElements)
        {
            if (child is W.Text text) sb.Append(text.Text);
            else if (child is W.TabChar) sb.Append('\t');
            else if (child is W.Break) sb.Append('\n');
        }
        var value = sb.ToString();
        if (!asMarkdown || string.IsNullOrWhiteSpace(value)) return value;
        var props = run.RunProperties;
        if (props == null) return value;
        var bold = props.Bold != null && (props.Bold.Val == null || props.Bold.Val.Value);
        var italic = props.Italic != null && (props.Italic.Val == null || props.Italic.Val.Value);
        var mono = props.RunFonts?.Ascii?.Value is { } font
            && (font.Contains("Mono", StringComparison.OrdinalIgnoreCase) || font.Contains("Courier", StringComparison.OrdinalIgnoreCase) || font.Contains("Consolas", StringComparison.OrdinalIgnoreCase));
        if (mono && !value.Contains('`')) value = $"`{value}`";
        if (bold && italic) value = $"***{value}***";
        else if (bold) value = $"**{value}**";
        else if (italic) value = $"*{value}*";
        return value;
    }

    private static string FormatTable(W.Table table, Dictionary<string, string> hyperlinks, bool asMarkdown)
    {
        var rows = new List<List<string>>();
        foreach (var tr in table.Elements<W.TableRow>())
        {
            var cells = new List<string>();
            foreach (var tc in tr.Elements<W.TableCell>())
            {
                var cellText = string.Join(" ", tc.Elements<W.Paragraph>()
                    .Select(p => FormatParagraph(p, hyperlinks, false))
                    .Where(s => s.Length > 0));
                cells.Add(cellText.Replace("|", "\\|"));
            }
            if (cells.Count > 0) rows.Add(cells);
        }
        if (rows.Count == 0) return "";
        if (!asMarkdown)
            return string.Join("\n", rows.Select(r => string.Join("\t", r)));

        var cols = rows.Max(r => r.Count);
        var sb = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            sb.Append('|');
            for (var c = 0; c < cols; c++)
                sb.Append(' ').Append(c < rows[r].Count ? rows[r][c] : "").Append(" |");
            sb.Append('\n');
            if (r == 0)
            {
                sb.Append('|');
                for (var c = 0; c < cols; c++) sb.Append(" --- |");
                sb.Append('\n');
            }
        }
        return sb.ToString().TrimEnd();
    }
}
