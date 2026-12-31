using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Platform.Windows;
using MacExplorer.AwAUI.Views;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using AwWindow = global::AwAUI.UI.Window;

namespace MacExplorer.AwAUI.Services;

internal enum AwWindowsFileDeliveryTrayAction
{
    None = 0,
    TogglePanel = 1,
    ToggleDropShelf = 2,
    OpenMainWindow = 3
}

/// <summary>
/// Cross-platform message routing, window-class isolation, and label resolution
/// for the independent Windows File Delivery tray icon.
/// Reuses <see cref="AwWindowsTrayMessageMap"/> command IDs and tooltip limits while
/// enabling single left-click toggle and a distinct Win32 window class &amp; icon ID.
/// </summary>
internal static class AwWindowsFileDeliveryMessageMap
{
    internal const string ResidentTrayWindowClassPrefix = "MacExplorer.AwAUI.TrayWindow";
    internal const string DeliveryTrayWindowClassPrefix = "MacExplorer.AwAUI.FileDeliveryTrayWindow";
    internal const uint TrayIconId = 2;

    internal static string BuildWindowClassName(int processId)
        => $"{DeliveryTrayWindowClassPrefix}.{processId}";

    /// <summary>
    /// Classifies Win32 tray callback lParam for File Delivery:
    /// single left-click (<c>WM_LBUTTONUP</c>) or keyboard select (<c>NIN_KEYSELECT</c>) toggles the flyout,
    /// right-click (<c>WM_RBUTTONUP</c>/<c>WM_CONTEXTMENU</c>) opens the 3-item menu,
    /// and double-click is ignored so a fast double-click never double-toggles.
    /// </summary>
    internal static AwWindowsTrayAction ClassifyTrayCallbackMessage(IntPtr lParam)
    {
        var mouseMessage = unchecked((uint)(lParam.ToInt64() & 0xFFFF));
        return mouseMessage switch
        {
            AwWindowsTrayMessageMap.WmLButtonUp or AwWindowsTrayMessageMap.NinKeySelect => AwWindowsTrayAction.OpenMainWindow,
            AwWindowsTrayMessageMap.WmRButtonUp or AwWindowsTrayMessageMap.WmContextMenu => AwWindowsTrayAction.ShowContextMenu,
            _ => AwWindowsTrayAction.None
        };
    }

    internal static AwWindowsFileDeliveryTrayAction ClassifyMenuCommand(uint commandId)
        => MapTrayAction(AwWindowsTrayMessageMap.ClassifyMenuCommand(commandId));

    internal static AwWindowsFileDeliveryTrayAction MapTrayAction(AwWindowsTrayAction action) => action switch
    {
        AwWindowsTrayAction.OpenMainWindow => AwWindowsFileDeliveryTrayAction.TogglePanel,
        AwWindowsTrayAction.OpenNewWindow => AwWindowsFileDeliveryTrayAction.ToggleDropShelf,
        AwWindowsTrayAction.Quit => AwWindowsFileDeliveryTrayAction.OpenMainWindow,
        _ => AwWindowsFileDeliveryTrayAction.None
    };

    internal static AwWindowsTrayLabels ResolveLabels(
        Func<string, string>? localizer = null,
        Func<string>? brandProvider = null)
    {
        string brand;
        try
        {
            brand = brandProvider?.Invoke() ?? AppBranding.Name;
            if (string.IsNullOrWhiteSpace(brand))
                brand = "MExplorer";
        }
        catch
        {
            brand = "MExplorer";
        }

        var tooltip = ResolveFormatted(localizer, "app.delivery", $"{brand} · 文件速递", brand);
        var openDelivery = ResolveSimple(localizer, "打开文件速递", "打开文件速递");
        var toggleShelf = ResolveSimple(localizer, "显示/隐藏边缘悬浮拖放舱", "显示/隐藏边缘悬浮拖放舱");
        var openMain = ResolveFormatted(localizer, "打开 {0} 主窗口", $"打开 {brand} 主窗口", brand);

        return new AwWindowsTrayLabels(
            AwWindowsTrayMessageMap.FormatTooltip(tooltip),
            openDelivery,
            toggleShelf,
            openMain);
    }

    private static string ResolveSimple(Func<string, string>? localizer, string key, string fallback)
    {
        if (localizer == null)
            return fallback;
        try
        {
            var value = localizer(key);
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }
        catch
        {
            return fallback;
        }
    }

