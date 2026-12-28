using MacExplorer.Services.Subscriptions;
using MacExplorer.Models;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

public sealed class BackgroundTaskManager : IBackgroundTaskManager, IIdleMemoryCache, IMemoryDiagnosticSource
{
    internal const int CompletedTaskLimit = 100;
    internal const int FailedRetryLimit = 8;
    internal const long FailedRetryByteLimit = 32L * 1024 * 1024;
    internal static readonly TimeSpan FailedRetryLifetime = TimeSpan.FromMinutes(15);
    private int _finishing;
    private int _releasingContexts;
    private int _maintenancePending;
    MemoryDiagnosticState IMemoryDiagnosticSource.GetMemoryState()
    {
        if (!Monitor.TryEnter(_lock)) return new("file-tasks", 0, Owners: 0, Skipped: 1);
        try { return new("file-tasks", _tasks.Count, _tasks.Sum(t => t.RetainedRetryBytes), _queue.Count(e => e.Executing) + Volatile.Read(ref _releasingContexts)); }
        finally { Monitor.Exit(_lock); }
    }
    private sealed class Entry
    {
        public required BackgroundTaskInfo Info;
        public required FileTaskRequest Request;
        public required Func<Task<object?>> Execute;
        public required FileTaskContext Context;
        public TaskCompletionSource<object?> Completion = NewCompletion();
        public TaskCompletionSource? Resume;
        public bool Slot;
        public bool PathsReady;
        public bool Claimed;
        public bool Executing;
        public CancellationTokenRegistration Registration;
        public readonly List<string> Paths = [];
    }
    private readonly List<BackgroundTaskInfo> _tasks = [];
    private readonly List<Entry> _queue = [];
    private readonly Dictionary<string, Task> _legacyRetries = [];
    private readonly AsyncLocal<BackgroundTaskInfo?> _retryingLegacyTask = new();
    private readonly object _lock = new();
    private readonly ILogger<BackgroundTaskManager>? _logger;
    private readonly ISettingsService? _settings;
    private bool _stopping;
    private int _maxConcurrency;
    private static TaskCompletionSource<object?> NewCompletion() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal event Action<BackgroundTaskInfo>? OperationQueued;
    public event Action? TasksChanged;
    public IReadOnlyList<BackgroundTaskInfo> Tasks { get { lock (_lock) return _tasks.ToArray(); } }
    public int MaxConcurrency
    {
        get { lock (_lock) return _maxConcurrency; }
        set
        {
            if (value is < 1 or > 4) throw new ArgumentOutOfRangeException(nameof(value));
            _settings?.Set("FileTaskConcurrency", value);
            lock (_lock) { _maxConcurrency = value; Schedule(); }
            RaiseTasksChanged();
        }
    }
    public BackgroundTaskManager(ILoggerFactory? loggerFactory = null, ISettingsService? settings = null)
    {
        MemoryCacheMaintenance.Register(this); MemoryDiagnostics.Register(this);
        _logger = loggerFactory?.CreateLogger<BackgroundTaskManager>(); _settings = settings;
        _maxConcurrency = Math.Clamp(settings?.Get("FileTaskConcurrency", 2) ?? 2, 1, 4);
    }

