using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using S = DocumentFormat.OpenXml.Spreadsheet;

namespace MacExplorer.Services.Impl;

internal static class SpreadsheetConversionEngine
{
    internal static bool IsSpreadsheetExtension(string ext)
        => ext is ".xlsx" or ".csv" or ".tsv";

    internal static async Task<FileConversionResult> ConvertAsync(
        FileConversionService service,
        FileConversionRequest request,
        string outputDirectory,
        string work,
        List<string> warnings,
        CancellationToken token)
    {
        var sourceExt = Path.GetExtension(request.SourcePath).ToLowerInvariant();
        var options = request.Options;
        Directory.CreateDirectory(outputDirectory);

        if (sourceExt == ".xlsx")
        {
            var sheets = await Task.Run(() => ReadXlsxSheets(request.SourcePath, token), token);
            if (sheets.Count == 0)
                throw new InvalidDataException(ConversionLocalization.Get("Excel 工作簿不包含可读取的工作表。"));

            var exportAll = options?.ExportAllSheets == true && sheets.Count > 1;
            var targets = exportAll ? sheets : [sheets[0]];
            if (!exportAll && sheets.Count > 1)
                warnings.Add(ConversionLocalization.Get("工作簿包含 {0} 个工作表，本次仅导出了首个工作表「{1}」。", sheets.Count, sheets[0].Name));

            var ext = request.Format switch
            {
                FileConversionFormat.Csv => "csv",
                FileConversionFormat.Tsv => "tsv",
                FileConversionFormat.Json => "json",
                _ => throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"))
            };
            var baseName = Path.GetFileNameWithoutExtension(request.SourcePath);
            var useSubfolder = options?.OutputToSubfolder == true || targets.Count > 1;
            var subDir = useSubfolder ? $"{baseName}_{ext.ToUpperInvariant()}" : null;
            var outputs = new List<ConversionOutputFile>(targets.Count);

            for (var i = 0; i < targets.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var (sheetName, rows) = targets[i];
                var safeSheet = SanitizeFileName(sheetName, $"Sheet{i + 1}");
                var outName = targets.Count == 1 ? $"{baseName}.{ext}" : $"{safeSheet}.{ext}";
                var outPath = Path.Combine(outputDirectory, targets.Count == 1 ? $"result.{ext}" : $"{i:D3}_{safeSheet}.{ext}");
                var content = request.Format switch
                {
                    FileConversionFormat.Csv => FormatDelimited(rows, ','),
                    FileConversionFormat.Tsv => FormatDelimited(rows, '\t'),
                    FileConversionFormat.Json => FormatRowsAsJson(rows),
                    _ => ""
                };
                await File.WriteAllTextAsync(outPath, content, new UTF8Encoding(false), token);
                outputs.Add(new ConversionOutputFile(outPath, outName, subDir));
            }
            return new FileConversionResult(outputs[0].Path, warnings.Distinct().ToArray())
            {
                OutputFiles = outputs,
                OutputSubdirectory = subDir
            };
        }

        if (sourceExt is ".csv" or ".tsv")
        {
            var text = await StructuredTextConversionEngine.ReadTextAutoAsync(service, request.SourcePath, work, token);
            var delimiter = sourceExt == ".tsv" ? '\t' : DetectDelimiter(text);
            var rows = ParseDelimited(text, delimiter);
            if (request.Format == FileConversionFormat.Xlsx)
            {
                var outPath = Path.Combine(outputDirectory, "result.xlsx");
                await Task.Run(() => WriteXlsx(rows, outPath, Path.GetFileNameWithoutExtension(request.SourcePath), token), token);
                return new FileConversionResult(outPath, warnings.Distinct().ToArray());
            }
            if (request.Format == FileConversionFormat.Json)
            {
                var outPath = Path.Combine(outputDirectory, "result.json");
                await File.WriteAllTextAsync(outPath, FormatRowsAsJson(rows), new UTF8Encoding(false), token);
                return new FileConversionResult(outPath, warnings.Distinct().ToArray());
            }
            if (request.Format is FileConversionFormat.Csv or FileConversionFormat.Tsv)
            {
                var outExt = request.Format == FileConversionFormat.Tsv ? "tsv" : "csv";
                var outPath = Path.Combine(outputDirectory, "result." + outExt);
                await File.WriteAllTextAsync(outPath, FormatDelimited(rows, request.Format == FileConversionFormat.Tsv ? '\t' : ','), new UTF8Encoding(false), token);
                return new FileConversionResult(outPath, warnings.Distinct().ToArray());
            }
        }

        throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"));
    }