    private static string ResolveFormatted(Func<string, string>? localizer, string key, string fallback, string arg0)
    {
        if (localizer == null)
            return fallback;
        try
        {
            var template = localizer(key);
            if (string.IsNullOrWhiteSpace(template) || string.Equals(template, key, StringComparison.Ordinal))
                return fallback;
            return template.Contains("{0}", StringComparison.Ordinal)
                ? string.Format(template, arg0)
                : template;
        }
        catch
        {
            return fallback;
        }
    }
}

/// <summary>
/// Pure geometry calculations for Windows File Delivery flyout and screen-edge drop shelf,
/// matching Platforms/Windows/Services/WindowsFileDeliveryHost.cs 1:1.
/// </summary>
internal static class AwWindowsFileDeliveryPlacement
{
    internal const double DefaultMarginDip = 12.0;
    internal const double DefaultDropFallbackWidth = 240.0;
    internal const double DefaultDropFallbackHeight = 140.0;

    internal static (double X, double Y) ComputeFlyoutPosition(
        BrowserWindowRect workArea,
        double scale,
        double widthDip,
        double heightDip)
    {
        var effectiveScale = scale > 0 && double.IsFinite(scale) ? scale : 1.0;
        var widthPx = Math.Round(widthDip * effectiveScale);
        var heightPx = Math.Round(heightDip * effectiveScale);
        var marginPx = Math.Round(DefaultMarginDip * effectiveScale);

        var x = Math.Max(workArea.X + marginPx, workArea.Right - widthPx - marginPx);
        var y = Math.Max(workArea.Y + marginPx, workArea.Bottom - heightPx - marginPx);
        return (x, y);
    }

    internal static (double X, double Y) ComputeEdgeDropShelfPosition(
        BrowserWindowRect workArea,
        double scale,
        double widthDip,
        double heightDip)
    {
        var effectiveScale = scale > 0 && double.IsFinite(scale) ? scale : 1.0;
        var effectiveWidth = widthDip > 0 ? widthDip : DefaultDropFallbackWidth;
        var effectiveHeight = heightDip > 0 ? heightDip : DefaultDropFallbackHeight;
        var widthPx = Math.Round(effectiveWidth * effectiveScale);
        var heightPx = Math.Round(effectiveHeight * effectiveScale);
        var marginPx = Math.Round(DefaultMarginDip * effectiveScale);

        var x = Math.Max(workArea.X + marginPx, workArea.Right - widthPx - marginPx);
        var y = workArea.Y + Math.Max(marginPx, Math.Floor((workArea.Height - heightPx) / 3.0));
        return (x, y);
    }
}

/// <summary>
/// Extracts valid existing local file/folder paths from an AwAUI <see cref="DataTransfer"/> drop payload.
/// </summary>
internal static class AwWindowsFileDeliveryDropExtractor
{
    internal static string[] ExtractLocalPaths(
        DataTransfer? data,
        Func<string, bool>? pathExists = null)
    {
        var raw = FileDragService.ExtractPaths(data);
        if (raw.Count == 0)
            return [];

        var exists = pathExists ?? DefaultPathExists;
        var result = new List<string>(raw.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < raw.Count; i++)
        {
            var path = raw[i];
            if (string.IsNullOrWhiteSpace(path) || path.Contains('\0'))
                continue;
            if (!Path.IsPathFullyQualified(path))
                continue;
            if (!exists(path))
                continue;
            if (seen.Add(path))
                result.Add(path);
        }

        return result.ToArray();
    }

    private static bool DefaultPathExists(string path)
        => File.Exists(path) || Directory.Exists(path);
}

internal interface IAwWindowsFileDeliveryTrayHost : IDisposable
{
    bool IsVisible { get; }
    event Action? Clicked;
    event Action? ToggleDropShelfRequested;
    event Action? OpenMainWindowRequested;
    bool Show();
    void Hide();
    void RefreshLabels();
}

/// <summary>
/// Manages the independent Windows notification-area tray icon for File Delivery
/// using <see cref="IAwWindowsTrayBackend"/> with delivery-specific labels and actions.
/// </summary>
internal sealed class AwWindowsFileDeliveryTrayHost : IAwWindowsFileDeliveryTrayHost
{
    private readonly object _gate = new();
    private readonly IAwWindowsTrayBackend _backend;
    private readonly Func<string, string>? _localizer;
    private readonly Func<string> _brandProvider;
    private readonly Action<Action>? _subscribeLanguageChanged;
    private readonly Action<Action>? _unsubscribeLanguageChanged;

