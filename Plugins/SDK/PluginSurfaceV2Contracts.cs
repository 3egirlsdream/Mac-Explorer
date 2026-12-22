using System.Text.Json;

namespace MacExplorer.PluginSdk;

/// <summary>
/// Declarative A2UI v2 binding connecting any node property or style field to the DataModel.
/// Supports scoped template variables ($item, $index, $count, $parent), string templates,
/// safe declarative expressions (non-JS AST), comparisons, logical combinators, and enum maps.
/// </summary>
public sealed record PluginUiV2Binding
{
    /// <summary>Flat, dot, or indexed path (e.g. "opacity", "items[0].title", "$item.name", "$index").</summary>
    public string? Path { get; init; }
    /// <summary>Optional single-value format string (e.g. "{0:0}%").</summary>
    public string? Format { get; init; }
    /// <summary>Optional multi-placeholder template (e.g. "{width} × {height} px").</summary>
    public string? Template { get; init; }
    /// <summary>Optional safe declarative expression (non-JS AST: arithmetic, ternary, comparisons, whitelisted functions).</summary>
    public string? Expr { get; init; }
    /// <summary>Optional equality check against a literal JSON value.</summary>
    public JsonElement? EqualsValue { get; init; }
    /// <summary>Optional inequality check against a literal JSON value.</summary>
    public JsonElement? NotEqualsValue { get; init; }
    public double? Gt { get; init; }
    public double? Gte { get; init; }
    public double? Lt { get; init; }
    public double? Lte { get; init; }
    /// <summary>When true, evaluates whether the resolved value is non-empty (non-null, non-empty string/array/object).</summary>
    public bool NotEmpty { get; init; }
    /// <summary>When true, negates the boolean result.</summary>
    public bool Negate { get; init; }
    /// <summary>Logical AND over child bindings.</summary>
    public PluginUiV2Binding[]? All { get; init; }
    /// <summary>Logical OR over child bindings.</summary>
    public PluginUiV2Binding[]? Any { get; init; }
    /// <summary>Enum value mapping table (resolved string key -> literal JsonElement; falls back to Fallback).</summary>
    public Dictionary<string, JsonElement>? Map { get; init; }
    /// <summary>Fallback value if the binding resolves to null/undefined or misses Map.</summary>
    public JsonElement? Fallback { get; init; }
}

/// <summary>
/// Declarative style &amp; layout token overrides for an A2UI v2 node.
/// Omitted fields inherit the host's native macOS compact styles and dynamic light/dark theme tokens.
/// </summary>
public sealed record PluginUiStyle
{
    public double? Width { get; init; }
    public double? Height { get; init; }
    public double? MinWidth { get; init; }
    public double? MinHeight { get; init; }
    public double? MaxWidth { get; init; }
    public double? MaxHeight { get; init; }
    /// <summary>Number or comma-separated string ("8", "12,8", "16,12,16,8").</summary>
    public string? Padding { get; init; }
    public string? Margin { get; init; }
    public double? Gap { get; init; }
    public double? ColumnGap { get; init; }
    public double? RowGap { get; init; }
    public double? CornerRadius { get; init; }
    /// <summary>Theme resource brush key (e.g. "SurfaceMutedBrush") or hex color ("#RRGGBB" / "#AARRGGBB").</summary>
    public string? Background { get; init; }
    public string? BorderColor { get; init; }
    public double? BorderWidth { get; init; }
    /// <summary>"none", "sm", "card", "surface".</summary>
    public string? Shadow { get; init; }
    public double? Opacity { get; init; }
    /// <summary>"default", "hand", "cross", "text", "ew", "ns".</summary>
    public string? Cursor { get; init; }
    public double? FontSize { get; init; }
    /// <summary>"regular", "medium", "semibold", "bold".</summary>
    public string? FontWeight { get; init; }
    public string? FontFamily { get; init; }
    /// <summary>"left", "center", "right".</summary>
    public string? TextAlign { get; init; }
    /// <summary>Theme brush key or hex color.</summary>
    public string? Color { get; init; }
    public double? FlexGrow { get; init; }
    public double? FlexShrink { get; init; }
    public string? FlexBasis { get; init; }
    /// <summary>"start", "center", "end", "stretch".</summary>
    public string? AlignSelf { get; init; }
    public string? HorizontalAlignment { get; init; }
    public string? VerticalAlignment { get; init; }
    public int? GridCol { get; init; }
    public int? GridRow { get; init; }
    public int? GridColSpan { get; init; }
    public int? GridRowSpan { get; init; }
    /// <summary>"left", "top", "right", "bottom".</summary>
    public string? Dock { get; init; }
    public int? ZIndex { get; init; }
    public bool? ClipToBounds { get; init; }
}

