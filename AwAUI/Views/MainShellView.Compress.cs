using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Models;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Views;

public sealed partial class MainShellView
{
    private sealed record PendingCompressRequest(
        FileListViewModel Owner,
        CompressOptions Options,
        string ExpectedPath);

    private readonly List<PendingCompressRequest> _pendingCompressQueue = [];
    private PendingCompressRequest? _activeCompressRequest;
    private CancellationTokenSource? _activeCompressCts;
    private Task _compressLoopTask = Task.CompletedTask;
    private bool _compressLoopRunning;
    private bool _compressPipelineStopped;

    internal Func<CompressOptions, CancellationToken, Task<CompressOptions?>>? ShowCompressDialogOverrideForTests { get; set; }
    internal Action<Action>? CompressUiPostOverrideForTests { get; set; }
    internal Task PendingCompressLoopTaskForTests => _compressLoopTask;
    internal bool HasActiveCompressDialogForTests => _activeCompressRequest != null;
    internal int QueuedCompressCountForTests => _pendingCompressQueue.Count;
    internal void TriggerUnmountForTests() => OnUnmount();
    internal void SyncVisiblePaneTrackingForTests() => SyncVisiblePaneTracking();

    private void OnCompressPaneLayoutUpdated()
    {
        RunOnCompressUiThread(() =>
        {
            if (_compressPipelineStopped || IsClosingForSession || App.IsShuttingDown)
                return;
            SyncVisiblePaneTracking();
        });
    }

    private void ResumePendingCompressPipelineAndSync()
    {
        RunOnCompressUiThread(() =>
        {
            if (IsClosingForSession || App.IsShuttingDown)
                return;
            _compressPipelineStopped = false;
            SyncPendingCompressForVisiblePanesCore();
        });
    }

    private void SyncPendingCompressForVisiblePanes()
    {
        RunOnCompressUiThread(SyncPendingCompressForVisiblePanesCore);
    }

    private void SyncPendingCompressForVisiblePanesCore()
    {
        PruneUnownedCompressRequestsCore();
        if (_compressPipelineStopped || IsClosingForSession || App.IsShuttingDown)
            return;

        var active = _trackedFileList ?? _vm.FileList;
        if (active != null && IsOwnedCompressFileList(active))
            SyncPendingCompressForOwnerCore(active);

        for (var i = 0; i < _vm.VisiblePanes.Count; i++)
        {
            var paneFl = _vm.VisiblePanes[i].FileList;
            if (ReferenceEquals(paneFl, active))
                continue;
            if (IsOwnedCompressFileList(paneFl))
                SyncPendingCompressForOwnerCore(paneFl);
        }
    }

    private void OnPendingCompressPropertyChanged(FileListViewModel owner)
    {
        RunOnCompressUiThread(() => SyncPendingCompressForOwnerCore(owner));
    }

    private void SyncPendingCompressForOwnerCore(FileListViewModel owner)
    {
        if (!IsOwnedCompressFileList(owner))
        {
            CancelPendingCompressForOwnerCore(owner);
            return;
        }

        if (_compressPipelineStopped || IsClosingForSession || App.IsShuttingDown || owner.IsBrowseOnly)
        {
            if (!owner.IsCompressDialogVisible || owner.PendingCompressOptions == null)
                CancelPendingCompressForOwnerCore(owner);
            return;
        }

        var options = owner.PendingCompressOptions;
        if (!owner.IsCompressDialogVisible || options == null)
        {
            RemoveQueuedCompressRequestsForOwnerCore(owner, cancelOriginal: false);
            if (_activeCompressRequest is { } active && ReferenceEquals(active.Owner, owner))
                CancelActiveCompressDialogCore();
            return;
        }

        var currentPath = owner.CurrentPath ?? string.Empty;
        if (_activeCompressRequest is { } currentActive && ReferenceEquals(currentActive.Owner, owner))
        {
            if (ReferenceEquals(currentActive.Options, options))
            {
                if (!SameCompressPath(currentPath, currentActive.ExpectedPath))
                    CancelActiveCompressDialogCore();
                return;
            }

            // A newer compress request replaced the active one for the same owner.
            CancelActiveCompressDialogCore();
        }

        for (var i = _pendingCompressQueue.Count - 1; i >= 0; i--)
        {
            var queued = _pendingCompressQueue[i];
            if (!ReferenceEquals(queued.Owner, owner))
                continue;

            if (ReferenceEquals(queued.Options, options))
            {
                if (!SameCompressPath(currentPath, queued.ExpectedPath))
                {
                    _pendingCompressQueue.RemoveAt(i);
                    CancelOriginalCompressRequestIfMatching(queued);
                    return;
                }

                EnsureCompressLoopRunningCore();
                return;
            }

            _pendingCompressQueue.RemoveAt(i);
        }

        _pendingCompressQueue.Add(new PendingCompressRequest(owner, options, currentPath));
        EnsureCompressLoopRunningCore();
    }

