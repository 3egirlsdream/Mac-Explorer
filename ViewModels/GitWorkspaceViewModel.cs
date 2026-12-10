using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.ViewModels;

public enum GitRepositoryFilter { All, Dirty, Sync }

public sealed class GitCommitRow
{
    public GitCommitRow(GitCommit commit) => Commit = commit;
    public GitCommit Commit { get; }
    public string Subject => Commit.Subject;
    public string ShortId => Commit.ShortId;
    public string Detail => $"{Commit.Author} · {FormatRelativeTime(Commit.Date)}";
    public string Hash => Commit.ShortId;

    internal static string FormatRelativeTime(DateTimeOffset value)
    {
        var elapsed = DateTimeOffset.Now - value;
        if (elapsed.TotalMinutes < 1) return LocalizationText.Get("gitw.just-now");
        if (elapsed.TotalHours < 1) return LocalizationText.Get("gitw.minutes-ago", Math.Max(1, (int)elapsed.TotalMinutes));
        if (elapsed.TotalDays < 1) return LocalizationText.Get("gitw.hours-ago", Math.Max(1, (int)elapsed.TotalHours));
        if (elapsed.TotalDays < 7) return LocalizationText.Get("gitw.days-ago", Math.Max(1, (int)elapsed.TotalDays));
        return value.ToLocalTime().ToString("yyyy/MM/dd", CultureInfo.CurrentCulture);
    }
}

public sealed class GitCommitFileRow
{
    public GitCommitFileRow(GitCommitFile file) => File = file;
    public GitCommitFile File { get; }
    public string Name => File.Name;
    public string Directory => File.Directory;
    public bool HasDirectory => Directory.Length > 0;
    public string StatusText => File.StatusText;
    public string StatusClass => StatusText switch
    {
        "A" => "added",
        "D" => "deleted",
        "R" => "renamed",
        "U" => "conflict",
        _ => "modified"
    };
    public bool IsAdded => StatusText == "A";
    public bool IsDeleted => StatusText == "D";
    public bool IsRenamed => StatusText == "R";
    public bool IsConflictedFile => StatusText == "U";
    public bool IsModified => StatusText == "M";
}

public sealed partial class GitWorkspaceViewModel : ObservableObject, IDisposable
{
    private readonly IGitWorkspaceService? _workspace;
    private readonly IApplicationLauncherService? _launcher;
    private readonly ITabOpener? _tabOpener;
    private readonly Dictionary<string, string> _drafts = new(StringComparer.Ordinal);
    private readonly List<GitCommitRow> _allCommits = [];
    private readonly LocalizationService? _localization;
    private CancellationTokenSource? _selectionCts;
    private CancellationTokenSource? _historyCts;
    private CancellationTokenSource? _pullAllCts;
    private bool _disposed;
    private bool _initialized;
    private int _diffRevision;
    private string _diffText = string.Empty;
    private string _commitBannerSubject = string.Empty;
    private string _commitBannerDetail = string.Empty;
    private bool _hasCommitBanner;
    private bool _suppressSelectionReload;
    private string? _selectedRoot;
    private string? _appliedRoot;
    private bool? _selectedFileStaged;

    public GitWorkspaceViewModel(IGitWorkspaceService? workspace, IApplicationLauncherService? launcher, ITabOpener? tabOpener)
    {
        _workspace = workspace;
        _launcher = launcher;
        _tabOpener = tabOpener;
        if (_workspace != null) _workspace.Changed += OnWorkspaceChanged;
        _localization = LocalizationService.Current;
        if (_localization != null) _localization.LanguageChanged += OnLanguageChanged;
    }

    public event Action<string>? ErrorRaised;
    public event Action<string>? NoticeRaised;
    public event Action? DiffUpdated;
    public event Action<string?>? ActiveRepositoryNameChanged;

