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
    private readonly IExternalFilenameIndex? _everything;
    private readonly INtfsIndexProvider? _ntfs;
    private readonly ISearchBackendStatusProvider? _backendStatus;
    private readonly MxiFileIndexStore? _mxiStore;

    public MacSearchService(
        SearchCatalog catalog,
        SearchIndexer indexer,
        IFileService files,
        IPinyinInitials pinyin,
        ISettingsService? settings = null,
        IExternalFilenameIndex? everything = null,
        INtfsIndexProvider? ntfs = null,
        ISearchBackendStatusProvider? backendStatus = null,
        MxiFileIndexStore? mxiStore = null)
    {
        _catalog = catalog;
        _indexer = indexer;
        _files = files;
        _pinyin = pinyin;
        _settings = settings;
        _everything = everything;
        _ntfs = ntfs;
        _backendStatus = backendStatus;
        _mxiStore = mxiStore;
    }

    private SearchOptions CaptureOptions() => new(
        _settings?.Get("HideSystemFiles", true) ?? true,
        _settings?.Get("HideDotFiles", true) ?? true,
        _settings?.Get("HideDotFolders", true) ?? true,
        _settings?.Get("SearchPinyinEnabled", true) ?? true);

    private Task<IReadOnlyList<SearchEntry>> QueryWithCompactFallbackAsync(
        string root, SearchQuery query, SearchOptions options, int limit, bool includeAiTags, CancellationToken ct)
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
        if (!Path.IsPathFullyQualified(directory) || SmbAddress.TryParseUncHost(directory, out _))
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

            if (_everything != null || _ntfs != null)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            // Tier 1: Everything IPC (zero crawl, zero UAC). Strict single active engine: do not fall through to SQLite when available.
            if (_everything?.Probe().IsAvailable == true)
            {
                if (await TryQueryEverythingAsync(root, query, options, remaining, cancellationToken).ConfigureAwait(false) is { } evEntries)
                {
                    var evResults = await MaterializeAsync(evEntries, remaining, cancellationToken);
                    foreach (var entry in evResults)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return entry;
                    }
                    remaining -= evResults.Length;
                    if (remaining == 0) yield break;
                }
                continue;
            }

            // Tier 2: Built-in NTFS MFT + USN (helper service or elevated direct access). Strict single active engine.
            if (_ntfs != null && _ntfs.SupportsVolume(root)
                && _ntfs.GetServiceState() is NtfsServiceState.Running or NtfsServiceState.DirectAdmin)
            {
                if (await TryQueryNtfsAsync(root, query, options, remaining, cancellationToken).ConfigureAwait(false) is { } ntfsEntries)
                {
                    var ntfsResults = await MaterializeAsync(ntfsEntries, remaining, cancellationToken);
                    foreach (var entry in ntfsResults)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        yield return entry;
                    }
                    remaining -= ntfsResults.Length;
                    if (remaining == 0) yield break;
                }
                continue;
            }

            // Avoid indexing remote UNC shares into local SQLite.
            if (SmbAddress.TryParseUncShareRoot(root, out _, out _))
            {
                await foreach (var snapshot in SearchLiveAsync(root, query, options, remaining, cancellationToken))
                    if (!snapshot.Status.IsBusy)
                        foreach (var entry in snapshot.Entries) { cancellationToken.ThrowIfCancellationRequested(); yield return entry; }
                yield break;
            }

            // Phase 2 unified .mxi filename layer (macOS and Windows Tier-3), merged with SQLite content/OCR/AI hits.
            if (_mxiStore != null && MxiIndexPolicy.IsUnifiedMxiEnabled(_settings))
            {
                var includeAi = FeatureAccess.CanUse(PremiumFeature.ContentSearch) && (_settings?.Get("SearchIncludeAiTags", true) ?? true);
                var mxiEntries = await QueryUnifiedMxiWithContentAsync(root, query, options, remaining, includeAi, cancellationToken).ConfigureAwait(false);
                var mxiResults = await MaterializeAsync(mxiEntries, remaining, cancellationToken);
                foreach (var entry in mxiResults)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    yield return entry;
                }
                remaining -= mxiResults.Length;
                if (remaining == 0) yield break;
                continue;
            }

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
        if (!Path.IsPathFullyQualified(directory) || SmbAddress.TryParseUncHost(directory, out _))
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

            if (_everything != null || _ntfs != null)
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            // Tier 1: Everything IPC (Windows). Strict single active engine.
            if (_everything?.Probe().IsAvailable == true)
            {
                var evProbe = _everything.Probe();
                var evEntries = await TryQueryEverythingAsync(root, query, options, checked(limit + 1), cancellationToken).ConfigureAwait(false);
                var evResults = evEntries == null
                    ? []
                    : await MaterializeAsync(evEntries, limit, cancellationToken);
                yield return new(
                    evResults,
                    new SearchIndexStatus(
                        root,
                        SearchIndexPhase.Ready,
                        Backend: SearchBackendKind.Everything,
                        IsFallback: false,
                        BackendDetail: string.IsNullOrWhiteSpace(evProbe.Version)
                            ? "Everything"
                            : $"Everything {evProbe.Version}"),
                    evEntries is { Count: var evCount } && evCount > limit);
                continue;
            }

            // Tier 2: Built-in NTFS MFT + USN (helper service or elevated direct access). Strict single active engine.
            if (_ntfs != null && _ntfs.SupportsVolume(root)
                && _ntfs.GetServiceState() is NtfsServiceState.Running or NtfsServiceState.DirectAdmin)
            {
                var backendInfo = _backendStatus?.Resolve(root);
                if (!_ntfs.HasReadyIndex(root))
                {
                    yield return new(
                        [],
                        new SearchIndexStatus(
                            root,
                            SearchIndexPhase.Building,
                            Backend: SearchBackendKind.NtfsMftUsn,
                            IsFallback: backendInfo?.IsFallback ?? _everything != null,
                            BackendDetail: MacExplorer.Services.Impl.LocalizationText.Get("search.status.ntfs_building")),
                        false);
                }
                var ntfsEntries = await TryQueryNtfsAsync(root, query, options, checked(limit + 1), cancellationToken).ConfigureAwait(false);
                var ntfsResults = ntfsEntries == null
                    ? []
                    : await MaterializeAsync(ntfsEntries, limit, cancellationToken);
                yield return new(
                    ntfsResults,
                    new SearchIndexStatus(
                        root,
                        SearchIndexPhase.Ready,
                        Backend: SearchBackendKind.NtfsMftUsn,
                        IsFallback: backendInfo?.IsFallback ?? _everything != null,
                        BackendDetail: backendInfo?.FallbackReason ?? MacExplorer.Services.Impl.LocalizationText.Get("search.status.ntfs_ready")),
                    ntfsEntries is { Count: var nCount } && nCount > limit);
                continue;
            }

            // Never pull remote SMB shares into local SQLite index.
            if (SmbAddress.TryParseUncShareRoot(root, out _, out _))
            {
                await foreach (var snapshot in SearchLiveAsync(root, query, options, limit, cancellationToken)) yield return snapshot;
                continue;
            }

            // Tier 3: Unified .mxi filename layer (macOS default, or Windows Tier-3) merged with SQLite content/OCR/AI.
            var fallbackInfo = _backendStatus?.Resolve(root);
            var includeAi = FeatureAccess.CanUse(PremiumFeature.ContentSearch) && (_settings?.Get("SearchIncludeAiTags", true) ?? true);
            if (_mxiStore != null && MxiIndexPolicy.IsUnifiedMxiEnabled(_settings))
            {
                if (!_mxiStore.HasReadyIndex(root))
                {
                    yield return new(
                        [],
                        new SearchIndexStatus(
                            root,
                            SearchIndexPhase.Building,
                            Backend: SearchBackendKind.BuiltInSqlite,
                            IsFallback: fallbackInfo?.IsFallback ?? false,
                            BackendDetail: MacExplorer.Services.Impl.LocalizationText.Get("search.backend.detail.mxi_unified")),
                        false);
                }

                var mxiEntries = await QueryUnifiedMxiWithContentAsync(root, query, options, checked(limit + 1), includeAi, cancellationToken).ConfigureAwait(false);
                IReadOnlyList<FileSystemEntry> mxiResults = await MaterializeAsync(mxiEntries, limit, cancellationToken);
                if (combined is not null)
                {
                    foreach (var entry in mxiResults) combined[entry.FullPath] = entry;
                    mxiResults = combined.Values.Take(limit).ToArray();
                }
                yield return new(
                    mxiResults,
                    new SearchIndexStatus(
                        root,
                        SearchIndexPhase.Ready,
                        Backend: SearchBackendKind.BuiltInSqlite,
                        IsFallback: fallbackInfo?.IsFallback ?? false,
                        BackendDetail: fallbackInfo?.FallbackReason ?? MacExplorer.Services.Impl.LocalizationText.Get("search.backend.detail.mxi_unified")),
                    mxiEntries.Count > limit);
                continue;
            }

            // Legacy SQLite fallback when unified .mxi is disabled or not wired (unit tests).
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
                yield return new(
                    results,
                    observation.Status with
                    {
                        Backend = SearchBackendKind.BuiltInSqlite,
                        IsFallback = fallbackInfo?.IsFallback ?? false,
                        BackendDetail = fallbackInfo?.FallbackReason
                    },
                    entries.Count > limit);
                if (!observation.Status.IsBusy && !observation.Changed.IsCompleted) break;
                await observation.Changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                await Task.Delay(150, cancellationToken).ConfigureAwait(false);
            }
        }
        if (combined is not null)
            yield return new(combined.Values.Take(limit).ToArray(), new(directory, SearchIndexPhase.Ready), false);
    }

    private async Task<IReadOnlyList<SearchEntry>> QueryUnifiedMxiWithContentAsync(
        string root, SearchQuery query, SearchOptions options, int limit, bool includeAiTags, CancellationToken ct)
    {
        var ready = await _mxiStore!.EnsureRootReadyAsync(root, !options.HideDotFolders, ct).ConfigureAwait(false);
        var nameHits = ready
            ? await _mxiStore.QueryAsync(root, query, options, limit, ct).ConfigureAwait(false)
            : [];

        return await MergeContentAsync(nameHits, root, query, options, limit, includeAiTags, ct).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<SearchEntry>> MergeContentAsync(
        IReadOnlyList<SearchEntry> nameHits, string root, SearchQuery query, SearchOptions options,
        int limit, bool includeAiTags, CancellationToken ct)
    {
        if (!FeatureAccess.CanUse(PremiumFeature.ContentSearch) || nameHits.Count >= limit)
            return nameHits;

        IReadOnlyList<SearchEntry> contentHits;
        try
        {
            contentHits = await _catalog.SearchContentAndAiPathsAsync(
                root, query, options, limit - nameHits.Count, includeAiTags, ct, _pinyin,
                nameHits.Select(e => e.Path).ToHashSet(Platforms.Abstractions.PlatformPath.Comparer)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return nameHits; }

        if (contentHits.Count == 0)
            return nameHits;

        var merged = new List<SearchEntry>(Math.Min(limit, nameHits.Count + contentHits.Count));
        var seen = new HashSet<string>(Platforms.Abstractions.PlatformPath.Comparer);
        for (var i = 0; i < nameHits.Count && merged.Count < limit; i++)
        {
            if (seen.Add(nameHits[i].Path))
                merged.Add(nameHits[i]);
        }
        for (var i = 0; i < contentHits.Count && merged.Count < limit; i++)
        {
            if (seen.Add(contentHits[i].Path))
                merged.Add(contentHits[i]);
        }
        return merged;
    }

    private async Task<IReadOnlyList<SearchEntry>?> TryQueryEverythingAsync(
        string root, SearchQuery query, SearchOptions options, int limit, CancellationToken ct)
    {
        if (_everything == null) return null;
        if (!_everything.Probe().IsAvailable) return null;
        try
        {
            var hits = await _everything.QueryAsync(root, query, options, limit, ct).ConfigureAwait(false);
            if (hits == null) return null;
            return await MergeContentAsync(hits, root, query, options, limit,
                _settings?.Get("SearchIncludeAiTags", true) ?? true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    private async Task<IReadOnlyList<SearchEntry>?> TryQueryNtfsAsync(
        string root, SearchQuery query, SearchOptions options, int limit, CancellationToken ct)
    {
        if (_ntfs == null || !_ntfs.SupportsVolume(root)) return null;
        if (_ntfs.GetServiceState() is not (NtfsServiceState.Running or NtfsServiceState.DirectAdmin))
            return null;
        try
        {
            var ready = await _ntfs.EnsureVolumeReadyAsync(root, ct).ConfigureAwait(false);
            if (!ready) return null;
            var hits = await _ntfs.QueryAsync(root, query, options, limit, ct).ConfigureAwait(false);
            if (hits == null) return null;
            return await MergeContentAsync(hits, root, query, options, limit,
                _settings?.Get("SearchIncludeAiTags", true) ?? true, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return null; }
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
                            yield return new(results.Take(limit).ToArray(), new(root, SearchIndexPhase.Ready, IsLiveScan: true, Backend: SearchBackendKind.LiveScan), true);
                            yield break;
                        }
                    }
                    if (entry.IsDirectory && !entry.IsSymbolicLink && entry.Name is not ".git" and not "node_modules")
                        pending.Enqueue(entry.FullPath);
                }
                yield return new(results.ToArray(), new(root, SearchIndexPhase.Building, IsLiveScan: true, Backend: SearchBackendKind.LiveScan), false);
            }
        }
        yield return new(results.ToArray(), new(root, SearchIndexPhase.Ready, IsLiveScan: true, Backend: SearchBackendKind.LiveScan), false);
    }
}