    private void OnCompressOwnerPathChanged(FileListViewModel owner)
    {
        RunOnCompressUiThread(() =>
        {
            var currentPath = owner.CurrentPath ?? string.Empty;
            for (var i = _pendingCompressQueue.Count - 1; i >= 0; i--)
            {
                var queued = _pendingCompressQueue[i];
                if (!ReferenceEquals(queued.Owner, owner))
                    continue;
                if (SameCompressPath(currentPath, queued.ExpectedPath))
                    continue;

                _pendingCompressQueue.RemoveAt(i);
                CancelOriginalCompressRequestIfMatching(queued);
            }

            if (_activeCompressRequest is { } active
                && ReferenceEquals(active.Owner, owner)
                && !SameCompressPath(currentPath, active.ExpectedPath))
            {
                CancelActiveCompressDialogCore();
                CancelOriginalCompressRequestIfMatching(active);
            }
        });
    }

    private void CancelPendingCompressForOwner(FileListViewModel owner)
    {
        RunOnCompressUiThread(() => CancelPendingCompressForOwnerCore(owner));
    }

    private void CancelPendingCompressForOwnerCore(FileListViewModel owner)
    {
        RemoveQueuedCompressRequestsForOwnerCore(owner, cancelOriginal: true);
        if (_activeCompressRequest is { } active && ReferenceEquals(active.Owner, owner))
        {
            CancelActiveCompressDialogCore();
            CancelOriginalCompressRequestIfMatching(active);
        }
    }

    private void RemoveQueuedCompressRequestsForOwnerCore(FileListViewModel owner, bool cancelOriginal)
    {
        for (var i = _pendingCompressQueue.Count - 1; i >= 0; i--)
        {
            var queued = _pendingCompressQueue[i];
            if (!ReferenceEquals(queued.Owner, owner))
                continue;

            _pendingCompressQueue.RemoveAt(i);
            if (cancelOriginal)
                CancelOriginalCompressRequestIfMatching(queued);
        }
    }

    private void CancelPendingCompressForShellHide()
    {
        RunOnCompressUiThread(CancelAllPendingCompressCore);
    }

    private void StopPendingCompressPipeline(bool markStopped)
    {
        RunOnCompressUiThread(() =>
        {
            if (markStopped)
                _compressPipelineStopped = true;
            CancelAllPendingCompressCore();
        });
    }

    private void CancelAllPendingCompressCore()
    {
        if (_pendingCompressQueue.Count > 0)
        {
            var queued = _pendingCompressQueue.ToArray();
            _pendingCompressQueue.Clear();
            for (var i = 0; i < queued.Length; i++)
                CancelOriginalCompressRequestIfMatching(queued[i]);
        }

        if (_activeCompressRequest is { } active)
        {
            CancelActiveCompressDialogCore();
            CancelOriginalCompressRequestIfMatching(active);
        }
    }

    private void PruneUnownedCompressRequestsCore()
    {
        for (var i = _pendingCompressQueue.Count - 1; i >= 0; i--)
        {
            var queued = _pendingCompressQueue[i];
            if (IsOwnedCompressFileList(queued.Owner))
                continue;

            _pendingCompressQueue.RemoveAt(i);
            CancelOriginalCompressRequestIfMatching(queued);
        }

        if (_activeCompressRequest is { } active && !IsOwnedCompressFileList(active.Owner))
        {
            CancelActiveCompressDialogCore();
            CancelOriginalCompressRequestIfMatching(active);
        }
    }

