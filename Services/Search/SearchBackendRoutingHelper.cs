namespace MacExplorer.Services.Search;

/// <summary>
/// Shared routing predicate ensuring startup indexing, manual Settings indexing, and search queries
/// strictly honor the single active backend and never crawl volumes already served by Everything or
/// the NTFS MFT+USN helper service.
/// </summary>
public static class SearchBackendRoutingHelper
{
    public static bool IsNtfsReady(INtfsIndexProvider? ntfs)
        => ntfs != null && ntfs.GetServiceState() is NtfsServiceState.Running or NtfsServiceState.DirectAdmin;

    public static bool IsRootCoveredByFastBackend(
        string root,
        IExternalFilenameIndex? everything,
        INtfsIndexProvider? ntfs)
    {
        if (everything?.Probe().IsAvailable == true)
            return true;
        if (IsNtfsReady(ntfs) && !string.IsNullOrWhiteSpace(root) && ntfs!.SupportsVolume(root))
            return true;
        return false;
    }

    public static List<string> FilterSqliteCrawlRoots(
        IReadOnlyList<string> roots,
        IExternalFilenameIndex? everything,
        INtfsIndexProvider? ntfs)
    {
        var result = new List<string>(roots.Count);
        if (roots.Count == 0 || everything?.Probe().IsAvailable == true)
            return result;

        var ntfsReady = IsNtfsReady(ntfs);
        for (var i = 0; i < roots.Count; i++)
        {
            var root = roots[i];
            if (ntfsReady && ntfs!.SupportsVolume(root))
                continue;
            result.Add(root);
        }
        return result;
    }
}