    private LocalizationService? _subscribedLocalizationService;
    private bool _subscribedCustomLanguage;
    private volatile bool _visible;
    private volatile bool _disposed;

    internal AwWindowsTrayLabels CurrentLabels { get; private set; }

    public event Action? Clicked;
    public event Action? ToggleDropShelfRequested;
    public event Action? OpenMainWindowRequested;

    public AwWindowsFileDeliveryTrayHost()
        : this(
#if WINDOWS
            new AwWindowsFileDeliveryTrayWin32Backend(),
#else
            NullTrayBackend.Instance,
#endif
            key => LocalizationText.Get(key),
            static () => AppBranding.Name,
            subscribeLanguageChanged: null,
            unsubscribeLanguageChanged: null)
    {
    }

    internal AwWindowsFileDeliveryTrayHost(
        IAwWindowsTrayBackend backend,
        Func<string, string>? localizer = null,
        Func<string>? brandProvider = null,
        Action<Action>? subscribeLanguageChanged = null,
        Action<Action>? unsubscribeLanguageChanged = null)
    {
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _localizer = localizer;
        _brandProvider = brandProvider ?? (static () => AppBranding.Name);
        _subscribeLanguageChanged = subscribeLanguageChanged;
        _unsubscribeLanguageChanged = unsubscribeLanguageChanged;
    }

    public bool IsVisible => _visible && !_disposed;

    public bool Show()
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_visible)
                return true;

            var labels = AwWindowsFileDeliveryMessageMap.ResolveLabels(_localizer, _brandProvider);
            CurrentLabels = labels;
            SubscribeLanguageLocked();

            var shown = false;
            try
            {
                shown = _backend.Show(labels, OnBackendAction);
            }
            catch
            {
                shown = false;
            }

            if (!shown)
            {
                UnsubscribeLanguageLocked();
                _visible = false;
                return false;
            }

            _visible = true;
            return true;
        }
    }

    public void RefreshLabels()
    {
        lock (_gate)
        {
            if (_disposed || !_visible)
                return;

            var labels = AwWindowsFileDeliveryMessageMap.ResolveLabels(_localizer, _brandProvider);
            CurrentLabels = labels;
            try
            {
                _backend.UpdateLabels(labels);
            }
            catch { }
        }
    }

    public void Hide()
    {
        lock (_gate)
        {
            HideLocked();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            HideLocked();
            try
            {
                _backend.Dispose();
            }
            catch { }
        }
    }

    private void OnBackendAction(AwWindowsTrayAction action)
    {
        if (_disposed || !_visible)
            return;

        switch (AwWindowsFileDeliveryMessageMap.MapTrayAction(action))
        {
            case AwWindowsFileDeliveryTrayAction.TogglePanel:
                Clicked?.Invoke();
                break;
            case AwWindowsFileDeliveryTrayAction.ToggleDropShelf:
                ToggleDropShelfRequested?.Invoke();
                break;
            case AwWindowsFileDeliveryTrayAction.OpenMainWindow:
                OpenMainWindowRequested?.Invoke();
                break;
        }
    }

    private void SubscribeLanguageLocked()
    {
        if (_subscribeLanguageChanged != null)
        {
            if (!_subscribedCustomLanguage)
            {
                _subscribeLanguageChanged(RefreshLabels);
                _subscribedCustomLanguage = true;
            }
            return;
        }

        if (_subscribedLocalizationService == null && LocalizationService.Current is { } service)
        {
            service.LanguageChanged += RefreshLabels;
            _subscribedLocalizationService = service;
        }
    }

    private void UnsubscribeLanguageLocked()
    {
        if (_subscribedCustomLanguage)
        {
            _subscribedCustomLanguage = false;
            try { _unsubscribeLanguageChanged?.Invoke(RefreshLabels); }
            catch { }
        }

        if (_subscribedLocalizationService != null)
        {
            try { _subscribedLocalizationService.LanguageChanged -= RefreshLabels; }
            catch { }
            _subscribedLocalizationService = null;
        }
    }

    private void HideLocked()
    {
        UnsubscribeLanguageLocked();
        if (!_visible)
            return;

        _visible = false;
        try
        {
            _backend.Hide();
        }
        catch { }
    }

    private sealed class NullTrayBackend : IAwWindowsTrayBackend
    {
        internal static readonly NullTrayBackend Instance = new();
        public bool Show(AwWindowsTrayLabels labels, Action<AwWindowsTrayAction> onAction) => false;
        public void UpdateLabels(AwWindowsTrayLabels labels) { }
        public void Hide() { }
        public void Dispose() { }
    }
}