    private static List<(string Name, List<List<string>> Rows)> ReadXlsxSheets(string path, CancellationToken token)
    {
        var result = new List<(string, List<List<string>>)>();
        using var document = SpreadsheetDocument.Open(path, false);
        var wbPart = document.WorkbookPart ?? throw new InvalidDataException(ConversionLocalization.Get("Excel 文件损坏或格式无效。"));
        var sharedStrings = wbPart.SharedStringTablePart?.SharedStringTable?.Elements<S.SharedStringItem>()
            .Select(item => item.InnerText).ToArray() ?? [];

        foreach (var sheet in wbPart.Workbook.Descendants<S.Sheet>())
        {
            token.ThrowIfCancellationRequested();
            if (sheet.Id?.Value is not { } relId) continue;
            if (wbPart.GetPartById(relId) is not WorksheetPart wsPart) continue;
            var rows = new List<List<string>>();
            var sheetData = wsPart.Worksheet.GetFirstChild<S.SheetData>();
            if (sheetData != null)
            {
                foreach (var row in sheetData.Elements<S.Row>())
                {
                    token.ThrowIfCancellationRequested();
                    var values = new List<string>();
                    foreach (var cell in row.Elements<S.Cell>())
                    {
                        var colIndex = GetColumnIndex(cell.CellReference?.Value);
                        if (colIndex >= 0)
                        {
                            while (values.Count < colIndex) values.Add("");
                        }
                        values.Add(ReadCellValue(cell, sharedStrings));
                    }
                    rows.Add(values);
                }
            }
            result.Add((sheet.Name?.Value ?? $"Sheet{result.Count + 1}", rows));
        }
        return result;
    }

    private static string ReadCellValue(S.Cell cell, string[] sharedStrings)
    {
        var raw = cell.CellValue?.Text ?? cell.InnerText ?? "";
        if (cell.DataType == null) return raw;
        if (cell.DataType.Value == S.CellValues.SharedString)
            return int.TryParse(raw, out var idx) && idx >= 0 && idx < sharedStrings.Length ? sharedStrings[idx] : raw;
        if (cell.DataType.Value == S.CellValues.InlineString)
            return cell.InlineString?.InnerText ?? raw;
        if (cell.DataType.Value == S.CellValues.Boolean)
            return raw == "1" ? "true" : "false";
        return raw;
    }

    private static int GetColumnIndex(string? cellReference)
    {
        if (string.IsNullOrEmpty(cellReference)) return -1;
        var col = 0;
        var hasLetter = false;
        foreach (var ch in cellReference)
        {
            if (ch is >= 'A' and <= 'Z') { col = col * 26 + (ch - 'A' + 1); hasLetter = true; }
            else if (ch is >= 'a' and <= 'z') { col = col * 26 + (ch - 'a' + 1); hasLetter = true; }
            else break;
        }
        return hasLetter ? col - 1 : -1;
    }

