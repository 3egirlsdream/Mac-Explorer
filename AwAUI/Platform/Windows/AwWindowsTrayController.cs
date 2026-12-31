using System;
using System.Threading;
using MacExplorer.Services.Impl;

namespace MacExplorer.AwAUI.Platform.Windows;

internal readonly record struct AwWindowsTrayLabels(
    string Tooltip,
    string OpenText,
    string NewWindowText,
    string QuitText);

internal enum AwWindowsTrayAction
{
    None = 0,
    OpenMainWindow = 1,
    OpenNewWindow = 2,
    Quit = 3,
    ShowContextMenu = 4
}

internal interface IAwWindowsTrayBackend : IDisposable
{
    bool Show(AwWindowsTrayLabels labels, Action<AwWindowsTrayAction> onAction);
    void UpdateLabels(AwWindowsTrayLabels labels);
    void Hide();
}

internal static class AwWindowsTrayMessageMap
{
    internal const uint WmApp = 0x8000;
    internal const uint WmAppTrayCallback = WmApp + 1;
    internal const uint WmAppUpdateLabels = WmApp + 2;

    internal const uint WmContextMenu = 0x007B;
    internal const uint WmLButtonUp = 0x0202;
    internal const uint WmLButtonDblClk = 0x0203;
    internal const uint WmRButtonUp = 0x0205;
    internal const uint NinKeySelect = 0x0401;

    internal const uint CmdOpen = 1001;
    internal const uint CmdNewWindow = 1002;
    internal const uint CmdQuit = 1003;

    // NOTIFYICONDATAW.szTip is WCHAR[128] (127 chars + NUL).
    internal const int MaxTooltipLength = 127;

    internal static AwWindowsTrayAction ClassifyTrayCallbackMessage(IntPtr lParam)
    {
        var mouseMessage = unchecked((uint)(lParam.ToInt64() & 0xFFFF));
        return mouseMessage switch
        {
            WmLButtonDblClk or NinKeySelect => AwWindowsTrayAction.OpenMainWindow,
            WmRButtonUp or WmContextMenu => AwWindowsTrayAction.ShowContextMenu,
            _ => AwWindowsTrayAction.None
        };
    }

    internal static AwWindowsTrayAction ClassifyMenuCommand(uint commandId) => commandId switch
    {
        CmdOpen => AwWindowsTrayAction.OpenMainWindow,
        CmdNewWindow => AwWindowsTrayAction.OpenNewWindow,
        CmdQuit => AwWindowsTrayAction.Quit,
        _ => AwWindowsTrayAction.None
    };

    internal static string FormatTooltip(string? tooltip)
    {
        var value = string.IsNullOrWhiteSpace(tooltip) ? "MExplorer" : tooltip.Trim();
        return value.Length <= MaxTooltipLength ? value : value[..MaxTooltipLength];
    }
}

/// <summary>
/// Manages the optional Windows notification-area tray icon for AwAUI background resident mode.
/// Lazily creates a dedicated Win32 message window + Shell_NotifyIconW icon only when visible,
/// without depending on Avalonia or interfering with the main window procedure.
/// </summary>
public sealed class AwWindowsTrayController : IDisposable
{
    private readonly object _gate = new();
    private readonly Action _openMainWindow;
    private readonly Action _openNewWindow;
    private readonly Action _quit;
    private readonly IAwWindowsTrayBackend _backend;
    private readonly Func<string, string> _localizer;
    private readonly Func<string> _tooltipProvider;
    private readonly Action<Action>? _subscribeLanguageChanged;
    private readonly Action<Action>? _unsubscribeLanguageChanged;

    private LocalizationService? _subscribedLocalizationService;
    private bool _subscribedCustomLanguage;
    private volatile bool _visible;
    private volatile bool _disposed;

    internal AwWindowsTrayLabels CurrentLabels { get; private set; }

    public AwWindowsTrayController(
        Action openMainWindow,
        Action openNewWindow,
        Action quit)
        : this(
            openMainWindow,
            openNewWindow,
            quit,
#if WINDOWS
            new AwWindowsTrayWin32Backend(),
#else
            NullTrayBackend.Instance,
#endif
            key => LocalizationText.Get(key),
            static () => AppBranding.Name,
            subscribeLanguageChanged: null,
            unsubscribeLanguageChanged: null)
    {
    }

    internal AwWindowsTrayController(
        Action openMainWindow,
        Action openNewWindow,
        Action quit,
        IAwWindowsTrayBackend backend,
        Func<string, string>? localizer = null,
        Func<string>? tooltipProvider = null,
        Action<Action>? subscribeLanguageChanged = null,
        Action<Action>? unsubscribeLanguageChanged = null)
    {
        _openMainWindow = openMainWindow ?? throw new ArgumentNullException(nameof(openMainWindow));
        _openNewWindow = openNewWindow ?? throw new ArgumentNullException(nameof(openNewWindow));
        _quit = quit ?? throw new ArgumentNullException(nameof(quit));
        _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        _localizer = localizer ?? (key => LocalizationText.Get(key));
        _tooltipProvider = tooltipProvider ?? (static () => AppBranding.Name);
        _subscribeLanguageChanged = subscribeLanguageChanged;
        _unsubscribeLanguageChanged = unsubscribeLanguageChanged;
    }

    public bool IsVisible => _visible && !_disposed;

    public void SetVisible(bool visible)
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            if (!visible)
            {
                HideLocked();
                return;
            }

            if (_visible)
                return;

            var labels = ResolveLabels();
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
                return;
            }

            _visible = true;
        }
    }

    public void RefreshLabels()
    {
        lock (_gate)
        {
            if (_disposed || !_visible)
                return;

            var labels = ResolveLabels();
            CurrentLabels = labels;
            try
            {
                _backend.UpdateLabels(labels);
            }
            catch { }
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

        switch (action)
        {
            case AwWindowsTrayAction.OpenMainWindow:
                _openMainWindow();
                break;
            case AwWindowsTrayAction.OpenNewWindow:
                _openNewWindow();
                break;
            case AwWindowsTrayAction.Quit:
                _quit();
                break;
        }
    }

    private AwWindowsTrayLabels ResolveLabels()
    {
        string tooltip;
        try { tooltip = _tooltipProvider(); }
        catch { tooltip = "MExplorer"; }

        return new AwWindowsTrayLabels(
            AwWindowsTrayMessageMap.FormatTooltip(tooltip),
            ResolveLabel("tray.open", "Open"),
            ResolveLabel("tray.new_window", "New Window"),
            ResolveLabel("tray.quit", "Quit"));
    }

    private string ResolveLabel(string key, string fallback)
    {
        try
        {
            var value = _localizer(key);
            return string.IsNullOrWhiteSpace(value) ? fallback : value;
        }
        catch
        {
            return fallback;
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