    public ObservableCollection<GitRepositorySummary> Repositories { get; } = [];
    public ObservableCollection<GitChangeEntry> StagedChanges { get; } = [];
    public ObservableCollection<GitChangeEntry> UnstagedChanges { get; } = [];
    public ObservableCollection<GitCommitRow> Commits { get; } = [];
    public ObservableCollection<GitCommitFileRow> CommitFiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRepositories))]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(HasNoMatches))]
    [NotifyPropertyChangedFor(nameof(HasNoChanges))]
    [NotifyPropertyChangedFor(nameof(HasSelectedConflicts))]
    [NotifyPropertyChangedFor(nameof(IsSelectedUnavailable))]
    [NotifyPropertyChangedFor(nameof(IsSelectedMissing))]
    [NotifyPropertyChangedFor(nameof(IsSelectedLocked))]
    [NotifyPropertyChangedFor(nameof(RepositoryCountText))]
    private GitRepositorySummary? _selectedRepository;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllFilter))]
    [NotifyPropertyChangedFor(nameof(IsDirtyFilter))]
    [NotifyPropertyChangedFor(nameof(IsSyncFilter))]
    private GitRepositoryFilter _filter = GitRepositoryFilter.All;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsChangesTab))]
    [NotifyPropertyChangedFor(nameof(IsHistoryTab))]
    [NotifyPropertyChangedFor(nameof(CanCommit))]
    [NotifyPropertyChangedFor(nameof(CanStageSelectedFile))]
    private bool _historySelected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCommit))]
    [NotifyPropertyChangedFor(nameof(CommitButtonText))]
    private string _commitMessage = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanCommit))]
    private bool _isCommitting;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private bool _isLoadingHistory;

    [ObservableProperty]
    private bool _isLoadingDiff;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRepositoryError))]
    private string _repositoryError = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBranches))]
    private string _branchText = string.Empty;

    [ObservableProperty]
    private string _repoPathText = string.Empty;

    [ObservableProperty]
    private string _stagedHeaderText = string.Empty;

    [ObservableProperty]
    private string _unstagedHeaderText = string.Empty;

    [ObservableProperty]
    private string _changesTabText = string.Empty;

    [ObservableProperty]
    private string _historyTabText = string.Empty;

    [ObservableProperty]
    private string _pullText = string.Empty;

    [ObservableProperty]
    private string _pushText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAhead))]
    private string _aheadText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBehind))]
    private string _behindText = string.Empty;

    [ObservableProperty]
    private bool _canPull;

    [ObservableProperty]
    private bool _canPush;

    [ObservableProperty]
    private string _pullTooltip = string.Empty;

    [ObservableProperty]
    private string _pushTooltip = string.Empty;

    [ObservableProperty]
    private bool _isSyncing;

    [ObservableProperty]
    private bool _isStagedExpanded = true;

    [ObservableProperty]
    private bool _isUnstagedExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHistorySearch))]
    private string _historySearchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncErrorBanner))]
    private string _syncErrorTitle = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSyncErrorBanner))]
    private string _syncErrorMessage = string.Empty;

    [ObservableProperty]
    private bool _isPullingAll;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(HasNoMatches))]
    private bool _isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsUnifiedDiff))]
    private bool _isSplitDiff = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoChanges))]
    private bool _hasChanges;

    [ObservableProperty]
    private string _cleanTitle = string.Empty;

    [ObservableProperty]
    private string _cleanDescription = string.Empty;

    [ObservableProperty]
    private bool _showPushNow;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasHistoryCommits))]
    [NotifyPropertyChangedFor(nameof(HasSelectedCommit))]
    [NotifyPropertyChangedFor(nameof(HistoryEmptyText))]
    [NotifyPropertyChangedFor(nameof(CommitShortId))]
    [NotifyPropertyChangedFor(nameof(CommitFullId))]
    private GitCommitRow? _selectedCommit;

    [ObservableProperty]
    private GitCommitFileRow? _selectedCommitFile;

    [ObservableProperty]
    private string _commitFilesHeaderText = string.Empty;

    [ObservableProperty]
    private string _historyEmptyText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFileHistory))]
    [NotifyPropertyChangedFor(nameof(HistoryScopeText))]
    private string? _fileHistoryPath;

    [ObservableProperty]
    private bool _canLoadMoreHistory;

    [ObservableProperty]
    private string _selectedFilePath = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiffMessage))]
    private string _diffMessage = string.Empty;

    [ObservableProperty]
    private string _diffPathText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DiffIsAdded))]
    [NotifyPropertyChangedFor(nameof(DiffIsDeleted))]
    [NotifyPropertyChangedFor(nameof(DiffIsRenamed))]
    [NotifyPropertyChangedFor(nameof(DiffIsUntracked))]
    [NotifyPropertyChangedFor(nameof(DiffIsConflicted))]
    [NotifyPropertyChangedFor(nameof(DiffIsModified))]
    private string _diffStatusText = "M";

    [ObservableProperty]
    private string _diffStatusClass = "modified";

    [ObservableProperty]
    private string _diffAddedText = string.Empty;

    [ObservableProperty]
    private string _diffRemovedText = string.Empty;

    [ObservableProperty]
    private bool _hasDiffStats;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStageSelectedFile))]
    [NotifyPropertyChangedFor(nameof(StageSelectedFileButtonText))]
    private GitChangeEntry? _selectedChange;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanStageSelectedFile))]
    private bool _hasDiffSelection;

    [ObservableProperty]
    private string _footerRepositoryText = string.Empty;

    [ObservableProperty]
    private string _footerGitText = string.Empty;

    [ObservableProperty]
    private string _conflictTitle = string.Empty;

    [ObservableProperty]
    private string _conflictDescription = string.Empty;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _busyText = string.Empty;

    public int DiffRevision => _diffRevision;
    public string DiffText => _diffText;
    public bool? SelectedFileStaged => _selectedFileStaged;
    internal IGitWorkspaceService? WorkspaceService => _workspace;
    public bool HasRepositories => Repositories.Count > 0;
    public bool HasConfiguredRepositories => _workspace?.RepositoryRoots.Count > 0;
    public bool IsEmpty => !IsLoading && !HasConfiguredRepositories;
    public bool HasNoMatches => !IsLoading && HasConfiguredRepositories && !HasRepositories;
    public bool IsChangesTab => !HistorySelected;
    public bool IsHistoryTab => HistorySelected;
    public bool IsUnifiedDiff => !IsSplitDiff;
    public bool IsAllFilter => Filter == GitRepositoryFilter.All;
    public bool IsDirtyFilter => Filter == GitRepositoryFilter.Dirty;
    public bool IsSyncFilter => Filter == GitRepositoryFilter.Sync;
    public bool HasAhead => AheadText.Length > 0;
    public bool HasBehind => BehindText.Length > 0;
    public bool HasBranches => BranchText.Length > 0;
    public bool HasRepositoryError => RepositoryError.Length > 0 && !IsSelectedMissing && !IsSelectedLocked;
    public bool HasSelectedConflicts => SelectedRepository?.HasConflicts == true;
    public bool IsSelectedUnavailable => SelectedRepository?.IsUnavailable == true;
    public bool IsSelectedMissing => SelectedRepository?.IsMissing == true;
    public bool IsSelectedLocked => SelectedRepository?.IsLocked == true;
    public bool HasSyncErrorBanner => SyncErrorTitle.Length > 0 || SyncErrorMessage.Length > 0;
    public bool HasHistoryCommits => Commits.Count > 0;
    public bool HasSelectedCommit => SelectedCommit != null;
    public bool HasHistorySearch => HistorySearchText.Trim().Length > 0;
    public bool HasNoChanges => SelectedRepository is { IsUnavailable: false } && !HasChanges;
    public bool HasStaged => StagedChanges.Count > 0;
    public bool HasUnstaged => UnstagedChanges.Count > 0;
    public bool ShowStagedEmptyHint => IsStagedExpanded && !HasStaged;
    public bool ShowUnstagedEmptyHint => IsUnstagedExpanded && !HasUnstaged;
    public bool HasFileHistory => !string.IsNullOrEmpty(FileHistoryPath);
    public bool HasDiffMessage => DiffMessage.Length > 0;
    public bool IsGitAvailable => _workspace?.GitVersion != null;
    public bool CanStageSelectedFile => IsChangesTab && HasDiffSelection && SelectedChange is { IsConflicted: false };
    public string StageSelectedFileButtonText => LocalizationText.Get(SelectedChange?.Staged == true ? "gitw.unstage" : "gitw.stage");
    public bool DiffIsAdded => DiffStatusText == "A";
    public bool DiffIsDeleted => DiffStatusText == "D";
    public bool DiffIsRenamed => DiffStatusText == "R";
    public bool DiffIsUntracked => DiffStatusText == "U";
    public bool DiffIsConflicted => DiffStatusText == "!";
    public bool DiffIsModified => DiffStatusText == "M";
    public bool CanCommit => SelectedRepository is { IsUnavailable: false, HasConflicts: false }
        && CommitMessage.Trim().Length > 0 && !IsCommitting && !IsSyncing && (StagedChanges.Count > 0 || UnstagedChanges.Count > 0);
    public string CommitButtonText => StagedChanges.Count > 0
        ? LocalizationText.Get("gitw.commit-count", StagedChanges.Count)
        : LocalizationText.Get("gitw.stage-and-commit");
    public string RepositoryCountText => LocalizationText.Get("gitw.repository-count", Repositories.Count);
    public string DirtySummaryText => LocalizationText.Get("gitw.dirty-summary", _workspace?.DirtyRepositoryCount ?? 0);
    public string HistoryScopeText => HasFileHistory
        ? LocalizationText.Get("gitw.history-file-scope", Path.GetFileName(FileHistoryPath ?? string.Empty))
        : LocalizationText.Get("gitw.history-repo-scope");

    public async Task InitializeAsync()
    {
        if (_workspace == null) return;
        if (_initialized) { await _workspace.RefreshAllAsync(false); return; }
        _initialized = true;
        IsLoading = true;
        try
        {
            await _workspace.InitializeAsync();
            RebuildRepositories();
            if (SelectedRepository == null && Repositories.Count > 0)
                SelectedRepository = Repositories[0];
        }
        catch (Exception ex) { RaiseError(ex); }
        finally { IsLoading = false; }
    }

    [RelayCommand]
    private Task ReloadAsync() => RefreshAsync(showProgress: true, force: true);

    public async Task RefreshAsync(bool showProgress, bool force = true)
    {
        if (_workspace == null) return;
        if (IsRefreshing) return;
        IsRefreshing = true;
        if (showProgress) IsLoading = true;
        try
        {
            await _workspace.RefreshAllAsync(force);
            RebuildRepositories();
            if (SelectedRepository is { } selected)
            {
                var refreshed = Repositories.FirstOrDefault(repo => repo.Root == selected.Root);
                if (refreshed != null) await SelectRepositoryAsync(refreshed, preserveSelection: true);
            }
        }
        catch (Exception ex) { RaiseError(ex); }
        finally { IsRefreshing = false; IsLoading = false; }
    }

    public async Task SelectTargetAsync(GitWorkspaceRequest request)
    {
        await InitializeAsync();
        if (_workspace == null) return;
        var root = request.Root;
        var repo = Repositories.FirstOrDefault(item => string.Equals(item.Root, root, StringComparison.Ordinal));
        if (repo == null)
        {
            try
            {
                await _workspace.AddRepositoriesAsync([root]);
                await _workspace.RefreshAsync(root);
                RebuildRepositories();
                repo = Repositories.FirstOrDefault(item => string.Equals(item.Root, root, StringComparison.Ordinal));
            }
            catch (Exception ex) { RaiseError(ex); return; }
        }
        if (repo == null) return;
        await SelectRepositoryAsync(repo, preserveSelection: false);
        if (request.ShowHistory)
        {
            HistorySelected = true;
            if (request.FilePath != null) await ShowFileHistoryAsync(request.FilePath);
            else await LoadHistoryAsync(reset: true);
            return;
        }
        if (request.FilePath != null)
        {
            var staged = StagedChanges.FirstOrDefault(change => change.Path == request.FilePath)
                         ?? UnstagedChanges.FirstOrDefault(change => change.Path == request.FilePath);
            if (staged != null) await SelectChangeAsync(staged);
        }
    }

    private void RebuildRepositories()
    {
        if (_workspace == null) return;
        var selectedRoot = _selectedRoot;
        Repositories.Clear();
        foreach (var repo in _workspace.Repositories.Where(MatchesFilter)) Repositories.Add(repo);
        OnPropertyChanged(nameof(HasRepositories));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasNoMatches));
        OnPropertyChanged(nameof(RepositoryCountText));
        OnPropertyChanged(nameof(DirtySummaryText));
        UpdateFooter();
        var selected = (selectedRoot == null ? null : Repositories.FirstOrDefault(repo => repo.Root == selectedRoot))
                       ?? Repositories.FirstOrDefault();
        _suppressSelectionReload = true;
        try { SelectedRepository = selected; }
        finally { _suppressSelectionReload = false; }
        SyncVisibleRepository(selected);
    }

    /// <summary>
    /// Keeps the panes in step with the repository that is currently selected in the filtered
    /// list: reload when it changed, reset when the filter or search hides every repository.
    /// </summary>
    private void SyncVisibleRepository(GitRepositorySummary? selected)
    {
        if (selected == null)
        {
            if (_appliedRoot != null) ResetRepositoryView();
            return;
        }
        if (string.Equals(selected.Root, _appliedRoot, StringComparison.Ordinal)) return;
        _ = SelectRepositoryAsync(selected, preserveSelection: false);
    }

    private void ResetRepositoryView()
    {
        _appliedRoot = null;
        ActiveRepositoryNameChanged?.Invoke(null);
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
        _selectionCts = null;
        _historyCts?.Cancel();
        _historyCts?.Dispose();
        _historyCts = null;
        StagedChanges.Clear();
        UnstagedChanges.Clear();
        _allCommits.Clear();
        Commits.Clear();
        CommitFiles.Clear();
        SelectedCommit = null;
        SelectedCommitFile = null;
        SelectedChange = null;
        _selectedFileStaged = null;
        SelectedFilePath = string.Empty;
        FileHistoryPath = null;
        HistorySearchText = string.Empty;
        DismissSyncErrorBanner();
        BranchText = string.Empty;
        RepoPathText = string.Empty;
        AheadText = string.Empty;
        BehindText = string.Empty;
        RepositoryError = string.Empty;
        CanPull = false;
        CanPush = false;
        HasChanges = false;
        CommitMessage = string.Empty;
        StagedHeaderText = LocalizationText.Get("gitw.staged-header", 0);
        UnstagedHeaderText = LocalizationText.Get("gitw.unstaged-header", 0);
        ChangesTabText = LocalizationText.Get("gitw.tab-changes", 0);
        CommitFilesHeaderText = LocalizationText.Get("gitw.commit-files-count", 0);
        OnPropertyChanged(nameof(HasStaged));
        OnPropertyChanged(nameof(HasUnstaged));
        OnPropertyChanged(nameof(ShowStagedEmptyHint));
        OnPropertyChanged(nameof(ShowUnstagedEmptyHint));
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CommitButtonText));
        ClearDiff();
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SearchText = string.Empty;
        Filter = GitRepositoryFilter.All;
        RebuildRepositories();
    }

    private bool MatchesFilter(GitRepositorySummary repo)
    {
        if (Filter == GitRepositoryFilter.Dirty && !repo.HasChanges) return false;
        if (Filter == GitRepositoryFilter.Sync && !repo.HasSync) return false;
        var query = SearchText.Trim();
        if (query.Length == 0) return true;
        return repo.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || repo.Branch.Contains(query, StringComparison.CurrentCultureIgnoreCase)
            || repo.Root.Contains(query, StringComparison.CurrentCultureIgnoreCase);
    }

    partial void OnSearchTextChanged(string value) => RebuildRepositories();

    [RelayCommand]
    private void SetFilter(string? filter)
    {
        Filter = filter switch
        {
            "dirty" => GitRepositoryFilter.Dirty,
            "sync" => GitRepositoryFilter.Sync,
            _ => GitRepositoryFilter.All
        };
        RebuildRepositories();
    }

    partial void OnFilterChanged(GitRepositoryFilter value) => RebuildRepositories();

    partial void OnSelectedRepositoryChanged(GitRepositorySummary? oldValue, GitRepositorySummary? newValue)
    {
        if (newValue != null) _selectedRoot = newValue.Root;
        if (_suppressSelectionReload || newValue == null) return;
        _ = SelectRepositoryAsync(newValue, preserveSelection: false);
    }

    private async Task SelectRepositoryAsync(GitRepositorySummary repo, bool preserveSelection)
    {
        if (_workspace == null) return;
        var switchingRepo = !string.Equals(_appliedRoot, repo.Root, StringComparison.Ordinal);
        _appliedRoot = repo.Root;
        ActiveRepositoryNameChanged?.Invoke(repo.Name);
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
        _selectionCts = new CancellationTokenSource();
        var token = _selectionCts.Token;
        var previousPath = preserveSelection ? SelectedFilePath : string.Empty;
        var previousStaged = preserveSelection ? _selectedFileStaged : null;
        if (switchingRepo)
        {
            FileHistoryPath = null;
            HistorySearchText = string.Empty;
            DismissSyncErrorBanner();
            _allCommits.Clear();
            Commits.Clear();
            CommitFiles.Clear();
            SelectedCommit = null;
            SelectedCommitFile = null;
        }
        RepositoryError = repo.IsUnavailable ? repo.Error ?? LocalizationText.Get("gitw.path-missing") : string.Empty;
        BranchText = repo.BranchText;
        RepoPathText = repo.Root;
        AheadText = repo.Ahead > 0 ? repo.AheadText : string.Empty;
        BehindText = repo.Behind > 0 ? repo.BehindText : string.Empty;
        UpdateSyncStates(repo);
        PullText = LocalizationText.Get("gitw.pull");
        PushText = LocalizationText.Get("gitw.push");
        ConflictTitle = LocalizationText.Get("gitw.conflict-title");
        ConflictDescription = LocalizationText.Get("gitw.conflict-desc");
        LoadDraft(repo.Root);
        try
        {
            var fresh = await _workspace.RefreshAsync(repo.Root, token);
            if (token.IsCancellationRequested) return;
            if (fresh != null)
            {
                RepositoryError = fresh.IsUnavailable ? fresh.Error ?? LocalizationText.Get("gitw.path-missing") : string.Empty;
                UpdateRepositoryInList(fresh);
                ApplyChanges(fresh);
            }
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { RepositoryError = ex.Message; }
        if (HistorySelected) await LoadHistoryAsync(reset: true);
        else if (preserveSelection && previousPath.Length > 0)
        {
            var row = FindMatchingChange(previousPath, previousStaged);
            if (row != null) await SelectChangeAsync(row);
            else if (StagedChanges.Count > 0) await SelectChangeAsync(StagedChanges[0]);
            else if (UnstagedChanges.Count > 0) await SelectChangeAsync(UnstagedChanges[0]);
            else ClearDiff();
        }
        else if (StagedChanges.Count > 0) await SelectChangeAsync(StagedChanges[0]);
        else if (UnstagedChanges.Count > 0) await SelectChangeAsync(UnstagedChanges[0]);
        else ClearDiff();
        UpdateFooter();
    }

    private GitChangeEntry? FindMatchingChange(string path, bool? preferStaged)
    {
        if (preferStaged == true)
            return StagedChanges.FirstOrDefault(c => c.Path == path) ?? UnstagedChanges.FirstOrDefault(c => c.Path == path);
        if (preferStaged == false)
            return UnstagedChanges.FirstOrDefault(c => c.Path == path) ?? StagedChanges.FirstOrDefault(c => c.Path == path);
        return StagedChanges.FirstOrDefault(c => c.Path == path) ?? UnstagedChanges.FirstOrDefault(c => c.Path == path);
    }

    private void UpdateSyncStates(GitRepositorySummary repo)
    {
        CanPull = !repo.IsUnavailable && repo.HasRemote && !repo.HasConflicts && !IsSyncing;
        CanPush = !repo.IsUnavailable && repo.HasRemote && repo.Ahead > 0 && !repo.HasConflicts && !IsSyncing;
        PullTooltip = repo.HasConflicts
            ? LocalizationText.Get("gitw.conflict-title")
            : !repo.HasRemote
                ? LocalizationText.Get("gitw.no-remote")
                : LocalizationText.Get("gitw.pull-hint");
        PushTooltip = repo.HasConflicts
            ? LocalizationText.Get("gitw.conflict-title")
            : !repo.HasRemote
                ? LocalizationText.Get("gitw.no-remote")
                : repo.Ahead == 0
                    ? LocalizationText.Get("gitw.nothing-to-push")
                    : LocalizationText.Get("gitw.push-hint");
    }

    private void UpdateRepositoryInList(GitRepositorySummary summary)
    {
        var index = -1;
        for (var i = 0; i < Repositories.Count; i++)
            if (Repositories[i].Root == summary.Root) { index = i; break; }
        if (index < 0) return;
        Repositories[index] = summary;
        if (SelectedRepository?.Root == summary.Root || _selectedRoot == summary.Root)
        {
            _suppressSelectionReload = true;
            try { SelectedRepository = summary; }
            finally { _suppressSelectionReload = false; }
        }
    }

    private void ApplyChanges(GitRepositorySummary repo)
    {
        BranchText = repo.BranchText;
        RepoPathText = repo.Root;
        AheadText = repo.Ahead > 0 ? repo.AheadText : string.Empty;
        BehindText = repo.Behind > 0 ? repo.BehindText : string.Empty;
        StagedChanges.Clear();
        UnstagedChanges.Clear();
        foreach (var change in repo.Changes)
        {
            if (change.HasStaged)
                StagedChanges.Add(new GitChangeEntry(repo.Root, change, true));
            if (change.IsUntracked || change.HasUnstaged)
                UnstagedChanges.Add(new GitChangeEntry(repo.Root, change, false));
        }
        HasChanges = repo.HasChanges;
        StagedHeaderText = LocalizationText.Get("gitw.staged-header", StagedChanges.Count);
        UnstagedHeaderText = LocalizationText.Get("gitw.unstaged-header", UnstagedChanges.Count);
        ChangesTabText = LocalizationText.Get("gitw.tab-changes", repo.ChangeCount);
        HistoryTabText = LocalizationText.Get("gitw.tab-history");
        CleanTitle = LocalizationText.Get("gitw.clean-title");
        CleanDescription = repo.Ahead > 0
            ? LocalizationText.Get("gitw.clean-ahead", repo.Ahead)
            : LocalizationText.Get("gitw.clean-desc");
        ShowPushNow = repo.Ahead > 0;
        UpdateSyncStates(repo);
        OnPropertyChanged(nameof(CanCommit));
        OnPropertyChanged(nameof(CommitButtonText));
        OnPropertyChanged(nameof(HasStaged));
        OnPropertyChanged(nameof(HasUnstaged));
        OnPropertyChanged(nameof(ShowStagedEmptyHint));
        OnPropertyChanged(nameof(ShowUnstagedEmptyHint));
        OnPropertyChanged(nameof(HasNoChanges));
        OnPropertyChanged(nameof(HasSelectedConflicts));
        OnPropertyChanged(nameof(IsSelectedUnavailable));
        OnPropertyChanged(nameof(IsSelectedMissing));
        OnPropertyChanged(nameof(IsSelectedLocked));
        OnPropertyChanged(nameof(HasRepositoryError));
        UpdateFooter();
    }

    partial void OnCommitMessageChanged(string value)
    {
        var root = SelectedRepository?.Root;
        if (root != null) _drafts[root] = value;
        OnPropertyChanged(nameof(CanCommit));
    }

    private void LoadDraft(string root)
    {
        CommitMessage = _drafts.TryGetValue(root, out var draft) ? draft : string.Empty;
    }

    public async Task SelectChangeAsync(GitChangeEntry change)
    {
        SelectedChange = change;
        _selectedFileStaged = change.Staged;
        SelectedFilePath = change.Path;
        DiffPathText = change.Path;
        DiffStatusText = change.StatusText;
        DiffStatusClass = change.StatusClass;
        HasDiffSelection = true;
        await LoadDiffAsync(change);
    }

    private async Task LoadDiffAsync(GitChangeEntry change)
    {
        if (_workspace == null) return;
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
        _selectionCts = new CancellationTokenSource();
        var token = _selectionCts.Token;
        IsLoadingDiff = true;
        DiffMessage = string.Empty;
        HasDiffStats = false;
        _commitBannerSubject = string.Empty; _hasCommitBanner = false;
        OnPropertyChanged(nameof(HasCommitBanner));
        try
        {
            var text = await _workspace.GetDiffAsync(change.Root, change.Path, change.Staged, token);
            if (token.IsCancellationRequested) return;
            ApplyDiff(text, change.Path, change.StatusText, change.StatusClass);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowDiffMessage(ex.Message); }
        finally { if (!token.IsCancellationRequested) IsLoadingDiff = false; }
    }

    private void ApplyDiff(string text, string path, string statusText, string statusClass)
    {
        _diffText = text;
        DiffPathText = path;
        DiffStatusText = statusText;
        DiffStatusClass = statusClass;
        HasDiffSelection = true;
        var binary = text.Contains("Binary files ", StringComparison.Ordinal) || text.Contains("GIT binary patch", StringComparison.Ordinal);
        if (binary)
        {
            ShowDiffMessage(LocalizationText.Get("git.binary-diff"));
        }
        else if (string.IsNullOrWhiteSpace(text))
        {
            ShowDiffMessage(LocalizationText.Get("git.no-diff"));
        }
        else
        {
            var (added, removed) = CountDiffLines(text);
            DiffAddedText = "+" + added.ToString(CultureInfo.InvariantCulture);
            DiffRemovedText = "−" + removed.ToString(CultureInfo.InvariantCulture);
            HasDiffStats = true;
            DiffMessage = string.Empty;
            HasDiffSelection = true;
        }
        _diffRevision++;
        DiffUpdated?.Invoke();
    }

    internal static (int Added, int Removed) CountDiffLines(string patch)
    {
        int added = 0, removed = 0;
        using var reader = new StringReader(patch);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("+++", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal)
                || line.StartsWith("diff ", StringComparison.Ordinal) || line.StartsWith("index ", StringComparison.Ordinal)
                || line.StartsWith("@@", StringComparison.Ordinal)) continue;
            if (line.StartsWith('+')) added++;
            else if (line.StartsWith('-')) removed++;
        }
        return (added, removed);
    }

    private void ShowDiffMessage(string message)
    {
        DiffMessage = message;
        _diffText = string.Empty;
        _diffRevision++;
        DiffUpdated?.Invoke();
    }

    private void ClearDiff()
    {
        _diffText = string.Empty;
        _diffRevision++;
        SelectedChange = null;
        _selectedFileStaged = null;
        DiffPathText = string.Empty;
        DiffMessage = string.Empty;
        HasDiffStats = false;
        HasDiffSelection = false;
        _hasCommitBanner = false;
        OnPropertyChanged(nameof(HasCommitBanner));
        DiffUpdated?.Invoke();
    }

    [RelayCommand]
    private void ToggleStagedExpanded()
    {
        IsStagedExpanded = !IsStagedExpanded;
        OnPropertyChanged(nameof(ShowStagedEmptyHint));
    }

    [RelayCommand]
    private void ToggleUnstagedExpanded()
    {
        IsUnstagedExpanded = !IsUnstagedExpanded;
        OnPropertyChanged(nameof(ShowUnstagedEmptyHint));
    }

    [RelayCommand]
    private void DismissSyncErrorBanner()
    {
        SyncErrorTitle = string.Empty;
        SyncErrorMessage = string.Empty;
    }

    [RelayCommand]
    private async Task RefreshCurrentRepositoryAsync()
    {
        if (SelectedRepository == null || _workspace == null) return;
        DismissSyncErrorBanner();
        await SelectRepositoryAsync(SelectedRepository, preserveSelection: true);
    }

    [RelayCommand]
    private async Task StageAsync(GitChangeEntry? change)
    {
        if (_workspace == null || SelectedRepository == null) return;
        var keepPath = change?.Path ?? SelectedFilePath;
        await RunOperationAsync(
            () => _workspace.ApplyAsync(SelectedRepository.Root, change != null ? [change.Path] : ["."], GitMutation.Stage),
            previousPath: keepPath, preferStaged: true);
    }

    [RelayCommand]
    private async Task UnstageAsync(GitChangeEntry? change)
    {
        if (_workspace == null || SelectedRepository == null) return;
        var keepPath = change?.Path ?? SelectedFilePath;
        await RunOperationAsync(
            () => _workspace.ApplyAsync(SelectedRepository.Root, change != null ? [change.Path] : ["."], GitMutation.Unstage),
            previousPath: keepPath, preferStaged: false);
    }

    [RelayCommand]
    private async Task DiscardAsync(GitChangeEntry? change)
    {
        if (_workspace == null || SelectedRepository == null || change == null) return;
        try
        {
            await _workspace.ApplyAsync(SelectedRepository.Root, [change.Path], GitMutation.Discard);
            await AfterMutationAsync(change.Path, preferStaged: null, selectFirstIfMissing: true);
        }
        catch (Exception ex) { RaiseError(ex); }
    }

    public Task DiscardConfirmedAsync(GitChangeEntry change) => DiscardAsync(change);

    [RelayCommand]
    private async Task StageAllAsync() => await StageAsync(null);

    [RelayCommand]
    private async Task UnstageAllAsync() => await UnstageAsync(null);

    [RelayCommand]
    private async Task CommitAsync() => await CommitCoreAsync(push: false);

    [RelayCommand]
    private async Task CommitAndPushAsync() => await CommitCoreAsync(push: true);

    [RelayCommand]
    private async Task PushNowAsync() => await PushAsync();

    private async Task CommitCoreAsync(bool push)
    {
        if (SelectedRepository == null || _workspace == null || IsCommitting || IsSyncing) return;
        if (CommitMessage.Trim().Length == 0)
        {
            RaiseError(LocalizationText.Get("gitw.message-required"));
            return;
        }
        DismissSyncErrorBanner();
        IsCommitting = true;
        try
        {
            await _workspace.CommitAsync(SelectedRepository.Root, CommitMessage, stageAll: StagedChanges.Count == 0);
            _drafts.Remove(SelectedRepository.Root);
            CommitMessage = string.Empty;
            if (push)
            {
                try
                {
                    await _workspace.PushAsync(SelectedRepository.Root);
                    NoticeRaised?.Invoke(LocalizationText.Get("gitw.commit-push-done"));
                }
                catch (Exception pushEx)
                {
                    SyncErrorTitle = LocalizationText.Get("gitw.push-failed-title");
                    SyncErrorMessage = pushEx.Message;
                    NoticeRaised?.Invoke(LocalizationText.Get("gitw.commit-done"));
                }
            }
            else
            {
                NoticeRaised?.Invoke(LocalizationText.Get("gitw.commit-done"));
            }
            await AfterMutationAsync(null, preferStaged: null, selectFirstIfMissing: true);
            if (HistorySelected) await LoadHistoryAsync(reset: true);
        }
        catch (Exception ex) { RaiseError(ex); }
        finally { IsCommitting = false; }
    }

    [RelayCommand]
    private async Task PullAsync()
    {
        if (SelectedRepository == null || _workspace == null || IsSyncing) return;
        DismissSyncErrorBanner();
        IsSyncing = true;
        UpdateSyncStates(SelectedRepository);
        OnPropertyChanged(nameof(CanCommit));
        try
        {
            var behind = SelectedRepository.Behind;
            var branch = SelectedRepository.Branch;
            await _workspace.PullAsync(SelectedRepository.Root);
            await AfterMutationAsync(SelectedFilePath, _selectedFileStaged, selectFirstIfMissing: true);
            NoticeRaised?.Invoke(behind > 0
                ? LocalizationText.Get("gitw.pull-updated", behind, branch)
                : LocalizationText.Get("gitw.pull-done", SelectedRepository.Name));
        }
        catch (Exception ex)
        {
            SyncErrorTitle = LocalizationText.Get("gitw.pull-failed-title");
            SyncErrorMessage = ex.Message;
            await AfterMutationAsync(SelectedFilePath, _selectedFileStaged, selectFirstIfMissing: false);
        }
        finally
        {
            IsSyncing = false;
            if (SelectedRepository != null) UpdateSyncStates(SelectedRepository);
            OnPropertyChanged(nameof(CanCommit));
        }
    }

    [RelayCommand]
    private async Task PushAsync()
    {
        if (SelectedRepository == null || _workspace == null || IsSyncing) return;
        DismissSyncErrorBanner();
        IsSyncing = true;
        UpdateSyncStates(SelectedRepository);
        OnPropertyChanged(nameof(CanCommit));
        try
        {
            var ahead = SelectedRepository.Ahead;
            var branch = SelectedRepository.Branch;
            await _workspace.PushAsync(SelectedRepository.Root);
            await AfterMutationAsync(SelectedFilePath, _selectedFileStaged, selectFirstIfMissing: true);
            NoticeRaised?.Invoke(LocalizationText.Get("gitw.push-done", ahead, branch));
        }
        catch (Exception ex)
        {
            SyncErrorTitle = LocalizationText.Get("gitw.push-failed-title");
            SyncErrorMessage = ex.Message;
        }
        finally
        {
            IsSyncing = false;
            if (SelectedRepository != null) UpdateSyncStates(SelectedRepository);
            OnPropertyChanged(nameof(CanCommit));
        }
    }

    [RelayCommand]
    private async Task PullAllAsync()
    {
        if (_workspace == null || IsPullingAll) return;
        _pullAllCts?.Cancel();
        _pullAllCts?.Dispose();
        _pullAllCts = new CancellationTokenSource();
        var token = _pullAllCts.Token;
        try
        {
            IsPullingAll = true;
            IsBusy = true;
            BusyText = LocalizationText.Get("gitw.pulling-all");
            var result = await _workspace.PullAllAsync(token);
            RebuildRepositories();
            var message = result.Failed > 0
                ? LocalizationText.Get("gitw.pull-all-done", result.Updated, result.Unchanged, result.Failed)
                : LocalizationText.Get("gitw.pull-all-done-ok", result.Updated, result.Unchanged);
            NoticeRaised?.Invoke(message);
            await SelectCurrentRepositoryAfterBatchAsync();
        }
        catch (OperationCanceledException)
        {
            NoticeRaised?.Invoke(LocalizationText.Get("gitw.pull-all-cancelled"));
        }
        catch (Exception ex) { RaiseError(ex); }
        finally
        {
            IsPullingAll = false;
            IsBusy = false;
            BusyText = string.Empty;
        }
    }

    [RelayCommand]
    private void CancelPullAll()
    {
        _pullAllCts?.Cancel();
    }

    private async Task SelectCurrentRepositoryAfterBatchAsync()
    {
        if (SelectedRepository == null) return;
        var repo = Repositories.FirstOrDefault(item => item.Root == SelectedRepository.Root);
        if (repo != null) await SelectRepositoryAsync(repo, preserveSelection: true);
    }

    private async Task RunOperationAsync(Func<Task> operation, string? previousPath = null, bool? preferStaged = null)
    {
        if (SelectedRepository == null) return;
        try
        {
            await operation();
            await AfterMutationAsync(previousPath, preferStaged, selectFirstIfMissing: true);
        }
        catch (Exception ex) { RaiseError(ex); }
    }

    private async Task AfterMutationAsync(string? previousPath, bool? preferStaged, bool selectFirstIfMissing)
    {
        if (SelectedRepository == null || _workspace == null) return;
        var summary = await _workspace.RefreshAsync(SelectedRepository.Root);
        if (summary == null) return;
        UpdateRepositoryInList(summary);
        ApplyChanges(summary);
        if (HistorySelected) await LoadHistoryAsync(reset: true);
        var row = string.IsNullOrEmpty(previousPath) ? null : FindMatchingChange(previousPath, preferStaged);
        if (row != null) await SelectChangeAsync(row);
        else if (selectFirstIfMissing)
        {
            if (StagedChanges.Count > 0) await SelectChangeAsync(StagedChanges[0]);
            else if (UnstagedChanges.Count > 0) await SelectChangeAsync(UnstagedChanges[0]);
            else ClearDiff();
        }
    }

    [RelayCommand]
    private void ShowChanges()
    {
        HistorySelected = false;
        var existing = string.IsNullOrEmpty(SelectedFilePath) ? null : FindMatchingChange(SelectedFilePath, _selectedFileStaged);
        if (existing != null) _ = SelectChangeAsync(existing);
        else if (StagedChanges.Count > 0) _ = SelectChangeAsync(StagedChanges[0]);
        else if (UnstagedChanges.Count > 0) _ = SelectChangeAsync(UnstagedChanges[0]);
        else ClearDiff();
    }

    [RelayCommand]
    private async Task ShowHistoryAsync()
    {
        HistorySelected = true;
        if (Commits.Count == 0) await LoadHistoryAsync(reset: true);
        else if (SelectedCommit != null) await LoadCommitAsync(SelectedCommit);
    }

    [RelayCommand]
    private async Task LoadMoreHistoryAsync()
    {
        await LoadHistoryAsync(reset: false);
    }

    private async Task LoadHistoryAsync(bool reset)
    {
        if (_workspace == null || SelectedRepository == null) return;
        _historyCts?.Cancel();
        _historyCts?.Dispose();
        _historyCts = new CancellationTokenSource();
        var token = _historyCts.Token;
        IsLoadingHistory = true;
        try
        {
            var skip = reset ? 0 : _allCommits.Count;
            var page = await _workspace.GetHistoryAsync(SelectedRepository.Root, FileHistoryPath, skip, token);
            if (token.IsCancellationRequested) return;
            if (reset)
            {
                _allCommits.Clear();
                Commits.Clear();
                CommitFiles.Clear();
                SelectedCommit = null;
                SelectedCommitFile = null;
            }
            foreach (var commit in page.Commits) _allCommits.Add(new GitCommitRow(commit));
            CanLoadMoreHistory = page.HasMore;
            ApplyHistoryFilter(selectFirstIfMissing: reset || SelectedCommit == null);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HistoryEmptyText = ex.Message; OnPropertyChanged(nameof(HasHistoryCommits)); }
        finally { if (!token.IsCancellationRequested) IsLoadingHistory = false; }
    }

    partial void OnHistorySearchTextChanged(string value) => ApplyHistoryFilter(selectFirstIfMissing: true);

    [RelayCommand]
    private void ClearHistorySearch() => HistorySearchText = string.Empty;

    private void ApplyHistoryFilter(bool selectFirstIfMissing)
    {
        var query = HistorySearchText.Trim();
        var previousId = SelectedCommit?.Commit.Id;
        Commits.Clear();
        foreach (var row in _allCommits)
        {
            if (query.Length == 0
                || row.Subject.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || row.Commit.Author.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                || row.Commit.Id.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            {
                Commits.Add(row);
            }
        }
        HistoryEmptyText = query.Length > 0
            ? LocalizationText.Get("gitw.history-search-empty")
            : HasFileHistory
                ? LocalizationText.Get("gitw.history-file-empty")
                : LocalizationText.Get("git.no-history");
        OnPropertyChanged(nameof(HasHistoryCommits));
        var match = previousId == null ? null : Commits.FirstOrDefault(c => c.Commit.Id == previousId);
        if (match != null) SelectedCommit = match;
        else if (selectFirstIfMissing)
        {
            if (Commits.Count > 0) SelectedCommit = Commits[0];
            else
            {
                SelectedCommit = null;
                CommitFiles.Clear();
                CommitFilesHeaderText = LocalizationText.Get("gitw.commit-files-count", 0);
                ClearDiff();
            }
        }
    }

    partial void OnSelectedCommitChanged(GitCommitRow? value)
    {
        if (value != null) _ = LoadCommitAsync(value);
        else
        {
            CommitFiles.Clear();
            CommitFilesHeaderText = LocalizationText.Get("gitw.commit-files-count", 0);
        }
    }

    private async Task LoadCommitAsync(GitCommitRow row)
    {
        if (_workspace == null || SelectedRepository == null) return;
        try
        {
            var files = await _workspace.GetCommitFilesAsync(SelectedRepository.Root, row.Commit.Id);
            if (!ReferenceEquals(SelectedCommit, row)) return;
            CommitFiles.Clear();
            foreach (var file in files) CommitFiles.Add(new GitCommitFileRow(file));
            CommitFilesHeaderText = LocalizationText.Get("gitw.commit-files-count", CommitFiles.Count);
            SelectedCommitFile = null;
            var preferred = !string.IsNullOrEmpty(FileHistoryPath)
                ? CommitFiles.FirstOrDefault(f => f.File.Path == FileHistoryPath)
                : null;
            SelectedCommitFile = preferred ?? CommitFiles.FirstOrDefault();
            if (CommitFiles.Count == 0) ClearDiff();
        }
        catch (Exception ex) { RaiseError(ex); }
    }

    partial void OnSelectedCommitFileChanged(GitCommitFileRow? value)
    {
        if (value != null) _ = LoadCommitDiffAsync(value);
    }

    private async Task LoadCommitDiffAsync(GitCommitFileRow row)
    {
        if (_workspace == null || SelectedRepository == null || SelectedCommit == null) return;
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
        _selectionCts = new CancellationTokenSource();
        var token = _selectionCts.Token;
        IsLoadingDiff = true;
        DiffMessage = string.Empty;
        try
        {
            var text = await _workspace.GetCommitDiffAsync(SelectedRepository.Root, SelectedCommit.Commit.Id, row.File.Path, token);
            if (token.IsCancellationRequested) return;
            _commitBannerSubject = SelectedCommit.Subject;
            _commitBannerDetail = SelectedCommit.Detail;
            _hasCommitBanner = true;
            OnPropertyChanged(nameof(CommitBannerSubject));
            OnPropertyChanged(nameof(CommitBannerDetail));
            OnPropertyChanged(nameof(HasCommitBanner));
            ApplyDiff(text, row.File.Path, row.StatusText, row.StatusClass);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowDiffMessage(ex.Message); }
        finally { if (!token.IsCancellationRequested) IsLoadingDiff = false; }
    }

    public string CommitBannerSubject => _commitBannerSubject;
    public string CommitBannerDetail => _commitBannerDetail;
    public bool HasCommitBanner => _hasCommitBanner;
    public string CommitShortId => SelectedCommit?.Hash ?? string.Empty;
    public string CommitFullId => SelectedCommit?.Commit.Id ?? string.Empty;

    [RelayCommand]
    public async Task ShowFileHistoryAsync(string? path)
    {
        var target = path ?? (HistorySelected ? SelectedCommitFile?.File.Path : SelectedFilePath) ?? DiffPathText;
        if (string.IsNullOrEmpty(target)) return;
        FileHistoryPath = target;
        HistorySelected = true;
        _allCommits.Clear();
        Commits.Clear();
        SelectedCommit = null;
        CommitFiles.Clear();
        OnPropertyChanged(nameof(HistoryScopeText));
        OnPropertyChanged(nameof(DirtySummaryText));
        await LoadHistoryAsync(reset: true);
    }

    [RelayCommand]
    private async Task ClearFileHistoryAsync()
    {
        FileHistoryPath = null;
        _allCommits.Clear();
        Commits.Clear();
        SelectedCommit = null;
        CommitFiles.Clear();
        OnPropertyChanged(nameof(HistoryScopeText));
        OnPropertyChanged(nameof(DirtySummaryText));
        await LoadHistoryAsync(reset: true);
    }

    [RelayCommand]
    private void SetDiffMode(string? mode)
    {
        var split = !string.Equals(mode, "unified", StringComparison.OrdinalIgnoreCase);
        if (IsSplitDiff == split) return;
        IsSplitDiff = split;
        DiffUpdated?.Invoke();
    }

    [RelayCommand]
    private void ToggleDiffMode()
    {
        IsSplitDiff = !IsSplitDiff;
        DiffUpdated?.Invoke();
    }

    [RelayCommand]
    private async Task RevealSelectedFileAsync()
    {
        if (SelectedRepository == null || _tabOpener == null) return;
        var relative = HistorySelected ? SelectedCommitFile?.File.Path : SelectedFilePath;
        if (string.IsNullOrEmpty(relative)) relative = DiffPathText;
        if (string.IsNullOrEmpty(relative)) return;
        var fullPath = Path.GetFullPath(Path.Combine(SelectedRepository.Root, relative));
        var targetDir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(targetDir) && Directory.Exists(targetDir))
            await _tabOpener.OpenFolderAsync(targetDir);
        else if (Directory.Exists(SelectedRepository.Root))
            await _tabOpener.OpenFolderAsync(SelectedRepository.Root);
    }

    public async Task RelocateRepositoryAsync(GitRepositorySummary repo, string newRoot)
    {
        if (_workspace == null) return;
        try
        {
            await _workspace.RelocateRepositoryAsync(repo.Root, newRoot);
            RebuildRepositories();
            NoticeRaised?.Invoke(LocalizationText.Get("gitw.repository-relocated"));
        }
        catch (Exception ex) { RaiseError(ex); }
    }

    [RelayCommand]
    private async Task OpenRepositoryAsync()
    {
        if (SelectedRepository == null || _tabOpener == null) return;
        await _tabOpener.OpenFolderAsync(SelectedRepository.Root);
    }

    [RelayCommand]
    private async Task OpenTerminalAsync()
    {
        if (SelectedRepository == null || _launcher == null) return;
        try { await _launcher.OpenInTerminalAsync(SelectedRepository.Root); }
        catch (Exception ex) { RaiseError(ex); }
    }

    [RelayCommand]
    private async Task RemoveRepositoryAsync(GitRepositorySummary? repo)
    {
        if (repo == null || _workspace == null) return;
        try
        {
            await _workspace.RemoveRepositoryAsync(repo.Root);
            RebuildRepositories();
            if (SelectedRepository?.Root == repo.Root)
            {
                SelectedRepository = Repositories.FirstOrDefault();
                if (SelectedRepository == null) ClearDiff();
            }
        }
        catch (Exception ex) { RaiseError(ex); }
    }

    [RelayCommand]
    private async Task TogglePinnedAsync(GitRepositorySummary? repo)
    {
        if (repo == null || _workspace == null) return;
        try
        {
            await _workspace.SetPinnedAsync(repo.Root, !repo.IsPinned);
            RebuildRepositories();
        }
        catch (Exception ex) { RaiseError(ex); }
    }

    [RelayCommand]
    public async Task AddRepositoriesAsync(IReadOnlyList<string>? roots)
    {
        if (roots == null || roots.Count == 0 || _workspace == null) return;
        try
        {
            await _workspace.AddRepositoriesAsync(roots);
            RebuildRepositories();
            if (SelectedRepository == null && Repositories.Count > 0) SelectedRepository = Repositories[0];
            NoticeRaised?.Invoke(LocalizationText.Get("gitw.repositories-added", roots.Count));
        }
        catch (Exception ex) { RaiseError(ex); }
    }

    [RelayCommand]
    private async Task LoadMoreAsync()
    {
        if (SelectedRepository == null || _workspace == null) return;
        await RefreshAsync(showProgress: false);
    }

    private void OnWorkspaceChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            RebuildRepositories();
        });
    }

    private void OnLanguageChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            RaiseStrings();
            UpdateFooter();
        });
    }

    private void RaiseStrings()
    {
        PullText = LocalizationText.Get("gitw.pull");
        PushText = LocalizationText.Get("gitw.push");
        ConflictTitle = LocalizationText.Get("gitw.conflict-title");
        ConflictDescription = LocalizationText.Get("gitw.conflict-desc");
        StagedHeaderText = LocalizationText.Get("gitw.staged-header", StagedChanges.Count);
        UnstagedHeaderText = LocalizationText.Get("gitw.unstaged-header", UnstagedChanges.Count);
        if (SelectedRepository != null)
        {
            ChangesTabText = LocalizationText.Get("gitw.tab-changes", SelectedRepository.ChangeCount);
            CleanTitle = LocalizationText.Get("gitw.clean-title");
            CleanDescription = SelectedRepository.Ahead > 0
                ? LocalizationText.Get("gitw.clean-ahead", SelectedRepository.Ahead)
                : LocalizationText.Get("gitw.clean-desc");
            UpdateSyncStates(SelectedRepository);
        }
        HistoryTabText = LocalizationText.Get("gitw.tab-history");
        CommitFilesHeaderText = LocalizationText.Get("gitw.commit-files-count", CommitFiles.Count);
        HistoryEmptyText = HasHistorySearch
            ? LocalizationText.Get("gitw.history-search-empty")
            : HasFileHistory ? LocalizationText.Get("gitw.history-file-empty") : LocalizationText.Get("git.no-history");
        OnPropertyChanged(nameof(HistoryScopeText));
        OnPropertyChanged(nameof(DirtySummaryText));
        OnPropertyChanged(nameof(CommitButtonText));
        OnPropertyChanged(nameof(StageSelectedFileButtonText));
        OnPropertyChanged(nameof(CanCommit));
    }

    private void UpdateFooter()
    {
        if (_workspace == null) return;
        var total = _workspace.RepositoryRoots.Count;
        var dirty = _workspace.DirtyRepositoryCount;
        FooterRepositoryText = LocalizationText.Get("gitw.footer-summary", total, dirty);
        FooterGitText = _workspace.GitVersion is { } version
            ? LocalizationText.Get("gitw.footer-git", version, GitCommitRow.FormatRelativeTime(_workspace.LastRefreshed ?? DateTimeOffset.Now))
            : LocalizationText.Get("gitw.footer-git-missing");
        OnPropertyChanged(nameof(IsGitAvailable));
    }

    public void UpdateActivity(bool active)
    {
        if (active)
        {
            UpdateFooter();
            if (!_initialized) _ = InitializeAsync();
        }
    }

    private void RaiseError(Exception ex) => RaiseError(ex.Message);

    private void RaiseError(string message)
    {
        if (_disposed) return;
        ErrorRaised?.Invoke(message);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_workspace != null) _workspace.Changed -= OnWorkspaceChanged;
        if (_localization != null) _localization.LanguageChanged -= OnLanguageChanged;
        _selectionCts?.Cancel(); _selectionCts?.Dispose();
        _historyCts?.Cancel(); _historyCts?.Dispose();
        _pullAllCts?.Cancel(); _pullAllCts?.Dispose();
    }
}

public interface ITabOpener
{
    Task OpenFolderAsync(string path);
}
