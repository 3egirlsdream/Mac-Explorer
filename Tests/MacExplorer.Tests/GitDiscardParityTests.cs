using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class GitDiscardParityTests : IDisposable
{
    private const string RepoA = "/virtual/repo-a";
    private const string RepoB = "/virtual/repo-b";

    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private readonly string _tempDir;

    public GitDiscardParityTests()
    {
        AwModalHost.CloseAll();
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        _tempDir = Path.Combine(Path.GetTempPath(), $"macexplorer-git-discard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        AwModalHost.CloseAll();
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    // ── P0: Single-file discard confirmation (hover button + context menu) ──

    [Fact]
    public async Task HoverDiscardButton_RequiresDangerConfirmation_AndCancelLeavesRepoAndStagingUntouched()
    {
        var trackedBoth = new GitPathState("src/app.cs", 'M', 'M');
        var (view, workspace, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [trackedBoth]));

        var tree = BuildNode(view);
        var discardBtn = FindByTitle(tree, LocalizationText.Get("gitw.discard-file"));
        Assert.NotNull(discardBtn);
        Assert.NotNull(discardBtn!.OnClick);

        // Click hover discard button -> MUST open danger confirmation modal, NEVER apply immediately!
        discardBtn.OnClick!(new PointerEvent("click", false));
        Assert.True(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);

        var modalSnap = Inspect(BuildNode(new AwModalOverlay()));
        Assert.Contains(LocalizationText.Get("gitw.discard-title"), modalSnap.Texts);
        Assert.Contains(LocalizationText.Get("gitw.discard-confirm", "src/app.cs"), modalSnap.Texts);
        Assert.Contains(LocalizationText.Get("git.discard-accept"), modalSnap.Texts);
        Assert.Contains(LocalizationText.Get("gitw.cancel"), modalSnap.Texts);
        Assert.Contains("background:var(--danger)", modalSnap.JoinedStyles);

        // Click Cancel button -> closes modal, zero mutations, staging and unstaged untouched.
        var entry = Assert.Single(AwModalHost.Snapshot());
        var modalBody = entry.ContentFactory(() => { });
        var cancelBtn = FindClickableByText(modalBody, LocalizationText.Get("gitw.cancel"));
        Assert.NotNull(cancelBtn);
        cancelBtn!.OnClick!(new PointerEvent("click", false));

        await view.LastActionTask;
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);
        var stateAfterCancel = Assert.Single(workspace.Repositories[0].Changes);
        Assert.Equal('M', stateAfterCancel.Index);
        Assert.Equal('M', stateAfterCancel.WorkTree);

        // Trigger again and cancel via Escape / dismiss -> still zero mutations.
        discardBtn.OnClick!(new PointerEvent("click", false));
        Assert.True(AwModalHost.HasOpenModal);
        AwModalHost.DismissTop();
        await view.LastActionTask;
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);

        view.UnmountForTest();
    }

    [Fact]
    public async Task SingleDiscard_WhenConfirmed_ExecutesDiscardAndPreservesStagedChanges()
    {
        var trackedBoth = new GitPathState("src/app.cs", 'M', 'M');
        var (view, workspace, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [trackedBoth]));
        await view.SelectChangeForTestAsync(RepoA, "src/app.cs", staged: false);

        var discardTask = view.DiscardEntryForTestAsync(new GitChangeEntry(RepoA, trackedBoth, Staged: false));
        Assert.True(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);

        // Confirm via danger button click
        var entry = Assert.Single(AwModalHost.Snapshot());
        var modalBody = entry.ContentFactory(() => { });
        var confirmBtn = FindClickableByText(modalBody, LocalizationText.Get("git.discard-accept"));
        Assert.NotNull(confirmBtn);
        confirmBtn!.OnClick!(new PointerEvent("click", false));

        await discardTask;
        Assert.False(AwModalHost.HasOpenModal);

        var call = Assert.Single(workspace.ApplyCalls);
        Assert.Equal(RepoA, call.Root);
        Assert.Equal(["src/app.cs"], call.Paths);
        Assert.Equal(GitMutation.Discard, call.Mutation);

        // Fake discard clears WorkTree while preserving Index (staged content).
        var updated = Assert.Single(workspace.Repositories[0].Changes);
        Assert.Equal('M', updated.Index);
        Assert.Equal(' ', updated.WorkTree);

        view.UnmountForTest();
    }

    [Fact]
    public async Task ContextMenuDiscard_RequiresConfirmation_AndOmittedForStagedUntrackedAndConflicted()
    {
        var modified = new GitPathState("src/mod.cs", ' ', 'M');
        var stagedOnly = new GitPathState("src/staged.cs", 'M', ' ');
        var both = new GitPathState("src/both.cs", 'M', 'M');
        var untracked = new GitPathState("src/new.cs", '?', '?');
        var conflicted = new GitPathState("src/conflict.cs", 'U', 'U');
        var repo = CreateRepo(RepoA, [modified, stagedOnly, both, untracked, conflicted]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repo);

        var discardLabel = LocalizationText.Get("gitw.discard-file");

        // Unstaged tracked non-conflicted -> Discard menu item shown (danger) and gated by confirmation.
        var modMenu = view.BuildChangeContextMenuItems(repo, new GitChangeEntry(RepoA, modified, Staged: false));
        var discardItem = Assert.Single(modMenu, item => item.Label == discardLabel);
        Assert.True(discardItem.IsDanger);

        discardItem.OnClick();
        Assert.True(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);
        AwModalHost.DismissTop();
        await view.LastActionTask;
        Assert.Empty(workspace.ApplyCalls);

        // Staged list entries (even when same path also has unstaged changes) -> NO Discard menu item.
        var stagedMenu1 = view.BuildChangeContextMenuItems(repo, new GitChangeEntry(RepoA, stagedOnly, Staged: true));
        Assert.DoesNotContain(stagedMenu1, item => item.Label == discardLabel);
        var stagedMenu2 = view.BuildChangeContextMenuItems(repo, new GitChangeEntry(RepoA, both, Staged: true));
        Assert.DoesNotContain(stagedMenu2, item => item.Label == discardLabel);

        // Untracked -> NO Discard menu item.
        var untrackedMenu = view.BuildChangeContextMenuItems(repo, new GitChangeEntry(RepoA, untracked, Staged: false));
        Assert.DoesNotContain(untrackedMenu, item => item.Label == discardLabel);

        // Conflicted -> NO Discard menu item.
        var conflictedMenu = view.BuildChangeContextMenuItems(repo, new GitChangeEntry(RepoA, conflicted, Staged: false));
        Assert.DoesNotContain(conflictedMenu, item => item.Label == discardLabel);

        // Built UI tree renders hover discard button ONLY for discardable unstaged rows (modified + both = 2).
        var tree = BuildNode(view);
        var hoverDiscardButtons = FindAllByTitle(tree, discardLabel);
        Assert.Equal(2, hoverDiscardButtons.Count);

        view.UnmountForTest();
    }

    // ── P0: Batch discard confirmation + filtering ──

    [Fact]
    public async Task BatchDiscard_FiltersUntrackedConflictedAndStagedOnly_ConfirmsWithBatchCopy_AndExecutesOnlySafePaths()
    {
        var mod1 = new GitPathState("src/a.cs", ' ', 'M');
        var mod2 = new GitPathState("src/b.cs", ' ', 'D');
        var stagedOnly = new GitPathState("src/staged.cs", 'M', ' ');
        var untracked = new GitPathState("src/untracked.cs", '?', '?');
        var conflicted = new GitPathState("src/conflict.cs", 'U', 'U');
        var repo = CreateRepo(RepoA, [mod1, mod2, stagedOnly, untracked, conflicted]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repo);

        // Even calling ApplyMutationAsync(..., GitMutation.Discard) directly MUST show confirmation!
        string[] requested = ["src/a.cs", "src/b.cs", "src/a.cs", "src/staged.cs", "src/untracked.cs", "src/conflict.cs"];
        var batchCancelTask = view.ApplyMutationForTestAsync(requested, GitMutation.Discard);
        Assert.True(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);

        var modalSnap = Inspect(BuildNode(new AwModalOverlay()));
        Assert.Contains(LocalizationText.Get("git.discard-title"), modalSnap.Texts);
        Assert.Contains(LocalizationText.Get("git.discard-confirm", 2, "src/a.cs\nsrc/b.cs"), modalSnap.Texts);
        Assert.Contains(LocalizationText.Get("git.discard-accept"), modalSnap.Texts);
        Assert.Contains("background:var(--danger)", modalSnap.JoinedStyles);
        Assert.DoesNotContain("src/untracked.cs", modalSnap.JoinedText);
        Assert.DoesNotContain("src/conflict.cs", modalSnap.JoinedText);
        Assert.DoesNotContain("src/staged.cs", modalSnap.JoinedText);

        // Cancel batch -> nothing executed.
        AwModalHost.DismissTop();
        await batchCancelTask;
        Assert.Empty(workspace.ApplyCalls);

        // Confirm batch -> executes Discard ONLY on deduplicated safe tracked unstaged paths.
        var batchConfirmTask = view.DiscardPathsForTestAsync(requested);
        Assert.True(AwModalHost.HasOpenModal);
        var modalEntry = Assert.Single(AwModalHost.Snapshot());
        modalEntry.OnEnterConfirm!();
        await batchConfirmTask;

        var call = Assert.Single(workspace.ApplyCalls);
        Assert.Equal(RepoA, call.Root);
        Assert.Equal(["src/a.cs", "src/b.cs"], call.Paths);
        Assert.Equal(GitMutation.Discard, call.Mutation);

        view.UnmountForTest();
    }

    [Fact]
    public async Task UntrackedConflictedAndStagedOnly_AreForbiddenEvenWithoutUiButtons()
    {
        var untracked = new GitPathState("src/new.cs", '?', '?');
        var conflictUU = new GitPathState("src/uu.cs", 'U', 'U');
        var conflictAA = new GitPathState("src/aa.cs", 'A', 'A');
        var conflictDD = new GitPathState("src/dd.cs", 'D', 'D');
        var stagedOnly = new GitPathState("src/staged.cs", 'M', ' ');
        var both = new GitPathState("src/both.cs", 'M', 'M');
        var repo = CreateRepo(RepoA, [untracked, conflictUU, conflictAA, conflictDD, stagedOnly, both]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repo);

        await view.DiscardEntryForTestAsync(new GitChangeEntry(RepoA, untracked, Staged: false));
        await view.DiscardEntryForTestAsync(new GitChangeEntry(RepoA, conflictUU, Staged: false));
        await view.DiscardEntryForTestAsync(new GitChangeEntry(RepoA, conflictAA, Staged: false));
        await view.DiscardEntryForTestAsync(new GitChangeEntry(RepoA, conflictDD, Staged: false));
        await view.DiscardEntryForTestAsync(new GitChangeEntry(RepoA, stagedOnly, Staged: true));
        // Staged entry for a path that also has unstaged changes MUST NOT be discardable via staged entry!
        await view.DiscardEntryForTestAsync(new GitChangeEntry(RepoA, both, Staged: true));
        // Batch containing only disallowed/unknown paths -> no modal, no mutation.
        await view.ApplyMutationForTestAsync(
            ["src/new.cs", "src/uu.cs", "src/aa.cs", "src/dd.cs", "src/staged.cs", "src/missing.cs"],
            GitMutation.Discard);

        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);

        view.UnmountForTest();
    }

    // ── P0: Post-confirmation TOCTOU re-validation ──

    [Fact]
    public async Task PostConfirmRevalidation_AbortsIfRepositorySwitchedWhileModalOpen()
    {
        var repoA = CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]);
        var repoB = CreateRepo(RepoB, [new GitPathState("src/app.cs", ' ', 'M')]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repoA, repoB);
        Assert.Equal(RepoA, view.SelectedRoot);

        var discardTask = view.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.True(AwModalHost.HasOpenModal);

        // User switches to RepoB (which ALSO has src/app.cs modified!) before confirming.
        view.SelectRepoForTest(RepoB);
        Assert.Equal(RepoB, view.SelectedRoot);

        // Confirm modal -> MUST abort, touching neither RepoA nor RepoB!
        var modalEntry = Assert.Single(AwModalHost.Snapshot());
        modalEntry.OnEnterConfirm!();
        await discardTask;

        Assert.Empty(workspace.ApplyCalls);
        view.UnmountForTest();
    }

    [Theory]
    [InlineData('U', 'U')] // became conflicted
    [InlineData('?', '?')] // became untracked
    [InlineData('M', ' ')] // became staged-only (no unstaged diff left)
    public async Task PostConfirmRevalidation_AbortsIfFileBecomesNonDiscardableWhileModalOpen(char newIndex, char newWorkTree)
    {
        var initial = new GitPathState("src/app.cs", ' ', 'M');
        var (view, workspace, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [initial]));

        var discardTask = view.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.True(AwModalHost.HasOpenModal);

        // External change mutates file state while confirmation modal is open.
        workspace.ReplaceRepo(CreateRepo(RepoA, [new GitPathState("src/app.cs", newIndex, newWorkTree)]));

        var modalEntry = Assert.Single(AwModalHost.Snapshot());
        modalEntry.OnEnterConfirm!();
        await discardTask;

        Assert.Empty(workspace.ApplyCalls);
        view.UnmountForTest();
    }

    [Fact]
    public async Task PostConfirmRevalidation_AbortsIfFileCleanedOrRepoRemovedOrUnavailableWhileModalOpen()
    {
        // Case 1: file became clean (disappeared from Changes)
        var (view1, ws1, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]));
        var task1 = view1.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.True(AwModalHost.HasOpenModal);
        ws1.ReplaceRepo(CreateRepo(RepoA, []));
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await task1;
        Assert.Empty(ws1.ApplyCalls);
        view1.UnmountForTest();

        // Case 2: repo became missing/unavailable
        var (view2, ws2, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]));
        var task2 = view2.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.True(AwModalHost.HasOpenModal);
        ws2.ReplaceRepo(CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')], isMissing: true));
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await task2;
        Assert.Empty(ws2.ApplyCalls);
        view2.UnmountForTest();

        // Case 3: repo removed from workspace
        var (view3, ws3, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]));
        var task3 = view3.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.True(AwModalHost.HasOpenModal);
        await ws3.RemoveRepositoryAsync(RepoA);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await task3;
        Assert.Empty(ws3.ApplyCalls);
        view3.UnmountForTest();
    }

    [Fact]
    public async Task PostConfirmRevalidation_BatchExcludesPathsThatBecameConflictedWhileModalOpen()
    {
        var repo = CreateRepo(RepoA, [
            new GitPathState("src/a.cs", ' ', 'M'),
            new GitPathState("src/b.cs", ' ', 'M')
        ]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repo);

        var batchTask = view.DiscardPathsForTestAsync(["src/a.cs", "src/b.cs"]);
        Assert.True(AwModalHost.HasOpenModal);

        // While modal is open, src/b.cs becomes conflicted; src/a.cs stays modified.
        workspace.ReplaceRepo(CreateRepo(RepoA, [
            new GitPathState("src/a.cs", ' ', 'M'),
            new GitPathState("src/b.cs", 'U', 'U')
        ]));

        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await batchTask;

        var call = Assert.Single(workspace.ApplyCalls);
        Assert.Equal(RepoA, call.Root);
        Assert.Equal(["src/a.cs"], call.Paths);
        Assert.Equal(GitMutation.Discard, call.Mutation);

        view.UnmountForTest();
    }

    [Fact]
    public async Task ConcurrentDiscardTrigger_DoesNotStackDuplicateModals()
    {
        var (view, workspace, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]));

        var first = view.DiscardPathsForTestAsync(["src/app.cs"]);
        var second = view.DiscardPathsForTestAsync(["src/app.cs"]);

        Assert.True(second.IsCompleted);
        Assert.Single(AwModalHost.Snapshot());

        AwModalHost.DismissTop();
        await first;
        Assert.Empty(workspace.ApplyCalls);

        view.UnmountForTest();
    }

    // ── P0 Race Hardening: End-to-end busy/confirmation guard + owner/mount lifecycle ──

    [Fact]
    public async Task DiscardPipelineGuard_BlocksSecondDiscardAndNormalMutationsAcrossConfirmAndBlockedRefresh()
    {
        var repo = CreateRepo(RepoA, [
            new GitPathState("src/app.cs", ' ', 'M'),
            new GitPathState("src/other.cs", ' ', 'M')
        ]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repo);

        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.RefreshOverride = (_, _) =>
        {
            refreshStarted.TrySetResult();
            return refreshGate.Task;
        };

        var refreshCountBefore = workspace.RefreshCalls.Count;
        var firstDiscard = view.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.True(AwModalHost.HasOpenModal);
        Assert.True(view.IsBusyForTest);
        Assert.True(view.IsDiscardConfirmationPendingForTest);

        // While confirmation modal is open, neither a second discard nor a normal mutation may run.
        var blockedSecondDuringModal = view.DiscardPathsForTestAsync(["src/other.cs"]);
        var blockedStageDuringModal = view.ApplyMutationForTestAsync(["src/other.cs"], GitMutation.Stage);
        Assert.True(blockedSecondDuringModal.IsCompleted);
        Assert.True(blockedStageDuringModal.IsCompleted);
        Assert.Single(AwModalHost.Snapshot());
        Assert.Empty(workspace.ApplyCalls);

        // Confirm first modal -> enters blocked RefreshAsync.
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(AwModalHost.HasOpenModal);
        Assert.True(view.IsBusyForTest);
        Assert.True(view.IsDiscardConfirmationPendingForTest);
        Assert.Equal(refreshCountBefore + 1, workspace.RefreshCalls.Count);
        Assert.Empty(workspace.ApplyCalls);

        // While RefreshAsync is awaited, second discard AND normal Stage mutation MUST still be rejected!
        var blockedSecondDuringRefresh = view.DiscardPathsForTestAsync(["src/app.cs"]);
        var blockedStageDuringRefresh = view.ApplyMutationForTestAsync(["src/other.cs"], GitMutation.Stage);
        Assert.True(blockedSecondDuringRefresh.IsCompleted);
        Assert.True(blockedStageDuringRefresh.IsCompleted);
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Equal(refreshCountBefore + 1, workspace.RefreshCalls.Count);
        Assert.Empty(workspace.ApplyCalls);

        // Release RefreshAsync -> executes exactly one Discard mutation, then releases guard.
        refreshGate.TrySetResult(repo);
        await firstDiscard.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(view.IsBusyForTest);
        Assert.False(view.IsDiscardConfirmationPendingForTest);
        var discardCall = Assert.Single(workspace.ApplyCalls);
        Assert.Equal(RepoA, discardCall.Root);
        Assert.Equal(["src/app.cs"], discardCall.Paths);
        Assert.Equal(GitMutation.Discard, discardCall.Mutation);

        // After pipeline finishes, subsequent normal mutation succeeds.
        workspace.RefreshOverride = null;
        await view.ApplyMutationForTestAsync(["src/other.cs"], GitMutation.Stage);
        Assert.Equal(2, workspace.ApplyCalls.Count);
        Assert.Equal(GitMutation.Stage, workspace.ApplyCalls[1].Mutation);

        view.UnmountForTest();
    }

    [Fact]
    public async Task DiscardPipelineGuard_BlocksConcurrentOpsDuringBlockedApply_AndCancelLeavesZeroMutations()
    {
        var repo = CreateRepo(RepoA, [
            new GitPathState("src/app.cs", ' ', 'M'),
            new GitPathState("src/other.cs", ' ', 'M')
        ]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repo);

        // 1. Cancel path: blocks concurrent ops while open, releases cleanly with zero mutations.
        var cancelledTask = view.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.True(AwModalHost.HasOpenModal);
        Assert.True(view.IsBusyForTest);
        var stageWhileConfirming = view.ApplyMutationForTestAsync(["src/other.cs"], GitMutation.Stage);
        Assert.True(stageWhileConfirming.IsCompleted);
        Assert.Empty(workspace.ApplyCalls);

        AwModalHost.DismissTop();
        await cancelledTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(AwModalHost.HasOpenModal);
        Assert.False(view.IsBusyForTest);
        Assert.False(view.IsDiscardConfirmationPendingForTest);
        Assert.Empty(workspace.ApplyCalls);

        // 2. Blocked ApplyAsync path: second discard & Stage remain blocked until Apply completes.
        var applyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var applyGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.ApplyOverride = (_, _, _, _) =>
        {
            applyStarted.TrySetResult();
            return applyGate.Task;
        };

        var confirmedTask = view.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await applyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(view.IsBusyForTest);
        var secondDiscardDuringApply = view.DiscardPathsForTestAsync(["src/other.cs"]);
        var stageDuringApply = view.ApplyMutationForTestAsync(["src/other.cs"], GitMutation.Stage);
        Assert.True(secondDiscardDuringApply.IsCompleted);
        Assert.True(stageDuringApply.IsCompleted);
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Single(workspace.ApplyCalls);

        applyGate.TrySetResult();
        await confirmedTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(view.IsBusyForTest);
        Assert.False(view.IsDiscardConfirmationPendingForTest);
        var call = Assert.Single(workspace.ApplyCalls);
        Assert.Equal(GitMutation.Discard, call.Mutation);
        Assert.Equal(["src/app.cs"], call.Paths);

        view.UnmountForTest();
    }

    [Fact]
    public async Task CrossWindowUnmount_ClosesOnlyOwnedModal_RejectsStaleCallbacks_AndKeepsOtherWindowModalAlive()
    {
        var (viewA, wsA, _, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [new GitPathState("src/a.cs", ' ', 'M')]));
        var (viewB, wsB, _, _) = await CreateMountedViewAsync(CreateRepo(RepoB, [new GitPathState("src/b.cs", ' ', 'M')]));

        var refreshCountABefore = wsA.RefreshCalls.Count;
        var discardA = viewA.DiscardPathsForTestAsync(["src/a.cs"]);
        var modalA = Assert.Single(AwModalHost.Snapshot());
        var modalABody = modalA.ContentFactory(() => { });
        var staleConfirmBtnA = FindClickableByText(modalABody, LocalizationText.Get("git.discard-accept"));
        Assert.NotNull(staleConfirmBtnA);

        // Second window opens its own discard modal on the shared AwModalHost stack.
        var discardB = viewB.DiscardPathsForTestAsync(["src/b.cs"]);
        Assert.Equal(2, AwModalHost.Snapshot().Count);

        // Close/unmount Window A -> MUST remove only Window A's modal and cancel discardA.
        viewA.UnmountForTest();
        await discardA.WaitAsync(TimeSpan.FromSeconds(5));

        var remainingModal = Assert.Single(AwModalHost.Snapshot());
        Assert.False(ReferenceEquals(modalA, remainingModal));
        var remainingSnap = Inspect(remainingModal.ContentFactory(() => { }));
        Assert.Contains("src/b.cs", remainingSnap.JoinedText);
        Assert.DoesNotContain("src/a.cs", remainingSnap.JoinedText);
        Assert.Equal(refreshCountABefore, wsA.RefreshCalls.Count);
        Assert.Empty(wsA.ApplyCalls);

        // Even if stale callbacks captured from Window A's modal fire later, they MUST be rejected.
        modalA.OnEnterConfirm!();
        staleConfirmBtnA!.OnClick!(new PointerEvent("click", false));
        Assert.Empty(wsA.ApplyCalls);
        Assert.Single(AwModalHost.Snapshot());

        // Window B's modal remains functional and executes only on RepoB.
        remainingModal.OnEnterConfirm!();
        await discardB.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(wsA.ApplyCalls);
        var callB = Assert.Single(wsB.ApplyCalls);
        Assert.Equal(RepoB, callB.Root);
        Assert.Equal(["src/b.cs"], callB.Paths);
        Assert.Equal(GitMutation.Discard, callB.Mutation);

        viewB.UnmountForTest();
    }

    [Fact]
    public async Task UnmountOrRemountDuringBlockedRefresh_AbortsStaleDiscardEvenWhenRefreshIgnoresCancellation()
    {
        // Case 1: Unmount while RefreshAsync is blocked (and intentionally ignores CancellationToken).
        var repo = CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]);
        var (view1, ws1, _, _) = await CreateMountedViewAsync(repo);

        var refreshStarted1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate1 = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observedCt1 = default;
        ws1.RefreshOverride = (_, ct) =>
        {
            observedCt1 = ct;
            refreshStarted1.TrySetResult();
            return refreshGate1.Task;
        };

        var discard1 = view1.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await refreshStarted1.Task.WaitAsync(TimeSpan.FromSeconds(5));

        view1.UnmountForTest();
        Assert.True(observedCt1.IsCancellationRequested);

        refreshGate1.TrySetResult(repo);
        await discard1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(ws1.ApplyCalls);

        // Case 2: Unmount + Remount (new mount generation) before blocked RefreshAsync finishes.
        var (view2, ws2, _, _) = await CreateMountedViewAsync(repo);
        var genBefore = view2.MountGenerationForTest;

        var refreshStarted2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate2 = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ws2.RefreshOverride = (_, _) =>
        {
            refreshStarted2.TrySetResult();
            return refreshGate2.Task;
        };

        var discard2 = view2.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await refreshStarted2.Task.WaitAsync(TimeSpan.FromSeconds(5));

        view2.UnmountForTest();
        view2.MountForTest();
        Assert.NotEqual(genBefore, view2.MountGenerationForTest);

        refreshGate2.TrySetResult(repo);
        await discard2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(ws2.ApplyCalls);

        view2.UnmountForTest();
    }

    [Fact]
    public async Task DeactivateView_ClosesModalRejectsStaleCallback_AndAbortsBlockedRefreshEvenAfterReactivation()
    {
        var repo = CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]);
        var (view, workspace, _, _) = await CreateMountedViewAsync(repo);

        // Part A: Deactivate while modal is open -> closes modal, rejects stale confirm even after reactivation.
        var discard1 = view.DiscardPathsForTestAsync(["src/app.cs"]);
        var modal1 = Assert.Single(AwModalHost.Snapshot());
        view.SetActiveForTest(false);
        await discard1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(AwModalHost.HasOpenModal);
        Assert.Empty(workspace.ApplyCalls);

        view.SetActiveForTest(true);
        modal1.OnEnterConfirm!();
        Assert.Empty(workspace.ApplyCalls);

        // Part B: Deactivate + Reactivate (ABA) while RefreshAsync is blocked -> MUST still abort!
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshGate = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.RefreshOverride = (_, _) =>
        {
            refreshStarted.TrySetResult();
            return refreshGate.Task;
        };

        var discard2 = view.DiscardPathsForTestAsync(["src/app.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        view.SetActiveForTest(false);
        view.SetActiveForTest(true);

        refreshGate.TrySetResult(repo);
        await discard2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(workspace.ApplyCalls);

        view.UnmountForTest();
    }

    [Fact]
    public async Task PostRefreshRevalidation_AbortsOnRepoSwitchAbaTabSwitch_AndFiltersChangedFreshPaths()
    {
        var repoA = CreateRepo(RepoA, [
            new GitPathState("src/a.cs", ' ', 'M'),
            new GitPathState("src/b.cs", ' ', 'M')
        ]);
        var repoB = CreateRepo(RepoB, [new GitPathState("src/a.cs", ' ', 'M')]);

        // Case 1: Repository switched RepoA -> RepoB during blocked RefreshAsync.
        var (view1, ws1, _, _) = await CreateMountedViewAsync(repoA, repoB);
        var started1 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate1 = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ws1.RefreshOverride = (_, _) => { started1.TrySetResult(); return gate1.Task; };

        var task1 = view1.DiscardPathsForTestAsync(["src/a.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await started1.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view1.SelectRepoForTest(RepoB);
        gate1.TrySetResult(repoA);
        await task1.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(ws1.ApplyCalls);
        view1.UnmountForTest();

        // Case 2: Repository switched RepoA -> RepoB -> RepoA (ABA) during blocked RefreshAsync.
        var (view2, ws2, _, _) = await CreateMountedViewAsync(repoA, repoB);
        var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate2 = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ws2.RefreshOverride = (_, _) => { started2.TrySetResult(); return gate2.Task; };

        var task2 = view2.DiscardPathsForTestAsync(["src/a.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await started2.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view2.SelectRepoForTest(RepoB);
        view2.SelectRepoForTest(RepoA);
        gate2.TrySetResult(repoA);
        await task2.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(ws2.ApplyCalls);
        view2.UnmountForTest();

        // Case 3: Switched from Changes tab to History tab during blocked RefreshAsync.
        var (view3, ws3, _, _) = await CreateMountedViewAsync(repoA);
        var started3 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate3 = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ws3.RefreshOverride = (_, _) => { started3.TrySetResult(); return gate3.Task; };

        var task3 = view3.DiscardPathsForTestAsync(["src/a.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await started3.Task.WaitAsync(TimeSpan.FromSeconds(5));
        view3.SwitchToHistoryTabForTest();
        gate3.TrySetResult(repoA);
        await task3.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(ws3.ApplyCalls);
        view3.UnmountForTest();

        // Case 4: Fresh repo returned from blocked RefreshAsync marks src/b.cs conflicted -> only src/a.cs discarded.
        var (view4, ws4, _, _) = await CreateMountedViewAsync(repoA);
        var started4 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate4 = new TaskCompletionSource<GitRepositorySummary?>(TaskCreationOptions.RunContinuationsAsynchronously);
        ws4.RefreshOverride = (_, _) => { started4.TrySetResult(); return gate4.Task; };

        var task4 = view4.DiscardPathsForTestAsync(["src/a.cs", "src/b.cs"]);
        Assert.Single(AwModalHost.Snapshot()).OnEnterConfirm!();
        await started4.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var freshRepo = CreateRepo(RepoA, [
            new GitPathState("src/a.cs", ' ', 'M'),
            new GitPathState("src/b.cs", 'U', 'U')
        ]);
        gate4.TrySetResult(freshRepo);
        await task4.WaitAsync(TimeSpan.FromSeconds(5));

        var call4 = Assert.Single(ws4.ApplyCalls);
        Assert.Equal(RepoA, call4.Root);
        Assert.Equal(["src/a.cs"], call4.Paths);
        Assert.Equal(GitMutation.Discard, call4.Mutation);
        view4.UnmountForTest();
    }

    // ── Secondary Parity: Repository context menu (Pin/Unpin, Remove, Relocate, Sandbox Authorize) ──

    [Fact]
    public async Task RepositoryContextMenu_VisibilityAndActions_PinRemoveRelocateAuthorize()
    {
        var normalRepo = CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')], isPinned: false, ahead: 0, behind: 1, hasRemote: true);
        var missingRepo = CreateRepo("/virtual/missing-repo", [], isMissing: true, hasRemote: false);
        var lockedRepo = CreateRepo("/virtual/locked-repo", [], isLocked: true, hasRemote: false);
        var (view, workspace, _, launcher) = await CreateMountedViewAsync(normalRepo, missingRepo, lockedRepo);

        var openedDirs = new List<string>();
        view.OpenDirectory = dir => { openedDirs.Add(dir); return Task.CompletedTask; };
        var rememberedAccess = new List<string>();
        view.RememberDirectoryAccessOverrideForTest = path => rememberedAccess.Add(path);

        // 1. Normal repo menu: Pull enabled, Push disabled (ahead==0), Relocate & Authorize hidden, Pin label is gitw.pin.
        var normalMenu = view.BuildRepositoryContextMenuItems(normalRepo);
        Assert.False(Assert.Single(normalMenu, m => m.Label == LocalizationText.Get("gitw.pull")).IsDisabled);
        Assert.True(Assert.Single(normalMenu, m => m.Label == LocalizationText.Get("gitw.push")).IsDisabled);
        Assert.DoesNotContain(normalMenu, m => m.Label == LocalizationText.Get("gitw.relocate"));
        Assert.DoesNotContain(normalMenu, m => m.Label == LocalizationText.Get("gitw.authorize"));
        var pinItem = Assert.Single(normalMenu, m => m.Label == LocalizationText.Get("gitw.pin"));
        pinItem.OnClick();
        await view.LastActionTask;
        Assert.Equal([(RepoA, true)], workspace.SetPinnedCalls);

        // Open folder & terminal from repo menu
        Assert.Single(normalMenu, m => m.Label == LocalizationText.Get("gitw.open-folder")).OnClick();
        await view.LastActionTask;
        Assert.Equal([RepoA], openedDirs);

        Assert.Single(normalMenu, m => m.Label == LocalizationText.Get("gitw.terminal")).OnClick();
        await view.LastActionTask;
        Assert.Equal([RepoA], launcher.TerminalPaths);

        // After pinning, menu shows Unpin and toggles back to false.
        var pinnedSummary = workspace.Repositories.First(r => r.Root == RepoA);
        Assert.True(pinnedSummary.IsPinned);
        var pinnedMenu = view.BuildRepositoryContextMenuItems(pinnedSummary);
        Assert.Single(pinnedMenu, m => m.Label == LocalizationText.Get("gitw.unpin")).OnClick();
        await view.LastActionTask;
        Assert.Equal((RepoA, false), workspace.SetPinnedCalls[^1]);

        // 2. Missing repo menu: Relocate visible, Authorize hidden, Pull/Push disabled.
        var missingMenu = view.BuildRepositoryContextMenuItems(missingRepo);
        Assert.True(Assert.Single(missingMenu, m => m.Label == LocalizationText.Get("gitw.pull")).IsDisabled);
        Assert.DoesNotContain(missingMenu, m => m.Label == LocalizationText.Get("gitw.authorize"));
        var relocateItem = Assert.Single(missingMenu, m => m.Label == LocalizationText.Get("gitw.relocate"));

        // Cancelled folder picker does NOT call RelocateRepositoryAsync.
        view.FolderPickerOverrideForTest = (_, _) => Task.FromResult<string?>(null);
        relocateItem.OnClick();
        await view.LastActionTask;
        Assert.Empty(workspace.RelocateCalls);

        // Selected new path remembers access and relocates.
        view.FolderPickerOverrideForTest = (_, _) => Task.FromResult<string?>("/virtual/relocated-repo");
        relocateItem.OnClick();
        await view.LastActionTask;
        Assert.Contains("/virtual/relocated-repo", rememberedAccess);
        Assert.Equal([("/virtual/missing-repo", "/virtual/relocated-repo")], workspace.RelocateCalls);
        Assert.Equal(LocalizationText.Get("gitw.repository-relocated"), view.LastToastMessageForTest);

        // 3. Sandbox locked repo menu: Authorize visible, Relocate hidden.
        var lockedMenu = view.BuildRepositoryContextMenuItems(lockedRepo);
        Assert.DoesNotContain(lockedMenu, m => m.Label == LocalizationText.Get("gitw.relocate"));
        var authorizeItem = Assert.Single(lockedMenu, m => m.Label == LocalizationText.Get("gitw.authorize"));

        var refreshCountBefore = workspace.RefreshCalls.Count;
        view.FolderPickerOverrideForTest = (_, _) => Task.FromResult<string?>("/virtual/locked-repo");
        authorizeItem.OnClick();
        await view.LastActionTask;
        Assert.Contains("/virtual/locked-repo", rememberedAccess);
        Assert.Equal(refreshCountBefore + 1, workspace.RefreshCalls.Count);
        Assert.Equal("/virtual/locked-repo", workspace.RefreshCalls[^1]);

        // 4. Remove repository removes from workspace and updates selection.
        view.SelectRepoForTest(RepoA);
        Assert.Single(normalMenu, m => m.Label == LocalizationText.Get("gitw.remove")).OnClick();
        await view.LastActionTask;
        Assert.Equal([RepoA], workspace.RemoveCalls);
        Assert.NotEqual(RepoA, view.SelectedRoot);

        view.UnmountForTest();
    }

    // ── Secondary Parity: File history, Reveal in Files, Copy Relative Path ──

    [Fact]
    public async Task FileActions_FileHistory_RevealWithFallback_AndCopyRelativePath()
    {
        var realRepoRoot = Path.Combine(_tempDir, "virtual-reveal-repo");
        var subDir = Path.Combine(realRepoRoot, "src");
        Directory.CreateDirectory(subDir);
        File.WriteAllText(Path.Combine(subDir, "app.cs"), "// test");

        var existingChange = new GitPathState("src/app.cs", ' ', 'M');
        var deletedSubdirChange = new GitPathState("gone/removed.cs", ' ', 'D');
        var repo = CreateRepo(realRepoRoot, [existingChange, deletedSubdirChange]);
        var (view, workspace, clipboard, _) = await CreateMountedViewAsync(repo);

        var openedDirs = new List<string>();
        view.OpenDirectory = dir => { openedDirs.Add(dir); return Task.CompletedTask; };

        await view.SelectChangeForTestAsync(realRepoRoot, "src/app.cs", staged: false);

        // Copy relative path
        await view.CopyRelativePathAsync();
        Assert.Equal(["src/app.cs"], clipboard.CopiedTexts);
        Assert.Equal(LocalizationText.Get("gitw.path-copied"), view.LastToastMessageForTest);

        // Reveal existing file opens its parent folder
        await view.RevealFileAsync("src/app.cs");
        Assert.Equal([subDir], openedDirs);

        // Reveal file whose parent folder does not exist falls back to repository root
        await view.RevealFileAsync("gone/removed.cs");
        Assert.Equal([subDir, realRepoRoot], openedDirs);

        // File history switches to History tab and scopes GetHistoryAsync to that file
        await view.ShowFileHistoryAsync("src/app.cs");
        Assert.Equal("history", view.ActiveTab);
        Assert.Equal("src/app.cs", view.FileHistoryPath);
        Assert.Contains((realRepoRoot, "src/app.cs", 0), workspace.HistoryCalls);

        // Scope chip is rendered in History tab
        var historySnap = Inspect(BuildNode(view));
        Assert.Contains(LocalizationText.Get("gitw.history-file-scope", "app.cs"), historySnap.Texts);

        // Clear file history restores whole-repo scope
        await view.ClearFileHistoryAsync();
        Assert.Null(view.FileHistoryPath);
        Assert.Equal((realRepoRoot, (string?)null, 0), workspace.HistoryCalls[^1]);

        view.UnmountForTest();
    }

    // ── Secondary Parity: Copy Full Commit Hash ──

    [Fact]
    public async Task CopyCommitHash_CopiesFullHashFromCommitBannerAndContextMenu()
    {
        const string fullHash = "0123456789abcdef0123456789abcdef01234567";
        var commit = new GitCommit(fullHash, "", "Alice", DateTimeOffset.UtcNow, "feat: parity test", ["src/app.cs"]);
        var (view, workspace, clipboard, _) = await CreateMountedViewAsync(CreateRepo(RepoA, [new GitPathState("src/app.cs", ' ', 'M')]));
        workspace.SetHistory([commit]);

        await view.SelectCommitForTestAsync(RepoA, commit);
        Assert.Equal(fullHash, view.SelectedCommitFullId);

        // Commit banner renders with short hash label and copy-hash tooltip; clicking copies FULL 40-char hash!
        var tree = BuildNode(view);
        var copyBtn = FindByTitle(tree, LocalizationText.Get("gitw.copy-hash"));
        Assert.NotNull(copyBtn);
        Assert.NotNull(copyBtn!.OnClick);
        copyBtn.OnClick!(new PointerEvent("click", false));
        await view.LastActionTask;

        Assert.Equal([fullHash], clipboard.CopiedTexts);
        Assert.Equal(LocalizationText.Get("gitw.hash-copied", commit.ShortId), view.LastToastMessageForTest);

        // Context menu on commit row also copies FULL hash.
        var commitMenu = view.BuildCommitContextMenuItems(commit);
        Assert.Single(commitMenu, m => m.Label == LocalizationText.Get("gitw.copy-hash")).OnClick();
        await view.LastActionTask;
        Assert.Equal([fullHash, fullHash], clipboard.CopiedTexts);

        view.UnmountForTest();
    }

    // ── Helpers & Fakes (100% virtual, zero real git commands) ──

    private static GitRepositorySummary CreateRepo(
        string root,
        IReadOnlyList<GitPathState> changes,
        bool hasRemote = true,
        int ahead = 1,
        int behind = 0,
        bool isMissing = false,
        bool isLocked = false,
        string? error = null,
        bool isPinned = false)
        => new(
            Root: root,
            Name: GitRepositorySummary.RepositoryName(root),
            Branch: "main",
            Ahead: ahead,
            Behind: behind,
            Changes: changes,
            HasRemote: hasRemote,
            IsMissing: isMissing,
            IsLocked: isLocked,
            Error: error,
            LastUpdated: DateTimeOffset.UtcNow,
            IsPinned: isPinned);

    private static async Task<(GitWorkspaceView View, FakeGitWorkspaceService Workspace, FakeClipboardService Clipboard, FakeLauncherService Launcher)>
        CreateMountedViewAsync(params GitRepositorySummary[] repos)
    {
        var workspace = new FakeGitWorkspaceService(repos);
        var clipboard = new FakeClipboardService();
        var launcher = new FakeLauncherService();
        var services = new ServiceCollection()
            .AddSingleton<IGitWorkspaceService>(workspace)
            .AddSingleton<IClipboardService>(clipboard)
            .AddSingleton<IApplicationLauncherService>(launcher)
            .BuildServiceProvider();

        var initialPath = repos.Length > 0 ? repos[0].Root : RepoA;
        var view = new GitWorkspaceView(services, initialPath);
        view.MountForTest();
        await view.LastActionTask;
        return (view, workspace, clipboard, launcher);
    }

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static string? TryGetAttribute(ElementNode el, string name)
    {
        try { return el.Attributes[name]?.ToString(); }
        catch (KeyNotFoundException) { return null; }
    }

    private static ElementNode? FindByTitle(Node? node, string title)
        => FindAllByTitle(node, title).FirstOrDefault();

    private static List<ElementNode> FindAllByTitle(Node? node, string title)
    {
        var results = new List<ElementNode>();
        Walk(node);
        return results;

        void Walk(Node? current)
        {
            if (current == null) return;
            if (current is Component comp)
            {
                Walk(BuildNode(comp));
                return;
            }
            if (current is ElementNode el)
            {
                if (string.Equals(TryGetAttribute(el, "title"), title, StringComparison.Ordinal))
                    results.Add(el);
                foreach (var child in el.Children)
                    Walk(child);
            }
        }
    }

    private static Div? FindClickableByText(Node? node, string text)
    {
        if (node == null) return null;
        if (node is Component comp)
            return FindClickableByText(BuildNode(comp), text);
        if (node is Div div && div.OnClick != null)
        {
            var snap = Inspect(div);
            if (snap.Texts.Contains(text))
                return div;
        }
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
            {
                var found = FindClickableByText(child, text);
                if (found != null) return found;
            }
        }
        return null;
    }

    private sealed class TreeSnapshot
    {
        public List<string> Texts { get; } = [];
        public List<string> Styles { get; } = [];
        public string JoinedText => string.Join(" | ", Texts);
        public string JoinedStyles => string.Join(" ; ", Styles);
    }

    private static TreeSnapshot Inspect(Node? root)
    {
        var snap = new TreeSnapshot();
        Walk(root, 0);
        return snap;

        void Walk(Node? node, int depth)
        {
            if (node == null || depth > 40) return;
            if (node is Component comp)
            {
                Walk(BuildNode(comp), depth + 1);
                return;
            }
            if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
                snap.Texts.Add(tn.Text);
            if (node is Text t && !string.IsNullOrEmpty(t.Content))
                snap.Texts.Add(t.Content);
            if (node is ElementNode el)
            {
                var style = el.Style.Text;
                if (!string.IsNullOrWhiteSpace(style))
                    snap.Styles.Add(style);
                foreach (var child in el.Children)
                    Walk(child, depth + 1);
            }
        }
    }

    private sealed class FakeClipboardService : IClipboardService
    {
        public List<string> CopiedTexts { get; } = [];
        public bool HasClipboardFiles => false;
        public bool HasPasteableContent => false;
        public void CopyFiles(string[] paths) { }
        public void CutFiles(string[] paths, FileTag? sourceTag = null) { }
        public Task CopyTextAsync(string text) { CopiedTexts.Add(text); return Task.CompletedTask; }
        public Task PasteFilesAsync(string targetDirectory) => Task.CompletedTask;
        public ClipboardPasteKind GetPasteKind() => ClipboardPasteKind.None;
        public bool TryAdoptExternalFiles() => false;
        public ClipboardImageData? ReadExternalImage() => null;
        public ClipboardEntry? GetClipboardEntry() => null;
        public void Clear() { }
    }

    private sealed class FakeLauncherService : IApplicationLauncherService
    {
        public List<string> TerminalPaths { get; } = [];
        public List<string> RevealedPaths { get; } = [];
        public Task OpenFileAsync(string filePath) => Task.CompletedTask;
        public Task OpenFileWithAppAsync(string filePath, string bundleIdentifier) => Task.CompletedTask;
        public Task OpenInTerminalAsync(string directoryPath) { TerminalPaths.Add(directoryPath); return Task.CompletedTask; }
        public Task OpenInEditorAsync(string path, string cliName, string bundleId) => Task.CompletedTask;
        public Task RevealInFinderAsync(string path) { RevealedPaths.Add(path); return Task.CompletedTask; }
    }

    private sealed class FakeGitWorkspaceService : IGitWorkspaceService
    {
        private readonly List<GitRepositorySummary> _repos;
        private List<GitCommit> _history =
        [
            new GitCommit("abcdef1234567890abcdef1234567890abcdef12", "", "Tester", DateTimeOffset.UtcNow, "Initial commit", ["src/app.cs"])
        ];

        public FakeGitWorkspaceService(IEnumerable<GitRepositorySummary> repos)
        {
            _repos = repos.ToList();
        }

        public event Action? Changed;

        public List<string> RefreshCalls { get; } = [];
        public List<(string Root, string[] Paths, GitMutation Mutation)> ApplyCalls { get; } = [];
        public List<(string Root, bool Pinned)> SetPinnedCalls { get; } = [];
        public List<string> RemoveCalls { get; } = [];
        public List<(string OldRoot, string NewRoot)> RelocateCalls { get; } = [];
        public List<(string Root, string? RelativePath, int Skip)> HistoryCalls { get; } = [];
        public Func<string, CancellationToken, Task<GitRepositorySummary?>>? RefreshOverride { get; set; }
        public Func<string, IReadOnlyList<string>, GitMutation, CancellationToken, Task>? ApplyOverride { get; set; }

        public IReadOnlyList<GitRepositorySummary> Repositories => _repos;
        public IReadOnlyList<string> RepositoryRoots => _repos.Select(r => r.Root).ToArray();
        public int DirtyRepositoryCount => _repos.Count(r => r.HasChanges && !r.IsUnavailable);
        public string? GitVersion => "2.47.0-test";
        public DateTimeOffset? LastRefreshed => DateTimeOffset.UtcNow;
        public bool IsRefreshing => false;

        public void ReplaceRepo(GitRepositorySummary updated)
        {
            var idx = _repos.FindIndex(r => string.Equals(r.Root, updated.Root, StringComparison.Ordinal));
            if (idx >= 0) _repos[idx] = updated;
            else _repos.Add(updated);
        }

        public void SetHistory(IEnumerable<GitCommit> commits) => _history = commits.ToList();

        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RefreshAllAsync(bool force, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<GitRepositorySummary?> RefreshAsync(string root, CancellationToken cancellationToken = default)
        {
            RefreshCalls.Add(root);
            if (RefreshOverride != null)
                return RefreshOverride(root, cancellationToken);
            return Task.FromResult(_repos.FirstOrDefault(r => string.Equals(r.Root, root, StringComparison.Ordinal)));
        }

        public Task<GitRepositorySummary?> GetRepositoryAsync(string root, CancellationToken cancellationToken = default)
            => Task.FromResult(_repos.FirstOrDefault(r => string.Equals(r.Root, root, StringComparison.Ordinal)));

        public Task AddRepositoriesAsync(IEnumerable<string> roots, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveRepositoryAsync(string root, CancellationToken cancellationToken = default)
        {
            RemoveCalls.Add(root);
            _repos.RemoveAll(r => string.Equals(r.Root, root, StringComparison.Ordinal));
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task RelocateRepositoryAsync(string oldRoot, string newRoot, CancellationToken cancellationToken = default)
        {
            RelocateCalls.Add((oldRoot, newRoot));
            var idx = _repos.FindIndex(r => string.Equals(r.Root, oldRoot, StringComparison.Ordinal));
            if (idx >= 0)
            {
                _repos[idx] = _repos[idx] with
                {
                    Root = newRoot,
                    Name = GitRepositorySummary.RepositoryName(newRoot),
                    IsMissing = false,
                    Error = null
                };
            }
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task SetPinnedAsync(string root, bool pinned, CancellationToken cancellationToken = default)
        {
            SetPinnedCalls.Add((root, pinned));
            var idx = _repos.FindIndex(r => string.Equals(r.Root, root, StringComparison.Ordinal));
            if (idx >= 0)
                _repos[idx] = _repos[idx] with { IsPinned = pinned };
            Changed?.Invoke();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<GitRepositoryScanItem>> ScanAsync(string root, int maxDepth, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GitRepositoryScanItem>>([]);

        public Task<IReadOnlyList<GitRepositoryScanItem>> DiscoverPinnedAsync(IEnumerable<string> folderPaths, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GitRepositoryScanItem>>([]);

        public async Task ApplyAsync(string root, IReadOnlyList<string> relativePaths, GitMutation mutation, CancellationToken cancellationToken = default)
        {
            ApplyCalls.Add((root, relativePaths.ToArray(), mutation));
            if (ApplyOverride != null)
                await ApplyOverride(root, relativePaths, mutation, cancellationToken).ConfigureAwait(false);
            var idx = _repos.FindIndex(r => string.Equals(r.Root, root, StringComparison.Ordinal));
            if (idx >= 0)
            {
                var repo = _repos[idx];
                var updated = new List<GitPathState>();
                foreach (var c in repo.Changes)
                {
                    if (!relativePaths.Contains(c.Path, StringComparer.Ordinal))
                    {
                        updated.Add(c);
                        continue;
                    }
                    switch (mutation)
                    {
                        case GitMutation.Stage:
                            updated.Add(new GitPathState(c.Path, 'M', ' ', c.OriginalPath));
                            break;
                        case GitMutation.Unstage:
                            updated.Add(new GitPathState(c.Path, ' ', 'M', c.OriginalPath));
                            break;
                        case GitMutation.Discard:
                            if (c.HasStaged)
                                updated.Add(new GitPathState(c.Path, c.Index, ' ', c.OriginalPath));
                            break;
                    }
                }
                _repos[idx] = repo with { Changes = updated };
            }
        }

        public Task CommitAsync(string root, string message, bool stageAll, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PullAsync(string root, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task PushAsync(string root, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<GitPullAllResult> PullAllAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new GitPullAllResult(0, 0, 0));

        public Task<string> GetDiffAsync(string root, string relativePath, bool staged, CancellationToken cancellationToken = default)
            => Task.FromResult("@@ -1 +1 @@\n-old\n+new\n");

        public Task<GitHistoryPage> GetHistoryAsync(string root, string? relativePath, int skip, CancellationToken cancellationToken = default)
        {
            HistoryCalls.Add((root, relativePath, skip));
            return Task.FromResult(new GitHistoryPage(_history, false));
        }

        public Task<IReadOnlyList<GitCommitFile>> GetCommitFilesAsync(string root, string commitId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<GitCommitFile>>([new GitCommitFile("src/app.cs", 'M')]);

        public Task<string> GetCommitDiffAsync(string root, string commitId, string? relativePath, CancellationToken cancellationToken = default)
            => Task.FromResult("@@ -1 +1 @@\n-before\n+after\n");
    }
}
