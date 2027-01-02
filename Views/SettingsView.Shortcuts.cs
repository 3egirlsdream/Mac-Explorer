using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Input;
using Avalonia.Threading;
using AwAUI.UI;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Controls;
#if !WINDOWS
using MacExplorer.AwAUI.Platform.MacOS;
#endif
using MacExplorer.AwAUI.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.AwAUI.Views;

public sealed partial class AwSettingsView
{
    public bool IsRecordingShortcut => _shortcutSettings?.IsRecording == true;

    public void CancelShortcutRecording() => _shortcutSettings?.CancelRecording();

    public void OnWindowDeactivated() => _shortcutSettings?.OnWindowDeactivated();

    private ShortcutSettingsController EnsureShortcutSettings()
        => _shortcutSettings ??= new ShortcutSettingsController(
            _services.GetService<IShortcutService>(),
            InvalidateFromShortcutSettings,
            () => Root?.Host?.TopLevel);

    private void InvalidateFromShortcutSettings()
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            if (IsMounted) Invalidate();
            return;
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (IsMounted) Invalidate();
        });
    }

    private Div BuildShortcutsPage(bool dark) => EnsureShortcutSettings().Build(dark);

    internal static Div BuildShortcutPageHeader(string title, string? description = null, Node? trailing = null)
        => BuildPageHeader(title, description, trailing);

    internal static Div BuildShortcutSection(string? sectionTitle, params Node[] groups)
        => BuildSection(sectionTitle, groups);

    internal static Div BuildShortcutGroup(params Node[] rows)
        => BuildGroup(rows);

    internal static Div BuildShortcutRow(string title, Node control, string? subtitle = null, bool compact = false)
        => BuildRow(title, control, subtitle, compact: compact);
}

/// <summary>
/// 1:1 AwAUI implementation of Controls/ShortcutSettingsView.cs:
/// global hints toggle, all editable &amp; read-only shortcut groups/actions from IShortcutService.Definitions,
/// IShortcutService.BeginRecording global capture lifecycle, modifier toggles, clear, conflict resolution,
/// per-row reset, reset all, and automatic recording release on Esc / section switch / blur / deactivation / unmount.
/// </summary>
internal sealed class ShortcutSettingsController : IShortcutRecordingOwner
{
    private const string StyleSheetName = "macexplorer.shortcuts";
    private const string StyleSheetCss = """
.btn.shortcut-main-key {
  outline: none;
  box-shadow: var(--shadow-control);
}
.btn.shortcut-main-key.recording {
  box-shadow: 0 0 0 1.5px var(--accent);
}
.btn.shortcut-main-key:focus-visible,
.btn.shortcut-main-key.recording:focus-visible,
.btn.shortcut-modifier:focus-visible {
  outline: none;
  box-shadow: var(--focus-outline-shadow);
}
""";
    private static bool _stylesRegistered;

    private readonly IShortcutService? _shortcuts;
    private readonly Action _invalidate;
    private readonly Func<global::AwAUI.UI.Window?>? _resolveWindow;
    private readonly Dictionary<string, RowErrorState> _rowErrors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _keyRefs = new(StringComparer.Ordinal);
    private IDisposable? _recording;
    private IDisposable? _recordingKeyObserver;
    private DispatcherTimer? _recordingPollTimer;
    private global::AwAUI.UI.UIHost? _observedHost;
    private string? _recordingId;
    private object? _recordingToken;
    private global::AwAUI.UI.Window? _recordingWindow;
    private string? _keyboardActivationId;
    private string? _keyboardActivationKey;
    private ILocalizationService? _language;
    private global::AwAUI.UI.Window? _window;
    private bool _subscribed;

    private sealed record RowErrorState(string Message, ShortcutBinding? PendingConflictBinding);

    static ShortcutSettingsController()
    {
        EnsureStyles();
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate(StyleSheetCss, StyleSheetName);
    }

    public ShortcutSettingsController(
        IShortcutService? shortcuts,
        Action invalidate,
        Func<global::AwAUI.UI.Window?>? resolveWindow = null)
    {
        _shortcuts = shortcuts;
        _invalidate = invalidate;
        _resolveWindow = resolveWindow;
    }