/// <summary>
/// Zero-IPC declarative mutation executed directly against the host DataModel.
/// </summary>
public sealed record PluginLocalAction
{
    /// <summary>"set", "toggle", "clear", "append", "remove", "increment", "reset".</summary>
    public string Op { get; init; } = "set";
    /// <summary>Target key or dot path in DataModel (or scoped key inside repeat).</summary>
    public string Key { get; init; } = "";
    /// <summary>Constant value for set/append/remove/increment.</summary>
    public JsonElement? Value { get; init; }
    /// <summary>Source path or event variable ($value, $itemId, $index, etc.).</summary>
    public string? ValueFrom { get; init; }
}

/// <summary>
/// Keyboard shortcut attached to an A2UI v2 surface.
/// </summary>
public sealed record PluginSurfaceShortcut
{
    /// <summary>Avalonia key name (e.g. "S", "R", "Enter", "Escape", "Space").</summary>
    public string Key { get; init; } = "";
    /// <summary>Optional modifier names ("Meta", "Control", "Alt", "Shift").</summary>
    public string[]? Modifiers { get; init; }
    public string? ActionId { get; init; }
    public PluginLocalAction[]? LocalActions { get; init; }
}

/// <summary>
/// Composable A2UI v2 native UI node.
/// </summary>
public sealed record PluginUiV2Node
{
    public string Id { get; init; } = "";
    public string Type { get; init; } = "column";
    public Dictionary<string, JsonElement>? Props { get; init; }
    public PluginUiStyle? Style { get; init; }
    public Dictionary<string, PluginUiV2Binding>? Bindings { get; init; }
    public PluginUiV2Binding? Visible { get; init; }
    public PluginUiV2Binding? Enabled { get; init; }
    public PluginUiV2Node[]? Children { get; init; }
    /// <summary>Single child template used by repeat, virtualized list, or table cells.</summary>
    public PluginUiV2Node? Template { get; init; }
    public PluginUiAction[]? ContextMenu { get; init; }
    /// <summary>Remote plugin event map: event name -> actionId.</summary>
    public Dictionary<string, string>? On { get; init; }
    /// <summary>Zero-IPC local action map: event name -> declarative DataModel mutations.</summary>
    public Dictionary<string, PluginLocalAction[]>? LocalOn { get; init; }
}

/// <summary>
/// API v4 / A2UI v2 declarative surface schema supporting flexible window framing,
/// reusable catalog primitives, scoped data templates, safe expressions, and node patches.
/// </summary>
public sealed record PluginSurfaceV2Schema
{
    public int A2UiVersion { get; init; } = PluginProtocol.A2UiVersion;
    public string SurfaceId { get; init; } = "main";
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public string? Icon { get; init; }
    /// <summary>"dialog" (default) or "tab".</summary>
    public string Presentation { get; init; } = "dialog";
    public int Width { get; init; } = 980;
    public int Height { get; init; } = 680;
    public int? MinWidth { get; init; }
    public int? MinHeight { get; init; }
    public int? MaxWidth { get; init; }
    public int? MaxHeight { get; init; }
    /// <summary>"none" (default), "height", or "widthAndHeight".</summary>
    public string SizeToContent { get; init; } = "none";
    public bool Resizable { get; init; } = true;
    public bool HideHeader { get; init; }
    public bool? ShowTitleBarDivider { get; init; }
    /// <summary>Optional dialog content padding ("0", "16,12,16,16"). Null chooses smart default by root type.</summary>
    public string? ContentPadding { get; init; }
    public int RefreshIntervalSeconds { get; init; }
    public PluginUiAction[] HeaderActions { get; init; } = [];
    public string? StatusText { get; init; }
    public string? FooterLeftKey { get; init; }
    public string? FooterRightKey { get; init; }
    public string? FooterToneKey { get; init; }
    public Dictionary<string, JsonElement>? DataModel { get; init; }
    public string[]? SendDataKeys { get; init; }
    public PluginSurfaceShortcut[]? Shortcuts { get; init; }
    public PluginUiV2Node? Root { get; init; }
}

