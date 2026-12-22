using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Preview;
using MacExplorer.ViewModels;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class GitWorkspaceView : UserControl, ITabOpener, IDisposable, IWorkspaceTabChangeAware
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private readonly DiffPreviewView _diffPreview;
    private Control[] _visibilityAncestors = [];
    private CancellationTokenSource? _diffCts;
    private bool _attached;
    private bool _listening;
    private bool _disposed;
    private bool _syncingSelection;
    private bool _compact;
    private bool _showDiff;
    private bool _autoUnified;
    private string? _shownRepositoryRoot;
    private string _layoutMode = string.Empty;

    public GitWorkspaceViewModel ViewModel { get; }
    internal Func<string, Task>? OpenDirectory { get; set; }

    public GitWorkspaceView() : this(
        App.Services?.GetService<IGitWorkspaceService>(),
        App.Services?.GetService<IApplicationLauncherService>())
    {
    }

    internal GitWorkspaceView(IGitWorkspaceService? workspace, IApplicationLauncherService? launcher)
    {
        ViewModel = new GitWorkspaceViewModel(workspace, launcher, this);
        InitializeComponent();
        DataContext = ViewModel;
        _diffPreview = new DiffPreviewView();
        DiffHost.Content = _diffPreview;
        RepositoryList.AddHandler(PointerPressedEvent, OnRepositoryPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        StagedList.AddHandler(PointerPressedEvent, OnStagedPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        UnstagedList.AddHandler(PointerPressedEvent, OnUnstagedPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(KeyDownEvent, OnViewKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        RepositoryMenu.Opening += OnRepositoryMenuOpening;
        ViewModel.DiffUpdated += OnDiffUpdated;
        ViewModel.ErrorRaised += OnErrorRaised;
        ViewModel.NoticeRaised += OnNoticeRaised;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        _timer.Tick += OnTick;
        SizeChanged += (_, _) => UpdateLayoutMode();
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            _visibilityAncestors = this.GetVisualAncestors().OfType<Control>().ToArray();
            foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged += OnAncestorPropertyChanged;
            UpdateLayoutMode();
            UpdateActivity();
            Dispatcher.UIThread.Post(UpdateActivity);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            StopWatchingAncestors();
            UpdateActivity();
        };
        PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateActivity(); };
    }

    internal Task RefreshAsync(bool showProgress = true) => ViewModel.RefreshAsync(showProgress, force: true);
    internal Task PullAllAsync() => ViewModel.PullAllCommand.ExecuteAsync(null);
    internal Task ShowAddRepositoryAsync() => ShowAddRepositoryDialogAsync();
    internal async Task SelectTargetAsync(GitWorkspaceRequest request)
    {
        await ViewModel.SelectTargetAsync(request);
        if (_compact && ViewModel.IsChangesTab && ViewModel.HasDiffSelection)
        {
            _showDiff = true;
            UpdateLayoutMode();
        }
    }

    public Task OpenFolderAsync(string path) => OpenDirectory?.Invoke(path) ?? Task.CompletedTask;

    void IWorkspaceTabChangeAware.OnTabChanging(ExplorerTabViewModel? oldTab, ExplorerTabViewModel? newTab)
    {
        if (ReferenceEquals(oldTab, newTab)) return;
        RepositoryMenu.Close();
        if (newTab?.FileList.IsGitWorkspacePage != true)
        {
            _diffCts?.Cancel();
            _timer.Stop();
            ViewModel.UpdateActivity(false);
            _listening = false;
        }
    }

    internal void UpdateActivity()
    {
        var active = !_disposed && _attached && IsEffectivelyVisible;
        if (active == _listening) return;
        _listening = active;
        if (active)
        {
            ViewModel.UpdateActivity(true);
            _timer.Start();
        }
        else
        {
            _timer.Stop();
            ViewModel.UpdateActivity(false);
            RepositoryMenu.Close();
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (!ViewModel.IsRefreshing) _ = ViewModel.RefreshAsync(false, force: false);
    }

    private void OnAncestorPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == IsVisibleProperty) Dispatcher.UIThread.Post(UpdateActivity);
    }

    private void StopWatchingAncestors()
    {
        foreach (var ancestor in _visibilityAncestors) ancestor.PropertyChanged -= OnAncestorPropertyChanged;
        _visibilityAncestors = [];
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(GitWorkspaceViewModel.SelectedFilePath) or nameof(GitWorkspaceViewModel.SelectedChange))
            SyncListSelection();
        else if (e.PropertyName == nameof(GitWorkspaceViewModel.SelectedRepository) && _compact)
        {
            var root = ViewModel.SelectedRepository?.Root;
            if (root == _shownRepositoryRoot) return;
            _shownRepositoryRoot = root;
            _showDiff = false;
            UpdateLayoutMode();
        }
    }

    private void SyncListSelection()
    {
        _syncingSelection = true;
        try
        {
            var path = ViewModel.SelectedFilePath;
            var preferStaged = ViewModel.SelectedFileStaged;
            if (string.IsNullOrEmpty(path))
            {
                StagedList.SelectedItem = null;
                UnstagedList.SelectedItem = null;
                return;
            }
            if (preferStaged == true)
            {
                StagedList.SelectedItem = ViewModel.StagedChanges.FirstOrDefault(change => change.Path == path);
                UnstagedList.SelectedItem = null;
            }
            else if (preferStaged == false)
            {
                StagedList.SelectedItem = null;
                UnstagedList.SelectedItem = ViewModel.UnstagedChanges.FirstOrDefault(change => change.Path == path);
            }
            else
            {
                var staged = ViewModel.StagedChanges.FirstOrDefault(change => change.Path == path);
                StagedList.SelectedItem = staged;
                UnstagedList.SelectedItem = staged == null
                    ? ViewModel.UnstagedChanges.FirstOrDefault(change => change.Path == path)
                    : null;
            }
        }
        finally { _syncingSelection = false; }
    }

    private async void OnStagedSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || StagedList.SelectedItem is not GitChangeEntry entry) return;
        _syncingSelection = true;
        try { UnstagedList.SelectedItem = null; } finally { _syncingSelection = false; }
        await ViewModel.SelectChangeAsync(entry);
        if (_compact) { _showDiff = true; UpdateLayoutMode(); }
    }

    private async void OnUnstagedSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || UnstagedList.SelectedItem is not GitChangeEntry entry) return;
        _syncingSelection = true;
        try { StagedList.SelectedItem = null; } finally { _syncingSelection = false; }
        await ViewModel.SelectChangeAsync(entry);
        if (_compact) { _showDiff = true; UpdateLayoutMode(); }
    }

    private void OnRepositoryPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var row = (e.Source as Visual)?.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        if (row?.DataContext is GitRepositorySummary repository)
            RepositoryList.SelectedItem = repository;
    }

    private void OnStagedPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed) return;
        var row = (e.Source as Visual)?.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        if (row?.DataContext is GitChangeEntry change)
            StagedList.SelectedItem = change;
    }

    private void OnUnstagedPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsRightButtonPressed) return;
        var row = (e.Source as Visual)?.GetVisualAncestors().OfType<ListBoxItem>().FirstOrDefault();
        if (row?.DataContext is GitChangeEntry change)
        {
            UnstagedList.SelectedItem = change;
            ContextDiscardMenuItem.IsVisible = change.CanDiscard;
        }
    }

    private void OnRepositoryMenuOpening(object? sender, EventArgs e)
    {
        var repo = ViewModel.SelectedRepository;
        var pinned = repo?.IsPinned == true;
        RepositoryPinItem.Header = LocalizationText.Get(pinned ? "gitw.unpin" : "gitw.pin");
        RepositoryPullItem.IsEnabled = repo is { IsUnavailable: false, HasRemote: true, HasConflicts: false };
        RepositoryPushItem.IsEnabled = repo is { IsUnavailable: false, HasRemote: true, HasConflicts: false, Ahead: > 0 };
        RepositoryRelocateItem.IsVisible = repo?.IsMissing == true;
        RepositoryAuthorizeItem.IsVisible = repo?.IsLocked == true;
    }

    private async void OnDiffUpdated()
    {
        _diffCts?.Cancel(); _diffCts?.Dispose();
        var request = new CancellationTokenSource(); _diffCts = request;
        var text = ViewModel.DiffText;
        var revision = ViewModel.DiffRevision;
        if (string.IsNullOrEmpty(text))
        {
            _diffPreview.Clear();
            return;
        }
        try
        {
            var document = await Task.Run(() => DiffPreviewDocument.Parse(text));
            if (request.IsCancellationRequested || revision != ViewModel.DiffRevision) return;
            _diffPreview.SetLabels(ViewModel.HasCommitBanner
                ? LocalizationText.Get("gitw.diff-before-commit")
                : LocalizationText.Get("gitw.diff-before-worktree"),
                ViewModel.HasCommitBanner
                ? LocalizationText.Get("gitw.diff-after-commit-hash", ViewModel.CommitShortId)
                : LocalizationText.Get("gitw.diff-after-worktree"));
            _diffPreview.SetGitDocument(document, unified: !ViewModel.IsSplitDiff);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnErrorRaised(string message) => ShowError(message);
    private void OnNoticeRaised(string message) => ShowNotice(message);

    private Window? OwnerWindow => TopLevel.GetTopLevel(this) as Window;
    private void ShowError(string message)
    {
        if (OwnerWindow is { } window) AppToast.ShowError(window, message);
    }
    private void ShowNotice(string message)
    {
        if (OwnerWindow is { } window) AppToast.ShowSuccess(window, message);
    }

    private async void OnAddRepositoryClick(object? sender, RoutedEventArgs e) => await ShowAddRepositoryDialogAsync();

    private async void OnManualAddRepositoryClick(object? sender, RoutedEventArgs e)
    {
        var window = OwnerWindow;
        if (window?.StorageProvider is not { } storage) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("gitw.add-manual"),
            AllowMultiple = true
        });
        if (folders.Count == 0) return;
        var paths = folders.Select(f => f.Path.LocalPath).Where(p => !string.IsNullOrEmpty(p)).ToArray();
        foreach (var path in paths) DirectoryAccess.Current.RememberSelection(path);
        var valid = paths.Select(GitWorkspaceService.ResolveRepositoryRoot).Where(r => r != null).Distinct(StringComparer.Ordinal).ToArray()!;
        if (valid.Length == 0)
        {
            ShowError(LocalizationText.Get("git.no-repository"));
            return;
        }
        await ViewModel.AddRepositoriesAsync(valid!);
    }

    private async Task ShowAddRepositoryDialogAsync()
    {
        var window = OwnerWindow;
        if (window == null) return;
        var dialog = new GitAddRepositoryDialog(ViewModel.WorkspaceService, App.Services?.GetService<IPinnedFolderService>());
        var roots = await dialog.ShowDialog<IReadOnlyList<string>?>(window);
        if (roots is { Count: > 0 }) await ViewModel.AddRepositoriesAsync(roots);
    }

    private async void OnStageFileClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is GitChangeEntry change)
            await ViewModel.StageCommand.ExecuteAsync(change);
    }

    private async void OnUnstageFileClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is GitChangeEntry change)
            await ViewModel.UnstageCommand.ExecuteAsync(change);
    }

    private async void OnDiscardFileClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is GitChangeEntry change)
            await ConfirmAndDiscardAsync(change);
    }

    private async Task ConfirmAndDiscardAsync(GitChangeEntry change)
    {
        var window = OwnerWindow;
        if (window == null || !change.CanDiscard) return;
        var message = LocalizationText.Get("gitw.discard-confirm", change.Path);
        var confirmed = await new ConfirmDialog(LocalizationText.Get("gitw.discard-title"), message,
            LocalizationText.Get("git.discard-accept"), isDanger: true).ShowDialog<bool>(window);
        if (confirmed) await ViewModel.DiscardConfirmedAsync(change);
    }

    private async void OnContextStageFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedChange is { CanStage: true } change)
            await ViewModel.StageCommand.ExecuteAsync(change);
    }

    private async void OnContextUnstageFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedChange is { Staged: true } change)
            await ViewModel.UnstageCommand.ExecuteAsync(change);
    }

    private async void OnContextDiscardFileClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedChange is { CanDiscard: true } change)
            await ConfirmAndDiscardAsync(change);
    }

    private async void OnContextFileHistoryClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedChange is { } change)
            await ViewModel.ShowFileHistoryAsync(change.Path);
    }

    private async void OnContextRevealFileClick(object? sender, RoutedEventArgs e)
    {
        await ViewModel.RevealSelectedFileCommand.ExecuteAsync(null);
    }

    private async void OnContextCopyFilePathClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { Clipboard: { } clipboard }) return;
        var path = ViewModel.SelectedChange?.Path ?? ViewModel.DiffPathText;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            await clipboard.SetTextAsync(path);
            ShowNotice(LocalizationText.Get("gitw.path-copied"));
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private async void OnStageSelectedFileClick(object? sender, RoutedEventArgs e)
    {
        var selected = ViewModel.SelectedChange;
        if (selected == null) return;
        if (selected.Staged) await ViewModel.UnstageCommand.ExecuteAsync(selected);
        else await ViewModel.StageCommand.ExecuteAsync(selected);
    }

    private async void OnShowFileHistoryClick(object? sender, RoutedEventArgs e)
    {
        await ViewModel.ShowFileHistoryAsync(null);
    }

    private async void OnCopyCommitHashClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { Clipboard: { } clipboard }) return;
        var fullHash = ViewModel.CommitFullId;
        var shortHash = ViewModel.CommitShortId;
        if (fullHash.Length == 0) return;
        try
        {
            await clipboard.SetTextAsync(fullHash);
            ShowNotice(LocalizationText.Get("gitw.hash-copied", shortHash));
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void OnCommitInputKeyDown(object? sender, KeyEventArgs e)
    {
        var shortcuts = Services.Impl.ShortcutService.Resolve();
        if (shortcuts.Matches(Services.ShortcutIds.GitCommit, e))
        {
            e.Handled = true;
            ViewModel.CommitCommand.Execute(null);
            return;
        }
        if (e.Key != Key.Enter) return;
        var modifiers = e.KeyModifiers;
        if ((modifiers & (KeyModifiers.Meta | KeyModifiers.Control)) == 0 || (modifiers & KeyModifiers.Shift) == 0) return;
        e.Handled = true;
        ViewModel.CommitAndPushCommand.Execute(null);
    }

    private async void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        var shortcuts = Services.Impl.ShortcutService.Resolve();
        if (shortcuts.IsRecording) return;
        var textInput = IsTextInput(e.Source);
        if (shortcuts.Matches(Services.ShortcutIds.GitChanges, e))
        {
            e.Handled = true;
            ViewModel.ShowChangesCommand.Execute(null);
        }
        else if (shortcuts.Matches(Services.ShortcutIds.GitHistory, e))
        {
            e.Handled = true;
            ViewModel.ShowHistoryCommand.Execute(null);
        }
        else if (shortcuts.Matches(Services.ShortcutIds.GitPull, e))
        {
            e.Handled = true;
            await ViewModel.PullCommand.ExecuteAsync(null);
        }
        else if (shortcuts.Matches(Services.ShortcutIds.GitPush, e))
        {
            e.Handled = true;
            await ViewModel.PushCommand.ExecuteAsync(null);
        }
        else if (shortcuts.Matches(Services.ShortcutIds.GitReload, e))
        {
            e.Handled = true;
            await ViewModel.ReloadCommand.ExecuteAsync(null);
        }
        else if (shortcuts.Matches(Services.ShortcutIds.GitRefresh, e))
        {
            e.Handled = true;
            await ViewModel.RefreshCurrentRepositoryCommand.ExecuteAsync(null);
        }
        else if (!textInput && shortcuts.Matches(Services.ShortcutIds.GitStage, e) && ViewModel.IsChangesTab && ViewModel.SelectedChange is { IsConflicted: false } change)
        {
            e.Handled = true;
            if (change.Staged) await ViewModel.UnstageCommand.ExecuteAsync(change);
            else await ViewModel.StageCommand.ExecuteAsync(change);
        }
    }

    private static bool IsTextInput(object? source) => source is TextBox
        || (source as Visual)?.GetVisualAncestors().OfType<TextBox>().Any() == true;

    private void OnBackToChangesClick(object? sender, RoutedEventArgs e)
    {
        _showDiff = false;
        UpdateLayoutMode();
    }

    private void OnRepositoryPullClick(object? sender, RoutedEventArgs e) => ViewModel.PullCommand.Execute(null);
    private void OnRepositoryPushClick(object? sender, RoutedEventArgs e) => ViewModel.PushCommand.Execute(null);
    private void OnRepositoryRefreshClick(object? sender, RoutedEventArgs e) => ViewModel.RefreshCurrentRepositoryCommand.Execute(null);
    private async void OnRepositoryOpenClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRepository != null) await OpenFolderAsync(ViewModel.SelectedRepository.Root);
    }
    private void OnRepositoryTerminalClick(object? sender, RoutedEventArgs e) => ViewModel.OpenTerminalCommand.Execute(null);
    private void OnRepositoryPinClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRepository != null) ViewModel.TogglePinnedCommand.Execute(ViewModel.SelectedRepository);
    }
    private void OnRepositoryRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedRepository != null) ViewModel.RemoveRepositoryCommand.Execute(ViewModel.SelectedRepository);
    }

    private async void OnRepositoryRelocateClick(object? sender, RoutedEventArgs e)
    {
        var repo = ViewModel.SelectedRepository;
        if (repo == null || OwnerWindow?.StorageProvider is not { } storage) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("gitw.relocate"),
            AllowMultiple = false
        });
        if (folders.Count == 0) return;
        var path = folders[0].Path.LocalPath;
        if (string.IsNullOrEmpty(path)) return;
        DirectoryAccess.Current.RememberSelection(path);
        await ViewModel.RelocateRepositoryAsync(repo, path);
    }

    private async void OnRepositoryAuthorizeClick(object? sender, RoutedEventArgs e)
    {
        var repo = ViewModel.SelectedRepository;
        if (repo == null || OwnerWindow?.StorageProvider is not { } storage) return;
        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = LocalizationText.Get("gitw.authorize"),
            AllowMultiple = false
        });
        if (folders.Count == 0) return;
        var path = folders[0].Path.LocalPath;
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            DirectoryAccess.Current.RememberSelection(path);
            await ViewModel.RefreshCurrentRepositoryCommand.ExecuteAsync(null);
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void UpdateLayoutMode()
    {
        var width = Bounds.Width;
        var compact = width > 0 && width < 580;
        var medium = width >= 580 && width < 900;
        var mode = compact ? _showDiff ? "compact-diff" : "compact-list" : medium ? "medium" : "wide";
        _compact = compact;
        if (mode == _layoutMode) return;
        _layoutMode = mode;
        var columns = GitLayout.ColumnDefinitions;
        columns[0].MinWidth = compact || medium ? 0 : 190;
        columns[0].Width = new GridLength(compact || medium ? 0 : 244);
        columns[1].Width = new GridLength(compact || medium ? 0 : 6);
        RepoSplitter.IsVisible = mode == "wide";
        RepoPane.IsVisible = mode == "wide";
        RepoSelectorBar.IsVisible = compact || medium;
        MiddlePane.IsVisible = !(compact && _showDiff);
        columns[2].MinWidth = compact ? 0 : 250;
        columns[2].Width = compact
            ? (_showDiff ? new GridLength(0) : new GridLength(1, GridUnitType.Star))
            : new GridLength(316);
        DiffSplitter.IsVisible = !compact;
        columns[3].Width = compact ? new GridLength(0) : new GridLength(6);
        DiffPane.IsVisible = !compact || _showDiff;
        columns[4].MinWidth = compact && !_showDiff ? 0 : 260;
        columns[4].Width = compact && !_showDiff ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        BackToChangesButton.IsVisible = compact && _showDiff;
        if (compact || medium)
        {
            if (ViewModel.IsSplitDiff)
            {
                _autoUnified = true;
                ViewModel.SetDiffModeCommand.Execute("unified");
            }
        }
        else if (_autoUnified)
        {
            _autoUnified = false;
            ViewModel.SetDiffModeCommand.Execute("split");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        StopWatchingAncestors();
        ViewModel.DiffUpdated -= OnDiffUpdated;
        ViewModel.ErrorRaised -= OnErrorRaised;
        ViewModel.NoticeRaised -= OnNoticeRaised;
        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Dispose();
        _diffCts?.Cancel(); _diffCts?.Dispose();
        _diffPreview.Clear();
    }
}
