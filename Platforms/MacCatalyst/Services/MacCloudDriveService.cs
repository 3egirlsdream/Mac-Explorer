using System.Collections.Concurrent;
using Avalonia.Threading;
using MacExplorer.Models;
using MacExplorer.Platforms.Abstractions;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.MacCatalyst.Services;

/// <summary>
/// macOS iCloud Drive coordinator for dataless (<c>SF_DATALESS</c>) files.
/// Only reports progress/state through <see cref="IBackgroundTaskManager"/>; never writes
/// status bar text, toasts, or dialogs.
/// </summary>
public sealed class MacCloudDriveService : ICloudDriveService, IDisposable
{
    internal interface IBackend
    {
        string? ICloudDrivePath { get; }
        bool IsDataless(string path);
        string? StartDownload(string path);
        string? Evict(string path);
        (int State, string? Error) GetDownloadState(string path);
        void EnsureAccess(string path);
    }

    private sealed class NativeBackend : IBackend
    {
        private readonly Lazy<string?> _drivePath = new(() =>
        {
            var raw = MacSandboxNative.ICloudDrivePath();
            return string.IsNullOrWhiteSpace(raw) ? null : Path.TrimEndingDirectorySeparator(raw);
        });

        public string? ICloudDrivePath => _drivePath.Value;
        public bool IsDataless(string path) => MacSandboxNative.IsDataless(path);
        public string? StartDownload(string path) => MacSandboxNative.StartCloudDownload(path);
        public string? Evict(string path) => MacSandboxNative.EvictCloudItem(path);
        public (int State, string? Error) GetDownloadState(string path) => MacSandboxNative.GetCloudDownloadState(path);
        public void EnsureAccess(string path) => DirectoryAccess.Current.EnsureAccess(path);
    }

    private sealed class DownloadSession
    {
        public required string NormalizedPath { get; init; }
        public required BackgroundTaskInfo TaskInfo { get; init; }
        public required TaskCompletionSource<bool> Completion { get; init; }
        public required SemaphoreSlim WakeSignal { get; init; }
        public readonly List<Func<Task>> ReadyCallbacks = [];
        public readonly object Sync = new();
    }

    private readonly IBackend _backend;
    private readonly IBackgroundTaskManager? _tasks;
    private readonly IThumbnailService? _thumbnails;
    private readonly ConcurrentDictionary<string, DownloadSession> _active = new(StringComparer.Ordinal);
    private readonly Action<Action> _dispatchToUi;
    private readonly int[] _pollDelaysMs;
    private bool _disposed;

    public MacCloudDriveService(
        IBackgroundTaskManager? tasks = null,
        IThumbnailService? thumbnails = null)
        : this(new NativeBackend(), tasks, thumbnails,
            action => Dispatcher.UIThread.Post(action), [350, 600, 1000, 1500])
    {
    }

    internal MacCloudDriveService(
        IBackend backend,
        IBackgroundTaskManager? tasks = null,
        IThumbnailService? thumbnails = null,
        Action<Action>? dispatchToUi = null,
        int[]? pollDelaysMs = null)
    {
        _backend = backend;
        _tasks = tasks;
        _thumbnails = thumbnails;
        _dispatchToUi = dispatchToUi ?? (action => action());
        _pollDelaysMs = pollDelaysMs is { Length: > 0 } ? pollDelaysMs : [350, 600, 1000, 1500];
    }

    public bool IsSupported => OperatingSystem.IsMacOS() || _backend is not NativeBackend;
    public string? ICloudDrivePath => _backend.ICloudDrivePath;

    public event Action<string, CloudItemState>? ItemStateChanged;

