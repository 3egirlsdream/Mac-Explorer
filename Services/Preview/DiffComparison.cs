using System.Text;

namespace MacExplorer.Services.Preview;

internal sealed class DiffPaneLine(string text, string newLine, long? number, DiffLineKind kind)
{
    internal string Text { get; } = text;
    internal string NewLine { get; set; } = newLine;
    internal long? Number { get; } = number;
    internal DiffLineKind Kind { get; } = kind;
}

internal sealed class DiffUnifiedLine(string text, string newLine, long? oldNumber, long? newNumber, DiffLineKind kind)
{
    internal string Text { get; } = text;
    internal string NewLine { get; set; } = newLine;
    internal long? OldNumber { get; } = oldNumber;
    internal long? NewNumber { get; } = newNumber;
    internal DiffLineKind Kind { get; } = kind;
}

internal sealed record DiffComparison(DiffPaneLine?[] Before, DiffPaneLine?[] After)
{
    // Very large patches remain available in the original text view without expanding into two documents.
    private const int MaxComparisonLines = 100_000;

    internal DiffComparison WithoutFileHeaders()
    {
        var before = new List<DiffPaneLine?>(Before.Length);
        var after = new List<DiffPaneLine?>(After.Length);
        for (var i = 0; i < Before.Length; i++)
        {
            var left = Before[i];
            var right = i < After.Length ? After[i] : null;
            var isHeader = (left?.Kind == DiffLineKind.Header || left == null)
                           && (right?.Kind == DiffLineKind.Header || right == null)
                           && (left?.Kind == DiffLineKind.Header || right?.Kind == DiffLineKind.Header);
            if (isHeader) continue;
            before.Add(left);
            after.Add(right);
        }
        return new DiffComparison(before.ToArray(), after.ToArray());
    }

    internal static DiffUnifiedLine[]? CreateUnified(string text, DiffLineKind[] kinds, bool hideFileHeaders = false, CancellationToken token = default)
    {
        if (kinds.Length > MaxComparisonLines) return null;
        var rows = new List<DiffUnifiedLine>(kinds.Length);
        long oldNumber = 0, newNumber = 0;
        var hasHunk = false;
        DiffUnifiedLine? lastContent = null;
        var start = 0;
        for (var i = 0; i < kinds.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var length = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = length < 0 ? text.Length : start + length;
            var delimiterEnd = end;
            if (delimiterEnd < text.Length && text[delimiterEnd++] == '\r' && delimiterEnd < text.Length && text[delimiterEnd] == '\n')
                delimiterEnd++;
            var line = text[start..end];
            var newLine = text[end..delimiterEnd];
            start = delimiterEnd;

            if (kinds[i] == DiffLineKind.Removed)
            {
                lastContent = new DiffUnifiedLine(line[1..], newLine, oldNumber++, null, DiffLineKind.Removed);
                rows.Add(lastContent);
            }
            else if (kinds[i] == DiffLineKind.Added)
            {
                lastContent = new DiffUnifiedLine(line[1..], newLine, null, newNumber++, DiffLineKind.Added);
                rows.Add(lastContent);
            }
            else if (line.StartsWith("\\ No newline at end of file", StringComparison.Ordinal))
            {
                if (lastContent != null) lastContent.NewLine = "";
            }
            else if (kinds[i] == DiffLineKind.Unchanged)
            {
                lastContent = new DiffUnifiedLine(line[1..], newLine, oldNumber++, newNumber++, DiffLineKind.Context);
                rows.Add(lastContent);
            }
            else if (kinds[i] == DiffLineKind.Hunk)
            {
                if (!DiffPreviewDocument.TryHunkStart(line, out oldNumber, out newNumber)) return null;
                hasHunk = true;
                lastContent = null;
                rows.Add(new DiffUnifiedLine(line, newLine, null, null, DiffLineKind.Hunk));
            }
            else if (kinds[i] == DiffLineKind.Header)
            {
                if (hideFileHeaders) continue;
                lastContent = null;
                rows.Add(new DiffUnifiedLine(line, newLine, null, null, DiffLineKind.Header));
            }
            else
            {
                lastContent = null;
                rows.Add(new DiffUnifiedLine(line, newLine, null, null, kinds[i]));
            }
        }
        return hasHunk ? rows.ToArray() : null;
    }

    internal static string ProjectUnified(DiffUnifiedLine[] lines) => string.Join('\n', lines.Select(line => line.Text)) + (lines.Length > 0 ? "\n" : "");

    internal static string CopyUnified(DiffUnifiedLine[] lines, int firstLine, int startColumn, int lastLine, int endColumn)
    {
        var result = new StringBuilder();
        for (var i = firstLine; i <= lastLine && i < lines.Length; i++)
        {
            var line = lines[i];
            var start = i == firstLine ? Math.Min(startColumn, line.Text.Length) : 0;
            var end = i == lastLine ? Math.Min(endColumn, line.Text.Length) : line.Text.Length;
            if (end > start) result.Append(line.Text.AsSpan(start, end - start));
            if (i < lastLine || endColumn > line.Text.Length) result.Append(line.NewLine);
        }
        return result.ToString();
    }

