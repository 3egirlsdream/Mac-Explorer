using MacExplorer.Services.Subscriptions;
using Avalonia.Input;
using Avalonia.Threading;
using MacExplorer.Indexing;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacExplorer.Services.Impl;

public sealed class FileDeliveryController(IServiceProvider services, FileDeliveryService delivery) : IDisposable
{
    private MacFileDeliveryStatusItem? _statusItem;
#if WINDOWS
    private Platforms.Windows.Services.WindowsFileDeliveryHost? _winHost;
#endif
    private FileDeliveryWindow? _window;
    private FileDeliveryDropWindow? _dropWindow;
    private CancellationTokenSource? _dropWindowReleaseCts;
    private bool _incomingDrag;
    private FileListViewModel? _files;
    private IQuickLookService? _preview;
    private IServiceScope? _scope;
    private bool _dragging;
    private bool _disposed;

    public void Initialize()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows()) return;
        delivery.EnabledChanged += OnEnabledChanged;
        if (FeatureAccess.Current is { } access) access.Changed += OnAccessChanged;
        delivery.StagingChanged += OnStagingChanged;
        UpdateEnabled();
    }

    private void OnEnabledChanged(object? sender, EventArgs e) => UpdateEnabled();

    private void UpdateEnabled()
    {
        if (_disposed || _dragging) return;
        if (delivery.Enabled)
        {
#if WINDOWS
            if (OperatingSystem.IsWindows())
            {
                if (_winHost != null) return;
                _winHost = new Platforms.Windows.Services.WindowsFileDeliveryHost();
                _winHost.Clicked += Toggle;
                _winHost.ToggleDropShelfRequested += ToggleWindowsDropShelf;
                return;
            }
#endif
            if (_statusItem != null) return;
            _statusItem = new MacFileDeliveryStatusItem();
            _statusItem.Clicked += Toggle;
            _statusItem.OutsideClicked += OnOutsideClicked;
            _statusItem.FileDragChanged += OnFileDragChanged;
            _statusItem.DropHoverChanged += hover => _dropWindow?.SetDropHover(hover);
            _statusItem.FilesDropped += OnFilesDropped;
        }
        else ReleasePanel();
    }

#if WINDOWS
    private void ToggleWindowsDropShelf()
    {
        if (_disposed || !delivery.Enabled || !FeatureAccess.CanUse(PremiumFeature.FileDelivery)) return;
        if (_dropWindow?.IsVisible == true)
        {
            _dropWindow.Hide();
            return;
        }
        _dropWindow ??= new FileDeliveryDropWindow(delivery);
        Platforms.Windows.Services.WindowsFileDeliveryHost.PrepareEdgeDropShelf(_dropWindow);
        _dropWindow.Show();
        Platforms.Windows.Services.WindowsFileDeliveryHost.PlaceEdgeDropShelf(_dropWindow);
    }
