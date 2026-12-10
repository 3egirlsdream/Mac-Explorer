using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Area", "Git")]
[Trait("Kind", "Unit")]
public sealed class GitWorkspaceTests
{
    private const string Summary = "# branch.oid 3333333333333333333333333333333333333333\0"
        + "# branch.head feature/git-workspace\0"
        + "# branch.upstream origin/feature/git-workspace\0"
        + "# branch.ab +2 -1\0"
        + "1 .M N... 100644 100644 100644 eeeeee eeeeee Services/Impl/Git Status.cs\0"
        + "1 M. N... 100644 100644 100644 eeeeee eeeeee Views/FinderSidebarView.axaml\0"
        + "2 R. N... 100644 100644 100644 eeeeee eeeeee R100 Views/New Name.axaml\0Views/Old Name.axaml\0"
        + "? Languages/zh-CN.json\0"
        + "u UU N... 100644 100644 100644 100644 eeeeee eeeeee eeeeee Conflict.txt\0"
        + "! ignored.txt\0";

    [Fact]
    public void StatusV2ProvidesBranchSyncAndAllChangeKindsInOneRead()
    {
        var summary = GitWorkspaceService.ParseSummary("/tmp/repo", Summary);
        Assert.Equal("repo", summary.Name);
        Assert.Equal("feature/git-workspace", summary.Branch);
        Assert.Equal(2, summary.Ahead);
        Assert.Equal(1, summary.Behind);
        Assert.True(summary.HasRemote);
        Assert.True(summary.HasConflicts);
        Assert.Equal(5, summary.ChangeCount);

        var modified = summary.Changes.Single(change => change.Path == "Services/Impl/Git Status.cs");
        Assert.True(modified.HasUnstaged);
        Assert.False(modified.HasStaged);

        var staged = summary.Changes.Single(change => change.Path == "Views/FinderSidebarView.axaml");
        Assert.True(staged.HasStaged);

        var renamed = summary.Changes.Single(change => change.Path == "Views/New Name.axaml");
        Assert.Equal("Views/Old Name.axaml", renamed.OriginalPath);
        Assert.True(renamed.HasStaged);

        var untracked = summary.Changes.Single(change => change.Path == "Languages/zh-CN.json");
        Assert.True(untracked.IsUntracked);

        var conflicted = summary.Changes.Single(change => change.Path == "Conflict.txt");
        Assert.True(conflicted.IsConflicted);
    }

    [Fact]
    public void StatusV2WithoutUpstreamHasNoRemoteAndNoSyncCounts()
    {
        var summary = GitWorkspaceService.ParseSummary("/tmp/repo",
            "# branch.head main\0# branch.ab +0 -0\0? new.txt\0");
        Assert.False(summary.HasRemote);
        Assert.False(summary.HasSync);
        Assert.Equal("main", summary.Branch);
        Assert.Single(summary.Changes);
    }

    [Fact]
    public void CommitFilesReadNameStatusWithRenamePairs()
    {
        var files = GitWorkspaceService.ParseCommitFiles("M\0AGENTS.md\0A\0Views/GitWorkspaceView.axaml\0R100\0Views/New.axaml\0Views/Old.axaml\0");
        Assert.Equal(3, files.Count);
        Assert.Equal(new MacExplorer.Models.GitCommitFile("AGENTS.md", 'M'), files[0]);
        Assert.Equal(new MacExplorer.Models.GitCommitFile("Views/GitWorkspaceView.axaml", 'A'), files[1]);
        Assert.Equal("Views/Old.axaml", files[2].OriginalPath);
        Assert.Equal("R", files[2].StatusText);
    }

    [Fact]
    public void DiffStatCountsOnlyContentLines()
    {
        var patch = "diff --git a/a b/a\nindex 1..2 100644\n--- a/a\n+++ b/a\n@@ -1,2 +1,2 @@\n-old\n+new\n context\n++plus\n--minus\n";
        var (added, removed) = GitWorkspaceViewModel.CountDiffLines(patch);
        Assert.Equal(2, added);
        Assert.Equal(2, removed);
    }

    [Fact]
    public void OperationArgumentsRejectUnknownCommandsAndQuoteMessageAsAnArgument()
    {
        Assert.Equal(["add", "--all"], GitWorkspaceService.OperationArguments("stage-all", []));
        Assert.Equal(["commit", "--no-verify", "-m", "feat: x"], GitWorkspaceService.OperationArguments("commit", ["feat: x"]));
        Assert.Equal(["pull", "--ff-only"], GitWorkspaceService.OperationArguments("pull", []));
        Assert.Throws<ArgumentException>(() => GitWorkspaceService.OperationArguments("push", ["origin"]));
    }

    [Fact]
    public async Task FilterWithoutMatchesKeepsConfiguredRepositoriesVisible()
    {
        var summary = GitWorkspaceService.ParseSummary("/tmp/repo", "# branch.head main\0# branch.ab +0 -0\0? new.txt\0");
        var workspace = new StubWorkspace([summary], ["/tmp/repo"]);
        using var viewModel = new GitWorkspaceViewModel(workspace, null, null);
        await viewModel.RefreshAsync(showProgress: true);
        Assert.False(viewModel.IsEmpty);
        Assert.True(viewModel.HasRepositories);
        Assert.False(viewModel.HasNoMatches);

        viewModel.SetFilterCommand.Execute("sync");

        Assert.False(summary.HasSync);
        Assert.False(viewModel.IsEmpty);
        Assert.True(viewModel.HasNoMatches);
        Assert.Empty(viewModel.Repositories);
        Assert.Null(viewModel.SelectedRepository);
        Assert.False(viewModel.HasNoChanges);

        viewModel.ClearFiltersCommand.Execute(null);

        Assert.False(viewModel.HasNoMatches);
        Assert.Single(viewModel.Repositories);
        Assert.Equal("/tmp/repo", viewModel.SelectedRepository?.Root);
    }