/// <summary>
/// Drop-handling wrapper around the reused <see cref="FileDeliveryDropView"/> so external and internal
/// file drags highlight the shelf and stage dropped paths without modifying <see cref="FileDeliveryDropView"/>.
/// </summary>
internal sealed class AwWindowsFileDeliveryDropSurface : global::AwAUI.UI.Component
{
    private readonly FileDeliveryDropView _dropView;
    private readonly Func<bool> _canAcceptDrop;
    private readonly Func<string[], bool> _onFilesDropped;
    private readonly Func<string, bool>? _pathExists;

    internal FileDeliveryDropView DropView => _dropView;

    public AwWindowsFileDeliveryDropSurface(
        FileDeliveryDropView dropView,
        Func<bool> canAcceptDrop,
        Func<string[], bool> onFilesDropped,
        Func<string, bool>? pathExists = null)
    {
        _dropView = dropView ?? throw new ArgumentNullException(nameof(dropView));
        _canAcceptDrop = canAcceptDrop ?? throw new ArgumentNullException(nameof(canAcceptDrop));
        _onFilesDropped = onFilesDropped ?? throw new ArgumentNullException(nameof(onFilesDropped));
        _pathExists = pathExists;
    }

    internal DragDropEffects EvaluateDragOver(DataTransfer? data)
    {
        var paths = AwWindowsFileDeliveryDropExtractor.ExtractLocalPaths(data, _pathExists);
        var accepted = paths.Length > 0 && _canAcceptDrop();
        _dropView.SetDropHover(accepted);
        return accepted ? DragDropEffects.Copy : DragDropEffects.None;
    }

    internal void HandleDragLeave() => _dropView.SetDropHover(false);

    internal DragDropEffects HandleDropData(DataTransfer? data)
    {
        _dropView.SetDropHover(false);
        var paths = AwWindowsFileDeliveryDropExtractor.ExtractLocalPaths(data, _pathExists);
        if (paths.Length == 0 || !_canAcceptDrop())
            return DragDropEffects.None;
        return _onFilesDropped(paths) ? DragDropEffects.Copy : DragDropEffects.None;
    }

    private void OnDragOverEvent(global::AwAUI.UI.DragEvent e)
    {
        var effect = EvaluateDragOver(e.Data);
        e.Effect = effect;
        e.StopPropagation();
        if (effect != DragDropEffects.None)
            e.PreventDefault();
    }

    private void OnDropEvent(global::AwAUI.UI.DragEvent e)
    {
        e.StopPropagation();
        e.PreventDefault();
        e.Effect = HandleDropData(e.Data);
    }

    protected override Node Build() => new Div
    {
        Style = "width:100%;height:100%;display:flex;",
        OnDragEnter = OnDragOverEvent,
        OnDragOver = OnDragOverEvent,
        OnDragLeave = _ => HandleDragLeave(),
        OnDrop = OnDropEvent,
        Children = { _dropView }
    };
}

internal interface IAwWindowsFileDeliveryPopoverSurface : IDisposable
{
    bool IsVisible { get; }
    bool IsNativeWindow(AwWindow? window);
    event Action? DismissRequested;
    void ShowAndPlace();
    void Hide();
    Task ResumeAsync();
    void Suspend();
    void Close();
}

internal interface IAwWindowsFileDeliveryDropWindow : IDisposable
{
    bool IsVisible { get; }
    bool ShowActivated { get; }
    bool CanActivate { get; }
    bool Topmost { get; }
    bool ShowInTaskbar { get; }
    void ShowAndPlace();
    void Hide();
    void SetDropHover(bool hover);
    void Close();
}

internal interface IAwWindowsFileDeliveryHostFactory
{
    IAwWindowsFileDeliveryTrayHost CreateTrayHost();
    IAwWindowsFileDeliveryPopoverSurface CreatePopover(IServiceProvider services, FileDeliveryService delivery);
    IAwWindowsFileDeliveryDropWindow CreateDropShelf(
        FileDeliveryService delivery,
        Func<bool> canAcceptDrop,
        Func<string[], bool> onFilesDropped);
}

