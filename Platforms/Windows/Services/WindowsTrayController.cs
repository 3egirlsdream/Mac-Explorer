using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using MacExplorer.Services.Impl;

namespace MacExplorer.Platforms.Windows.Services;

/// <summary>
/// Manages the optional Windows notification-area tray icon for background resident mode.
/// The icon is created lazily only when the user enables keep_running_background.
/// </summary>
internal sealed class WindowsTrayController : IDisposable
{
    private static readonly Uri IconUri = new("avares://MacExplorer/Assets/appicon.ico");

    private readonly Application _application;
    private readonly Action _openMainWindow;
    private readonly Action _openNewWindow;
    private readonly Action _quit;
    private TrayIcon? _trayIcon;
    private WindowIcon? _icon;
    private NativeMenuItem? _openItem;
    private NativeMenuItem? _newWindowItem;
    private NativeMenuItem? _quitItem;
    private bool _subscribedLanguage;
    private bool _disposed;

    public WindowsTrayController(
        Application application,
        Action openMainWindow,
        Action openNewWindow,
        Action quit)
    {
        _application = application;
        _openMainWindow = openMainWindow;
        _openNewWindow = openNewWindow;
        _quit = quit;
    }

    public bool IsVisible => _trayIcon?.IsVisible == true;

    public void SetVisible(bool visible)
    {
        if (_disposed)
            return;

        if (!visible)
        {
            HideAndDisposeIcon();
            return;
        }

        EnsureIcon();
        if (_trayIcon != null)
            _trayIcon.IsVisible = true;
    }

    private void EnsureIcon()
    {
        if (_trayIcon != null)
            return;

        var openItem = new NativeMenuItem();
        openItem.Click += (_, _) => _openMainWindow();

        var newWindowItem = new NativeMenuItem();
        newWindowItem.Click += (_, _) => _openNewWindow();

        var quitItem = new NativeMenuItem();
        quitItem.Click += (_, _) => _quit();

        _openItem = openItem;
        _newWindowItem = newWindowItem;
        _quitItem = quitItem;
        RefreshLabels();

        var menu = new NativeMenu();
        menu.Add(openItem);
        menu.Add(newWindowItem);
        menu.Add(new NativeMenuItemSeparator());
        menu.Add(quitItem);

        _icon = LoadWindowIcon();
        var trayIcon = new TrayIcon
        {
            Icon = _icon,
            ToolTipText = AppBranding.Name,
            Menu = menu,
            IsVisible = true
        };
        trayIcon.Clicked += (_, _) => _openMainWindow();

        _trayIcon = trayIcon;
        TrayIcon.SetIcons(_application, [trayIcon]);

        if (!_subscribedLanguage && LocalizationService.Current is { } language)
        {
            language.LanguageChanged += RefreshLabels;
            _subscribedLanguage = true;
        }
    }

    private static WindowIcon? LoadWindowIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(IconUri);
            return new WindowIcon(stream);
        }
        catch
        {
            return null;
        }
    }

    private void RefreshLabels()
    {
        if (_openItem != null) _openItem.Header = LocalizationText.Get("tray.open");
        if (_newWindowItem != null) _newWindowItem.Header = LocalizationText.Get("tray.new_window");
        if (_quitItem != null) _quitItem.Header = LocalizationText.Get("tray.quit");
    }

    private void HideAndDisposeIcon()
    {
        if (_subscribedLanguage && LocalizationService.Current is { } language)
        {
            language.LanguageChanged -= RefreshLabels;
            _subscribedLanguage = false;
        }

        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            TrayIcon.SetIcons(_application, null);
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _icon = null;
        _openItem = null;
        _newWindowItem = null;
        _quitItem = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        HideAndDisposeIcon();
    }
}
