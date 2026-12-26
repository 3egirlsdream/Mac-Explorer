namespace MacExplorer.Services.Search;

/// <summary>Automatically selected search backend kind (read-only display; no manual dropdown).</summary>
public enum SearchBackendKind
{
    Everything,
    NtfsMftUsn,
    BuiltInSqlite,
    LiveScan,
    Unavailable
}

public enum NtfsServiceState
{
    NotSupported,
    NotInstalled,
    Stopped,
    Running,
    AccessError,
    DirectAdmin
}

public sealed record ActiveSearchBackendInfo(
    SearchBackendKind Kind,
    string? Version,
    string? Detail,
    bool IsFallback,
    string? FallbackReason,
    NtfsServiceState NtfsState,
    bool EverythingSupportsFolderSizes)
{
    public string DisplayName => Kind switch
    {
        SearchBackendKind.Everything => string.IsNullOrWhiteSpace(Version) ? "Everything" : $"Everything {Version}",
        SearchBackendKind.NtfsMftUsn => Impl.LocalizationText.Get("search.backend.ntfs"),
        SearchBackendKind.BuiltInSqlite => Impl.LocalizationText.Get("search.backend.builtin"),
        SearchBackendKind.LiveScan => Impl.LocalizationText.Get("search.backend.live"),
        _ => Impl.LocalizationText.Get("search.backend.unavailable")
    };

    public string ShortLabel => Kind switch
    {
        SearchBackendKind.Everything => "Everything",
        SearchBackendKind.NtfsMftUsn => Impl.LocalizationText.Get("search.backend.ntfs_short"),
        SearchBackendKind.BuiltInSqlite => Impl.LocalizationText.Get("search.backend.builtin_short"),
        SearchBackendKind.LiveScan => Impl.LocalizationText.Get("search.backend.live_short"),
        _ => Impl.LocalizationText.Get("search.backend.unavailable")
    };
}

public sealed record ExternalIndexProbeResult(
    bool IsAvailable,
    string? Version = null,
    string? InstanceName = null,
    string? UnavailableReason = null,
    bool SupportsFolderSizes = false);

public sealed record DirectFolderSizeItem(string Path, long Bytes);

/// <summary>Optional external filename index (Everything IPC on Windows).</summary>
public interface IExternalFilenameIndex
{
    ExternalIndexProbeResult Probe(bool forceRefresh = false);

    Task<IReadOnlyList<SearchEntry>?> QueryAsync(
        string scopeRoot,
        SearchQuery query,
        SearchOptions options,
        int limit,
        CancellationToken ct = default);

    Task<IReadOnlyList<DirectFolderSizeItem>?> TryGetDirectChildFolderSizesAsync(
        string directoryPath,
        CancellationToken ct = default);
}

public sealed record NtfsVolumeInfo(
    char DriveLetter,
    string RootPath,
    ulong VolumeSerial,
    ulong JournalId,
    long FirstUsn,
    long NextUsn);

/// <summary>Tier-2 built-in NTFS MFT + USN provider (via read-only helper service or elevated direct access).</summary>
public interface INtfsIndexProvider
{
    NtfsServiceState GetServiceState(bool forceRefresh = false);
    string? LastError { get; }
    bool SupportsVolume(string path);
    bool HasReadyIndex(string path);
    event Action? StateChanged;
    event Action<IReadOnlyList<string>>? DirectoriesChanged;

    Task<IReadOnlyList<SearchEntry>?> QueryAsync(
        string scopeRoot,
        SearchQuery query,
        SearchOptions options,
        int limit,
        CancellationToken ct = default);

    Task<bool> EnsureVolumeReadyAsync(string path, CancellationToken ct = default);

    /// <summary>Builds the NTFS snapshot (if missing) or replays USN and persists it to disk for explicit manual indexing.</summary>
    Task<bool> BuildOrRefreshVolumeAsync(string path, CancellationToken ct = default)
        => EnsureVolumeReadyAsync(path, ct);

    /// <summary>Returns the on-disk size in bytes of the volume's persisted MXI snapshot, or 0 if not built yet.</summary>
    long GetSnapshotBytes(string path) => 0;

    /// <summary>Optional hook called when a search surface opens so the active NTFS volume can prewarm asynchronously.</summary>
    void NotifySearchActive(string? scopeRoot = null) { }

    /// <summary>Optional hook called once all search surfaces close to drop in-memory snapshots and FRN maps immediately.</summary>
    void ReleaseInMemoryCache(bool compactMemory = true) { }

    Task<bool> InstallServiceWithUacAsync(CancellationToken ct = default);
    Task<bool> StartServiceWithUacAsync(CancellationToken ct = default);
    Task<bool> StopServiceWithUacAsync(CancellationToken ct = default);
    Task<bool> UninstallServiceWithUacAsync(CancellationToken ct = default);
}

public interface ISearchBackendStatusProvider
{
    ActiveSearchBackendInfo Current { get; }
    ActiveSearchBackendInfo Resolve(string? scopeRoot = null, bool needsContentSearch = false, bool forceRefresh = false);
    void RefreshProbe();
    event Action? Changed;
}