    internal global::AwAUI.UI.Window? AttachedWindowForTesting => _window;
    internal Action<string>? OnShortcutKeyFocusRequestedForTest { get; set; }
    internal Func<global::AwAUI.UI.Window, Action, IDisposable?>? RecordingKeyObserverFactoryForTesting { get; set; }
    internal bool IsKeyObserverArmedForTesting => _recordingKeyObserver != null;
    internal bool IsPollTimerArmedForTesting => _recordingPollTimer?.IsEnabled == true;
    internal bool IsFrameObserverArmedForTesting => _observedHost != null;
    internal void PollRecordingWindowForTesting() => CheckRecordingWindowStillActive();

    public bool IsRecording => _recordingId != null;

    public string? RecordingId => _recordingId;

    public string? GetRowError(string id) => _rowErrors.TryGetValue(id, out var err) ? err.Message : null;

    public bool HasPendingConflict(string id)
        => _rowErrors.TryGetValue(id, out var err) && err.PendingConflictBinding != null;

    public void Attach(global::AwAUI.UI.Window? window = null)
    {
        if (_shortcuts != null && !_subscribed)
        {
            _shortcuts.Changed += OnExternalStateChanged;
            _shortcuts.RecordingChanged += OnRecordingChanged;
            _subscribed = true;
        }
        if (_language == null)
        {
            _language = LocalizationService.Current;
            if (_language != null)
                _language.LanguageChanged += OnExternalStateChanged;
        }
        var targetWindow = window ?? _resolveWindow?.Invoke() ?? Avalonia.Platform.Storage.AwHostBridge.MainWindow;
        if (!ReferenceEquals(_window, targetWindow))
        {
            if (_recordingId != null) CancelRecording();
            if (_window != null) _window.IsActiveChanged -= OnWindowDeactivatedEvent;
            _window = targetWindow;
            if (_window != null) _window.IsActiveChanged += OnWindowDeactivatedEvent;
        }
    }

    public void Detach()
    {
        CancelRecording(invalidate: false);
        if (_shortcuts != null && _subscribed)
        {
            _shortcuts.Changed -= OnExternalStateChanged;
            _shortcuts.RecordingChanged -= OnRecordingChanged;
            _subscribed = false;
        }
        if (_language != null)
        {
            _language.LanguageChanged -= OnExternalStateChanged;
            _language = null;
        }
        if (_window != null)
        {
            _window.IsActiveChanged -= OnWindowDeactivatedEvent;
            _window = null;
        }
    }

    public void OnSectionDeactivated() => CancelRecording();

    public void OnFocusLost() => CancelRecording();

    public void OnWindowDeactivated() => CancelRecording();

    private static bool IsButtonActivation(KeyEvent e)
        => e.Key is "Enter" or " " or "Space" or "Spacebar"
            && e.Modifiers == AwKeyModifiers.None && !e.IsComposing;

    private static string ActivationKey(KeyEvent e) => e.Key == "Enter" ? "Enter" : "Space";

    private static void MakeKeyboardButton(Div button, bool enabled, Action activate)
    {
        button.TabIndex = enabled ? 0 : null;
        button.Attributes["role"] = "button";
        button.Attributes["aria-disabled"] = enabled ? "false" : "true";
        button.OnKeyDown = enabled ? e =>
        {
            if (!IsButtonActivation(e)) return;
            e.PreventDefault();
            e.StopPropagation();
            if (!e.IsRepeat) activate();
        } : null;
    }

    private void ArmRecordingFromKeyboard(string id, KeyEvent e)
    {
        if (IsRecording || !IsButtonActivation(e)) return;
        e.PreventDefault();
        e.StopPropagation();
        if (e.IsRepeat) return;
        _keyboardActivationId = id;
        _keyboardActivationKey = ActivationKey(e);
    }

    private void ReleaseRecordingFromKeyboard(string id, KeyEvent e)
    {
        if (_keyboardActivationId != id || !IsButtonActivation(e)
            || _keyboardActivationKey != ActivationKey(e)) return;
        e.PreventDefault();
        e.StopPropagation();
        _keyboardActivationId = null;
        _keyboardActivationKey = null;
        // Start only once the activating key is released. Its own repeated Enter/Space
        // must not be interpreted by the root shortcut capture as the new binding.
        if (!IsRecording) StartRecording(id);
    }