    private void CancelActiveCompressDialogCore()
    {
        var cts = _activeCompressCts;
        if (cts == null)
            return;
        try
        {
            if (!cts.IsCancellationRequested)
                cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void EnsureCompressLoopRunningCore()
    {
        if (_compressLoopRunning || _compressPipelineStopped || IsClosingForSession || App.IsShuttingDown)
            return;
        if (_pendingCompressQueue.Count == 0)
            return;

        _compressLoopRunning = true;
        _compressLoopTask = RunPendingCompressLoopAsync();
    }

    private bool TryDequeueNextValidCompressRequestCore([NotNullWhen(true)] out PendingCompressRequest? request)
    {
        while (_pendingCompressQueue.Count > 0)
        {
            var candidate = _pendingCompressQueue[0];
            _pendingCompressQueue.RemoveAt(0);
            if (IsRequestStillCurrentCore(candidate))
            {
                request = candidate;
                return true;
            }

            CancelOriginalCompressRequestIfMatching(candidate);
        }

        request = null;
        return false;
    }

    private async Task RunPendingCompressLoopAsync()
    {
        var loopExitedCleanly = false;
        try
        {
            while (true)
            {
                PendingCompressRequest? request = null;
                CancellationTokenSource? cts = null;
                Task<CompressOptions?>? dialogTask = null;
                var stopLoop = false;

                await InvokeOnCompressUiThreadAsync(() =>
                {
                    if (_compressPipelineStopped || IsClosingForSession || App.IsShuttingDown
                        || !TryDequeueNextValidCompressRequestCore(out var next))
                    {
                        _compressLoopRunning = false;
                        loopExitedCleanly = true;
                        stopLoop = true;
                        return;
                    }

                    var nextCts = new CancellationTokenSource();
                    _activeCompressRequest = next;
                    _activeCompressCts = nextCts;

                    try
                    {
                        dialogTask = ShowCompressDialogAsync(next.Options, nextCts.Token);
                        request = next;
                        cts = nextCts;
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Failed to open pending compress dialog: {ex}");
                        if (ReferenceEquals(_activeCompressCts, nextCts))
                            _activeCompressCts = null;
                        if (ReferenceEquals(_activeCompressRequest, next))
                            _activeCompressRequest = null;
                        nextCts.Dispose();
                        CancelOriginalCompressRequestIfMatching(next);
                    }
                }).ConfigureAwait(false);

                if (stopLoop)
                    return;
                if (request == null || cts == null || dialogTask == null)
                    continue;

                CompressOptions? result = null;
                try
                {
                    result = await dialogTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    result = null;
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Pending compress dialog failed: {ex}");
                    result = null;
                }

                var completedRequest = request;
                var completedCts = cts;
                var completedResult = result;

                await InvokeOnCompressUiThreadAsync(() =>
                {
                    var wasCancelled = completedCts.IsCancellationRequested;
                    if (ReferenceEquals(_activeCompressCts, completedCts))
                        _activeCompressCts = null;
                    if (ReferenceEquals(_activeCompressRequest, completedRequest))
                        _activeCompressRequest = null;

                    completedCts.Dispose();

                    if (completedResult != null
                        && !wasCancelled
                        && IsRequestStillCurrentCore(completedRequest))
                    {
                        completedRequest.Owner.ConfirmCompress(completedResult);
                    }
                    else
                    {
                        CancelOriginalCompressRequestIfMatching(completedRequest);
                    }
                }).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!loopExitedCleanly)
            {
                try
                {
                    await InvokeOnCompressUiThreadAsync(() =>
                    {
                        _compressLoopRunning = false;
                        if (!_compressPipelineStopped
                            && !IsClosingForSession
                            && !App.IsShuttingDown
                            && _pendingCompressQueue.Count > 0)
                        {
                            EnsureCompressLoopRunningCore();
                        }
                    }).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Pending compress loop cleanup failed: {ex}");
                }
            }
        }
    }

    private Task<CompressOptions?> ShowCompressDialogAsync(CompressOptions options, CancellationToken ct)
        => ShowCompressDialogOverrideForTests is { } showOverride
            ? showOverride(options, ct)
            : AwCompressDialog.ShowDialogAsync(options, ct);

    private bool IsOwnedCompressFileList(FileListViewModel? owner)
    {
        if (owner == null || owner.IsDisposed)
            return false;
        for (var i = 0; i < _vm.Tabs.Count; i++)
        {
            if (ReferenceEquals(_vm.Tabs[i].FileList, owner))
                return true;
        }
        return false;
    }

    private bool IsRequestStillCurrentCore(PendingCompressRequest request)
    {
        if (_compressPipelineStopped || IsClosingForSession || App.IsShuttingDown)
            return false;
        var owner = request.Owner;
        if (!IsOwnedCompressFileList(owner) || owner.IsBrowseOnly)
            return false;
        if (!owner.IsCompressDialogVisible || !ReferenceEquals(owner.PendingCompressOptions, request.Options))
            return false;
        return SameCompressPath(owner.CurrentPath, request.ExpectedPath);
    }

    private static void CancelOriginalCompressRequestIfMatching(PendingCompressRequest request)
    {
        var owner = request.Owner;
        if (owner.IsCompressDialogVisible && ReferenceEquals(owner.PendingCompressOptions, request.Options))
            owner.CancelCompressDialog();
    }

    private static bool SameCompressPath(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
            return true;
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
            return false;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(left),
            Path.TrimEndingDirectorySeparator(right),
            StringComparison.Ordinal);
    }

    private void RunOnCompressUiThread(Action action)
    {
        if (CompressUiPostOverrideForTests is { } postOverride)
        {
            postOverride(action);
            return;
        }
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }

    private Task InvokeOnCompressUiThreadAsync(Action action)
    {
        if (CompressUiPostOverrideForTests is { } postOverride)
        {
            var overrideTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            postOverride(() =>
            {
                try
                {
                    action();
                    overrideTcs.TrySetResult();
                }
                catch (Exception ex)
                {
                    overrideTcs.TrySetException(ex);
                }
            });
            return overrideTcs.Task;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                action();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }
}