#endif

    private void OnAccessChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || _dragging || FeatureAccess.CanUse(PremiumFeature.FileDelivery)) return;
        Hide(); _dropWindow?.Hide();
    });

    private void OnStagingChanged(object? sender, EventArgs e)
    {
        if (OperatingSystem.IsMacOS() && delivery.StagedPaths.Count == 0) MacFileDeliveryStatusItem.ClearStagingAccess();
    }

    private bool OnFilesDropped(string[] paths)
    {
        if (_disposed || !delivery.Enabled || !FeatureAccess.CanUse(PremiumFeature.FileDelivery)) return false;
        delivery.StagePaths(paths);
        return paths.Length > 0;
    }

    private void CancelDropWindowRelease()
    {
        var cts = Interlocked.Exchange(ref _dropWindowReleaseCts, null);
        if (cts == null) return;
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private void ScheduleDropWindowRelease()
    {
        CancelDropWindowRelease();
        if (_disposed || _dropWindow == null) return;
        var cts = new CancellationTokenSource();
        _dropWindowReleaseCts = cts;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _disposed || _incomingDrag || _dropWindow == null || _dropWindow.IsVisible)
                        return;
                    _dropWindow.Close();
                    _dropWindow = null;
                }, DispatcherPriority.Background).GetTask().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
            finally
            {
                if (Interlocked.CompareExchange(ref _dropWindowReleaseCts, null, cts) == cts)
                    cts.Dispose();
            }
        }, CancellationToken.None);
    }

    private void OnFileDragChanged(bool dragging)
    {
        _incomingDrag = dragging;
        if (!dragging)
        {
            _dropWindow?.SetDropHover(false);
            _dropWindow?.Hide();
            ScheduleDropWindowRelease();
            if (!delivery.Enabled) UpdateEnabled();
            return;
        }
        CancelDropWindowRelease();
        if (_disposed || !delivery.Enabled || !FeatureAccess.CanUse(PremiumFeature.FileDelivery)) return;
        if (_window?.IsVisible == true)
        {
            _window.Suspend();
            _window.Hide();
        }
        _dropWindow ??= new FileDeliveryDropWindow(delivery);
        _dropWindow.Show();
        _statusItem?.PlaceDropWindow(_dropWindow);
    }

    private void EnsureWindow()
    {
        if (_window != null) return;
        _scope = services.CreateScope();
        var sp = _scope.ServiceProvider;
        var settings = new FileDeliverySettings(sp.GetRequiredService<ISettingsService>());
        var navigation = new NavigationViewModel(sp.GetRequiredService<IFileService>(),
            fsEventsWatcher: sp.GetService<IFSEventsWatcher>(), displayNameService: sp.GetService<IDisplayNameService>());
        _preview = OperatingSystem.IsMacOS() ? new MacQuickLookService() : sp.GetService<IQuickLookService>();
        _files = new FileListViewModel(navigation, sp.GetRequiredService<FileOpsViewModel>(),
            sp.GetRequiredService<SearchViewModel>(), sp.GetRequiredService<ArchiveViewModel>(),
            sp.GetRequiredService<AiViewModel>(), sp.GetRequiredService<PinnedFoldersViewModel>(),
            new SortFilterViewModel(settings), sp.GetRequiredService<IFileService>(),
            thumbnailService: sp.GetService<IThumbnailService>(), quickLookService: _preview,
            settingsService: settings, directoryChangeNotifier: sp.GetService<IDirectoryChangeNotifier>(),
            loggerFactory: sp.GetService<ILoggerFactory>(), gitStatusService: sp.GetService<IGitStatusService>(),
            displayNameService: sp.GetService<IDisplayNameService>(), fileTagService: sp.GetRequiredService<IFileTagService>(),
            gitWorkspaceService: sp.GetService<IGitWorkspaceService>())
        { IsBrowseOnly = true };
        _files.UseColumnLayoutService(new FileListColumnLayoutService(settings));
        _window = new FileDeliveryWindow(delivery, sp.GetRequiredService<IFileTagService>(), _files);
        _window.FileList.DragSessionChanged += OnDragSession;
        _window.DismissRequested += Hide;
    }

    private void Toggle()
    {
        if (_disposed || _dragging || _incomingDrag) return;
        if (_window?.IsVisible == true) Hide();
        else ShowPanel();
    }

    public async void ShowPanel()
    {
        if (_disposed || _dragging || !delivery.Enabled) return;
        if (!FeatureAccess.TryUse(PremiumFeature.FileDelivery)) return;
        try
        {
            await ShowPanelAsync();
        }
        catch (Exception ex) { services.GetService<ILogger<FileDeliveryController>>()?.LogError(ex, "Unable to show file delivery"); }
    }

    public async Task ShowPanelAsync()
    {
        FeatureAccess.Require(PremiumFeature.FileDelivery);
        if (_disposed || _dragging || !delivery.Enabled)
            throw new InvalidOperationException("文件速递当前不可用。");
        EnsureWindow();
        var window = _window!;
        Show();
        await window.ResumeAsync();
    }

    private void Show()
    {
        _window!.Width = FileDeliveryWindow.DefaultWidth;
        _window.Height = _window.Width / Math.Sqrt(2);
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            Platforms.Windows.Services.WindowsFileDeliveryHost.PrepareFlyoutWindow(_window);
            _window.Show();
            Platforms.Windows.Services.WindowsFileDeliveryHost.PlaceFlyoutWindow(_window);
            _window.FileList.Focus();
            return;
        }
#endif
        _statusItem?.Prepare(_window);
        _window!.Show();
        _statusItem?.Place(_window);
        _window.FileList.Focus();
    }

    private void OnOutsideClicked()
    {
        if (_dragging || _window?.IsChoosingFolder == true || _window?.HasOpenPopup == true
            || (_preview is MacQuickLookService macPreview && macPreview.IsOpen)) return;
        Hide();
    }

    private void Hide()
    {
        if (_dragging || _window == null) return;
        _window.Suspend();
        _window.Hide();
    }

    private void OnDragSession(FileDragSessionEvent e)
    {
        if (_disposed || _window == null) return;
        switch (e.Phase)
        {
            case FileDragPhase.Started: _dragging = true; break;
            case FileDragPhase.Moved:
                if (_dragging && _window.IsVisible && _statusItem?.ContainsPoint(e.ScreenPoint) == false)
                {
                    _window.Suspend();
                    _window.Hide();
                }
                break;
            case FileDragPhase.Ended:
                _dragging = false;
                // Run after AppKit has finished returning to its event loop.
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || _window == null) return;
                    if (!delivery.Enabled) { UpdateEnabled(); return; }
                    if (e.Effect == DragDropEffects.None && FeatureAccess.CanUse(PremiumFeature.FileDelivery))
                    {
                        Show();
                        _files!.SetDirectoryNotificationsPaused(false);
                    }
                    else Hide();
                });
                break;
        }
    }

    private void ReleasePanel()
    {
        CancelDropWindowRelease();
        _dropWindow?.Close();
        _dropWindow = null;
        _incomingDrag = false;
        _window?.Suspend();
        (_preview as IDisposable)?.Dispose();
        _window?.Close();
        _files?.Dispose();
        _scope?.Dispose();
        _statusItem?.Dispose();
#if WINDOWS
        _winHost?.Dispose();
        _winHost = null;
#endif
        _window = null; _files = null; _preview = null; _scope = null; _statusItem = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        delivery.EnabledChanged -= OnEnabledChanged;
        if (FeatureAccess.Current is { } access) access.Changed -= OnAccessChanged;
        delivery.StagingChanged -= OnStagingChanged;
        if (OperatingSystem.IsMacOS()) MacFileDeliveryStatusItem.ClearStagingAccess();
        ReleasePanel();
    }
}
