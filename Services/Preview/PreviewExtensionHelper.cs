namespace MacExplorer.Services.Preview;

/// <summary>
/// Single-extension extraction and validation helper backed strictly by <see cref="Path.GetExtension(string?)"/>.
/// Avoids manual string splitting or suffix slicing across preview routing, plugin matching, and market search.
/// </summary>
internal static class PreviewExtensionHelper
{
    public const int MaxExtensionLength = 24;

    /// <summary>
    /// Extracts the normalized lowercase single extension including its leading dot (e.g. ".dwg"),
    /// or empty string when the file name has no valid extension.
    /// </summary>
    public static string NormalizeFromFileName(string? fileNameOrPath)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrPath))
            return string.Empty;

        var ext = Path.GetExtension(fileNameOrPath);
        if (string.IsNullOrEmpty(ext) || ext == ".")
            return string.Empty;

        return ext.ToLowerInvariant();
    }

    /// <summary>
    /// Converts a file name or extension into a marketplace search keyword without the leading dot.
    /// </summary>
    public static string ToSearchKeyword(string? fileNameOrExtension)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrExtension))
            return string.Empty;

        var trimmed = fileNameOrExtension.Trim();
        var ext = trimmed.StartsWith('.') && !trimmed.Contains('/') && !trimmed.Contains('\\')
            ? Path.GetExtension("f" + trimmed)
            : Path.GetExtension(trimmed);

        if (string.IsNullOrEmpty(ext) || ext.Length <= 1)
            return string.Empty;

        return ext[1..].ToLowerInvariant();
    }

    /// <summary>
    /// Validates a plugin-declared preview extension: lowercase, leading dot, single extension per Path.GetExtension,
    /// no path separators or wildcards, ASCII [a-z0-9_+-].
    /// </summary>
    public static bool IsValidDeclaredExtension(string? ext)
    {
        if (string.IsNullOrEmpty(ext) || ext.Length < 2 || ext.Length > MaxExtensionLength || ext[0] != '.')
            return false;

        if (!string.Equals(Path.GetExtension("f" + ext), ext, StringComparison.Ordinal))
            return false;

        for (var i = 1; i < ext.Length; i++)
        {
            var ch = ext[i];
            var ok = (ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch is '_' or '+' or '-';
            if (!ok)
                return false;
        }

        return true;
    }
}
