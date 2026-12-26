using System.Threading.Tasks;

namespace MacExplorer.Models;

public enum OmniboxSuggestionKind
{
    Path,
    Result,
    Command,
    RecentDirectory,
    Application
}

public sealed record OmniboxSuggestion(
    OmniboxSuggestionKind Kind,
    string Title,
    string Subtitle,
    string Value,
    string IconData,
    string IconColor,
    FileSystemEntry? Entry = null,
    Func<Task>? ExecuteAction = null,
    Avalonia.Media.IImage? IconImage = null)
{
    public bool HasIconImage => IconImage != null;
    public bool HasEntry => Entry != null;
    public bool ShowFallbackIcon => Entry == null && IconImage == null;

    public bool CanLocate => Entry is { IsVirtual: false }
        || Kind is OmniboxSuggestionKind.Path or OmniboxSuggestionKind.RecentDirectory;

    public string DisplayPath
    {
        get
        {
            var raw = Entry is { IsVirtual: false } entry ? entry.FullPath
                : Kind is OmniboxSuggestionKind.Path or OmniboxSuggestionKind.RecentDirectory ? Subtitle
                : null;
            if (string.IsNullOrWhiteSpace(raw))
                return Subtitle;

            var parent = Path.GetDirectoryName(raw.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (string.IsNullOrWhiteSpace(parent))
                parent = raw;

            return CollapseHomePrefix(parent);
        }
    }

    public bool HasMatchBadge => Entry?.SearchMatches.Count > 0;

    public string MatchBadgeText
    {
        get
        {
            var matches = Entry?.SearchMatches;
            if (matches is not { Count: > 0 })
                return string.Empty;
            var first = matches[0].Location.DisplayName;
            return matches.Count == 1 ? first : $"{first} · +{matches.Count - 1}";
        }
    }

    private static string CollapseHomePrefix(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            return path;

        var trimmedHome = Path.TrimEndingDirectorySeparator(home);
        if (trimmedHome.Length == 0)
            return path;

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(path, trimmedHome, comparison))
            return "~";
        if (path.Length > trimmedHome.Length
            && path.StartsWith(trimmedHome, comparison)
            && (path[trimmedHome.Length] == '/' || path[trimmedHome.Length] == '\\'))
            return "~" + path[trimmedHome.Length..];

        return path;
    }
}
