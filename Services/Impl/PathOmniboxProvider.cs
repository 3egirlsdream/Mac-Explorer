using MacExplorer.Models;
using MacExplorer.ViewModels;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.Services.Impl;

/// <summary>Provides path navigation suggestions (directory completion, fuzzy home matches).</summary>
public class PathOmniboxProvider : IOmniboxProvider
{
    private const int MaxPathSuggestions = 6;

    public string Name => "Path";
    public int Priority => 0;

    public Task<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsAsync(
        FileListViewModel viewModel,
        string input,
        CancellationToken cancellationToken)
    {
        var value = input?.Trim() ?? string.Empty;
        if (value.Length == 0)
            return Task.FromResult<IReadOnlyList<OmniboxSuggestion>>([]);

        var homeDirectory = viewModel.HomeDirectory;
        return Task.Run<IReadOnlyList<OmniboxSuggestion>>(
            () => GetPathSuggestions(value, homeDirectory, cancellationToken),
            cancellationToken);
    }

    private static List<OmniboxSuggestion> GetPathSuggestions(
        string value,
        string homeDirectory,
        CancellationToken cancellationToken)
    {
        var suggestions = new List<OmniboxSuggestion>();
        var path = NormalizePath(value);
        if (SmbAddress.TryParseUncHost(path, out var uncHost))
        {
            if (OperatingSystem.IsWindows())
            {
                var hostPath = SmbAddress.NormalizeUncHostPath(uncHost);
                suggestions.Add(new OmniboxSuggestion(
                    OmniboxSuggestionKind.Path,
                    hostPath,
                    LocalizationText.Get("network.smb_host_suggestion"),
                    hostPath,
                    AppIcons.Network,
                    "#54A3F7"));
            }
            return suggestions;
        }
        if (IsNavigablePath(path))
            suggestions.Add(CreatePathSuggestion(path));

        if (!LooksLikePath(value))
        {
            AddFuzzyDirectoryMatches(homeDirectory, value, suggestions, cancellationToken);
            return suggestions;
        }

        var endsWithSeparator = path.EndsWith(Path.DirectorySeparatorChar)
                                || path.EndsWith(Path.AltDirectorySeparatorChar);
        var directory = endsWithSeparator ? path : Path.GetDirectoryName(path);
        var prefix = endsWithSeparator ? string.Empty : Path.GetFileName(path);
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory))
            return suggestions;

        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                ReturnSpecialDirectories = false
            };
            var matches = new List<(string FullName, string Name, bool IsDirectory, bool StartsWithPrefix)>();
            foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = entry.Name;
                if (prefix.Length > 0 && !name.Contains(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (string.Equals(entry.FullName, path, StringComparison.Ordinal))
                    continue;

                var isDirectory = entry.Attributes.HasFlag(FileAttributes.Directory);
                var startsWith = prefix.Length == 0 || name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
                matches.Add((entry.FullName, name, isDirectory, startsWith));
            }

            foreach (var candidate in matches
                         .OrderByDescending(item => item.StartsWithPrefix)
                         .ThenByDescending(item => item.IsDirectory)
                         .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                         .Take(MaxPathSuggestions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                suggestions.Add(CreatePathSuggestion(candidate.FullName, isFile: !candidate.IsDirectory));
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }

        return suggestions;
    }

    private static void AddFuzzyDirectoryMatches(
        string root,
        string value,
        ICollection<OmniboxSuggestion> suggestions,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root)) return;

        try
        {
            foreach (var candidate in Directory.EnumerateDirectories(root)
                         .Where(candidate => Path.GetFileName(candidate)
                             .Contains(value, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(candidate => Path.GetFileName(candidate), StringComparer.OrdinalIgnoreCase)
                         .Take(MaxPathSuggestions))
            {
                cancellationToken.ThrowIfCancellationRequested();
                suggestions.Add(CreatePathSuggestion(candidate, isFile: false));
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
    }

    internal static OmniboxSuggestion CreatePathSuggestion(string path, bool? isFile = null)
    {
        var normalized = VirtualPath.IsRemotePath(path) ? path : Path.GetFullPath(path);
        var title = VirtualPath.IsRemotePath(path)
            ? path
            : normalized == Path.GetPathRoot(normalized)
                ? normalized
                : Path.GetFileName(normalized.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar));

        var resolvedIsFile = isFile ?? File.Exists(normalized);
        return new OmniboxSuggestion(
            OmniboxSuggestionKind.Path,
            string.IsNullOrEmpty(title) ? normalized : title,
            normalized,
            normalized,
            resolvedIsFile ? AppIcons.File : AppIcons.Folder,
            resolvedIsFile ? "#7C8798" : "#54A3F7");
    }

    internal static bool IsExplicitPathInput(string? value)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return false;
        if (trimmed.StartsWith('/')
            || trimmed.StartsWith('~')
            || trimmed.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
            || VirtualPath.IsRemotePath(trimmed)
            || SmbAddress.TryParseUncHost(trimmed, out _))
            return true;
        if (trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            var query = Search.SearchQuery.Parse(trimmed);
            return query.PathTerms.Count == 0 && query.Extensions.Count == 0;
        }
        return false;
    }

    internal static bool LooksLikePath(string value)
        => value.StartsWith('~')
           || value.StartsWith('/')
           || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
           || value.Contains(Path.DirectorySeparatorChar)
           || value.Contains(Path.AltDirectorySeparatorChar);

    internal static bool IsNavigablePath(string path)
        => OmniboxService.IsNavigablePath(path);

    internal static string NormalizePath(string value)
        => OmniboxService.NormalizePath(value);
}
