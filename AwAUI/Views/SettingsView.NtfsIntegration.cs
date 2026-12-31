using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services.Search;

namespace MacExplorer.AwAUI.Views;

public sealed partial class AwSettingsView
{
    private AwNtfsServiceActionsController? _ntfsActionsController;
    private long _ntfsIndexRequestGeneration;
    private bool _ntfsIndexPromptPending;
    private CancellationTokenSource? _ntfsPromptCts;

    private AwNtfsServiceActionsController EnsureNtfsActionsController(AwSearchIndexSettingsCoordinator coordinator)
    {
        if (_ntfsActionsController == null || _ntfsActionsController.IsDisposed)
        {
            _ntfsActionsController = new AwNtfsServiceActionsController(_services,
                force => coordinator.RefreshBackendStatusAsync(force, GetSearchViewToken()),
                hooks: new AwNtfsServiceActionHooks { IsWindows = () => IsWindowsPlatform },
                initialBackendInfo: coordinator.CurrentBackendInfo);
            _ntfsActionsController.StateChanged += OnNtfsActionsStateChanged;
        }
        return _ntfsActionsController;
    }

    private void OnNtfsActionsStateChanged()
        => Dispatcher.UIThread.Post(() => { if (!_isUnmounted && IsMounted) InvalidateIfMounted(); });

    private Node? BuildNtfsSearchBackendActions(AwSearchIndexSettingsCoordinator coordinator, ActiveSearchBackendInfo? backend)
    {
        if (!IsWindowsPlatform) return null;
        return new AwNtfsServiceActions(EnsureNtfsActionsController(coordinator), backend)
        {
            Key = "settings-ntfs-service-actions"
        };
    }

    private void CancelPendingNtfsIndexRequest()
    {
        if (!_ntfsIndexPromptPending) return;
        Interlocked.Increment(ref _ntfsIndexRequestGeneration);
        _ntfsIndexPromptPending = false;
        var pending = Interlocked.Exchange(ref _ntfsPromptCts, null);
        if (pending != null)
        {
            try { pending.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    private void DetachNtfsActionsController()
    {
        CancelPendingNtfsIndexRequest();
        Interlocked.Increment(ref _ntfsIndexRequestGeneration);
        if (_ntfsActionsController is not { } controller) return;
        controller.StateChanged -= OnNtfsActionsStateChanged;
        controller.Dispose();
        _ntfsActionsController = null;
    }

    private async Task RunSearchIndexRequestWithNtfsPromptAsync(AwSearchIndexSettingsCoordinator coordinator,
        bool? enabled, CancellationToken token)
    {
        // Enabling and manual rebuild prompt on Windows only when the explicit configured range is nonempty.
        // Disabling and empty custom scope never instantiate a NTFS controller or open a service dialog.
        var version = Interlocked.Increment(ref _ntfsIndexRequestGeneration);
        if (OperatingSystem.IsWindows() && IsWindowsPlatform && enabled != false)
        {
            var roots = coordinator.ResolveConfiguredRoots();
            if (roots.Count > 0)
            {
                _ntfsIndexPromptPending = true;
                using var promptCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                Interlocked.Exchange(ref _ntfsPromptCts, promptCts);
                if (IsMounted) InvalidateIfMounted();
                try { await EnsureNtfsActionsController(coordinator).MaybePromptEnableAsync(roots, promptCts.Token); }
                catch (OperationCanceledException) { return; }
                finally
                {
                    Interlocked.CompareExchange(ref _ntfsPromptCts, null, promptCts);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        if (version == Volatile.Read(ref _ntfsIndexRequestGeneration))
                        {
                            _ntfsIndexPromptPending = false;
                            if (!_isUnmounted && IsMounted) InvalidateIfMounted();
                        }
                    });
                }
            }
        }
        if (_isUnmounted || token.IsCancellationRequested || version != Volatile.Read(ref _ntfsIndexRequestGeneration)) return;
        if (enabled.HasValue) await coordinator.SetEnabledAsync(enabled.Value, token);
        else await coordinator.RefreshIndexNowAsync(token);
    }
}
