using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Host-rendered declarative form dialog using the compact macOS Settings style.
/// Replaces plugin-owned GUI windows with uniform, theme-aware native controls.
/// </summary>
public sealed class PluginFormDialog : DialogWindow
{
    public static async Task<bool> ShowPluginSettingsAsync(
        Window owner,
        PluginStorageService storage,
        string pluginId,
        PluginFormSchema schema)
    {
        var initial = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var fields = schema.Sections is { Length: > 0 }
            ? schema.Sections.SelectMany(s => s.Fields ?? [])
            : (schema.Fields ?? []);
        foreach (var field in fields)
        {
            if (string.IsNullOrEmpty(field.Id)) continue;
            var raw = field.Secret
                ? storage.GetSecret(pluginId, field.Id)
                : storage.GetKv(pluginId, "settings:" + field.Id);
            if (raw != null)
                initial[field.Id] = JsonSerializer.SerializeToElement(raw, PluginJsonContext.Default.String);
        }

        var dialog = new PluginFormDialog(schema with { InitialValues = initial, SubmitLabel = LocalizationText.Get("保存") });
        var result = await dialog.ShowDialog<Dictionary<string, JsonElement>?>(owner);
        if (result == null) return false;

        foreach (var field in fields)
        {
            if (string.IsNullOrEmpty(field.Id) || !result.TryGetValue(field.Id, out var val)) continue;
            var str = val.ValueKind == JsonValueKind.String ? val.GetString() ?? "" : val.ToString();
            if (field.Secret) storage.SetSecret(pluginId, field.Id, str);
            else storage.SetKv(pluginId, "settings:" + field.Id, str);
        }
        return true;
    }

    private readonly PluginFormSchema _schema;
    private readonly Dictionary<string, Func<JsonElement?>> _getters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginFormField> _fieldMeta = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<(string Id, NumericUpDown Input, double Initial)>> _aspectGroups = new(StringComparer.Ordinal);
    private readonly TextBlock _errorText;
    private bool _syncingAspect;

    public PluginFormDialog(PluginFormSchema schema)
    {
        _schema = schema;
        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = string.IsNullOrWhiteSpace(schema.Title) ? LocalizationText.Get("插件配置") : schema.Title;
        TitleBarContent = new TextBlock { Text = Title, Classes = { "dialog-window-title", "centered" } };
        ToolTip.SetTip(TitleBarContent, Title);
        Width = 460;
        MinWidth = 380;
        MaxHeight = 680;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        var sectionsHost = new StackPanel { Spacing = 10, Margin = new Thickness(8, 6, 8, 6) };

        if (!string.IsNullOrWhiteSpace(schema.Subtitle))
        {
            sectionsHost.Children.Add(new TextBlock
            {
                Text = schema.Subtitle,
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 0, 2, 2)
            });
        }

        var sections = schema.Sections is { Length: > 0 }
            ? schema.Sections
            : [new PluginFormSection { Fields = schema.Fields ?? [] }];

        foreach (var section in sections)
        {
            if (section.Fields is not { Length: > 0 }) continue;
            var groupPanel = new StackPanel { Spacing = 4 };
            if (!string.IsNullOrWhiteSpace(section.Title))
            {
                groupPanel.Children.Add(new TextBlock
                {
                    Text = section.Title,
                    Classes = { "settings-section-title" },
                    Margin = new Thickness(4, 2, 0, 2)
                });
            }

            var cardRows = new StackPanel();
            for (int i = 0; i < section.Fields.Length; i++)
            {
                var field = section.Fields[i];
                var row = BuildFieldRow(field, schema.InitialValues);
                var isMultiline = string.Equals(field.Type, "multiline", StringComparison.OrdinalIgnoreCase);
                var rowBorder = new Border
                {
                    Classes = { isMultiline ? "settings-row" : "settings-compact-row" },
                    Child = row
                };
                if (i < section.Fields.Length - 1)
                    rowBorder.Classes.Add("settings-divider-row");
                cardRows.Children.Add(rowBorder);
            }

            groupPanel.Children.Add(new Border
            {
                Classes = { "settings-group" },
                ClipToBounds = false,
                Child = cardRows
            });

            if (!string.IsNullOrWhiteSpace(section.Description))
            {
                groupPanel.Children.Add(new TextBlock
                {
                    Text = section.Description,
                    Classes = { "settings-description" },
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 2, 4, 0)
                });
            }

