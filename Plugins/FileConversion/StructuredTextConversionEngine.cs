using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace MacExplorer.Services.Impl;

internal static class StructuredTextConversionEngine
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static bool IsStructuredDataExtension(string ext)
        => ext is ".json" or ".yaml" or ".yml" or ".xml";

    internal static async Task<string> ReadTextAutoAsync(
        FileConversionService service,
        string path,
        string work,
        CancellationToken token)
    {
        try
        {
            return FileConversionService.ReadText(path);
        }
        catch (InvalidDataException)
        {
            var decodedPath = Path.Combine(work, "decoded-" + Guid.NewGuid().ToString("N") + ".txt");
            await service.RunHelperAsync(["decode-text", path, decodedPath, "keep"], token);
            return await File.ReadAllTextAsync(decodedPath, Encoding.UTF8, token);
        }
    }

    internal static async Task ConvertToUtf8Async(
        FileConversionService service,
        string sourcePath,
        string outputPath,
        string work,
        bool normalizeLineEndings,
        CancellationToken token)
    {
        var text = await ReadTextAutoAsync(service, sourcePath, work, token);
        if (normalizeLineEndings)
            text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        await File.WriteAllTextAsync(outputPath, text, new UTF8Encoding(false), token);
    }

    internal static async Task ConvertStructuredDataAsync(
        FileConversionService service,
        string sourcePath,
        FileConversionFormat targetFormat,
        string outputPath,
        string work,
        CancellationToken token)
    {
        var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
        var text = await ReadTextAutoAsync(service, sourcePath, work, token);

        JsonNode? root = ext switch
        {
            ".json" => JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }),
            ".xml" => XmlToJsonNode(text),
            ".yaml" or ".yml" => ParseSimpleYaml(text),
            _ => throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"))
        };

        var outputText = targetFormat switch
        {
            FileConversionFormat.Json => (root?.ToJsonString(PrettyJson) ?? "null") + "\n",
            FileConversionFormat.Yaml => WriteSimpleYaml(root) + "\n",
            FileConversionFormat.Xml => JsonNodeToXml(root),
            _ => throw new InvalidOperationException(ConversionLocalization.Get("此文件不支持所选转换格式。"))
        };
        await File.WriteAllTextAsync(outputPath, outputText, new UTF8Encoding(false), token);
    }

    private static JsonNode XmlToJsonNode(string xmlText)
    {
        using var reader = XmlReader.Create(new StringReader(xmlText), new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null
        });
        var doc = XDocument.Load(reader);
        if (doc.Root == null) throw new InvalidDataException(ConversionLocalization.Get("无效的 XML 文件。"));
        return new JsonObject { [doc.Root.Name.LocalName] = ElementToJson(doc.Root) };
    }

    private static JsonNode? ElementToJson(XElement element)
    {
        var hasAttributes = element.HasAttributes;
        var children = element.Elements().ToList();
        if (!hasAttributes && children.Count == 0)
            return ParseScalar(element.Value);

        var obj = new JsonObject();
        foreach (var attr in element.Attributes())
            obj["@" + attr.Name.LocalName] = ParseScalar(attr.Value);

        foreach (var group in children.GroupBy(e => e.Name.LocalName))
        {
            var items = group.ToList();
            if (items.Count == 1) obj[group.Key] = ElementToJson(items[0]);
            else
            {
                var arr = new JsonArray();
                foreach (var item in items) arr.Add(ElementToJson(item));
                obj[group.Key] = arr;
            }
        }
        var text = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        if (text.Length > 0) obj["#text"] = ParseScalar(text);
        return obj;
    }

    private static string JsonNodeToXml(JsonNode? node)
    {
        XElement root;
        if (node is JsonObject obj && obj.Count == 1)
        {
            var kv = obj.First();
            root = BuildXmlElement(SanitizeXmlName(kv.Key), kv.Value);
        }
        else
        {
            root = BuildXmlElement("root", node);
        }
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        return doc.Declaration + "\n" + doc.ToString() + "\n";
    }

    private static XElement BuildXmlElement(string name, JsonNode? node)
    {
        var el = new XElement(name);
        if (node == null) return el;
        if (node is JsonValue val)
        {
            el.Value = val.ToString();
            return el;
        }
        if (node is JsonArray arr)
        {
            foreach (var item in arr) el.Add(BuildXmlElement("item", item));
            return el;
        }
        if (node is JsonObject obj)
        {
            foreach (var kv in obj)
            {
                if (kv.Key.StartsWith('@') && kv.Key.Length > 1 && kv.Value is JsonValue attrVal)
                    el.SetAttributeValue(SanitizeXmlName(kv.Key[1..]), attrVal.ToString());
                else if (kv.Key == "#text" && kv.Value != null)
                    el.Add(new XText(kv.Value.ToString()));
                else if (kv.Value is JsonArray childArr)
                {
                    foreach (var item in childArr)
                        el.Add(BuildXmlElement(SanitizeXmlName(kv.Key), item));
                }
                else
                    el.Add(BuildXmlElement(SanitizeXmlName(kv.Key), kv.Value));
            }
        }
        return el;
    }

    private static string SanitizeXmlName(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.') sb.Append(ch);
            else sb.Append('_');
        }
        if (sb.Length == 0 || (!char.IsLetter(sb[0]) && sb[0] != '_')) sb.Insert(0, '_');
        return sb.ToString();
    }

    private static string WriteSimpleYaml(JsonNode? node, int indent = 0)
    {
        var pad = new string(' ', indent);
        if (node == null) return "null";
        if (node is JsonValue val) return FormatYamlScalar(val);
        if (node is JsonArray arr)
        {
            if (arr.Count == 0) return "[]";
            var sb = new StringBuilder();
            for (var i = 0; i < arr.Count; i++)
            {
                if (i > 0) sb.Append('\n');
                var item = arr[i];
                if (item is JsonObject or JsonArray)
                {
                    var nested = WriteSimpleYaml(item, indent + 2);
                    sb.Append(pad).Append("-\n").Append(nested);
                }
                else
                {
                    sb.Append(pad).Append("- ").Append(WriteSimpleYaml(item, indent + 2));
                }
            }
            return sb.ToString();
        }
        if (node is JsonObject obj)
        {
            if (obj.Count == 0) return "{}";
            var sb = new StringBuilder();
            var first = true;
            foreach (var kv in obj)
            {
                if (!first) sb.Append('\n');
                first = false;
                var key = NeedsYamlQuotes(kv.Key) ? QuoteYaml(kv.Key) : kv.Key;
                if (kv.Value is JsonObject childObj && childObj.Count > 0)
                    sb.Append(pad).Append(key).Append(":\n").Append(WriteSimpleYaml(childObj, indent + 2));
                else if (kv.Value is JsonArray childArr && childArr.Count > 0)
                    sb.Append(pad).Append(key).Append(":\n").Append(WriteSimpleYaml(childArr, indent + 2));
                else
                    sb.Append(pad).Append(key).Append(": ").Append(WriteSimpleYaml(kv.Value, indent + 2));
            }
            return sb.ToString();
        }
        return "null";
    }

    private static string FormatYamlScalar(JsonValue value)
    {
        if (value.TryGetValue<bool>(out var b)) return b ? "true" : "false";
        if (value.TryGetValue<long>(out var l)) return l.ToString(CultureInfo.InvariantCulture);
        if (value.TryGetValue<double>(out var d)) return d.ToString(CultureInfo.InvariantCulture);
        var s = value.ToString();
        return NeedsYamlQuotes(s) ? QuoteYaml(s) : s;
    }

    private static bool NeedsYamlQuotes(string s)
    {
        if (string.IsNullOrEmpty(s)) return true;
        if (s is "true" or "false" or "null" or "~" or "yes" or "no") return true;
        if (char.IsWhiteSpace(s[0]) || char.IsWhiteSpace(s[^1])) return true;
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) return true;
        return s.IndexOfAny([':', '#', '{', '}', '[', ']', ',', '&', '*', '?', '|', '>', '\'', '"', '%', '@', '`', '\n', '\r']) >= 0;
    }

    private static string QuoteYaml(string s)
        => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "\\r") + "\"";

    internal static JsonNode? ParseSimpleYaml(string yamlText)
    {
        var rawLines = yamlText.Replace("\r\n", "\n").Split('\n');
        var lines = new List<(int Indent, string Content)>();
        foreach (var raw in rawLines)
        {
            var trimmedEnd = raw.TrimEnd();
            if (trimmedEnd.Length == 0) continue;
            var indent = 0;
            while (indent < trimmedEnd.Length && trimmedEnd[indent] == ' ') indent++;
            var content = trimmedEnd[indent..];
            if (content.StartsWith('#') || content == "---" || content == "...") continue;
            lines.Add((indent, StripInlineComment(content)));
        }
        if (lines.Count == 0) return new JsonObject();
        var index = 0;
        return ParseYamlBlock(lines, ref index, lines[0].Indent);
    }

    private static JsonNode? ParseYamlBlock(List<(int Indent, string Content)> lines, ref int index, int expectedIndent)
    {
        if (index >= lines.Count) return null;
        var isSequence = lines[index].Content == "-" || lines[index].Content.StartsWith("- ", StringComparison.Ordinal);
        if (isSequence)
        {
            var arr = new JsonArray();
            while (index < lines.Count && lines[index].Indent == expectedIndent)
            {
                var content = lines[index].Content;
                if (content != "-" && !content.StartsWith("- ", StringComparison.Ordinal)) break;
                var rest = content.Length > 2 ? content[2..].Trim() : "";
                index++;
                if (rest.Length == 0)
                {
                    if (index < lines.Count && lines[index].Indent > expectedIndent)
                        arr.Add(ParseYamlBlock(lines, ref index, lines[index].Indent));
                    else
                        arr.Add(null);
                }
                else if (TrySplitKeyValue(rest, out var key, out var value))
                {
                    var obj = new JsonObject();
                    obj[Unquote(key)] = value.Length > 0 ? ParseScalar(value)
                        : (index < lines.Count && lines[index].Indent > expectedIndent
                            ? ParseYamlBlock(lines, ref index, lines[index].Indent) : null);
                    var itemIndent = expectedIndent + 2;
                    while (index < lines.Count && lines[index].Indent >= itemIndent && !lines[index].Content.StartsWith("- ", StringComparison.Ordinal))
                    {
                        var subLine = lines[index];
                        if (!TrySplitKeyValue(subLine.Content, out var sk, out var sv)) { index++; continue; }
                        index++;
                        if (sv.Length > 0) obj[Unquote(sk)] = ParseScalar(sv);
                        else if (index < lines.Count && lines[index].Indent > subLine.Indent)
                            obj[Unquote(sk)] = ParseYamlBlock(lines, ref index, lines[index].Indent);
                        else obj[Unquote(sk)] = null;
                    }
                    arr.Add((JsonNode)obj);
                }
                else
                {
                    arr.Add(ParseScalar(rest));
                }
            }
            return arr;
        }

        var map = new JsonObject();
        while (index < lines.Count && lines[index].Indent == expectedIndent)
        {
            var content = lines[index].Content;
            if (!TrySplitKeyValue(content, out var key, out var value)) { index++; continue; }
            index++;
            if (value.Length > 0)
            {
                map[Unquote(key)] = value switch
                {
                    "[]" => new JsonArray(),
                    "{}" => new JsonObject(),
                    _ => ParseScalar(value)
                };
            }
            else if (index < lines.Count && lines[index].Indent > expectedIndent)
            {
                map[Unquote(key)] = ParseYamlBlock(lines, ref index, lines[index].Indent);
            }
            else
            {
                map[Unquote(key)] = null;
            }
        }
        return map;
    }

    private static string StripInlineComment(string content)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < content.Length; i++)
        {
            var c = content[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle && (i == 0 || content[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == '#' && !inSingle && !inDouble && (i == 0 || char.IsWhiteSpace(content[i - 1])))
                return content[..i].TrimEnd();
        }
        return content;
    }

    private static bool TrySplitKeyValue(string line, out string key, out string value)
    {
        var inSingle = false;
        var inDouble = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\'' && !inDouble) inSingle = !inSingle;
            else if (c == '"' && !inSingle && (i == 0 || line[i - 1] != '\\')) inDouble = !inDouble;
            else if (c == ':' && !inSingle && !inDouble && (i + 1 == line.Length || char.IsWhiteSpace(line[i + 1])))
            {
                key = line[..i].Trim();
                value = line[(i + 1)..].Trim();
                return key.Length > 0;
            }
        }
        key = "";
        value = "";
        return false;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            return value[1..^1].Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\\"", "\"").Replace("\\\\", "\\");
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
            return value[1..^1].Replace("''", "'");
        return value;
    }

    private static JsonNode? ParseScalar(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length >= 2 && ((trimmed[0] == '"' && trimmed[^1] == '"') || (trimmed[0] == '\'' && trimmed[^1] == '\'')))
            return JsonValue.Create(Unquote(trimmed));
        if (trimmed is "null" or "~") return null;
        if (trimmed == "true") return JsonValue.Create(true);
        if (trimmed == "false") return JsonValue.Create(false);
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d)) return JsonValue.Create(d);
        return JsonValue.Create(trimmed);
    }
}