    private void OnRecordingKeyBlur(string id)
    {
        if (_keyboardActivationId == id)
        {
            _keyboardActivationId = null;
            _keyboardActivationKey = null;
        }
        if (_recordingId == id) CancelRecording();
    }

    private void OnWindowDeactivatedEvent(global::AwAUI.UI.Window window, bool active)
    {
        if (!active) CancelRecording();
    }

    bool IShortcutRecordingOwner.AllowsKeyCapture(global::AwAUI.UI.Window? sourceWindow)
    {
        var window = _recordingWindow;
        if (sourceWindow == null || window == null || !ReferenceEquals(sourceWindow, window))
        {
            InvalidateOwnedRecordingFromGuard();
            return false;
        }
        if (!IsWindowActive(window))
        {
            InvalidateOwnedRecordingFromGuard();
            return false;
        }
        return true;
    }

    private static bool IsWindowActive(global::AwAUI.UI.Window window)
        => window.Host != null && !window.IsClosed && window.IsActive;

    private void InvalidateOwnedRecordingFromGuard() => CancelRecording();

    private void OnExternalStateChanged() => _invalidate();

    private void OnRecordingChanged()
    {
        if (_shortcuts == null) return;
        var hasOwnState = _recording != null || _recordingId != null || _recordingToken != null;
        if (_shortcuts.IsRecording)
        {
            if (!hasOwnState) return;
            if (!ShortcutRecordingOwnership.IsOwner(_shortcuts, this, _recordingToken)
                || !ShortcutRecordingOwnership.IsStarting(_shortcuts))
            {
                ClearOwnedState(invalidate: true);
            }
            return;
        }
        if (hasOwnState) ClearOwnedState(invalidate: true);
    }

    private void ArmRecordingWindowObservation()
    {
        DisarmRecordingWindowObservation();
        var window = _recordingWindow;
        if (window == null) return;

        IDisposable? observer = null;
        if (RecordingKeyObserverFactoryForTesting != null)
        {
            observer = RecordingKeyObserverFactoryForTesting(window, OnRecordingWindowResignedKey);
        }
#if !WINDOWS
        else if (OperatingSystem.IsMacOS())
        {
            observer = MacWindowChromeBridge.ObserveWindowResignKey(window, OnRecordingWindowResignedKey);
        }
#endif
        _recordingKeyObserver = observer;
        if (observer != null) return;

        var host = window.Host;
        if (host != null)
        {
            _observedHost = host;
            host.FrameCompleted += OnRecordingFrameCompleted;
        }
        _recordingPollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _recordingPollTimer.Tick += OnRecordingPollTick;
        _recordingPollTimer.Start();
    }

    private void DisarmRecordingWindowObservation()
    {
        if (_observedHost != null)
        {
            _observedHost.FrameCompleted -= OnRecordingFrameCompleted;
            _observedHost = null;
        }
        var observer = _recordingKeyObserver;
        _recordingKeyObserver = null;
        if (observer != null)
        {
            try { observer.Dispose(); } catch { }
        }
        var timer = _recordingPollTimer;
        _recordingPollTimer = null;
        if (timer != null)
        {
            timer.Tick -= OnRecordingPollTick;
            try { timer.Dispose(); } catch { }
        }
    }

    private void OnRecordingWindowResignedKey()
    {
        if (_recordingId == null || _shortcuts == null || _recordingToken == null) return;
        if (!ShortcutRecordingOwnership.IsOwner(_shortcuts, this, _recordingToken)) return;
        InvalidateOwnedRecordingFromGuard();
    }

    private void OnRecordingPollTick(object? sender, EventArgs e) => CheckRecordingWindowStillActive();

    private void OnRecordingFrameCompleted(global::AwAUI.UI.UIHost host) => CheckRecordingWindowStillActive();

