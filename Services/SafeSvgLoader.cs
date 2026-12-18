using System.Text;
using System.Xml;
using Svg;
using Svg.Skia;

namespace MacExplorer.Services;

/// <summary>
/// Loads untrusted SVG content safely for Svg.Skia, blocking DTD/external resources/scripts
/// and normalizing self-referential <c>color="currentColor"</c> values that trigger infinite
/// recursion in Svg.Custom 5.0's <see cref="SvgDeferredPaintServer"/>.
/// </summary>
internal static class SafeSvgLoader
{
    internal static SKSvg? Load(Stream stream, long maxCharacters = BoundedImageDecoder.MaxEncodedBytes)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null,
            MaxCharactersInDocument = maxCharacters
        });
        return LoadFromReader(reader);
    }

    internal static SKSvg? LoadFromBytes(byte[] source, long maxCharacters = BoundedImageDecoder.MaxEncodedBytes)
    {
        using var stream = new MemoryStream(source, writable: false);
        return Load(stream, maxCharacters);
    }

    internal static SKSvg? LoadFromText(string svgText, long maxCharacters = BoundedImageDecoder.MaxEncodedBytes)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(svgText), writable: false);
        return Load(stream, maxCharacters);
    }

    private static SKSvg? LoadFromReader(XmlReader reader)
    {
        var document = SvgDocument.Open<StaticSvgDocument>(reader);
        if (document == null) return null;

        SanitizeSelfReferentialColors(document);

        var svg = new SKSvg();
        try
        {
            svg.Settings.EnableJavaScript = false;
            svg.Settings.EnableExternalJavaScript = false;
            svg.FromSvgDocument(document);
            return svg;
        }
        catch
        {
            svg.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Per CSS Color 3/4, <c>color: currentColor</c> means <c>color: inherit</c>.
    /// Svg.Custom 5.0 stores it as a deferred paint server that queries <see cref="SvgElement.Color"/>
    /// on <c>ParentsAndSelf</c>, recursing infinitely until stack overflow.
    /// </summary>
    internal static void SanitizeSelfReferentialColors(SvgDocument document)
    {
        var stack = new Stack<SvgElement>();
        stack.Push(document);
        while (stack.Count > 0)
        {
            var element = stack.Pop();
            if (element.TryGetAttribute("color", out var rawColor) && IsSelfReferentialColor(rawColor))
                element.Color = SvgPaintServer.Inherit;

            foreach (var child in element.Children)
                stack.Push(child);
        }
    }

    private static bool IsSelfReferentialColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        var trimmed = value.AsSpan().Trim();
        const string important = "!important";
        if (trimmed.EndsWith(important, StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^important.Length].TrimEnd();
        return trimmed.Equals("currentColor", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class StaticSvgDocument : SvgDocument
    {
        public StaticSvgDocument()
        {
            LoadOptions = new SvgDocumentLoadOptions
            {
                ProcessingMode = SvgProcessingMode.SecureStatic,
                ExternalResources = SvgExternalResourcePolicy.SameDocumentAndDataOnly
            };
        }
    }
}
