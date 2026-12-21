using MacExplorer.Services.Subscriptions;
using System.Runtime.CompilerServices;
using MacExplorer.Indexing;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Search;

namespace MacExplorer.Platforms.MacCatalyst.Services;

/// <summary>One query model for the omnibox and full search; indexing has its own lifetime.</summary>
public sealed class MacSearchService : ISearchService, IGlobalSearchService, ISearchSessionService
{
    private readonly SearchCatalog _catalog;
    private readonly SearchIndexer _indexer;
    private readonly IFileService _files;
    private readonly IPinyinInitials _pinyin;
    private readonly ISettingsService? _settings;

    public MacSearchService(SearchCatalog catalog, SearchIndexer indexer, IFileService files,
        IPinyinInitials pinyin, ISettingsService? settings = null)
    {
        _catalog = catalog;
        _indexer = indexer;
        _files = files;
        _pinyin = pinyin;
        _settings = settings;
    }

    private SearchOptions CaptureOptions() => new(
        _settings?.Get("HideSystemFiles", true) ?? true,
        _settings?.Get("HideDotFiles", true) ?? true,
        _settings?.Get("HideDotFolders", true) ?? true,
        _settings?.Get("SearchPinyinEnabled", true) ?? true);

    private Task<IReadOnlyList<SearchEntry>> QueryWithCompactFallbackAsync(
        string root, SearchQuery query, SearchOptions options, int limit, bool includeAiTags, CancellationToken ct)
        // CompactNameIndex is disabled on macOS until ~/Library, bundle, TCC, and FSEvents invalidation parity are implemented.
        => _catalog.SearchAsync(root, query, options, limit, includeAiTags, ct);

    private static IReadOnlyList<string>? GetAuthorizedSearchRoots(string directory) =>
        DistributionChannel.IsAppStore && directory == "/" ? DirectoryAccess.Current.AuthorizedRoots : null;

    public IAsyncEnumerable<FileSystemEntry> SearchAsync(string directory, string pattern, int maxResults = 500,
        CancellationToken cancellationToken = default) => SearchOnceAsync(directory, pattern, maxResults, cancellationToken);

    public IAsyncEnumerable<FileSystemEntry> SearchGlobalAsync(string directory, string pattern, int maxResults = 500,
        CancellationToken cancellationToken = default)
    {
        FeatureAccess.Require(PremiumFeature.GlobalSearch);
        return SearchOnceAsync(directory, pattern, maxResults, cancellationToken);
    }

    private async IAsyncEnumerable<FileSystemEntry> SearchOnceAsync(string directory, string pattern, int maxResults,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (maxResults <= 0) yield break;
        var query = SearchQuery.Parse(pattern);
        if (query.IsEmpty) yield break;
        var options = CaptureOptions();
        if (!Path.IsPathFullyQualified(directory))
        {
            await foreach (var snapshot in SearchLiveAsync(directory, query, options, maxResults, cancellationToken))
                if (!snapshot.Status.IsBusy)
                    foreach (var entry in snapshot.Entries) { cancellationToken.ThrowIfCancellationRequested(); yield return entry; }
            yield break;
        }
        var authorizedRoots = GetAuthorizedSearchRoots(directory);
        var rootCount = authorizedRoots?.Count ?? 1;
        var remaining = maxResults;
        for (var i = 0; i < rootCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = SearchPath.Normalize(RuntimePaths.ResolveSearchRoot(authorizedRoots?[i] ?? directory));
            var hasExistingEntries = await _catalog.HasAnyEntriesAsync(root, cancellationToken).ConfigureAwait(false);
            var coverageChanged = await Task.Run(() => _indexer.EnsureRoot(root, includeHiddenFolders: !options.HideDotFolders),
                cancellationToken).ConfigureAwait(false);
            if (!hasExistingEntries)
            {
                while (coverageChanged && _indexer.Observe(root) is var observation && observation.Status.IsBusy)
                    await observation.Changed.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            var entries = await QueryWithCompactFallbackAsync(root, query, options, remaining,
                FeatureAccess.CanUse(PremiumFeature.ContentSearch) && (_settings?.Get("SearchIncludeAiTags", true) ?? true),
                cancellationToken).ConfigureAwait(false);
            var results = await MaterializeAsync(entries, remaining, cancellationToken);
            foreach (var entry in results)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return entry;
            }
            remaining -= results.Length;
            if (remaining == 0) yield break;
        }
    }

