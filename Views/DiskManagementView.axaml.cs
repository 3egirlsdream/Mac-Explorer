using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Platforms.MacOS;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Disk Management view matching Views/DiskManagementView.axaml &amp; Assets/DiskManagementStyles.axaml 1:1:
/// left floating 232px rounded card rail (var(--shadow-settings)) grouped by 内置 / 外置 / 磁盘映像
/// with 5px #2463D4 capacity bars and light blue rounded selected pill;
/// right detail pane with 28px drive icon, secondary compact Open/Eject/More actions,
/// bare capacity bar summary (no card wrapper), basic settings-group card, and collapsible 技术信息 expander.
/// </summary>
public sealed class DiskManagementView : global::AwAUI.UI.Component
{
    private const string SheetName = "macexplorer.disk-management";
    internal const string DiskUtilityBundleId = "com.apple.DiskUtility";
    internal static readonly TimeSpan DefaultRefreshInterval = TimeSpan.FromSeconds(5);
    private static bool _stylesRegistered;

    private readonly object _lifecycleLock = new();
    private readonly FileListViewModel? _fileList;
    private Action<string> _navigate;
    private IDiskInformationService? _diskInfoService;
    private IVolumeMonitorService? _volumeService;
    private IClipboardService? _clipboardService;
    private IApplicationLauncherService? _launcherService;
    private LocalizationService? _languageService;

    private readonly TimeSpan _refreshInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Action<Action>? _uiPostOverride;
    private readonly Func<bool> _isMacOs;
    private readonly Func<string, string?> _resolveApplicationPath;
    private readonly Func<Uri, Task<bool>>? _launchUriOverride;
    private readonly Action<string>? _errorToastOverride;
    private readonly Func<bool>? _hostVisibleOverride;
    private readonly Action? _onTestInvalidated;

    private List<DiskInfo> _disks = [];
    private DiskInfo? _selectedDisk;
    private string? _selectedIdentity;
    private bool _isDisconnected;
    private bool _loading;
    private bool _refreshing;
    private bool _ejecting;
    private bool _technicalExpanded;
    private bool _showMoreMenu;
    private bool _compact;
    private bool _showDetail;
    private readonly Ref<Element> _diskLayoutRef = new();
    private readonly Ref<Element> _backRef = new();
    private readonly Ref<Element> _moreBtnRef = new();
    private readonly ScrollController _diskListScroll = new();
    private readonly ScrollController _diskDetailScroll = new();
    private Action<ScrollEvent>? _diskDetailScrollDismissHandler;
    private bool _buildingFullRoot;
    private DiskInfo? _pendingMoreMenuDisk;
    private readonly Ref<Element> _selectedDiskRowRef = new();
    private long _focusRequestVersion;
    private DispatcherTimer? _layoutWatch;
    internal bool IsCompactForTesting => _compact;
    internal bool IsShowingDetailForTesting => _showDetail;
    internal void SetLayoutWidthForTesting(float width) => ApplyLayoutWidth(width);
    private string? _error;
    private bool _isVisible = true;
    private bool _listening;
    private bool _testMounted;
    private long _activityGeneration;
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _pollCts;
    private Task? _pollLoopTask;
    private Action? _volumesChangedHandler;
    private Action? _languageChangedHandler;
    private global::AwAUI.UI.Window? _attachedWindow;
    private Action<global::AwAUI.UI.Window, bool>? _windowActiveChangedHandler;
    private Action<global::AwAUI.UI.Window>? _windowOpenedHandler;

