using MacExplorer.Models;
using MacExplorer.Services.Search;
using MacExplorer.ViewModels;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.Services.Impl;

/// <summary>Provides file search results from the search index.</summary>
public class SearchOmniboxProvider : IOmniboxProvider
{
    private const int MaxSearchSuggestions = 40;
    private readonly IGlobalSearchScopeService? _scopeService;
    private readonly ISearchService? _searchService;
    private readonly IGlobalSearchService? _globalSearchService;
    private readonly ISearchBackendStatusProvider? _backendStatus;

    public SearchOmniboxProvider(
        IGlobalSearchScopeService? scopeService = null,
        ISearchService? searchService = null,
        ISearchBackendStatusProvider? backendStatus = null)
    {
        _scopeService = scopeService;
        _searchService = searchService;
        _globalSearchService = searchService as IGlobalSearchService;
        _backendStatus = backendStatus;
    }

    public string Name => "Search";
    public int Priority => 10;

    public async Task<IReadOnlyList<OmniboxSuggestion>> GetSuggestionsAsync(
        FileListViewModel viewModel,
        string input,
        CancellationToken cancellationToken)
    {
        var value = input?.Trim() ?? string.Empty;
        if (value.Length == 0 || PathOmniboxProvider.IsExplicitPathInput(value))
            return [];

        // Unlike an in-folder Finder search, global quick search deliberately
        // queries the complete local index. The index only contains locations that
        // Mac Explorer was permitted to read and has already indexed.
        var results = _searchService != null
            ? await SearchWithMacExplorerLogicAsync(viewModel, value, cancellationToken)
            : await viewModel.GetSearchSuggestionsAsync(value, MaxSearchSuggestions, cancellationToken);

        var suggestions = new List<OmniboxSuggestion>();
        foreach (var entry in results)
        {
            cancellationToken.ThrowIfCancellationRequested();
            suggestions.Add(new OmniboxSuggestion(
                OmniboxSuggestionKind.Result,
                entry.Name,
                entry.FullPath,
                entry.FullPath,
                entry.IsDirectory ? AppIcons.Folder : AppIcons.File,
                entry.IsDirectory ? "#54A3F7" : "#7C8798",
                entry));
        }

        return suggestions;
    }

    private async Task<IReadOnlyList<FileSystemEntry>> SearchWithMacExplorerLogicAsync(
        FileListViewModel viewModel,
        string query,
        CancellationToken cancellationToken)
    {
        var scope = _scopeService?.Scope ?? GlobalSearchScope.ThisMac;
        if (scope == GlobalSearchScope.ThisMac)
        {
            var fastActive = _backendStatus?.Current.Kind is SearchBackendKind.Everything or SearchBackendKind.NtfsMftUsn;
            if (!fastActive)
                return await SearchRootsAsync(RuntimePaths.StartupIndexRoots, query, cancellationToken);
        }

        var root = scope switch
        {
            GlobalSearchScope.CurrentFolder => viewModel.CurrentPath,
            GlobalSearchScope.UserFolder => viewModel.HomeDirectory,
            GlobalSearchScope.CustomFolders => null,
            _ => Path.GetPathRoot(viewModel.CurrentPath)
        };

        if (scope == GlobalSearchScope.CustomFolders)
        {
            var customFolders = _scopeService?.CustomFolders ?? [];
            if (customFolders.Count == 0)
                return [];

            return await SearchRootsAsync(customFolders, query, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                   ?? Path.DirectorySeparatorChar.ToString();

        // The app injects the shared indexed service. Querying never enumerates
        // the root directory or starts a per-keystroke recursive scan.
        return await SearchRootsAsync([root], query, cancellationToken);
    }

    private async Task<IReadOnlyList<FileSystemEntry>> SearchRootsAsync(
        IEnumerable<string> roots,
        string query,
        CancellationToken cancellationToken)
    {
        var parsed = SearchQuery.Parse(query);
        var exact = string.Join(" ", parsed.NameTerms);
        var seen = new HashSet<string>(Platforms.Abstractions.PlatformPath.Comparer);
        var best = new SortedSet<(int Rank, string Name, FileSystemEntry Entry)>(
            Comparer<(int Rank, string Name, FileSystemEntry Entry)>.Create((x, y) =>
            {
                var order = x.Rank.CompareTo(y.Rank);
                if (order == 0) order = string.CompareOrdinal(x.Name, y.Name);
                return order != 0 ? order : string.CompareOrdinal(x.Entry.FullPath, y.Entry.FullPath);
            }));
        var searchService = _searchService
            ?? throw new InvalidOperationException("Search service is unavailable.");

        foreach (var root in roots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root)) continue;
            var searchResults = _globalSearchService != null
                ? _globalSearchService.SearchGlobalAsync(root, query, MaxSearchSuggestions, cancellationToken)
                : searchService.SearchAsync(root, query, MaxSearchSuggestions, cancellationToken);
            await foreach (var entry in searchResults)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!seen.Add(entry.FullPath)) continue;
                var key = SearchQuery.Fold(entry.Name);
                var rank = entry.ContentHit ? 4 : parsed.NameRank(key, exact);
                best.Add((rank, key, entry));
                if (best.Count > MaxSearchSuggestions)
                {
                    var last = best.Max;
                    best.Remove(last);
                    seen.Remove(last.Entry.FullPath);
                }
            }
        }

        return best.Select(hit => hit.Entry).ToArray();
    }
}
