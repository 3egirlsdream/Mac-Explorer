using System.Text.Json;
using AwAUI.UI;
using MacExplorer.PluginSdk;

namespace MacExplorer.AwAUI.Controls.PluginUi;

/// <summary>
/// Tracks disposable resources scoped to a single rendered node subtree so <c>patchNodes</c>
/// and <c>repeat</c> updates cleanly release subscriptions, timers, and image handles.
/// </summary>
public sealed class PluginRenderScope : IDisposable
{
    private readonly List<IDisposable> _disposables = [];
    private readonly HashSet<PluginRenderScope> _children = [];
    private PluginRenderScope? _parent;
    private readonly List<(Action Suspend, Action Resume)> _lifecycle = [];
    private bool _disposed;

    public void Add(IDisposable disposable)
    {
        if (_disposed)
        {
            disposable.Dispose();
            return;
        }
        _disposables.Add(disposable);
    }

    public PluginRenderScope CreateChild()
    {
        var child = new PluginRenderScope { _parent = this };
        if (_disposed) child.Dispose();
        else _children.Add(child);
        return child;
    }

    public void AddLifecycle(Action suspend, Action resume)
    {
        if (_disposed) return;
        _lifecycle.Add((suspend, resume));
    }

    public void SetActive(bool active)
    {
        if (_disposed) return;
        foreach (var (suspend, resume) in _lifecycle.ToArray())
        {
            if (active) resume();
            else suspend();
        }
        foreach (var child in _children.ToArray())
            child.SetActive(active);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _parent?._children.Remove(this);
        _parent = null;
        foreach (var child in _children.ToArray())
            child.Dispose();
        _children.Clear();
        foreach (var d in _disposables.ToArray())
            d.Dispose();
        _disposables.Clear();
        _lifecycle.Clear();
    }
}

/// <summary>
/// Registry mapping rendered node IDs to their live AwAUI nodes, parent containers,
/// model definitions, focus hooks, and disposable scopes for zero-flicker <c>patchNodes</c> operations.
/// </summary>
public sealed class PluginNodeRegistry
{
    public sealed class Entry
    {
        public required string Id { get; init; }
        public required Node Element { get; set; }
        public required PluginUiV2Node Node { get; set; }
        public required PluginRenderScope Scope { get; set; }
        public required MacExplorer.Controls.PluginUi.PluginBindingScope? BindingScope { get; init; }
        public Node? ParentContainer { get; set; }
        public Action? FocusAction { get; set; }
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public int Count => _entries.Count;

    public void Register(
        string id,
        Node element,
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        Node? parentContainer,
        Action? focusAction = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        _entries[id] = new Entry
        {
            Id = id,
            Element = element,
            Node = node,
            Scope = scope,
            BindingScope = bindingScope,
            ParentContainer = parentContainer,
            FocusAction = focusAction
        };
    }