            sectionsHost.Children.Add(groupPanel);
        }

        _errorText = new TextBlock
        {
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(4, 4, 4, 0)
        };
        _errorText.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("DangerBrush"));

        var cancelBtn = new AppButton
        {
            Content = string.IsNullOrWhiteSpace(schema.CancelLabel) ? LocalizationText.Get("取消") : schema.CancelLabel,
            Classes = { "secondary", "compact" },
            IsCancel = true
        };
        cancelBtn.Click += (_, _) => Close(null);

        var submitBtn = new AppButton
        {
            Content = string.IsNullOrWhiteSpace(schema.SubmitLabel) ? LocalizationText.Get("确定") : schema.SubmitLabel,
            Classes = { "primary", "compact" },
            IsDefault = true
        };
        submitBtn.Click += (_, _) => Submit();

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { cancelBtn, submitBtn }
        };

        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto,Auto"),
            Margin = new Thickness(16, 12, 16, 16)
        };

        var scroller = new ScrollViewer
        {
            Margin = new Thickness(-8, -6, -8, -6),
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            MaxHeight = 532,
            Content = sectionsHost
        };
        Grid.SetRow(scroller, 0);
        Grid.SetRow(_errorText, 1);
        Grid.SetRow(footer, 2);
        root.Children.Add(scroller);
        root.Children.Add(_errorText);
        root.Children.Add(footer);

        Content = root;
    }

    private Control BuildFieldRow(PluginFormField field, Dictionary<string, JsonElement>? initialValues)
    {
        var type = (field.Type ?? "text").ToLowerInvariant();
        if (!string.IsNullOrEmpty(field.Id))
            _fieldMeta[field.Id] = field;

        JsonElement? initial = null;
        if (initialValues != null && initialValues.TryGetValue(field.Id, out var iv))
            initial = iv;
        else if (field.Default != null)
            initial = field.Default;

        if (type == "note")
        {
            return new TextBlock
            {
                Text = string.IsNullOrEmpty(field.Description) ? field.Label : field.Description,
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap
            };
        }

        if (type == "multiline")
        {
            var stack = new StackPanel { Spacing = 6 };
            stack.Children.Add(BuildLabelStack(field));
            var box = new TextBox
            {
                Classes = { "multiline", "settings-inline-input" },
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                MinHeight = 76,
                MaxHeight = 180,
                IsReadOnly = field.ReadOnly,
                PlaceholderText = field.Placeholder,
                Text = ExtractString(initial)
            };
            _getters[field.Id] = () => JsonSerializer.SerializeToElement(box.Text ?? "", PluginJsonContext.Default.String);
            stack.Children.Add(box);
            return stack;
        }

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        var label = BuildLabelStack(field);
        label.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(label, 0);
        grid.Children.Add(label);

        Control editor;
        switch (type)
        {
            case "password":
            case "text":
            {
                var box = new TextBox
                {
                    Classes = { "settings-inline-input" },
                    Width = 210,
                    Height = 30,
                    VerticalContentAlignment = VerticalAlignment.Center,
                    IsReadOnly = field.ReadOnly,
                    PlaceholderText = field.Placeholder,
                    PasswordChar = type == "password" || field.Secret ? '•' : '\0',
                    Text = ExtractString(initial)
                };
                _getters[field.Id] = () => JsonSerializer.SerializeToElement(box.Text ?? "", PluginJsonContext.Default.String);
                editor = box;
                break;
            }
            case "number":
            {
                double initVal = ExtractDouble(initial) ?? field.Min ?? 0;
                var num = new NumericUpDown
                {
                    Width = 128,
                    Height = 30,
                    Minimum = (decimal)(field.Min ?? -1_000_000),
                    Maximum = (decimal)(field.Max ?? 1_000_000),
                    Increment = (decimal)(field.Step ?? 1),
                    Value = (decimal)initVal,
                    IsEnabled = !field.ReadOnly,
                    FormatString = (field.Step ?? 1) < 1 ? "0.##" : "0",
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                if (!string.IsNullOrWhiteSpace(field.AspectRatioGroup) && initVal > 0)
                {
                    if (!_aspectGroups.TryGetValue(field.AspectRatioGroup, out var list))
                        _aspectGroups[field.AspectRatioGroup] = list = [];
                    list.Add((field.Id, num, initVal));
                    var groupName = field.AspectRatioGroup;
                    var myInit = initVal;
                    num.ValueChanged += (_, args) => SyncAspectGroup(groupName, field.Id, (double)(args.NewValue ?? 0), myInit);
                }
                _getters[field.Id] = () =>
                {
                    var d = (double)(num.Value ?? 0);
                    return (field.Step ?? 1) >= 1
                        ? JsonSerializer.SerializeToElement((int)Math.Round(d), PluginJsonContext.Default.Int32)
                        : JsonSerializer.SerializeToElement(d, PluginJsonContext.Default.Double);
                };
                if (!string.IsNullOrWhiteSpace(field.Suffix))
                {
                    editor = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 6,
                        VerticalAlignment = VerticalAlignment.Center,
                        Children =
                        {
                            num,
                            new TextBlock { Text = field.Suffix, Classes = { "settings-description" }, VerticalAlignment = VerticalAlignment.Center }
                        }
                    };
                }
                else editor = num;
                break;
            }
            case "toggle":
            {
                var sw = new ToggleSwitch
                {
                    Classes = { "compact" },
                    IsChecked = ExtractBool(initial),
                    IsEnabled = !field.ReadOnly,
                    VerticalAlignment = VerticalAlignment.Center
                };
                _getters[field.Id] = () => JsonSerializer.SerializeToElement(sw.IsChecked == true, PluginJsonContext.Default.Boolean);
                editor = sw;
                break;
            }
            case "checkbox":
            {
                var cb = new CheckBox
                {
                    IsChecked = ExtractBool(initial),
                    IsEnabled = !field.ReadOnly,
                    VerticalAlignment = VerticalAlignment.Center
                };
                _getters[field.Id] = () => JsonSerializer.SerializeToElement(cb.IsChecked == true, PluginJsonContext.Default.Boolean);
                editor = cb;
                break;
            }
            case "select":
            {
                var options = field.Options ?? [];
                var combo = new AppComboBox
                {
                    Width = 180,
                    Height = 30,
                    IsEnabled = !field.ReadOnly
                };
                foreach (var opt in options)
                    combo.Items.Add(new ComboBoxItem { Content = opt.Label, Tag = opt.Value });
                var initStr = ExtractString(initial);
                int idx = Array.FindIndex(options, o => string.Equals(o.Value, initStr, StringComparison.Ordinal));
                combo.SelectedIndex = idx >= 0 ? idx : (options.Length > 0 ? 0 : -1);
                _getters[field.Id] = () =>
                {
                    var val = (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
                    return JsonSerializer.SerializeToElement(val, PluginJsonContext.Default.String);
                };
                editor = combo;
                break;
            }
            case "segmented":
            {
                var options = field.Options ?? [];
                string selected = ExtractString(initial);
                if (string.IsNullOrEmpty(selected) && options.Length > 0) selected = options[0].Value;
                var segGrid = new UniformGrid { Rows = 1 };
                var buttons = new List<(Button Btn, string Val)>();
                foreach (var opt in options)
                {
                    var btn = new Button
                    {
                        Content = opt.Label,
                        Classes = { "segment-btn" },
                        IsEnabled = !field.ReadOnly
                    };
                    if (string.Equals(opt.Value, selected, StringComparison.Ordinal))
                        btn.Classes.Add("active");
                    var optVal = opt.Value;
                    btn.Click += (_, _) =>
                    {
                        selected = optVal;
                        foreach (var (b, v) in buttons)
                        {
                            if (v == selected) { if (!b.Classes.Contains("active")) b.Classes.Add("active"); }
                            else b.Classes.Remove("active");
                        }
                    };
                    buttons.Add((btn, optVal));
                    segGrid.Children.Add(btn);
                }
                _getters[field.Id] = () => JsonSerializer.SerializeToElement(selected, PluginJsonContext.Default.String);
                editor = new Border { Classes = { "segmented-control" }, Child = segGrid };
                break;
            }
            default:
            {
                var box = new TextBox { Classes = { "settings-inline-input" }, Width = 200, Text = ExtractString(initial) };
                _getters[field.Id] = () => JsonSerializer.SerializeToElement(box.Text ?? "", PluginJsonContext.Default.String);
                editor = box;
                break;
            }
        }

        Grid.SetColumn(editor, 1);
        grid.Children.Add(editor);
        return grid;
    }

    private void SyncAspectGroup(string groupName, string changedId, double newValue, double changedInitial)
    {
        if (_syncingAspect || newValue <= 0 || changedInitial <= 0) return;
        if (!_aspectGroups.TryGetValue(groupName, out var list)) return;
        _syncingAspect = true;
        try
        {
            double ratio = newValue / changedInitial;
            foreach (var (id, input, initial) in list)
            {
                if (id == changedId) continue;
                var target = Math.Round(initial * ratio);
                input.Value = (decimal)Math.Clamp(target, (double)input.Minimum, (double)input.Maximum);
            }
        }
        finally { _syncingAspect = false; }
    }

    private static StackPanel BuildLabelStack(PluginFormField field)
    {
        var panel = new StackPanel { Spacing = 2 };
        var title = new TextBlock
        {
            Text = field.Required ? field.Label + " *" : field.Label,
            Classes = { "settings-label" },
            TextWrapping = TextWrapping.Wrap
        };
        panel.Children.Add(title);
        if (!string.IsNullOrWhiteSpace(field.Description))
        {
            panel.Children.Add(new TextBlock
            {
                Text = field.Description,
                Classes = { "settings-description" },
                TextWrapping = TextWrapping.Wrap
            });
        }
        return panel;
    }

    private void Submit()
    {
        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (id, getter) in _getters)
        {
            var val = getter();
            if (_fieldMeta.TryGetValue(id, out var meta) && meta.Required)
            {
                if (val == null || (val.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(val.Value.GetString())))
                {
                    _errorText.Text = LocalizationText.Get("请填写必填项：{0}", meta.Label);
                    _errorText.IsVisible = true;
                    return;
                }
            }
            if (val != null) values[id] = val.Value;
        }
        _errorText.IsVisible = false;
        Close(values);
    }

    private static string ExtractString(JsonElement? el) => el switch
    {
        { ValueKind: JsonValueKind.String } => el.Value.GetString() ?? "",
        { ValueKind: JsonValueKind.Number } => el.Value.ToString(),
        _ => ""
    };

    private static double? ExtractDouble(JsonElement? el) => el switch
    {
        { ValueKind: JsonValueKind.Number } when el.Value.TryGetDouble(out var d) => d,
        { ValueKind: JsonValueKind.String } when double.TryParse(el.Value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => null
    };

    private static bool ExtractBool(JsonElement? el) => el switch
    {
        { ValueKind: JsonValueKind.True } => true,
        { ValueKind: JsonValueKind.String } when bool.TryParse(el.Value.GetString(), out var b) => b,
        _ => false
    };
}
