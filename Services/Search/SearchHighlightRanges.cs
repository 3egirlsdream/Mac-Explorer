using System.Text;

namespace MacExplorer.Services.Search;

/// <summary>Computes merged, non-overlapping highlight spans mapped back to the original text.</summary>
public readonly record struct HighlightRange(int Start, int Length)
{
    public int End => Start + Length;
}

public static class SearchHighlightRanges
{
    public static (IReadOnlyList<string> TitleTerms, IReadOnlyList<string> PathTerms) ExtractTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return ([], []);

        var parsed = SearchQuery.Parse(query);
        if (parsed.NameTerms.Count == 0 && parsed.PathTerms.Count == 0)
            return ([], []);

        var pathTerms = parsed.PathTerms.Count == 0
            ? parsed.NameTerms
            : parsed.NameTerms.Count == 0
                ? parsed.PathTerms
                : parsed.PathTerms.Concat(parsed.NameTerms).Distinct(StringComparer.Ordinal).ToArray();
        return (parsed.NameTerms, pathTerms);
    }

    public static IReadOnlyList<HighlightRange> FindRanges(string? text, IReadOnlyList<string>? foldedTerms)
    {
        if (string.IsNullOrEmpty(text) || foldedTerms is not { Count: > 0 })
            return [];

        var matches = NeedsNormalizedMap(text, foldedTerms)
            ? FindWithNormalizedMap(text, foldedTerms)
            : FindDirect(text, foldedTerms);

        if (matches.Count <= 1)
            return matches;

        matches.Sort(static (a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : b.Length.CompareTo(a.Length);
        });

        var merged = new List<HighlightRange>(matches.Count) { matches[0] };
        for (var i = 1; i < matches.Count; i++)
        {
            var current = matches[i];
            var last = merged[^1];
            if (current.Start <= last.End)
            {
                var end = Math.Max(last.End, current.End);
                merged[^1] = new HighlightRange(last.Start, end - last.Start);
            }
            else
            {
                merged.Add(current);
            }
        }
        return merged;
    }

    private static List<HighlightRange> FindDirect(string text, IReadOnlyList<string> foldedTerms)
    {
        var matches = new List<HighlightRange>();
        foreach (var term in foldedTerms)
        {
            if (string.IsNullOrEmpty(term))
                continue;

            var index = 0;
            while (index <= text.Length - term.Length)
            {
                var found = text.IndexOf(term, index, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                    break;
                matches.Add(new HighlightRange(found, term.Length));
                index = found + 1;
            }
        }
        return matches;
    }

    private static List<HighlightRange> FindWithNormalizedMap(string text, IReadOnlyList<string> foldedTerms)
    {
        var (foldedText, origStarts, origEnds) = BuildFoldedMap(text);
        if (foldedText.Length == 0)
            return [];

        var matches = new List<HighlightRange>();
        for (var t = 0; t < foldedTerms.Count; t++)
        {
            var term = foldedTerms[t];
            if (string.IsNullOrEmpty(term))
                continue;

            var foldedTerm = Ascii.IsValid(term) ? ToUpperAsciiIfNeeded(term) : SearchQuery.Fold(term);
            if (foldedTerm.Length == 0)
                continue;

            var index = 0;
            while (index <= foldedText.Length - foldedTerm.Length)
            {
                var found = foldedText.IndexOf(foldedTerm, index, StringComparison.Ordinal);
                if (found < 0)
                    break;
                var start = origStarts[found];
                var end = origEnds[found + foldedTerm.Length - 1];
                if (end > start)
                    matches.Add(new HighlightRange(start, end - start));
                index = found + 1;
            }
        }
        return matches;
    }

    private static string ToUpperAsciiIfNeeded(string ascii)
    {
        for (var i = 0; i < ascii.Length; i++)
        {
            if (ascii[i] is >= 'a' and <= 'z')
            {
                return string.Create(ascii.Length, ascii, static (dst, src) =>
                {
                    for (var j = 0; j < src.Length; j++)
                    {
                        var c = src[j];
                        dst[j] = c is >= 'a' and <= 'z' ? (char)(c - 32) : c;
                    }
                });
            }
        }
        return ascii;
    }

    private static (string Folded, List<int> OrigStarts, List<int> OrigEnds) BuildFoldedMap(string text)
    {
        var sb = new StringBuilder(text.Length);
        var starts = new List<int>(text.Length);
        var ends = new List<int>(text.Length);

        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch <= 0x7F && (i + 1 >= text.Length || !IsCombiningMark(text[i + 1])))
            {
                sb.Append(char.ToUpperInvariant(ch));
                starts.Add(i);
                ends.Add(i + 1);
                i++;
                continue;
            }

            var clusterStart = i;
            i += char.IsHighSurrogate(ch) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;
            while (i < text.Length && IsCombiningMark(text[i]))
                i += char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) ? 2 : 1;

            var folded = SearchQuery.Fold(text[clusterStart..i]);
            for (var j = 0; j < folded.Length; j++)
            {
                sb.Append(folded[j]);
                starts.Add(clusterStart);
                ends.Add(i);
            }
        }

        return (sb.ToString(), starts, ends);
    }

    private static bool NeedsNormalizedMap(string text, IReadOnlyList<string> foldedTerms)
    {
        var allAscii = true;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch <= 0x7F) continue;
            allAscii = false;
            if (ch == 'ß' || ch == 'ẞ' || ch == 'ı' || ch == 'İ' || IsCombiningMark(ch))
                return true;
        }
        if (!allAscii && !text.IsNormalized(NormalizationForm.FormC))
            return true;

        for (var t = 0; t < foldedTerms.Count; t++)
        {
            var term = foldedTerms[t];
            if (string.IsNullOrEmpty(term))
                continue;
            for (var i = 0; i < term.Length; i++)
            {
                var ch = term[i];
                if (ch > 0x7F && (ch < 0x4E00 || ch > 0x9FFF))
                    return true;
            }
        }

        return false;
    }

    private static bool IsCombiningMark(char ch) =>
        (ch >= 0x0300 && ch <= 0x036F)
        || (ch >= 0x1100 && ch <= 0x11FF)
        || (ch >= 0x1AB0 && ch <= 0x1AFF)
        || (ch >= 0x1DC0 && ch <= 0x1DFF)
        || (ch >= 0x20D0 && ch <= 0x20FF)
        || (ch >= 0xFE20 && ch <= 0xFE2F);
}
