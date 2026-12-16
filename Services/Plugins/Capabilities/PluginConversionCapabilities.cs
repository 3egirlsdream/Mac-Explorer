using System.Text.Json;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services.Plugins.Capabilities;

/// <summary>
/// Exposes the host's native image, PDF, document, spreadsheet, structured-text and media pipelines
/// as standard Wasm Host APIs (`image.*`, `pdf.*`, `document.*`, `media.*`), enabling the portable
/// FileConversion Wasm plugin to run identically across any host implementing this capability set.
/// </summary>
internal sealed class PluginConversionCapabilities
{
    private readonly FileConversionService _service;

    public PluginConversionCapabilities(Action<System.Diagnostics.ProcessStartInfo>? configureHelper = null)
        => _service = new FileConversionService(configureHelper);

    public async Task<JsonElement> DispatchAsync(
        string op,
        JsonElement payload,
        Func<string, bool, string> resolveVirtualPath,
        Func<string, string> toWorkVirtualPath,
        string workDirectory,
        CancellationToken token)
    {
        var language = GetString(payload, "culture") ?? "zh-CN";
        var previousCulture = System.Globalization.CultureInfo.CurrentUICulture;
        try { System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(language); } catch { }
        try
        {
            return await DispatchLocalizedAsync(op, payload, resolveVirtualPath, toWorkVirtualPath, workDirectory, token).ConfigureAwait(false);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = previousCulture;
        }
    }

