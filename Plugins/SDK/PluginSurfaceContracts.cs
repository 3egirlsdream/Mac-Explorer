using System.Text.Json;

namespace MacExplorer.PluginSdk;

/// <summary>
/// Declarative A2UI-style binding connecting a UI node property to the surface DataModel.
/// Evaluated natively on the host UI thread for zero-latency updates (e.g. 120fps slider/curtain drag).
/// </summary>
public sealed record PluginUiBinding
{
    /// <summary>Dot-delimited or flat key in Surface.DataModel (e.g. "opacity" or "selectedRepo.name").</summary>
    public string Path { get; init; } = "";
    /// <summary>Optional string format applied to the bound value (e.g. "{0:0}%").</summary>
    public string? Format { get; init; }
    /// <summary>If set, evaluates to true when the bound value equals this literal.</summary>
    public JsonElement? EqualsValue { get; init; }
    /// <summary>If true, negates the boolean result.</summary>
    public bool Negate { get; init; }
    /// <summary>Optional composite AND conditions: all bindings must evaluate to true.</summary>
    public PluginUiBinding[]? All { get; init; }
    /// <summary>Fallback value if Path is missing or null.</summary>
    public JsonElement? Fallback { get; init; }
}

/// <summary>
/// Composable native UI node rendered by the host A2UI catalog renderer.
/// </summary>
public sealed record PluginUiNode
{
    public string Id { get; init; } = "";
    /// <summary>
    /// Catalog component type:
    /// Layout: row, column, grid, split_pane, overlay, card, scroll, divider, spacer, empty_state
    /// Visual: image, zoom_viewport, compare_slider, diff_viewer
    /// Display: text, badge, banner, list
    /// Input/Action: button, segmented, slider, toggle, text_input, select
    /// </summary>
    public string Type { get; init; } = "column";
    /// <summary>Static component properties (width, height, spacing, text, min, max, columns, items, etc.).</summary>
    public Dictionary<string, JsonElement>? Props { get; init; }
    /// <summary>Reactive property bindings resolved against the surface DataModel on the host UI thread.</summary>
    public Dictionary<string, PluginUiBinding>? Bindings { get; init; }
    /// <summary>Optional reactive visibility binding.</summary>
    public PluginUiBinding? Visible { get; init; }
    /// <summary>Optional reactive enabled binding.</summary>
    public PluginUiBinding? Enabled { get; init; }
    /// <summary>Child nodes for container components.</summary>
    public PluginUiNode[]? Children { get; init; }
    /// <summary>Optional right-click context menu actions attached to this node or list items.</summary>
    public PluginUiAction[]? ContextMenu { get; init; }
    /// <summary>Event map: event name (click, change, select, submit, load_more, context_action) -> actionId.</summary>
    public Dictionary<string, string>? On { get; init; }
}

/// <summary>
/// Full A2UI-style declarative surface rendered either in a DialogWindow or a MainWindow Tab.
/// </summary>
public sealed record PluginSurfaceSchema
{
    public string SurfaceId { get; init; } = "main";
    public string Title { get; init; } = "";
    public string? Subtitle { get; init; }
    public string? Icon { get; init; }
    /// <summary>"dialog" (default) or "tab" (opens as a MainWindow tab at __plugin:&lt;pluginId&gt;:&lt;surfaceId&gt;).</summary>
    public string Presentation { get; init; } = "dialog";
    public int Width { get; init; } = 980;
    public int Height { get; init; } = 680;
    public bool Resizable { get; init; } = true;
    /// <summary>When true in tab mode, hides the default top title bar so the workspace fills edge-to-edge (like Git Workspace).</summary>
    public bool HideHeader { get; init; }
    /// <summary>Optional periodic refresh interval in seconds (fires action "refresh" only while surface is visible).</summary>
    public int RefreshIntervalSeconds { get; init; }
    public PluginUiAction[] HeaderActions { get; init; } = [];
    public string? StatusText { get; init; }
    /// <summary>Optional DataModel key bound to the bottom-left workspace status bar text.</summary>
    public string? FooterLeftKey { get; init; }
    /// <summary>Optional DataModel key bound to the bottom-right workspace status bar text.</summary>
    public string? FooterRightKey { get; init; }
    /// <summary>Optional DataModel key bound to the bottom-right status dot tone ("success", "warning", "danger", "none").</summary>
    public string? FooterToneKey { get; init; }
    /// <summary>Initial reactive data model for host-side bindings.</summary>
    public Dictionary<string, JsonElement>? DataModel { get; init; }
    /// <summary>
    /// Top-level DataModel keys sent back on surface events. Configure this whenever the surface keeps
    /// lists or other large values. Omitting it sends every key, and a request over 1 MiB is rejected;
    /// the DataModel itself is limited to 1,024 entries, 2 MiB per value and 8 MiB total.
    /// </summary>
    public string[]? SendDataKeys { get; init; }
    /// <summary>Root composable UI node tree.</summary>
    public PluginUiNode? Root { get; init; }
}

