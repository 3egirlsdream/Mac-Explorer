using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public partial class FileListViewModel
{
    private const int MaxMillerColumnDepth = 32;
    private const int ColumnKeyboardExpandDelayMs = 120;

    private sealed class MillerColumnBranch
    {
        public readonly MillerColumnState State;
        public CancellationTokenSource? Load;
        public CancellationTokenSource? Icons;

        public MillerColumnBranch(MillerColumnState state) => State = state;
    }

    private readonly List<MillerColumnBranch> _columnBranches = [];
    private readonly HashSet<string> _columnSubscriptions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _columnRefreshGate = new(2);
    private CancellationTokenSource? _columnExpandDebounceCts;
    private string? _columnRootPath;
    private int _columnProjectionVersion;
    private bool _isColumnInlinePreviewVisible;
    private bool _columnInlinePreviewPinnedByUser;
    private bool _aligningColumnOnExit;
    private bool _forcingColumnRootNavigation;

    public IReadOnlyList<MillerColumnState> MillerColumns { get; private set; } = [];
    public int ActiveColumnIndex { get; private set; }
    public int PeekingColumnIndex { get; private set; } = -1;
    public bool IsColumnView => ViewMode == ViewMode.Column && !IsHomePage && !IsCustomWorkspacePage;
    public bool IsColumnInlinePreviewVisible => _isColumnInlinePreviewVisible && IsColumnView;

    public event Action? MillerColumnsChanged;
    public event Action<int>? MillerColumnFocusRequested;

    /// <summary>
    /// Directory targeted by file creation, paste, drop-on-blank, and background context menu.
    /// In Column View this tracks the active column (or newly opened child directory when a folder is selected);
    /// in other views it stays equal to CurrentPath.
    /// </summary>
    public string ActiveOperationDirectory
    {
        get
        {
            if (ViewMode != ViewMode.Column || _columnBranches.Count == 0)
                return CurrentPath;

            var activeIndex = Math.Clamp(ActiveColumnIndex, 0, _columnBranches.Count - 1);
            if (activeIndex + 1 < _columnBranches.Count
                && SelectedEntries.Count == 1
                && PathsEqual(SelectedEntries[0].FullPath, _columnBranches[activeIndex + 1].State.DirectoryPath))
            {
                return _columnBranches[activeIndex + 1].State.DirectoryPath;
            }
            return _columnBranches[activeIndex].State.DirectoryPath;
        }
    }

    /// <summary>
    /// Deepest directory path currently open in Column View (used to keep breadcrumbs &amp; title synced).
    /// </summary>
    public string ActiveColumnBreadcrumbPath
    {
        get
        {
            if (ViewMode != ViewMode.Column || _columnBranches.Count == 0)
                return CurrentPath;
            return _columnBranches[^1].State.DirectoryPath;
        }
    }

    public bool CanExpandColumnEntry(FileSystemEntry entry)
    {
        if (ViewMode != ViewMode.Column || IsHomePage || IsCustomWorkspacePage || IsAiView || IsArchiveView)
            return false;
        if (CurrentPath == _fileService.TrashDirectory)
            return false;
        if (!entry.IsFolder || entry.IsVirtual || entry.IconKey == "app-bundle")
            return false;
        return Path.IsPathRooted(entry.FullPath) || VirtualPath.IsRemotePath(entry.FullPath);
    }

    internal bool TryFocusExistingColumnPath(string path)
    {
        if (ViewMode != ViewMode.Column || _columnBranches.Count == 0 || string.IsNullOrWhiteSpace(path))
            return false;

        for (var i = 0; i < _columnBranches.Count; i++)
        {
            if (!PathsEqual(_columnBranches[i].State.DirectoryPath, path))
                continue;

            FocusColumn(i, trimRight: true);
            return true;
        }
        return false;
    }

    internal void FocusColumn(int columnIndex, bool trimRight = false, bool clearSelection = true)
    {
        if (ViewMode != ViewMode.Column || _columnBranches.Count == 0) return;
        CancelPendingColumnExpand();
        columnIndex = Math.Clamp(columnIndex, 0, _columnBranches.Count - 1);
        ActiveColumnIndex = columnIndex;
        PeekingColumnIndex = -1;

        if (trimRight)
        {
            TrimColumnsAfter(columnIndex);
            _columnBranches[columnIndex].State.ExpandedChildPath = null;
        }

        if (clearSelection)
        {
            ClearSelection();
            CollapseAutoOpenedInfoPanelIfNeeded();
        }

        PublishMillerColumns();
        SyncColumnBreadcrumbs();
        MillerColumnFocusRequested?.Invoke(ActiveColumnIndex);
    }

    internal void FocusAndRevealColumn(int columnIndex)
    {
        if (ViewMode != ViewMode.Column || _columnBranches.Count == 0) return;
        CancelPendingColumnExpand();
        if (columnIndex >= _columnBranches.Count)
        {
            PeekingColumnIndex = -1;
            ActiveColumnIndex = _columnBranches.Count - 1;
            OnPropertyChanged(nameof(ActiveColumnIndex));
            OnPropertyChanged(nameof(ActiveOperationDirectory));
            PublishMillerColumns();
            SyncColumnBreadcrumbs();
            return;
        }
        columnIndex = Math.Clamp(columnIndex, 0, _columnBranches.Count - 1);
        var state = _columnBranches[columnIndex].State;
        var ancestorPath = state.ExpandedChildPath;
        var ancestor = ancestorPath != null
            ? state.Entries.FirstOrDefault(e => PathsEqual(e.FullPath, ancestorPath))
            : null;

        // Keep deeper columns intact so they slide smoothly rightward as the clicked column unfolds.
        ActiveColumnIndex = columnIndex;
        PeekingColumnIndex = !IsColumnInlinePreviewVisible && columnIndex >= _columnBranches.Count - 1
            ? -1
            : columnIndex;
        OnPropertyChanged(nameof(ActiveColumnIndex));
        OnPropertyChanged(nameof(ActiveOperationDirectory));

        if (ancestor != null)
            ReplaceSelection([ancestor], ancestor);
        else
            ClearSelection();

        PublishMillerColumns();
        SyncColumnBreadcrumbs();
        MillerColumnFocusRequested?.Invoke(columnIndex);
    }

    internal void RollBackToColumn(int columnIndex)
    {
        if (ViewMode != ViewMode.Column || _columnBranches.Count == 0) return;
        CancelPendingColumnExpand();
        columnIndex = Math.Clamp(columnIndex, 0, _columnBranches.Count - 1);
        var state = _columnBranches[columnIndex].State;
        var ancestorPath = state.ExpandedChildPath;
        var ancestor = ancestorPath != null
            ? state.Entries.FirstOrDefault(e => PathsEqual(e.FullPath, ancestorPath))
            : null;

        TrimColumnsAfter(columnIndex);
        state.ExpandedChildPath = null;
        ActiveColumnIndex = columnIndex;
        PeekingColumnIndex = -1;
        OnPropertyChanged(nameof(ActiveColumnIndex));
        OnPropertyChanged(nameof(ActiveOperationDirectory));
        CollapseAutoOpenedInfoPanelIfNeeded();

        if (ancestor != null)
            ReplaceSelection([ancestor], ancestor);
        else
            ClearSelection();

        PublishMillerColumns();
        SyncColumnBreadcrumbs();
        MillerColumnFocusRequested?.Invoke(columnIndex);
    }

    public void SelectColumnEntries(
        int columnIndex,
        IReadOnlyList<FileSystemEntry> selection,
        FileSystemEntry? primary,
        bool debounceFolderExpand = false)
    {
        if (ViewMode != ViewMode.Column || columnIndex < 0 || columnIndex >= _columnBranches.Count)
            return;

        CancelPendingColumnExpand();
        ActiveColumnIndex = columnIndex;
        PeekingColumnIndex = -1;
        OnPropertyChanged(nameof(ActiveColumnIndex));
        OnPropertyChanged(nameof(ActiveOperationDirectory));

        ReplaceSelection(selection, primary);

        if (selection.Count != 1)
        {
            TrimColumnsAfter(columnIndex);
            _columnBranches[columnIndex].State.ExpandedChildPath = null;
            CollapseAutoOpenedInfoPanelIfNeeded();
            PublishMillerColumns();
            SyncColumnBreadcrumbs();
            return;
        }

        var entry = selection[0];
        if (CanExpandColumnEntry(entry) && columnIndex + 1 < MaxMillerColumnDepth)
        {
            CollapseAutoOpenedInfoPanelIfNeeded();

            var alreadyOpen = columnIndex + 1 < _columnBranches.Count
                && PathsEqual(_columnBranches[columnIndex + 1].State.DirectoryPath, entry.FullPath);
            if (alreadyOpen)
            {
                TrimColumnsAfter(columnIndex + 1);
                _columnBranches[columnIndex].State.ExpandedChildPath = entry.FullPath;
                _columnBranches[columnIndex + 1].State.ExpandedChildPath = null;
                PublishMillerColumns();
                SyncColumnBreadcrumbs();
                return;
            }

            if (debounceFolderExpand)
            {
                _columnBranches[columnIndex].State.ExpandedChildPath = entry.FullPath;
                TrimColumnsAfter(columnIndex);
                PublishMillerColumns();
                SyncColumnBreadcrumbs();
                ScheduleDebouncedColumnExpand(columnIndex, entry);
            }
            else
            {
                _ = OpenColumnForFolderAsync(columnIndex, entry);
            }
            return;
        }

        // Terminal item (file / .app / non-expandable entry): trim deeper columns and summon InfoPanelView.
        TrimColumnsAfter(columnIndex);
        _columnBranches[columnIndex].State.ExpandedChildPath = null;
        PublishMillerColumns();
        SyncColumnBreadcrumbs();
        SummonInfoPanelForColumnFile(entry);
    }

    public void SelectSingleColumnEntry(int columnIndex, FileSystemEntry entry, bool debounceFolderExpand = false)
        => SelectColumnEntries(columnIndex, [entry], entry, debounceFolderExpand);

    public async Task OpenColumnForFolderAsync(int parentColumnIndex, FileSystemEntry folder)
    {
        if (ViewMode != ViewMode.Column || _disposed) return;
        if (parentColumnIndex < 0 || parentColumnIndex >= _columnBranches.Count) return;
        if (parentColumnIndex + 1 >= MaxMillerColumnDepth || !CanExpandColumnEntry(folder)) return;

        var parentBranch = _columnBranches[parentColumnIndex];
        parentBranch.State.ExpandedChildPath = folder.FullPath;
        PeekingColumnIndex = -1;

        if (parentColumnIndex + 1 < _columnBranches.Count
            && PathsEqual(_columnBranches[parentColumnIndex + 1].State.DirectoryPath, folder.FullPath))
        {
            TrimColumnsAfter(parentColumnIndex + 1);
            _columnBranches[parentColumnIndex + 1].State.ExpandedChildPath = null;
            PublishMillerColumns();
            SyncColumnBreadcrumbs();
            return;
        }

        TrimColumnsAfter(parentColumnIndex);

        var childState = new MillerColumnState
        {
            Index = parentColumnIndex + 1,
            DirectoryPath = folder.FullPath,
            IsLoading = true
        };
        var childBranch = new MillerColumnBranch(childState);
        _columnBranches.Add(childBranch);
        RegisterColumnSubscription(folder.FullPath);
        PublishMillerColumns();
        SyncColumnBreadcrumbs();

        await LoadColumnBranchAsync(childBranch, folder.IsReadable, publishInitialState: false);
    }

    public Task RetryColumnDirectoryAsync(int columnIndex)
    {
        if (ViewMode != ViewMode.Column || columnIndex <= 0 || columnIndex >= _columnBranches.Count)
            return Task.CompletedTask;
        var branch = _columnBranches[columnIndex];
        return branch.State.HasError ? LoadColumnBranchAsync(branch, wasReadable: true) : Task.CompletedTask;
    }

    /// <summary>
    /// Moves focus one column right (into an already-open child column, selecting its first item if available).
    /// </summary>
    public bool MoveColumnFocusRight()
    {
        if (ViewMode != ViewMode.Column || _columnBranches.Count == 0) return false;
        CancelPendingColumnExpand();
        PeekingColumnIndex = -1;

        // If an expandable folder is selected in the active column and its child column hasn't opened yet (debounced), open it now.
        if (ActiveColumnIndex < _columnBranches.Count
            && SelectedEntries.Count == 1
            && CanExpandColumnEntry(SelectedEntries[0])
            && (ActiveColumnIndex + 1 >= _columnBranches.Count
                || !PathsEqual(_columnBranches[ActiveColumnIndex + 1].State.DirectoryPath, SelectedEntries[0].FullPath)))
        {
            _ = OpenColumnForFolderAsync(ActiveColumnIndex, SelectedEntries[0]);
            return true;
        }

        var nextIndex = ActiveColumnIndex + 1;
        if (nextIndex >= _columnBranches.Count) return false;

        var nextColumn = _columnBranches[nextIndex].State;
        if (nextColumn.IsLoading || nextColumn.HasError)
        {
            ActiveColumnIndex = nextIndex;
            OnPropertyChanged(nameof(ActiveColumnIndex));
            OnPropertyChanged(nameof(ActiveOperationDirectory));
            MillerColumnFocusRequested?.Invoke(nextIndex);
            return true;
        }

        if (nextColumn.Entries.Count == 0)
        {
            ActiveColumnIndex = nextIndex;
            ClearSelection();
            PublishMillerColumns();
            MillerColumnFocusRequested?.Invoke(nextIndex);
            return true;
        }

        var targetEntry = nextColumn.ExpandedChildPath != null
            ? nextColumn.Entries.FirstOrDefault(e => PathsEqual(e.FullPath, nextColumn.ExpandedChildPath)) ?? nextColumn.Entries[0]
            : nextColumn.Entries[0];
        SelectSingleColumnEntry(nextIndex, targetEntry, debounceFolderExpand: true);
        MillerColumnFocusRequested?.Invoke(nextIndex);
        return true;
    }

    /// <summary>
    /// Moves focus one column left to the parent column and keeps the ancestor folder selected.
    /// </summary>
    public bool MoveColumnFocusLeft()
    {
        if (ViewMode != ViewMode.Column || ActiveColumnIndex <= 0 || _columnBranches.Count <= 1)
            return false;

        CancelPendingColumnExpand();
        PeekingColumnIndex = -1;
        var parentIndex = ActiveColumnIndex - 1;
        var parentColumn = _columnBranches[parentIndex].State;
        var ancestorPath = parentColumn.ExpandedChildPath ?? _columnBranches[ActiveColumnIndex].State.DirectoryPath;
        var ancestor = parentColumn.Entries.FirstOrDefault(e => PathsEqual(e.FullPath, ancestorPath));

        // Trim any columns deeper than the column we just came from so right side stays tidy.
        TrimColumnsAfter(parentIndex + 1);
        if (parentIndex + 1 < _columnBranches.Count)
            _columnBranches[parentIndex + 1].State.ExpandedChildPath = null;

        ActiveColumnIndex = parentIndex;
        CollapseAutoOpenedInfoPanelIfNeeded();

        if (ancestor != null)
            ReplaceSelection([ancestor], ancestor);
        else
            ClearSelection();

        PublishMillerColumns();
        SyncColumnBreadcrumbs();
        MillerColumnFocusRequested?.Invoke(parentIndex);
        return true;
    }

    /// <summary>
    /// Double-clicking a folder in Column View promotes that folder to become the new root column (column 0).
    /// </summary>
    public async Task PromoteColumnFolderAsRootAsync(FileSystemEntry folder)
    {
        if (!CanExpandColumnEntry(folder)) return;
        _forcingColumnRootNavigation = true;
        try { await NavigateToAsync(folder.FullPath); }
        finally { _forcingColumnRootNavigation = false; }
    }

    public IReadOnlyList<FileSystemEntry> GetEntriesForColumn(int columnIndex)
        => columnIndex >= 0 && columnIndex < _columnBranches.Count
            ? _columnBranches[columnIndex].State.Entries
            : [];

    public string? GetDirectoryPathForColumn(int columnIndex)
        => columnIndex >= 0 && columnIndex < _columnBranches.Count
            ? _columnBranches[columnIndex].State.DirectoryPath
            : null;

    internal int FindColumnIndexForEntry(FileSystemEntry entry)
    {
        for (var i = _columnBranches.Count - 1; i >= 0; i--)
        {
            if (_columnBranches[i].State.Entries.Any(candidate => PathsEqual(candidate.FullPath, entry.FullPath)))
                return i;
        }
        return -1;
    }

    internal int FindColumnIndexByDirectory(string directoryPath)
    {
        for (var i = 0; i < _columnBranches.Count; i++)
        {
            if (PathsEqual(_columnBranches[i].State.DirectoryPath, directoryPath))
                return i;
        }
        return -1;
    }

    private void ScheduleDebouncedColumnExpand(int columnIndex, FileSystemEntry folder)
    {
        CancelPendingColumnExpand();
        var cts = new CancellationTokenSource();
        _columnExpandDebounceCts = cts;
        _ = DebouncedOpenColumnAsync(columnIndex, folder, cts);
    }

    private async Task DebouncedOpenColumnAsync(int columnIndex, FileSystemEntry folder, CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(ColumnKeyboardExpandDelayMs, cts.Token);
            if (cts.IsCancellationRequested || _disposed || ViewMode != ViewMode.Column) return;
            if (ActiveColumnIndex != columnIndex || SelectedEntries.Count != 1
                || !PathsEqual(SelectedEntries[0].FullPath, folder.FullPath)) return;
            await OpenColumnForFolderAsync(columnIndex, folder);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_columnExpandDebounceCts, cts)) _columnExpandDebounceCts = null;
            cts.Dispose();
        }
    }

    private void CancelPendingColumnExpand()
    {
        var cts = _columnExpandDebounceCts;
        _columnExpandDebounceCts = null;
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
    }

    private async Task LoadColumnBranchAsync(MillerColumnBranch branch, bool wasReadable, bool publishInitialState = true)
    {
        branch.Icons?.Cancel();
        branch.Icons = null;
        branch.Load?.Cancel();
        branch.Load?.Dispose();

        var load = new CancellationTokenSource();
        branch.Load = load;
        branch.State.IsLoading = true;
        branch.State.HasError = false;
        branch.State.ErrorMessage = null;
        var root = CurrentPath;
        var path = branch.State.DirectoryPath;
        var query = _sortFilter.CaptureQuery() with { GroupField = GroupField.None };
        if (publishInitialState)
            PublishMillerColumns();

        try
        {
            var pipeline = new FileListDataPipeline(publishIntermediateSnapshots: false);
            FileListSnapshot? snapshot = null;
            await foreach (var received in pipeline.LoadAsync(_fileService, path, query, load.Token))
                snapshot = received;

            if (snapshot == null) return;
            if (!wasReadable && snapshot.RawEntries.Count == 0)
                throw new UnauthorizedAccessException(LocalizationText.Get("folder.read_denied"));

            var currentQuery = _sortFilter.CaptureQuery() with { GroupField = GroupField.None };
            if (snapshot.Query != currentQuery)
                snapshot = await Task.Run(() => FileListDataPipeline.Reproject(snapshot, currentQuery, load.Token), load.Token);

            if (load.IsCancellationRequested || _disposed || root != CurrentPath || ViewMode != ViewMode.Column)
                return;
            if (!_columnBranches.Contains(branch) || !ReferenceEquals(branch.Load, load))
                return;

            SyncActiveCloudDownloadStates(snapshot.Entries);
            branch.State.RawEntries = snapshot.RawEntries;
            branch.State.Entries = snapshot.Entries;
            branch.State.IsLoading = false;
            branch.State.HasError = false;
            branch.State.ErrorMessage = null;

            // Prune deeper columns if the previously expanded child disappeared on disk.
            if (branch.State.ExpandedChildPath != null
                && !branch.State.Entries.Any(e => PathsEqual(e.FullPath, branch.State.ExpandedChildPath)))
            {
                branch.State.ExpandedChildPath = null;
                TrimColumnsAfter(branch.State.Index);
            }

            PublishMillerColumns();
            SyncColumnBreadcrumbs();
            StartColumnIconLoad(branch);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!load.IsCancellationRequested && !_disposed && root == CurrentPath
                && ViewMode == ViewMode.Column && _columnBranches.Contains(branch))
            {
                branch.State.IsLoading = false;
                branch.State.HasError = true;
                branch.State.ErrorMessage = ex.Message;
                PublishMillerColumns();
            }
        }
        finally
        {
            if (ReferenceEquals(branch.Load, load)) branch.Load = null;
            load.Dispose();
        }
    }

    private void StartColumnIconLoad(MillerColumnBranch branch)
    {
        branch.Icons?.Cancel();
        var request = new CancellationTokenSource();
        branch.Icons = request;
        _ = LoadColumnIconsAsync(branch, request);
    }

    private async Task LoadColumnIconsAsync(MillerColumnBranch branch, CancellationTokenSource request)
    {
        try { await ResolveFileIconsAsync(branch.State.RawEntries, request.Token); }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"Column application icons: {ex}"); }
        finally
        {
            if (ReferenceEquals(branch.Icons, request)) branch.Icons = null;
            request.Dispose();
        }
    }

    internal void EnsureRootColumnInitialized()
    {
        if (ViewMode != ViewMode.Column) return;
        if (_columnBranches.Count > 0 && PathsEqual(_columnBranches[0].State.DirectoryPath, CurrentPath))
            return;
        SyncRootColumnFromEntries(notify: false);
    }

    private void SyncRootColumnFromEntries(bool notify = true)
    {
        if (_isHibernated || ViewMode != ViewMode.Column) return;
        if (IsHomePage || IsCustomWorkspacePage || string.IsNullOrEmpty(CurrentPath))
        {
            ClearAllColumnBranches();
            SetColumnInlinePreviewVisible(false);
            PublishMillerColumns(notify);
            return;
        }

        var loading = IsDirectoryLoading && Entries.Count == 0;
        if (_columnBranches.Count == 0 || !PathsEqual(_columnBranches[0].State.DirectoryPath, CurrentPath))
        {
            ClearAllColumnBranches();
            _columnRootPath = CurrentPath;
            var rootState = new MillerColumnState
            {
                Index = 0,
                DirectoryPath = CurrentPath,
                Entries = Entries.ToArray(),
                RawEntries = Entries.ToArray(),
                IsLoading = loading,
                HasError = !string.IsNullOrWhiteSpace(ReadErrorMessage),
                ErrorMessage = ReadErrorMessage
            };
            _columnBranches.Add(new MillerColumnBranch(rootState));
            ActiveColumnIndex = 0;
        }
        else
        {
            var root = _columnBranches[0].State;
            root.Entries = Entries.ToArray();
            root.RawEntries = Entries.ToArray();
            root.IsLoading = loading;
            root.HasError = !string.IsNullOrWhiteSpace(ReadErrorMessage);
            root.ErrorMessage = ReadErrorMessage;

            if (root.ExpandedChildPath != null
                && !root.Entries.Any(e => PathsEqual(e.FullPath, root.ExpandedChildPath)))
            {
                root.ExpandedChildPath = null;
                TrimColumnsAfter(0);
                if (ActiveColumnIndex >= _columnBranches.Count) ActiveColumnIndex = 0;
            }
        }

        PublishMillerColumns(notify);
    }

    private void OnColumnLocationChanged()
    {
        if (_columnRootPath == CurrentPath) return;
        _columnRootPath = CurrentPath;
        CancelPendingColumnExpand();
        _columnProjectionVersion++;
        _columnInlinePreviewPinnedByUser = false;
        ClearAllColumnBranches();
        ActiveColumnIndex = 0;
        PeekingColumnIndex = -1;

        if (ViewMode == ViewMode.Column)
        {
            SetColumnInlinePreviewVisible(false);
            SyncRootColumnFromEntries();
        }
        else
        {
            PublishMillerColumns();
        }
    }

    private void OnColumnModeChanged()
    {
        OnPropertyChanged(nameof(IsColumnView));
        OnPropertyChanged(nameof(IsGalleryMode));
        OnPropertyChanged(nameof(IsColumnInlinePreviewVisible));

        if (ViewMode != ViewMode.Column)
        {
            CancelPendingColumnExpand();
            _columnProjectionVersion++;
            _columnInlinePreviewPinnedByUser = false;

            var activeDir = ActiveOperationDirectory;
            var selectedFile = SelectedEntries.Count == 1 ? SelectedEntries[0] : null;
            var shouldAlignDirectory = !_aligningColumnOnExit
                && _columnBranches.Count > 1
                && !string.IsNullOrEmpty(activeDir)
                && !PathsEqual(activeDir, CurrentPath)
                && (Path.IsPathRooted(activeDir) || VirtualPath.IsRemotePath(activeDir));

            SetColumnInlinePreviewVisible(false);
            ClearAllColumnBranches();
            ActiveColumnIndex = 0;
            PeekingColumnIndex = -1;
            PublishMillerColumns();

            if (shouldAlignDirectory)
            {
                _aligningColumnOnExit = true;
                if (selectedFile != null && !selectedFile.IsFolder)
                    _navigation.PendingSelectFileName = selectedFile.Name;
                _ = AlignDirectoryAfterExitingColumnViewAsync(activeDir);
            }
            else if (!IsHomePage && !IsCustomWorkspacePage)
            {
                _navigation.UpdateBreadcrumbs();
            }
            return;
        }

        // Entering Column View
        _columnInlinePreviewPinnedByUser = false;
        SetColumnInlinePreviewVisible(false);
        SyncRootColumnFromEntries();

        if (SelectedEntries.Count == 1 && _columnBranches.Count > 0)
        {
            var entry = SelectedEntries[0];
            if (CanExpandColumnEntry(entry))
                _ = OpenColumnForFolderAsync(0, entry);
            else
                SummonInfoPanelForColumnFile(entry);
        }
    }

    private async Task AlignDirectoryAfterExitingColumnViewAsync(string targetDirectory)
    {
        try { await NavigateToAsync(targetDirectory); }
        catch { }
        finally { _aligningColumnOnExit = false; }
    }

    internal bool ToggleColumnInlinePreview()
    {
        if (ViewMode != ViewMode.Column) return false;
        var next = !_isColumnInlinePreviewVisible;
        _columnInlinePreviewPinnedByUser = next;
        SetColumnInlinePreviewVisible(next);
        return true;
    }

    private void SummonInfoPanelForColumnFile(FileSystemEntry entry)
    {
        if (ViewMode != ViewMode.Column || IsBrowseOnly) return;
        SetColumnInlinePreviewVisible(true);
        QueueMetadataLoad(entry);
    }

    private void CollapseAutoOpenedInfoPanelIfNeeded()
    {
        if (_columnInlinePreviewPinnedByUser) return;
        SetColumnInlinePreviewVisible(false);
    }

    private void SetColumnInlinePreviewVisible(bool visible)
    {
        if (_isColumnInlinePreviewVisible == visible) return;
        _isColumnInlinePreviewVisible = visible;
        OnPropertyChanged(nameof(IsColumnInlinePreviewVisible));
        if (visible && SelectedEntries.Count == 1)
            QueueMetadataLoad(SelectedEntries[0]);
        else if (!visible && !IsInfoPanelVisible)
        {
            CancelQueuedMetadataLoad();
            _metadataLoadGeneration++;
            _metadataLoadPath = null;
            _metadataLoadTask = null;
            CurrentMetadata = null;
        }
        MillerColumnsChanged?.Invoke();
    }

    private void OnUserChangedInfoPanelVisibility(bool visible)
    {
        // Reserved for drawer visibility outside Column View; Column View uses inline tiled details pane.
    }

    private void BeginColumnQueryChange()
    {
        if (ViewMode != ViewMode.Column) return;
        _columnProjectionVersion++;
    }

    private async Task ReprojectColumnsAsync()
    {
        if (ViewMode != ViewMode.Column) return;
        SyncRootColumnFromEntries();
        if (_columnBranches.Count <= 1) return;

        var version = ++_columnProjectionVersion;
        var root = CurrentPath;
        var query = _sortFilter.CaptureQuery() with { GroupField = GroupField.None };
        var snapshots = _columnBranches.Skip(1).Select(b => (Branch: b, Raw: b.State.RawEntries)).ToArray();

        try
        {
            var projected = await Task.Run(() =>
            {
                var processor = SortFilterViewModel.CreateSnapshotProcessor(query);
                var comparer = processor.BuildEntriesComparer();
                return snapshots.Select(item =>
                {
                    var filtered = item.Raw.Where(processor.PassesSnapshotFilter).OrderBy(e => e, comparer).ToArray();
                    return (item.Branch, Entries: (IReadOnlyList<FileSystemEntry>)Array.AsReadOnly(filtered));
                }).ToArray();
            });

            if (_disposed || version != _columnProjectionVersion || root != CurrentPath || ViewMode != ViewMode.Column)
                return;

            foreach (var (branch, entries) in projected)
            {
                if (_columnBranches.Contains(branch))
                    branch.State.Entries = entries;
            }
            PublishMillerColumns();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Column reprojection: {ex}");
        }
    }

    internal async Task RefreshColumnDirectoryFromNotificationAsync(string path)
    {
        if (_directoryNotificationsPaused || ViewMode != ViewMode.Column) return;
        var index = FindColumnIndexByDirectory(path);
        if (index <= 0) return;

        var branch = _columnBranches[index];
        // If directory no longer exists locally, prune from here rightward.
        if (Path.IsPathRooted(path) && !VirtualPath.IsRemotePath(path) && !Directory.Exists(path))
        {
            TrimColumnsAfter(index - 1);
            if (index - 1 >= 0 && index - 1 < _columnBranches.Count)
                _columnBranches[index - 1].State.ExpandedChildPath = null;
            if (ActiveColumnIndex >= _columnBranches.Count)
                ActiveColumnIndex = Math.Max(0, _columnBranches.Count - 1);
            PublishMillerColumns();
            SyncColumnBreadcrumbs();
            return;
        }

        await LoadColumnBranchAsync(branch, wasReadable: true);
    }

    internal async Task RefreshOpenColumnBranchesAsync()
    {
        if (_directoryNotificationsPaused || ViewMode != ViewMode.Column || _columnBranches.Count <= 1) return;
        var root = CurrentPath;
        var branches = _columnBranches.Skip(1).ToArray();
        await Task.WhenAll(branches.Select(async branch =>
        {
            await _columnRefreshGate.WaitAsync();
            try
            {
                if (root == CurrentPath && ViewMode == ViewMode.Column && _columnBranches.Contains(branch))
                    await LoadColumnBranchAsync(branch, wasReadable: true);
            }
            finally { _columnRefreshGate.Release(); }
        }));
    }

    private void UpdateColumnSubscriptions()
    {
        if (_directoryChangeNotifier == null) return;
        var desired = !_directoryNotificationsPaused && ViewMode == ViewMode.Column
            ? _columnBranches.Skip(1).Select(b => b.State.DirectoryPath).ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);

        foreach (var path in _columnSubscriptions.Where(p => !desired.Contains(p)).ToArray())
        {
            _columnSubscriptions.Remove(path);
            _directoryChangeNotifier.UnregisterExpandedDirectory(this, path);
        }
        foreach (var path in desired)
        {
            if (_columnSubscriptions.Add(path))
                _directoryChangeNotifier.RegisterExpandedDirectory(this, path);
        }
    }

    private void RegisterColumnSubscription(string path)
    {
        if (_directoryChangeNotifier == null || _directoryNotificationsPaused) return;
        if (_columnSubscriptions.Add(path))
            _directoryChangeNotifier.RegisterExpandedDirectory(this, path);
    }

    private void TrimColumnsAfter(int keepLastIndex)
    {
        for (var i = _columnBranches.Count - 1; i > keepLastIndex; i--)
        {
            DisposeColumnBranch(_columnBranches[i]);
            _columnBranches.RemoveAt(i);
        }
        if (ActiveColumnIndex >= _columnBranches.Count)
            ActiveColumnIndex = Math.Max(0, _columnBranches.Count - 1);
        if (PeekingColumnIndex >= _columnBranches.Count)
            PeekingColumnIndex = -1;
    }

    private void ClearAllColumnBranches()
    {
        for (var i = _columnBranches.Count - 1; i >= 0; i--)
            DisposeColumnBranch(_columnBranches[i]);
        _columnBranches.Clear();
        foreach (var path in _columnSubscriptions.ToArray())
        {
            _columnSubscriptions.Remove(path);
            _directoryChangeNotifier?.UnregisterExpandedDirectory(this, path);
        }
    }

    private void DisposeColumnBranch(MillerColumnBranch branch)
    {
        branch.Icons?.Cancel();
        branch.Icons = null;
        branch.Load?.Cancel();
        branch.Load?.Dispose();
        branch.Load = null;
        if (_columnSubscriptions.Remove(branch.State.DirectoryPath))
            _directoryChangeNotifier?.UnregisterExpandedDirectory(this, branch.State.DirectoryPath);
    }

    private void PauseColumnWork()
    {
        CancelPendingColumnExpand();
        foreach (var branch in _columnBranches)
        {
            branch.Icons?.Cancel();
            branch.Icons = null;
            branch.Load?.Cancel();
            branch.Load?.Dispose();
            branch.Load = null;
            branch.State.IsLoading = false;
        }
        foreach (var path in _columnSubscriptions.ToArray())
        {
            _columnSubscriptions.Remove(path);
            _directoryChangeNotifier?.UnregisterExpandedDirectory(this, path);
        }
    }

    private void ClearColumnBranchesForHibernation()
    {
        CancelPendingColumnExpand();
        ClearAllColumnBranches();
        _columnRootPath = "";
        ActiveColumnIndex = 0;
        PeekingColumnIndex = -1;
        MillerColumns = [];
    }

    private void StopColumnWork()
    {
        ClearColumnBranchesForHibernation();
        _columnRefreshGate.Dispose();
    }

    private void PublishMillerColumns(bool notify = true)
    {
        for (var i = 0; i < _columnBranches.Count; i++)
            _columnBranches[i].State.Index = i;
        MillerColumns = _columnBranches.Select(b => b.State).ToArray();
        OnPropertyChanged(nameof(MillerColumns));
        OnPropertyChanged(nameof(ActiveColumnIndex));
        OnPropertyChanged(nameof(ActiveOperationDirectory));
        OnPropertyChanged(nameof(IsColumnView));
        if (notify) MillerColumnsChanged?.Invoke();
    }

    private void SyncColumnBreadcrumbs()
    {
        if (ViewMode != ViewMode.Column || IsHomePage || IsCustomWorkspacePage || IsAiView || IsArchiveView || IsTagView || IsSearchMode)
            return;
        var path = ActiveColumnBreadcrumbPath;
        if (!string.IsNullOrEmpty(path))
            _navigation.UpdateBreadcrumbsForPath(path);
    }

    internal async Task RefreshDirectoryOrColumnAsync(string directoryPath)
    {
        if (PathsEqual(directoryPath, CurrentPath))
        {
            await LoadDirectoryContentsAsync(forceRefresh: true);
            return;
        }
        if (ViewMode == ViewMode.Column)
        {
            var colIndex = FindColumnIndexByDirectory(directoryPath);
            if (colIndex > 0)
            {
                await LoadColumnBranchAsync(_columnBranches[colIndex], wasReadable: true);
                return;
            }
        }
        await LoadDirectoryContentsAsync(forceRefresh: true);
    }

    public async Task CreateNewFolderInDirectoryAsync(string directoryPath)
    {
        if (IsBrowseOnly || IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage || IsSettingsPage) return;
        if (IsArchiveView)
        {
            await CreateZipItemAsync(null, folder: true);
            return;
        }
        if (string.IsNullOrWhiteSpace(directoryPath)) directoryPath = ActiveOperationDirectory;
        var colIndex = ViewMode == ViewMode.Column ? FindColumnIndexByDirectory(directoryPath) : -1;
        var rawEntries = colIndex >= 0 ? _columnBranches[colIndex].State.Entries.ToList() : Entries.ToList();
        try
        {
            await _fileOps.CreateNewFolderAsync(
                directoryPath,
                rawEntries,
                msg => StatusText = msg,
                async createdName =>
                {
                    ScrollBehaviorAfterLoad = ScrollMode.ScrollToSelected;
                    await RefreshDirectoryOrColumnAsync(directoryPath);
                    var searchList = ViewMode == ViewMode.Column && colIndex >= 0 && colIndex < _columnBranches.Count
                        ? _columnBranches[colIndex].State.Entries
                        : Entries;
                    var newEntry = searchList.FirstOrDefault(e => e.Name == createdName);
                    if (newEntry != null)
                    {
                        if (ViewMode == ViewMode.Column && colIndex >= 0)
                        {
                            ActiveColumnIndex = colIndex;
                            ReplaceSelection([newEntry], newEntry);
                            PublishMillerColumns();
                        }
                        else
                        {
                            SelectedEntries.Clear();
                            SelectedEntries.Add(newEntry);
                        }
                        _fileOps.RaiseRequestRename(newEntry);
                    }
                    RefreshLocationStatus();
                    _directoryChangeNotifier?.NotifyChanged([directoryPath], this);
                });
        }
        catch (Exception ex) { StatusText = LocalizationText.Get("创建文件夹失败: {0}", ex.Message); }
    }

    public async Task CreateNewFileInDirectoryAsync(string directoryPath, string? extension = null)
    {
        if (IsBrowseOnly || IsNetworkPage || IsDiskManagementPage || IsGitWorkspacePage || IsSettingsPage) return;
        if (IsArchiveView)
        {
            await CreateZipItemAsync(extension, folder: false);
            return;
        }
        if (string.IsNullOrWhiteSpace(directoryPath)) directoryPath = ActiveOperationDirectory;
        var colIndex = ViewMode == ViewMode.Column ? FindColumnIndexByDirectory(directoryPath) : -1;
        var rawEntries = colIndex >= 0 ? _columnBranches[colIndex].State.Entries.ToList() : Entries.ToList();
        try
        {
            await _fileOps.CreateNewFileAsync(
                directoryPath,
                rawEntries,
                extension,
                msg => StatusText = msg,
                async createdName =>
                {
                    ScrollBehaviorAfterLoad = ScrollMode.ScrollToSelected;
                    await RefreshDirectoryOrColumnAsync(directoryPath);
                    var searchList = ViewMode == ViewMode.Column && colIndex >= 0 && colIndex < _columnBranches.Count
                        ? _columnBranches[colIndex].State.Entries
                        : Entries;
                    var newEntry = searchList.FirstOrDefault(e => e.Name == createdName);
                    if (newEntry != null)
                    {
                        if (ViewMode == ViewMode.Column && colIndex >= 0)
                        {
                            ActiveColumnIndex = colIndex;
                            ReplaceSelection([newEntry], newEntry);
                            PublishMillerColumns();
                        }
                        else
                        {
                            SelectedEntries.Clear();
                            SelectedEntries.Add(newEntry);
                        }
                        _fileOps.RaiseRequestRename(newEntry);
                    }
                    RefreshLocationStatus();
                    _directoryChangeNotifier?.NotifyChanged([directoryPath], this);
                });
        }
        catch (Exception ex) { StatusText = LocalizationText.Get("创建文件失败: {0}", ex.Message); }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            return string.Equals(left, right, StringComparison.Ordinal);
        return string.Equals(NormalizeColumnPath(left), NormalizeColumnPath(right), StringComparison.Ordinal);
    }

    private static string NormalizeColumnPath(string path)
    {
        if (path == "/") return "/";
        return path.TrimEnd('/', '\\');
    }
}