    private void CheckRecordingWindowStillActive()
    {
        if (_recordingId == null || _shortcuts == null || _recordingToken == null) return;
        if (!ShortcutRecordingOwnership.IsOwner(_shortcuts, this, _recordingToken))
        {
            ClearOwnedState(invalidate: true);
            return;
        }
        if (_recordingWindow is { } window && !IsWindowActive(window))
            CancelRecording();
    }

    private void ClearOwnedState(bool invalidate)
    {
        var hadRecording = _recording != null || _recordingId != null || _recordingToken != null;
        _keyboardActivationId = null;
        _keyboardActivationKey = null;
        DisarmRecordingWindowObservation();
        var token = _recordingToken;
        _recording = null;
        _recordingId = null;
        _recordingToken = null;
        _recordingWindow = null;
        if (_shortcuts != null && token != null)
            ShortcutRecordingOwnership.Unregister(_shortcuts, this, token);
        if (hadRecording && invalidate)
            _invalidate();
    }

    public void StartRecording(string id)
    {
        if (_shortcuts == null) return;
        var definition = FindDefinition(id);
        if (definition is not { IsEditable: true }) return;

        CancelRecording(invalidate: false);
        var window = _window ?? _resolveWindow?.Invoke();
        if (window != null && !IsWindowActive(window))
            return;

        _recordingId = id;
        _rowErrors.Remove(id);
        _recordingWindow = window;
        _recordingToken = ShortcutRecordingOwnership.Register(_shortcuts, this);
        ShortcutRecordingOwnership.BeginStart(_shortcuts);
        try
        {
            _recording = _shortcuts.BeginRecording((key, modifiers) => HandleRecordedKey(id, key, modifiers));
        }
        catch
        {
            CancelRecording(invalidate: false);
            throw;
        }
        finally
        {
            ShortcutRecordingOwnership.EndStart(_shortcuts);
        }

        ArmRecordingWindowObservation();
        if (!string.Equals(_recordingId, id, StringComparison.Ordinal))
            return;
        if (_recordingWindow is { } armedWindow && !IsWindowActive(armedWindow))
        {
            CancelRecording();
            return;
        }
        _invalidate();
        FocusMainKey(id);
    }

    private Ref<Element> GetKeyRef(string id)
    {
        if (!_keyRefs.TryGetValue(id, out var keyRef))
        {
            keyRef = new Ref<Element>();
            _keyRefs[id] = keyRef;
        }
        return keyRef;
    }

