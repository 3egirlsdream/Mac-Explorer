using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MacExplorer.Controls;
using MacExplorer.Controls.PluginUi;
using MacExplorer.PluginSdk;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;

namespace MacExplorer.Views.Dialogs;

/// <summary>
/// Thin DialogWindow wrapper rendering legacy <see cref="PluginFormSchema"/> through the unified A2UI v2 engine.
/// Preserves all existing signatures and behaviors (ShowPluginSettingsAsync, validation, aspectRatioGroup, password masking).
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

    private readonly PluginSurfaceView _surfaceView;
    private readonly IReadOnlyList<PluginFormField> _fields;

    public PluginFormDialog(PluginFormSchema schema)
    {
        var surface = PluginFormSurfaceAdapter.BuildSurface(schema, out _fields);

        Resources["TitleBarBackgroundBrush"] = Brushes.Transparent;
        Title = surface.Title;
        TitleBarContent = new TextBlock { Text = Title, Classes = { "dialog-window-title", "centered" } };
        ToolTip.SetTip(TitleBarContent, Title);
        Width = surface.Width;
        MinWidth = surface.MinWidth ?? 380;
        MaxWidth = surface.MaxWidth ?? 560;
        MaxHeight = surface.MaxHeight ?? 680;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowTitleBarDivider = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        Styles.Add(new DialogSettingsStyles());

        _surfaceView = PluginSurfaceView.CreateLocal(surface, HandleFormEventAsync);
        Content = new Border
        {
            Padding = new Thickness(16, 12, 16, 16),
            Child = _surfaceView
        };

        KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(null);
            }
            else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                if (FocusManager?.GetFocusedElement() is TextBox { AcceptsReturn: true })
                    return;
                e.Handled = true;
                await HandleFormEventAsync(PluginFormSurfaceAdapter.SubmitActionId, "__form_btn_submit", "key", null);
            }
        };

        Closed += (_, _) => _surfaceView.Dispose();
    }

    private Task HandleFormEventAsync(string actionId, string? nodeId, string eventType, Dictionary<string, JsonElement>? payload)
    {
        if (actionId == PluginFormSurfaceAdapter.CancelActionId)
        {
            Close(null);
            return Task.CompletedTask;
        }
        if (actionId == PluginFormSurfaceAdapter.SubmitActionId)
        {
            if (PluginFormSurfaceAdapter.TryCollectAndValidate(_fields, _surfaceView.GetDataModelSnapshot(), out var values, out var error))
            {
                _surfaceView.DataModel.TrySetString(PluginFormSurfaceAdapter.ErrorKey, "");
                Close(values);
            }
            else
            {
                _surfaceView.DataModel.TrySetString(PluginFormSurfaceAdapter.ErrorKey, error ?? "");
            }
        }
        return Task.CompletedTask;
    }
}