    public bool IsInICloudDrive(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || ICloudDrivePath is not { Length: > 0 } root) return false;
        var normPath = Normalize(path);
        var normRoot = Normalize(root);
        if (PlatformPath.IsSameOrChild(normPath, normRoot)) return true;
        var mobileDocs = Path.GetDirectoryName(normRoot);
        return !string.IsNullOrWhiteSpace(mobileDocs) && PlatformPath.IsSameOrChild(normPath, Normalize(mobileDocs));
    }

    public bool IsCloudOnly(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return _backend.IsDataless(path);
    }

    public bool IsDownloading(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        return _active.ContainsKey(Normalize(path));
    }

    /// <summary>
    /// Option B policy:
    /// - While downloading: block every operation on the file (cancellation happens only in background tasks).
    /// - While static cloud-only: allow metadata-only operations (delete, cut mark, same-volume move, rename);
    ///   block content-reading operations (open, preview, archive browse, edit, compress, copy, cross-volume move).
    /// </summary>
    public bool ShouldBlockAction(FileSystemEntry entry, CloudFileAction action)
    {
        if (entry.IsDirectory) return false;
        if (entry.IsCloudDownloading || IsDownloading(entry.FullPath))
            return true;
        if (!entry.IsCloudOnly && !IsCloudOnly(entry.FullPath))
            return false;

        return action is CloudFileAction.Open
            or CloudFileAction.OpenWith
            or CloudFileAction.ArchiveBrowse
            or CloudFileAction.QuickLook
            or CloudFileAction.Preview
            or CloudFileAction.Edit
            or CloudFileAction.Compress
            or CloudFileAction.Copy
            or CloudFileAction.CrossVolumeMove;
    }

    public Task<bool> EnsureDownloadedAsync(string path, Func<Task>? onReady = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return Task.FromResult(false);
        var normalized = Normalize(path);

        if (_active.TryGetValue(normalized, out var existing))
        {
            if (onReady != null)
            {
                lock (existing.Sync)
                {
                    if (!existing.Completion.Task.IsCompleted)
                        existing.ReadyCallbacks.Add(onReady);
                }
            }
            return existing.Completion.Task;
        }

        if (!_backend.IsDataless(normalized))
        {
            NotifyState(normalized, CloudItemState.Local);
            if (onReady != null)
                _dispatchToUi(() => _ = RunReadySafelyAsync(onReady));
            return Task.FromResult(true);
        }

        _backend.EnsureAccess(normalized);

        var fileName = Path.GetFileName(normalized);
        var label = LocalizationText.Get("tasks.action.icloud_download", fileName);
        var taskInfo = _tasks?.AddTask(label, BackgroundTaskKind.CloudDownload) ?? new BackgroundTaskInfo
        {
            Kind = BackgroundTaskKind.CloudDownload,
            Label = label,
            State = BackgroundTaskState.Running,
            CanCancel = true
        };
        taskInfo.IsIndeterminate = true;
        taskInfo.CanRetry = false;
        taskInfo.CurrentFile = normalized;

        var session = new DownloadSession
        {
            NormalizedPath = normalized,
            TaskInfo = taskInfo,
            Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
            WakeSignal = new SemaphoreSlim(0, 1)
        };
        if (onReady != null)
            session.ReadyCallbacks.Add(onReady);

        if (!_active.TryAdd(normalized, session))
        {
            _tasks?.RemoveTask(taskInfo.Id);
            return EnsureDownloadedAsync(normalized, onReady, ct);
        }

        NotifyState(normalized, CloudItemState.Downloading);
        _ = Task.Run(() => MonitorDownloadAsync(session, ct));
        return session.Completion.Task;
    }

    public async Task EvictAsync(string path, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var normalized = Normalize(path);
        if (_active.ContainsKey(normalized)) return;

        await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            _backend.EnsureAccess(normalized);
            var error = _backend.Evict(normalized);
            if (error != null)
                throw new IOException(error);
        }, ct).ConfigureAwait(false);

        _thumbnails?.EvictFromCache(normalized);
        var state = _backend.IsDataless(normalized) ? CloudItemState.CloudOnly : CloudItemState.Local;
        NotifyState(normalized, state);
    }

    private async Task MonitorDownloadAsync(DownloadSession session, CancellationToken callerCt)
    {
        var path = session.NormalizedPath;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.TaskInfo.Cts.Token, callerCt);
        var token = linked.Token;
        var succeeded = false;
        string? failure = null;
        var consecutiveUnavailable = 0;

        try
        {
            var startError = _backend.StartDownload(path);
            if (startError != null)
            {
                // Re-check once in case the file became local right before startDownloading ran.
                var (immediateState, _) = _backend.GetDownloadState(path);
                if (immediateState == 0)
                {
                    succeeded = true;
                    return;
                }
                failure = startError;
                return;
            }

            var attempt = 0;
            while (!token.IsCancellationRequested)
            {
                var (state, error) = _backend.GetDownloadState(path);
                switch (state)
                {
                    case 0: // Local
                        succeeded = true;
                        return;
                    case 3: // Error
                        failure = string.IsNullOrWhiteSpace(error)
                            ? LocalizationText.Get("icloud.download_failed")
                            : error;
                        return;
                    case -1: // Unavailable
                        consecutiveUnavailable++;
                        if (consecutiveUnavailable >= 3)
                        {
                            failure = LocalizationText.Get("icloud.file_unavailable");
                            return;
                        }
                        break;
                    default:
                        consecutiveUnavailable = 0;
                        break;
                }

                var delayMs = _pollDelaysMs[Math.Min(attempt, _pollDelaysMs.Length - 1)];
                attempt++;
                try
                {
                    await session.WakeSignal.WaitAsync(delayMs, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by background task panel or shutdown.
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }
        finally
        {
            _active.TryRemove(path, out _);
            var isCancelled = !succeeded && failure == null && token.IsCancellationRequested;

            if (succeeded)
            {
                _thumbnails?.EvictFromCache(path);
                _tasks?.CompleteTask(session.TaskInfo.Id);
                NotifyState(path, CloudItemState.Local);
                Func<Task>[] callbacks;
                lock (session.Sync)
                {
                    callbacks = session.ReadyCallbacks.ToArray();
                    session.ReadyCallbacks.Clear();
                }
                foreach (var callback in callbacks)
                    _dispatchToUi(() => _ = RunReadySafelyAsync(callback));
                session.Completion.TrySetResult(true);
            }
            else if (isCancelled)
            {
                // Ensure the task shows Cancelled if callerCt triggered rather than task panel cancel.
                if (session.TaskInfo.State is not BackgroundTaskState.Cancelled and not BackgroundTaskState.Cancelling)
                    _tasks?.CancelTask(session.TaskInfo.Id);
                var currentState = _backend.IsDataless(path) ? CloudItemState.CloudOnly : CloudItemState.Local;
                NotifyState(path, currentState);
                session.Completion.TrySetResult(false);
            }
            else
            {
                _tasks?.FailTask(session.TaskInfo.Id, failure ?? LocalizationText.Get("icloud.download_failed"));
                var currentState = _backend.IsDataless(path) ? CloudItemState.CloudOnly : CloudItemState.Error;
                NotifyState(path, currentState);
                session.Completion.TrySetResult(false);
            }

            session.WakeSignal.Dispose();
        }
    }

    internal void SignalDirectoryChanged(string changedDirectory)
    {
        if (_active.IsEmpty || string.IsNullOrWhiteSpace(changedDirectory)) return;
        var normDir = Normalize(changedDirectory);
        foreach (var pair in _active)
        {
            var parent = Path.GetDirectoryName(pair.Key);
            if (parent != null && PlatformPath.PathsEqual(Normalize(parent), normDir))
            {
                try { pair.Value.WakeSignal.Release(); }
                catch (SemaphoreFullException) { }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private void NotifyState(string normalizedPath, CloudItemState state)
    {
        var handler = ItemStateChanged;
        if (handler == null) return;
        _dispatchToUi(() => handler(normalizedPath, state));
    }

    private static async Task RunReadySafelyAsync(Func<Task> callback)
    {
        try { await callback().ConfigureAwait(false); }
        catch { /* Failures surface through the normal opener path. */ }
    }

    private static string Normalize(string path)
        => Path.TrimEndingDirectorySeparator(PlatformPath.Normalize(path));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var session in _active.Values)
            session.TaskInfo.Cts.Cancel();
    }
}