    public async Task<T> RunAsync<T>(FileTaskRequest request, Func<FileTaskContext, Task<T>> execute,
        CancellationToken cancellationToken = default)
    {
        var features = FeatureAccess.ForRequest(request);
        FeatureAccess.Require(features);
        if (FileTaskContext.Current is { } parent) return await execute(parent);
        cancellationToken.ThrowIfCancellationRequested();
        var info = new BackgroundTaskInfo { Kind = request.Kind, Label = request.Label,
            State = BackgroundTaskState.Waiting, IsQueuedFileTask = true, Request = request,
            OriginId = request.OriginId ?? FileTaskOrigin.Current, CanRetry = request.AllowRetry, TotalItems = request.Sources.Count };
        Entry? entry = null;
        var context = new FileTaskContext(info, () => PauseAtCheckpointAsync(entry!), RaiseTasksChanged, features);
        entry = new Entry { Info = info, Request = request, Context = context,
            Execute = async () => await context.ExecuteAsync(execute) };
        lock (_lock)
        {
            if (_stopping) throw new InvalidOperationException(LocalizationText.Get("应用正在退出，无法添加任务。"));
            _tasks.Add(info); _queue.Add(entry);
            entry.Registration = cancellationToken.Register(() => CancelTask(info.Id));
        }
        if (request.Operation != null) OperationQueued?.Invoke(info);
        foreach (var path in request.Sources.Concat(request.Destination is { } dest ? [dest] : Array.Empty<string>()))
        {
            if (info.Cts.IsCancellationRequested) break;
            entry.Paths.Add(Normalize(path));
        }
        lock (_lock) { entry.PathsReady = true; Schedule(); }
        RaiseTasksChanged();
        return (T)(await entry.Completion.Task)!;
    }

    // The scheduler owns execution slots. Paused operations retain their path claims.
    private void Schedule()
    {
        if (_stopping) return;
        foreach (var entry in _queue.Where(e => e.PathsReady && e.Info.State == BackgroundTaskState.Waiting).ToArray())
        {
            if (_queue.Count(e => e.Slot) + _finishing >= _maxConcurrency) break;
            if (_queue.Any(other => other != entry && other.Claimed && Conflicts(other, entry))) continue;
            entry.Slot = entry.Claimed = true;
            entry.Info.State = BackgroundTaskState.Running;
            if (entry.Resume is { } resume) { entry.Resume = null; resume.TrySetResult(); }
            else { entry.Executing = true; _ = System.Threading.Tasks.Task.Run(() => ExecuteEntryAsync(entry)); }
        }
    }