/// <summary>
/// Host-side confirmation prompt requested by a plugin surface update.
/// </summary>
public sealed record PluginConfirmModal
{
    public string Title { get; init; } = "";
    public string Message { get; init; } = "";
    public string? ConfirmLabel { get; init; }
    public string? CancelLabel { get; init; }
    public bool Destructive { get; init; }
    public string SubmitActionId { get; init; } = "";
    public Dictionary<string, JsonElement>? Payload { get; init; }
}

/// <summary>
/// Host UI action executed directly by the shell upon receiving a surface update.
/// </summary>
public sealed record PluginHostAction
{
    /// <summary>toast, copy_text, open_folder, open_terminal, navigate_surface, refresh_directory</summary>
    public string Type { get; init; } = "";
    public string? Target { get; init; }
    public string? Message { get; init; }
    public string? Severity { get; init; }
    public Dictionary<string, JsonElement>? Payload { get; init; }
}

/// <summary>
/// Event dispatched from the host surface renderer to the plugin ("surface_event" action).
/// </summary>
public sealed record PluginSurfaceEventRequest
{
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
/// Incremental patch or modal/host command returned by a plugin in response to "surface_event".
/// </summary>
public sealed record PluginSurfaceUpdate
{
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public string? StatusText { get; init; }
    public PluginUiAction[]? HeaderActions { get; init; }
    /// <summary>If non-null, replaces the root component tree.</summary>
    public PluginUiNode? ReplaceRoot { get; init; }
    /// <summary>Partial key-value updates merged into the reactive DataModel without rebuilding the UI tree.</summary>
    public Dictionary<string, JsonElement>? PatchData { get; init; }
    /// <summary>Keys removed from the reactive DataModel.</summary>
    public string[]? RemoveDataKeys { get; init; }
    /// <summary>Optional modal form shown over the surface.</summary>
    public PluginFormSchema? FormModal { get; init; }
    public string? FormModalSubmitActionId { get; init; }
    /// <summary>Optional native confirmation dialog shown over the surface.</summary>
    public PluginConfirmModal? ConfirmModal { get; init; }
    /// <summary>Optional secondary A2UI dialog opened over the current surface.</summary>
    public PluginSurfaceSchema? ChildSurface { get; init; }
    /// <summary>Optional host-level navigation or feedback actions (toast, open folder, refresh directory, etc.).</summary>
    public PluginHostAction[]? HostActions { get; init; }
    /// <summary>When true, closes a dialog surface and commits Result.</summary>
    public bool Completed { get; init; }
    public PluginResult? Result { get; init; }
}

// ── Host Extension Contributions ─────────────────────────────────────────────

public sealed record PluginSidebarContribution
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Icon { get; init; } = "apps";
    public string SurfaceId { get; init; } = "main";
    /// <summary>Optional plugin action invoked periodically to fetch a numeric sidebar badge count.</summary>
    public string? BadgeAction { get; init; }
    public bool DefaultVisible { get; init; } = true;
}

public sealed record PluginFileDecorationContribution
{
    /// <summary>Directory names walked upward from the active directory to detect relevance (e.g. [".svn"]).</summary>
    public string[] MarkerDirectories { get; init; } = [];
    /// <summary>File names walked upward from the active directory to detect relevance.</summary>
    public string[] MarkerFiles { get; init; } = [];
    /// <summary>Plugin action invoked when markers match (default: "decorate_directory").</summary>
    public string Action { get; init; } = "decorate_directory";
    /// <summary>Host-side cache TTL in seconds (default 5, range 1..60).</summary>
    public int TtlSeconds { get; init; } = 5;
}

public sealed record PluginContextMenuContribution
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Icon { get; init; } = "apps";
    /// <summary>"selection", "background", or "both".</summary>
    public string Scope { get; init; } = "both";
    /// <summary>Marker directories/files required in ancestor chain for this menu to appear (e.g. [".svn"]).</summary>
    public string[] RequiresMarkers { get; init; } = [];
    /// <summary>Plugin action called lazily when hovering/opening the submenu (default: "load_menu").</summary>
    public string DynamicAction { get; init; } = "load_menu";
}

public sealed record PluginPreviewContribution
{
    public string Id { get; init; } = "";
    /// <summary>Lowercase single extensions with leading dot (e.g. [".dwg", ".epub"]).</summary>
    public string[] Extensions { get; init; } = [];
    public int Priority { get; init; }
    /// <summary>Optional preview mode: "image" (default, stateless preview-v1), "surface" (interactive A2UI v2 via open_surface), or "both".</summary>
    public string Mode { get; init; } = "image";
    /// <summary>When true and Mode allows surface, InfoPanel may mount a compact interactive surface via open_surface (payload.mode = "compact").</summary>
    public bool SupportsCompactSurface { get; init; }
}

public sealed record PluginContributions
{
    public PluginSidebarContribution[] SidebarItems { get; init; } = [];
    public PluginFileDecorationContribution? FileDecorations { get; init; }
    public PluginContextMenuContribution[] ContextMenus { get; init; } = [];
    public PluginPreviewContribution[] Previews { get; init; } = [];
}