    private void FocusMainKey(string id)
    {
        OnShortcutKeyFocusRequestedForTest?.Invoke(id);
        Dispatcher.UIThread.Post(() =>
        {
            if (_recordingId == id && _keyRefs.TryGetValue(id, out var keyRef))
                keyRef.Current?.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void HandleRecordedKey(string id, Key key, KeyModifiers modifiers)
    {
        if (_shortcuts == null || !string.Equals(_recordingId, id, StringComparison.Ordinal))
            return;

        if (_recordingToken == null || !ShortcutRecordingOwnership.IsOwner(_shortcuts, this, _recordingToken))
        {
            ClearOwnedState(invalidate: true);
            return;
        }
        if (_recordingWindow is { } ownerWindow && !IsWindowActive(ownerWindow))
        {
            CancelRecording();
            return;
        }

        if (key == Key.Escape)
        {
            CancelRecording();
            return;
        }
        if (ShortcutService.IsModifier(key))
            return;

        var cleanModifiers = modifiers & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift);
        var candidate = new ShortcutBinding(key, cleanModifiers);
        if (!_shortcuts.TrySet(id, candidate, out var error, out var conflict))
        {
            ShowError(id, error, conflict?.IsEditable == true ? candidate : null);
            return;
        }

        ShowError(id, null, invalidate: false);
        CancelRecording();
    }

    public void CancelRecording(bool invalidate = true)
    {
        var ownsSession = _shortcuts != null && _recordingToken != null
            && ShortcutRecordingOwnership.IsOwner(_shortcuts, this, _recordingToken);
        var recording = _recording;
        var hadRecording = recording != null || _recordingId != null || _recordingToken != null;
        ClearOwnedState(invalidate: false);
        if (ownsSession)
        {
            try { recording?.Dispose(); } catch { }
        }
        if (hadRecording && invalidate)
            _invalidate();
    }

    public void ToggleModifier(string id, KeyModifiers modifier)
    {
        if (_shortcuts == null) return;
        var definition = FindDefinition(id);
        if (definition is not { IsEditable: true }) return;

        CancelRecording(invalidate: false);
        var current = _shortcuts.GetBindings(id).FirstOrDefault();
        if (current == null)
        {
            StartRecording(id);
            return;
        }

        var candidate = current with { Modifiers = current.Modifiers ^ modifier };
        if (_shortcuts.TrySet(id, candidate, out var error, out var conflict))
            ShowError(id, null);
        else
            ShowError(id, error, conflict?.IsEditable == true ? candidate : null);
    }

    public void ClearShortcut(string id)
    {
        if (_shortcuts == null) return;
        CancelRecording(invalidate: false);
        _shortcuts.TryClear(id, out var error);
        ShowError(id, error);
    }

    public void ResetShortcut(string id)
    {
        if (_shortcuts == null) return;
        CancelRecording(invalidate: false);
        _shortcuts.TryReset(id, out var error);
        ShowError(id, error);
    }

    public void ReplaceConflict(string id)
    {
        if (_shortcuts == null) return;
        if (!_rowErrors.TryGetValue(id, out var err) || err.PendingConflictBinding is not { } candidate)
            return;

        CancelRecording(invalidate: false);
        if (_shortcuts.TrySetReplacingConflict(id, candidate, out var error))
        {
            _rowErrors.Clear();
            _invalidate();
        }
        else
        {
            ShowError(id, error);
        }
    }

    public void ResetAll()
    {
        if (_shortcuts == null) return;
        CancelRecording(invalidate: false);
        _shortcuts.ResetAll();
        _rowErrors.Clear();
        _invalidate();
    }

    public void SetHintsEnabled(bool enabled)
    {
        if (_shortcuts == null) return;
        CancelRecording(invalidate: false);
        _shortcuts.HintsEnabled = enabled;
        _invalidate();
    }

    private ShortcutDefinition? FindDefinition(string id)
        => _shortcuts?.Definitions.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));

    private void ShowError(string id, string? error, ShortcutBinding? conflictCandidate = null, bool invalidate = true)
    {
        if (string.IsNullOrEmpty(error))
            _rowErrors.Remove(id);
        else
            _rowErrors[id] = new RowErrorState(error, conflictCandidate);

        if (invalidate)
            _invalidate();
    }

    public Div Build(bool dark)
    {
        var col = new Div { Style = "display:flex;flex-direction:column;gap:16px;" };
        col.Children.Add(AwSettingsView.BuildShortcutPageHeader(LocalizationText.Get("快捷键")));

        if (_shortcuts == null || _shortcuts.Definitions.Count == 0)
        {
            col.Children.Add(AwSettingsView.BuildShortcutGroup(
                GlobalControls.InfoFieldRow(LocalizationText.Get("快捷键"), LocalizationText.Get("未初始化"))));
            return col;
        }

        var isMac = OperatingSystem.IsMacOS();
        var hintLabel = LocalizationText.Get(isMac ? "长按 Cmd 显示快捷键提示" : "长按 Ctrl 显示快捷键提示");
        var hintTip = LocalizationText.Get(isMac
            ? "单独按住 Cmd 700 毫秒显示全部快捷键；松开或执行操作后消失。"
            : "单独按住 Ctrl 700 毫秒显示全部快捷键；松开或执行操作后消失。");

        var hintToggle = GlobalControls.CompactToggleSwitch(
            _shortcuts.HintsEnabled,
            SetHintsEnabled,
            isEnabled: true,
            ariaLabel: hintLabel,
            tooltip: hintTip);
        var hintRow = AwSettingsView.BuildShortcutRow(hintLabel, hintToggle, compact: true);
        hintRow.Attributes["title"] = hintTip;
        hintRow.Attributes["data-role"] = "hints-row";
        hintRow.Attributes["data-label"] = hintLabel;
        col.Children.Add(AwSettingsView.BuildShortcutGroup(hintRow));

        var modifierButtons = isMac
            ? new[]
            {
                (KeyModifiers.Control, "Control", "Control"),
                (KeyModifiers.Alt, "⌥", "Option"),
                (KeyModifiers.Shift, "⇧", "Shift"),
                (KeyModifiers.Meta, "⌘", "Cmd")
            }
            : new[]
            {
                (KeyModifiers.Control, "Ctrl", "Ctrl"),
                (KeyModifiers.Alt, "Alt", "Alt"),
                (KeyModifiers.Shift, "Shift", "Shift")
            };

        foreach (var group in _shortcuts.Definitions.GroupBy(d => d.Group))
        {
            var rows = new List<Node>();
            foreach (var definition in group)
                rows.Add(BuildDefinitionRow(definition, modifierButtons, dark));

            var sectionTitle = LocalizationText.Get(group.Key);
            var section = AwSettingsView.BuildShortcutSection(sectionTitle, AwSettingsView.BuildShortcutGroup(rows.ToArray()));
            section.Attributes["data-shortcut-group"] = group.Key;
            section.Attributes["data-label"] = sectionTitle;
            col.Children.Add(section);
        }

        var resetAllLabel = LocalizationText.Get("恢复全部默认");
        var resetAllBtn = GlobalControls.Button(resetAllLabel, ResetAll, "secondary", compact: true);
        resetAllBtn.OnClick = e =>
        {
            e?.StopPropagation();
            ResetAll();
        };
        MakeKeyboardButton(resetAllBtn, true, ResetAll);
        resetAllBtn.Attributes["data-role"] = "reset-all";
        resetAllBtn.Attributes["data-label"] = resetAllLabel;
        resetAllBtn.Attributes["aria-label"] = resetAllLabel;

        var footer = new Div { Style = "display:flex;flex-direction:row;justify-content:flex-end;" };
        footer.Children.Add(resetAllBtn);
        col.Children.Add(footer);

        return col;
    }

