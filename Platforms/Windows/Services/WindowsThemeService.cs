using System;
using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using MacExplorer.Services;

namespace MacExplorer.Platforms.Windows.Services;

public sealed class WindowsThemeService : IThemeService
{
    private readonly ISettingsService _settingsService;
    private string _themeMode;
    private bool _subscribed;

    public WindowsThemeService(ISettingsService settingsService)
    {
        _settingsService = settingsService;
        _themeMode = settingsService.Get("theme_mode", "system");
    }

    public bool IsDarkMode => _themeMode == "dark" || (_themeMode == "system" && DetectSystemDarkMode());

    public event EventHandler<ThemeChangedEventArgs>? ThemeChanged;

    public void Initialize()
    {
        ApplyTheme();
        if (!_subscribed && Application.Current?.PlatformSettings is { } platformSettings)
        {
            platformSettings.ColorValuesChanged += OnPlatformColorValuesChanged;
            _subscribed = true;
        }
    }

    public void SetThemeMode(string mode)
    {
        _themeMode = mode is "light" or "dark" ? mode : "system";
        _settingsService.SetDeferred("theme_mode", _themeMode);
        ApplyTheme();
        ThemeChanged?.Invoke(this, new ThemeChangedEventArgs { IsDarkMode = IsDarkMode });
    }

    public string GetThemeMode() => _themeMode;

    private void OnPlatformColorValuesChanged(object? sender, PlatformColorValues e)
    {
        if (_themeMode == "system")
            ThemeChanged?.Invoke(this, new ThemeChangedEventArgs { IsDarkMode = e.ThemeVariant == PlatformThemeVariant.Dark });
    }

    private void ApplyTheme()
    {
        if (Application.Current == null) return;
        Application.Current.RequestedThemeVariant = _themeMode switch
        {
            "light" => ThemeVariant.Light,
            "dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }

    private static bool DetectSystemDarkMode()
    {
        if (RuntimePaths.TestRoot != null) return false;
        return Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
    }
}