    public bool TryGet(string id, out Entry? entry)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            entry = null;
            return false;
        }
        return _entries.TryGetValue(id, out entry);
    }

    public void UnregisterSubtree(PluginUiV2Node? node)
    {
        if (node == null) return;
        if (!string.IsNullOrWhiteSpace(node.Id))
            _entries.Remove(node.Id);
        if (node.Children != null)
        {
            foreach (var child in node.Children)
                UnregisterSubtree(child);
        }
    }

    public void Clear() => _entries.Clear();

    public static PluginUiV2Node MergeNodeUpdate(PluginUiV2Node existing, PluginUiV2Node patch)
    {
        Dictionary<string, JsonElement>? props = existing.Props != null
            ? new Dictionary<string, JsonElement>(existing.Props, StringComparer.Ordinal)
            : null;
        if (patch.Props != null)
        {
            props ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var (k, v) in patch.Props)
                props[k] = v.Clone();
        }

        Dictionary<string, PluginUiV2Binding>? bindings = existing.Bindings != null
            ? new Dictionary<string, PluginUiV2Binding>(existing.Bindings, StringComparer.Ordinal)
            : null;
        if (patch.Bindings != null)
        {
            bindings ??= new Dictionary<string, PluginUiV2Binding>(StringComparer.Ordinal);
            foreach (var (k, v) in patch.Bindings)
                bindings[k] = v;
        }

        Dictionary<string, string>? on = existing.On != null
            ? new Dictionary<string, string>(existing.On, StringComparer.Ordinal)
            : null;
        if (patch.On != null)
        {
            on ??= new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in patch.On)
                on[k] = v;
        }

        Dictionary<string, PluginLocalAction[]>? localOn = existing.LocalOn != null
            ? new Dictionary<string, PluginLocalAction[]>(existing.LocalOn, StringComparer.Ordinal)
            : null;
        if (patch.LocalOn != null)
        {
            localOn ??= new Dictionary<string, PluginLocalAction[]>(StringComparer.Ordinal);
            foreach (var (k, v) in patch.LocalOn)
                localOn[k] = v;
        }

        return existing with
        {
            Type = !string.IsNullOrWhiteSpace(patch.Type) && patch.Type != "column" ? patch.Type : existing.Type,
            Props = props,
            Style = MergeStyle(existing.Style, patch.Style),
            Bindings = bindings,
            Visible = patch.Visible ?? existing.Visible,
            Enabled = patch.Enabled ?? existing.Enabled,
            ContextMenu = patch.ContextMenu ?? existing.ContextMenu,
            On = on,
            LocalOn = localOn,
            Template = patch.Template ?? existing.Template,
            Children = patch.Children ?? existing.Children
        };
    }

    private static PluginUiStyle? MergeStyle(PluginUiStyle? a, PluginUiStyle? b)
    {
        if (a == null) return b;
        if (b == null) return a;
        return new PluginUiStyle
        {
            Width = b.Width ?? a.Width,
            Height = b.Height ?? a.Height,
            MinWidth = b.MinWidth ?? a.MinWidth,
            MinHeight = b.MinHeight ?? a.MinHeight,
            MaxWidth = b.MaxWidth ?? a.MaxWidth,
            MaxHeight = b.MaxHeight ?? a.MaxHeight,
            Padding = b.Padding ?? a.Padding,
            Margin = b.Margin ?? a.Margin,
            Gap = b.Gap ?? a.Gap,
            ColumnGap = b.ColumnGap ?? a.ColumnGap,
            RowGap = b.RowGap ?? a.RowGap,
            CornerRadius = b.CornerRadius ?? a.CornerRadius,
            Background = b.Background ?? a.Background,
            BorderColor = b.BorderColor ?? a.BorderColor,
            BorderWidth = b.BorderWidth ?? a.BorderWidth,
            Shadow = b.Shadow ?? a.Shadow,
            Opacity = b.Opacity ?? a.Opacity,
            Cursor = b.Cursor ?? a.Cursor,
            FontSize = b.FontSize ?? a.FontSize,
            FontWeight = b.FontWeight ?? a.FontWeight,
            FontFamily = b.FontFamily ?? a.FontFamily,
            TextAlign = b.TextAlign ?? a.TextAlign,
            Color = b.Color ?? a.Color,
            FlexGrow = b.FlexGrow ?? a.FlexGrow,
            FlexShrink = b.FlexShrink ?? a.FlexShrink,
            FlexBasis = b.FlexBasis ?? a.FlexBasis,
            AlignSelf = b.AlignSelf ?? a.AlignSelf,
            HorizontalAlignment = b.HorizontalAlignment ?? a.HorizontalAlignment,
            VerticalAlignment = b.VerticalAlignment ?? a.VerticalAlignment,
            GridCol = b.GridCol ?? a.GridCol,
            GridRow = b.GridRow ?? a.GridRow,
            GridColSpan = b.GridColSpan ?? a.GridColSpan,
            GridRowSpan = b.GridRowSpan ?? a.GridRowSpan,
            Dock = b.Dock ?? a.Dock,
            ZIndex = b.ZIndex ?? a.ZIndex,
            ClipToBounds = b.ClipToBounds ?? a.ClipToBounds
        };
    }
}