/// <summary>
/// Incremental node-level patch applied without rebuilding unrelated sibling controls.
/// </summary>
public sealed record PluginNodePatch
{
    /// <summary>"replace", "update", "remove", "appendChild", "insertChild", "clearChildren".</summary>
    public string Op { get; init; } = "update";
    public string TargetId { get; init; } = "";
    public int? Index { get; init; }
    public PluginUiV2Node? Node { get; init; }
}

/// <summary>
/// Event dispatched from an A2UI v2 surface to the plugin ("surface_event" action).
/// </summary>
public sealed record PluginSurfaceV2EventRequest
{
    public int SurfaceVersion { get; init; } = PluginProtocol.A2UiVersion;
    public PluginInvocation Invocation { get; init; } = new("", "", [], "");
    public string SurfaceId { get; init; } = "main";
    public string ActionId { get; init; } = "";
    public string? NodeId { get; init; }
    public string? EventType { get; init; }
    public Dictionary<string, JsonElement>? Payload { get; init; }
    public Dictionary<string, JsonElement>? DataModel { get; init; }
    public Dictionary<string, JsonElement>? FormValues { get; init; }
}

/// <summary>
/// Incremental update returned by an API v4 / A2UI v2 plugin on "surface_event".
/// </summary>
public sealed record PluginSurfaceV2Update
{
    public int A2UiVersion { get; init; } = PluginProtocol.A2UiVersion;
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public string? StatusText { get; init; }
    public PluginUiAction[]? HeaderActions { get; init; }
    public PluginUiV2Node? ReplaceRoot { get; init; }
    public PluginNodePatch[]? PatchNodes { get; init; }
    public Dictionary<string, JsonElement>? PatchData { get; init; }
    public string[]? RemoveDataKeys { get; init; }
    public Dictionary<string, string>? ValidationErrors { get; init; }
    public string? FocusNodeId { get; init; }
    public PluginFormSchema? FormModal { get; init; }
    public string? FormModalSubmitActionId { get; init; }
    public PluginConfirmModal? ConfirmModal { get; init; }
    public PluginSurfaceSchema? ChildSurface { get; init; }
    public PluginSurfaceV2Schema? ChildSurfaceV2 { get; init; }
    public PluginHostAction[]? HostActions { get; init; }
    public bool Completed { get; init; }
    public PluginResult? Result { get; init; }
}

/// <summary>
/// Host capability summary returned by `host.capabilities` so plugins can feature-detect A2UI v2 support.
/// </summary>
public sealed record PluginUiV2Capabilities(
    int ApiVersion,
    int A2UiVersion,
    string[] Components,
    string[] BindingOps,
    string[] LocalActionOps,
    string[] PatchOps,
    string[] CanvasFeatures,
    string[]? Features = null)
{
    public static PluginUiV2Capabilities Current { get; } = new(
        ApiVersion: PluginProtocol.ApiVersion,
        A2UiVersion: PluginProtocol.A2UiVersion,
        Components:
        [
            "flex", "row", "column", "wrap", "grid", "responsive_grid", "dock",
            "split_pane", "overlay", "box", "card", "pane", "pane_header", "pane_footer",
            "tabs", "expander", "scroll", "divider", "spacer", "empty_state", "drop_zone",
            "repeat", "list", "table",
            "text", "icon", "badge", "chip", "banner", "progress",
            "button", "segmented", "slider", "toggle", "checkbox", "text_input",
            "number_input", "select", "color_picker", "file_picker",
            "image", "canvas", "zoom_viewport", "compare_slider", "diff_viewer",
            "markdown", "code_block"
        ],
        BindingOps:
        [
            "path", "format", "template", "expr", "equalsValue", "notEqualsValue",
            "gt", "gte", "lt", "lte", "notEmpty", "negate", "all", "any", "map", "fallback"
        ],
        LocalActionOps: ["set", "toggle", "clear", "append", "remove", "increment", "reset"],
        PatchOps: ["replace", "update", "remove", "appendChild", "insertChild", "clearChildren"],
        CanvasFeatures: ["rect", "gradient", "image", "svg", "text", "line", "qr", "rotation", "anchor", "blendMode", "tile", "livePointer", "srcRect", "flipX", "flipY", "tone", "blurMask"],
        Features: ["preview-v1", "stateless-render"]);
}
