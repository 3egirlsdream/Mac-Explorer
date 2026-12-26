namespace MacExplorer.Services.Search;

/// <summary>
/// Automatically selects the best available search backend in fixed priority order
/// (no manual user dropdown):
/// 1. Everything IPC (Windows)
/// 2. Built-in NTFS MFT + USN (Windows helper service or elevated direct access)
/// 3. Built-in SQLite Index (fallback / macOS / non-NTFS / content+OCR+AI)
/// </summary>
public sealed class SearchBackendStatusProvider : ISearchBackendStatusProvider
{
    private readonly IExternalFilenameIndex? _everything;
    private readonly INtfsIndexProvider? _ntfs;
    private readonly object _gate = new();
    private ActiveSearchBackendInfo _current;

    public event Action? Changed;

    public SearchBackendStatusProvider(
        IExternalFilenameIndex? everything = null,
        INtfsIndexProvider? ntfs = null)
    {
        _everything = everything;
        _ntfs = ntfs;
        if (_ntfs != null)
            _ntfs.StateChanged += OnProviderStateChanged;
        _current = OperatingSystem.IsWindows()
            ? new(SearchBackendKind.BuiltInSqlite, null, null, false, null, NtfsServiceState.NotSupported, false)
            : ComputeStatus(scopeRoot: null, needsContentSearch: false, forceRefresh: false);
        if (OperatingSystem.IsWindows() && (_everything != null || _ntfs != null))
            RefreshProbe();
    }

    public ActiveSearchBackendInfo Current
    {
        get { lock (_gate) return _current; }
    }

    public ActiveSearchBackendInfo Resolve(string? scopeRoot = null, bool needsContentSearch = false, bool forceRefresh = false)
    {
        var info = ComputeStatus(scopeRoot, needsContentSearch, forceRefresh);
        if (scopeRoot == null && !needsContentSearch)
        {
            var notify = false;
            lock (_gate)
            {
                if (_current != info)
                {
                    _current = info;
                    notify = true;
                }
            }
            if (notify)
                Changed?.Invoke();
        }
        return info;
    }

    private Task? _refresh;

    public void RefreshProbe()
    {
        if (!OperatingSystem.IsWindows()) { Resolve(forceRefresh: true); return; }
        lock (_gate)
            if (_refresh is not { IsCompleted: false })
                _refresh = Task.Run(() =>
                {
                    try { Resolve(forceRefresh: true); }
                    catch (ObjectDisposedException) { }
                });
    }

    private void OnProviderStateChanged() => Resolve();

    private ActiveSearchBackendInfo ComputeStatus(string? scopeRoot, bool needsContentSearch, bool forceRefresh)
    {
        var evProbe = _everything?.Probe(forceRefresh);
        var ntfsState = _ntfs?.GetServiceState(forceRefresh) ?? NtfsServiceState.NotSupported;

        // Content/OCR/AI queries always use the SQLite catalog; keep Everything/NTFS probe state attached for UI.
        if (needsContentSearch)
        {
            return new ActiveSearchBackendInfo(
                SearchBackendKind.BuiltInSqlite,
                Version: null,
                Detail: Impl.LocalizationText.Get("search.backend.detail.content_sqlite"),
                IsFallback: false,
                FallbackReason: null,
                NtfsState: ntfsState,
                EverythingSupportsFolderSizes: evProbe?.SupportsFolderSizes ?? false);
        }

        // Virtual / non-rooted / remote UNC paths use live scan unless Everything indexes them.
        var isRemoteUnc = !string.IsNullOrWhiteSpace(scopeRoot)
                          && (SmbAddress.TryParseUncShareRoot(scopeRoot, out _, out _)
                              || SmbAddress.TryParseUncHost(scopeRoot, out _));
        if (!string.IsNullOrWhiteSpace(scopeRoot)
            && (!Path.IsPathFullyQualified(scopeRoot) || VirtualPath.IsRemotePath(scopeRoot)))
        {
            return new ActiveSearchBackendInfo(
                SearchBackendKind.LiveScan,
                Version: null,
                Detail: Impl.LocalizationText.Get("search.backend.detail.live_scan"),
                IsFallback: false,
                FallbackReason: null,
                NtfsState: ntfsState,
                EverythingSupportsFolderSizes: evProbe?.SupportsFolderSizes ?? false);
        }

        // Tier 1: Everything IPC (Windows).
        if (evProbe is { IsAvailable: true })
        {
            return new ActiveSearchBackendInfo(
                SearchBackendKind.Everything,
                Version: evProbe.Version,
                Detail: string.IsNullOrWhiteSpace(evProbe.InstanceName)
                    ? Impl.LocalizationText.Get("search.backend.detail.everything")
                    : Impl.LocalizationText.Get("search.backend.detail.everything_instance", evProbe.InstanceName),
                IsFallback: false,
                FallbackReason: null,
                NtfsState: ntfsState,
                EverythingSupportsFolderSizes: evProbe.SupportsFolderSizes);
        }

        if (isRemoteUnc)
        {
            return new ActiveSearchBackendInfo(
                SearchBackendKind.LiveScan,
                Version: null,
                Detail: Impl.LocalizationText.Get("search.backend.detail.live_scan"),
                IsFallback: false,
                FallbackReason: null,
                NtfsState: ntfsState,
                EverythingSupportsFolderSizes: false);
        }

        // Tier 2: Built-in NTFS MFT + USN (helper service or elevated direct access).
        var ntfsUsable = ntfsState is NtfsServiceState.Running or NtfsServiceState.DirectAdmin
                         && (string.IsNullOrWhiteSpace(scopeRoot) || (_ntfs?.SupportsVolume(scopeRoot) ?? false));
        if (ntfsUsable)
        {
            var reason = _everything != null
                ? (evProbe?.UnavailableReason ?? Impl.LocalizationText.Get("search.backend.reason.no_everything"))
                : null;
            var detail = ntfsState == NtfsServiceState.DirectAdmin
                ? Impl.LocalizationText.Get("search.backend.detail.ntfs_admin")
                : Impl.LocalizationText.Get("search.backend.detail.ntfs_service");
            return new ActiveSearchBackendInfo(
                SearchBackendKind.NtfsMftUsn,
                Version: null,
                Detail: detail,
                IsFallback: _everything != null,
                FallbackReason: reason,
                NtfsState: ntfsState,
                EverythingSupportsFolderSizes: false);
        }

        // Tier 3: Built-in SQLite Index (macOS default, or Windows fallback when no Everything and no NTFS service).
        var isWindowsTierFallback = _everything != null || _ntfs != null;
        string? fallbackReason = null;
        if (isWindowsTierFallback)
        {
            fallbackReason = ntfsState switch
            {
                NtfsServiceState.Stopped => Impl.LocalizationText.Get("search.backend.reason.ntfs_stopped"),
                NtfsServiceState.AccessError => _ntfs?.LastError ?? Impl.LocalizationText.Get("search.backend.reason.ntfs_error"),
                _ => evProbe?.UnavailableReason ?? Impl.LocalizationText.Get("search.backend.reason.no_everything_or_service")
            };
        }

        return new ActiveSearchBackendInfo(
            SearchBackendKind.BuiltInSqlite,
            Version: null,
            Detail: isWindowsTierFallback
                ? fallbackReason
                : Impl.LocalizationText.Get("search.backend.detail.builtin_macos"),
            IsFallback: isWindowsTierFallback,
            FallbackReason: fallbackReason,
            NtfsState: ntfsState,
            EverythingSupportsFolderSizes: false);
    }
}
