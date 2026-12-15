using MacExplorer.Views;
using Xunit;

namespace MacExplorer.Tests;

[Trait("Kind", "Unit")]
[Trait("Area", "Preview")]
public sealed class LivePreviewCoordinatorTests
{
    [Fact]
    public async Task SwitchingWaitsForOldWorkspaceReleaseBeforeStartingNewWorkspace()
    {
        var events = new List<string>();
        var releaseStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeWorkspace("A", events)
        {
            DisableStarted = releaseStarted,
            DisableGate = allowRelease.Task
        };
        var second = new FakeWorkspace("B", events);
        var coordinator = new LivePreviewCoordinator(workspace => workspace.CanActivateLivePreview);

        await coordinator.ActivateAsync(first);
        var switching = coordinator.ActivateAsync(second);
        await releaseStarted.Task;

        Assert.DoesNotContain("B:on", events);
        allowRelease.SetResult();
        await switching;

        Assert.True(events.IndexOf("A:off:end") < events.IndexOf("B:on"));
        Assert.Same(second, coordinator.Current);
        await coordinator.DisposeAsync();
    }

    [Fact]
    public async Task StaleActivationCannotBecomeCurrentAfterANewerRequest()
    {
        var events = new List<string>();
        var enableStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowEnable = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new FakeWorkspace("A", events)
        {
            EnableStarted = enableStarted,
            EnableGate = allowEnable.Task
        };
        var second = new FakeWorkspace("B", events);
        var coordinator = new LivePreviewCoordinator(workspace => workspace.CanActivateLivePreview);

        var firstActivation = coordinator.ActivateAsync(first);
        await enableStarted.Task;
        var secondActivation = coordinator.ActivateAsync(second);
        allowEnable.SetResult();
        await Task.WhenAll(firstActivation, secondActivation);

        Assert.Contains("A:off:end", events);
        Assert.Equal(1, second.EnabledCount);
        Assert.Same(second, coordinator.Current);
        await coordinator.DisposeAsync();
    }

    [Fact]
    public async Task RepeatingTheAlreadyActiveWorkspaceDoesNotReloadItsPreview()
    {
        var workspace = new FakeWorkspace("A", []);
        var coordinator = new LivePreviewCoordinator(candidate => candidate.CanActivateLivePreview);

        await coordinator.ActivateAsync(workspace);
        var generation = coordinator.ActivationGeneration;
        await coordinator.ActivateAsync(workspace);

        Assert.Equal(1, workspace.EnabledCount);
        Assert.Equal(generation, coordinator.ActivationGeneration);
        await coordinator.DisposeAsync();
    }

    [Fact]
    public async Task EvictingUnrelatedWorkspaceDoesNotCancelPendingActivation()
    {
        var events = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var selected = new FakeWorkspace("selected", events) { EnableStarted = started, EnableGate = release.Task };
        var evicted = new FakeWorkspace("evicted", events);
        await using var coordinator = new LivePreviewCoordinator(workspace => workspace.CanActivateLivePreview);
        var activation = coordinator.ActivateAsync(selected);
        await started.Task;
        var cleanup = coordinator.DeactivateAndReleaseAsync(evicted);
        Assert.Same(activation, coordinator.ActivateAsync(selected));
        release.SetResult();
        await Task.WhenAll(activation, cleanup);
        Assert.Same(selected, coordinator.Current);
        Assert.Equal(1, selected.EnabledCount);
        Assert.DoesNotContain("selected:off:start", events);
    }

