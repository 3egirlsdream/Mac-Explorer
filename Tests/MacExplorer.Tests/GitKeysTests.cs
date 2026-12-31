using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AvaloniaKey = Avalonia.Input.Key;
using AvaloniaKeyEventArgs = Avalonia.Input.KeyEventArgs;
using AvaloniaKeyModifiers = Avalonia.Input.KeyModifiers;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class GitKeysTests
{
    private const string RepoRoot = "/virtual/repo";

    private static AwKeyModifiers PrimaryAwModifier
        => OperatingSystem.IsMacOS() ? AwKeyModifiers.Meta : AwKeyModifiers.Control;

    private static AvaloniaKeyModifiers PrimaryAvaloniaModifier
        => OperatingSystem.IsMacOS() ? AvaloniaKeyModifiers.Meta : AvaloniaKeyModifiers.Control;

    private static GitRepositorySummary CreateRepo(
        IReadOnlyList<GitPathState>? changes = null,
        bool hasRemote = true,
        int ahead = 1,
        int behind = 1,
        bool isMissing = false,
        bool isLocked = false,
        string? error = null)
        => new(
            Root: RepoRoot,
            Name: "repo",
            Branch: "main",
            Ahead: ahead,
            Behind: behind,
            Changes: changes ?? [new GitPathState("src/app.cs", ' ', 'M')],
            HasRemote: hasRemote,
            IsMissing: isMissing,
            IsLocked: isLocked,
            Error: error,
            LastUpdated: DateTimeOffset.UtcNow,
            IsPinned: false);

    private static async Task<(GitWorkspaceView View, FakeGitWorkspaceService Workspace, FakeShortcutService Shortcuts)> CreateMountedViewAsync(
        GitRepositorySummary? repo = null,
        bool registerShortcutService = true)
    {
        var workspace = new FakeGitWorkspaceService([repo ?? CreateRepo()]);
        var shortcuts = new FakeShortcutService();
        var services = new ServiceCollection();
        services.AddSingleton<IGitWorkspaceService>(workspace);
        if (registerShortcutService)
            services.AddSingleton<IShortcutService>(shortcuts);

        var view = new GitWorkspaceView(services.BuildServiceProvider(), RepoRoot);
        view.MountForTest();
        await view.LastActionTask;
        return (view, workspace, shortcuts);
    }

    [Fact]
    public async Task OnBind_NotifiesInstanceOnMount_AndNullOnUnmount()
    {
        var workspace = new FakeGitWorkspaceService([CreateRepo()]);
        var services = new ServiceCollection()
            .AddSingleton<IGitWorkspaceService>(workspace)
            .AddSingleton<IShortcutService>(new FakeShortcutService())
            .BuildServiceProvider();

        var bound = new List<GitWorkspaceView?>();
        var view = new GitWorkspaceView(services, RepoRoot)
        {
            OnBind = instance => bound.Add(instance)
        };

        view.MountForTest();
        await view.LastActionTask;
        view.UnmountForTest();

        Assert.Equal(2, bound.Count);
        Assert.Same(view, bound[0]);
        Assert.Null(bound[1]);
    }

    [Fact]
    public async Task HandleWindowKeyDown_NullEvent_ReturnsFalse()
    {
        var (view, _, _) = await CreateMountedViewAsync();
        Assert.False(view.HandleWindowKeyDown(null!));
        view.UnmountForTest();
    }

    [Fact]
    public async Task DefaultGitShortcuts_SwitchTabs_Pull_Push_Reload_Refresh()
    {
        var (view, workspace, _) = await CreateMountedViewAsync();
        var cmd = PrimaryAwModifier;

        Assert.Equal("changes", view.ActiveTab);

        // GitHistory (Cmd/Ctrl+2)
        Assert.True(view.HandleKeyDown("2", cmd));
        await view.LastActionTask;
        Assert.Equal("history", view.ActiveTab);
        Assert.Single(workspace.HistoryCalls);

        // GitChanges (Cmd/Ctrl+1)
        Assert.True(view.HandleKeyDown("1", cmd));
        Assert.Equal("changes", view.ActiveTab);

        // GitPull (Cmd/Ctrl+Shift+P)
        Assert.True(view.HandleKeyDown("p", cmd | AwKeyModifiers.Shift));
        await view.LastActionTask;
        Assert.Equal([RepoRoot], workspace.PullCalls);

        // GitPush (Cmd/Ctrl+Shift+U)
        Assert.True(view.HandleKeyDown("u", cmd | AwKeyModifiers.Shift));
        await view.LastActionTask;
        Assert.Equal([RepoRoot], workspace.PushCalls);

        // GitReload (Cmd/Ctrl+Shift+R) -> RefreshAllAsync(force: true)
        Assert.True(view.HandleKeyDown("r", cmd | AwKeyModifiers.Shift));
        await view.LastActionTask;
        Assert.Equal([true], workspace.RefreshAllCalls);

        // GitRefresh (Cmd/Ctrl+R) -> RefreshAsync(selectedRoot)
        Assert.True(view.HandleKeyDown("r", cmd));
        await view.LastActionTask;
        Assert.Contains(RepoRoot, workspace.RefreshCalls);

        view.UnmountForTest();
    }

    [Fact]
    public async Task GitStageShortcut_TogglesStageAndUnstage_AndSkipsOnHistoryTab()
    {
        var (view, workspace, _) = await CreateMountedViewAsync();
        await view.SelectChangeForTestAsync(RepoRoot, "src/app.cs", staged: false);

        // Space on Changes tab stages the unstaged selection.
        Assert.True(view.HandleKeyDown(" ", AwKeyModifiers.None));
        await view.LastActionTask;
        Assert.Single(workspace.ApplyCalls);
        Assert.Equal(GitMutation.Stage, workspace.ApplyCalls[0].Mutation);
        Assert.Equal(["src/app.cs"], workspace.ApplyCalls[0].Paths);

        // Space again unstages the now-staged selection.
        Assert.True(view.HandleKeyDown("Space", AwKeyModifiers.None));
        await view.LastActionTask;
        Assert.Equal(2, workspace.ApplyCalls.Count);
        Assert.Equal(GitMutation.Unstage, workspace.ApplyCalls[1].Mutation);
        Assert.Equal(["src/app.cs"], workspace.ApplyCalls[1].Paths);

        // Switch to History tab: Space must not stage or consume the key.
        Assert.True(view.HandleKeyDown("2", PrimaryAwModifier));
        await view.LastActionTask;
        Assert.False(view.HandleKeyDown("Space", AwKeyModifiers.None));
        Assert.Equal(2, workspace.ApplyCalls.Count);

        view.UnmountForTest();
    }

    [Fact]
    public async Task CommitInput_HandlesGitCommit_AndCommitAndPush_WithoutCommittingOnPlainEnter()
    {
        var (view, workspace, _) = await CreateMountedViewAsync();
        var cmd = PrimaryAwModifier;
        view.CommitMessage = "feat: add git shortcuts";

        // Plain Enter in commit box must NOT commit.
        Assert.False(view.HandleKeyDown("Enter", AwKeyModifiers.None, isTextInput: true, isCommitInput: true));
        Assert.Empty(workspace.CommitCalls);
        Assert.Equal("feat: add git shortcuts", view.CommitMessage);

        // Cmd/Ctrl+Enter outside commit box must NOT commit.
        Assert.False(view.HandleKeyDown("Enter", cmd, isTextInput: false, isCommitInput: false));
        Assert.False(view.HandleKeyDown("Enter", cmd, isTextInput: true, isCommitInput: false));
        Assert.Empty(workspace.CommitCalls);

        // Cmd/Ctrl+Enter inside commit box commits only (no push).
        Assert.True(view.HandleKeyDown("Enter", cmd, isTextInput: true, isCommitInput: true));
        await view.LastActionTask;
        Assert.Single(workspace.CommitCalls);
        Assert.Equal((RepoRoot, "feat: add git shortcuts", true), workspace.CommitCalls[0]);
        Assert.Empty(workspace.PushCalls);
        Assert.Equal("", view.CommitMessage);

        // Empty message: consumes shortcut but does NOT invoke CommitAsync.
        view.CommitMessage = "   ";
        Assert.True(view.HandleKeyDown("Enter", cmd, isTextInput: true, isCommitInput: true));
        await view.LastActionTask;
        Assert.Single(workspace.CommitCalls);

        // Cmd/Ctrl+Shift+Enter inside commit box commits AND pushes.
        view.CommitMessage = "feat: commit and push";
        Assert.True(view.HandleKeyDown("Enter", cmd | AwKeyModifiers.Shift, isTextInput: true, isCommitInput: true));
        await view.LastActionTask;
        Assert.Equal(2, workspace.CommitCalls.Count);
        Assert.Equal("feat: commit and push", workspace.CommitCalls[1].Message);
        Assert.Equal([RepoRoot], workspace.PushCalls);

        view.UnmountForTest();
    }

    [Fact]
    public async Task TextInputSafety_ProtectsSpaceTypingAndClipboardChords_WhileKeepingModifierGitActions()
    {
        var (view, workspace, shortcuts) = await CreateMountedViewAsync();
        await view.SelectChangeForTestAsync(RepoRoot, "src/app.cs", staged: false);

        // Space inside a text input (search or commit box) must NOT stage.
        Assert.False(view.HandleKeyDown(" ", AwKeyModifiers.None, isTextInput: true, isCommitInput: false));
        Assert.False(view.HandleKeyDown("Space", AwKeyModifiers.None, isTextInput: true, isCommitInput: true));
        Assert.Empty(workspace.ApplyCalls);

        // Standard clipboard/undo chords inside a text input must never be hijacked even if remapped.
        Assert.True(shortcuts.TrySet(ShortcutIds.GitRefresh, new ShortcutBinding(AvaloniaKey.C, PrimaryAvaloniaModifier), out _));
        Assert.False(view.HandleKeyDown("c", PrimaryAwModifier, isTextInput: true, isCommitInput: true));
        Assert.Empty(workspace.RefreshCalls);

        // Bare letter inside text input must never be hijacked even if remapped.
        Assert.True(shortcuts.TrySet(ShortcutIds.GitPull, new ShortcutBinding(AvaloniaKey.P, AvaloniaKeyModifiers.None), out _));
        Assert.False(view.HandleKeyDown("p", AwKeyModifiers.None, isTextInput: true, isCommitInput: false));
        Assert.Empty(workspace.PullCalls);

        // Non-editing modifier shortcut (Cmd/Ctrl+2) still switches to History from text input.
        Assert.True(view.HandleKeyDown("2", PrimaryAwModifier, isTextInput: true, isCommitInput: false));
        await view.LastActionTask;
        Assert.Equal("history", view.ActiveTab);

        view.UnmountForTest();
    }

    [Fact]
    public async Task ConflictProtection_BlocksStageOnConflictedFile_AndBlocksPullPushCommit()
    {
        var conflictState = new GitPathState("src/conflict.cs", 'U', 'U');
        var normalState = new GitPathState("src/ok.cs", ' ', 'M');
        Assert.True(conflictState.IsConflicted);
        Assert.False(normalState.IsConflicted);

        var repo = CreateRepo(changes: [conflictState, normalState], hasRemote: true, ahead: 2, behind: 1);
        var (view, workspace, _) = await CreateMountedViewAsync(repo);
        var cmd = PrimaryAwModifier;

        // Conflicted file cannot be staged via Space.
        await view.SelectChangeForTestAsync(RepoRoot, "src/conflict.cs", staged: false, status: "!");
        Assert.False(view.HandleKeyDown("Space", AwKeyModifiers.None));
        Assert.Empty(workspace.ApplyCalls);

        // Pull is blocked while repo has conflicts (shortcut consumed to avoid leaking to shell).
        Assert.True(view.HandleKeyDown("p", cmd | AwKeyModifiers.Shift));
        await view.LastActionTask;
        Assert.Empty(workspace.PullCalls);

        // Push is blocked while repo has conflicts.
        Assert.True(view.HandleKeyDown("u", cmd | AwKeyModifiers.Shift));
        await view.LastActionTask;
        Assert.Empty(workspace.PushCalls);

        // Commit and Commit+Push are both blocked while repo has conflicts.
        view.CommitMessage = "wip: should not commit during conflict";
        Assert.True(view.HandleKeyDown("Enter", cmd, isTextInput: true, isCommitInput: true));
        await view.LastActionTask;
        Assert.True(view.HandleKeyDown("Enter", cmd | AwKeyModifiers.Shift, isTextInput: true, isCommitInput: true));
        await view.LastActionTask;
        Assert.Empty(workspace.CommitCalls);
        Assert.Empty(workspace.PushCalls);

        // Non-conflicted file in the same repo can still be staged to resolve incrementally.
        await view.SelectChangeForTestAsync(RepoRoot, "src/ok.cs", staged: false);
        Assert.True(view.HandleKeyDown("Space", AwKeyModifiers.None));
        await view.LastActionTask;
        Assert.Single(workspace.ApplyCalls);
        Assert.Equal(["src/ok.cs"], workspace.ApplyCalls[0].Paths);
        Assert.Equal(GitMutation.Stage, workspace.ApplyCalls[0].Mutation);

        view.UnmountForTest();
    }

    [Fact]
    public async Task SyncGuards_RespectNoRemote_AndZeroAhead()
    {
        var noRemoteRepo = CreateRepo(hasRemote: false, ahead: 1, behind: 1);
        var (view1, ws1, _) = await CreateMountedViewAsync(noRemoteRepo);
        var cmd = PrimaryAwModifier;

        Assert.True(view1.HandleKeyDown("p", cmd | AwKeyModifiers.Shift));
        await view1.LastActionTask;
        Assert.True(view1.HandleKeyDown("u", cmd | AwKeyModifiers.Shift));
        await view1.LastActionTask;
        Assert.Empty(ws1.PullCalls);
        Assert.Empty(ws1.PushCalls);

        // Commit+Push without remote commits locally but does not call PushAsync.
        view1.CommitMessage = "local only";
        Assert.True(view1.HandleKeyDown("Enter", cmd | AwKeyModifiers.Shift, isTextInput: true, isCommitInput: true));
        await view1.LastActionTask;
        Assert.Single(ws1.CommitCalls);
        Assert.Empty(ws1.PushCalls);
        view1.UnmountForTest();

        // With remote but Ahead == 0, Push shortcut must not invoke PushAsync.
        var zeroAheadRepo = CreateRepo(hasRemote: true, ahead: 0, behind: 0);
        var (view2, ws2, _) = await CreateMountedViewAsync(zeroAheadRepo);
        Assert.True(view2.HandleKeyDown("u", cmd | AwKeyModifiers.Shift));
        await view2.LastActionTask;
        Assert.Empty(ws2.PushCalls);
        view2.UnmountForTest();
    }

    [Fact]
    public async Task ConfigurableShortcuts_HonorsRemaps_Clears_AndRecordingMode()
    {
        var (view, workspace, shortcuts) = await CreateMountedViewAsync();
        var cmd = PrimaryAwModifier;

        // Remap GitPull to Alt+L.
        Assert.True(shortcuts.TrySet(ShortcutIds.GitPull, new ShortcutBinding(AvaloniaKey.L, AvaloniaKeyModifiers.Alt), out _));
        Assert.False(view.HandleKeyDown("p", cmd | AwKeyModifiers.Shift));
        Assert.Empty(workspace.PullCalls);

        Assert.True(view.HandleKeyDown("l", AwKeyModifiers.Alt));
        await view.LastActionTask;
        Assert.Equal([RepoRoot], workspace.PullCalls);

        // Remap GitCommit to Cmd/Ctrl+M.
        Assert.True(shortcuts.TrySet(ShortcutIds.GitCommit, new ShortcutBinding(AvaloniaKey.M, PrimaryAvaloniaModifier), out _));
        view.CommitMessage = "custom commit chord";
        Assert.False(view.HandleKeyDown("Enter", cmd, isTextInput: true, isCommitInput: true));
        Assert.Empty(workspace.CommitCalls);

        Assert.True(view.HandleKeyDown("m", cmd, isTextInput: true, isCommitInput: true));
        await view.LastActionTask;
        Assert.Single(workspace.CommitCalls);

        // Clear GitRefresh: default Cmd/Ctrl+R no longer fires.
        Assert.True(shortcuts.TryClear(ShortcutIds.GitRefresh, out _));
        Assert.False(view.HandleKeyDown("r", cmd));
        Assert.Empty(workspace.RefreshCalls);

        // Recording mode suspends all Git shortcuts, including commit chords.
        await view.SelectChangeForTestAsync(RepoRoot, "src/app.cs", staged: false);
        view.CommitMessage = "do not commit while recording";
        using (shortcuts.BeginRecording((_, _) => { }))
        {
            Assert.False(view.HandleKeyDown("2", cmd));
            Assert.False(view.HandleKeyDown("l", AwKeyModifiers.Alt));
            Assert.False(view.HandleKeyDown("Space", AwKeyModifiers.None));
            Assert.False(view.HandleKeyDown("m", cmd, isTextInput: true, isCommitInput: true));
            Assert.False(view.HandleKeyDown("Enter", cmd | AwKeyModifiers.Shift, isTextInput: true, isCommitInput: true));
        }
        Assert.Equal("changes", view.ActiveTab);
        Assert.Single(workspace.PullCalls);
        Assert.Empty(workspace.ApplyCalls);
        Assert.Single(workspace.CommitCalls);

        view.UnmountForTest();
    }

    [Fact]
    public async Task WithoutShortcutService_FallsBackToDefaultGitBindings()
    {
        var (view, workspace, _) = await CreateMountedViewAsync(registerShortcutService: false);
        var cmd = PrimaryAwModifier;

        Assert.True(view.HandleKeyDown("2", cmd));
        await view.LastActionTask;
        Assert.Equal("history", view.ActiveTab);

        Assert.True(view.HandleKeyDown("1", cmd));
        Assert.Equal("changes", view.ActiveTab);

        Assert.True(view.HandleKeyDown("r", cmd));
        await view.LastActionTask;
        Assert.Contains(RepoRoot, workspace.RefreshCalls);

        view.UnmountForTest();
    }

    private sealed class FakeGitWorkspaceService : IGitWorkspaceService
    {
        private readonly List<GitRepositorySummary> _repos;

        public FakeGitWorkspaceService(IEnumerable<GitRepositorySummary> repos)
        {
            _repos = repos.ToList();
        }

        public event Action? Changed;

        public List<bool> RefreshAllCalls { get; } = [];
        public List<string> RefreshCalls { get; } = [];
        public List<string> PullCalls { get; } = [];
        public List<string> PushCalls { get; } = [];
        public List<(string Root, string[] Paths, GitMutation Mutation)> ApplyCalls { get; } = [];
        public List<(string Root, string Message, bool StageAll)> CommitCalls { get; } = [];
        public List<(string Root, string? RelativePath, int Skip)> HistoryCalls { get; } = [];

        public IReadOnlyList<GitRepositorySummary> Repositories => _repos;
        public IReadOnlyList<string> RepositoryRoots => _repos.Select(r => r.Root).ToArray();
        public int DirtyRepositoryCount => _repos.Count(r => r.HasChanges && !r.IsUnavailable);
        public string? GitVersion => "2.47.0-test";
        public DateTimeOffset? LastRefreshed => DateTimeOffset.UtcNow;
        public bool IsRefreshing => false;

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RefreshAllAsync(bool force, CancellationToken cancellationToken = default)
        {
            RefreshAllCalls.Add(force);
            return Task.CompletedTask;
        }

        public Task<GitRepositorySummary?> RefreshAsync(string root, CancellationToken cancellationToken = default)
        {
            RefreshCalls.Add(root);
            return Task.FromResult(_repos.FirstOrDefault(r => string.Equals(r.Root, root, StringComparison.Ordinal)));
        }

        public Task<GitRepositorySummary?> GetRepositoryAsync(string root, CancellationToken cancellationToken = default)
            => Task.FromResult(_repos.FirstOrDefault(r => string.Equals(r.Root, root, StringComparison.Ordinal)));

        public Task AddRepositoriesAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveRepositoryAsync(string root, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RelocateRepositoryAsync(string oldRoot, string newRoot, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task SetPinnedAsync(string root, bool pinned, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<GitRepositoryScanItem>> ScanAsync(string root, int maxDepth, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GitRepositoryScanItem>>([]);

        public Task<IReadOnlyList<GitRepositoryScanItem>> DiscoverPinnedAsync(IEnumerable<string> folderPaths, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GitRepositoryScanItem>>([]);

        public Task ApplyAsync(string root, IReadOnlyList<string> relativePaths, GitMutation mutation, CancellationToken cancellationToken = default)
        {
            ApplyCalls.Add((root, relativePaths.ToArray(), mutation));
            var idx = _repos.FindIndex(r => string.Equals(r.Root, root, StringComparison.Ordinal));
            if (idx >= 0)
            {
                var repo = _repos[idx];
                var updated = repo.Changes.Select(c =>
                {
                    if (!relativePaths.Contains(c.Path, StringComparer.Ordinal))
                        return c;
                    return mutation switch
                    {
                        GitMutation.Stage => new GitPathState(c.Path, 'M', ' ', c.OriginalPath),
                        GitMutation.Unstage => new GitPathState(c.Path, ' ', 'M', c.OriginalPath),
                        _ => c
                    };
                }).ToList();
                _repos[idx] = repo with { Changes = updated };
            }
            return Task.CompletedTask;
        }

        public Task CommitAsync(string root, string message, bool stageAll, CancellationToken cancellationToken = default)
        {
            CommitCalls.Add((root, message, stageAll));
            return Task.CompletedTask;
        }

        public Task PullAsync(string root, CancellationToken cancellationToken = default)
        {
            PullCalls.Add(root);
            return Task.CompletedTask;
        }

        public Task PushAsync(string root, CancellationToken cancellationToken = default)
        {
            PushCalls.Add(root);
            return Task.CompletedTask;
        }

        public Task<GitPullAllResult> PullAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new GitPullAllResult(0, 0, 0));

        public Task<string> GetDiffAsync(string root, string relativePath, bool staged, CancellationToken cancellationToken = default)
            => Task.FromResult("@@ -1 +1 @@\n-old\n+new\n");

        public Task<GitHistoryPage> GetHistoryAsync(string root, string? relativePath, int skip, CancellationToken cancellationToken = default)
        {
            HistoryCalls.Add((root, relativePath, skip));
            IReadOnlyList<GitCommit> commits =
            [
                new GitCommit("1234567890abcdef", "", "Tester", DateTimeOffset.UtcNow, "Initial commit", ["src/app.cs"])
            ];
            return Task.FromResult(new GitHistoryPage(commits, false));
        }

        public Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string root, string commitId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GitCommitFile>>([]);

        public Task<string> GetCommitDiffAsync(string root, string commitId, string? relativePath, CancellationToken cancellationToken = default)
            => Task.FromResult("");

        public void RaiseChanged() => Changed?.Invoke();
    }

    private sealed class FakeShortcutService : IShortcutService
    {
        private readonly Dictionary<string, ShortcutBinding[]> _overrides = new(StringComparer.Ordinal);
        private Action<AvaloniaKey, AvaloniaKeyModifiers>? _capture;

        public FakeShortcutService()
        {
            var cmd = PrimaryAvaloniaModifier;
            const AvaloniaKeyModifiers shift = AvaloniaKeyModifiers.Shift;
            Definitions =
            [
                new(ShortcutIds.GitChanges, "切换到变更", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.D1, cmd)]),
                new(ShortcutIds.GitHistory, "切换到历史", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.D2, cmd)]),
                new(ShortcutIds.GitPull, "拉取当前仓库", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.P, cmd | shift)]),
                new(ShortcutIds.GitPush, "推送当前仓库", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.U, cmd | shift)]),
                new(ShortcutIds.GitRefresh, "刷新仓库状态", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.R, cmd)]),
                new(ShortcutIds.GitReload, "重新加载仓库列表", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.R, cmd | shift)]),
                new(ShortcutIds.GitStage, "暂存／取消暂存", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.Space, AvaloniaKeyModifiers.None)]),
                new(ShortcutIds.GitCommit, "提交", "Git 工作台", ShortcutScope.Git, [new(AvaloniaKey.Enter, cmd)])
            ];
        }

        public event Action? Changed;
        public event Action? RecordingChanged;

        public IReadOnlyList<ShortcutDefinition> Definitions { get; }
        public bool HintsEnabled { get; set; } = true;
        public bool IsRecording => _capture != null;

        public IReadOnlyList<ShortcutBinding> GetBindings(string id)
            => _overrides.TryGetValue(id, out var custom)
                ? custom
                : Definitions.First(d => string.Equals(d.Id, id, StringComparison.Ordinal)).Defaults;

        public string GetDisplay(string id)
        {
            var bindings = GetBindings(id);
            return bindings.Count == 0 ? string.Empty : bindings[0].Display;
        }

        public bool Matches(string id, AvaloniaKeyEventArgs e)
            => !IsRecording && GetBindings(id).Any(b => b.Matches(e));

        public bool TrySet(string id, ShortcutBinding binding, out string? error)
            => TrySet(id, binding, out error, out _);

        public bool TrySet(string id, ShortcutBinding binding, out string? error, out ShortcutDefinition? conflict)
        {
            _overrides[id] = [binding];
            error = null;
            conflict = null;
            Changed?.Invoke();
            return true;
        }

        public bool TrySetReplacingConflict(string id, ShortcutBinding binding, out string? error)
            => TrySet(id, binding, out error);

        public bool TryClear(string id, out string? error)
        {
            _overrides[id] = [];
            error = null;
            Changed?.Invoke();
            return true;
        }

        public bool TryReset(string id, out string? error)
        {
            _overrides.Remove(id);
            error = null;
            Changed?.Invoke();
            return true;
        }

        public void ResetAll()
        {
            _overrides.Clear();
            Changed?.Invoke();
        }

        public IDisposable BeginRecording(Action<AvaloniaKey, AvaloniaKeyModifiers> capture)
        {
            _capture = capture;
            RecordingChanged?.Invoke();
            return new RecordingScope(this, capture);
        }

        public bool Capture(AvaloniaKey key, AvaloniaKeyModifiers modifiers)
        {
            if (_capture == null) return false;
            _capture(key, modifiers);
            return true;
        }

        private sealed class RecordingScope(FakeShortcutService owner, Action<AvaloniaKey, AvaloniaKeyModifiers> capture) : IDisposable
        {
            public void Dispose()
            {
                if (owner._capture != capture) return;
                owner._capture = null;
                owner.RecordingChanged?.Invoke();
            }
        }
    }
}