    static DiskManagementView()
    {
        EnsureStyles();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.disk-list-pane {
  position: relative;
  width: 232px;
  min-width: 232px;
  flex-shrink: 0;
  margin: 12px 8px 12px 12px;
  border-radius: 12px;
  background: transparent;
  box-shadow: none;
  display: flex;
  flex-direction: column;
  overflow: visible;
}
.disk-list-clip-inner {
  position: relative;
  z-index: 1;
  border-radius: 12px;
  overflow: hidden;
  display: flex;
  flex-direction: column;
  flex: 1;
  min-height: 0;
  background: var(--dialog-group-bg);
}
.disk-list-scroll {
  flex: 1;
  overflow-y: auto;
  padding: 0 8px 8px 8px;
  display: flex;
  flex-direction: column;
}
.disk-group-label {
  font-size: 11px;
  font-weight: 400;
  color: var(--text-muted);
  padding: 8px 10px 4px 10px;
  user-select: none;
}
.disk-row {
  display: flex;
  flex-direction: row;
  align-items: flex-start;
  gap: 8px;
  padding: 8px 10px;
  margin-bottom: 4px;
  border-radius: 6px;
  background: transparent;
  cursor: pointer;
  transition: background-color 110ms ease;
}
.disk-row:hover {
  background: var(--interaction-hover);
}
.disk-row.selected {
  background: var(--interaction-selected);
}
.disk-row.selected:hover {
  background: var(--interaction-selected-hover);
}
.disk-capacity-track {
  width: 100%;
  border-radius: 999px;
  background: var(--dialog-divider);
  overflow: hidden;
}
.disk-capacity-fill {
  height: 100%;
  border-radius: 999px;
  background: var(--accent);
}
.disk-detail-pane {
  flex: 1;
  min-width: 0;
  display: flex;
  flex-direction: column;
  padding: 16px;
  overflow-y: auto;
}
.disk-field-row {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  gap: 16px;
  min-height: 30px;
  padding: 6px 0;
  border-bottom: 1px solid var(--dialog-divider);
  font-size: 12px;
}
.disk-field-row:last-child {
  border-bottom: none;
}
.disk-expander-btn {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  width: 100%;
  padding: 6px 2px;
  border-radius: 6px;
  cursor: pointer;
  color: var(--text-primary);
  font-size: 13px;
  font-weight: 500;
  user-select: none;
}
.disk-expander-btn:hover {
  background: var(--interaction-hover);
}
.disk-more-popover {
  position: absolute;
  top: 32px;
  left: 0;
  min-width: 148px;
  overflow: visible;
  background: transparent;
  box-shadow: none;
  display: flex;
  flex-direction: column;
  z-index: 40;
}
.disk-more-item {
  height: 30px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  padding: 0 10px;
  border-radius: 6px;
  font-size: 13px;
  color: var(--text-primary);
  cursor: pointer;
  white-space: nowrap;
}
.disk-more-item:hover {
  background: var(--interaction-hover);
}
""", SheetName);
    }

    public DiskManagementView(FileListViewModel fileList, Action<string> navigate)
        : this(
            fileList,
            navigate,
            diskInfoService: null,
            volumeService: null,
            clipboardService: null,
            launcherService: null)
    {
    }

    internal DiskManagementView(
        FileListViewModel? fileList,
        Action<string>? navigate,
        IDiskInformationService? diskInfoService = null,
        IVolumeMonitorService? volumeService = null,
        IClipboardService? clipboardService = null,
        IApplicationLauncherService? launcherService = null,
        TimeSpan? refreshInterval = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        Action<Action>? uiPostOverride = null,
        Func<bool>? isMacOs = null,
        Func<string, string?>? resolveApplicationPath = null,
        Func<Uri, Task<bool>>? launchUriAsync = null,
        Action<string>? showErrorToast = null,
        Func<bool>? hostVisibleOverride = null,
        Action? onInvalidated = null)
    {
        _fileList = fileList;
        _navigate = navigate ?? (_ => { });
        _diskInfoService = diskInfoService;
        _volumeService = volumeService;
        _clipboardService = clipboardService;
        _launcherService = launcherService;
        _refreshInterval = refreshInterval is { } interval && interval > TimeSpan.Zero ? interval : DefaultRefreshInterval;
        _delayAsync = delayAsync ?? (static (delay, ct) => Task.Delay(delay, ct));
        _uiPostOverride = uiPostOverride;
        _isMacOs = isMacOs ?? OperatingSystem.IsMacOS;
        _resolveApplicationPath = resolveApplicationPath ?? ResolveApplicationPathDefault;
        _launchUriOverride = launchUriAsync;
        _errorToastOverride = showErrorToast;
        _hostVisibleOverride = hostVisibleOverride;
        _onTestInvalidated = onInvalidated;
    }

    internal bool IsListening => _listening;
    internal bool IsRefreshing => _refreshing;
    internal bool IsLoading => _loading;
    internal bool IsEjecting => _ejecting;
    internal bool IsMoreMenuOpen => _showMoreMenu;
    internal IReadOnlyList<DiskInfo> DisksSnapshot => _disks;
    internal DiskInfo? SelectedDiskSnapshot => _selectedDisk;
    internal string? SelectedIdentity => _selectedIdentity;
    internal bool IsDisconnected => _isDisconnected;
    internal bool CanOpen => _selectedDisk != null && !_isDisconnected;
    internal bool CanEject => _selectedDisk is { CanEject: true } && !_isDisconnected && !_ejecting;
    internal string? ErrorMessage => _error;
    internal Task? PollLoopTaskForTesting => _pollLoopTask;

    private bool IsActiveHost => IsMounted || _testMounted;

    private bool IsHostWindowVisible()
    {
        if (_hostVisibleOverride != null)
            return _hostVisibleOverride();
        var window = _attachedWindow ?? Root?.Host?.TopLevel;
        if (window == null) return true;
        return !window.IsClosed
            && window.IsVisible
            && window.WindowState != global::AwAUI.Platform.WindowState.Minimized;
    }

    private bool IsEffectivelyActive => IsActiveHost && _isVisible && IsHostWindowVisible();

    private bool IsGenerationActive(long generation)
        => _listening && IsEffectivelyActive && Volatile.Read(ref _activityGeneration) == generation;

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is DiskManagementView next && ReferenceEquals(_fileList, next._fileList);

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
        => other is DiskManagementView next && ReferenceEquals(_fileList, next._fileList);

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not DiskManagementView next) return;
        _navigate = next._navigate;
    }

    internal void SetVisible(bool visible)
    {
        if (_isVisible == visible) return;
        if (!visible)
            Interlocked.Increment(ref _focusRequestVersion);
        _isVisible = visible;
        UpdateActivity();
    }

    internal void UpdateActivity()
    {
        var active = IsEffectivelyActive;
        if (active == _listening) return;
        if (active)
            ActivateListening();
        else
            DeactivateListening();
    }

    internal void MountForTesting()
    {
        _testMounted = true;
        OnMount();
    }

    internal void UnmountForTesting()
    {
        OnUnmount();
        _testMounted = false;
    }

    internal void OpenMoreMenuForTesting() => _showMoreMenu = true;
    internal Node BuildForTesting() => Build();
    internal Div BuildDiskListForTesting()
    {
        List<DiskInfo> disks;
        DiskInfo? active;
        bool isDisconnected;
        lock (_lifecycleLock)
        {
            disks = _disks;
            active = _selectedDisk;
            isDisconnected = _isDisconnected;
        }
        return BuildDiskListScroll(disks, active, isDisconnected, ThemeStylesheet.IsDark ? "#94A3B8" : "#59606B");
    }
    internal Div BuildDetailPaneForTesting()
    {
        DiskInfo? active;
        bool isDisconnected;
        lock (_lifecycleLock)
        {
            active = _selectedDisk;
            isDisconnected = _isDisconnected;
        }
        var dark = ThemeStylesheet.IsDark;
        return BuildDetailPane(
            active,
            isDisconnected,
            dark,
            ThemeStylesheet.IsThemedBackdrop,
            dark ? "#94A3B8" : "#59606B",
            dark ? "#8AB4FF" : "#2463D4");
    }
    internal bool SelectDiskForTesting(string identity)
    {
        DiskInfo? target;
        lock (_lifecycleLock)
        {
            target = _disks.FirstOrDefault(d => string.Equals(d.Identity, identity, StringComparison.Ordinal));
        }
        if (target == null) return false;
        SelectDisk(target);
        return true;
    }
    internal void OpenDiskForTesting(DiskInfo? disk = null) => OpenDisk(disk ?? _selectedDisk);
    internal IReadOnlyList<Div> BuildMoreMenuItemsForTesting(DiskInfo active)
        => BuildMoreMenuItems(active);
    internal Task RefreshForTestingAsync(bool showProgress = false) => RefreshAsync(showProgress);
    internal Task EjectForTestingAsync(DiskInfo disk) => EjectAsync(disk);
    internal void AdoptPropsForTesting(DiskManagementView next) => AdoptProps(next);

    protected override void OnMount()
    {
        base.OnMount();
        // Explicit test mounts must use injected services only, never the live application volume monitor.
        var sp = _testMounted ? null : global::MacExplorer.App.Services;
        _diskInfoService ??= sp?.GetService<IDiskInformationService>();
        _volumeService ??= sp?.GetService<IVolumeMonitorService>();
        _clipboardService ??= sp?.GetService<IClipboardService>();
        _launcherService ??= sp?.GetService<IApplicationLauncherService>();

        AttachWindowListeners();
        _diskDetailScrollDismissHandler = _ =>
        {
            if (!_showMoreMenu) return;
            _showMoreMenu = false;
            RequestRender();
        };
        _diskDetailScroll.Scrolled += _diskDetailScrollDismissHandler;
        UpdateActivity();
        if (!_testMounted)
        {
            _layoutWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _layoutWatch.Tick += (_, _) => MeasureDiskLayout();
            _layoutWatch.Start();
            Dispatcher.UIThread.Post(MeasureDiskLayout, DispatcherPriority.Loaded);
        }
    }

    protected override void OnUnmount()
    {
        Interlocked.Increment(ref _focusRequestVersion);
        _layoutWatch?.Dispose();
        _layoutWatch = null;
        if (_diskDetailScrollDismissHandler != null)
            _diskDetailScroll.Scrolled -= _diskDetailScrollDismissHandler;
        _diskDetailScrollDismissHandler = null;
        DetachWindowListeners();
        DeactivateListening();
        base.OnUnmount();
    }

    private void AttachWindowListeners()
    {
        DetachWindowListeners();
        _attachedWindow = Root?.Host?.TopLevel;
        if (_attachedWindow != null)
        {
            _windowActiveChangedHandler = (_, _) => PostToUi(UpdateActivity);
            _attachedWindow.IsActiveChanged += _windowActiveChangedHandler;
            _windowOpenedHandler = _ => PostToUi(UpdateActivity);
            _attachedWindow.Opened += _windowOpenedHandler;
        }
    }

    private void DetachWindowListeners()
    {
        if (_attachedWindow != null && _windowActiveChangedHandler != null)
            _attachedWindow.IsActiveChanged -= _windowActiveChangedHandler;
        if (_attachedWindow != null && _windowOpenedHandler != null)
            _attachedWindow.Opened -= _windowOpenedHandler;
        _attachedWindow = null;
        _windowActiveChangedHandler = null;
        _windowOpenedHandler = null;
    }

    private void ActivateListening()
    {
        long generation;
        CancellationTokenSource pollCts;
        lock (_lifecycleLock)
        {
            if (_listening) return;
            _listening = true;
            generation = Interlocked.Increment(ref _activityGeneration);
            pollCts = new CancellationTokenSource();
            _pollCts = pollCts;
        }

        if (_volumeService != null)
        {
            var capturedGeneration = generation;
            _volumesChangedHandler = () => PostToUi(() =>
            {
                if (IsGenerationActive(capturedGeneration))
                    TriggerRefresh(showProgress: false);
            });
            _volumeService.VolumesChanged += _volumesChangedHandler;
        }

        _languageService = LocalizationService.Current;
        if (_languageService != null)
        {
            var capturedGeneration = generation;
            _languageChangedHandler = () => PostToUi(() =>
            {
                if (IsGenerationActive(capturedGeneration))
                    RequestRender();
            });
            _languageService.LanguageChanged += _languageChangedHandler;
        }

        var initialTask = RefreshAsync(showProgress: _disks.Count == 0 && _selectedDisk == null, skipIfBusy: false, expectedGeneration: generation);
        GC.KeepAlive(initialTask);

        var pollTask = RunPollLoopAsync(pollCts, generation);
        _pollLoopTask = pollTask;
        GC.KeepAlive(pollTask);
    }

    private void DeactivateListening()
    {
        CancellationTokenSource? pollCts;
        CancellationTokenSource? loadCts;
        var hadMenuOpen = false;
        lock (_lifecycleLock)
        {
            Interlocked.Increment(ref _activityGeneration);
            _listening = false;
            pollCts = _pollCts;
            _pollCts = null;
            loadCts = _loadCts;
            _loadCts = null;
            _refreshing = false;
            _loading = false;
            hadMenuOpen = _showMoreMenu;
            _showMoreMenu = false;
        }

        if (_volumeService != null && _volumesChangedHandler != null)
            _volumeService.VolumesChanged -= _volumesChangedHandler;
        _volumesChangedHandler = null;

        if (_languageService != null && _languageChangedHandler != null)
            _languageService.LanguageChanged -= _languageChangedHandler;
        _languageChangedHandler = null;
        _languageService = null;

        if (pollCts != null)
        {
            try { pollCts.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (loadCts != null)
        {
            try { loadCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (hadMenuOpen && IsActiveHost)
            RequestRender();
    }

    private async Task RunPollLoopAsync(CancellationTokenSource pollCts, long generation)
    {
        var token = pollCts.Token;
        try
        {
            while (!token.IsCancellationRequested && _listening && Volatile.Read(ref _activityGeneration) == generation)
            {
                await _delayAsync(_refreshInterval, token).ConfigureAwait(false);
                if (token.IsCancellationRequested || !_listening || Volatile.Read(ref _activityGeneration) != generation)
                    break;

                if (!IsEffectivelyActive)
                    continue;

                var tickTask = await InvokeOnUiAsync(() =>
                {
                    if (token.IsCancellationRequested || !IsGenerationActive(generation) || _refreshing || _ejecting)
                        return Task.CompletedTask;
                    return RefreshAsync(showProgress: false, skipIfBusy: true, expectedGeneration: generation);
                }, token).ConfigureAwait(false);

                await tickTask.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            // Individual refresh failures are handled inside RefreshAsync.
        }
        finally
        {
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_pollCts, pollCts))
                    _pollCts = null;
            }
            pollCts.Dispose();
        }
    }

    private void PostToUi(Action action)
    {
        if (_uiPostOverride != null)
            _uiPostOverride(action);
        else
            Dispatcher.UIThread.Post(action);
    }

    private async Task<T> InvokeOnUiAsync<T>(Func<T> func, CancellationToken cancellationToken = default)
    {
        if (_uiPostOverride != null)
        {
            var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = cancellationToken.CanBeCanceled
                ? cancellationToken.Register(static state => ((TaskCompletionSource<T>)state!).TrySetCanceled(), tcs)
                : default;
            _uiPostOverride(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled();
                    return;
                }
                try { tcs.TrySetResult(func()); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            return await tcs.Task.ConfigureAwait(false);
        }

        if (Dispatcher.UIThread.CheckAccess())
            return func();

        return await Dispatcher.UIThread.InvokeAsync(func).ConfigureAwait(false);
    }

    private void RequestRender()
    {
        if (IsMounted) Invalidate();
        _onTestInvalidated?.Invoke();
    }

    private void TriggerRefresh(bool showProgress)
    {
        var task = RefreshAsync(showProgress);
        GC.KeepAlive(task);
    }

    private async Task RefreshAsync(bool showProgress, bool skipIfBusy = false, long? expectedGeneration = null)
    {
        CancellationTokenSource? previous;
        CancellationTokenSource cts;
        long generation;
        lock (_lifecycleLock)
        {
            if (!_listening || !IsEffectivelyActive)
                return;
            generation = Volatile.Read(ref _activityGeneration);
            if (expectedGeneration.HasValue && expectedGeneration.Value != generation)
                return;
            if (skipIfBusy && (_refreshing || _ejecting))
                return;

            previous = _loadCts;
            cts = new CancellationTokenSource();
            _loadCts = cts;
            _refreshing = true;
            _loading = showProgress;
        }

        if (previous != null)
        {
            try { previous.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (IsActiveHost) RequestRender();

        var token = cts.Token;
        try
        {
            IReadOnlyList<DiskInfo> fetched;
            if (_diskInfoService != null)
            {
                fetched = await _diskInfoService.GetMountedDisksAsync(token).ConfigureAwait(false);
            }
            else
            {
                fetched = BuildFallbackDisks();
            }

            if (token.IsCancellationRequested || !IsGenerationActive(generation))
                return;

            var ordered = fetched
                .OrderBy(d => d.IsDiskImage ? 2 : d.IsExternal ? 1 : 0)
                .ThenBy(d => d.Path == "/" ? 0 : 1)
                .ThenBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToList();

            await InvokeOnUiAsync(() =>
            {
                lock (_lifecycleLock)
                {
                    if (token.IsCancellationRequested || !IsGenerationActive(generation) || !ReferenceEquals(_loadCts, cts))
                        return false;

                    _disks = ordered;
                    _error = null;
                    ApplySelectionAfterRefreshLocked(ordered);
                    return true;
                }
            }, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            if (token.IsCancellationRequested || !IsGenerationActive(generation))
                return;

            try
            {
                await InvokeOnUiAsync(() =>
                {
                    lock (_lifecycleLock)
                    {
                        if (token.IsCancellationRequested || !IsGenerationActive(generation) || !ReferenceEquals(_loadCts, cts))
                            return false;

                        if (_disks.Count == 0 && _fileList != null)
                            _disks = BuildFallbackDisks();
                        if (_selectedDisk == null)
                        {
                            var first = _disks.FirstOrDefault();
                            _selectedDisk = first;
                            _selectedIdentity = first?.Identity;
                            _isDisconnected = false;
                        }
                        _error = ex.Message;
                        return true;
                    }
                }, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
        }
        finally
        {
            var shouldRender = false;
            lock (_lifecycleLock)
            {
                if (ReferenceEquals(_loadCts, cts))
                {
                    _loadCts = null;
                    _refreshing = false;
                    _loading = false;
                    shouldRender = IsGenerationActive(generation);
                }
            }

            cts.Dispose();

            if (shouldRender)
            {
                PostToUi(() =>
                {
                    if (IsGenerationActive(generation))
                        RequestRender();
                });
            }
        }
    }

    private List<DiskInfo> BuildFallbackDisks()
    {
        var list = new List<DiskInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, string path, bool isExternal, bool isDiskImage, bool canEject)
        {
            if (!seen.Add(path)) return;
            string format = "APFS";
            long? total = null;
            long? free = null;
            try
            {
                var di = new DriveInfo(path);
                if (di.IsReady)
                {
                    format = string.IsNullOrWhiteSpace(di.DriveFormat) ? "APFS" : di.DriveFormat;
                    if (di.TotalSize > 0)
                    {
                        total = di.TotalSize;
                        free = di.AvailableFreeSpace;
                    }
                }
            }
            catch { }

            list.Add(new DiskInfo
            {
                Identity = path,
                Path = path,
                Name = name,
                Format = format,
                TotalBytes = total,
                FreeBytes = free,
                AvailableBytes = free,
                IsReadOnly = path == "/",
                IsExternal = isExternal,
                IsDiskImage = isDiskImage,
                CanEject = canEject
            });
        }

        if (_fileList == null)
            return list;

        foreach (var d in _fileList.VisibleLocalDiskTreeItems)
            Add(d.DisplayName, d.Path, false, false, false);
        if (list.Count == 0)
            Add("Macintosh HD", "/", false, false, false);
        foreach (var v in _fileList.ExternalVolumes)
        {
            var name = string.IsNullOrWhiteSpace(v.DisplayName) ? Path.GetFileName(v.Path) : v.DisplayName;
            Add(name, v.Path, true, false, true);
        }

        return list;
    }

    private void MeasureDiskLayout()
    {
        if (!IsMounted || !_isVisible) return;
        var width = _diskLayoutRef.Current?.GetBoundingClientRect().Width ?? 0;
        ApplyLayoutWidth(width);
    }

    private void ApplyLayoutWidth(float width)
    {
        if (!float.IsFinite(width) || width <= 0) return;
        var compact = width < 720f;
        if (_compact == compact) return;
        Interlocked.Increment(ref _focusRequestVersion);
        _compact = compact;
        _showDetail = false;
        _showMoreMenu = false;
        RequestRender();
    }

    private void FocusDiskControl(bool back)
    {
        if (!IsMounted) return;
        var root = Root;
        if (root == null) return;
        var requestVersion = Interlocked.Increment(ref _focusRequestVersion);
        var selectedIdentity = _selectedIdentity;
        var focusAtRequest = root.FocusManager.FocusedElement;
        root.RequestAfterLayout(() =>
            ApplyDiskFocusRequest(root, requestVersion, back, selectedIdentity, focusAtRequest));
    }

    private void ApplyDiskFocusRequest(
        global::AwAUI.UI.UIRoot root,
        long requestVersion,
        bool back,
        string? selectedIdentity,
        Element? focusAtRequest)
    {
        if (!IsMounted || !_isVisible || !ReferenceEquals(Root, root)) return;
        if (Interlocked.Read(ref _focusRequestVersion) != requestVersion) return;
        if (back)
        {
            if (!_compact || !_showDetail) return;
        }
        else
        {
            if (_compact && _showDetail) return;
            if (!string.Equals(_selectedIdentity, selectedIdentity, StringComparison.Ordinal)) return;
        }

        var target = back ? _backRef.Current : _selectedDiskRowRef.Current;
        if (target == null || !target.IsAttached) return;

        var currentFocus = root.FocusManager.FocusedElement;
        if (currentFocus != null
            && !ReferenceEquals(currentFocus, focusAtRequest)
            && !ReferenceEquals(currentFocus, target))
            return;
        if (ReferenceEquals(currentFocus, target)) return;
        if (!target.Focus()) return;
        if (!back)
            _ = _diskListScroll.ScrollIntoView(target, ScrollAlignment.Nearest);
    }

    private void ShowDiskDetails()
    {
        if (_selectedDisk == null) return;
        _showDetail = true;
        RequestRender();
        if (_compact) FocusDiskControl(back: true);
    }

    private void BackToDiskList()
    {
        _showDetail = false;
        _showMoreMenu = false;
        RequestRender();
        FocusDiskControl(back: false);
    }

    private void HandleDiskListKey(KeyEvent e, IReadOnlyList<DiskInfo> disks)
    {
        if (!HandleDiskListKey(e.Key, disks)) return;
        e.PreventDefault(); e.StopPropagation();
    }

    internal bool HandleDiskListKeyForTesting(string key) => HandleDiskListKey(key, _disks);

    private bool HandleDiskListKey(string key, IReadOnlyList<DiskInfo> disks)
    {
        if (disks.Count == 0) return false;
        if (key == "Enter" && _selectedDisk != null)
        {
            ShowDiskDetails();
            return true;
        }
        if (key is not ("ArrowUp" or "ArrowDown" or "Home" or "End")) return false;
        var current = disks.ToList().FindIndex(x => x.Identity == _selectedIdentity);
        var next = key switch
        {
            "Home" => 0,
            "End" => disks.Count - 1,
            "ArrowUp" => Math.Max(0, current - 1),
            _ => Math.Min(disks.Count - 1, current + 1)
        };
        SelectDisk(disks[next]);
        FocusDiskControl(back: false);
        return true;
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var mutedIcon = dark ? "#94A3B8" : "#59606B";
        var accentIcon = dark ? "#8AB4FF" : "#2463D4";
        List<DiskInfo> disks;
        DiskInfo? active;
        bool isDisconnected;
        lock (_lifecycleLock)
        {
            disks = _disks;
            active = _selectedDisk;
            isDisconnected = _isDisconnected;
        }

        var root = new Div
        {
            Ref = _diskLayoutRef,
            Style = "flex:1;position:relative;display:flex;flex-direction:column;min-width:0;min-height:0;overflow:visible;background:var(--workspace-content-bg);"
        };

        if (_loading)
        {
            var bar = new Div { Class = "aw-progress-bar", Style = "height:2px;border-radius:0;flex-shrink:0;" };
            bar.Children.Add(new Div { Class = "aw-progress-indeterminate" });
            root.Children.Add(bar);
        }

        if (!string.IsNullOrWhiteSpace(_error))
        {
            root.Children.Add(new Span(_error)
            {
                Style = "margin:8px 16px 0 16px;font-size:12px;color:var(--danger);flex-shrink:0;"
            });
        }

        var layout = new Div
        {
            Style = "flex:1;display:flex;flex-direction:row;min-height:0;overflow:visible;"
        };

        // Left floating 232px rounded card rail (outer-only shadow host + inner rounded clip layer)
        var themed = ThemeStylesheet.IsThemedBackdrop;
        var rail = new Div
        {
            Class = "disk-list-pane",
            Style = _compact ? "width:auto;min-width:0;flex:1;margin:12px;" : null
        };
        rail.Attributes["data-disk-pane"] = "list";
        var railInner = new Div
        {
            Class = "disk-list-clip-inner",
            Style = themed ? "background:transparent;" : null
        };
        var railHdr = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:12px 10px 4px 18px;flex-shrink:0;"
        };
        railHdr.Children.Add(new Span(LocalizationText.Get("disk.list"))
        {
            Style = "font-size:11px;font-weight:600;color:var(--text-muted);"
        });
        var refreshBtn = GlobalControls.Button(null, () => TriggerRefresh(showProgress: true), "ghost",
            iconPath: AppIcons.Refresh, iconSize: 14, title: LocalizationText.Get("ui.344"), isIconOnly: true, enabled: !_refreshing);
        refreshBtn.Attributes["data-disk-action"] = "refresh-manual";
        if (_refreshing)
            refreshBtn.Style = "opacity:0.45;pointer-events:none;";
        railHdr.Children.Add(refreshBtn);
        railInner.Children.Add(railHdr);

        var scroll = BuildDiskListScroll(disks, active, isDisconnected, mutedIcon);
        railInner.Children.Add(AppScrollArea.Wrap(scroll, controller: _diskListScroll, key: "disk-list-scroll-area"));
        if (themed)
        {
            rail.Children.Add(new AwBackdropGlassSurface
            {
                CornerRadius = 12f,
                OuterShadow = ShadowPreset.SettingsSurface,
                RimThickness = 0.5f,
                InlineStyle = "flex:1;min-height:0;width:100%;",
                Child = railInner
            });
        }
        else
        {
            rail.Children.Add(railInner);
            rail.Children.Add(OuterShadowSurface.CreateLayer(ShadowPreset.SettingsSurface, 12f, zIndex: 2));
        }
        if (!_compact || !_showDetail) layout.Children.Add(rail);

        if (!_compact || _showDetail)
        {
            _pendingMoreMenuDisk = null;
            _buildingFullRoot = true;
            Div detail;
            try
            {
                detail = BuildDetailPane(active, isDisconnected, dark, themed, mutedIcon, accentIcon);
            }
            finally
            {
                _buildingFullRoot = false;
            }
            detail.Attributes["data-disk-pane"] = "detail";
            layout.Children.Add(AppScrollArea.Wrap(detail, controller: _diskDetailScroll, key: "disk-detail-scroll-area"));
        }
        root.Children.Add(layout);

        if (_pendingMoreMenuDisk is { } menuDisk)
        {
            _pendingMoreMenuDisk = null;
            AppendMoreMenuOverlay(root, menuDisk);
        }
        return root;
    }

    private void ApplySelectionAfterRefreshLocked(List<DiskInfo> ordered)
    {
        if (_selectedDisk == null)
        {
            var first = ordered.FirstOrDefault();
            _selectedDisk = first;
            _selectedIdentity = first?.Identity;
            _isDisconnected = false;
            return;
        }

        var matched = ordered.FirstOrDefault(d => string.Equals(d.Identity, _selectedDisk.Identity, StringComparison.Ordinal));
        if (matched != null)
        {
            _selectedDisk = matched;
            _selectedIdentity = matched.Identity;
            _isDisconnected = false;
        }
        else
        {
            _isDisconnected = true;
            _showMoreMenu = false;
        }
    }

    private void SelectDisk(DiskInfo disk)
    {
        lock (_lifecycleLock)
        {
            _selectedDisk = disk;
            _selectedIdentity = disk.Identity;
            _isDisconnected = false;
            _showMoreMenu = false;
            _error = null;
        }
        RequestRender();
    }

    private bool CanOpenDisk(DiskInfo? disk)
    {
        if (disk == null || string.IsNullOrWhiteSpace(disk.Path))
            return false;
        lock (_lifecycleLock)
        {
            if (_isDisconnected || _selectedDisk == null)
                return false;
            if (!string.Equals(_selectedIdentity, disk.Identity, StringComparison.Ordinal))
                return false;
            return _disks.Any(d =>
                string.Equals(d.Identity, disk.Identity, StringComparison.Ordinal)
                && string.Equals(d.Path, disk.Path, StringComparison.Ordinal));
        }
    }

    private bool CanEjectDisk(DiskInfo? disk)
    {
        if (disk == null || !disk.CanEject)
            return false;
        lock (_lifecycleLock)
        {
            if (_isDisconnected || _selectedDisk == null)
                return false;
            if (!string.Equals(_selectedIdentity, disk.Identity, StringComparison.Ordinal))
                return false;
            return _disks.Any(d =>
                string.Equals(d.Identity, disk.Identity, StringComparison.Ordinal)
                && string.Equals(d.Path, disk.Path, StringComparison.Ordinal)
                && d.CanEject);
        }
    }

    private void OpenDisk(DiskInfo? disk)
    {
        if (!CanOpenDisk(disk))
            return;
        _navigate(disk!.Path);
    }

    private Div BuildDiskListScroll(IReadOnlyList<DiskInfo> disks, DiskInfo? active, bool isDisconnected, string mutedIcon)
    {
        var scroll = new Div
        {
            Class = "disk-list-scroll",
            TabIndex = 0,
            OnKeyDown = e => HandleDiskListKey(e, disks)
        };
        scroll.Attributes["data-disk-role"] = "keyboard-list";
        string? prevGroup = null;
        foreach (var disk in disks)
        {
            var group = GetGroupLabel(disk);
            if (group != prevGroup)
            {
                scroll.Children.Add(new Span(group) { Class = "disk-group-label" });
                prevGroup = group;
            }

            var isSel = !isDisconnected && active != null && string.Equals(disk.Identity, active.Identity, StringComparison.Ordinal);
            var targetDisk = disk;
            var row = new Div
            {
                Class = isSel ? "disk-row selected" : "disk-row",
                Ref = isSel ? _selectedDiskRowRef : null,
                TabIndex = isSel ? 0 : -1,
                OnClick = e =>
                {
                    e.StopPropagation();
                    SelectDisk(targetDisk);
                    ShowDiskDetails();
                    if (!_compact) FocusDiskControl(back: false);
                }
            };
            row.Attributes["title"] = disk.Name;
            row.Attributes["data-disk-identity"] = disk.Identity;

            var iconWrap = new Div { Style = "width:20px;height:20px;margin-top:2px;flex-shrink:0;display:flex;align-items:center;justify-content:center;" };
            iconWrap.Children.Add(FluentIcon.Create(AppIcons.ExternalDrive, 20, mutedIcon));
            row.Children.Add(iconWrap);

            var col = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:5px;" };
            col.Children.Add(new Span(disk.Name)
            {
                Style = "font-size:13px;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            if (HasCapacity(disk))
            {
                var track = new Div { Class = "disk-capacity-track", Style = "height:5px;" };
                track.Children.Add(new Div
                {
                    Class = "disk-capacity-fill",
                    Style = $"width:{disk.UsedPercent:0.##}%;"
                });
                col.Children.Add(track);
            }
            col.Children.Add(new Span(LocalizationText.Get("disk.available-of", FormatBytes(disk.AvailableBytes), FormatBytes(disk.TotalBytes)))
            {
                Style = "font-size:11px;color:var(--text-muted);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
            });

            row.Children.Add(col);
            scroll.Children.Add(row);
        }

        return scroll;
    }

    private Div BuildDetailPane(DiskInfo? active, bool isDisconnected, bool dark, bool themed, string mutedIcon, string accentIcon)
    {
        // Right detail pane
        var detail = new Div
        {
            Class = "disk-detail-pane",
            OnClick = _ =>
            {
                if (_showMoreMenu)
                {
                    _showMoreMenu = false;
                    Invalidate();
                }
            }
        };

        if (_compact)
        {
            var back = GlobalControls.Button(LocalizationText.Get("disk.back"), BackToDiskList,
                "ghost", compact: true);
            back.Ref = _backRef;
            back.Attributes["data-disk-action"] = "back";
            MakeKeyboardButton(back, true, BackToDiskList);
            detail.Children.Add(back);
        }

        if (active == null)
        {
            detail.Children.Add(new Span(LocalizationText.Get(_loading ? "disk.loading" : "disk.empty"))
            {
                Style = "font-size:13px;color:var(--text-muted);margin:16px 0;"
            });
            return detail;
        }

        detail.Attributes["data-selected-identity"] = active.Identity;
        detail.Attributes["data-disk-state"] = isDisconnected ? "disconnected" : "connected";

        // Header: 28px drive icon + Name (18px medium) + Status subtitle
        var hdr = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;margin-bottom:12px;" };
        hdr.Children.Add(FluentIcon.Create(AppIcons.ExternalDrive, 28, mutedIcon));
        var titleCol = new Div { Style = "flex:1;min-width:0;display:flex;flex-direction:column;gap:4px;" };
        var titleSpan = new Span(active.Name)
        {
            Style = "font-size:18px;font-weight:500;color:var(--text-primary);overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        };
        titleSpan.Attributes["title"] = active.Name;
        titleCol.Children.Add(titleSpan);
        var statusParts = new List<string> { GetGroupLabel(active), FormatKind(active.Format) };
        if (active.IsReadOnly is { } ro)
            statusParts.Add(LocalizationText.Get(ro ? "disk.read-only" : "disk.read-write"));
        titleCol.Children.Add(new Span(string.Join(" · ", statusParts))
        {
            Style = "font-size:12px;color:var(--text-muted);"
        });
        hdr.Children.Add(titleCol);
        detail.Children.Add(hdr);

        // Actions row: secondary compact 打开 / 弹出 (if ejectable) / ⋯ menu
        var actions = new Div { Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:center;column-gap:8px;row-gap:4px;margin-bottom:16px;" };
        actions.Attributes["data-disk-role"] = "detail-actions";
        var canOpen = !isDisconnected;
        var openTarget = active;
        var openBtn = GlobalControls.Button(LocalizationText.Get("disk.open"), () => OpenDisk(openTarget), "secondary", compact: true, enabled: canOpen);
        openBtn.Attributes["data-disk-action"] = "open";
        MakeKeyboardButton(openBtn, canOpen, () => OpenDisk(openTarget));
        if (!canOpen)
        {
            openBtn.Style = "opacity:0.5;pointer-events:none;";
            openBtn.Attributes["aria-disabled"] = "true";
        }
        actions.Children.Add(openBtn);
        if (active.CanEject)
        {
            var ejectTarget = active;
            var canEject = !isDisconnected && !_ejecting;
            var ejectBtn = GlobalControls.Button(LocalizationText.Get("disk.eject"), () =>
            {
                var task = EjectAsync(ejectTarget);
                GC.KeepAlive(task);
            }, "secondary", compact: true, enabled: canEject);
            ejectBtn.Attributes["data-disk-action"] = "eject";
            MakeKeyboardButton(ejectBtn, canEject, () =>
            {
                var task = EjectAsync(ejectTarget);
                GC.KeepAlive(task);
            });
            if (!canEject)
            {
                ejectBtn.Style = "opacity:0.5;pointer-events:none;";
                ejectBtn.Attributes["aria-disabled"] = "true";
            }
            actions.Children.Add(ejectBtn);
        }

        var moreWrap = new Div { Style = "position:relative;display:inline-flex;flex-shrink:0;" };
        var moreBtn = new Div
        {
            Ref = _moreBtnRef,
            Class = "btn ghost icon-btn",
            Style = "width:28px;height:28px;",
            OnClick = e =>
            {
                e.StopPropagation();
                _showMoreMenu = !_showMoreMenu;
                Invalidate();
            }
        };
        moreBtn.Attributes["data-disk-action"] = "more";
        moreBtn.Attributes["title"] = LocalizationText.Get("disk.more");
        moreBtn.Attributes["aria-label"] = LocalizationText.Get("disk.more");
        MakeKeyboardButton(moreBtn, true, () =>
        {
            _showMoreMenu = !_showMoreMenu;
            Invalidate();
        });
        moreBtn.Children.Add(FluentIcon.Create(AppIcons.MoreHorizontal, 16, mutedIcon));
        moreWrap.Children.Add(moreBtn);

        if (_showMoreMenu)
        {
            if (_buildingFullRoot)
            {
                _pendingMoreMenuDisk = active;
            }
            else
            {
                var (popover, watcher) = BuildMoreMenuContent(active, "z-index:520;");
                moreWrap.Children.Add(popover);
                moreWrap.Children.Add(watcher);
            }
        }
        actions.Children.Add(moreWrap);
        detail.Children.Add(actions);

        if (isDisconnected)
        {
            var disconnectedText = LocalizationText.Get("disk.disconnected");
            var banner = new Div
            {
                Class = "disk-disconnected-banner",
                Style = "margin:0 0 14px 0;font-size:13px;color:var(--text-muted);"
            };
            banner.Attributes["data-disk-state"] = "disconnected";
            banner.Attributes["aria-label"] = disconnectedText;
            banner.Children.Add(new Span(disconnectedText));
            detail.Children.Add(banner);
        }

        // Bare capacity summary (NO card/box wrapper!)
        var capBlock = new Div { Style = "display:flex;flex-direction:column;gap:8px;margin-bottom:14px;" };
        capBlock.Children.Add(new Span(LocalizationText.Get("disk.available-of", FormatBytes(active.AvailableBytes), FormatBytes(active.TotalBytes)))
        {
            Style = "font-size:13px;color:var(--text-primary);"
        });
        if (HasCapacity(active))
        {
            var fullTrack = new Div { Class = "disk-capacity-track", Style = "height:5px;" };
            fullTrack.Children.Add(new Div
            {
                Class = "disk-capacity-fill",
                Style = $"width:{active.UsedPercent:0.##}%;"
            });
            capBlock.Children.Add(fullTrack);
        }
        capBlock.Children.Add(new Span(LocalizationText.Get("disk.free-value", FormatBytes(active.FreeBytes)))
        {
            Style = "font-size:11px;color:var(--text-muted);"
        });
        if (active.IsApfs)
        {
            capBlock.Children.Add(new Span(LocalizationText.Get("disk.apfs-shared"))
            {
                Style = "font-size:11px;color:var(--text-muted);"
            });
        }
        detail.Children.Add(capBlock);

        // Basic Fields settings-group card
        var basicGroup = new Div
        {
            Class = "settings-group",
            Style = themed
                ? "position:relative;z-index:1;box-shadow:none;background:transparent;padding:4px 12px;"
                : "position:relative;z-index:1;box-shadow:none;padding:4px 12px;"
        };
        basicGroup.Children.Add(FieldRow(LocalizationText.Get("disk.format"), FormatKind(active.Format)));
        basicGroup.Children.Add(FieldRow(LocalizationText.Get("disk.total"), FormatBytes(active.TotalBytes)));
        basicGroup.Children.Add(FieldRow(LocalizationText.Get("disk.available"), FormatBytes(active.AvailableBytes)));
        basicGroup.Children.Add(FieldRow(LocalizationText.Get("disk.free"), FormatBytes(active.FreeBytes)));
        basicGroup.Children.Add(FieldRow(LocalizationText.Get("disk.mount-path"), string.IsNullOrWhiteSpace(active.Path) ? "—" : active.Path));
        basicGroup.Children.Add(FieldRow(LocalizationText.Get("disk.access"), active.IsReadOnly is { } readOnly ? LocalizationText.Get(readOnly ? "disk.read-only" : "disk.read-write") : "—"));
        basicGroup.Children.Add(FieldRow(LocalizationText.Get("disk.connection"), string.IsNullOrWhiteSpace(active.Connection) ? "—" : active.Connection));
        detail.Children.Add(WrapSettingsCard(basicGroup, themed, "margin-bottom:12px;"));

        // Collapsible 技术信息 > expander
        var expBtn = new Div
        {
            Class = "disk-expander-btn",
            OnClick = _ =>
            {
                _technicalExpanded = !_technicalExpanded;
                Invalidate();
            }
        };
        expBtn.Children.Add(new Span(LocalizationText.Get("disk.technical")));
        expBtn.Children.Add(FluentIcon.Create(
            _technicalExpanded ? AppIcons.ChevronDown : AppIcons.ChevronRight,
            FluentIcon.TreeChevronSize,
            _technicalExpanded ? accentIcon : FluentIcon.ResolveTreeChevronHex(dark)));
        detail.Children.Add(expBtn);

        if (_technicalExpanded)
        {
            var techWrap = new Div
            {
                Style = "margin-top:8px;margin-left:8px;padding-left:12px;border-left:1px solid var(--workspace-divider);"
            };
            var techGroup = new Div
            {
                Class = "settings-group",
                Style = themed
                    ? "position:relative;z-index:1;box-shadow:none;background:transparent;padding:4px 12px;"
                    : "position:relative;z-index:1;box-shadow:none;padding:4px 12px;"
            };
            techGroup.Children.Add(FieldRow(LocalizationText.Get("disk.device"), DashIfEmpty(active.DeviceIdentifier)));
            techGroup.Children.Add(FieldRow(LocalizationText.Get("disk.uuid"), DashIfEmpty(active.VolumeUuid)));
            techGroup.Children.Add(FieldRow(LocalizationText.Get("disk.container"), DashIfEmpty(active.ContainerIdentifier)));
            techGroup.Children.Add(FieldRow(LocalizationText.Get("disk.model"), DashIfEmpty(active.DeviceName)));
            techWrap.Children.Add(WrapSettingsCard(techGroup, themed));
            detail.Children.Add(techWrap);
        }

        return detail;
    }

    private (Div Popover, LightDismissWatcher Watcher) BuildMoreMenuContent(DiskInfo active, string posStyle)
    {
        var menuPopRef = new Ref<Element>();
        var menuInner = new Div
        {
            Style = "display:flex;flex-direction:column;",
            OnClick = e => e.StopPropagation()
        };
        foreach (var item in BuildMoreMenuItems(active))
            menuInner.Children.Add(item);
        var popover = new Div
        {
            Ref = menuPopRef,
            Class = "disk-more-popover",
            Style = posStyle,
            OnClick = e => e.StopPropagation(),
            Children =
            {
                new AwBackdropGlassSurface
                {
                    CornerRadius = 10f,
                    IsPopupGlass = true,
                    ForceLiveBlur = true,
                    OuterShadow = ShadowPreset.PopupGlass,
                    RimThickness = 0.5f,
                    ContentStyle = "padding:6px;",
                    Child = menuInner
                }
            }
        };
        var watcher = new LightDismissWatcher
        {
            Key = "disk-more-menu-dismiss",
            SurfaceGetter = () => menuPopRef.Current,
            ExcludedElementsGetter = () => [_moreBtnRef.Current],
            OnDismiss = () =>
            {
                if (!_showMoreMenu) return;
                _showMoreMenu = false;
                Invalidate();
            }
        };
        return (popover, watcher);
    }

    private void AppendMoreMenuOverlay(Div root, DiskInfo active)
    {
        var anchor = _moreBtnRef.Current?.GetBoundingClientRect() ?? default;
        var vp = Root?.ViewportSize ?? default;
        var vpW = vp.Width > 1f ? vp.Width : 1280f;
        var vpH = vp.Height > 1f ? vp.Height : 800f;
        string posStyle;
        if (anchor.Width > 0.5f && anchor.Height > 0.5f)
        {
            const float menuW = 160f;
            const float estH = 140f;
            var openBelow = anchor.Bottom + 4f + estH <= vpH - 12f || anchor.Top < estH + 16f;
            var top = openBelow ? anchor.Bottom + 4f : MathF.Max(12f, anchor.Top - estH - 4f);
            var left = Math.Clamp(anchor.Left, 12f, MathF.Max(12f, vpW - menuW - 12f));
            posStyle = $"position:fixed;top:{top:0.##}px;left:{left:0.##}px;right:auto;min-width:148px;z-index:620;";
        }
        else
        {
            posStyle = "position:fixed;top:120px;left:280px;right:auto;min-width:148px;z-index:620;";
        }
        var (popover, watcher) = BuildMoreMenuContent(active, posStyle);
        root.Children.Add(popover);
        root.Children.Add(watcher);
    }

    private static Div WrapSettingsCard(Div card, bool themed, string? hostStyle = null)
    {
        if (themed)
        {
            return new Div
            {
                Style = $"position:relative;overflow:visible;border-radius:10px;display:flex;flex-direction:column;{hostStyle}",
                Children =
                {
                    new AwBackdropGlassSurface
                    {
                        CornerRadius = 10f,
                        OuterShadow = ShadowPreset.SettingsSurface,
                        RimThickness = 0.5f,
                        Child = card
                    }
                }
            };
        }
        return GlobalControls.OuterShadowCard(ShadowPreset.SettingsSurface, 10f, card, hostStyle);
    }

    private static Node FieldRow(string label, string value)
    {
        var row = new Div { Class = "disk-field-row" };
        row.Children.Add(new Span(label) { Style = "color:var(--text-muted);white-space:nowrap;flex-shrink:0;" });
        var val = new Span(value)
        {
            Style = "color:var(--text-primary);text-align:right;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0;"
        };
        val.Attributes["title"] = value;
        row.Children.Add(val);
        return row;
    }

    private static void MakeKeyboardButton(Div button, bool enabled, Action activate)
    {
        button.TabIndex = enabled ? 0 : null;
        button.Attributes["role"] = "button";
        button.Attributes["aria-disabled"] = enabled ? "false" : "true";
        button.OnKeyDown = enabled ? e =>
        {
            if (e.Key is not ("Enter" or " " or "Space" or "Spacebar")
                || e.Modifiers != global::AwAUI.Platform.KeyModifiers.None
                || e.IsComposing)
                return;
            e.PreventDefault();
            e.StopPropagation();
            if (!e.IsRepeat) activate();
        } : null;
    }

    private List<Div> BuildMoreMenuItems(DiskInfo active)
    {
        return
        [
            BuildMenuItem(LocalizationText.Get("disk.copy"), () =>
            {
                _showMoreMenu = false;
                var task = CopyInfoAsync(active);
                GC.KeepAlive(task);
                RequestRender();
            }, actionKey: "copy"),
            BuildMenuItem(LocalizationText.Get("disk.utility"), () =>
            {
                _showMoreMenu = false;
                var task = OpenDiskUtilityAsync();
                GC.KeepAlive(task);
                RequestRender();
            }, actionKey: "disk-utility")
        ];
    }

    private static Div BuildMenuItem(string label, Action onClick, string actionKey)
    {
        var item = new Div
        {
            Class = "disk-more-item",
            OnClick = e => { e.StopPropagation(); onClick(); }
        };
        item.Attributes["aria-label"] = label;
        item.Attributes["data-disk-action"] = actionKey;
        item.Children.Add(new Span(label));
        return item;
    }

    private static string? ResolveApplicationPathDefault(string bundleIdentifier)
        => OperatingSystem.IsMacOS() ? MacSandboxNative.ApplicationPath(bundleIdentifier) : null;

    internal static Uri CreateApplicationUri(string path)
    {
        if (Uri.TryCreate(path, UriKind.Absolute, out var uri))
            return uri;
        if (path.StartsWith('/'))
            return new Uri($"file://{Uri.EscapeDataString(path).Replace("%2F", "/", StringComparison.Ordinal)}");
        return new Uri(path);
    }

    internal async Task<bool> OpenDiskUtilityAsync()
    {
        try
        {
            var path = _isMacOs() ? _resolveApplicationPath(DiskUtilityBundleId) : null;
            if (string.IsNullOrWhiteSpace(path))
            {
                ShowOperationError(LocalizationText.Get("disk.utility-error"));
                return false;
            }

            var uri = CreateApplicationUri(path);
            if (!await LaunchDiskUtilityUriAsync(uri).ConfigureAwait(false))
            {
                ShowOperationError(LocalizationText.Get("disk.utility-error"));
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            ShowOperationError(ex.Message);
            return false;
        }
    }

    private async Task<bool> LaunchDiskUtilityUriAsync(Uri uri)
    {
        if (_launchUriOverride != null)
            return await _launchUriOverride(uri).ConfigureAwait(false);

        var localPath = uri.IsFile ? uri.LocalPath : uri.OriginalString;
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                await Task.Run(() => MacSandboxNative.OpenFile(localPath)).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // Fall back to IApplicationLauncherService if native library is unavailable.
            }
        }

        if (_launcherService == null)
            return false;

        await _launcherService.OpenFileAsync(localPath).ConfigureAwait(false);
        return true;
    }

    private void ShowOperationError(string message)
    {
        var formatted = LocalizationText.Get("disk.operation-error", message);
        if (_errorToastOverride != null)
        {
            _errorToastOverride(formatted);
            return;
        }

        ToastManager.Show(formatted, "error");
    }

    private async Task CopyInfoAsync(DiskInfo disk)
    {
        var text = string.Join(Environment.NewLine,
        [
            disk.Name,
            $"{LocalizationText.Get("disk.format")}: {FormatKind(disk.Format)}",
            $"{LocalizationText.Get("disk.total")}: {FormatBytes(disk.TotalBytes)}",
            $"{LocalizationText.Get("disk.available")}: {FormatBytes(disk.AvailableBytes)}",
            $"{LocalizationText.Get("disk.free")}: {FormatBytes(disk.FreeBytes)}",
            $"{LocalizationText.Get("disk.mount-path")}: {disk.Path}",
            $"{LocalizationText.Get("disk.access")}: {(disk.IsReadOnly is { } ro ? (LocalizationText.Get(ro ? "disk.read-only" : "disk.read-write")) : "—")}",
            $"{LocalizationText.Get("disk.connection")}: {DashIfEmpty(disk.Connection)}",
            $"{LocalizationText.Get("disk.device")}: {DashIfEmpty(disk.DeviceIdentifier)}",
            $"{LocalizationText.Get("disk.uuid")}: {DashIfEmpty(disk.VolumeUuid)}",
            $"{LocalizationText.Get("disk.container")}: {DashIfEmpty(disk.ContainerIdentifier)}",
            $"{LocalizationText.Get("disk.model")}: {DashIfEmpty(disk.DeviceName)}"
        ]);
        try
        {
            if (_clipboardService != null)
                await _clipboardService.CopyTextAsync(text).ConfigureAwait(false);
            ToastManager.Show("已复制磁盘信息", "success", 1600);
        }
        catch (Exception ex)
        {
            ToastManager.Show($"复制失败：{ex.Message}", "error");
        }
    }

    private async Task EjectAsync(DiskInfo disk)
    {
        if (_ejecting || !IsEffectivelyActive || !CanEjectDisk(disk)) return;
        var generation = Volatile.Read(ref _activityGeneration);
        _ejecting = true;
        _error = null;
        RequestRender();
        try
        {
            // Mount paths can be reused. Match the original Avalonia VM's identity check immediately before ejecting.
            var latest = _diskInfoService == null ? null : await _diskInfoService.GetMountedDisksAsync(CancellationToken.None).ConfigureAwait(false);
            if (!IsGenerationActive(generation)) return;
            if (latest == null || !string.Equals(_selectedIdentity, disk.Identity, StringComparison.Ordinal)
                || !latest.Any(item => item.Identity == disk.Identity && item.Path == disk.Path && item.CanEject))
            {
                await InvokeOnUiAsync(() =>
                {
                    if (!IsGenerationActive(generation)) return false;
                    lock (_lifecycleLock)
                    {
                        if (string.Equals(_selectedIdentity, disk.Identity, StringComparison.Ordinal))
                            _isDisconnected = true;
                        _error = LocalizationText.Get("disk.disconnected");
                    }
                    return true;
                }).ConfigureAwait(false);
                return;
            }
            if (_volumeService != null)
            {
                var result = await _volumeService.EjectVolumeWithResultAsync(disk.Path).ConfigureAwait(false);
                if (!IsGenerationActive(generation)) return;
                if (!result.Success)
                {
                    var message = string.IsNullOrWhiteSpace(result.ErrorMessage)
                        ? LocalizationText.Get("disk.eject-error")
                        : result.ErrorMessage;
                    await InvokeOnUiAsync(() =>
                    {
                        if (!IsGenerationActive(generation)) return false;
                        _error = message;
                        return true;
                    }).ConfigureAwait(false);
                    ToastManager.Show(message, "error");
                }
                else
                {
                    ToastManager.Show($"已弹出 {disk.Name}", "success", 1600);
                    await RefreshAsync(showProgress: false, skipIfBusy: false, expectedGeneration: generation).ConfigureAwait(false);
                }
            }
            else if (_fileList?.ExternalVolumes.FirstOrDefault(v => v.Path == disk.Path) is { } vol)
            {
                await _fileList.EjectVolumeAsync(vol).ConfigureAwait(false);
                if (!IsGenerationActive(generation)) return;
                ToastManager.Show($"已弹出 {disk.Name}", "success", 1600);
                await RefreshAsync(showProgress: false, skipIfBusy: false, expectedGeneration: generation).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            if (IsGenerationActive(generation))
            {
                await InvokeOnUiAsync(() =>
                {
                    if (!IsGenerationActive(generation)) return false;
                    _error = ex.Message;
                    return true;
                }).ConfigureAwait(false);
                ToastManager.Show($"弹出失败：{ex.Message}", "error");
            }
        }
        finally
        {
            _ejecting = false;
            PostToUi(() =>
            {
                if (IsGenerationActive(generation)) RequestRender();
            });
        }
    }

    private static bool HasCapacity(DiskInfo disk) => disk.TotalBytes is > 0 && disk.FreeBytes.HasValue;

    private static string GetGroupLabel(DiskInfo disk) =>
        LocalizationText.Get(disk.IsDiskImage ? "disk.image" : disk.IsExternal ? "disk.external" : "disk.internal");

    private static string FormatKind(string? format) => format?.ToLowerInvariant() switch
    {
        "exfat" => "exFAT",
        "hfs" => "HFS+",
        null or "" => "—",
        _ => format.ToUpperInvariant()
    };

    private static string DashIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static string FormatBytes(long? bytes)
    {
        if (!bytes.HasValue || bytes < 0) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var value = (double)bytes.Value;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        return $"{value:0.##} {units[unit]}";
    }
}