    [Fact]
    public async Task ClosingWorkspaceDuringActivationPreventsItBecomingCurrent()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new FakeWorkspace("closing", []) { EnableStarted = started, EnableGate = release.Task };
        await using var coordinator = new LivePreviewCoordinator(workspace => workspace.CanActivateLivePreview);
        var activation = coordinator.ActivateAsync(closing);
        await started.Task;
        closing.CanActivateLivePreview = false;
        var cleanup = coordinator.DeactivateAndReleaseAsync(closing);
        release.SetResult();
        await Task.WhenAll(activation, cleanup);
        Assert.Null(coordinator.Current);
    }

    [Fact]
    public async Task ReboundWorkspaceWithDifferentTabIdentityReloadsLivePreview()
    {
        var events = new List<string>();
        var tabA = new object();
        var tabB = new object();
        var slot = new FakeWorkspace("slot", events) { LivePreviewIdentity = tabA };
        await using var coordinator = new LivePreviewCoordinator(workspace => workspace.CanActivateLivePreview);

        await coordinator.ActivateAsync(slot);
        Assert.Equal(1, slot.EnabledCount);

        // Same slot bound to same tab still short-circuits.
        await coordinator.ActivateAsync(slot);
        Assert.Equal(1, slot.EnabledCount);

        // Rebinding the same slot to a different tab must tear down and reload preview.
        slot.LivePreviewIdentity = tabB;
        await coordinator.ActivateAsync(slot);
        Assert.Equal(2, slot.EnabledCount);
        Assert.Contains("slot:off:end", events);
        Assert.Same(slot, coordinator.Current);
    }

    [Fact]
    public async Task DetachWorkspaceWithTimeoutAsyncDefersDisposeUntilSlowReleaseFinishesAndObservesExceptions()
    {
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCount = 0;
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unobserved = new List<Exception>();
        void OnUnobserved(object? sender, UnobservedTaskExceptionEventArgs args)
        {
            unobserved.Add(args.Exception);
            args.SetObserved();
        }

        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            await MainWindow.DetachWorkspaceWithTimeoutAsync(
                () => releaseGate.Task,
                () =>
                {
                    Interlocked.Increment(ref disposeCount);
                    disposed.TrySetResult();
                },
                previewReleaseTimeoutMs: 25,
                reason: "pane-shrink");

            // Must NOT dispose concurrently while releaseGate is still pending.
            Assert.Equal(0, disposeCount);

            // Even if the timed-out release task later faults, it must be observed and still dispose once.
            releaseGate.SetException(new InvalidOperationException("late preview fault"));
            await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, disposeCount);

            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            Assert.Empty(unobserved);
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }
    }

    [Fact]
    public async Task DetachWorkspaceWithTimeoutAsyncDisposesImmediatelyWhenReleaseFinishesBeforeTimeout()
    {
        var disposeCount = 0;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await MainWindow.DetachWorkspaceWithTimeoutAsync(
            () => Task.CompletedTask,
            () => disposeCount++,
            previewReleaseTimeoutMs: 5000,
            reason: "pane-shrink");
        sw.Stop();

        Assert.Equal(1, disposeCount);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task DetachWorkspaceWithTimeoutAsyncReportsDeferredDisposalTaskForShutdownTracking()
    {
        var releaseGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var disposeCount = 0;
        Task? deferredTask = null;

        await MainWindow.DetachWorkspaceWithTimeoutAsync(
            () => releaseGate.Task,
            () => Interlocked.Increment(ref disposeCount),
            previewReleaseTimeoutMs: 25,
            reason: "pane-shrink",
            onDeferredDisposal: task => deferredTask = task);

        Assert.NotNull(deferredTask);
        Assert.False(deferredTask!.IsCompleted);
        Assert.Equal(0, disposeCount);

        releaseGate.SetResult();
        await deferredTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, disposeCount);
    }

    private sealed class FakeWorkspace(string name, List<string> events) : ILivePreviewWorkspace
    {
        public bool CanActivateLivePreview { get; set; } = true;
        public object? LivePreviewIdentity { get; set; }
        public int EnabledCount { get; private set; }
        public TaskCompletionSource? EnableStarted { get; init; }
        public TaskCompletionSource? DisableStarted { get; init; }
        public Task? EnableGate { get; init; }
        public Task? DisableGate { get; init; }

        public async Task SetLivePreviewStateAsync(bool enabled, long activationGeneration)
        {
            if (enabled)
            {
                EnabledCount++;
                events.Add($"{name}:on");
                EnableStarted?.TrySetResult();
                if (EnableGate != null)
                    await EnableGate;
                return;
            }

            events.Add($"{name}:off:start");
            DisableStarted?.TrySetResult();
            if (DisableGate != null)
                await DisableGate;
            events.Add($"{name}:off:end");
        }
    }

}