    private static void WriteXlsx(List<List<string>> rows, string outputPath, string sheetTitle, CancellationToken token)
    {
        using var document = SpreadsheetDocument.Create(outputPath, SpreadsheetDocumentType.Workbook);
        var wbPart = document.AddWorkbookPart();
        wbPart.Workbook = new S.Workbook();
        var wsPart = wbPart.AddNewPart<WorksheetPart>();
        var sheetData = new S.SheetData();
        wsPart.Worksheet = new S.Worksheet(sheetData);

        var sheets = wbPart.Workbook.AppendChild(new S.Sheets());
        var cleanTitle = SanitizeSheetName(sheetTitle);
        sheets.Append(new S.Sheet { Id = wbPart.GetIdOfPart(wsPart), SheetId = 1, Name = cleanTitle });

        uint rowIndex = 1;
        foreach (var rowValues in rows)
        {
            token.ThrowIfCancellationRequested();
            var row = new S.Row { RowIndex = rowIndex };
            for (var c = 0; c < rowValues.Count; c++)
            {
                var text = rowValues[c] ?? "";
                var cell = new S.Cell { CellReference = ColumnName(c) + rowIndex };
                if (rowIndex > 1 && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) && double.IsFinite(num))
                {
                    cell.DataType = S.CellValues.Number;
                    cell.CellValue = new S.CellValue(num.ToString(CultureInfo.InvariantCulture));
                }
                else
                {
                    cell.DataType = S.CellValues.InlineString;
                    cell.InlineString = new S.InlineString(new S.Text(text) { Space = SpaceProcessingModeValues.Preserve });
                }
                row.Append(cell);
            }
            sheetData.Append(row);
            rowIndex++;
        }
        wbPart.Workbook.Save();
    }

    private static string ColumnName(int zeroBasedIndex)
    {
        var sb = new StringBuilder();
        var n = zeroBasedIndex + 1;
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + (n % 26)));
            n /= 26;
        }
        return sb.ToString();
    }

    private static string SanitizeSheetName(string name)
    {
        var invalid = new[] { ':', '\\', '/', '?', '*', '[', ']' };
        var cleaned = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        if (cleaned.Length == 0) cleaned = "Sheet1";
        return cleaned.Length > 31 ? cleaned[..31] : cleaned;
    }

    private static string SanitizeFileName(string name, string fallback)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(c => invalid.Contains(c) || c is '/' or '\\' ? '_' : c).ToArray()).Trim();
        return cleaned.Length == 0 || cleaned is "." or ".." ? fallback : cleaned;
    }

    private static char DetectDelimiter(string text)
    {
        var firstLine = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        var tabs = firstLine.Count(c => c == '\t');
        var commas = firstLine.Count(c => c == ',');
        return tabs > commas ? '\t' : ',';
    }

    internal static List<List<string>> ParseDelimited(string text, char delimiter)
    {
        var rows = new List<List<string>>();
        var currentRow = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(ch);
            }
            else
            {
                if (ch == '"' && field.Length == 0) inQuotes = true;
                else if (ch == delimiter) { currentRow.Add(field.ToString()); field.Clear(); }
                else if (ch is '\r' or '\n')
                {
                    if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                    currentRow.Add(field.ToString());
                    field.Clear();
                    rows.Add(currentRow);
                    currentRow = new List<string>();
                }
                else field.Append(ch);
            }
        }
        if (field.Length > 0 || currentRow.Count > 0)
        {
            currentRow.Add(field.ToString());
            rows.Add(currentRow);
        }
        return rows;
    }

    private static string FormatDelimited(List<List<string>> rows, char delimiter)
    {
        var sb = new StringBuilder();
        foreach (var row in rows)
        {
            for (var i = 0; i < row.Count; i++)
            {
                if (i > 0) sb.Append(delimiter);
                var val = row[i] ?? "";
                if (val.Contains(delimiter) || val.Contains('"') || val.Contains('\n') || val.Contains('\r'))
                {
                    sb.Append('"').Append(val.Replace("\"", "\"\"")).Append('"');
                }
                else sb.Append(val);
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private static string FormatRowsAsJson(List<List<string>> rows)
    {
        var array = new JsonArray();
        if (rows.Count > 0)
        {
            var headers = rows[0].Select((h, idx) => string.IsNullOrWhiteSpace(h) ? $"column_{idx + 1}" : h.Trim()).ToArray();
            if (rows.Count == 1)
            {
                var obj = new JsonObject();
                for (var c = 0; c < headers.Length; c++) obj[headers[c]] = rows[0][c];
                array.Add((JsonNode)obj);
            }
            else
            {
                for (var r = 1; r < rows.Count; r++)
                {
                    var row = rows[r];
                    if (row.All(string.IsNullOrEmpty)) continue;
                    var obj = new JsonObject();
                    var count = Math.Max(headers.Length, row.Count);
                    for (var c = 0; c < count; c++)
                    {
                        var key = c < headers.Length ? headers[c] : $"column_{c + 1}";
                        var val = c < row.Count ? row[c] : "";
                        obj[key] = ParseScalarJson(val);
                    }
                    array.Add((JsonNode)obj);
                }
            }
        }
        return array.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
    }

    private static JsonNode ParseScalarJson(string val)
    {
        if (bool.TryParse(val, out var b)) return JsonValue.Create(b)!;
        if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l)!;
        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)) return JsonValue.Create(d)!;
        return JsonValue.Create(val)!;
    }
}
