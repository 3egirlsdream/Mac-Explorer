using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Imaging;
#if WINDOWS
using MacExplorer.AwAUI.Services;
#else
using MacExplorer.AwAUI.Platform.MacOS;
#endif
using MacExplorer.Models;
using MacExplorer.Services.Impl;

namespace MacExplorer.Services
{
    public sealed class FileDeliveryController(IServiceProvider services, FileDeliveryService delivery) : IDisposable
    {
#if WINDOWS
        private readonly IServiceProvider _services = services;
        private readonly FileDeliveryService _delivery = delivery;
        private AwWindowsFileDeliveryController? _controller;
        private bool _ownsController;

        private AwWindowsFileDeliveryController ResolveController()
        {
            if (_controller != null) return _controller;
            if (_services.GetService(typeof(AwWindowsFileDeliveryController)) is AwWindowsFileDeliveryController existing)
            {
                _controller = existing;
                _ownsController = false;
            }
            else
            {
                _controller = new AwWindowsFileDeliveryController(_services, _delivery);
                _ownsController = true;
            }
            return _controller;
        }

        public void Initialize() => ResolveController().Initialize();
        public Task ShowPanelAsync(CancellationToken ct = default) => ResolveController().ShowPanelAsync(ct);
        public void TogglePopover() => ResolveController().TogglePopover();
        public void ShowPopover() => ResolveController().ShowPopover();
        public void HidePopover() => ResolveController().HidePopover();

        public void Dispose()
        {
            if (_ownsController)
                _controller?.Dispose();
            _controller = null;
            _ownsController = false;
        }
#else
        private readonly IServiceProvider _services = services;
        private readonly FileDeliveryService _delivery = delivery;
        private AwFileDeliveryController? _controller;
        private bool _ownsController;

        private AwFileDeliveryController ResolveController()
        {
            if (_controller != null) return _controller;
            if (_services.GetService(typeof(AwFileDeliveryController)) is AwFileDeliveryController existing)
            {
                _controller = existing;
                _ownsController = false;
            }
            else
            {
                _controller = new AwFileDeliveryController(_services, _delivery);
                _ownsController = true;
            }
            return _controller;
        }

        public void Initialize() => ResolveController().Initialize();
        public Task ShowPanelAsync(CancellationToken ct = default) => ResolveController().ShowPanelAsync(ct);
        public void TogglePopover() => ResolveController().TogglePopover();
        public void ShowPopover() => ResolveController().ShowPopover();
        public void HidePopover() => ResolveController().HidePopover();

        public void Dispose()
        {
            if (_ownsController)
                _controller?.Dispose();
            _controller = null;
            _ownsController = false;
        }
#endif
    }
}

namespace MacExplorer.Services.Impl
{
    public sealed class InteractionStyleService(ISettingsService settings) : IInteractionStyleService
    {
        private readonly ISettingsService _settings = settings;
        private readonly Dictionary<(InteractionStyleToken, InteractionThemeVariant), string> _colors = [];
        public InteractionThemeVariant CurrentTheme { get; private set; } = InteractionThemeVariant.Light;
        public event Action? StylesChanged;

        public void Initialize() => ApplyCurrentTheme();

        public string GetColor(InteractionStyleToken token, InteractionThemeVariant theme)
        {
            if (_colors.TryGetValue((token, theme), out var custom)) return custom;
            return token switch
            {
                InteractionStyleToken.Selected => theme == InteractionThemeVariant.Dark ? "#283B82F6" : "#1F2463D4",
                InteractionStyleToken.SelectedHover => theme == InteractionThemeVariant.Dark ? "#333B82F6" : "#292463D4",
                InteractionStyleToken.TextHighlight => theme == InteractionThemeVariant.Dark ? "#400A84FF" : "#33007AFF",
                _ => theme == InteractionThemeVariant.Dark ? "#18FFFFFF" : "#0F0F172A"
            };
        }

