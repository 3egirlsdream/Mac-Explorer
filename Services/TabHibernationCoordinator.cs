using System.Diagnostics;
using MacExplorer.ViewModels;

namespace MacExplorer.Services;

/// <summary>Hibernates long-idle background local folder tabs to local disk cache and wakes them on demand.</summary>
internal sealed class TabHibernationCoordinator : IDisposable
{
    internal static readonly TimeSpan DefaultIdleThreshold = TimeSpan.FromMinutes(15);
    internal const int DefaultHotBackgroundTabLimit = 3;
    internal const int DefaultMaxTabsPerSweep = 2;

    private readonly TabHibernationStore _store;
    private readonly string _windowSessionId;
    private readonly TimeSpan _idleThreshold;
    private readonly int _hotBackgroundTabLimit;
    private readonly int _maxTabsPerSweep;
    private readonly object _stateLock = new();
    private readonly HashSet<Guid> _wakingTabs = [];
    private int _sweeping;
    private bool _disposed;

    private bool IsDisposed => Volatile.Read(ref _disposed);

    private bool IsWaking(Guid tabId)
    {
        lock (_stateLock) return _wakingTabs.Contains(tabId);
    }

    private bool TryBeginWake(Guid tabId)
    {
        lock (_stateLock)
        {
            if (_disposed) return false;
            return _wakingTabs.Add(tabId);
        }
    }

    private void EndWake(Guid tabId)
    {
        lock (_stateLock) _wakingTabs.Remove(tabId);
    }

    internal TabHibernationCoordinator(
        TabHibernationStore? store = null,
        string? windowSessionId = null,
        TimeSpan? idleThreshold = null,
        int hotBackgroundTabLimit = DefaultHotBackgroundTabLimit,
        int maxTabsPerSweep = DefaultMaxTabsPerSweep)
    {
        _store = store ?? TabHibernationStore.Default;
        _windowSessionId = windowSessionId ?? TabHibernationStore.CreateWindowSessionId();
        _idleThreshold = idleThreshold ?? DefaultIdleThreshold;
        _hotBackgroundTabLimit = Math.Max(0, hotBackgroundTabLimit);
        _maxTabsPerSweep = Math.Max(1, maxTabsPerSweep);
        _store.RegisterWindowSession(_windowSessionId);
    }

    internal string WindowSessionId => _windowSessionId;
    internal TabHibernationStore Store => _store;

    internal IReadOnlyList<ExplorerTabViewModel> SelectCandidates(
        IReadOnlyList<ExplorerTabViewModel> tabs,
        IReadOnlyCollection<ExplorerTabViewModel> visiblePanes,
        DateTime utcNow)
    {
        if (tabs.Count <= visiblePanes.Count + _hotBackgroundTabLimit)
            return [];

        var visibleSet = visiblePanes.ToHashSet();
        var background = tabs
            .Where(tab => !visibleSet.Contains(tab))
            .OrderByDescending(tab => tab.LastActiveUtc)
            .ToArray();

        if (background.Length <= _hotBackgroundTabLimit)
            return [];

        var candidates = new List<ExplorerTabViewModel>(_maxTabsPerSweep);
        for (var i = _hotBackgroundTabLimit; i < background.Length && candidates.Count < _maxTabsPerSweep; i++)
        {
            var tab = background[i];
            if (tab.IsHibernated || IsWaking(tab.Id)) continue;
            if (utcNow - tab.LastActiveUtc < _idleThreshold) continue;
            if (!tab.FileList.CanHibernate) continue;
            candidates.Add(tab);
        }
        return candidates;
    }

    internal async Task<int> SweepAsync(
        IReadOnlyList<ExplorerTabViewModel> tabs,
        IReadOnlyCollection<ExplorerTabViewModel> visiblePanes,
        DateTime? utcNow = null,
        CancellationToken cancellationToken = default)
    {
        if (IsDisposed || Interlocked.Exchange(ref _sweeping, 1) != 0) return 0;
        try
        {
            var now = utcNow ?? DateTime.UtcNow;
            var candidates = SelectCandidates(tabs, visiblePanes, now);
            if (candidates.Count == 0) return 0;

            var hibernatedCount = 0;
            foreach (var tab in candidates)
            {
                if (IsDisposed || cancellationToken.IsCancellationRequested) break;
                if (!tabs.Contains(tab) || visiblePanes.Contains(tab) || tab.IsHibernated || !tab.FileList.CanHibernate)
                    continue;
                if (await HibernateTabAsync(tab, candidate => visiblePanes.Contains(candidate) || !tabs.Contains(candidate), cancellationToken))
                    hibernatedCount++;
            }
            return hibernatedCount;
        }
        finally
        {
            Volatile.Write(ref _sweeping, 0);
        }
    }

    internal Task<bool> HibernateTabAsync(ExplorerTabViewModel tab, CancellationToken cancellationToken = default)
        => HibernateTabAsync(tab, isVisible: null, cancellationToken);