    private Div BuildDefinitionRow(
        ShortcutDefinition definition,
        (KeyModifiers Modifier, string Caption, string Label)[] modifierButtons,
        bool dark)
    {
        var defId = definition.Id;
        var bindings = _shortcuts!.GetBindings(defId);
        var binding = bindings.FirstOrDefault();
        var unbound = bindings.Count == 0;
        var isRecording = string.Equals(_recordingId, defId, StringComparison.Ordinal);

        var rowContainer = new Div
        {
            Key = $"shortcut-row:{defId}",
            Style = "display:flex;flex-direction:column;gap:4px;padding:7px 16px;min-height:40px;"
        };
        rowContainer.Attributes["data-shortcut-id"] = defId;
        rowContainer.Attributes["data-editable"] = definition.IsEditable ? "true" : "false";

        var fields = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;gap:8px;min-width:0;"
        };

        var nameSpan = new Span(definition.DisplayName)
        {
            Style = "font-size:13px;font-weight:400;color:var(--text-primary);line-height:18px;flex:1;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
        };
        nameSpan.Attributes["title"] = definition.DisplayContext ?? definition.DisplayName;
        nameSpan.Attributes["data-label"] = definition.DisplayName;
        fields.Children.Add(nameSpan);

        var rightGroup = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-shrink:0;"
        };

        var keyGroup = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;gap:4px;flex-shrink:0;"
        };

        if (definition.IsEditable)
        {
            foreach (var (modifier, caption, label) in modifierButtons)
            {
                var capturedMod = modifier;
                var active = binding != null && binding.Modifiers.HasFlag(modifier);
                var enabled = binding != null;
                var modAria = $"{definition.DisplayName} {label}";
                var modTip = $"{modAria} · {(active ? LocalizationText.Get("已启用，点击移除") : LocalizationText.Get("未启用，点击添加"))}";

                var modCls = "btn ghost compact shortcut-modifier";
                if (active) modCls += " active";
                if (!enabled) modCls += " disabled";

                var modBg = active ? "var(--interaction-selected)" : "transparent";
                var modFg = active
                    ? "var(--accent)"
                    : (enabled ? "var(--text-secondary)" : "var(--text-disabled)");

                var modBtn = new Div
                {
                    Key = $"shortcut:{defId}:modifier:{label}",
                    Class = modCls,
                    Style = $"height:30px;min-width:30px;padding:0 8px;border-radius:6px;display:flex;align-items:center;justify-content:center;font-family:var(--font-shortcut);font-size:13px;font-weight:400;line-height:1;background:{modBg};color:{modFg};opacity:{(active ? "1" : "0.45")};cursor:{(enabled ? "pointer" : "default")};",
                    OnClick = enabled
                        ? e =>
                        {
                            e?.StopPropagation();
                            e?.CurrentTarget?.Focus();
                            ToggleModifier(defId, capturedMod);
                        }
                        : null
                };
                MakeKeyboardButton(modBtn, enabled, () => ToggleModifier(defId, capturedMod));
                modBtn.Attributes["aria-pressed"] = active ? "true" : "false";
                modBtn.Attributes["title"] = modTip;
                modBtn.Attributes["aria-label"] = modAria;
                modBtn.Attributes["data-shortcut-id"] = defId;
                modBtn.Attributes["data-role"] = $"modifier-{label.ToLowerInvariant()}";
                modBtn.Attributes["data-active"] = active ? "true" : "false";
                modBtn.Attributes["data-label"] = caption;
                modBtn.Children.Add(new Span(caption));
                keyGroup.Children.Add(modBtn);
            }

            var keyCaption = isRecording
                ? LocalizationText.Get("按键…")
                : unbound
                    ? LocalizationText.Get("未设置")
                    : binding!.KeyDisplay;
            var keyTip = unbound
                ? LocalizationText.Get("未设置 · 点击录制组合键，Esc 取消")
                : string.Join(" / ", bindings.Select(b => b.Display)) + LocalizationText.Get(" · 点击录制组合键，Esc 取消");

            var keyCls = "btn ghost compact shortcut-binding shortcut-main-key";
            if (isRecording) keyCls += " recording";
            if (unbound) keyCls += " unbound";

            var keyBg = isRecording ? "var(--interaction-selected)" : "var(--surface-elevated)";
            var keyFg = isRecording
                ? "var(--accent)"
                : (unbound ? "var(--text-muted)" : "var(--text-primary)");

            var keyBtn = new Div
            {
                Key = $"shortcut:{defId}:key",
                Ref = GetKeyRef(defId),
                TabIndex = 0,
                Class = keyCls,
                Style = $"min-width:52px;height:30px;padding:0 9px;border-radius:6px;display:flex;align-items:center;justify-content:center;cursor:pointer;font-family:var(--font-shortcut);font-size:13px;font-weight:400;line-height:1;background:{keyBg};color:{keyFg};",
                OnClick = e =>
                {
                    e?.StopPropagation();
                    e?.CurrentTarget?.Focus();
                    StartRecording(defId);
                },
                OnKeyDown = e => ArmRecordingFromKeyboard(defId, e),
                OnKeyUp = e => ReleaseRecordingFromKeyboard(defId, e),
                OnBlur = _ => OnRecordingKeyBlur(defId)
            };
            keyBtn.Attributes["role"] = "button";
            keyBtn.Attributes["aria-disabled"] = "false";
            keyBtn.Attributes["aria-pressed"] = isRecording ? "true" : "false";
            keyBtn.Attributes["title"] = keyTip;
            keyBtn.Attributes["aria-label"] = LocalizationText.Get("{0}主键", definition.DisplayName);
            keyBtn.Attributes["data-shortcut-id"] = defId;
            keyBtn.Attributes["data-role"] = "key";
            keyBtn.Attributes["data-label"] = keyCaption;
            keyBtn.Children.Add(new Span(keyCaption));
            keyGroup.Children.Add(keyBtn);
            rightGroup.Children.Add(keyGroup);

            var actionButtons = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:2px;flex-shrink:0;"
            };

            var clearBtn = GlobalControls.Button(
                null,
                () => ClearShortcut(defId),
                "ghost",
                iconPath: AppIcons.Close,
                iconSize: 12,
                title: LocalizationText.Get("清除"),
                isIconOnly: true,
                enabled: !unbound,
                extraClass: "icon-action shortcut-clear");
            if (!unbound)
            {
                clearBtn.OnClick = e =>
                {
                    e?.StopPropagation();
                    ClearShortcut(defId);
                };
            }
            MakeKeyboardButton(clearBtn, !unbound, () => ClearShortcut(defId));
            clearBtn.Attributes["aria-label"] = LocalizationText.Get("清除{0}快捷键", definition.DisplayName);
            clearBtn.Attributes["data-shortcut-id"] = defId;
            clearBtn.Attributes["data-role"] = "clear";
            actionButtons.Children.Add(clearBtn);

            var resetBtn = GlobalControls.Button(
                null,
                () => ResetShortcut(defId),
                "ghost",
                iconPath: AppIcons.Refresh,
                iconSize: 14,
                title: LocalizationText.Get("恢复默认"),
                isIconOnly: true,
                enabled: true,
                extraClass: "icon-action shortcut-reset");
            resetBtn.OnClick = e =>
            {
                e?.StopPropagation();
                ResetShortcut(defId);
            };
            MakeKeyboardButton(resetBtn, true, () => ResetShortcut(defId));
            resetBtn.Attributes["aria-label"] = LocalizationText.Get("恢复{0}默认快捷键", definition.DisplayName);
            resetBtn.Attributes["data-shortcut-id"] = defId;
            resetBtn.Attributes["data-role"] = "reset";
            actionButtons.Children.Add(resetBtn);

            rightGroup.Children.Add(actionButtons);
        }
        else
        {
            var readonlyCaption = string.Join(" / ", bindings.Select(b => b.Display));
            var readonlyBtn = new Div
            {
                Class = "btn ghost compact shortcut-binding disabled",
                Style = "min-width:96px;height:30px;padding:0 9px;border-radius:6px;display:flex;align-items:center;justify-content:center;font-family:var(--font-shortcut);font-size:13px;font-weight:400;line-height:1;background:transparent;color:var(--text-muted);opacity:0.75;cursor:default;"
            };
            if (definition.DisplayContext != null)
                readonlyBtn.Attributes["title"] = definition.DisplayContext;
            readonlyBtn.Attributes["aria-label"] = LocalizationText.Get("{0}快捷键", definition.DisplayName);
            readonlyBtn.Attributes["data-shortcut-id"] = defId;
            readonlyBtn.Attributes["data-role"] = "readonly-key";
            readonlyBtn.Attributes["data-label"] = readonlyCaption;
            readonlyBtn.Children.Add(new Span(readonlyCaption));
            keyGroup.Children.Add(readonlyBtn);
            rightGroup.Children.Add(keyGroup);
        }

        fields.Children.Add(rightGroup);
        rowContainer.Children.Add(fields);

        if (_rowErrors.TryGetValue(defId, out var rowError))
        {
            var errorRow = new Div
            {
                Style = "display:flex;flex-direction:row;align-items:center;gap:8px;flex-wrap:wrap;"
            };
            errorRow.Attributes["data-shortcut-id"] = defId;
            errorRow.Attributes["data-role"] = "error-row";

            var errorSpan = new Span(rowError.Message)
            {
                Class = "shortcut-error",
                Style = "font-size:11.5px;line-height:16px;color:var(--danger);"
            };
            errorSpan.Attributes["data-role"] = "error-text";
            errorSpan.Attributes["data-label"] = rowError.Message;
            errorRow.Children.Add(errorSpan);

            if (rowError.PendingConflictBinding != null)
            {
                var replaceLabel = LocalizationText.Get("解除对方并应用");
                var replaceBtn = GlobalControls.Button(replaceLabel, () => ReplaceConflict(defId), "secondary", compact: true);
                replaceBtn.OnClick = e =>
                {
                    e?.StopPropagation();
                    ReplaceConflict(defId);
                };
                MakeKeyboardButton(replaceBtn, true, () => ReplaceConflict(defId));
                replaceBtn.Attributes["data-shortcut-id"] = defId;
                replaceBtn.Attributes["data-role"] = "replace-conflict";
                replaceBtn.Attributes["data-label"] = replaceLabel;
                replaceBtn.Attributes["aria-label"] = $"{definition.DisplayName} {replaceLabel}";
                errorRow.Children.Add(replaceBtn);
            }

            rowContainer.Children.Add(errorRow);
        }

        return rowContainer;
    }
}