    private async Task<JsonElement> DispatchLocalizedAsync(
        string op,
        JsonElement payload,
        Func<string, bool, string> resolveVirtualPath,
        Func<string, string> toWorkVirtualPath,
        string workDirectory,
        CancellationToken token)
    {

        switch (op)
        {
            case "image.info":
            {
                var input = resolveVirtualPath(RequireString(payload, "path"), false);
                var size = await _service.GetImageSizeAsync(input, token).ConfigureAwait(false);
                return MakeJson(w =>
                {
                    w.WriteStartObject();
                    w.WriteNumber("width", size.Width);
                    w.WriteNumber("height", size.Height);
                    w.WriteEndObject();
                });
            }
            case "image.convert":
            case "pdf.toImages":
            case "pdf.toText":
            case "pdf.compress":
            case "document.convert":
            case "media.convert":
            {
                var input = resolveVirtualPath(RequireString(payload, "input"), false);
                var formatName = RequireString(payload, "format");
                if (!Enum.TryParse<FileConversionFormat>(formatName, ignoreCase: true, out var format))
                    throw new InvalidDataException($"不支持的转换格式：{formatName}");

                ConversionImageSize? explicitSize = null;
                if (payload.TryGetProperty("width", out var wEl) && payload.TryGetProperty("height", out var hEl) &&
                    wEl.ValueKind == JsonValueKind.Number && hEl.ValueKind == JsonValueKind.Number)
                {
                    explicitSize = new ConversionImageSize(wEl.GetInt32(), hEl.GetInt32());
                    explicitSize.Validate();
                }

                var options = ParseOptions(payload, resolveVirtualPath);
                var outSubdir = GetString(payload, "workSubdir") ?? Guid.NewGuid().ToString("N");
                var outDir = resolveVirtualPath("/work/" + outSubdir.Trim('/'), true);
                Directory.CreateDirectory(outDir);

                var res = await _service.ConvertAsync(
                    new FileConversionRequest(input, format, explicitSize) { Options = options },
                    outDir, token).ConfigureAwait(false);

                return SerializeConversionResult(res, toWorkVirtualPath);
            }
            case "pdf.merge":
            case "pdf.fromImages":
            {
                if (!payload.TryGetProperty("inputs", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("缺少 inputs 文件列表。");
                var inputs = new List<string>();
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } vp)
                        inputs.Add(resolveVirtualPath(vp, false));
                }
                if (inputs.Count == 0) throw new InvalidDataException("输入文件列表为空。");

                var format = op == "pdf.merge" ? FileConversionFormat.PdfMerge : FileConversionFormat.ImagesToPdf;
                var options = ParseOptions(payload, resolveVirtualPath);
                var outSubdir = GetString(payload, "workSubdir") ?? Guid.NewGuid().ToString("N");
                var outDir = resolveVirtualPath("/work/" + outSubdir.Trim('/'), true);
                Directory.CreateDirectory(outDir);

                var res = await _service.ConvertAsync(
                    new FileConversionRequest(inputs[0], format) { Options = options, SourcePaths = inputs },
                    outDir, token).ConfigureAwait(false);

                return SerializeConversionResult(res, toWorkVirtualPath);
            }
            default:
                throw new InvalidOperationException($"未知的转换宿主操作：{op}");
        }
    }

    private static ConversionOptions? ParseOptions(JsonElement payload, Func<string, bool, string> resolveVirtualPath)
    {
        if (!payload.TryGetProperty("options", out var o) || o.ValueKind != JsonValueKind.Object)
            return null;

        int? IntOrNull(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
        string? StrOrNull(string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        bool BoolOr(string name, bool def) => o.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : def;

        string[]? ordered = null;
        if (o.TryGetProperty("orderedSourcePaths", out var ordEl) && ordEl.ValueKind == JsonValueKind.Array)
        {
            var list = new List<string>();
            foreach (var item in ordEl.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s)
                {
                    list.Add(s.StartsWith('/') ? TryResolve(s, resolveVirtualPath) : s);
                }
            }
            if (list.Count > 0) ordered = list.ToArray();
        }

        return new ConversionOptions
        {
            Quality = IntOrNull("quality"),
            ResizeMode = StrOrNull("resizeMode"),
            ScalePercent = IntOrNull("scalePercent"),
            MaxEdge = IntOrNull("maxEdge"),
            StripMetadata = BoolOr("stripMetadata", false),
            PageRange = StrOrNull("pageRange"),
            PdfDpi = IntOrNull("pdfDpi"),
            PdfCompressionLevel = StrOrNull("pdfCompressionLevel"),
            EnableOcr = BoolOr("enableOcr", false),
            PdfPageLayout = StrOrNull("pdfPageLayout"),
            OrderedSourcePaths = ordered,
            ExportAllSheets = BoolOr("exportAllSheets", false),
            NormalizeLineEndings = BoolOr("normalizeLineEndings", false),
            VideoPreset = StrOrNull("videoPreset"),
            VideoCodec = StrOrNull("videoCodec"),
            GifFps = IntOrNull("gifFps"),
            GifMaxWidth = IntOrNull("gifMaxWidth"),
            GifMaxSeconds = IntOrNull("gifMaxSeconds"),
            AudioBitrateKbps = IntOrNull("audioBitrateKbps"),
            OutputToSubfolder = BoolOr("outputToSubfolder", false)
        };
    }

    private static string TryResolve(string path, Func<string, bool, string> resolveVirtualPath)
    {
        if (path.StartsWith("/in/", StringComparison.Ordinal) ||
            path.StartsWith("/work/", StringComparison.Ordinal) ||
            path.StartsWith("/data/", StringComparison.Ordinal))
            return resolveVirtualPath(path, false);
        return path;
    }

    private static JsonElement SerializeConversionResult(FileConversionResult res, Func<string, string> toWorkVirtualPath) =>
        MakeJson(w =>
        {
            w.WriteStartObject();
            w.WriteString("outputPath", toWorkVirtualPath(res.OutputPath));
            if (res.OutputSubdirectory != null)
                w.WriteString("outputSubdirectory", res.OutputSubdirectory);
            w.WritePropertyName("outputFiles");
            w.WriteStartArray();
            if (res.OutputFiles != null)
            {
                foreach (var f in res.OutputFiles)
                {
                    w.WriteStartObject();
                    w.WriteString("path", toWorkVirtualPath(f.Path));
                    w.WriteString("suggestedName", f.SuggestedName);
                    if (f.Subdirectory != null) w.WriteString("subdirectory", f.Subdirectory);
                    w.WriteEndObject();
                }
            }
            w.WriteEndArray();
            w.WritePropertyName("warnings");
            w.WriteStartArray();
            foreach (var warn in res.Warnings) w.WriteStringValue(warn);
            w.WriteEndArray();
            w.WriteEndObject();
        });

    private static string RequireString(JsonElement el, string name) =>
        GetString(el, name) ?? throw new InvalidDataException($"缺少必要参数：{name}");

    private static string? GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    internal static JsonElement MakeJson(Action<Utf8JsonWriter> write)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms)) write(writer);
        using var doc = JsonDocument.Parse(ms.ToArray());
        return doc.RootElement.Clone();
    }
}
