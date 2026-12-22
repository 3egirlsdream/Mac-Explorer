using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

internal sealed class ShortcutSettingsView : StackPanel
{
    private readonly IShortcutService _shortcuts;
    private readonly ToggleSwitch _hints;
    private readonly Dictionary<string, RowWidgets> _rows = [];
    private readonly List<(TextBlock Title, string Group)> _groups = [];
    private readonly TextBlock _hintLabel;
    private readonly Grid _hintRow;
    private readonly Button _resetAll;
    private ILocalizationService? _language;
    private IDisposable? _recording;
    private string? _recordingId;
    private Window? _window;
    private bool _subscribed;
    private bool _updating;

    private sealed class RowWidgets
    {
        public required Button KeyButton { get; init; }
        public required Dictionary<KeyModifiers, Button> Modifiers { get; init; }
        public required StackPanel ErrorRow { get; init; }
        public required TextBlock ErrorText { get; init; }
        public required Button ReplaceButton { get; init; }
        public required TextBlock Name { get; init; }
        public Button? ClearButton { get; init; }
        public Button? ResetButton { get; init; }
        public ShortcutBinding? PendingConflictBinding { get; set; }
    }

    internal ShortcutSettingsView(IShortcutService shortcuts)
    {
        _shortcuts = shortcuts;
        Spacing = 12;
        var isMac = OperatingSystem.IsMacOS();
        _hints = new ToggleSwitch { Classes = { "settings-toggle", "compact" }, IsChecked = shortcuts.HintsEnabled };
        AutomationProperties.SetName(_hints, LocalizationText.Get(isMac ? "长按 Cmd 显示快捷键提示" : "长按 Ctrl 显示快捷键提示"));
        var hintRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        _hintRow = hintRow;
        _hintLabel = new TextBlock { Classes = { "settings-label" }, VerticalAlignment = VerticalAlignment.Center };
        hintRow.Children.Add(_hintLabel);
        Grid.SetColumn(_hints, 1); hintRow.Children.Add(_hints);
        Children.Add(new Border
        {
            Classes = { "settings-group" },
            Child = new Border { Classes = { "settings-compact-row" }, Child = hintRow }
        });
        ToolTip.SetTip(hintRow, LocalizationText.Get(isMac
            ? "单独按住 Cmd 700 毫秒显示全部快捷键；松开或执行操作后消失。"
            : "单独按住 Ctrl 700 毫秒显示全部快捷键；松开或执行操作后消失。"));
        _hints.IsCheckedChanged += (_, _) => { if (!_updating) shortcuts.HintsEnabled = _hints.IsChecked == true; };

        foreach (var group in shortcuts.Definitions.GroupBy(d => d.Group))
        {
            var section = new StackPanel { Spacing = 6 };
            var groupTitle = new TextBlock { Classes = { "settings-section-title" } };
            _groups.Add((groupTitle, group.Key));
            section.Children.Add(groupTitle);
            var rows = new StackPanel();
            var definitions = group.ToArray();
            for (var i = 0; i < definitions.Length; i++)
            {
                var definition = definitions[i];
                var fields = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
                var name = new TextBlock
                {
                    Text = definition.DisplayName,
                    VerticalAlignment = VerticalAlignment.Center,
                    Classes = { "settings-label" },
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                fields.Children.Add(name);
                ToolTip.SetTip(name, definition.Context != null
                    ? definition.DisplayContext
                    : definition.DisplayName);

                var keys = new AppButton
                {
                    Classes = { "ghost", "compact", "shortcut-binding" },
                    Name = "ShortcutBinding_" + definition.Id.Replace('.', '_'),
                    IsEnabled = definition.IsEditable
                };
                var keyGroup = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
                var modifiers = new Dictionary<KeyModifiers, Button>();
                Grid.SetColumn(keyGroup, 1); fields.Children.Add(keyGroup);
                Button? clear = null;
                Button? reset = null;

                if (definition.IsEditable)
                {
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
                    foreach (var (modifier, caption, label) in modifierButtons)
                    {
                        var button = new AppButton
                        {
                            Content = caption,
                            Classes = { "ghost", "compact", "shortcut-modifier" },
                            Name = "ShortcutModifier_" + definition.Id.Replace('.', '_') + "_" + label
                        };
                        AutomationProperties.SetName(button, $"{definition.DisplayName} {label}");
                        button.Click += (_, _) =>
                        {
                            CancelRecording();
                            var current = shortcuts.GetBindings(definition.Id).FirstOrDefault();
                            if (current == null)
                            {
                                StartRecording(definition.Id);
                                return;
                            }
                            var candidate = current with { Modifiers = current.Modifiers ^ modifier };
                            if (shortcuts.TrySet(definition.Id, candidate, out var error, out var conflict))
                                ShowError(definition.Id, null);
                            else
                                ShowError(definition.Id, error, conflict?.IsEditable == true ? candidate : null);
                        };
                        modifiers[modifier] = button;
                        keyGroup.Children.Add(button);
                    }
                    keys.Classes.Add("shortcut-main-key");
                    AutomationProperties.SetName(keys, LocalizationText.Get("{0}主键", definition.DisplayName));
                    keys.Click += (_, _) => StartRecording(definition.Id);
                    keys.LostFocus += (_, _) => { if (_recordingId == definition.Id) CancelRecording(); };

                    var actionButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                    clear = new AppButton
                    {
                        Classes = { "ghost", "compact", "icon-action" },
                        Name = "ShortcutClear_" + definition.Id.Replace('.', '_'),
                        Content = new PathIcon { Data = Geometry.Parse(Assets.Icons.Close), Width = 12, Height = 12 }
                    };
                    clear.Click += (_, _) =>
                    {
                        CancelRecording();
                        shortcuts.TryClear(definition.Id, out var error);
                        ShowError(definition.Id, error);
                    };
                    reset = new AppButton
                    {
                        Classes = { "ghost", "compact", "icon-action" },
                        Name = "ShortcutReset_" + definition.Id.Replace('.', '_'),
                        Content = new PathIcon { Data = Geometry.Parse(Assets.Icons.Refresh), Width = 14, Height = 14 }
                    };
                    reset.Click += (_, _) =>
                    {
                        CancelRecording();
                        shortcuts.TryReset(definition.Id, out var error);
                        ShowError(definition.Id, error);
                    };
                    actionButtons.Children.Add(clear);
                    actionButtons.Children.Add(reset);
                    Grid.SetColumn(actionButtons, 2); fields.Children.Add(actionButtons);
                }
                else
                {
                    AutomationProperties.SetName(keys, LocalizationText.Get("{0}快捷键", definition.DisplayName));
                }

                keyGroup.Children.Add(keys);

                var errorText = new TextBlock { Classes = { "shortcut-error" }, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                var replaceButton = new AppButton
                {
                    Classes = { "secondary", "compact" },
                    Name = "ShortcutReplace_" + definition.Id.Replace('.', '_'),
                    IsVisible = false,
                    Content = LocalizationText.Get("解除对方并应用")
                };
                replaceButton.Click += (_, _) =>
                {
                    if (_rows[definition.Id].PendingConflictBinding is not { } candidate) return;
                    CancelRecording();
                    if (shortcuts.TrySetReplacingConflict(definition.Id, candidate, out var error))
                    {
                        foreach (var rowWidgets in _rows.Values)
                            HideError(rowWidgets);
                    }
                    else
                    {
                        ShowError(definition.Id, error);
                    }
                };
                var errorRow = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    IsVisible = false,
                    Children = { errorText, replaceButton }
                };

                var body = new StackPanel { Spacing = 4, Children = { fields, errorRow } };
                var border = new Border { Classes = { "settings-compact-row" }, Child = body };
                if (i < definitions.Length - 1) border.Classes.Add("settings-divider");
                rows.Children.Add(border);
                _rows[definition.Id] = new RowWidgets
                {
                    KeyButton = keys,
                    Modifiers = modifiers,
                    ErrorRow = errorRow,
                    ErrorText = errorText,
                    ReplaceButton = replaceButton,
                    Name = name,
                    ClearButton = clear,
                    ResetButton = reset
                };
            }
            section.Children.Add(new Border { Classes = { "settings-group" }, Child = rows });
            Children.Add(section);
        }

        var resetAll = _resetAll = new AppButton
        {
            Content = LocalizationText.Get("恢复全部默认"),
            Classes = { "secondary", "compact" },
            HorizontalAlignment = HorizontalAlignment.Right
        };
        resetAll.Click += (_, _) =>
        {
            CancelRecording();
            shortcuts.ResetAll();
            foreach (var row in _rows.Values) HideError(row);
        };
        Children.Add(resetAll);

        AttachedToVisualTree += (_, _) =>
        {
            if (this.FindAncestorOfType<Views.SettingsView>() == null && !Styles.OfType<Assets.SettingsButtonStyles>().Any())
                Styles.Add(new Assets.SettingsButtonStyles());
            if (!_subscribed) { shortcuts.Changed += RefreshRows; _subscribed = true; }
            _language = LocalizationService.Current;
            if (_language != null) _language.LanguageChanged += RefreshRows;
            _window = TopLevel.GetTopLevel(this) as Window;
            if (_window != null) _window.Deactivated += OnDeactivated;
            RefreshRows();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            CancelRecording();
            if (_subscribed) { shortcuts.Changed -= RefreshRows; _subscribed = false; }
            if (_window != null) _window.Deactivated -= OnDeactivated;
            _window = null;
            if (_language != null) _language.LanguageChanged -= RefreshRows;
            _language = null;
        };
        RefreshRows();
    }

    private void OnDeactivated(object? sender, EventArgs e) => CancelRecording();

    private void StartRecording(string id)
    {
        CancelRecording();
        _recordingId = id;
        HideError(_rows[id]);
        _recording = _shortcuts.BeginRecording((key, modifiers) =>
        {
            if (key == Key.Escape) { CancelRecording(); return; }
            if (ShortcutService.IsModifier(key)) return;
            var cleanModifiers = modifiers & (KeyModifiers.Meta | KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Shift);
            var candidate = new ShortcutBinding(key, cleanModifiers);
            if (!_shortcuts.TrySet(id, candidate, out var error, out var conflict))
            {
                ShowError(id, error, conflict?.IsEditable == true ? candidate : null);
                return;
            }
            ShowError(id, null);
            CancelRecording();
        });
        RefreshRows();
        _rows[id].KeyButton.Focus();
    }

    private void CancelRecording()
    {
        _recording?.Dispose(); _recording = null; _recordingId = null;
        RefreshRows();
    }

    private static void HideError(RowWidgets row)
    {
        row.ErrorRow.IsVisible = false;
        row.ReplaceButton.IsVisible = false;
        row.PendingConflictBinding = null;
    }

    private void ShowError(string id, string? error, ShortcutBinding? conflictCandidate = null)
    {
        var row = _rows[id];
        if (error == null)
        {
            HideError(row);
            return;
        }
        row.ErrorText.Text = error;
        row.PendingConflictBinding = conflictCandidate;
        row.ReplaceButton.Content = LocalizationText.Get("解除对方并应用");
        row.ReplaceButton.IsVisible = conflictCandidate != null;
        row.ErrorRow.IsVisible = true;
    }

    private void RefreshRows()
    {
        if (!Dispatcher.UIThread.CheckAccess()) { Dispatcher.UIThread.Post(RefreshRows); return; }
        _updating = true;
        _hints.IsChecked = _shortcuts.HintsEnabled;
        _updating = false;
        var isMac = OperatingSystem.IsMacOS();
        _hintLabel.Text = LocalizationText.Get(isMac ? "长按 Cmd 显示快捷键提示" : "长按 Ctrl 显示快捷键提示");
        AutomationProperties.SetName(_hints, _hintLabel.Text);
        ToolTip.SetTip(_hintRow, LocalizationText.Get(isMac
            ? "单独按住 Cmd 700 毫秒显示全部快捷键；松开或执行操作后消失。"
            : "单独按住 Ctrl 700 毫秒显示全部快捷键；松开或执行操作后消失。"));
        _resetAll.Content = LocalizationText.Get("恢复全部默认");
        foreach (var (title, group) in _groups) title.Text = LocalizationText.Get(group);
        foreach (var definition in _shortcuts.Definitions)
        {
            var row = _rows[definition.Id];
            row.Name.Text = definition.DisplayName;
            ToolTip.SetTip(row.Name, definition.Context == null ? definition.DisplayName : definition.DisplayContext);
            AutomationProperties.SetName(row.KeyButton, LocalizationText.Get(definition.IsEditable ? "{0}主键" : "{0}快捷键", definition.DisplayName));
            if (row.ClearButton is { } clear)
            {
                AutomationProperties.SetName(clear, LocalizationText.Get("清除{0}快捷键", definition.DisplayName));
                ToolTip.SetTip(clear, LocalizationText.Get("清除"));
            }
            if (row.ResetButton is { } reset)
            {
                AutomationProperties.SetName(reset, LocalizationText.Get("恢复{0}默认快捷键", definition.DisplayName));
                ToolTip.SetTip(reset, LocalizationText.Get("恢复默认"));
            }
            var bindings = _shortcuts.GetBindings(definition.Id);
            var binding = bindings.FirstOrDefault();
            var unbound = bindings.Count == 0;
            row.KeyButton.Content = _recordingId == definition.Id
                ? LocalizationText.Get("按键…")
                : definition.IsEditable
                    ? unbound ? LocalizationText.Get("未设置") : binding!.KeyDisplay
                    : string.Join(" / ", bindings.Select(b => b.Display));
            row.KeyButton.Classes.Set("recording", _recordingId == definition.Id);
            row.KeyButton.Classes.Set("unbound", unbound);
            ToolTip.SetTip(row.KeyButton, definition.IsEditable
                ? unbound
                    ? LocalizationText.Get("未设置 · 点击录制组合键，Esc 取消")
                    : string.Join(" / ", bindings.Select(b => b.Display)) + LocalizationText.Get(" · 点击录制组合键，Esc 取消")
                : definition.DisplayContext);
            if (row.ClearButton != null) row.ClearButton.IsEnabled = !unbound;
            row.ReplaceButton.Content = LocalizationText.Get("解除对方并应用");
            foreach (var (modifier, modifierButton) in row.Modifiers)
            {
                var modifierName = modifier switch
                {
                    KeyModifiers.Meta => "Cmd",
                    KeyModifiers.Control => isMac ? "Control" : "Ctrl",
                    KeyModifiers.Alt => isMac ? "Option" : "Alt",
                    _ => "Shift"
                };
                AutomationProperties.SetName(modifierButton, $"{definition.DisplayName} {modifierName}");
                var active = binding != null && binding.Modifiers.HasFlag(modifier);
                modifierButton.Classes.Set("active", active);
                modifierButton.IsEnabled = binding != null;
                ToolTip.SetTip(modifierButton, $"{AutomationProperties.GetName(modifierButton)} · {(active ? LocalizationText.Get("已启用，点击移除") : LocalizationText.Get("未启用，点击添加"))}");
            }
        }
    }
}
