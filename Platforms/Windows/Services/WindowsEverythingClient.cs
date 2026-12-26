using MacExplorer.Platforms.Windows.Native;
using MacExplorer.Services.Search;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsEverythingClient(ISettingsService? settings = null) : IExternalFilenameIndex, IDisposable
{
    private static readonly TimeSpan ProbeCacheTtl = TimeSpan.FromSeconds(5);
    private readonly object _gate = new();
    private ExternalIndexProbeResult? _cachedProbe;
    private long _cachedTick;

    private long _probeGeneration;
    private long _appliedGeneration;
    private bool _sizeProbeEnabled;

    public ExternalIndexProbeResult Probe(bool forceRefresh = false)
    {
        var sizes = FolderSizeSettings.IsEnabled(settings);
        long gen;
        lock (_gate)
        {
            if (!forceRefresh && _cachedProbe != null && sizes == _sizeProbeEnabled
                && Environment.TickCount64 - _cachedTick < ProbeCacheTtl.TotalMilliseconds)
                return _cachedProbe;
            gen = ++_probeGeneration;
        }

        ExternalIndexProbeResult result;
        try { result = WindowsEverythingIpcNative.Probe(sizes); }
        catch (Exception e) { result = new(false, UnavailableReason: e.Message); }

        lock (_gate)
        {
            if (gen >= _appliedGeneration)
            {
                _appliedGeneration = gen;
                _sizeProbeEnabled = sizes;
                _cachedTick = Environment.TickCount64;
                _cachedProbe = result;
            }
            return _cachedProbe ?? result;
        }
    }

    public async Task<IReadOnlyList<SearchEntry>?> QueryAsync(
        string scopeRoot,
        SearchQuery query,
        SearchOptions options,
        int limit,
        CancellationToken ct = default)
    {
        if (limit <= 0 || query.IsEmpty)
            return [];

        var probe = Probe();
        if (!probe.IsAvailable)
            return null;

        var evQuery = EverythingIpcPayloadParser.BuildEverythingQuery(scopeRoot, query);
        var maxRequest = (uint)Math.Clamp(limit * 2L, 64L, 5_000L);
        var parsed = await WindowsEverythingIpcNative.QueryAsync(
            evQuery,
            maxRequest,
            EverythingIpcPayloadParser.DefaultRequestFlags,
            timeoutMs: 2500,
            ct).ConfigureAwait(false);

        if (parsed == null)
        {
            InvalidateProbe(MacExplorer.Services.Impl.LocalizationText.Get("search.backend.reason.everything_timeout"));
            return null;
        }

        var exact = string.Join(" ", query.NameTerms);
        var results = new SortedSet<(int Rank, SearchEntry Entry)>(
            Comparer<(int Rank, SearchEntry Entry)>.Create((x, y) =>
            {
                int order = x.Rank.CompareTo(y.Rank);
                if (order == 0) order = string.CompareOrdinal(x.Entry.NameKey, y.Entry.NameKey);
                return order != 0 ? order : string.CompareOrdinal(x.Entry.Path, y.Entry.Path);
            }));
        foreach (var item in parsed.Items)
        {
            ct.ThrowIfCancellationRequested();
            if (!options.IsVisible(item.FullPath, item.Name, item.IsDirectory, scopeRoot))
                continue;

            var hit = new SearchEntry(
                item.FullPath,
                item.Name,
                item.ParentPath,
                item.Extension,
                SearchQuery.Fold(item.Name),
                string.Empty,
                SearchQuery.Fold(item.ParentPath),
                item.IsDirectory ? 0 : item.Size,
                item.IsDirectory,
                item.IsHidden,
                item.CreatedUtcTicks,
                item.ModifiedUtcTicks,
                item.IsSymbolicLink);
            results.Add((query.NameRank(hit.NameKey, exact), hit));
            if (results.Count > limit) results.Remove(results.Max);
        }

        return results.Select(hit => hit.Entry).ToArray();
    }

    public async Task<IReadOnlyList<DirectFolderSizeItem>?> TryGetDirectChildFolderSizesAsync(
        string directoryPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return null;

        var probe = Probe();
        if (!probe.IsAvailable || !probe.SupportsFolderSizes)
            return null;

        var normalized = directoryPath.TrimEnd('\\');
        if (normalized.Length == 2 && normalized[1] == ':')
            normalized += "\\";
        var query = $"folder: parent:\"{normalized}\"";
        var parsed = await WindowsEverythingIpcNative.QueryAsync(
            query,
            maxResults: 2_000,
            EverythingIpcPayloadParser.RequestFullPathAndName | EverythingIpcPayloadParser.RequestSize,
            timeoutMs: 1500,
            ct).ConfigureAwait(false);

        if (parsed == null || parsed.Items.Count == 0)
            return null;

        var items = new List<DirectFolderSizeItem>(parsed.Items.Count);
        foreach (var item in parsed.Items)
        {
            if (item.IsDirectory && item.HasKnownSize)
                items.Add(new DirectFolderSizeItem(item.FullPath, item.Size));
        }
        return items.Count > 0 ? items : null;
    }

    private void InvalidateProbe(string reason)
    {
        lock (_gate)
        {
            _appliedGeneration = ++_probeGeneration;
            _cachedProbe = new ExternalIndexProbeResult(false, UnavailableReason: reason);
            _cachedTick = Environment.TickCount64;
        }
    }

    public void Dispose() => WindowsEverythingIpcNative.Shutdown();
}