internal sealed class DefaultAwWindowsFileDeliveryHostFactory : IAwWindowsFileDeliveryHostFactory
{
    internal static readonly DefaultAwWindowsFileDeliveryHostFactory Instance = new();

    public IAwWindowsFileDeliveryTrayHost CreateTrayHost() => new AwWindowsFileDeliveryTrayHost();

    public IAwWindowsFileDeliveryPopoverSurface CreatePopover(IServiceProvider services, FileDeliveryService delivery)
        => new AwWindowsFileDeliveryPopoverWindow(services, delivery);

    public IAwWindowsFileDeliveryDropWindow CreateDropShelf(
        FileDeliveryService delivery,
        Func<bool> canAcceptDrop,
        Func<string[], bool> onFilesDropped)
        => new AwWindowsFileDeliveryDropWindowHost(delivery, canAcceptDrop, onFilesDropped);
}

internal sealed class AwWindowsFileDeliveryPopoverWindow : IAwWindowsFileDeliveryPopoverSurface
{
    private readonly AwWindowsFileDeliveryController.BrowseContext _context;
    private readonly FileDeliveryView _view;
    private readonly AwWindow _window;
    private readonly double _width;
    private readonly double _height;
    private readonly Action<WindowClosingEventArgs> _closingHandler;
    private readonly Action _dismissHandler;
    private bool _allowingClose;
    private bool _disposed;

    public event Action? DismissRequested;

    public AwWindowsFileDeliveryPopoverWindow(IServiceProvider services, FileDeliveryService delivery)
    {
        _context = AwWindowsFileDeliveryController.CreateBrowseScope(services, delivery);
        FileDeliveryView? view = null;
        Action? dismissHandler = null;
        try
        {
            view = new FileDeliveryView(delivery, _context.Tags, _context.Files, _context.Preview);
            view.ConfigureHostServices(
                _context.Scope.ServiceProvider.GetService(typeof(IThumbnailService)) as IThumbnailService,
                _context.Settings,
                _context.Scope.ServiceProvider.GetService(typeof(IMetadataService)) as IMetadataService);

            dismissHandler = () => DismissRequested?.Invoke();
            view.DismissRequested += dismissHandler;

            _width = FileDeliveryView.DefaultWidth;
            _height = FileDeliveryView.HeightForWidth(_width);

            var title = LocalizationText.Get("ui.552");
            if (string.IsNullOrWhiteSpace(title) || title == "ui.552")
                title = "文件速递";

            var window = new AwWindow(new WindowOptions
            {
                Title = title,
                Size = new Size((float)_width, (float)_height),
                Decorations = WindowDecorations.None,
                Resizable = false,
                ShowActivated = true,
                CanActivate = true,
                ShowInTaskbar = false,
                Topmost = true,
                Theme = ThemeStylesheet.IsDark ? WindowTheme.Dark : WindowTheme.Light,
                StartupLocation = WindowStartupLocation.Manual
            })
            {
                Content = view
            };

            _view = view;
            _dismissHandler = dismissHandler;
            _window = window;
            _closingHandler = OnClosingRequested;
            _window.ClosingRequested += _closingHandler;
        }
        catch
        {
            if (view != null && dismissHandler != null)
            {
                try { view.DismissRequested -= dismissHandler; } catch { }
            }
            try { view?.Dispose(); } catch { }
            DisposeContext();
            throw;
        }
    }

    public bool IsVisible => !_disposed && !_window.IsClosed && _window.IsVisible;

    public bool IsNativeWindow(AwWindow? window) => window != null && ReferenceEquals(_window, window);

    public void ShowAndPlace()
    {
        if (_disposed || _window.IsClosed)
            return;

#if WINDOWS
        AwWindowsFileDeliveryWindowNative.PrepareFlyoutWindow(_window);
#endif
        if (!_window.IsVisible)
            _window.Show();
#if WINDOWS
        AwWindowsFileDeliveryWindowNative.PrepareFlyoutWindow(_window);
        AwWindowsFileDeliveryWindowNative.PlaceFlyoutWindow(_window, _width, _height);
#endif
        try { _window.Activate(); }
        catch { }
    }

    public void Hide()
    {
        if (_disposed || _window.IsClosed)
            return;
        try
        {
            if (_window.IsVisible)
                _window.Hide();
        }
        catch { }
    }

