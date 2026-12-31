using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Indexing;
using MacExplorer.Platforms.MacCatalyst.Services;
using MacExplorer.Serialization;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Subscriptions;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MacExplorer.AwAUI.Platform.MacOS;

/// <summary>
/// P/Invoke wrapper for FileDeliveryStatusItem.mm inside libMacExplorerNativeDrag.dylib.
/// Creates the macOS system menu bar status item, monitors global file drags,
/// and positions floating drop/popover panels without stealing app focus.
/// </summary>
public sealed class MacFileDeliveryStatusItem : IDisposable
{
    private const string NativeDragLibrary = "libMacExplorerNativeDrag.dylib";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void StatusCallback(int action);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int DropCallback(IntPtr paths);

    private readonly StatusCallback _callback;
    private readonly DropCallback _dropCallback;
    private bool _disposed;

    public event Action<bool>? FileDragChanged;
    public event Action<bool>? DropHoverChanged;
    public event Func<string[], bool>? FilesDropped;
    public event Action? Clicked;
    public event Action? OutsideClicked;

    public MacFileDeliveryStatusItem()
    {
        _callback = action =>
        {
            try
            {
                switch (action)
                {
                    case 0: Clicked?.Invoke(); break;
                    case 1: OutsideClicked?.Invoke(); break;
                    case 2: FileDragChanged?.Invoke(true); break;
                    case 3: FileDragChanged?.Invoke(false); break;
                    case 4: DropHoverChanged?.Invoke(true); break;
                    case 5: DropHoverChanged?.Invoke(false); break;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FILE-DELIVERY] callback error: {ex.Message}");
            }
        };
        _dropCallback = pointer =>
        {
            try
            {
                if (pointer == IntPtr.Zero) return 0;
                var json = Marshal.PtrToStringUTF8(pointer);
                if (string.IsNullOrEmpty(json)) return 0;
                var paths = JsonSerializer.Deserialize(json, AppJsonContext.Default.StringArray) ?? [];
                return FilesDropped?.Invoke(paths) == true ? 1 : 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FILE-DELIVERY] drop error: {ex.Message}");
                return 0;
            }
        };
        MacExplorerDeliveryCreate(_callback, _dropCallback);
    }

    public void Prepare(global::AwAUI.MacOS.MacWindow window)
    {
        if (window.ViewHandle != IntPtr.Zero)
            MacExplorerDeliveryPrepare(window.ViewHandle);
    }

    public void Place(global::AwAUI.MacOS.MacWindow window)
    {
        if (window.ViewHandle != IntPtr.Zero)
            MacExplorerDeliveryPlace(window.ViewHandle);
    }

    public void PrepareDrop(global::AwAUI.MacOS.MacWindow window)
    {
        if (window.ViewHandle != IntPtr.Zero)
            MacExplorerDeliveryPrepareDrop(window.ViewHandle);
    }

    public void PlaceDrop(global::AwAUI.MacOS.MacWindow window)
    {
        if (window.ViewHandle != IntPtr.Zero)
            MacExplorerDeliveryPlaceDrop(window.ViewHandle);
    }

    public bool ContainsPoint(double appKitX, double appKitY)
        => MacExplorerDeliveryContainsPoint(appKitX, appKitY) != 0;

    public static void ClearStagingAccess()
    {
        if (!OperatingSystem.IsMacOS()) return;
        try { MacExplorerDeliveryClearStagingAccess(); }
        catch (DllNotFoundException) { }
        catch (EntryPointNotFoundException) { }
    }

    public (int State, double IconX, double IconY, int Polls, int Starts, int ChangeCount) Inspect()
    {
        if (!OperatingSystem.IsMacOS()) return (0, 0, 0, 0, 0, 0);
        try
        {
            var state = MacExplorerDeliveryInspect(out var x, out var y, out var polls, out var starts, out var changeCount);
            return (state, x, y, polls, starts, changeCount);
        }
        catch
        {
            return (0, 0, 0, 0, 0, 0);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { MacExplorerDeliveryDestroy(); }
        catch { }
        GC.KeepAlive(_callback);
        GC.KeepAlive(_dropCallback);
    }

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDeliveryCreate(StatusCallback callback, DropCallback dropCallback);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDeliveryDestroy();

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDeliveryPrepareDrop(IntPtr view);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDeliveryPlaceDrop(IntPtr view);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDeliveryClearStagingAccess();

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDeliveryPrepare(IntPtr view);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern void MacExplorerDeliveryPlace(IntPtr view);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MacExplorerDeliveryContainsPoint(double x, double y);

    [DllImport(NativeDragLibrary, CallingConvention = CallingConvention.Cdecl)]
    private static extern int MacExplorerDeliveryInspect(out double x, out double y, out int polls, out int starts, out int changeCount);
}

