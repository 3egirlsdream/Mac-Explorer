using System.Collections.ObjectModel;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.Logging;

namespace MacExplorer.ViewModels;

public sealed record GitWorkspaceRequest(string Root, string? FilePath, bool ShowHistory);

public partial class FileListViewModel
{
    private readonly IGitWorkspaceService? _gitWorkspaceService;
    private GitWorkspaceRequest? _pendingGitWorkspaceRequest;
    private int _gitDirtyRepositoryCount;

    public bool IsGitWorkspacePage => CurrentPath == VirtualPath.Git;
    public event Action? GitWorkspaceRefreshRequested;
    public int GitDirtyRepositoryCount => _gitDirtyRepositoryCount;
    public bool HasGitDirtyRepositories => _gitDirtyRepositoryCount > 0;

    public Task OpenGitWorkspaceAsync(string? root = null, string? filePath = null, bool showHistory = false)
    {
        if (!string.IsNullOrEmpty(root))
            _pendingGitWorkspaceRequest = new GitWorkspaceRequest(root, filePath, showHistory);
        return NavigateToAsync(VirtualPath.Git);
    }

    internal GitWorkspaceRequest? ConsumeGitWorkspaceRequest()
    {
        var request = _pendingGitWorkspaceRequest;
        _pendingGitWorkspaceRequest = null;
        return request;
    }

    public void UpdateGitWorkspaceBreadcrumb(string? repositoryName)
    {
        if (!IsGitWorkspacePage) return;
        var segments = new ObservableCollection<BreadcrumbSegment>
        {
            new() { DisplayName = LocalizationText.Get("gitw.title"), FullPath = VirtualPath.Git, HasDropdown = false }
        };
        if (!string.IsNullOrWhiteSpace(repositoryName))
            segments.Add(new BreadcrumbSegment { DisplayName = repositoryName, FullPath = VirtualPath.Git, HasDropdown = false });
        _navigation.Breadcrumbs = segments;
    }

    private void NavigateToGitWorkspace()
    {
        BeginDirectoryWork();
        _navigation.SetWatchedDirectory(null);
        _ai.Reset();
        _search.Reset();
        _navigation.IsHomePage = false;
        _navigation.IsSearchMode = false;
        _navigation.IsAiView = false;
        _navigation.IsArchiveView = false;
        _navigation.IsRemoteView = false;
        _navigation.CurrentRemoteServerId = null;
        _navigation.CurrentPath = VirtualPath.Git;
        _navigation.Breadcrumbs = new ObservableCollection<BreadcrumbSegment>
        {
            new() { DisplayName = LocalizationText.Get("gitw.title"), FullPath = VirtualPath.Git, HasDropdown = false }
        };
        _navigation.UpdateHistoryForSentinelPath(VirtualPath.Git);
        ApplyEntries([]);
        ClearSelection();
        IsDirectoryLoading = IsLoading = false;
        StatusText = LocalizationText.Get("gitw.title");
    }

    private void SubscribeGitWorkspace()
    {
        if (_gitWorkspaceService == null) return;
        _gitWorkspaceService.Changed += OnGitWorkspaceChanged;
        _gitDirtyRepositoryCount = _gitWorkspaceService.DirtyRepositoryCount;
        _ = WarmGitWorkspaceAsync();
    }

    private async Task WarmGitWorkspaceAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(4), _startupSidebarCts.Token);
            if (_disposed) return;
            await _gitWorkspaceService!.InitializeAsync(_startupSidebarCts.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_disposed) _logger?.LogDebug(ex, "Git workspace warm-up failed");
        }
    }

    private void OnGitWorkspaceChanged()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            var count = _gitWorkspaceService?.DirtyRepositoryCount ?? 0;
            if (count == _gitDirtyRepositoryCount) return;
            _gitDirtyRepositoryCount = count;
            OnPropertyChanged(nameof(GitDirtyRepositoryCount));
            OnPropertyChanged(nameof(HasGitDirtyRepositories));
        });
    }
}
