using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class TaskOverlayParityTests
{
    [Fact]
    public void Overlay_RendersAll21PlusPanelTasks_LastItemVisible_AndScrollable()
    {
        var manager = new FakeBackgroundTaskManager();
        for (var i = 1; i <= 25; i++)
        {
            manager.Seed(new BackgroundTaskInfo
            {
                Id = $"panel-{i:D2}",
                Label = $"Panel Task {i}",
                State = i == 25 ? BackgroundTaskState.Completed : BackgroundTaskState.Running,
                Progress = i == 25 ? 100 : i * 3
            });
        }
        // Standalone file operation should never appear in the overlay list.
        manager.Seed(CreateStandaloneTask("standalone-1", BackgroundTaskState.Running));

        var view = new TaskOverlayPanelView(manager, () => { });
        var list = view.BuildTaskListForTests();

        Assert.Contains("overflow-y:auto", list.Style.ToString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("25", list.Attributes["data-task-list-count"]);

        var cards = FindDivs(list, static d => (d.Attributes["data-task-id"] != null)).ToList();
        Assert.Equal(25, cards.Count);
        Assert.Equal("panel-01", cards[0].Attributes["data-task-id"]);
        Assert.Equal("panel-21", cards[20].Attributes["data-task-id"]);
        Assert.Equal("panel-25", cards[^1].Attributes["data-task-id"]);
        Assert.DoesNotContain(cards, static c => c.Attributes["data-task-id"] == "standalone-1");
    }

    [Fact]
    public void Overlay_CancelAllAndClearCompleted_OnlyAffectEligiblePanelTasks_ExcludeCancellingAndStandalone()
    {
        var manager = new FakeBackgroundTaskManager();
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-running",
            Label = "Copy A",
            State = BackgroundTaskState.Running,
            CanCancel = true
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-cancelling",
            Label = "Copy B",
            State = BackgroundTaskState.Cancelling,
            CanCancel = true
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-uncancellable",
            Label = "Copy C",
            State = BackgroundTaskState.Running,
            CanCancel = false
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-needs-attention",
            Label = "Copy Attention",
            State = BackgroundTaskState.NeedsAttention,
            CanCancel = false
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-completed",
            Label = "Copy Done",
            State = BackgroundTaskState.Completed
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-failed",
            Label = "Copy Failed",
            State = BackgroundTaskState.Failed
        });
        manager.Seed(CreateStandaloneTask("standalone-running", BackgroundTaskState.Running, canCancel: true));
        manager.Seed(CreateStandaloneTask("standalone-completed", BackgroundTaskState.Completed));
        manager.Seed(CreateStandaloneTask("standalone-failed", BackgroundTaskState.Failed));
        manager.Seed(CreateStandaloneTask("standalone-cancelled", BackgroundTaskState.Cancelled));

        var view = new TaskOverlayPanelView(manager, () => { });
        var panel = view.BuildPanelContentForTests();

        var cancelAllBtn = FindActionButton(panel, "cancel-all");
        var clearCompletedBtn = FindActionButton(panel, "clear-completed");
        Assert.NotNull(cancelAllBtn);
        Assert.NotNull(clearCompletedBtn);

        // Verify cancelling card does not show an individual cancel button.
        var list = view.BuildTaskListForTests();
        var cancellingCard = FindTaskCard(list, "panel-cancelling");
        Assert.NotNull(cancellingCard);
        Assert.Null(FindActionButton(cancellingCard!, "cancel"));

        Click(cancelAllBtn!);
        Assert.Equal(new[] { "panel-running" }, manager.CancelledIds);
        // Mirrors BackgroundTaskManager.CancelTask for non-executing tasks: synchronously transitions to terminal Cancelled.
        Assert.Equal(BackgroundTaskState.Cancelled, manager.Tasks.Single(static t => t.Id == "panel-running").State);
        Assert.DoesNotContain("panel-cancelling", manager.CancelledIds);
        Assert.DoesNotContain("panel-uncancellable", manager.CancelledIds);
        Assert.DoesNotContain("panel-needs-attention", manager.CancelledIds);
        Assert.DoesNotContain("standalone-running", manager.CancelledIds);

        // Mirrors Views/MainWindow.axaml.cs ClearCompletedPanel: removes all terminal panel tasks
        // (Completed, Failed, Cancelled) while preserving active/cancelling/NeedsAttention panel tasks
        // and all standalone file operations.
        Click(clearCompletedBtn!);
        Assert.Equal(new[] { "panel-running", "panel-completed", "panel-failed" }, manager.RemovedIds);
        Assert.DoesNotContain("panel-cancelling", manager.RemovedIds);
        Assert.DoesNotContain("panel-uncancellable", manager.RemovedIds);
        Assert.DoesNotContain("panel-needs-attention", manager.RemovedIds);
        Assert.DoesNotContain("standalone-running", manager.RemovedIds);
        Assert.DoesNotContain("standalone-completed", manager.RemovedIds);
        Assert.DoesNotContain("standalone-failed", manager.RemovedIds);
        Assert.DoesNotContain("standalone-cancelled", manager.RemovedIds);
        Assert.Equal(
            new[]
            {
                "panel-cancelling",
                "panel-uncancellable",
                "panel-needs-attention",
                "standalone-running",
                "standalone-completed",
                "standalone-failed",
                "standalone-cancelled"
            },
            manager.Tasks.Select(static t => t.Id).ToArray());
    }

    [Fact]
    public void Overlay_ClearCompleted_ExcludesExecutingTaskTransitionedToCancelling_AndStandaloneTerminalTasks()
    {
        var manager = new FakeBackgroundTaskManager
        {
            CancelResultState = BackgroundTaskState.Cancelling
        };
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-executing",
            Label = "Copy Executing",
            State = BackgroundTaskState.Running,
            CanCancel = true
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-completed",
            Label = "Copy Done",
            State = BackgroundTaskState.Completed
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "panel-cancelled",
            Label = "Copy Cancelled",
            State = BackgroundTaskState.Cancelled
        });
        manager.Seed(CreateStandaloneTask("standalone-completed", BackgroundTaskState.Completed));
        manager.Seed(CreateStandaloneTask("standalone-cancelled", BackgroundTaskState.Cancelled));

        var view = new TaskOverlayPanelView(manager, () => { });
        var panel = view.BuildPanelContentForTests();

        var cancelAllBtn = FindActionButton(panel, "cancel-all");
        var clearCompletedBtn = FindActionButton(panel, "clear-completed");
        Assert.NotNull(cancelAllBtn);
        Assert.NotNull(clearCompletedBtn);

        Click(cancelAllBtn!);
        Assert.Equal(new[] { "panel-executing" }, manager.CancelledIds);
        Assert.Equal(BackgroundTaskState.Cancelling, manager.Tasks.Single(static t => t.Id == "panel-executing").State);

        Click(clearCompletedBtn!);
        Assert.Equal(new[] { "panel-completed", "panel-cancelled" }, manager.RemovedIds);
        Assert.DoesNotContain("panel-executing", manager.RemovedIds);
        Assert.DoesNotContain("standalone-completed", manager.RemovedIds);
        Assert.DoesNotContain("standalone-cancelled", manager.RemovedIds);
        Assert.Equal(
            new[] { "panel-executing", "standalone-completed", "standalone-cancelled" },
            manager.Tasks.Select(static t => t.Id).ToArray());
    }

    [Fact]
    public void Overlay_HeaderHidesCancelAll_WhenOnlyCancellingTaskRemains()
    {
        var manager = new FakeBackgroundTaskManager();
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "only-cancelling",
            Label = "Stopping",
            State = BackgroundTaskState.Cancelling,
            CanCancel = true
        });
        manager.Seed(CreateStandaloneTask("standalone-active", BackgroundTaskState.Running, canCancel: true));

        var view = new TaskOverlayPanelView(manager, () => { });
        var panel = view.BuildPanelContentForTests();

        Assert.Null(FindActionButton(panel, "cancel-all"));
        Assert.Null(FindActionButton(panel, "clear-completed"));
    }

    [Fact]
    public async Task Overlay_RetryAction_SupportsNeedsAttentionAndFailed_AndHandlesAsyncCompletion()
    {
        var manager = new FakeBackgroundTaskManager();
        var retryCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.OnRetryAsync = async task =>
        {
            task.State = BackgroundTaskState.Running;
            task.Progress = 25;
            await retryCompletion.Task;
            task.State = BackgroundTaskState.Completed;
            task.Progress = 100;
            task.CanRetry = false;
        };

        manager.Seed(new BackgroundTaskInfo
        {
            Id = "needs-attention-retryable",
            Label = "Remote Download",
            State = BackgroundTaskState.NeedsAttention,
            CanRetry = true,
            ErrorMessage = "Connection lost"
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "needs-attention-no-retry",
            Label = "Blocked Op",
            State = BackgroundTaskState.NeedsAttention,
            CanRetry = false
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "failed-retryable",
            Label = "Compress",
            State = BackgroundTaskState.Failed,
            CanRetry = true
        });

        var view = new TaskOverlayPanelView(manager, () => { });
        var listBefore = view.BuildTaskListForTests();

        var attentionRetryBtn = FindActionButton(FindTaskCard(listBefore, "needs-attention-retryable")!, "retry");
        var attentionNoRetryBtn = FindActionButton(FindTaskCard(listBefore, "needs-attention-no-retry")!, "retry");
        var failedRetryBtn = FindActionButton(FindTaskCard(listBefore, "failed-retryable")!, "retry");

        Assert.NotNull(attentionRetryBtn);
        Assert.Null(attentionNoRetryBtn);
        Assert.NotNull(failedRetryBtn);

        Click(attentionRetryBtn!);
        Assert.Equal(new[] { "needs-attention-retryable" }, manager.RetriedIds);

        retryCompletion.TrySetResult();
        await manager.LastRetryTask!;

        var listAfter = view.BuildTaskListForTests();
        var updatedCard = FindTaskCard(listAfter, "needs-attention-retryable")!;
        Assert.Equal(BackgroundTaskState.Completed.ToString(), updatedCard.Attributes["data-task-state"]);
        Assert.Null(FindActionButton(updatedCard, "retry"));
    }

    [Fact]
    public async Task Overlay_UndoAction_UsesExactHistoryId_GuardsConcurrentClicks_AndReportsWarnings()
    {
        var manager = new FakeBackgroundTaskManager();
        var history = new FakeFileOperationHistoryService();
        var errors = new List<string>();

        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        history.AddRecord(new FileOperationRecord { Id = id1, Kind = FileOperationKind.Copy, OriginalPath = "/virtual/a", CurrentPath = "/virtual/b" });
        history.AddRecord(new FileOperationRecord { Id = id2, Kind = FileOperationKind.Move, OriginalPath = "/virtual/c", CurrentPath = "/virtual/d" });

        manager.Seed(new BackgroundTaskInfo
        {
            Id = "task-1",
            Label = "Copy A",
            State = BackgroundTaskState.Completed,
            HistoryId = id1
        });
        manager.Seed(new BackgroundTaskInfo
        {
            Id = "task-2",
            Label = "Move C",
            State = BackgroundTaskState.NeedsAttention,
            CanRetry = false,
            HistoryId = id2
        });

        var pendingUndo1 = new TaskCompletionSource<UndoOperationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        history.SetPendingResult(id1, pendingUndo1.Task);
        history.SetPendingResult(id2, Task.FromResult(new UndoOperationResult(false, "部分项无法撤销", ["skipped.txt"])));

        var view = new TaskOverlayPanelView(manager, () => { }, history: history, onError: errors.Add);
        var listBefore = view.BuildTaskListForTests();

        var undoBtn1 = FindActionButton(FindTaskCard(listBefore, "task-1")!, "undo");
        var undoBtn2 = FindActionButton(FindTaskCard(listBefore, "task-2")!, "undo");
        Assert.NotNull(undoBtn1);
        Assert.NotNull(undoBtn2);
        Assert.Equal(id1.ToString(), undoBtn1!.Attributes["data-history-id"]);
        Assert.Equal(id2.ToString(), undoBtn2!.Attributes["data-history-id"]);

        // Start async undo for id1 and confirm re-entry is disabled while in-flight.
        Click(undoBtn1);
        Assert.Equal(new[] { id1 }, history.UndoneIds);
        Assert.False(history.UndoLastCalled);

        var listInFlight = view.BuildTaskListForTests();
        var inFlightBtn = FindActionButton(FindTaskCard(listInFlight, "task-1")!, "undo");
        Assert.NotNull(inFlightBtn);
        Assert.Null(inFlightBtn!.OnClick);
        Assert.Contains("disabled", inFlightBtn.Class.ToString() ?? string.Empty, StringComparison.Ordinal);

        // Complete undo1 -> record becomes undone and Undo button disappears for task-1 only.
        history.MarkUndone(id1);
        pendingUndo1.TrySetResult(new UndoOperationResult(true, string.Empty, []));
        await view.LastAsyncActionTask!;

        var listAfterUndo1 = view.BuildTaskListForTests();
        Assert.Null(FindActionButton(FindTaskCard(listAfterUndo1, "task-1")!, "undo"));
        var undoBtn2After = FindActionButton(FindTaskCard(listAfterUndo1, "task-2")!, "undo");
        Assert.NotNull(undoBtn2After);

        // Trigger undo2 which returns failure + warning -> error callback is invoked.
        Click(undoBtn2After!);
        await view.LastAsyncActionTask!;
        Assert.Equal(new[] { id1, id2 }, history.UndoneIds);
        Assert.Single(errors);
        Assert.Contains("skipped.txt", errors[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task Overlay_LocateAction_OnlyOnCompletedExtract_UsesInjectedPathCheckAndLocateCallback()
    {
        var manager = new FakeBackgroundTaskManager();
        var locatedPaths = new List<string>();
        var errors = new List<string>();
        var closedCount = 0;
        var exists = false;

        var extractDone = new BackgroundTaskInfo
        {
            Id = "extract-done",
            Kind = BackgroundTaskKind.Extract,
            State = BackgroundTaskState.Completed,
            Items = [new FileTaskItemResult("/virtual/a.zip", "/virtual/out/folder", FileTaskItemState.Completed)]
        };
        var copyDone = new BackgroundTaskInfo
        {
            Id = "copy-done",
            Kind = BackgroundTaskKind.Copy,
            State = BackgroundTaskState.Completed,
            Items = [new FileTaskItemResult("/virtual/a.txt", "/virtual/out/a.txt", FileTaskItemState.Completed)]
        };
        var extractFailed = new BackgroundTaskInfo
        {
            Id = "extract-failed",
            Kind = BackgroundTaskKind.Extract,
            State = BackgroundTaskState.Failed,
            Items = [new FileTaskItemResult("/virtual/b.zip", "/virtual/out/b", FileTaskItemState.Completed)]
        };

        manager.Seed(extractDone);
        manager.Seed(copyDone);
        manager.Seed(extractFailed);

        var view = new TaskOverlayPanelView(
            manager,
            onClose: () => closedCount++,
            onLocatePath: path =>
            {
                locatedPaths.Add(path);
                return Task.CompletedTask;
            },
            pathExists: _ => exists,
            onError: errors.Add);

        var list = view.BuildTaskListForTests();
        var locateBtn = FindActionButton(FindTaskCard(list, "extract-done")!, "locate");
        Assert.NotNull(locateBtn);
        Assert.Null(FindActionButton(FindTaskCard(list, "copy-done")!, "locate"));
        Assert.Null(FindActionButton(FindTaskCard(list, "extract-failed")!, "locate"));

        // Missing target reports error without calling locate or closing.
        Click(locateBtn!);
        await view.LastAsyncActionTask!;
        Assert.Empty(locatedPaths);
        Assert.Equal(0, closedCount);
        Assert.Single(errors);

        // Existing target closes overlay and invokes injected locate callback (no real FS call).
        exists = true;
        Click(locateBtn!);
        await view.LastAsyncActionTask!;
        Assert.Equal(new[] { "/virtual/out/folder" }, locatedPaths);
        Assert.Equal(1, closedCount);
    }

    [Fact]
    public void StatusBar_IgnoresStandaloneFileOperations_AndUsesSharedSummaryAndText()
    {
        var manager = new FakeBackgroundTaskManager();
        manager.Seed(CreateStandaloneTask("standalone-running", BackgroundTaskState.Running));
        manager.Seed(CreateStandaloneTask("standalone-failed", BackgroundTaskState.Failed));
        manager.Seed(CreateStandaloneTask("standalone-done", BackgroundTaskState.Completed));

        var statusBar = new WorkspaceStatusBarView { TaskManager = manager };

        // Standalone operations must NOT trigger the status bar task button.
        Assert.Null(statusBar.BuildTaskButtonForTests());

        // Panel NeedsAttention surfaces Attention appearance & TaskProgressText tooltip.
        var attentionTask = new BackgroundTaskInfo
        {
            Id = "panel-attention",
            Label = "Remote Upload",
            State = BackgroundTaskState.NeedsAttention
        };
        manager.Seed(attentionTask);

        var attentionBtn = statusBar.BuildTaskButtonForTests();
        Assert.NotNull(attentionBtn);
        var expectedAttentionSummary = TaskProgressSummary.FromTasks([attentionTask]);
        Assert.Equal(TaskProgressAppearance.Attention.ToString(), attentionBtn!.Attributes["data-task-appearance"]);
        Assert.Equal(TaskProgressText.Format(expectedAttentionSummary), attentionBtn.Attributes["title"]);

        // Panel Running task switches appearance to Running and formats shared TaskProgressText.
        var runningTask = new BackgroundTaskInfo
        {
            Id = "panel-running",
            Label = "Archive Extract",
            State = BackgroundTaskState.Running,
            Progress = 64
        };
        manager.Seed(runningTask);

        var runningBtn = statusBar.BuildTaskButtonForTests();
        Assert.NotNull(runningBtn);
        var expectedRunningSummary = TaskProgressSummary.FromTasks([attentionTask, runningTask]);
        Assert.Equal(TaskProgressAppearance.Running.ToString(), runningBtn!.Attributes["data-task-appearance"]);
        Assert.Equal("2", runningBtn.Attributes["data-task-count"]);
        Assert.Equal(TaskProgressText.Format(expectedRunningSummary), runningBtn.Attributes["title"]);
    }

    [Fact]
    public void StatusBar_RespectsIsTaskHostAndScopedPanelTasks()
    {
        var manager = new FakeBackgroundTaskManager();
        var paneATask = new BackgroundTaskInfo { Id = "pane-a", Label = "Copy A", State = BackgroundTaskState.Completed };
        var paneBTask = new BackgroundTaskInfo { Id = "pane-b", Label = "Copy B", State = BackgroundTaskState.Failed };
        var standalone = CreateStandaloneTask("standalone-b", BackgroundTaskState.Running);
        manager.Seed(paneATask);
        manager.Seed(paneBTask);
        manager.Seed(standalone);

        var nonHostBar = new WorkspaceStatusBarView
        {
            TaskManager = manager,
            IsTaskHost = false
        };
        Assert.Null(nonHostBar.BuildTaskButtonForTests());

        var scopedBar = new WorkspaceStatusBarView
        {
            TaskManager = manager,
            IsTaskHost = true,
            ScopedPanelTasks = [paneBTask, standalone]
        };
        var btn = scopedBar.BuildTaskButtonForTests();
        Assert.NotNull(btn);
        Assert.Equal("1", btn!.Attributes["data-task-count"]);
        Assert.Equal(TaskProgressAppearance.Failed.ToString(), btn.Attributes["data-task-appearance"]);
    }

    private static BackgroundTaskInfo CreateStandaloneTask(string id, BackgroundTaskState state, bool canCancel = true)
        => new()
        {
            Id = id,
            Label = $"Standalone {id}",
            State = state,
            CanCancel = canCancel,
            Request = new FileTaskRequest(BackgroundTaskKind.Copy, $"Standalone {id}", ["/virtual/src"], "/virtual/dst")
            {
                Operation = new FileOperationDisplay(FileOperationPresentation.Copy)
            }
        };

    private static IEnumerable<Div> FindDivs(Div root, Func<Div, bool> predicate)
    {
        if (predicate(root))
            yield return root;
        foreach (var child in root.Children)
        {
            if (child is Div childDiv)
            {
                foreach (var match in FindDivs(childDiv, predicate))
                    yield return match;
            }
        }
    }

    private static Div? FindTaskCard(Div root, string taskId)
        => FindDivs(root, d => d.Attributes["data-task-id"] == taskId).FirstOrDefault();

    private static Div? FindActionButton(Div root, string action)
        => FindDivs(root, d => d.Attributes["data-action"] == action).FirstOrDefault();

    private static void Click(Div button)
    {
        Assert.NotNull(button.OnClick);
        button.OnClick!(null!);
    }

    private sealed class FakeBackgroundTaskManager : IBackgroundTaskManager
    {
        private readonly List<BackgroundTaskInfo> _tasks = [];

        public IReadOnlyList<BackgroundTaskInfo> Tasks => _tasks.ToArray();
        public event Action? TasksChanged;

        public List<string> CancelledIds { get; } = [];
        public List<string> RemovedIds { get; } = [];
        public List<string> RetriedIds { get; } = [];
        public List<string> PausedIds { get; } = [];
        public List<string> ResumedIds { get; } = [];

        public BackgroundTaskState CancelResultState { get; set; } = BackgroundTaskState.Cancelled;
        public Func<BackgroundTaskInfo, Task>? OnRetryAsync { get; set; }
        public Task? LastRetryTask { get; private set; }

        public void Seed(BackgroundTaskInfo task)
        {
            _tasks.Add(task);
            TasksChanged?.Invoke();
        }

        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null)
            => AddTask(label, BackgroundTaskKind.Generic, onCompleted);

        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null)
        {
            var info = new BackgroundTaskInfo
            {
                Label = label,
                Kind = kind,
                OnCompleted = onCompleted,
                RetryAction = retryAction,
                CanRetry = retryAction != null
            };
            Seed(info);
            return info;
        }

        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null) return;
            task.Progress = progress;
            task.CurrentFile = currentFile;
            if (!string.IsNullOrWhiteSpace(label)) task.Label = label;
            TasksChanged?.Invoke();
        }

        public void CompleteTask(string taskId)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null) return;
            task.State = BackgroundTaskState.Completed;
            task.Progress = 100;
            TasksChanged?.Invoke();
        }

        public void FailTask(string taskId, string error, string? errorDetail = null)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null) return;
            task.State = BackgroundTaskState.Failed;
            task.ErrorMessage = error;
            task.ErrorDetail = errorDetail;
            TasksChanged?.Invoke();
        }

        public void PauseTask(string taskId)
        {
            PausedIds.Add(taskId);
            var task = _tasks.Find(t => t.Id == taskId);
            if (task != null) task.State = BackgroundTaskState.Paused;
            TasksChanged?.Invoke();
        }

        public void ResumeTask(string taskId)
        {
            ResumedIds.Add(taskId);
            var task = _tasks.Find(t => t.Id == taskId);
            if (task != null) task.State = BackgroundTaskState.Running;
            TasksChanged?.Invoke();
        }

        public void CancelTask(string taskId)
        {
            CancelledIds.Add(taskId);
            var task = _tasks.Find(t => t.Id == taskId);
            if (task != null && task.IsActive && task.CanCancel)
                task.State = CancelResultState;
            TasksChanged?.Invoke();
        }

        public void RetryTask(string taskId)
        {
            RetriedIds.Add(taskId);
            var task = _tasks.Find(t => t.Id == taskId);
            if (task != null && OnRetryAsync != null)
                LastRetryTask = RunRetryAsync(task);
            TasksChanged?.Invoke();
        }

        private async Task RunRetryAsync(BackgroundTaskInfo task)
        {
            await OnRetryAsync!(task);
            TasksChanged?.Invoke();
        }

        public void MinimizeTask(string taskId) { }

        public void RemoveTask(string taskId)
        {
            RemovedIds.Add(taskId);
            _tasks.RemoveAll(t => t.Id == taskId);
            TasksChanged?.Invoke();
        }
    }

    private sealed class FakeFileOperationHistoryService : IFileOperationHistoryService
    {
        private readonly List<FileOperationRecord> _records = [];
        private readonly Dictionary<Guid, Task<UndoOperationResult>> _results = [];

        public IReadOnlyList<FileOperationRecord> Records => _records.ToArray();
        public event Action? HistoryChanged;
        public bool CanUndo => _records.Any(r => r.HasUndoableItems);

        public List<Guid> UndoneIds { get; } = [];
        public bool UndoLastCalled { get; private set; }

        public void AddRecord(FileOperationRecord record)
        {
            _records.Add(record);
            HistoryChanged?.Invoke();
        }

        public void SetPendingResult(Guid id, Task<UndoOperationResult> resultTask)
            => _results[id] = resultTask;

        public void MarkUndone(Guid id)
        {
            var rec = _records.Find(r => r.Id == id);
            if (rec != null) rec.IsUndone = true;
            HistoryChanged?.Invoke();
        }

        public Task<UndoOperationResult> UndoAsync(Guid id)
        {
            UndoneIds.Add(id);
            if (_results.TryGetValue(id, out var pending))
                return pending;
            MarkUndone(id);
            return Task.FromResult(new UndoOperationResult(true, string.Empty, []));
        }

        public Task RecordRenameAsync(string oldPath, string newPath) => Task.CompletedTask;
        public Task RecordTrashAsync(string originalPath, string trashedPath) => Task.CompletedTask;
        public Task RecordMoveAsync(string oldPath, string newPath) => Task.CompletedTask;

        public Task<bool> UndoLastAsync()
        {
            UndoLastCalled = true;
            return Task.FromResult(false);
        }
    }
}
