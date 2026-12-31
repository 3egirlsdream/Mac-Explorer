using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia.Threading;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Compact 264px popover color palette with 1:1 parity to Controls/ColorPalette.axaml(.cs)
/// for BackgroundTheme preset customization: 18px palette circles, icon reset button
/// (RestorePresetColors), strict #RRGGBB hex draft committed on Enter/blur, and two-stage
/// Escape (first restores dirty/invalid draft, second closes and returns focus to anchor).
/// </summary>
public sealed class AwBackgroundColorPalette : global::AwAUI.UI.Component
{
    private readonly Ref<Element> _inputRef = new();
    private string _committedColor = "#FFFFFF";
    private string _draftText = "#FFFFFF";
    private string? _errorText;
    private bool _closing;
    private bool _isUnmounted;
    private bool _initialized;

    public string PresetId { get; set; } = "";
    public IReadOnlyList<string> Colors { get; set; } = [];
    public string SelectedColor { get; set; } = "#FFFFFF";
    public string DefaultColor { get; set; } = "#FFFFFF";
    public Func<string, string>? Localize { get; set; }
    public Action<string>? OnColorChanged { get; set; }
    public Action? OnResetRequested { get; set; }
    public Action? OnCloseRequested { get; set; }
    internal Action? OnInputFocusedForTest { get; set; }

    internal string CommittedColorForTest
    {
        get
        {
            EnsureInitialized();
            return _committedColor;
        }
    }

    internal string DraftTextForTest
    {
        get
        {
            EnsureInitialized();
            return _draftText;
        }
    }

    internal string? ErrorTextForTest => _errorText;
    internal bool IsClosingForTest => _closing;

    public static bool TryNormalizeHexRgb(string? value, out string normalized)
    {
        normalized = "";
        value = value?.Trim();
        if (value == null || value.Length != 7 || value[0] != '#')
            return false;
        if (!uint.TryParse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
            return false;
        normalized = value.ToUpperInvariant();
        return true;
    }

    public void MarkClosing()
    {
        _closing = true;
    }

    public void SetSelection(string color)
    {
        if (!TryNormalizeHexRgb(color, out var normalized))
            return;
        _initialized = true;
        _committedColor = normalized;
        _draftText = normalized;
        _errorText = null;
        InvalidateIfMounted();
    }

    internal Node BuildForTest() => Build();

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other)
        => other is AwBackgroundColorPalette;