/// <summary>
/// Manages the macOS system menu bar File Delivery status item, its floating drop staging window,
/// and its isolated browse-only √2:1 FileDeliveryView popover window (1:1 with FileDeliveryController.cs).
/// </summary>
public sealed class AwFileDeliveryController : IDisposable
{
    private const string LibObjC = "/usr/lib/libobjc.A.dylib";
    private const double PopoverCornerRadius = 10d; // RadiusLg

    public static AwFileDeliveryController? Current { get; private set; }

    internal readonly record struct BrowseContext(
        IServiceScope Scope,
        FileDeliverySettings Settings,
        IFileTagService Tags,
        FileListViewModel Files,
        IQuickLookService? Preview,
        bool OwnsPreview);

    internal static BrowseContext CreateBrowseScope(IServiceProvider rootServices, FileDeliveryService delivery)
    {
        var scope = rootServices.CreateScope();
        try
        {
            var sp = scope.ServiceProvider;
            var settings = new FileDeliverySettings(sp.GetRequiredService<ISettingsService>());
            var navigation = new NavigationViewModel(
                sp.GetRequiredService<IFileService>(),
                fsEventsWatcher: sp.GetService<IFSEventsWatcher>(),
                displayNameService: sp.GetService<IDisplayNameService>());
            var ownsPreview = OperatingSystem.IsMacOS();
            IQuickLookService? preview = ownsPreview ? new MacQuickLookService() : sp.GetService<IQuickLookService>();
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
            return new BrowseContext(scope, settings, tags, files, preview, ownsPreview);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    private readonly IServiceProvider _services;
    private readonly FileDeliveryService _delivery;

    private MacFileDeliveryStatusItem? _statusItem;
    private global::AwAUI.UI.Window? _dropWindow;
    private FileDeliveryDropView? _dropView;
    private bool _dropPrepared;
    private CancellationTokenSource? _dropWindowReleaseCts;

    private global::AwAUI.UI.Window? _popoverWindow;
    private FileDeliveryView? _popoverView;
    private bool _popoverPrepared;

    private IServiceScope? _scope;
    private FileListViewModel? _files;
    private IQuickLookService? _preview;
    private bool _ownsPreview;

    private bool _incomingDrag;
    private bool _draggingFromPopover;
    private bool _disposed;

    private readonly EventHandler _enabledChangedHandler;
    private readonly EventHandler _stagingChangedHandler;
    private readonly Action _accessChangedHandler;
    private readonly Action<int, double, double, DragDropEffects> _dragPhaseChangedHandler;
    private readonly Action<bool> _dragStateChangedHandler;

    public AwFileDeliveryController(IServiceProvider services, FileDeliveryService delivery)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(delivery);
        _services = services;
        _delivery = delivery;

        _enabledChangedHandler = (_, _) => Dispatcher.UIThread.Post(UpdateEnabled);
        _stagingChangedHandler = (_, _) =>
        {
            if (OperatingSystem.IsMacOS() && _delivery.StagedPaths.Count == 0)
                MacFileDeliveryStatusItem.ClearStagingAccess();
        };
        _accessChangedHandler = () => Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || _draggingFromPopover || FeatureAccess.CanUse(PremiumFeature.FileDelivery)) return;
            HidePopover();
            HideDropWindow();
        });
        _dragPhaseChangedHandler = OnNativeDragPhase;
        _dragStateChangedHandler = active => Dispatcher.UIThread.Post(() => OnFallbackDragStateChanged(active));
    }

    public void Initialize()
    {
        if (!OperatingSystem.IsMacOS() || _disposed) return;
        Current = this;
        _delivery.EnabledChanged += _enabledChangedHandler;
        _delivery.StagingChanged += _stagingChangedHandler;
        if (FeatureAccess.Current is { } access)
            access.Changed += _accessChangedHandler;
        FileDragService.DragPhaseChanged += _dragPhaseChangedHandler;
        FileDragService.DragStateChanged += _dragStateChangedHandler;
        UpdateEnabled();
    }

    private void UpdateEnabled()
    {
        if (_disposed || _draggingFromPopover) return;
        if (_delivery.Enabled)
        {
            if (_statusItem != null) return;
            try
            {
                _statusItem = new MacFileDeliveryStatusItem();
                _statusItem.Clicked += () => Dispatcher.UIThread.Post(TogglePopover);
                _statusItem.OutsideClicked += () => Dispatcher.UIThread.Post(OnOutsideClicked);
                _statusItem.FileDragChanged += dragging => Dispatcher.UIThread.Post(() => OnExternalDragChanged(dragging));
                _statusItem.DropHoverChanged += hover => Dispatcher.UIThread.Post(() => _dropView?.SetDropHover(hover));
                _statusItem.FilesDropped += OnFilesDropped;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FILE-DELIVERY] Unable to initialize status item: {ex.Message}");
            }
        }
        else
        {
            ReleaseWindows();
        }
    }

    private bool OnFilesDropped(string[] paths)
    {
        if (_disposed || !_delivery.Enabled || !FeatureAccess.CanUse(PremiumFeature.FileDelivery))
            return false;
        try
        {
            _delivery.StagePaths(paths);
            return paths.Length > 0;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FILE-DELIVERY] StagePaths failed: {ex.Message}");
            return false;
        }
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
        var task = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || _disposed || _incomingDrag || _dropWindow == null || _dropWindow.IsVisible)
                        return;
                    try { _dropWindow.Close(); } catch { }
                    _dropWindow = null;
                    _dropView = null;
                    _dropPrepared = false;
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
        GC.KeepAlive(task);
    }

    private void OnExternalDragChanged(bool dragging)
    {
        _incomingDrag = dragging;
        if (!dragging)
        {
            if (!_draggingFromPopover)
            {
                HideDropWindow();
                ScheduleDropWindowRelease();
            }
            if (!_delivery.Enabled)
                UpdateEnabled();
            return;
        }
        CancelDropWindowRelease();
        if (_disposed || !_delivery.Enabled || !FeatureAccess.CanUse(PremiumFeature.FileDelivery))
            return;
        if (!_draggingFromPopover)
            HidePopover();
        ShowDropWindow();
    }

    private void OnFallbackDragStateChanged(bool active)
    {
        if (active)
        {
            if (!_draggingFromPopover && _popoverWindow?.IsVisible != true
                && _delivery.Enabled && FeatureAccess.CanUse(PremiumFeature.FileDelivery))
            {
                CancelDropWindowRelease();
                ShowDropWindow();
            }
        }
        else if (!_draggingFromPopover && !_incomingDrag)
        {
            HideDropWindow();
            ScheduleDropWindowRelease();
        }
    }

    private void OnNativeDragPhase(int phase, double screenX, double screenY, DragDropEffects effect)
    {
        if (_disposed || _popoverWindow == null) return;
        switch (phase)
        {
            case 0: // Started
                if (_popoverWindow.IsVisible
                    && (ReferenceEquals(FileDragService.ActiveDragWindow, _popoverWindow)
                        || _statusItem?.ContainsPoint(screenX, screenY) == true))
                {
                    _draggingFromPopover = true;
                }
                break;

            case 1: // Moved
                if (_draggingFromPopover && _popoverWindow.IsVisible && _statusItem != null
                    && !_statusItem.ContainsPoint(screenX, screenY))
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_disposed || _popoverWindow == null || !_popoverWindow.IsVisible) return;
                        _popoverView?.Suspend();
                        _popoverWindow.Hide();
                    });
                }
                break;

            case 2: // Ended
                if (!_draggingFromPopover) return;
                _draggingFromPopover = false;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || _popoverWindow == null) return;
                    if (!_delivery.Enabled)
                    {
                        UpdateEnabled();
                        return;
                    }
                    if (effect == DragDropEffects.None && FeatureAccess.CanUse(PremiumFeature.FileDelivery))
                    {
                        ShowPopoverWindowOnly();
                        _files?.SetDirectoryNotificationsPaused(false);
                    }
                    else
                    {
                        HidePopover();
                    }
                    if (!_incomingDrag)
                    {
                        HideDropWindow();
                        ScheduleDropWindowRelease();
                    }
                });
                break;
        }
    }

    private void EnsurePopover()
    {
        if (_popoverWindow != null) return;
        var ctx = CreateBrowseScope(_services, _delivery);
        _scope = ctx.Scope;
        _files = ctx.Files;
        _preview = ctx.Preview;
        _ownsPreview = ctx.OwnsPreview;

        _popoverView = new FileDeliveryView(_delivery, ctx.Tags, ctx.Files, ctx.Preview);
        _popoverView.ConfigureHostServices(
            ctx.Scope.ServiceProvider.GetService<IThumbnailService>(),
            ctx.Settings,
            ctx.Scope.ServiceProvider.GetService<IMetadataService>());
        _popoverView.DismissRequested += HidePopover;

        var width = FileDeliveryView.DefaultWidth;
        var height = FileDeliveryView.HeightForWidth(width);
        _popoverWindow = new global::AwAUI.UI.Window(new WindowOptions
        {
            Title = LocalizationText.Get("ui.552"),
            Size = new Size((float)width, (float)height),
            Decorations = WindowDecorations.None,
            Resizable = false,
            ShowActivated = false,
            CanActivate = false,
            ShowInTaskbar = false,
            Topmost = true
        })
        {
            Content = _popoverView
        };
    }

    public void ShowDropWindow()
    {
        if (_disposed || _statusItem == null) return;
        CancelDropWindowRelease();
        try
        {
            if (_dropWindow == null)
            {
                var width = FileDeliveryDropView.DefaultWidth;
                var height = FileDeliveryDropView.HeightForWidth(width);
                _dropView = new FileDeliveryDropView(_delivery);
                _dropWindow = new global::AwAUI.UI.Window(new WindowOptions
                {
                    Title = LocalizationText.Get("delivery.staging"),
                    Size = new Size((float)width, (float)height),
                    Decorations = WindowDecorations.None,
                    Resizable = false,
                    ShowActivated = false,
                    CanActivate = false,
                    ShowInTaskbar = false,
                    Topmost = true
                })
                {
                    Content = _dropView
                };
                _dropWindow.Show();
                if (_dropWindow.Host?.Window is global::AwAUI.MacOS.MacWindow macDrop)
                {
                    _statusItem.PrepareDrop(macDrop);
                    ApplyTransparentRadius(macDrop, PopoverCornerRadius);
                    _statusItem.PlaceDrop(macDrop);
                    _dropPrepared = true;
                }
            }
            else
            {
                if (!_dropWindow.IsVisible)
                    _dropWindow.Show();
                if (_dropWindow.Host?.Window is global::AwAUI.MacOS.MacWindow macDrop)
                {
                    if (!_dropPrepared)
                    {
                        _statusItem.PrepareDrop(macDrop);
                        ApplyTransparentRadius(macDrop, PopoverCornerRadius);
                        _dropPrepared = true;
                    }
                    _statusItem.PlaceDrop(macDrop);
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FILE-DELIVERY] ShowDropWindow failed: {ex}");
        }
    }

    public void HideDropWindow()
    {
        try
        {
            _dropView?.SetDropHover(false);
            if (_dropWindow?.IsVisible == true)
                _dropWindow.Hide();
        }
        catch { }
    }

    public void TogglePopover()
    {
        if (_disposed || _draggingFromPopover || _incomingDrag) return;
        if (_popoverWindow?.IsVisible == true)
            HidePopover();
        else
            ShowPopover();
    }

    public void ShowPopover()
    {
        if (_disposed || _draggingFromPopover || !_delivery.Enabled) return;
        if (!FeatureAccess.TryUse(PremiumFeature.FileDelivery)) return;
        var task = ShowPopoverInternalAsync();
        GC.KeepAlive(task);
    }

    public async Task ShowPanelAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        FeatureAccess.Require(PremiumFeature.FileDelivery);
        if (_disposed || _draggingFromPopover || !_delivery.Enabled)
            throw new InvalidOperationException("文件速递当前不可用。");
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            EnsurePopover();
            ShowPopoverWindowOnly();
            if (_popoverView != null)
                await _popoverView.ResumeAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    private async Task ShowPopoverInternalAsync()
    {
        try
        {
            await ShowPanelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _services.GetService<ILogger<AwFileDeliveryController>>()?.LogError(ex, "Unable to show file delivery");
        }
    }

    private void ShowPopoverWindowOnly()
    {
        if (_popoverWindow == null || _statusItem == null) return;
        try
        {
            if (!_popoverWindow.IsVisible)
                _popoverWindow.Show();
            if (_popoverWindow.Host?.Window is global::AwAUI.MacOS.MacWindow macPop)
            {
                if (!_popoverPrepared)
                {
                    _statusItem.Prepare(macPop);
                    ApplyTransparentRadius(macPop, PopoverCornerRadius);
                    _popoverPrepared = true;
                }
                _statusItem.Place(macPop);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[FILE-DELIVERY] ShowPopover failed: {ex}");
        }
    }

    public void HidePopover()
    {
        if (_draggingFromPopover || _popoverWindow == null) return;
        try
        {
            _popoverView?.Suspend();
            if (_popoverWindow.IsVisible)
                _popoverWindow.Hide();
        }
        catch { }
    }

    private void OnOutsideClicked()
    {
        if (_draggingFromPopover
            || _popoverView?.IsChoosingFolder == true
            || _popoverView?.HasOpenPopup == true
            || (_preview is MacQuickLookService macPreview && macPreview.IsOpen))
            return;
        HidePopover();
    }

    private static void ApplyTransparentRadius(global::AwAUI.MacOS.MacWindow window, double cornerRadius)
    {
        MacWindowChromeBridge.MakeWindowTransparentOnly(window);
        if (!OperatingSystem.IsMacOS() || window.ViewHandle == IntPtr.Zero) return;
        try
        {
            var nsWindow = window.WindowHandle != IntPtr.Zero
                ? window.WindowHandle
                : objc_msgSend(window.ViewHandle, sel_registerName("window"));
            SetLayerRadius(window.ViewHandle, cornerRadius);
            if (nsWindow != IntPtr.Zero)
            {
                var contentView = objc_msgSend(nsWindow, sel_registerName("contentView"));
                if (contentView != IntPtr.Zero && contentView != window.ViewHandle)
                    SetLayerRadius(contentView, cornerRadius);
            }
            MacWindowChromeBridge.UpdateShadow(window, cornerRadius, true);
        }
        catch { }
    }

    private static void SetLayerRadius(IntPtr nsView, double radius)
    {
        var layer = objc_msgSend(nsView, sel_registerName("layer"));
        if (layer == IntPtr.Zero) return;
        objc_msgSend_double(layer, sel_registerName("setCornerRadius:"), radius);
        objc_msgSend_bool(layer, sel_registerName("setMasksToBounds:"), radius > 0);
    }

    public FileDeliveryDiagnostic GetDiagnosticInfo()
    {
        var (state, ix, iy, polls, starts, cc) = _statusItem?.Inspect() ?? (0, 0, 0, 0, 0, 0);
        global::AwAUI.Rect dropFrame = default;
        if (_dropWindow?.IsVisible == true && _dropWindow.Host?.Window is global::AwAUI.MacOS.MacWindow macDrop)
            dropFrame = MacWindowChromeBridge.GetWindowFrameScreenCg(macDrop);
        global::AwAUI.Rect popFrame = default;
        if (_popoverWindow?.IsVisible == true && _popoverWindow.Host?.Window is global::AwAUI.MacOS.MacWindow macPop)
            popFrame = MacWindowChromeBridge.GetWindowFrameScreenCg(macPop);
        return new FileDeliveryDiagnostic(
            state, ix, iy, polls, starts, cc,
            _dropWindow?.IsVisible == true, dropFrame,
            _popoverWindow?.IsVisible == true, popFrame,
            _delivery.StagedPaths.ToArray());
    }

    public readonly record struct FileDeliveryDiagnostic(
        int State,
        double IconX,
        double IconY,
        int Polls,
        int Starts,
        int ChangeCount,
        bool DropVisible,
        global::AwAUI.Rect DropFrame,
        bool PopoverVisible,
        global::AwAUI.Rect PopoverFrame,
        string[] StagedPaths);

    private void ReleaseWindows()
    {
        CancelDropWindowRelease();
        try { _dropWindow?.Close(); } catch { }
        _dropWindow = null;
        _dropView = null;
        _dropPrepared = false;
        _incomingDrag = false;

        try { _popoverView?.Suspend(); } catch { }
        if (_ownsPreview && _preview is IDisposable disposablePreview)
        {
            try { disposablePreview.Dispose(); } catch { }
        }
        try { _popoverWindow?.Close(); } catch { }
        try { _popoverView?.Dispose(); } catch { }
        try { _files?.Dispose(); } catch { }
        try { _scope?.Dispose(); } catch { }
        _popoverWindow = null;
        _popoverView = null;
        _popoverPrepared = false;
        _files = null;
        _preview = null;
        _ownsPreview = false;
        _scope = null;

        _statusItem?.Dispose();
        _statusItem = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (ReferenceEquals(Current, this))
            Current = null;
        _delivery.EnabledChanged -= _enabledChangedHandler;
        _delivery.StagingChanged -= _stagingChangedHandler;
        if (FeatureAccess.Current is { } access)
            access.Changed -= _accessChangedHandler;
        FileDragService.DragPhaseChanged -= _dragPhaseChangedHandler;
        FileDragService.DragStateChanged -= _dragStateChangedHandler;
        MacFileDeliveryStatusItem.ClearStagingAccess();
        ReleaseWindows();
    }

    [DllImport(LibObjC)]
    private static extern IntPtr sel_registerName(string name);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern IntPtr objc_msgSend(IntPtr receiver, IntPtr sel);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_double(IntPtr receiver, IntPtr sel, double value);

    [DllImport(LibObjC, EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_bool(IntPtr receiver, IntPtr sel, [MarshalAs(UnmanagedType.I1)] bool value);
}