    [Fact]
    public async Task WorkspaceWithoutRepositoriesShowsTheEmptyState()
    {
        var workspace = new StubWorkspace([], []);
        using var viewModel = new GitWorkspaceViewModel(workspace, null, null);
        await viewModel.RefreshAsync(showProgress: true);

        Assert.True(viewModel.IsEmpty);
        Assert.False(viewModel.HasNoMatches);
        Assert.False(viewModel.HasNoChanges);
        Assert.Null(viewModel.SelectedRepository);
    }

    [Fact]
    public async Task SetDiffModeIsIdempotentAndDoesNotFlipActiveMode()
    {
        var summary = GitWorkspaceService.ParseSummary("/tmp/repo", "# branch.head main\0# branch.ab +0 -0\0? new.txt\0");
        var workspace = new StubWorkspace([summary], ["/tmp/repo"]);
        using var viewModel = new GitWorkspaceViewModel(workspace, null, null);
        await viewModel.RefreshAsync(showProgress: true);

        Assert.True(viewModel.IsSplitDiff);
        viewModel.SetDiffModeCommand.Execute("split");
        Assert.True(viewModel.IsSplitDiff);
        viewModel.SetDiffModeCommand.Execute("unified");
        Assert.True(viewModel.IsUnifiedDiff);
        viewModel.SetDiffModeCommand.Execute("unified");
        Assert.True(viewModel.IsUnifiedDiff);
        viewModel.SetDiffModeCommand.Execute("split");
        Assert.True(viewModel.IsSplitDiff);
    }

    [Fact]
    public async Task PullFailureRaisesInlineSyncErrorBanner()
    {
        var summary = GitWorkspaceService.ParseSummary("/tmp/repo",
            "# branch.head main\0# branch.upstream origin/main\0# branch.ab +0 -1\0");
        var workspace = new StubWorkspace([summary], ["/tmp/repo"]) { PullError = "fatal: Not possible to fast-forward, aborting." };
        using var viewModel = new GitWorkspaceViewModel(workspace, null, null);
        await viewModel.RefreshAsync(showProgress: true);

        await viewModel.PullCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasSyncErrorBanner);
        Assert.Contains("fast-forward", viewModel.SyncErrorMessage, StringComparison.Ordinal);
        viewModel.DismissSyncErrorBannerCommand.Execute(null);
        Assert.False(viewModel.HasSyncErrorBanner);
    }

    private sealed class StubWorkspace(IReadOnlyList<GitRepositorySummary> summaries, IReadOnlyList<string> roots)
        : IGitWorkspaceService
    {
        private readonly List<GitRepositorySummary> _summaries = [.. summaries];
        private readonly List<string> _roots = [.. roots];

        public string? PullError { get; init; }

#pragma warning disable CS0067 // Kept for the interface; the tests never raise workspace changes.
        public event Action? Changed;
#pragma warning restore CS0067

        public IReadOnlyList<GitRepositorySummary> Repositories => _summaries;
        public IReadOnlyList<string> RepositoryRoots => _roots;
        public int DirtyRepositoryCount => _summaries.Count(summary => summary.HasChanges);
        public string? GitVersion => null;
        public DateTimeOffset? LastRefreshed => null;
        public bool IsRefreshing => false;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RefreshAllAsync(bool force, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<GitRepositorySummary?> RefreshAsync(string root, CancellationToken cancellationToken = default) =>
            Task.FromResult(_summaries.FirstOrDefault(summary => summary.Root == root));
        public Task<GitRepositorySummary?> GetRepositoryAsync(string root, CancellationToken cancellationToken = default) =>
            RefreshAsync(root, cancellationToken);
        public Task AddRepositoriesAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveRepositoryAsync(string root, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RelocateRepositoryAsync(string oldRoot, string newRoot, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetPinnedAsync(string root, bool pinned, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<GitRepositoryScanItem>> ScanAsync(string root, int maxDepth, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitRepositoryScanItem>>([]);
        public Task<IReadOnlyList<GitRepositoryScanItem>> DiscoverPinnedAsync(IEnumerable<string> folderPaths, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<GitRepositoryScanItem>>([]);
        public Task ApplyAsync(string root, IReadOnlyList<string> relativePaths, GitMutation mutation, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task CommitAsync(string root, string message, bool stageAll, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task PullAsync(string root, CancellationToken cancellationToken = default) =>
            PullError != null ? throw new IOException(PullError) : Task.CompletedTask;
        public Task PushAsync(string root, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GitPullAllResult> PullAllAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> GetDiffAsync(string root, string relativePath, bool staged, CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);
        public Task<GitHistoryPage> GetHistoryAsync(string root, string? relativePath, int skip, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string root, string commitId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public Task<string> GetCommitDiffAsync(string root, string commitId, string? relativePath, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