        public bool TrySetColor(InteractionStyleToken token, InteractionThemeVariant theme, string value)
        {
            if (!Avalonia.Media.Color.TryParse(value, out _)) return false;
            _colors[(token, theme)] = value;
            _settings.Set($"interaction.{theme}.{token}", value);
            StylesChanged?.Invoke();
            return true;
        }

        public void ResetColors(InteractionThemeVariant theme)
        {
            foreach (var key in _colors.Keys.Where(k => k.Item2 == theme).ToArray())
                _colors.Remove(key);
            StylesChanged?.Invoke();
        }

        public void ApplyCurrentTheme()
        {
            CurrentTheme = Avalonia.Application.Current?.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
                ? InteractionThemeVariant.Dark
                : InteractionThemeVariant.Light;
            StylesChanged?.Invoke();
        }

        public double GetCornerRadius() => double.TryParse(_settings.Get("interaction.corner_radius"), out var v) ? v : 8;
        public void SetCornerRadius(double value) { _settings.Set("interaction.corner_radius", value.ToString()); StylesChanged?.Invoke(); }
        public double GetDisabledOpacity() => double.TryParse(_settings.Get("interaction.disabled_opacity"), out var v) ? v : 0.45;
        public void SetDisabledOpacity(double value) { _settings.Set("interaction.disabled_opacity", value.ToString()); StylesChanged?.Invoke(); }
        public void ResetAll() { _colors.Clear(); StylesChanged?.Invoke(); }
    }

    public sealed class TypographyService(ISettingsService settings) : ITypographyService
    {
        public const string SettingKey = "font_size_preset";
        private readonly ISettingsService _settings = settings;
        public FontSizePreset CurrentPreset { get; private set; } = FontSizePreset.Standard;
        public event EventHandler<TypographyChangedEventArgs>? TypographyChanged;

        public void Initialize()
        {
            var raw = _settings.Get(SettingKey);
            if (Enum.TryParse<FontSizePreset>(raw, true, out var preset))
                CurrentPreset = preset;
        }

        public void SetPreset(FontSizePreset preset)
        {
            CurrentPreset = preset;
            _settings.Set(SettingKey, preset.ToString());
            TypographyChanged?.Invoke(this, new TypographyChangedEventArgs { Preset = preset });
        }
    }

    public sealed class WindowPlacementService(ISettingsService settings)
    {
        private readonly ISettingsService _settings = settings;
        public void Prepare(Window window, bool isPrimary, Window? source = null) { }
        public void Save(Window window) { }
    }

    internal static class ShortcutMigration
    {
        // The early AwAUI builds saved each override separately. Never overwrite
        // an existing Avalonia profile, including an explicit reset to {}.
        internal static ShortcutService Create(ISettingsService settings)
        {
            if (string.IsNullOrWhiteSpace(settings.Get(ShortcutService.BindingsKey))
                && string.IsNullOrWhiteSpace(settings.Get(ShortcutService.LegacyBindingsKey)))
            {
                var overrides = new Dictionary<string, ShortcutBinding[]>(StringComparer.Ordinal);
                using var defaults = new ShortcutService(null);
                foreach (var definition in defaults.Definitions)
                {
                    if (!definition.IsEditable) continue;
                    var raw = settings.Get($"shortcut.{definition.Id}");
                    if (raw == "none")
                        overrides[definition.Id] = [];
                    else if (raw?.Split(':') is [var flags, var value]
                        && int.TryParse(flags, out var mods) && mods is >= 0 and <= 15
                        && int.TryParse(value, out var key) && Enum.IsDefined((Key)key))
                    {
                        var mapped = key == 150 ? Key.OemBackslash : (Key)key;
                        overrides[definition.Id] = [new(mapped, (KeyModifiers)mods)];
                    }
                }
                if (overrides.Count > 0)
                    settings.Set(ShortcutService.BindingsKey, System.Text.Json.JsonSerializer.Serialize(overrides,
                        Serialization.AppJsonContext.Default.DictionaryStringShortcutBindingArray));
            }
            return new ShortcutService(settings);
        }
    }

}

namespace MacExplorer.Services.Markdown
{
    public static class MarkdownLocalization
    {
        public static void Register() { }
    }
}