    public async IAsyncEnumerable<SearchSnapshot> SearchSnapshotsAsync(string directory, string input, int limit = 500,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit <= 0) yield break;
        var query = SearchQuery.Parse(input);
        var options = CaptureOptions();
        if (query.IsEmpty)
        {
            yield return new([], new(directory, SearchIndexPhase.Ready), false);
            yield break;
        }
        if (!Path.IsPathFullyQualified(directory))
        {
            await foreach (var snapshot in SearchLiveAsync(directory, query, options, limit, cancellationToken)) yield return snapshot;
            yield break;
        }
        var authorizedRoots = GetAuthorizedSearchRoots(directory);
        var rootCount = authorizedRoots?.Count ?? 1;
        var combined = authorizedRoots is null ? null : new Dictionary<string, FileSystemEntry>(StringComparer.Ordinal);
        for (var i = 0; i < rootCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = SearchPath.Normalize(RuntimePaths.ResolveSearchRoot(authorizedRoots?[i] ?? directory));
            var includeAi = FeatureAccess.CanUse(PremiumFeature.ContentSearch) && (_settings?.Get("SearchIncludeAiTags", true) ?? true);
            await Task.Run(() => _indexer.EnsureRoot(root, includeHiddenFolders: !options.HideDotFolders),
                cancellationToken).ConfigureAwait(false);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Capture the notification BEFORE reading the database, avoiding missed updates.
                var observation = _indexer.Observe(root);
                var entries = await QueryWithCompactFallbackAsync(root, query, options, checked(limit + 1), includeAi,
                    cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<FileSystemEntry> results = await MaterializeAsync(entries, limit, cancellationToken);
                if (combined is not null)
                {
                    foreach (var entry in results) combined[entry.FullPath] = entry;
                    results = combined.Values.Take(limit).ToArray();
                }
                yield return new(results, observation.Status, entries.Count > limit);
                if (!observation.Status.IsBusy && !observation.Changed.IsCompleted) break;
                await observation.Changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
        }
        if (combined is not null)
            yield return new(combined.Values.Take(limit).ToArray(), new(directory, SearchIndexPhase.Ready), false);
    }

    private static Task<FileSystemEntry[]> MaterializeAsync(IEnumerable<SearchEntry> entries, int limit, CancellationToken token)
        => Task.Run(() =>
        {
            var batch = new MacDirectoryPackages.Batch(Platforms.MacOS.MacSandboxNative.DirectoryPackages, token);
            var results = entries.Take(limit).Select(entry =>
            {
                token.ThrowIfCancellationRequested();
                return MacDirectoryPackages.Confirm(entry.ToFileSystemEntry(), batch);
            }).ToArray();
            batch.Flush();
            return results;
        }, token);

    // Remote/virtual providers are not represented by the local SQLite catalog.
    // Only an explicit search of such a provider enumerates it; global local queries never do.
    private async IAsyncEnumerable<SearchSnapshot> SearchLiveAsync(string root, SearchQuery query, SearchOptions options,
        int limit, [EnumeratorCancellation] CancellationToken ct)
    {
        var pending = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var results = new List<FileSystemEntry>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            if (!seen.Add(directory)) continue;
            await foreach (var batch in _files.EnumerateDirectoryBatchesAsync(directory, 256, ct).ConfigureAwait(false))
            {
                foreach (var entry in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!options.IsVisible(entry.FullPath, entry.Name, entry.IsDirectory, root)) continue;
                    if (query.Matches(entry.Name, _files.GetParentPath(entry.FullPath), entry.Extension,
                        options.UsePinyin ? _pinyin.GetInitials(entry.Name) : "", options.UsePinyin))
                    {
                        results.Add(entry);
                        if (results.Count > limit)
                        {
                            yield return new(results.Take(limit).ToArray(), new(root, SearchIndexPhase.Ready, IsLiveScan: true), true);
                            yield break;
                        }
                    }
                    if (entry.IsDirectory && !entry.IsSymbolicLink && entry.Name is not ".git" and not "node_modules")
                        pending.Enqueue(entry.FullPath);
                }
                yield return new(results.ToArray(), new(root, SearchIndexPhase.Building, IsLiveScan: true), false);
            }
        }
        yield return new(results.ToArray(), new(root, SearchIndexPhase.Ready, IsLiveScan: true), false);
    }
}