    internal static DiffComparison? Create(string text, DiffLineKind[] kinds, CancellationToken token)
    {
        if (kinds.Length > MaxComparisonLines) return null;
        var before = new List<DiffPaneLine?>();
        var after = new List<DiffPaneLine?>();
        var removed = new List<DiffPaneLine>();
        var added = new List<DiffPaneLine>();
        long oldNumber = 0, newNumber = 0;
        var hasHunk = false;
        var fileHeader = -1;
        DiffPaneLine? lastBefore = null, lastAfter = null;
        var start = 0;
        for (var i = 0; i < kinds.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var length = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = length < 0 ? text.Length : start + length;
            var delimiterEnd = end;
            if (delimiterEnd < text.Length && text[delimiterEnd++] == '\r' && delimiterEnd < text.Length && text[delimiterEnd] == '\n')
                delimiterEnd++;
            var line = text[start..end];
            var newLine = text[end..delimiterEnd];
            start = delimiterEnd;

            if (kinds[i] == DiffLineKind.Removed)
            {
                lastBefore = new DiffPaneLine(line[1..], newLine, oldNumber++, DiffLineKind.Removed);
                lastAfter = null;
                removed.Add(lastBefore);
            }
            else if (kinds[i] == DiffLineKind.Added)
            {
                lastAfter = new DiffPaneLine(line[1..], newLine, newNumber++, DiffLineKind.Added);
                lastBefore = null;
                added.Add(lastAfter);
            }
            else if (line.StartsWith("\\ No newline at end of file", StringComparison.Ordinal))
            {
                if (lastBefore != null) lastBefore.NewLine = "";
                if (lastAfter != null) lastAfter.NewLine = "";
            }
            else
            {
                FlushChanges();
                if (kinds[i] == DiffLineKind.Hunk)
                {
                    if (!DiffPreviewDocument.TryHunkStart(line, out oldNumber, out newNumber)) return null;
                    hasHunk = true;
                }

                if (kinds[i] == DiffLineKind.Header && line.StartsWith("--- ", StringComparison.Ordinal))
                {
                    fileHeader = before.Count;
                    before.Add(new DiffPaneLine(line[4..], newLine, null, DiffLineKind.Header));
                    after.Add(null);
                }
                else if (kinds[i] == DiffLineKind.Header && line.StartsWith("+++ ", StringComparison.Ordinal)
                         && fileHeader == before.Count - 1 && fileHeader >= 0)
                {
                    after[fileHeader] = new DiffPaneLine(line[4..], newLine, null, DiffLineKind.Header);
                    fileHeader = -1;
                }
                else if (kinds[i] == DiffLineKind.Unchanged)
                {
                    lastBefore = new DiffPaneLine(line[1..], newLine, oldNumber++, DiffLineKind.Context);
                    lastAfter = new DiffPaneLine(line[1..], newLine, newNumber++, DiffLineKind.Context);
                    before.Add(lastBefore);
                    after.Add(lastAfter);
                }
                else
                {
                    var metadata = new DiffPaneLine(line, newLine, null, kinds[i]);
                    before.Add(metadata);
                    after.Add(metadata);
                    lastBefore = lastAfter = null;
                }
            }
        }
        FlushChanges();
        return hasHunk ? new DiffComparison(before.ToArray(), after.ToArray()) : null;

        void FlushChanges()
        {
            for (var i = 0; i < Math.Max(removed.Count, added.Count); i++)
            {
                before.Add(i < removed.Count ? removed[i] : null);
                after.Add(i < added.Count ? added[i] : null);
            }
            removed.Clear();
            added.Clear();
        }
    }

    internal static string Project(DiffPaneLine?[] lines) => string.Join('\n', lines.Select(line => line?.Text ?? "")) + (lines.Length > 0 ? "\n" : "");

    internal static string Copy(DiffPaneLine?[] lines, int firstLine, int startColumn, int lastLine, int endColumn)
    {
        var result = new StringBuilder();
        for (var i = firstLine; i <= lastLine && i < lines.Length; i++)
        {
            if (lines[i] is not { } line) continue;
            var start = i == firstLine ? Math.Min(startColumn, line.Text.Length) : 0;
            var end = i == lastLine ? Math.Min(endColumn, line.Text.Length) : line.Text.Length;
            if (end > start) result.Append(line.Text.AsSpan(start, end - start));
            if (i < lastLine || endColumn > line.Text.Length) result.Append(line.NewLine);
        }
        return result.ToString();
    }
}
