using MacExplorer.Models;
using MacExplorer.Services;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private bool _isHibernated;
    private bool _isWakingFromHibernation;

    internal bool IsHibernated => _isHibernated;
    internal bool IsWakingFromHibernation => _isWakingFromHibernation;
    internal bool IsDisposed => _disposed;

    internal bool CanHibernate => !_disposed
        && !_isHibernated
        && !IsLoading
        && !IsDirectoryLoading
        && !IsHomePage
        && !IsCustomWorkspacePage
        && !IsSearchMode
        && !IsArchiveView
        && !IsRemoteView
        && !IsAiView
        && !IsTagView
        && !IsDeliveryStaging
        && !string.IsNullOrWhiteSpace(CurrentPath)
        && Path.IsPathFullyQualified(CurrentPath);

    private const int MaxPersistedSelectedPaths = 4096;

    internal TabHibernationSnapshot CaptureHibernationSnapshot(Guid tabId, string title, FileListTabViewState? listState,
        bool? isSplitSidebarOpen = null)
    {
        var (history, historyIndex) = _navigation.CaptureHibernationHistory();
        var selectedPaths = SelectedEntries.Count > 0
            ? SelectedEntries.Select(entry => entry.FullPath).Distinct(StringComparer.Ordinal).Take(MaxPersistedSelectedPaths).ToArray()
            : [];
        var expandedTreePaths = ViewMode == ViewMode.Tree && _treeBranches.Count > 0
            ? _treeBranches.Keys.Order(StringComparer.Ordinal).ToArray()
            : [];
        var millerColumnPaths = ViewMode == ViewMode.Column && _columnBranches.Count > 1
            ? _columnBranches.Skip(1).Select(branch => branch.State.DirectoryPath).ToArray()
            : [];
        return new TabHibernationSnapshot(
            TabHibernationSnapshot.CurrentVersion,
            tabId,
            CurrentPath,
            title,
            CaptureTabViewState(),
            listState,
            selectedPaths,
            expandedTreePaths,
            millerColumnPaths,
            history,
            historyIndex,
            DateTime.UtcNow,
            ViewMode == ViewMode.Column ? ActiveColumnIndex : 0,
            isSplitSidebarOpen);
    }

    internal void ExitHibernationForDirectAction()
    {
        if (!_isHibernated) return;
        _isHibernated = false;
        _directoryNotificationsPaused = false;
        OnPropertyChanged(nameof(IsHibernated));
    }

    internal int EnterHibernation()
    {
        if (_disposed || _isHibernated) return 0;
        var releasedEntries = Entries.Count;
        _isHibernated = true;
        _directoryNotificationsPaused = true;

        CancelDocumentIndex();
        CancelQueuedMetadataLoad();
        StopDirectoryWork();
        ClearSelection();
        (SelectedEntries as MacExplorer.Collections.RangeObservableCollection<FileSystemEntry>)?.TrimExcess();
        _selectedEntriesSet.TrimExcess();
        _selectionFlaggedEntries.TrimExcess();
        _lastClickedEntry = null;
        _lastClickedPath = null;
        CurrentMetadata = null;
        if (Entries.Count > 0)
        {
            Entries.Clear();
            Entries = new MacExplorer.Collections.RangeObservableCollection<FileSystemEntry>();
        }
        else if (Entries is MacExplorer.Collections.RangeObservableCollection<FileSystemEntry> rangeEntries)
        {
            rangeEntries.TrimExcess();
        }
        _sortFilter.ClearEntries();
        StopTreeWork();
        ClearColumnBranchesForHibernation();
        _navigation.ClearSearchSnapshots();
        OnPropertyChanged(nameof(IsHibernated));
        OnPropertyChanged(nameof(StatusSummaryText));
        return releasedEntries;
    }

    private bool IsStillAtWakeTarget(string targetPath)
        => !_disposed
           && !_isHibernated
           && !IsHomePage
           && !IsCustomWorkspacePage
           && !IsSearchMode
           && !IsArchiveView
           && !IsRemoteView
           && !IsAiView
           && !IsTagView
           && !IsDeliveryStaging
           && PathsEqual(CurrentPath, targetPath);

    internal async Task<bool> WakeFromHibernationAsync(TabHibernationSnapshot? snapshot)
    {
        if (_disposed || !_isHibernated) return false;
        _isHibernated = false;
        _directoryNotificationsPaused = false;
        _isWakingFromHibernation = true;
        OnPropertyChanged(nameof(IsHibernated));
        OnPropertyChanged(nameof(IsWakingFromHibernation));
        try
        {
            var targetPath = !string.IsNullOrWhiteSpace(snapshot?.CurrentPath)
                ? snapshot.CurrentPath
                : CurrentPath;
            if (string.IsNullOrWhiteSpace(targetPath)) return false;

            if (snapshot?.ViewState != null)
                PrepareTabViewState(targetPath, snapshot.ViewState);

            await NavigateToAsync(targetPath);
            if (!IsStillAtWakeTarget(targetPath)) return false;

            if (snapshot is { History.Length: > 0 } && !_navigation.HasHistory)
                _navigation.RestoreHibernationHistory(snapshot.History, snapshot.HistoryIndex);

            if (snapshot is { ExpandedTreePaths.Length: > 0 } && ViewMode == ViewMode.Tree)
            {
                foreach (var expandedPath in snapshot.ExpandedTreePaths)
                {
                    if (!string.IsNullOrWhiteSpace(expandedPath) && !_treeBranches.ContainsKey(expandedPath))
                        _treeBranches.Add(expandedPath, new TreeBranch());
                }
                if (_treeBranches.Count > 0)
                    await RestoreTreeBranchesAsync();
                if (!IsStillAtWakeTarget(targetPath)) return false;
            }

            if (snapshot is { MillerColumnPaths.Length: > 0 } && ViewMode == ViewMode.Column)
            {
                for (var col = 0; col < snapshot.MillerColumnPaths.Length && IsStillAtWakeTarget(targetPath); col++)
                {
                    var nextDir = snapshot.MillerColumnPaths[col];
                    if (col >= _columnBranches.Count) break;
                    var match = _columnBranches[col].State.Entries
                        .FirstOrDefault(entry => PathsEqual(entry.FullPath, nextDir));
                    if (match == null) break;
                    await OpenColumnForFolderAsync(col, match);
                    if (!IsStillAtWakeTarget(targetPath)) return false;
                }
            }

            if (ViewMode == ViewMode.Column && _columnBranches.Count > 0 && snapshot != null && IsStillAtWakeTarget(targetPath))
            {
                var targetColumnIndex = Math.Clamp(snapshot.ActiveColumnIndex, 0, _columnBranches.Count - 1);
                if (ActiveColumnIndex != targetColumnIndex)
                {
                    ActiveColumnIndex = targetColumnIndex;
                    OnPropertyChanged(nameof(ActiveColumnIndex));
                }
            }

            if (snapshot is { SelectedPaths.Length: > 0 } && IsStillAtWakeTarget(targetPath))
            {
                var wanted = new HashSet<string>(snapshot.SelectedPaths, StringComparer.Ordinal);
                IReadOnlyList<FileSystemEntry> sourceEntries;
                if (ViewMode == ViewMode.Tree && _treeVisibleEntries.Count > 0)
                    sourceEntries = _treeVisibleEntries;
                else if (ViewMode == ViewMode.Column && _columnBranches.Count > 0)
                {
                    var activeCol = Math.Clamp(ActiveColumnIndex, 0, _columnBranches.Count - 1);
                    sourceEntries = _columnBranches[activeCol].State.Entries;
                    if (!sourceEntries.Any(entry => wanted.Contains(entry.FullPath)))
                    {
                        foreach (var branch in _columnBranches)
                        {
                            if (branch.State.Entries.Any(entry => wanted.Contains(entry.FullPath)))
                            {
                                sourceEntries = branch.State.Entries;
                                break;
                            }
                        }
                    }
                }
                else
                    sourceEntries = Entries;

                var restored = sourceEntries.Where(entry => wanted.Contains(entry.FullPath)).ToArray();
                if (restored.Length > 0)
                    ReplaceSelection(restored, restored[0]);
            }

            return IsStillAtWakeTarget(targetPath);
        }
        finally
        {
            _isWakingFromHibernation = false;
            OnPropertyChanged(nameof(IsWakingFromHibernation));
        }
    }
}