    protected override bool PropsEqual(global::AwAUI.UI.Component other) => false;

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not AwBackgroundColorPalette next)
            return;

        var presetChanged = !string.Equals(PresetId, next.PresetId, StringComparison.Ordinal);
        PresetId = next.PresetId;
        Colors = next.Colors;
        SelectedColor = next.SelectedColor;
        DefaultColor = next.DefaultColor;
        Localize = next.Localize;
        OnColorChanged = next.OnColorChanged;
        OnResetRequested = next.OnResetRequested;
        OnCloseRequested = next.OnCloseRequested;
        OnInputFocusedForTest = next.OnInputFocusedForTest;

        if (presetChanged)
        {
            _initialized = false;
            _closing = false;
            _errorText = null;
            EnsureInitialized();
            FocusInputDeferred();
        }
        else if (TryNormalizeHexRgb(SelectedColor, out var normalized)
                 && !string.Equals(_committedColor, normalized, StringComparison.Ordinal))
        {
            _committedColor = normalized;
            _draftText = normalized;
            _errorText = null;
        }

        InvalidateIfMounted();
    }

    protected override void OnMount()
    {
        base.OnMount();
        _isUnmounted = false;
        _closing = false;
        EnsureInitialized();
        FocusInputDeferred();
    }

    protected override void OnUnmount()
    {
        _closing = true;
        _isUnmounted = true;
        base.OnUnmount();
    }

    private void EnsureInitialized()
    {
        if (_initialized) return;
        _initialized = true;
        if (TryNormalizeHexRgb(SelectedColor, out var selected))
        {
            _committedColor = selected;
            _draftText = selected;
        }
        else if (TryNormalizeHexRgb(DefaultColor, out var fallback))
        {
            _committedColor = fallback;
            _draftText = fallback;
        }
        else
        {
            _committedColor = "#FFFFFF";
            _draftText = "#FFFFFF";
        }
    }

    private void FocusInputDeferred()
    {
        if (_closing || _isUnmounted) return;
        OnInputFocusedForTest?.Invoke();
        if (_inputRef.Current != null)
        {
            _inputRef.Current.Focus();
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_closing && !_isUnmounted && IsMounted)
                _inputRef.Current?.Focus();
        });
    }

    private string L(string key)
        => Localize != null ? Localize(key) : LocalizationText.Get(key);

    private void InvalidateIfMounted()
    {
        if (!IsMounted) return;
        if (Dispatcher.UIThread.CheckAccess())
            Invalidate();
        else
            Dispatcher.UIThread.Post(() => { if (IsMounted) Invalidate(); });
    }

    private void SelectSwatch(string color)
    {
        if (_closing || _isUnmounted) return;
        if (!TryNormalizeHexRgb(color, out var normalized))
            return;
        var changed = !string.Equals(_committedColor, normalized, StringComparison.Ordinal);
        _committedColor = normalized;
        _draftText = normalized;
        _errorText = null;
        if (changed)
            OnColorChanged?.Invoke(normalized);
        InvalidateIfMounted();
    }

    private void HandleReset()
    {
        if (_closing || _isUnmounted) return;
        _errorText = null;
        if (TryNormalizeHexRgb(DefaultColor, out var normDefault))
        {
            _committedColor = normDefault;
            _draftText = normDefault;
        }
        OnResetRequested?.Invoke();
        InvalidateIfMounted();
    }

    private void HandleInput(string value)
    {
        if (_closing || _isUnmounted) return;
        // Hex input stays a draft until Enter or blur.
        _draftText = value ?? "";
        if (_errorText != null)
            _errorText = null;
        InvalidateIfMounted();
    }

    private void CommitInput()
    {
        if (_closing || _isUnmounted) return;
        if (TryNormalizeHexRgb(_draftText, out var normalized))
        {
            var changed = !string.Equals(_committedColor, normalized, StringComparison.Ordinal);
            _committedColor = normalized;
            _draftText = normalized;
            _errorText = null;
            if (changed)
                OnColorChanged?.Invoke(normalized);
            InvalidateIfMounted();
            return;
        }

        _errorText = L("background.invalid_color");
        InvalidateIfMounted();
    }

    private void HandleEscape(KeyEvent ke)
    {
        ke.PreventDefault();
        ke.StopPropagation();
        if (_closing || _isUnmounted) return;

        var isDirty = !string.Equals(_draftText, _committedColor, StringComparison.Ordinal)
                      || !string.IsNullOrEmpty(_errorText);
        if (isDirty)
        {
            _draftText = _committedColor;
            _errorText = null;
            InvalidateIfMounted();
            OnInputFocusedForTest?.Invoke();
            _inputRef.Current?.Focus();
            return;
        }

        _closing = true;
        OnCloseRequested?.Invoke();
    }

    private static bool IsActivationKey(string? key)
        => key is "Enter" or " " or "Space" or "Spacebar";

    protected override Node Build()
    {
        EnsureInitialized();
        var dark = ThemeStylesheet.IsDark;

        var surface = new Div
        {
            Class = "color-palette-surface",
            Style = "position:relative;z-index:1;width:100%;box-sizing:border-box;padding:6px;display:flex;flex-direction:column;gap:8px;background:transparent;",
            OnClick = e => e?.StopPropagation(),
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                    HandleEscape(ke);
            }
        };
        surface.Attributes["data-role"] = "background-palette-surface";
        surface.Attributes["data-preset-id"] = PresetId;

        // Header: localized title + icon-only reset button (matching ColorPalette.axaml .popover)
        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:12px;"
        };
        header.Children.Add(new Span(L("ui.247"))
        {
            Style = "font-size:13px;font-weight:400;color:var(--text-primary);line-height:18px;"
        });

        var resetTip = L("ui.177");
        var resetBtn = new Div
        {
            Class = "btn ghost compact icon-btn bg-palette-reset",
            TabIndex = 0,
            Style = "width:28px;height:28px;min-width:28px;min-height:28px;padding:0;background:transparent;border:none;box-shadow:none;display:inline-flex;align-items:center;justify-content:center;cursor:pointer;flex-shrink:0;",
            OnClick = e =>
            {
                e?.StopPropagation();
                e?.CurrentTarget?.Focus();
                HandleReset();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    HandleEscape(ke);
                    return;
                }
                if (IsActivationKey(ke.Key) && !ke.HasPrimaryModifier)
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    HandleReset();
                }
            }
        };
        resetBtn.Attributes["role"] = "button";
        resetBtn.Attributes["title"] = resetTip;
        resetBtn.Attributes["aria-label"] = resetTip;
        resetBtn.Attributes["data-role"] = "background-palette-reset";
        resetBtn.Children.Add(FluentIcon.Create(AppIcons.Refresh, 14, dark ? "#ECEEF2" : "#1D1D1F"));
        header.Children.Add(resetBtn);
        surface.Children.Add(header);

        // Swatches: 18px circles inside 30px buttons with 6px right/bottom margin.
        var swatches = new Div
        {
            Style = "display:flex;flex-direction:row;flex-wrap:wrap;align-items:flex-start;gap:0;"
        };
        swatches.Attributes["data-role"] = "background-palette-swatches";

        foreach (var rawColor in Colors)
        {
            if (!TryNormalizeHexRgb(rawColor, out var norm))
                continue;
            var captured = norm;
            var isActive = string.Equals(_committedColor, norm, StringComparison.Ordinal);
            var swatchClass = "color-palette-swatch";
            if (isActive)
                swatchClass += " active";

            var btn = new Div
            {
                Class = swatchClass,
                TabIndex = 0,
                OnClick = e =>
                {
                    e?.StopPropagation();
                    e?.CurrentTarget?.Focus();
                    SelectSwatch(captured);
                },
                OnKeyDown = ke =>
                {
                    if (ke.Key == "Escape")
                    {
                        HandleEscape(ke);
                        return;
                    }
                    if (IsActivationKey(ke.Key) && !ke.HasPrimaryModifier)
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        SelectSwatch(captured);
                    }
                }
            };
            btn.Attributes["role"] = "button";
            btn.Attributes["title"] = norm;
            btn.Attributes["aria-label"] = norm;
            btn.Attributes["aria-pressed"] = isActive ? "true" : "false";
            btn.Attributes["data-role"] = "background-palette-swatch";
            btn.Attributes["data-color"] = norm;
            btn.Attributes["data-active"] = isActive ? "true" : "false";

            var dot = new Div
            {
                Class = "color-palette-dot",
                Style = $"width:18px;height:18px;border-radius:999px;background:{norm};flex-shrink:0;pointer-events:none;"
            };
            dot.Attributes["data-role"] = "background-palette-dot";
            btn.Children.Add(dot);
            swatches.Children.Add(btn);
        }
        surface.Children.Add(swatches);

        // Hex input (#RRGGBB only; draft until Enter/blur)
        var input = new global::AwAUI.UI.Input
        {
            Ref = _inputRef,
            Class = "settings-inline-input",
            Value = _draftText,
            Placeholder = "#RRGGBB",
            Style = "width:100%;min-width:0;height:28px;min-height:28px;padding:0 8px;box-sizing:border-box;border:none;outline:none;background:transparent;color:var(--text-primary);font-family:var(--font-ui);font-size:13px;line-height:13px;caret-color:var(--input-caret);",
            OnInput = e => HandleInput(e?.Value ?? ""),
            OnBlur = _ =>
            {
                if (!_closing && !_isUnmounted)
                    CommitInput();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Enter")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    CommitInput();
                }
                else if (ke.Key == "Escape")
                {
                    HandleEscape(ke);
                }
            }
        };
        input.Attributes["title"] = L("color.palette.hex_hint");
        input.Attributes["aria-label"] = L("background.palette.custom");
        input.Attributes["data-role"] = "background-palette-input";
        surface.Children.Add(input);

        if (!string.IsNullOrEmpty(_errorText))
        {
            var err = new Span(_errorText)
            {
                Style = "font-size:11.5px;line-height:16px;color:var(--danger);"
            };
            err.Attributes["data-role"] = "background-palette-error";
            err.Attributes["data-text"] = _errorText;
            surface.Children.Add(err);
        }

        return surface;
    }
}
