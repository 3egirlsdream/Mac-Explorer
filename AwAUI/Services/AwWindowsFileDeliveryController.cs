using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MacExplorer.Indexing;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// Manages Windows File Delivery ("文件速递") in AwAUI:
/// - Enabled switch lifecycle (lazy tray/windows creation, full release on disable)
/// - Independent Windows notification-area tray icon (single left-click toggle + 3 right-click actions)
/// - Floating browse-only √2:1 FileDeliveryView flyout panel
/// - Screen-edge non-activating FileDeliveryDropView drop shelf for staging files
/// - FeatureAccess permission gating, live revocation hiding, and complete disposal/unsubscription
/// </summary>
public sealed class AwWindowsFileDeliveryController : IDisposable
{
    public static AwWindowsFileDeliveryController? Current { get; private set; }

    internal readonly record struct BrowseContext(
        IServiceScope Scope,
        FileDeliverySettings Settings,
        IFileTagService Tags,
        FileListViewModel Files,
        IQuickLookService? Preview,
        bool OwnsPreview);

    internal static BrowseContext CreateBrowseScope(IServiceProvider rootServices, FileDeliveryService delivery)
    {
        ArgumentNullException.ThrowIfNull(rootServices);
        ArgumentNullException.ThrowIfNull(delivery);

        var scope = rootServices.CreateScope();
        try
        {
            var sp = scope.ServiceProvider;
            var settings = new FileDeliverySettings(sp.GetRequiredService<ISettingsService>());
            var navigation = new NavigationViewModel(
                sp.GetRequiredService<IFileService>(),
                fsEventsWatcher: sp.GetService<IFSEventsWatcher>(),
                displayNameService: sp.GetService<IDisplayNameService>());
            var preview = sp.GetService<IQuickLookService>();
            var tags = sp.GetRequiredService<IFileTagService>();
            var files = new FileListViewModel(
                navigation,
                sp.GetRequiredService<FileOpsViewModel>(),
                sp.GetRequiredService<SearchViewModel>(),
                sp.GetRequiredService<ArchiveViewModel>(),
                sp.GetRequiredService<AiViewModel>(),
                sp.GetRequiredService<PinnedFoldersViewModel>(),
                new SortFilterViewModel(settings),
                sp.GetRequiredService<IFileService>(),
                thumbnailService: sp.GetService<IThumbnailService>(),
                quickLookService: preview,
                settingsService: settings,
                directoryChangeNotifier: sp.GetService<IDirectoryChangeNotifier>(),
                loggerFactory: sp.GetService<ILoggerFactory>(),
                gitStatusService: sp.GetService<IGitStatusService>(),
                displayNameService: sp.GetService<IDisplayNameService>(),
                fileTagService: tags,
                gitWorkspaceService: sp.GetService<IGitWorkspaceService>())
            {
                IsBrowseOnly = true
            };
            files.UseColumnLayoutService(new FileListColumnLayoutService(settings));
            files.ConfigureDeliveryStaging(delivery);
            return new BrowseContext(scope, settings, tags, files, preview, OwnsPreview: false);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    private readonly IServiceProvider _services;
    private readonly FileDeliveryService _delivery;
    private readonly IAwWindowsFileDeliveryHostFactory _hostFactory;
    private readonly Action _openMainWindow;
    private readonly Func<bool> _isPlatformSupported;
    private readonly Action<Action> _dispatchUi;
    private readonly Func<Func<Task>, Task> _invokeUiAsync;
    private readonly Action<Action<bool>> _subscribeDragState;
    private readonly Action<Action<bool>> _unsubscribeDragState;
    private readonly Func<global::AwAUI.UI.Window?> _getActiveDragWindow;
    private readonly bool _registerCurrent;

    private IAwWindowsFileDeliveryTrayHost? _trayHost;
    private IAwWindowsFileDeliveryPopoverSurface? _popover;
    private IAwWindowsFileDeliveryDropWindow? _dropWindow;
    private FeatureAccessService? _subscribedAccess;

    private bool _initialized;
    private bool _draggingFromPopover;
    private bool _disposed;

    private readonly EventHandler _enabledChangedHandler;
    private readonly Action _accessChangedHandler;
    private readonly Action<bool> _dragStateChangedHandler;
    private readonly Action _trayClickedHandler;
    private readonly Action _trayToggleDropShelfHandler;
    private readonly Action _trayOpenMainWindowHandler;
    private readonly Action _popoverDismissHandler;

    public AwWindowsFileDeliveryController(IServiceProvider services, FileDeliveryService delivery)
        : this(
            services,
            delivery,
            DefaultAwWindowsFileDeliveryHostFactory.Instance,
            openMainWindow: static () => App.ShowMainWindow(),
            isPlatformSupported: static () => OperatingSystem.IsWindows(),
            dispatchUi: static action => Dispatcher.UIThread.Post(action),
            invokeUiAsync: static func => Dispatcher.UIThread.InvokeAsync(func),
            subscribeDragState: static h => FileDragService.DragStateChanged += h,
            unsubscribeDragState: static h => FileDragService.DragStateChanged -= h,
            getActiveDragWindow: static () => FileDragService.ActiveDragWindow,
            registerCurrent: true)
    {
    }

    internal AwWindowsFileDeliveryController(
        IServiceProvider services,
        FileDeliveryService delivery,
        IAwWindowsFileDeliveryHostFactory hostFactory,
        Action? openMainWindow = null,
        Func<bool>? isPlatformSupported = null,
        Action<Action>? dispatchUi = null,
        Func<Func<Task>, Task>? invokeUiAsync = null,
        Action<Action<bool>>? subscribeDragState = null,
        Action<Action<bool>>? unsubscribeDragState = null,
        Func<global::AwAUI.UI.Window?>? getActiveDragWindow = null,
        bool registerCurrent = false)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(delivery);
        ArgumentNullException.ThrowIfNull(hostFactory);

        _services = services;
        _delivery = delivery;
        _hostFactory = hostFactory;
        _openMainWindow = openMainWindow ?? (static () => App.ShowMainWindow());
        _isPlatformSupported = isPlatformSupported ?? (static () => true);
        _dispatchUi = dispatchUi ?? (static action => action());
        _invokeUiAsync = invokeUiAsync ?? (static func => func());
        _subscribeDragState = subscribeDragState ?? (static _ => { });
        _unsubscribeDragState = unsubscribeDragState ?? (static _ => { });
        _getActiveDragWindow = getActiveDragWindow ?? (static () => null);
        _registerCurrent = registerCurrent;

        _enabledChangedHandler = (_, _) => _dispatchUi(UpdateEnabled);
        _accessChangedHandler = () => _dispatchUi(OnAccessChanged);
        _dragStateChangedHandler = active => _dispatchUi(() => OnDragStateChanged(active));
        _trayClickedHandler = () => _dispatchUi(TogglePopover);
        _trayToggleDropShelfHandler = () => _dispatchUi(ToggleDropShelf);
        _trayOpenMainWindowHandler = () => _dispatchUi(OpenMainWindowSafe);
        _popoverDismissHandler = HidePopover;
    }

    public bool IsInitialized => _initialized && !_disposed;
    public bool IsTrayVisible => !_disposed && _trayHost?.IsVisible == true;
    public bool IsPopoverVisible => !_disposed && _popover?.IsVisible == true;
    public bool IsDropShelfVisible => !_disposed && _dropWindow?.IsVisible == true;
    public bool IsDisposed => _disposed;

    public void Initialize()
    {
        if (_disposed || _initialized || !_isPlatformSupported())
            return;

        _initialized = true;
        if (_registerCurrent)
            Current = this;

        _delivery.EnabledChanged += _enabledChangedHandler;
        if (FeatureAccess.Current is { } access)
        {
            _subscribedAccess = access;
            access.Changed += _accessChangedHandler;
        }
        _subscribeDragState(_dragStateChangedHandler);
        UpdateEnabled();
    }

    public void TogglePopover()
    {
        if (_disposed || _draggingFromPopover)
            return;
        if (_popover?.IsVisible == true)
            HidePopover();
        else
            ShowPopover();
    }

    public void ShowPopover()
    {
        if (_disposed || _draggingFromPopover || !_delivery.Enabled)
            return;
        if (!FeatureAccess.TryUse(PremiumFeature.FileDelivery))
            return;

        var task = ShowPopoverInternalAsync();
        GC.KeepAlive(task);
    }

    public async Task ShowPanelAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        FeatureAccess.Require(PremiumFeature.FileDelivery);
        if (_disposed || _draggingFromPopover || !_delivery.Enabled)
            throw new InvalidOperationException("文件速递当前不可用。");

        await _invokeUiAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            FeatureAccess.Require(PremiumFeature.FileDelivery);
            if (_disposed || _draggingFromPopover || !_delivery.Enabled)
                throw new InvalidOperationException("文件速递当前不可用。");

            EnsurePopover();
            _popover?.ShowAndPlace();
            if (_popover != null)
                await _popover.ResumeAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    public void HidePopover()
    {
        if (_draggingFromPopover || _popover == null)
            return;
        try
        {
            _popover.Suspend();
            if (_popover.IsVisible)
                _popover.Hide();
        }
        catch { }
    }

    public void ToggleDropShelf()
    {
        if (_disposed)
            return;
        if (_dropWindow?.IsVisible == true)
        {
            HideDropWindow();
            return;
        }
        ShowDropWindow();
    }

    public void ShowDropWindow()
    {
        if (_disposed || !_delivery.Enabled || !FeatureAccess.CanUse(PremiumFeature.FileDelivery))
            return;

        try
        {
            _dropWindow ??= _hostFactory.CreateDropShelf(_delivery, CanAcceptDrop, OnFilesDropped);
            _dropWindow.ShowAndPlace();
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<AwWindowsFileDeliveryController>>()?.LogError(ex, "Unable to show Windows file delivery drop shelf");
        }
    }

    public void HideDropWindow()
    {
        if (_dropWindow == null)
            return;
        try
        {
            _dropWindow.SetDropHover(false);
            if (_dropWindow.IsVisible)
                _dropWindow.Hide();
        }
        catch { }
    }

    internal bool CanAcceptDrop()
        => !_disposed && _delivery.Enabled && FeatureAccess.CanUse(PremiumFeature.FileDelivery);

    internal bool OnFilesDropped(string[] paths)
    {
        if (paths == null || paths.Length == 0 || !CanAcceptDrop())
            return false;

        try
        {
            _delivery.StagePaths(paths);
            return true;
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<AwWindowsFileDeliveryController>>()?.LogError(ex, "Unable to stage dropped files");
            return false;
        }
    }

    internal void SetDraggingFromPopoverForTests(bool dragging) => OnDragStateChanged(dragging);

    private void UpdateEnabled()
    {
        if (_disposed || _draggingFromPopover)
            return;

        if (_delivery.Enabled)
        {
            if (_trayHost != null)
                return;

            IAwWindowsFileDeliveryTrayHost? tray = null;
            try
            {
                tray = _hostFactory.CreateTrayHost();
                tray.Clicked += _trayClickedHandler;
                tray.ToggleDropShelfRequested += _trayToggleDropShelfHandler;
                tray.OpenMainWindowRequested += _trayOpenMainWindowHandler;
                if (tray.Show())
                {
                    _trayHost = tray;
                    tray = null;
                }
            }
            catch (Exception ex)
            {
                _services.GetService<ILogger<AwWindowsFileDeliveryController>>()?.LogError(ex, "Unable to initialize Windows file delivery tray host");
            }
            finally
            {
                if (tray != null)
                    DetachAndDisposeTray(tray);
            }
        }
        else
        {
            ReleaseResources();
        }
    }

    private void OnAccessChanged()
    {
        if (_disposed || _draggingFromPopover || FeatureAccess.CanUse(PremiumFeature.FileDelivery))
            return;
        HidePopover();
        HideDropWindow();
    }

    private void OnDragStateChanged(bool active)
    {
        if (_disposed)
            return;

        if (active)
        {
            if (_popover?.IsVisible == true && _popover.IsNativeWindow(_getActiveDragWindow()))
                _draggingFromPopover = true;
            return;
        }

        if (!_draggingFromPopover)
            return;

        _draggingFromPopover = false;
        if (!_delivery.Enabled)
        {
            UpdateEnabled();
            return;
        }

        if (!FeatureAccess.CanUse(PremiumFeature.FileDelivery))
        {
            HidePopover();
            HideDropWindow();
        }
    }

    private void EnsurePopover()
    {
        if (_popover != null)
            return;

        var popover = _hostFactory.CreatePopover(_services, _delivery);
        popover.DismissRequested += _popoverDismissHandler;
        _popover = popover;
    }

    private async Task ShowPopoverInternalAsync()
    {
        try
        {
            await ShowPanelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<AwWindowsFileDeliveryController>>()?.LogError(ex, "Unable to show Windows file delivery panel");
        }
    }

    private void OpenMainWindowSafe()
    {
        if (_disposed)
            return;
        try { _openMainWindow(); }
        catch { }
    }

    private void DetachAndDisposeTray(IAwWindowsFileDeliveryTrayHost tray)
    {
        try { tray.Clicked -= _trayClickedHandler; } catch { }
        try { tray.ToggleDropShelfRequested -= _trayToggleDropShelfHandler; } catch { }
        try { tray.OpenMainWindowRequested -= _trayOpenMainWindowHandler; } catch { }
        try { tray.Dispose(); } catch { }
    }

    private void ReleaseResources()
    {
        var drop = _dropWindow;
        _dropWindow = null;
        if (drop != null)
        {
            try { drop.SetDropHover(false); } catch { }
            try { drop.Close(); } catch { }
            try { drop.Dispose(); } catch { }
        }

        var popover = _popover;
        _popover = null;
        if (popover != null)
        {
            try { popover.DismissRequested -= _popoverDismissHandler; } catch { }
            try { popover.Suspend(); } catch { }
            try { popover.Close(); } catch { }
            try { popover.Dispose(); } catch { }
        }

        var tray = _trayHost;
        _trayHost = null;
        if (tray != null)
            DetachAndDisposeTray(tray);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _draggingFromPopover = false;

        if (_registerCurrent && ReferenceEquals(Current, this))
            Current = null;

        if (_initialized)
        {
            _initialized = false;
            _delivery.EnabledChanged -= _enabledChangedHandler;
            if (_subscribedAccess != null)
            {
                _subscribedAccess.Changed -= _accessChangedHandler;
                _subscribedAccess = null;
            }
            _unsubscribeDragState(_dragStateChangedHandler);
        }

        ReleaseResources();
    }
}