    internal static string Normalize(string path)
    {
        if (VirtualPath.IsRemotePath(path)) return path.TrimEnd('/');
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            // Resolve existing parents as well as the leaf, including destinations not created yet.
            var suffix = new Stack<string>(); var existing = full;
            while (!File.Exists(existing) && !Directory.Exists(existing) && Path.GetDirectoryName(existing) is { } parent && parent != existing)
            { suffix.Push(Path.GetFileName(existing)); existing = parent; }
            if (OperatingSystem.IsMacOS()) existing = Platforms.MacOS.MacSandboxNative.RealPath(existing);
            foreach (var part in suffix) existing = Path.Combine(existing, part);
            return existing;
        }
        catch { return Path.GetFullPath(path); }
    }
    internal static bool IsSameOrChildPath(string path, string root)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
            return false;

        if (VirtualPath.IsRemotePath(path) || VirtualPath.IsRemotePath(root))
        {
            if (!VirtualPath.IsRemotePath(path) || !VirtualPath.IsRemotePath(root))
                return false;

            var (pathServer, pathRemote) = VirtualPath.ParseRemotePath(path);
            var (rootServer, rootRemote) = VirtualPath.ParseRemotePath(root);
            if (!string.Equals(pathServer, rootServer, StringComparison.Ordinal))
                return false;

            var normalizedPath = pathRemote == "/" ? "/" : pathRemote.TrimEnd('/');
            var normalizedRoot = rootRemote == "/" ? "/" : rootRemote.TrimEnd('/');
            return string.Equals(normalizedPath, normalizedRoot, StringComparison.Ordinal)
                || normalizedRoot == "/"
                || (normalizedPath.Length > normalizedRoot.Length
                    && normalizedPath[normalizedRoot.Length] == '/'
                    && normalizedPath.StartsWith(normalizedRoot, StringComparison.Ordinal));
        }

        return Platforms.Abstractions.PlatformPath.IsSameOrChild(path, root);
    }

    internal static bool Overlaps(string left, string right)
        => IsSameOrChildPath(left, right) || IsSameOrChildPath(right, left);
    private static bool Conflicts(Entry left, Entry right) => left.Paths.Any(a => right.Paths.Any(b => Overlaps(a, b)));

    private async Task ExecuteEntryAsync(Entry entry)
    {
        object? result = null; Exception? failure = null;
        try { result = await entry.Execute(); }
        catch (Exception ex) { failure = ex; }
        var retainedBytes = entry.Request.AllowRetry && (failure != null || entry.Info.ErrorMessage != null)
            ? entry.Context.EstimateRetainedBytes(FailedRetryByteLimit) : 0;
        Func<Task>? callback = null;
        lock (_lock)
        {
            var info = entry.Info;
            if (failure is OperationCanceledException || info.Cts.IsCancellationRequested)
                info.State = BackgroundTaskState.Cancelled;
            else if (failure != null || info.ErrorMessage != null)
            {
                info.State = failure is IOException or UnauthorizedAccessException or Renci.SshNet.Common.SshException
                    ? BackgroundTaskState.NeedsAttention : BackgroundTaskState.Failed;
                info.ErrorMessage = Shorten(info.ErrorMessage ?? failure?.Message, 4096);
                info.ErrorDetail = Shorten(info.ErrorDetail ?? failure?.ToString(), 8192);
                info.FailedAtUtc = DateTime.UtcNow;
                info.RetainedRetryBytes = retainedBytes;
            }
            else { info.State = BackgroundTaskState.Completed; info.Progress = 100; callback = info.OnCompleted; }
            if (info.State is BackgroundTaskState.Completed or BackgroundTaskState.Cancelled)
            {
                info.CanRetry = false;
                info.OnCompleted = null;
                info.RetryAction = null;
            }
        }
        if (entry.Info.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention)
            RecordFailure(entry.Info, failure);
        if (!entry.Request.AllowRetry || entry.Info.State is BackgroundTaskState.Completed or BackgroundTaskState.Cancelled)
        {
            entry.Info.RetainedRetryBytes = 0;
            entry.Context.ReleaseExecutionState();
        }
        lock (_lock)
        {
            _finishing++;
            entry.Slot = entry.Claimed = entry.Executing = false;
            entry.Resume = null;
            entry.Registration.Unregister();
            if (!entry.Request.AllowRetry || entry.Info.State is BackgroundTaskState.Completed or BackgroundTaskState.Cancelled)
                _queue.Remove(entry);
            TrimCompletedTasks();
        }
        TrimFailedTasks(DateTime.UtcNow);
        lock (_lock)
        {
            _finishing--;
            if (failure != null) entry.Completion.TrySetException(failure);
            else entry.Completion.TrySetResult(result);
            Schedule();
        }
        MemoryDiagnostics.Record("task.finished", new DiagnosticTaskFinished(entry.Info.Kind.ToString(),
                entry.Info.State.ToString(), failure?.GetType().Name, entry.Info.TotalItems, retainedBytes,
                entry.Info.CanRetry));
        RaiseTasksChanged();
        if (callback != null) await InvokeCallbackAsync(callback);
    }

    private static void RecordFailure(BackgroundTaskInfo task, Exception? failure = null)
    {
        if (MemoryDiagnostics.IsEnabled)
        {
            var detail = new DiagnosticTaskFailure(task.Id, task.Kind.ToString(),
                Operation: Shorten(task.Label, 128),
                TargetDirectory: Shorten(task.Request?.Destination, 1024),
                CurrentFile: Shorten(task.CurrentFile, 512),
                Exception: Shorten(failure?.GetType().FullName, 256),
                HResult: failure?.HResult,
                NativeErrorCode: failure?.GetBaseException() is System.ComponentModel.Win32Exception nativeError
                    ? nativeError.NativeErrorCode : null,
                Message: Shorten(task.ErrorMessage, 1024),
                Detail: Shorten(task.ErrorDetail, 4096),
                DetailTruncated: task.ErrorDetail?.Length > 4096);
            MemoryDiagnostics.Record(task.Kind == BackgroundTaskKind.Create ? "task.create_failed" : "task.failed", detail);
        }
    }

    private async Task PauseAtCheckpointAsync(Entry entry)
    {
        Task? wait = null;
        var notify = false;
        lock (_lock)
        {
            if (entry.Info.State == BackgroundTaskState.Pausing)
            {
                entry.Info.State = BackgroundTaskState.Paused;
                entry.Slot = false;
                entry.Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = entry.Resume.Task;
                notify = true;
                Schedule();
            }
            else if (entry.Info.State == BackgroundTaskState.Paused && entry.Resume != null)
            {
                wait = entry.Resume.Task;
            }
        }
        if (notify) RaiseTasksChanged();
        if (wait != null) await wait.WaitAsync(entry.Info.Cts.Token);
    }

    public void PauseTask(string taskId)
    {
        lock (_lock)
        {
            var entry = _queue.Find(e => e.Info.Id == taskId);
            if (entry == null) return;
            if (entry.Info.State == BackgroundTaskState.Running) entry.Info.State = BackgroundTaskState.Pausing;
            else if (entry.Info.State == BackgroundTaskState.Waiting) entry.Info.State = BackgroundTaskState.Paused;
        }
        RaiseTasksChanged();
    }
    public void ResumeTask(string taskId)
    {
        lock (_lock)
        {
            var entry = _queue.Find(e => e.Info.Id == taskId);
            if (entry?.Info.State == BackgroundTaskState.Pausing) entry.Info.State = BackgroundTaskState.Running;
            else if (entry?.Info.State == BackgroundTaskState.Paused) { entry.Info.State = BackgroundTaskState.Waiting; Schedule(); }
        }
        RaiseTasksChanged();
    }
    public void MoveTask(string taskId, int direction)
    {
        lock (_lock)
        {
            var index = _queue.FindIndex(e => e.Info.Id == taskId && e.Info.State == BackgroundTaskState.Waiting);
            if (index < 0 || direction == 0) return;
            var next = index + Math.Sign(direction);
            while (next >= 0 && next < _queue.Count && _queue[next].Info.State != BackgroundTaskState.Waiting) next += Math.Sign(direction);
            if (next < 0 || next >= _queue.Count || next == index) return;
            (_queue[index], _queue[next]) = (_queue[next], _queue[index]);
            var ordered = _queue.Select(e => e.Info).ToList();
            _tasks.Sort((a, b) => ordered.IndexOf(a).CompareTo(ordered.IndexOf(b)));
        }
        RaiseTasksChanged();
    }
    public Task WaitForCompletionAsync(string taskId)
    {
        lock (_lock)
        {
            if (_queue.Find(e => e.Info.Id == taskId) is { } entry)
                return entry.Completion.Task;
            if (_legacyRetries.TryGetValue(taskId, out var retry))
                return retry;
            return System.Threading.Tasks.Task.CompletedTask;
        }
    }
    public async Task ShutdownAsync()
    {
        Task[] pending;
        lock (_lock) { _stopping = true; pending = _queue.Select(e => e.Completion.Task).Concat(_legacyRetries.Values).ToArray(); }
        foreach (var task in Tasks.Where(t => t.IsActive)) CancelTask(task.Id);
        try { await System.Threading.Tasks.Task.WhenAll(pending); } catch { /* Each operation retains its own outcome. */ }
        foreach (var entry in _queue.ToArray()) entry.Context.ReleaseExecutionState();
    }

    public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null)
        => AddTask(label, BackgroundTaskKind.Generic, onCompleted);
    public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null)
    {
        if (FileTaskContext.Current is { } current) return current.Task;
        var task = new BackgroundTaskInfo { Label = label, Kind = kind, OriginId = FileTaskOrigin.Current,
            OnCompleted = onCompleted, RetryAction = retryAction, CanRetry = retryAction != null };
        var replaced = _retryingLegacyTask.Value;
        lock (_lock)
        {
            if (_stopping) throw new InvalidOperationException("Application is stopping");
            if (replaced != null && !ReferenceEquals(replaced, task) && replaced.State == BackgroundTaskState.Running && _tasks.Remove(replaced))
            {
                replaced.State = BackgroundTaskState.Cancelled;
                replaced.CanCancel = false;
                replaced.CanRetry = false;
                replaced.OnCompleted = null;
                replaced.RetryAction = null;
            }
            _tasks.Add(task);
        }
        RaiseTasksChanged(); return task;
    }
    public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null)
    {
        lock (_lock)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null || task.IsTerminal && task.IsQueuedFileTask) return;
            task.Progress = Math.Clamp(progress, 0, 100); task.CurrentFile = currentFile;
            if (!string.IsNullOrWhiteSpace(label)) task.Label = label;
        }
        RaiseTasksChanged();
    }
    public void CompleteTask(string taskId)
    {
        Func<Task>? callback;
        lock (_lock)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null || task.IsQueuedFileTask || task.IsTerminal) return;
            task.State = BackgroundTaskState.Completed; task.Progress = 100; callback = task.OnCompleted;
            task.OnCompleted = null; task.RetryAction = null; task.CanRetry = false;
            TrimCompletedTasks();
        }
        RaiseTasksChanged(); if (callback != null) _ = InvokeCallbackAsync(callback);
    }
    public void FailTask(string taskId, string error, string? errorDetail = null)
    {
        lock (_lock)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null || task.IsTerminal) return;
            task.ErrorMessage = Shorten(error, 4096); task.ErrorDetail = Shorten(errorDetail, 8192);
            if (!task.IsQueuedFileTask)
            {
                task.State = BackgroundTaskState.Failed; task.CanRetry = task.RetryAction != null;
                task.FailedAtUtc = DateTime.UtcNow;
                RecordFailure(task);
            }
        }
        TrimFailedTasks(DateTime.UtcNow, deferCleanup: true);
        RaiseTasksChanged();
    }
    public void CancelTask(string taskId)
    {
        CancellationTokenSource? cts;
        FileTaskContext? release = null;
        lock (_lock)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null || task.IsTerminal || !task.CanCancel) return;
            cts = task.Cts;
            var entry = _queue.Find(e => e.Info == task);
            task.State = entry?.Executing == true ? BackgroundTaskState.Cancelling : BackgroundTaskState.Cancelled;
            if (entry != null && !entry.Executing)
            {
                entry.Claimed = entry.Slot = false; entry.Registration.Unregister();
                entry.Completion.TrySetCanceled(); _queue.Remove(entry); release = entry.Context;
                task.OnCompleted = null; task.RetryAction = null; task.CanRetry = false;
            }
            if (entry == null) { task.OnCompleted = null; task.RetryAction = null; task.CanRetry = false; }
        }
        cts.Cancel();
        release?.ReleaseExecutionState();
        if (release != null) release.Task.RetainedRetryBytes = 0;
        lock (_lock) { TrimCompletedTasks(); Schedule(); }
        RaiseTasksChanged();
    }
    public void RetryTask(string taskId)
    {
        Func<Task>? legacy = null;
        BackgroundTaskInfo? legacyTask = null;
        TaskCompletionSource? legacyCompletion = null;
        lock (_lock)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null || task.State is not (BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention) || !task.CanRetry || _stopping) return;
            var entry = _queue.Find(e => e.Info == task);
            if (entry != null && (entry.Executing || !entry.Completion.Task.IsCompleted)) return;
            if (entry == null && task.RetryAction == null) return;
            if (task.Request is { } retryRequest && !FeatureAccess.TryUse(FeatureAccess.ForRequest(retryRequest))) return;
            task.ErrorMessage = task.ErrorDetail = task.RevealPath = null;
            if (task.Request?.Operation is { FinderRunning: true } display)
            {
                display.FinderRunning = false;
                task.CanCancel = true;
            }
            task.FailedAtUtc = null; task.RetainedRetryBytes = 0;
            if (entry != null)
            {
                entry.Completion = NewCompletion();
                // Manual retries can outlive the original caller; observe their exceptions too.
                _ = entry.Completion.Task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                task.State = BackgroundTaskState.Waiting; Schedule();
            }
            else
            {
                task.State = BackgroundTaskState.Running;
                task.Progress = 0;
                task.CanRetry = false;
                legacy = task.RetryAction;
                legacyTask = task;
                legacyCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _legacyRetries[task.Id] = legacyCompletion.Task;
            }
        }
        RaiseTasksChanged();
        if (legacy != null && legacyTask != null && legacyCompletion != null)
            _ = InvokeLegacyRetryAsync(legacyTask, legacy, legacyCompletion);
    }

    private async Task InvokeLegacyRetryAsync(BackgroundTaskInfo task, Func<Task> retryAction, TaskCompletionSource completion)
    {
        var previous = _retryingLegacyTask.Value;
        _retryingLegacyTask.Value = task;
        try
        {
            await retryAction();
            if (IsRunningLegacyTask(task))
                CompleteTask(task.Id);
        }
        catch (OperationCanceledException)
        {
            CancelLegacyRetryIfStillRunning(task);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Background task retry failed");
            if (IsRunningLegacyTask(task))
                FailTask(task.Id, ex.Message, ex.ToString());
        }
        finally
        {
            _retryingLegacyTask.Value = previous;
            lock (_lock)
            {
                if (_legacyRetries.TryGetValue(task.Id, out var current) && ReferenceEquals(current, completion.Task))
                    _legacyRetries.Remove(task.Id);
            }
            completion.TrySetResult();
        }
    }

    private void CancelLegacyRetryIfStillRunning(BackgroundTaskInfo task)
    {
        lock (_lock)
        {
            if (!_tasks.Contains(task) || task.State != BackgroundTaskState.Running)
                return;
            task.State = BackgroundTaskState.Cancelled;
            task.OnCompleted = null;
            task.RetryAction = null;
            task.CanRetry = false;
            TrimCompletedTasks();
        }
        RaiseTasksChanged();
    }

    private bool IsRunningLegacyTask(BackgroundTaskInfo task)
    {
        lock (_lock)
            return _tasks.Contains(task) && task.State == BackgroundTaskState.Running;
    }
    public void MinimizeTask(string taskId) { }
    private void TrimCompletedTasks()
    {
        foreach (var task in _tasks.Where(t => t.State is BackgroundTaskState.Completed or BackgroundTaskState.Cancelled)
                     .Where(t => !_queue.Any(e => e.Info == t && e.Executing))
                     .SkipLast(CompletedTaskLimit).ToArray())
        {
            _tasks.Remove(task);
        }
        foreach (var task in _tasks.Where(t => t.State is BackgroundTaskState.Completed or BackgroundTaskState.Cancelled)
                     .Where(t => !_queue.Any(e => e.Info == t && e.Executing))) CompactSummary(task);
    }
    public void TrimMemory(DateTime unusedBefore)
    {
        if (Interlocked.Exchange(ref _maintenancePending, 1) != 0) return;
        // Cleanup can touch owned temporary files or a disconnected remote server.
        // Never perform that work on the UI/maintenance dispatcher.
        using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { TrimFailedTasks(DateTime.UtcNow); }
            finally { Volatile.Write(ref _maintenancePending, 0); }
        });
    }

    internal void TrimFailedTasks(DateTime now, bool deferCleanup = false)
    {
        var release = new List<FileTaskContext>();
        var evicted = 0;
        lock (_lock)
        {
            var failures = _tasks.Where(t => t.State is BackgroundTaskState.Failed or BackgroundTaskState.NeedsAttention)
                .Where(t => !_queue.Any(e => e.Info == t && e.Executing)).OrderByDescending(t => t.FailedAtUtc).ToArray();
            long bytes = 0;
            var kept = 0;
            foreach (var task in failures)
            {
                if (task.CanRetry && kept < FailedRetryLimit && bytes + task.RetainedRetryBytes <= FailedRetryByteLimit
                    && task.FailedAtUtc is { } failed && now - failed < FailedRetryLifetime)
                { kept++; bytes += task.RetainedRetryBytes; continue; }
                var entry = _queue.Find(e => e.Info == task);
                if (entry == null && !task.CanRetry)
                {
                    task.OnCompleted = null; task.RetryAction = null;
                    CompactSummary(task);
                    continue;
                }
                if (entry != null)
                {
                    _queue.Remove(entry); entry.Registration.Unregister();
                    release.Add(entry.Context);
                }
                task.CanRetry = false; task.CanCancel = false;
                task.RetryAction = null; task.OnCompleted = null;
                task.RetainedRetryBytes = 0;
                task.State = BackgroundTaskState.Failed;
                task.ErrorDetail = Shorten(task.ErrorDetail ?? task.ErrorMessage, 4096) + "\n" + LocalizationText.Get("task.retry_state_released");
                CompactSummary(task);
                evicted++;
            }
            foreach (var old in failures.Where(t => !t.CanRetry).Skip(CompletedTaskLimit)) _tasks.Remove(old);
        }
        if (release.Count > 0)
        {
            Interlocked.Add(ref _releasingContexts, release.Count);
            void Release()
            {
                try { foreach (var context in release) context.ReleaseExecutionState(); }
                finally { Interlocked.Add(ref _releasingContexts, -release.Count); }
            }
            if (deferCleanup)
            {
                using var flow = ExecutionContext.IsFlowSuppressed() ? default : ExecutionContext.SuppressFlow();
                _ = System.Threading.Tasks.Task.Run(Release);
            }
            else Release();
        }
        if (evicted > 0)
        {
            MemoryDiagnostics.Record("task.retry_state_released", new DiagnosticRetryStateReleased(evicted,
                                                                      FailedRetryLimit, FailedRetryByteLimit));
            RaiseTasksChanged();
        }
    }

    private static string? Shorten(string? value, int length) => value?.Length > length ? value[..length] : value;
    private static void CompactSummary(BackgroundTaskInfo task)
    {
        if (task.HasCompactSummary) return;
        task.HasCompactSummary = true;
        task.Items = task.Items.Take(100).Select(item => new FileTaskItemResult(
            Shorten(item.Source, 4096)!, Shorten(item.Destination, 4096), item.State, Shorten(item.Error, 1024))).ToArray();
        task.Warnings = task.Warnings.Take(20).Select(warning => Shorten(warning, 1024)!).ToArray();
        task.ErrorMessage = Shorten(task.ErrorMessage, 4096);
        task.CurrentFile = Shorten(task.CurrentFile, 4096)!;
        task.Label = Shorten(task.Label, 1024)!;
        if (task.Request is { } request) task.Request = request with {
            Sources = request.Sources.Count == 1 ? [Shorten(request.Sources[0], 4096)!] : [], Label = task.Label,
            Destination = Shorten(request.Destination, 4096),
            DisplayName = Shorten(request.DisplayName ?? (request.Sources.Count > 1 ? LocalizationText.Get("{0} 项", request.Sources.Count) : null), 1024) };
    }

    public void RemoveTask(string taskId)
    {
        FileTaskContext? context = null;
        BackgroundTaskInfo? removed = null;
        lock (_lock)
        {
            var task = _tasks.Find(t => t.Id == taskId);
            if (task == null || !task.IsTerminal && task.State != BackgroundTaskState.NeedsAttention) return;
            if (_queue.Any(e => e.Info == task && e.Executing)) return;
            context = _queue.Find(e => e.Info == task)?.Context;
            _tasks.Remove(task); _queue.RemoveAll(e => e.Info == task); removed = task;
        }
        if (removed != null)
            _ = System.Threading.Tasks.Task.Run(() => { context?.ReleaseExecutionState(); removed.Cts.Dispose(); });
        RaiseTasksChanged();
    }
    private async Task InvokeCallbackAsync(Func<Task> action)
    { try { await action(); } catch (Exception ex) { _logger?.LogWarning(ex, "Background task callback failed"); } }
    private void RaiseTasksChanged()
    {
        foreach (var handler in TasksChanged?.GetInvocationList() ?? [])
            try { ((Action)handler)(); } catch (Exception ex) { _logger?.LogWarning(ex, "Background task subscriber failed"); }
    }
}
