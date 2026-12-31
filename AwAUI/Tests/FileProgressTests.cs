using Icons = MacExplorer.Assets.Icons;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.Assets;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class FileProgressTests
{
    [Fact]
    public void Dimensions_And_Route_Match_Avalonia_Baseline()
    {
        Assert.Equal(617d, OperationProgressWindow.DefaultWidth);
        Assert.Equal(170d, OperationProgressWindow.ComputeMinHeight(BackgroundTaskKind.Delete, FileOperationPresentation.Delete));
        Assert.Equal(174d, OperationProgressWindow.ComputeMinHeight(BackgroundTaskKind.Copy, FileOperationPresentation.Paste));
        Assert.Equal(176d, OperationProgressWindow.ComputeMinHeight(BackgroundTaskKind.Copy, FileOperationPresentation.Copy));
        Assert.Equal(176d, OperationProgressWindow.ComputeMinHeight(BackgroundTaskKind.Move, FileOperationPresentation.Move));

        var clock = new ManualTimeProvider();
        var manager = new FakeBackgroundTaskManager();

        var singleCopy = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Copy, clock,
            sources: ["/tmp/alpha.txt"], destination: "/tmp/target");
        using var copyWin = CreateWindow(manager, singleCopy, clock);
        Assert.Equal("alpha.txt → target", copyWin.RouteText);
        Assert.Equal(Icons.DocumentCopy, copyWin.CurrentSnapshot.OperationIconPath);
        Assert.False(copyWin.CurrentSnapshot.IsDeletion);

        var multiMove = CreateTask(BackgroundTaskKind.Move, FileOperationPresentation.Move, clock,
            sources: ["/tmp/a.txt", "/tmp/b.txt"], destination: "/tmp/dest");
        using var moveWin = CreateWindow(manager, multiMove, clock);
        Assert.Equal(LocalizationText.Get("operation.count", 2) + " → dest", moveWin.RouteText);
        Assert.Equal(Icons.Folder, moveWin.CurrentSnapshot.OperationIconPath);

        var paste = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Paste, clock,
            sources: ["/tmp/a.txt"], destination: "/tmp/pasted");
        using var pasteWin = CreateWindow(manager, paste, clock);
        Assert.Equal(LocalizationText.Get("operation.to", "pasted"), pasteWin.RouteText);

        var emptyTrash = CreateTask(BackgroundTaskKind.Delete, FileOperationPresentation.EmptyTrash, clock,
            sources: ["/tmp/trash"]);
        using var trashWin = CreateWindow(manager, emptyTrash, clock);
        Assert.Equal(LocalizationText.Get("operation.trash-location"), trashWin.RouteText);
        Assert.True(trashWin.CurrentSnapshot.IsDeletion);
        Assert.Equal(Icons.Delete, trashWin.CurrentSnapshot.OperationIconPath);

        var delete = CreateTask(BackgroundTaskKind.Delete, FileOperationPresentation.Delete, clock,
            sources: ["/tmp/obsolete.log"]);
        using var deleteWin = CreateWindow(manager, delete, clock);
        Assert.Equal(LocalizationText.Get("operation.cleaning", "obsolete.log"), deleteWin.RouteText);

        var archive = CreateTask(BackgroundTaskKind.Compress, FileOperationPresentation.ArchiveUpdate, clock,
            sources: ["/tmp/a.txt"], destination: "/tmp/bundle.zip");
        using var archiveWin = CreateWindow(manager, archive, clock);
        Assert.Equal("bundle.zip", archiveWin.RouteText);
    }

    [Fact]
    public void Observer_Respects_ShouldShow_Delay_And_Skips_Fast_Completed_Task()
    {
        var clock = new ManualTimeProvider();
        var manager = new FakeBackgroundTaskManager();
        var surface = new FakeWindowSurface();
        var task = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Copy, clock);
        task.State = BackgroundTaskState.Running;

        var created = 0;
        using var observer = OperationProgressWindow.CreateObserverForTests(
            manager, task,
            () => { created++; return CreateWindow(manager, task, clock, surface: surface); });

        Assert.True(observer.Tick());
        Assert.Equal(0, created);

        clock.Advance(TimeSpan.FromMilliseconds(799));
        Assert.True(observer.Tick());
        Assert.Equal(0, created);

        task.State = BackgroundTaskState.Completed;
        Assert.False(observer.Tick());
        Assert.Equal(0, created);
        Assert.Equal(0, surface.ShowCalls);
        Assert.True(observer.IsStopped);
    }

    [Fact]
    public void Observer_Hides_During_Confirmation_Resumes_After_And_Releases_On_Completion()
    {
        var clock = new ManualTimeProvider();
        var manager = new FakeBackgroundTaskManager();
        var surface = new FakeWindowSurface();
        var task = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Copy, clock);
        var display = task.Request!.Operation!;
        task.State = BackgroundTaskState.Running;

        OperationProgressWindow? createdWindow = null;
        using var observer = OperationProgressWindow.CreateObserverForTests(
            manager, task,
            () => createdWindow = CreateWindow(manager, task, clock, surface: surface));

        // Confirmation starts before 800ms: excluded from delay threshold.
        clock.Advance(TimeSpan.FromMilliseconds(400));
        display.BeginConfirmation();
        Assert.True(observer.Tick());
        Assert.Null(createdWindow);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True(observer.Tick());
        Assert.Null(createdWindow);

        display.EndConfirmation();
        clock.Advance(TimeSpan.FromMilliseconds(399));
        Assert.True(observer.Tick());
        Assert.Null(createdWindow);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(observer.Tick());
        Assert.NotNull(createdWindow);
        Assert.True(createdWindow!.IsVisible);
        Assert.Equal(1, surface.ShowCalls);

        // Second confirmation hides existing window without closing or disposing it.
        display.BeginConfirmation();
        Assert.True(observer.Tick());
        Assert.False(createdWindow.IsVisible);
        Assert.False(createdWindow.IsDisposed);
        Assert.Equal(1, surface.HideCalls);
        Assert.Equal(0, surface.CloseCalls);

        // Ending confirmation re-shows the same window.
        display.EndConfirmation();
        Assert.True(observer.Tick());
        Assert.True(createdWindow.IsVisible);
        Assert.Equal(2, surface.ShowCalls);

        // Task completion closes and releases the window.
        task.State = BackgroundTaskState.Completed;
        Assert.False(observer.Tick());
        Assert.True(createdWindow.IsDisposed);
        Assert.True(createdWindow.IsDismissed);
        Assert.Equal(1, surface.CloseCalls);
        Assert.True(observer.IsStopped);
    }

    [Fact]
    public void Observer_Shows_Immediately_On_Failure_And_Releases_On_Cancel_Or_Shutdown()
    {
        var clock = new ManualTimeProvider();
        var manager = new FakeBackgroundTaskManager();
        var surface = new FakeWindowSurface();
        var task = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Copy, clock);
        task.State = BackgroundTaskState.Failed;
        task.ErrorMessage = "Disk full";

        OperationProgressWindow? win = null;
        using var observer = OperationProgressWindow.CreateObserverForTests(
            manager, task,
            () => win = CreateWindow(manager, task, clock, surface: surface));

        // Even at t=0, failure shows immediately via FileOperationDisplay.ShouldShow.
        Assert.True(observer.Tick());
        Assert.NotNull(win);
        Assert.True(win!.IsVisible);
        Assert.True(win.CurrentSnapshot.ShowFailureSummary);

        task.State = BackgroundTaskState.Cancelled;
        Assert.False(observer.Tick());
        Assert.True(win.IsDisposed);

        // Shutdown also dismisses active window immediately.
        var shuttingDown = false;
        var surface2 = new FakeWindowSurface();
        var task2 = CreateTask(BackgroundTaskKind.Move, FileOperationPresentation.Move, clock);
        task2.State = BackgroundTaskState.Running;
        clock.Advance(TimeSpan.FromSeconds(1));
        OperationProgressWindow? win2 = null;
        using var observer2 = OperationProgressWindow.CreateObserverForTests(
            manager, task2,
            () => win2 = CreateWindow(manager, task2, clock, surface: surface2, isShuttingDown: () => shuttingDown),
            isShuttingDown: () => shuttingDown);

        Assert.True(observer2.Tick());
        Assert.True(win2!.IsVisible);

        shuttingDown = true;
        Assert.False(observer2.Tick());
        Assert.True(win2.IsDisposed);
    }

    [Fact]
    public void Progress_Interpolation_Cap_Rate_Eta_And_Responsive_Speed_Visibility()
    {
        var clock = new ManualTimeProvider();
        var manager = new FakeBackgroundTaskManager();
        var surface = new FakeWindowSurface();
        var task = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Copy, clock);
        var display = task.Request!.Operation!;
        task.State = BackgroundTaskState.Running;
        display.Preparing = true;

        using var win = CreateWindow(manager, task, clock, surface: surface);
        win.Show();

        // While preparing: indeterminate, no percent/amount/speed/eta.
        Assert.True(win.CurrentSnapshot.IsIndeterminate);
        Assert.Equal("", win.CurrentSnapshot.Percent);
        Assert.Equal("", win.CurrentSnapshot.Amount);
        Assert.Equal(LocalizationText.Get("operation.calculating"), win.CurrentSnapshot.Current);

        // Transition to determinate bytes transfer: first sample establishes baseline.
        display.Preparing = false;
        display.TotalBytes = 10 * 1024;
        display.DoneBytes = 2 * 1024;
        task.CurrentFile = "/tmp/bigfile.bin";
        win.Refresh();

        Assert.False(win.CurrentSnapshot.IsIndeterminate);
        Assert.Equal("20%", win.CurrentSnapshot.Percent);
        Assert.Equal(20d, win.TargetProgress);
        Assert.Equal(0d, win.DisplayedProgress);
        Assert.Equal(LocalizationText.Get("operation.current", "bigfile.bin"), win.CurrentSnapshot.Current);
        Assert.Equal("2 KB / 10 KB", win.CurrentSnapshot.Amount);

        // Mid-interval (50ms / 100ms): smooth interpolation reaches midpoint.
        clock.Advance(TimeSpan.FromMilliseconds(50));
        win.Refresh();
        Assert.Equal(10d, win.DisplayedProgress, 2);

        // Complete 100ms interval: displayed progress catches up to target without overshooting.
        clock.Advance(TimeSpan.FromMilliseconds(50));
        win.Refresh();
        Assert.Equal(20d, win.DisplayedProgress, 2);

        // The two animation ticks above already used 100 ms of our 500 ms sample.
        clock.Advance(TimeSpan.FromMilliseconds(400));
        display.DoneBytes = 6 * 1024;
        win.Refresh();
        Assert.Equal("60%", win.CurrentSnapshot.Percent);
        Assert.Equal("8 KB/s", win.CurrentSnapshot.Speed);
        Assert.Equal(LocalizationText.Get("operation.eta", 1d), win.CurrentSnapshot.Eta);
        Assert.True(win.CurrentSnapshot.IsSpeedVisible);

        // Narrow window (< 500px) hides speed, >= 500px restores speed.
        win.SetViewportWidth(480);
        Assert.False(win.CurrentSnapshot.IsSpeedVisible);
        win.SetViewportWidth(500);
        Assert.True(win.CurrentSnapshot.IsSpeedVisible);

        // Running at 100% caps displayed progress & percent at 99%.
        display.DoneBytes = 10 * 1024;
        win.Refresh();
        Assert.Equal("99%", win.CurrentSnapshot.Percent);
        Assert.Equal(99d, win.TargetProgress);

        // Pausing clears rate/speed/eta and snaps progress.
        task.State = BackgroundTaskState.Paused;
        win.Refresh();
        Assert.Equal("", win.CurrentSnapshot.Speed);
        Assert.Equal("", win.CurrentSnapshot.Eta);
        Assert.Equal(LocalizationText.Get("已暂停"), win.CurrentSnapshot.Current);
    }

    [Fact]
    public void ByItems_Mode_Hides_Speed_But_Shows_Processed_Count_And_Eta()
    {
        var clock = new ManualTimeProvider();
        var manager = new FakeBackgroundTaskManager();
        var surface = new FakeWindowSurface();
        var task = CreateTask(BackgroundTaskKind.Delete, FileOperationPresentation.Delete, clock);
        var display = task.Request!.Operation!;
        display.Preparing = false;
        display.ByItems = true;
        display.TotalItems = 10;
        display.DoneItems = 2;
        task.State = BackgroundTaskState.Running;

        using var win = CreateWindow(manager, task, clock, surface: surface);
        win.Show();
        Assert.Equal(LocalizationText.Get("operation.processed", 2, 10), win.CurrentSnapshot.Amount);
        Assert.Equal("", win.CurrentSnapshot.Speed);

        clock.Advance(TimeSpan.FromSeconds(1));
        display.DoneItems = 4; // 2 items/sec, 6 items left => 3s ETA
        win.Refresh();
        Assert.Equal("", win.CurrentSnapshot.Speed);
        Assert.Equal(LocalizationText.Get("operation.eta", 3d), win.CurrentSnapshot.Eta);
        Assert.False(win.CurrentSnapshot.ShowPause); // Delete cannot pause
    }

    [Fact]
    public void Pause_Resume_Stop_Retry_And_CloseInterception_Work_EndToEnd()
    {
        var clock = new ManualTimeProvider();
        var manager = new FakeBackgroundTaskManager();
        var surface = new FakeWindowSurface();
        var task = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Copy, clock);
        task.State = BackgroundTaskState.Running;
        task.CanCancel = true;
        task.CanRetry = true;

        using var win = CreateWindow(manager, task, clock, surface: surface);
        win.Show();

        Assert.True(win.CurrentSnapshot.ShowPause);
        Assert.Equal(LocalizationText.Get("operation.pause"), win.CurrentSnapshot.PauseLabel);
        win.PauseOrResume();
        Assert.Equal([task.Id], manager.PausedIds);

        task.State = BackgroundTaskState.Paused;
        win.Refresh();
        Assert.Equal(LocalizationText.Get("operation.resume"), win.CurrentSnapshot.PauseLabel);
        win.PauseOrResume();
        Assert.Equal([task.Id], manager.ResumedIds);

        // Closing active cancellable task cancels the task and prevents window close.
        task.State = BackgroundTaskState.Running;
        win.Refresh();
        Assert.True(win.HandleClosingRequest());
        Assert.Equal([task.Id], manager.CancelledIds);
        Assert.False(win.IsDisposed);

        // Cancelling disables Stop button.
        task.State = BackgroundTaskState.Cancelling;
        win.Refresh();
        Assert.False(win.CurrentSnapshot.StopEnabled);

        // Closing active non-cancellable task minimizes instead of cancelling.
        task.State = BackgroundTaskState.Running;
        task.CanCancel = false;
        win.Refresh();
        Assert.False(win.CurrentSnapshot.ShowStop);
        Assert.True(win.HandleClosingRequest());
        Assert.Equal(1, surface.MinimizeCalls);
        Assert.Single(manager.CancelledIds); // unchanged
        Assert.False(win.IsDisposed);

        // Failure state exposes Retry, hides Pause/Stop, and closing removes task & disposes window.
        task.State = BackgroundTaskState.NeedsAttention;
        task.ErrorMessage = "Permission denied";
        win.Refresh();
        Assert.False(win.CurrentSnapshot.ShowPause);
        Assert.False(win.CurrentSnapshot.ShowStop);
        Assert.True(win.CurrentSnapshot.ShowRetry);

        win.RetryOperation();
        Assert.Equal([task.Id], manager.RetriedIds);

        Assert.False(win.HandleClosingRequest());
        Assert.Equal([task.Id], manager.RemovedIds);
        Assert.True(win.IsDismissed);
        Assert.True(win.IsDisposed);
    }

    [Fact]
    public async Task Failure_Reveal_And_PerItem_Locate_Handle_Existing_Fallback_And_Missing_Paths()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "fkfinder-op-progress-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var existingFile = Path.Combine(tempDir, "present.txt");
        var completedDest = Path.Combine(tempDir, "copied.txt");
        var missingInExistingParent = Path.Combine(tempDir, "missing.txt");
        var completelyGone = Path.Combine(tempDir, "no-such-dir", "gone.txt");

        try
        {
            await File.WriteAllTextAsync(existingFile, "hello");
            await File.WriteAllTextAsync(completedDest, "world");

            var clock = new ManualTimeProvider();
            var manager = new FakeBackgroundTaskManager();
            var launcher = new FakeLauncherService();
            var errors = new List<string>();
            var task = CreateTask(BackgroundTaskKind.Copy, FileOperationPresentation.Copy, clock,
                sources: [existingFile, missingInExistingParent], destination: tempDir);
            task.State = BackgroundTaskState.Failed;
            task.ErrorMessage = "Partial copy failure";
            task.RevealPath = existingFile;
            var failedExistingItem = new FileTaskItemResult(existingFile, null, FileTaskItemState.Failed, "Locked");
            var failedFallbackItem = new FileTaskItemResult(missingInExistingParent, null, FileTaskItemState.Failed, "Vanished");
            var failedGoneItem = new FileTaskItemResult(completelyGone, null, FileTaskItemState.Failed, "Missing parent");
            var completedItem = new FileTaskItemResult(existingFile, completedDest, FileTaskItemState.Completed);
            task.Items = [failedExistingItem, failedFallbackItem, failedGoneItem, completedItem];

            using var win = CreateWindow(manager, task, clock, launcher: launcher, onError: errors.Add);
            win.Show();

            Assert.True(win.CurrentSnapshot.ShowFailureSummary);
            Assert.True(win.CurrentSnapshot.ShowRevealInFinder);
            Assert.Equal(4, win.CurrentSnapshot.Items.Count);

            // Task-level RevealInFinder opens existing RevealPath.
            await win.RevealTargetInFinderAsync();
            Assert.Equal([existingFile], launcher.RevealedPaths);

            // Per-item locate: failed item with existing source reveals source.
            await win.RevealItemAsync(failedExistingItem);
            Assert.Equal(existingFile, launcher.RevealedPaths[^1]);

            // Per-item locate: failed item with deleted file falls back to existing parent directory.
            await win.RevealItemAsync(failedFallbackItem);
            Assert.Equal(tempDir, launcher.RevealedPaths[^1]);

            // Per-item locate: completed item prefers Destination.
            await win.RevealItemAsync(completedItem);
            Assert.Equal(completedDest, launcher.RevealedPaths[^1]);

            // Missing target AND missing parent does not invoke launcher and reports localized error.
            var countBeforeMissing = launcher.RevealedPaths.Count;
            await win.RevealItemAsync(failedGoneItem);
            Assert.Equal(countBeforeMissing, launcher.RevealedPaths.Count);
            var expectedMissingError = LocalizationText.Get("项目或所在目录已不存在");
            Assert.Equal([expectedMissingError], errors);
            Assert.Equal(expectedMissingError, win.CurrentSnapshot.RevealFeedbackError);

            // Launcher exception is caught and surfaced without crashing.
            launcher.ThrowOnNext = new InvalidOperationException("Finder unavailable");
            await win.RevealItemAsync(failedExistingItem);
            Assert.Equal("Finder unavailable", errors[^1]);
            Assert.Equal("Finder unavailable", win.CurrentSnapshot.RevealFeedbackError);

            // View builds a valid AwAUI node tree including failure summary & per-item locate buttons.
            var built = win.ContentView.BuildForTest();
            var rootDiv = Assert.IsType<Div>(built);
            Assert.Equal("operation-progress-window", rootDiv.Class);
            var locateButtons = FindElementsByClass(rootDiv, "operation-item-locate").ToList();
            Assert.Equal(4, locateButtons.Count);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static BackgroundTaskInfo CreateTask(
        BackgroundTaskKind kind,
        FileOperationPresentation presentation,
        TimeProvider clock,
        IReadOnlyList<string>? sources = null,
        string? destination = "/tmp/dest")
    {
        var display = new FileOperationDisplay(presentation, clock);
        var req = new FileTaskRequest(kind, "test", sources ?? ["/tmp/file.txt"], destination)
        {
            Operation = display
        };
        return new BackgroundTaskInfo
        {
            Kind = kind,
            Label = "test",
            State = BackgroundTaskState.Waiting,
            IsQueuedFileTask = true,
            Request = req,
            CanCancel = true,
            CanRetry = true
        };
    }

    private static OperationProgressWindow CreateWindow(
        IBackgroundTaskManager manager,
        BackgroundTaskInfo task,
        TimeProvider clock,
        IApplicationLauncherService? launcher = null,
        FakeWindowSurface? surface = null,
        Func<bool>? isShuttingDown = null,
        Action<string>? onError = null)
        => new(manager, task, launcher, clock, surface ?? new FakeWindowSurface(), isShuttingDown, onError);

    private static IEnumerable<Div> FindElementsByClass(Node node, string classToken)
    {
        if (node is Div div)
        {
            if ((div.Class.ToString() ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(classToken))
                yield return div;

            foreach (var child in div.Children)
            {
                foreach (var match in FindElementsByClass(child, classToken))
                    yield return match;
            }
        }
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public override DateTimeOffset GetUtcNow() => new(_ticks, TimeSpan.Zero);
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }

    private sealed class FakeWindowSurface : OperationProgressWindow.IOperationWindowSurface
    {
        public bool IsVisible { get; private set; }
        public bool IsMinimized { get; private set; }
        public int ShowCalls { get; private set; }
        public int HideCalls { get; private set; }
        public int MinimizeCalls { get; private set; }
        public int CloseCalls { get; private set; }
        public Node? Content { get; private set; }

        public void AttachContent(Node content) => Content = content;
        public void Show(string title, double width, double minHeight, double initialHeight)
        {
            ShowCalls++;
            IsMinimized = false;
            IsVisible = true;
        }
        public void Hide()
        {
            HideCalls++;
            IsVisible = false;
        }
        public void Minimize()
        {
            MinimizeCalls++;
            IsMinimized = true;
            IsVisible = false;
        }
        public void Close()
        {
            CloseCalls++;
            IsVisible = false;
            IsMinimized = false;
        }
        public void Dispose() { }
    }

    private sealed class FakeBackgroundTaskManager : IBackgroundTaskManager
    {
        public List<string> PausedIds { get; } = [];
        public List<string> ResumedIds { get; } = [];
        public List<string> CancelledIds { get; } = [];
        public List<string> RetriedIds { get; } = [];
        public List<string> RemovedIds { get; } = [];
        public IReadOnlyList<BackgroundTaskInfo> Tasks => [];
        public event Action? TasksChanged { add { } remove { } }

        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null) => new() { Label = label };
        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null) => new() { Label = label, Kind = kind };
        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) { }
        public void CompleteTask(string taskId) { }
        public void FailTask(string taskId, string error, string? errorDetail = null) { }
        public void PauseTask(string taskId) => PausedIds.Add(taskId);
        public void ResumeTask(string taskId) => ResumedIds.Add(taskId);
        public void CancelTask(string taskId) => CancelledIds.Add(taskId);
        public void RetryTask(string taskId) => RetriedIds.Add(taskId);
        public void MinimizeTask(string taskId) { }
        public void RemoveTask(string taskId) => RemovedIds.Add(taskId);
    }

    private sealed class FakeLauncherService : IApplicationLauncherService
    {
        public List<string> RevealedPaths { get; } = [];
        public Exception? ThrowOnNext { get; set; }

        public Task OpenFileAsync(string filePath) => Task.CompletedTask;
        public Task OpenFileWithAppAsync(string filePath, string bundleIdentifier) => Task.CompletedTask;
        public Task OpenInTerminalAsync(string directoryPath) => Task.CompletedTask;
        public Task OpenInEditorAsync(string path, string cliName, string bundleId) => Task.CompletedTask;
        public Task RevealInFinderAsync(string path)
        {
            if (ThrowOnNext is { } ex)
            {
                ThrowOnNext = null;
                throw ex;
            }
            RevealedPaths.Add(path);
            return Task.CompletedTask;
        }
    }
}