// ── Stateless Preview Provider RPC Payloads (API v4, host owns UI & theme) ──

public sealed record PluginPreviewOpenRequest(
    string SessionId,
    string ProviderId,
    PluginFile File,
    int ViewportWidthPx,
    int ViewportHeightPx,
    double ScaleFactor,
    string Culture = "zh-CN");

public sealed record PluginPreviewPageInfo(
    int Index,
    int? WidthPx = null,
    int? HeightPx = null,
    string? Label = null);

public sealed record PluginPreviewOpenResult
{
    public int PageCount { get; init; }
    public double? DefaultAspectRatio { get; init; }
    public PluginPreviewPageInfo[]? Pages { get; init; }
    public string? Title { get; init; }
    public bool SupportsZoom { get; init; } = true;
    public string[]? Warnings { get; init; }
}

/// <summary>
/// Self-contained stateless page render request. Carries <see cref="File"/> so any pooled worker
/// can render any page without relying on in-memory state from a prior preview_open call.
/// Deliberately carries no theme field: host owns UI chrome and dynamic theme brushes.
/// </summary>
public sealed record PluginPreviewRenderRequest(
    string SessionId,
    string ProviderId,
    PluginFile File,
    int PageIndex,
    int TargetWidthPx,
    int TargetHeightPx,
    double ScaleFactor,
    string OutputDir,
    long RenderSeq,
    string Culture = "zh-CN");

public sealed record PluginPreviewRenderResult
{
    public string Path { get; init; } = "";
    public int WidthPx { get; init; }
    public int HeightPx { get; init; }
    public string? Format { get; init; }
    public double? PageAspectRatio { get; init; }
}

public sealed record PluginPreviewCloseRequest(
    string SessionId,
    string ProviderId);

// ── Extension RPC Payloads ───────────────────────────────────────────────────

public sealed record PluginDecorateDirectoryRequest(
    string DirectoryPath,
    string MarkerRoot,
    string[] EntryNames,
    string Culture = "zh-CN")
{
    public string? RelativeDirectory { get; init; }
    public string? Platform { get; init; }
}

public sealed record PluginFileBadge(
    string Text,
    string Color,
    string? Tooltip = null,
    bool HasChanges = false);

public sealed record PluginDecorateDirectoryResult
{
    public string? RepoRoot { get; init; }
    /// <summary>Map from entry name (or relative path within DirectoryPath) to badge.</summary>
    public Dictionary<string, PluginFileBadge> Items { get; init; } = new(StringComparer.Ordinal);
}

public sealed record PluginSidebarBadgeRequest(string SidebarId, string Culture = "zh-CN");

public sealed record PluginSidebarBadgeResult(int Count, string? Tooltip = null);

public sealed record PluginDynamicMenuRequest(
    string MenuId,
    string Scope,
    string DirectoryPath,
    string? MarkerRoot,
    PluginFile[] Files,
    string Culture = "zh-CN")
{
    public string? RelativeDirectory { get; init; }
    public string? Platform { get; init; }
}

public sealed record PluginDynamicMenuItem
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public string? Icon { get; init; }
    public bool Enabled { get; init; } = true;
    public bool Separator { get; init; }
    /// <summary>"action" (default), "open_surface_dialog", "open_surface_tab", "open_folder", "open_terminal"</summary>
    public string Kind { get; init; } = "action";
    public string? SurfaceId { get; init; }
    public string? TargetPath { get; init; }
    public PluginConfirmModal? Confirm { get; init; }
    public Dictionary<string, JsonElement>? Payload { get; init; }
}

public sealed record PluginDynamicMenuResult
{
    public PluginDynamicMenuItem[] Items { get; init; } = [];
}

public sealed record PluginMenuInvokeRequest(
    string MenuId,
    string ItemId,
    string DirectoryPath,
    string? MarkerRoot,
    PluginFile[] Files,
    Dictionary<string, JsonElement>? Payload = null,
    string Culture = "zh-CN")
{
    public string? RelativeDirectory { get; init; }
    public string? Platform { get; init; }
}

public sealed record PluginMenuInvokeResult
{
    public bool Ok { get; init; } = true;
    public string? Message { get; init; }
    public bool RefreshDirectory { get; init; }
    public string? InvalidateDecorationsRoot { get; init; }
    public string[]? NotifySurfaceIds { get; init; }
    /// <summary>Legacy A2UI v1 surface opened after invoking the menu item. Ignored if <see cref="OpenSurfaceV2"/> is set.</summary>
    public PluginSurfaceSchema? OpenSurface { get; init; }
    /// <summary>API v4 / A2UI v2 surface opened after invoking the menu item (takes precedence over <see cref="OpenSurface"/>).</summary>
    public PluginSurfaceV2Schema? OpenSurfaceV2 { get; init; }
    public PluginHostAction[]? HostActions { get; init; }
}
