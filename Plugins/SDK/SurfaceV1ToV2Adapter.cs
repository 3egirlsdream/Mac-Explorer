using System.Text.Json;

namespace MacExplorer.PluginSdk;

/// <summary>
/// Lossless converter translating API v3 A2UI schemas and updates into the unified A2UI v2 engine model.
/// </summary>
public static class SurfaceV1ToV2Adapter
{
    public static PluginSurfaceV2Schema ConvertSchema(PluginSurfaceSchema v1)
    {
        bool edgeToEdge = v1.Root?.Type is "pane" or "split_pane";
        return new PluginSurfaceV2Schema
        {
            A2UiVersion = 1,
            SurfaceId = string.IsNullOrWhiteSpace(v1.SurfaceId) ? "main" : v1.SurfaceId,
            Title = v1.Title,
            Subtitle = v1.Subtitle,
            Icon = v1.Icon,
            Presentation = v1.Presentation,
            Width = v1.Width,
            Height = v1.Height,
            MinWidth = 480,
            MinHeight = 360,
            MaxWidth = 1400,
            MaxHeight = 920,
            SizeToContent = "none",
            Resizable = v1.Resizable,
            HideHeader = v1.HideHeader,
            ShowTitleBarDivider = edgeToEdge,
            ContentPadding = edgeToEdge ? "0" : "14,6,14,14",
            RefreshIntervalSeconds = v1.RefreshIntervalSeconds,
            HeaderActions = v1.HeaderActions ?? [],
            StatusText = v1.StatusText,
            FooterLeftKey = v1.FooterLeftKey,
            FooterRightKey = v1.FooterRightKey,
            FooterToneKey = v1.FooterToneKey,
            DataModel = v1.DataModel,
            SendDataKeys = v1.SendDataKeys,
            Root = v1.Root != null ? ConvertNode(v1.Root) : null
        };
    }

    public static PluginUiV2Node ConvertNode(PluginUiNode node)
    {
        Dictionary<string, PluginUiV2Binding>? bindings = null;
        if (node.Bindings is { Count: > 0 })
        {
            bindings = new Dictionary<string, PluginUiV2Binding>(node.Bindings.Count, StringComparer.Ordinal);
            foreach (var (k, v) in node.Bindings)
                bindings[k] = ConvertBinding(v);
        }

        PluginUiV2Node[]? children = null;
        if (node.Children is { Length: > 0 })
        {
            children = new PluginUiV2Node[node.Children.Length];
            for (int i = 0; i < node.Children.Length; i++)
                children[i] = ConvertNode(node.Children[i]);
        }

        Dictionary<string, JsonElement>? props = null;
        if (node.Props is { Count: > 0 })
        {
            props = new Dictionary<string, JsonElement>(node.Props, StringComparer.Ordinal);
        }

        return new PluginUiV2Node
        {
            Id = node.Id,
            Type = node.Type,
            Props = props,
            Bindings = bindings,
            Visible = node.Visible != null ? ConvertBinding(node.Visible) : null,
            Enabled = node.Enabled != null ? ConvertBinding(node.Enabled) : null,
            Children = children,
            ContextMenu = node.ContextMenu,
            On = node.On
        };
    }

    public static PluginUiV2Binding ConvertBinding(PluginUiBinding binding)
    {
        PluginUiV2Binding[]? all = null;
        if (binding.All is { Length: > 0 })
        {
            all = new PluginUiV2Binding[binding.All.Length];
            for (int i = 0; i < binding.All.Length; i++)
                all[i] = ConvertBinding(binding.All[i]);
        }

        return new PluginUiV2Binding
        {
            Path = binding.Path,
            Format = binding.Format,
            EqualsValue = binding.EqualsValue,
            Negate = binding.Negate,
            All = all,
            Fallback = binding.Fallback
        };
    }

    public static PluginSurfaceV2Update ConvertUpdate(PluginSurfaceUpdate update)
        => new()
        {
            A2UiVersion = 1,
            Title = update.Title,
            Subtitle = update.Subtitle,
            StatusText = update.StatusText,
            HeaderActions = update.HeaderActions,
            ReplaceRoot = update.ReplaceRoot != null ? ConvertNode(update.ReplaceRoot) : null,
            PatchData = update.PatchData,
            RemoveDataKeys = update.RemoveDataKeys,
            FormModal = update.FormModal,
            FormModalSubmitActionId = update.FormModalSubmitActionId,
            ConfirmModal = update.ConfirmModal,
            ChildSurface = update.ChildSurface,
            ChildSurfaceV2 = update.ChildSurface != null ? ConvertSchema(update.ChildSurface) : null,
            HostActions = update.HostActions,
            Completed = update.Completed,
            Result = update.Result
        };
}