    public Task ResumeAsync() => _disposed ? Task.CompletedTask : _view.ResumeAsync();

    public void Suspend()
    {
        if (_disposed) return;
        try { _view.Suspend(); }
        catch { }
    }

    public void Close() => Dispose();

    private void OnClosingRequested(WindowClosingEventArgs args)
    {
        if (_allowingClose || _disposed)
            return;
        args.Cancel = true;
        DismissRequested?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _allowingClose = true;

        try { _view.DismissRequested -= _dismissHandler; } catch { }
        try { _window.ClosingRequested -= _closingHandler; } catch { }
        try { _view.Suspend(); } catch { }
        try
        {
            if (!_window.IsClosed)
                _window.Close();
        }
        catch { }
        try { _view.Dispose(); } catch { }
        DisposeContext();
    }

    private void DisposeContext()
    {
        if (_context.OwnsPreview && _context.Preview is IDisposable disposablePreview)
        {
            try { disposablePreview.Dispose(); } catch { }
        }
        try { _context.Files.Dispose(); } catch { }
        try { _context.Scope.Dispose(); } catch { }
    }
}

internal sealed class AwWindowsFileDeliveryDropWindowHost : IAwWindowsFileDeliveryDropWindow
{
    private readonly FileDeliveryDropView _dropView;
    private readonly AwWindowsFileDeliveryDropSurface _surface;
    private readonly AwWindow _window;
    private readonly double _width;
    private readonly double _height;
    private readonly Action<WindowClosingEventArgs> _closingHandler;
    private bool _allowingClose;
    private bool _disposed;

    public AwWindowsFileDeliveryDropWindowHost(
        FileDeliveryService delivery,
        Func<bool> canAcceptDrop,
        Func<string[], bool> onFilesDropped)
    {
        _width = FileDeliveryDropView.DefaultWidth;
        _height = FileDeliveryDropView.HeightForWidth(_width);
        _dropView = new FileDeliveryDropView(delivery);
        _surface = new AwWindowsFileDeliveryDropSurface(_dropView, canAcceptDrop, onFilesDropped);

        var title = LocalizationText.Get("delivery.staging");
        if (string.IsNullOrWhiteSpace(title) || title == "delivery.staging")
            title = "暂存";

        _window = new AwWindow(new WindowOptions
        {
            Title = title,
            Size = new Size((float)_width, (float)_height),
            Decorations = WindowDecorations.None,
            Resizable = false,
            ShowActivated = false,
            CanActivate = false,
            ShowInTaskbar = false,
            Topmost = true,
            Theme = ThemeStylesheet.IsDark ? WindowTheme.Dark : WindowTheme.Light,
            StartupLocation = WindowStartupLocation.Manual
        })
        {
            Content = _surface
        };

        _closingHandler = OnClosingRequested;
        _window.ClosingRequested += _closingHandler;
    }

    public bool IsVisible => !_disposed && !_window.IsClosed && _window.IsVisible;
    public bool ShowActivated => false;
    public bool CanActivate => false;
    public bool Topmost => true;
    public bool ShowInTaskbar => false;

    public void ShowAndPlace()
    {
        if (_disposed || _window.IsClosed)
            return;

#if WINDOWS
        AwWindowsFileDeliveryWindowNative.PrepareEdgeDropShelf(_window);
#endif
        if (!_window.IsVisible)
            _window.Show();
#if WINDOWS
        AwWindowsFileDeliveryWindowNative.PrepareEdgeDropShelf(_window);
        AwWindowsFileDeliveryWindowNative.PlaceEdgeDropShelf(_window, _width, _height);
#endif
    }

    public void Hide()
    {
        if (_disposed || _window.IsClosed)
            return;
        try
        {
            _dropView.SetDropHover(false);
            if (_window.IsVisible)
                _window.Hide();
        }
        catch { }
    }

    public void SetDropHover(bool hover)
    {
        if (!_disposed)
            _dropView.SetDropHover(hover);
    }

    public void Close() => Dispose();

    private void OnClosingRequested(WindowClosingEventArgs args)
    {
        if (_allowingClose || _disposed)
            return;
        args.Cancel = true;
        Hide();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _allowingClose = true;

        try { _window.ClosingRequested -= _closingHandler; } catch { }
        try { _dropView.SetDropHover(false); } catch { }
        try
        {
            if (!_window.IsClosed)
                _window.Close();
        }
        catch { }
    }
}
