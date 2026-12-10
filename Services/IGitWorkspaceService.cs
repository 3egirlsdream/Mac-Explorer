using MacExplorer.Models;

namespace MacExplorer.Services;

/// <summary>
/// Multi-repository Git workspace: repository list, working-tree summaries and the
/// small set of write operations used by the in-window Git surface.
/// </summary>
public interface IGitWorkspaceService
{
    /// <summary>Raised after repository list or summary state changes. May run on a worker thread.</summary>
    event Action? Changed;

    IReadOnlyList<GitRepositorySummary> Repositories { get; }
    IReadOnlyList<string> RepositoryRoots { get; }
    int DirtyRepositoryCount { get; }
    string? GitVersion { get; }
    DateTimeOffset? LastRefreshed { get; }
    bool IsRefreshing { get; }

    Task InitializeAsync(CancellationToken cancellationToken = default);
    Task RefreshAllAsync(bool force, CancellationToken cancellationToken = default);
    Task<GitRepositorySummary?> RefreshAsync(string root, CancellationToken cancellationToken = default);
    Task<GitRepositorySummary?> GetRepositoryAsync(string root, CancellationToken cancellationToken = default);
    Task AddRepositoriesAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default);
    Task RemoveRepositoryAsync(string root, CancellationToken cancellationToken = default);
    Task RelocateRepositoryAsync(string oldRoot, string newRoot, CancellationToken cancellationToken = default);
    Task SetPinnedAsync(string root, bool pinned, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GitRepositoryScanItem>> ScanAsync(string root, int maxDepth, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GitRepositoryScanItem>> DiscoverPinnedAsync(IEnumerable<string> folderPaths, CancellationToken cancellationToken = default);

    Task ApplyAsync(string root, IReadOnlyList<string> relativePaths, GitMutation mutation, CancellationToken cancellationToken = default);
    Task CommitAsync(string root, string message, bool stageAll, CancellationToken cancellationToken = default);
    Task PullAsync(string root, CancellationToken cancellationToken = default);
    Task PushAsync(string root, CancellationToken cancellationToken = default);
    Task<GitPullAllResult> PullAllAsync(CancellationToken cancellationToken = default);

    Task<string> GetDiffAsync(string root, string relativePath, bool staged, CancellationToken cancellationToken = default);
    Task<GitHistoryPage> GetHistoryAsync(string root, string? relativePath, int skip, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string root, string commitId, CancellationToken cancellationToken = default);
    Task<string> GetCommitDiffAsync(string root, string commitId, string? relativePath, CancellationToken cancellationToken = default);
}