    internal async Task<bool> HibernateTabAsync(
        ExplorerTabViewModel tab,
        Func<ExplorerTabViewModel, bool>? isVisible,
        CancellationToken cancellationToken = default)
    {
        if (IsDisposed
            || tab.IsHibernated
            || IsWaking(tab.Id)
            || isVisible?.Invoke(tab) == true
            || !tab.FileList.CanHibernate)
            return false;

        var stopwatch = Stopwatch.StartNew();
        var expectedPath = tab.FileList.CurrentPath;
        var expectedLastActiveUtc = tab.LastActiveUtc;
        var snapshot = tab.FileList.CaptureHibernationSnapshot(tab.Id, tab.Title, tab.CachedListState, tab.IsSplitSidebarOpen);
        string? path;
        try
        {
            path = await _store.WriteAsync(_windowSessionId, snapshot, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (!tab.IsHibernated) _store.Delete(_windowSessionId, tab.Id);
            return false;
        }

        if (path == null
            || IsDisposed
            || cancellationToken.IsCancellationRequested
            || tab.IsHibernated
            || IsWaking(tab.Id)
            || isVisible?.Invoke(tab) == true
            || !tab.FileList.CanHibernate
            || !string.Equals(tab.FileList.CurrentPath, expectedPath, StringComparison.Ordinal)
            || tab.LastActiveUtc != expectedLastActiveUtc)
        {
            if (!tab.IsHibernated) _store.Delete(_windowSessionId, tab.Id);
            return false;
        }

        var entriesReleased = tab.FileList.EnterHibernation();
        tab.HibernationSnapshotPath = path;
        tab.IsHibernated = true;
        stopwatch.Stop();

        if (MemoryDiagnostics.IsEnabled)
        {
            MemoryDiagnostics.Record("memory.tab_hibernated",
                new TabHibernationReport("hibernate", tab.DiagnosticId, entriesReleased, stopwatch.Elapsed.TotalMilliseconds, true));
        }
        return true;
    }

    internal async Task<bool> WakeTabAsync(ExplorerTabViewModel tab, Action<ExplorerTabViewModel>? onRestored = null, CancellationToken cancellationToken = default)
    {
        if (IsDisposed)
            return false;
        if (!tab.IsHibernated)
        {
            if (!string.IsNullOrEmpty(tab.HibernationSnapshotPath))
                DiscardTab(tab);
            return false;
        }
        if (!TryBeginWake(tab.Id))
            return false;

        var stopwatch = Stopwatch.StartNew();
        var expectedPath = tab.FileList.CurrentPath;
        TabHibernationSnapshot? snapshot = null;
        try
        {
            snapshot = await _store.ReadAsync(_windowSessionId, tab.Id, cancellationToken);
            if (IsDisposed || tab.FileList.IsDisposed || !IsWaking(tab.Id))
                return false;

            // If the user already navigated directly while ReadAsync was in flight,
            // do not overwrite the new destination with the hibernated snapshot.
            if (!tab.IsHibernated
                || !tab.FileList.IsHibernated
                || !string.Equals(tab.FileList.CurrentPath, expectedPath, StringComparison.Ordinal))
            {
                var sameTarget = string.Equals(tab.FileList.CurrentPath, expectedPath, StringComparison.Ordinal);
                _store.Delete(_windowSessionId, tab.Id);
                tab.HibernationSnapshotPath = null;
                tab.IsHibernated = false;
                tab.LastActiveUtc = DateTime.UtcNow;
                if (sameTarget)
                {
                    if (snapshot?.ListState != null && tab.CachedListState == null)
                        tab.CachedListState = snapshot.ListState;
                    if (snapshot?.IsSplitSidebarOpen is { } earlySplitSidebarOpen)
                        tab.IsSplitSidebarOpen = earlySplitSidebarOpen;
                    onRestored?.Invoke(tab);
                }
                return false;
            }

            tab.IsHibernated = false;
            tab.LastActiveUtc = DateTime.UtcNow;
            bool stayedAtTarget;
            try
            {
                stayedAtTarget = await tab.FileList.WakeFromHibernationAsync(snapshot);
            }
            finally
            {
                _store.Delete(_windowSessionId, tab.Id);
                tab.HibernationSnapshotPath = null;
            }
            if (IsDisposed || tab.FileList.IsDisposed) return false;

            if (!stayedAtTarget)
                return false;

            if (snapshot?.ListState != null)
                tab.CachedListState = snapshot.ListState;
            if (snapshot?.IsSplitSidebarOpen is { } splitSidebarOpen)
                tab.IsSplitSidebarOpen = splitSidebarOpen;
            onRestored?.Invoke(tab);
            stopwatch.Stop();

            if (MemoryDiagnostics.IsEnabled)
            {
                MemoryDiagnostics.Record("memory.tab_woken",
                    new TabHibernationReport("wake", tab.DiagnosticId, tab.FileList.Entries.Count, stopwatch.Elapsed.TotalMilliseconds, snapshot != null));
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            EndWake(tab.Id);
        }
    }

    internal void DiscardTab(ExplorerTabViewModel tab)
    {
        EndWake(tab.Id);
        if (tab.IsHibernated || !string.IsNullOrEmpty(tab.HibernationSnapshotPath))
        {
            _store.Delete(_windowSessionId, tab.Id);
            tab.HibernationSnapshotPath = null;
            tab.IsHibernated = false;
        }
    }

    internal void ClearAll()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _wakingTabs.Clear();
        }
        _store.DeleteWindow(_windowSessionId);
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
            _wakingTabs.Clear();
        }
        _store.DeleteWindow(_windowSessionId);
    }
}
