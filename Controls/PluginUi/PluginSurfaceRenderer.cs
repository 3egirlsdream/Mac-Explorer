using System.Globalization;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using MacExplorer.PluginSdk;

namespace MacExplorer.Controls.PluginUi;

/// <summary>
/// Event callback raised by rendered A2UI controls when an interactive node triggers an action.
/// </summary>
public delegate void PluginSurfaceActionCallback(
    string actionId,
    string? nodeId,
    string eventType,
    Dictionary<string, JsonElement>? payload);

/// <summary>
/// Unified AOT-safe native Avalonia renderer for A2UI v1 &amp; v2 Plugin Surfaces.
/// Renders composable catalog nodes using MacExplorer's compact macOS styles, binds properties
/// reactively to <see cref="PluginDataModel"/> with scoped templates, evaluates safe non-JS
/// expressions, executes zero-IPC local actions, and applies incremental `patchNodes` updates.
/// </summary>
public sealed partial class PluginSurfaceRenderer : IDisposable
{
    private const int MaxSurfaceImageEdge = 2048;

    private readonly PluginDataModel _model;
    private readonly Func<string?, string?> _resolveImagePath;
    private readonly PluginSurfaceActionCallback _onAction;
    private readonly bool _allowNetworkImages;
    private readonly Func<string?, CancellationToken, Task<string?>>? _pickDirectory;
    private readonly Func<string?, bool, string[]?, CancellationToken, Task<string[]>>? _pickFiles;
    private readonly Func<string?, string?, string[]?, CancellationToken, Task<string?>>? _saveFile;
    private readonly Action<string[]>? _onDropPaths;
    private readonly Action<string>? _onCopyText;
    private readonly Action<string>? _onOpenUrl;

    private readonly PluginBitmapCache _bitmapCache = new(96L * 1024 * 1024, maxEntries: 256, shareGlobalBudget: true);
    private readonly SemaphoreSlim _imageLoadGate = new(2, 2);
    private readonly PluginNodeRegistry _registry = new();
    private readonly PluginRenderScope _rootScope = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Dictionary<string, List<(string Id, NumericUpDown Input, double Initial)>> _aspectGroups = new(StringComparer.Ordinal);
    private bool _syncingAspect;
    private bool _active;
    private bool _disposed;

    public PluginNodeRegistry Registry => _registry;
    public int ActiveRegistryCount => _registry.Count;

    public PluginSurfaceRenderer(
        PluginDataModel model,
        Func<string?, string?> resolveImagePath,
        PluginSurfaceActionCallback onAction,
        bool active = true,
        bool allowNetworkImages = false,
        Func<string?, CancellationToken, Task<string?>>? pickDirectory = null,
        Func<string?, bool, string[]?, CancellationToken, Task<string[]>>? pickFiles = null,
        Func<string?, string?, string[]?, CancellationToken, Task<string?>>? saveFile = null,
        Action<string[]>? onDropPaths = null,
        Action<string>? onCopyText = null,
        Action<string>? onOpenUrl = null)
    {
        _model = model;
        _resolveImagePath = resolveImagePath;
        _onAction = onAction;
        _active = active;
        _allowNetworkImages = allowNetworkImages;
        _pickDirectory = pickDirectory;
        _pickFiles = pickFiles;
        _saveFile = saveFile;
        _onDropPaths = onDropPaths;
        _onCopyText = onCopyText;
        _onOpenUrl = onOpenUrl;
    }

    internal void SetActive(bool active)
    {
        if (_disposed || _active == active) return;
        _active = active;
        _rootScope.SetActive(active);
        if (!active)
            _bitmapCache.TrimMemory(DateTime.UtcNow.AddTicks(1));
    }

    public Control Render(PluginUiNode node)
        => RenderV2(SurfaceV1ToV2Adapter.ConvertNode(node));

    public Control RenderV2(PluginUiV2Node node)
    {
        _registry.Clear();
        _aspectGroups.Clear();
        return RenderNode(node, _rootScope, bindingScope: null, parentContainer: null);
    }

    public bool FocusNode(string nodeId)
    {
        if (!_registry.TryGet(nodeId, out var entry) || entry == null) return false;
        RunOnUi(() => entry.Control.Focus());
        return true;
    }

    public void ApplyPatches(PluginNodePatch[] patches)
    {
        if (_disposed || patches.Length == 0) return;
        foreach (var patch in patches)
        {
            if (string.IsNullOrWhiteSpace(patch.TargetId)) continue;
            if (!_registry.TryGet(patch.TargetId, out var entry) || entry == null)
            {
                System.Diagnostics.Debug.WriteLine($"PluginSurfaceRenderer: patch target '{patch.TargetId}' not found.");
                continue;
            }

            switch ((patch.Op ?? "update").ToLowerInvariant())
            {
                case "remove":
                    RemoveNodeEntry(entry);
                    break;
                case "replace":
                    if (patch.Node != null)
                        ReplaceNodeEntry(entry, patch.Node);
                    break;
                case "update":
                    if (patch.Node != null)
                        ReplaceNodeEntry(entry, PluginNodeRegistry.MergeNodeUpdate(entry.Node, patch.Node));
                    break;
                case "appendchild":
                    if (patch.Node != null)
                        InsertChildIntoEntry(entry, patch.Node, index: null);
                    break;
                case "insertchild":
                    if (patch.Node != null)
                        InsertChildIntoEntry(entry, patch.Node, patch.Index);
                    break;
                case "clearchildren":
                    ClearChildrenOfEntry(entry);
                    break;
            }
        }
    }

    private void RemoveNodeEntry(PluginNodeRegistry.Entry entry)
    {
        if (entry.ParentContainer is Panel panel)
            panel.Children.Remove(entry.Control);
        else if (entry.ParentContainer is Border border && ReferenceEquals(border.Child, entry.Control))
            border.Child = null;
        else if (entry.ParentContainer is ContentControl cc && ReferenceEquals(cc.Content, entry.Control))
            cc.Content = null;
        else if (entry.ParentContainer is ScrollViewer sv && ReferenceEquals(sv.Content, entry.Control))
            sv.Content = null;

        entry.Scope.Dispose();
        _registry.UnregisterSubtree(entry.Node);
    }

    private void ReplaceNodeEntry(PluginNodeRegistry.Entry entry, PluginUiV2Node nextNode)
    {
        var parent = entry.ParentContainer;
        var nextScope = _rootScope.CreateChild();
        var oldControl = entry.Control;
        var oldScope = entry.Scope;
        var oldNode = entry.Node;

        _registry.UnregisterSubtree(oldNode);
        var newControl = RenderNode(nextNode, nextScope, entry.BindingScope, parent);

        if (parent is Panel panel)
        {
            int idx = panel.Children.IndexOf(oldControl);
            if (idx >= 0) panel.Children[idx] = newControl;
            else panel.Children.Add(newControl);
            if (parent is Panel cp) CopyParentLayoutProps(cp, oldControl, newControl);
        }
        else if (parent is Border border)
        {
            border.Child = newControl;
        }
        else if (parent is ContentControl cc)
        {
            cc.Content = newControl;
        }
        else if (parent is ScrollViewer sv)
        {
            sv.Content = newControl;
        }

        oldScope.Dispose();
        if (!string.IsNullOrWhiteSpace(nextNode.Id) && !_registry.TryGet(nextNode.Id, out _))
            _registry.Register(nextNode.Id, newControl, nextNode, nextScope, entry.BindingScope, parent);
    }

    private void InsertChildIntoEntry(PluginNodeRegistry.Entry entry, PluginUiV2Node childNode, int? index)
    {
        var targetPanel = FindInnerPanel(entry.Control);
        if (targetPanel == null) return;
        var childScope = entry.Scope.CreateChild();
        var ctrl = RenderNode(childNode, childScope, entry.BindingScope, targetPanel);
        if (index is { } idx && idx >= 0 && idx <= targetPanel.Children.Count)
            targetPanel.Children.Insert(idx, ctrl);
        else
            targetPanel.Children.Add(ctrl);
        var updatedChildren = (entry.Node.Children ?? []).ToList();
        if (index is { } ins && ins >= 0 && ins <= updatedChildren.Count)
            updatedChildren.Insert(ins, childNode);
        else
            updatedChildren.Add(childNode);
        entry.Node = entry.Node with { Children = updatedChildren.ToArray() };
    }

    private void ClearChildrenOfEntry(PluginNodeRegistry.Entry entry)
    {
        var targetPanel = FindInnerPanel(entry.Control);
        if (targetPanel == null) return;
        if (entry.Node.Children != null)
        {
            foreach (var c in entry.Node.Children)
            {
                if (_registry.TryGet(c.Id, out var ce) && ce != null)
                    ce.Scope.Dispose();
                _registry.UnregisterSubtree(c);
            }
        }
        targetPanel.Children.Clear();
        entry.Node = entry.Node with { Children = [] };
    }

    private static Panel? FindInnerPanel(Control control) => control switch
    {
        Panel p => p,
        Border { Child: Panel bp } => bp,
        ScrollViewer { Content: Panel sp } => sp,
        Border { Child: ScrollViewer { Content: Panel bsp } } => bsp,
        _ => null
    };

    private static void CopyParentLayoutProps(Panel parent, Control from, Control to)
    {
        if (parent is Grid)
        {
            if (Grid.GetColumn(to) == 0 && Grid.GetColumn(from) != 0) Grid.SetColumn(to, Grid.GetColumn(from));
            if (Grid.GetRow(to) == 0 && Grid.GetRow(from) != 0) Grid.SetRow(to, Grid.GetRow(from));
            if (Grid.GetColumnSpan(to) == 1 && Grid.GetColumnSpan(from) != 1) Grid.SetColumnSpan(to, Grid.GetColumnSpan(from));
            if (Grid.GetRowSpan(to) == 1 && Grid.GetRowSpan(from) != 1) Grid.SetRowSpan(to, Grid.GetRowSpan(from));
        }
        else if (parent is DockPanel)
        {
            DockPanel.SetDock(to, DockPanel.GetDock(from));
        }
    }

    private Control RenderNode(
        PluginUiV2Node node,
        PluginRenderScope scope,
        PluginBindingScope? bindingScope,
        Control? parentContainer)
    {
        var nodeScope = scope.CreateChild();
        var control = BuildNode(node, nodeScope, bindingScope);
        control = ApplyStyleAndLayout(control, node, nodeScope, bindingScope);
        AttachContextMenu(control, node, bindingScope);
        if (!string.IsNullOrWhiteSpace(node.Id))
            _registry.Register(node.Id, control, node, nodeScope, bindingScope, parentContainer);
        return control;
    }

    private Control BuildNode(PluginUiV2Node node, PluginRenderScope scope, PluginBindingScope? bindingScope)
        => (node.Type ?? "column").ToLowerInvariant() switch
        {
            // Layout
            "flex" => BuildFlex(node, scope, bindingScope, defaultOrientation: Orientation.Horizontal, defaultWrap: false),
            "wrap" => BuildFlex(node, scope, bindingScope, defaultOrientation: Orientation.Horizontal, defaultWrap: true),
            "row" => BuildStack(node, Orientation.Horizontal, scope, bindingScope),
            "column" => BuildStack(node, Orientation.Vertical, scope, bindingScope),
            "grid" => BuildGrid(node, scope, bindingScope),
            "responsive_grid" => BuildResponsiveGrid(node, scope, bindingScope),
            "dock" => BuildDock(node, scope, bindingScope),
            "split_pane" => BuildSplitPane(node, scope, bindingScope),
            "overlay" => BuildOverlay(node, scope, bindingScope),
            "box" => BuildBox(node, scope, bindingScope),
            "card" => BuildCard(node, scope, bindingScope),
            "pane" => BuildPane(node, scope, bindingScope),
            "pane_header" => BuildPaneBand(node, bottomBorder: true, scope, bindingScope),
            "pane_footer" => BuildPaneBand(node, bottomBorder: false, scope, bindingScope),
            "tabs" => BuildTabs(node, scope, bindingScope),
            "expander" => BuildExpander(node, scope, bindingScope),
            "scroll" => BuildScroll(node, scope, bindingScope),
            "divider" => BuildDivider(node),
            "spacer" => new Border { Background = Brushes.Transparent, MinWidth = GetDouble(node, "width", 0), MinHeight = GetDouble(node, "height", 0) },
            "empty_state" => BuildEmptyState(node, scope, bindingScope),
            "drop_zone" => BuildDropZone(node, scope, bindingScope),

            // Data & Templates
            "repeat" => BuildRepeat(node, scope, bindingScope),
            "list" => BuildList(node, scope, bindingScope),
            "table" => BuildTable(node, scope, bindingScope),

            // Display & Feedback
            "text" => BuildText(node, scope, bindingScope),
            "icon" => BuildIcon(node, scope, bindingScope),
            "badge" => BuildBadge(node, scope, bindingScope),
            "chip" => BuildChip(node, scope, bindingScope),
            "banner" => BuildBanner(node, scope, bindingScope),
            "progress" => BuildProgress(node, scope, bindingScope),

            // Inputs & Actions
            "button" => BuildButton(node, scope, bindingScope),
            "segmented" => BuildSegmented(node, scope, bindingScope),
            "slider" => BuildSlider(node, scope, bindingScope),
            "toggle" => BuildToggle(node, scope, bindingScope),
            "checkbox" => BuildCheckbox(node, scope, bindingScope),
            "text_input" => BuildTextInput(node, scope, bindingScope),
            "number_input" => BuildNumberInput(node, scope, bindingScope),
            "select" => BuildSelect(node, scope, bindingScope),
            "color_picker" => BuildColorPicker(node, scope, bindingScope),
            "file_picker" => BuildFilePicker(node, scope, bindingScope),

            // Visual & Media
            "image" => BuildImage(node, scope, bindingScope),
            "canvas" => BuildCanvas(node, scope, bindingScope),
            "zoom_viewport" => BuildZoomViewport(node, scope, bindingScope),
            "compare_slider" => BuildCompareSlider(node, scope, bindingScope),
            "diff_viewer" => BuildDiffViewer(node, scope, bindingScope),
            "markdown" => BuildMarkdown(node, scope, bindingScope),
            "code_block" => BuildCodeBlock(node, scope, bindingScope),

            _ => BuildStack(node, Orientation.Vertical, scope, bindingScope)
        };

    // ── Common Style, Layout, Bindings & Events ──────────────────────────────

    private Control ApplyStyleAndLayout(
        Control control,
        PluginUiV2Node node,
        PluginRenderScope scope,
        PluginBindingScope? bindingScope)
    {
        var style = node.Style;

        var nodeTypeLower = (node.Type ?? "").ToLowerInvariant();
        // For `canvas`, `props.width` / `props.height` are logical Skia bitmap pixel dimensions, not layout bounds.
        double? w = style?.Width ?? (nodeTypeLower != "canvas" && TryGetDouble(node, "width", out var pw) ? pw : null);
        double? h = style?.Height ?? (nodeTypeLower != "canvas" && TryGetDouble(node, "height", out var ph) ? ph : null);
        double? mw = style?.MinWidth ?? (TryGetDouble(node, "minWidth", out var pmw) ? pmw : null);
        double? mh = style?.MinHeight ?? (TryGetDouble(node, "minHeight", out var pmh) ? pmh : null);
        double? xw = style?.MaxWidth ?? (TryGetDouble(node, "maxWidth", out var pxw) ? pxw : null);
        double? xh = style?.MaxHeight ?? (TryGetDouble(node, "maxHeight", out var pxh) ? pxh : null);

        if (w is > 0 && double.IsFinite(w.Value) && nodeTypeLower != "number_input")
            control.Width = w.Value;
        if (h is > 0 && double.IsFinite(h.Value)) control.Height = h.Value;
        if (mw is >= 0 && double.IsFinite(mw.Value) && nodeTypeLower != "number_input")
            control.MinWidth = mw.Value;
        if (mh is >= 0 && double.IsFinite(mh.Value)) control.MinHeight = mh.Value;
        if (xw is > 0 && double.IsFinite(xw.Value)) control.MaxWidth = xw.Value;
        if (xh is > 0 && double.IsFinite(xh.Value)) control.MaxHeight = xh.Value;

        var margin = style?.Margin != null
            ? ParseThicknessString(style.Margin, default)
            : ParseThickness(node, "margin", default);
        if (margin != default) control.Margin = margin;

        if ((style?.HorizontalAlignment ?? GetString(node, "horizontalAlignment")) is { Length: > 0 } ha)
            control.HorizontalAlignment = ParseHAlign(ha);
        if ((style?.VerticalAlignment ?? GetString(node, "verticalAlignment")) is { Length: > 0 } va)
            control.VerticalAlignment = ParseVAlign(va);

        if (style?.Opacity is { } op)
            control.Opacity = Math.Clamp(op, 0.0, 1.0);
        if (style?.ZIndex is { } zi)
            control.ZIndex = zi;
        if (style?.Cursor is { Length: > 0 } cursor)
            control.Cursor = ParseCursor(cursor);
        if (style?.ClipToBounds is { } clip)
            control.ClipToBounds = clip;

        // Container-attached layout hints
        double? flexGrow = style?.FlexGrow ?? (TryGetDouble(node, "flexGrow", out var fg) ? fg : null);
        if (flexGrow is { } grow) PluginFlexPanel.SetFlexGrow(control, grow);
        if (style?.FlexShrink is { } shrink)
            PluginFlexPanel.SetFlexShrink(control, shrink);
        else if (nodeTypeLower is "button" or "badge" or "chip" or "icon" or "progress")
            PluginFlexPanel.SetFlexShrink(control, 0);
        if (style?.FlexBasis is { Length: > 0 } basis && double.TryParse(basis, NumberStyles.Float, CultureInfo.InvariantCulture, out var basisPx))
            PluginFlexPanel.SetFlexBasis(control, basisPx);
        if (style?.AlignSelf is { Length: > 0 } alignSelf)
            PluginFlexPanel.SetAlignSelf(control, alignSelf);

        int? gCol = style?.GridCol ?? (TryGetInt(node, "col", out var c) ? c : null);
        int? gRow = style?.GridRow ?? (TryGetInt(node, "row", out var r) ? r : null);
        int? gColSpan = style?.GridColSpan ?? (TryGetInt(node, "colSpan", out var cs) ? cs : null);
        int? gRowSpan = style?.GridRowSpan ?? (TryGetInt(node, "rowSpan", out var rs) ? rs : null);
        if (gCol is >= 0) Grid.SetColumn(control, gCol.Value);
        if (gRow is >= 0) Grid.SetRow(control, gRow.Value);
        if (gColSpan is > 1) Grid.SetColumnSpan(control, gColSpan.Value);
        if (gRowSpan is > 1) Grid.SetRowSpan(control, gRowSpan.Value);

        if ((style?.Dock ?? GetString(node, "dock")) is { Length: > 0 } dock)
            DockPanel.SetDock(control, ParseDock(dock));

        // Common dynamic style bindings
        BindDouble(node, "width", scope, bindingScope, v => { if (v > 0 && double.IsFinite(v)) control.Width = v; });
        BindDouble(node, "height", scope, bindingScope, v => { if (v > 0 && double.IsFinite(v)) control.Height = v; });
        BindDouble(node, "style.opacity", scope, bindingScope, v => control.Opacity = Math.Clamp(v, 0.0, 1.0));
        BindString(node, "tooltip", scope, bindingScope, t => ToolTip.SetTip(control, string.IsNullOrEmpty(t) ? null : t));

        if (style?.Background != null || style?.BorderColor != null || style?.BorderWidth is > 0 || style?.Shadow != null)
        {
            if (control is Border b)
                ApplyBorderStyle(b, style, node, scope, bindingScope);
        }

        if (node.Visible is { } vis)
        {
            control.IsVisible = _model.EvaluateV2Bool(vis, bindingScope);
            SubscribeBinding(vis, scope, () => control.IsVisible = _model.EvaluateV2Bool(vis, bindingScope));
        }

        if (node.Enabled is { } en)
        {
            control.IsEnabled = _model.EvaluateV2Bool(en, bindingScope);
            SubscribeBinding(en, scope, () => control.IsEnabled = _model.EvaluateV2Bool(en, bindingScope));
        }

        if (!string.Equals(node.Type, "button", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(node.Type, "box", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(node.Type, "chip", StringComparison.OrdinalIgnoreCase) &&
            GetString(node, "tooltip") is { Length: > 0 } tip && !HasBinding(node, "tooltip"))
        {
            ToolTip.SetTip(control, tip);
        }

        return control;
    }

    private void ApplyBorderStyle(
        Border border,
        PluginUiStyle? style,
        PluginUiV2Node node,
        PluginRenderScope scope,
        PluginBindingScope? bindingScope)
    {
        if (style?.Padding != null) border.Padding = ParseThicknessString(style.Padding, border.Padding);
        if (style?.CornerRadius is { } cr) border.CornerRadius = new CornerRadius(Math.Clamp(cr, 0, 999));

        IDisposable? bgSub = null;
        IDisposable? borderSub = null;
        scope.Add(new DisposableAction(() =>
        {
            bgSub?.Dispose();
            bgSub = null;
            borderSub?.Dispose();
            borderSub = null;
        }));

        void SetBg(string? bgVal)
        {
            if (string.IsNullOrWhiteSpace(bgVal)) return;
            bgSub?.Dispose();
            bgSub = null;
            if (TryParseBrush(bgVal, out var brush)) border.Background = brush;
            else bgSub = border.Bind(Border.BackgroundProperty, border.GetResourceObservable(bgVal));
        }

        void SetBorder(string? colorVal, double? widthVal)
        {
            if (widthVal is >= 0) border.BorderThickness = new Thickness(Math.Clamp(widthVal.Value, 0, 24));
            if (string.IsNullOrWhiteSpace(colorVal)) return;
            borderSub?.Dispose();
            borderSub = null;
            if (TryParseBrush(colorVal, out var brush)) border.BorderBrush = brush;
            else borderSub = border.Bind(Border.BorderBrushProperty, border.GetResourceObservable(colorVal));
        }

        SetBg(style?.Background ?? GetString(node, "background"));
        SetBorder(style?.BorderColor ?? GetString(node, "borderColor"), style?.BorderWidth ?? (TryGetDouble(node, "borderWidth", out var bw) ? bw : null));

        if (style?.Shadow is { Length: > 0 } sh)
            ApplyShadow(border, sh, scope);

        BindString(node, "background", scope, bindingScope, SetBg);
        BindString(node, "style.background", scope, bindingScope, SetBg);
        BindString(node, "borderColor", scope, bindingScope, c => SetBorder(c, null));
        BindString(node, "style.borderColor", scope, bindingScope, c => SetBorder(c, null));
    }

    private static void ApplyShadow(Border border, string shadow, PluginRenderScope scope)
    {
        switch (shadow.ToLowerInvariant())
        {
            case "none":
                border.BoxShadow = default;
                break;
            case "sm":
                scope.Add(border.Bind(Border.BoxShadowProperty, border.GetResourceObservable("ControlSurfaceShadow")));
                break;
            case "surface":
                scope.Add(border.Bind(Border.BoxShadowProperty, border.GetResourceObservable("SettingsSurfaceShadow")));
                break;
            case "card":
                scope.Add(border.Bind(Border.BoxShadowProperty, border.GetResourceObservable("SurfaceCardShadow")));
                break;
        }
    }

    private void FireEvent(
        PluginUiV2Node node,
        string eventName,
        JsonElement? eventValue = null,
        Dictionary<string, JsonElement>? extraPayload = null,
        PluginBindingScope? bindingScope = null)
    {
        if (node.LocalOn != null && node.LocalOn.TryGetValue(eventName, out var localActions) && localActions is { Length: > 0 })
        {
            _model.ExecuteLocalActions(localActions, eventValue, bindingScope?.ItemId, bindingScope);
        }

        if (TryGetAction(node, eventName, out var actionId))
        {
            var payload = ExtractPayload(node, bindingScope);
            if (extraPayload != null)
            {
                payload ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (k, v) in extraPayload) payload[k] = v;
            }
            if (eventValue is { } ev)
            {
                payload ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                payload["value"] = ev.Clone();
            }
            if (bindingScope?.ItemId != null)
            {
                payload ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                if (!payload.ContainsKey("itemId"))
                    payload["itemId"] = JsonSerializer.SerializeToElement(bindingScope.ItemId, PluginJsonContext.Default.String);
            }
            _onAction(actionId, node.Id, eventName, payload);
        }
    }

    private void AttachContextMenu(Control control, PluginUiV2Node node, PluginBindingScope? bindingScope)
    {
        if (string.Equals(node.Type, "list", StringComparison.OrdinalIgnoreCase)) return;
        if (node.ContextMenu is not { Length: > 0 }) return;
        var menu = new ContextMenu();
        foreach (var act in node.ContextMenu)
        {
            var mi = new MenuItem { Header = act.Label, IsEnabled = act.Enabled };
            var id = act.Id;
            var payload = act.Payload;
            mi.Click += (_, _) =>
            {
                var p = payload != null
                    ? new Dictionary<string, JsonElement>(payload, StringComparer.Ordinal)
                    : null;
                if (bindingScope?.ItemId != null)
                {
                    p ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    p["itemId"] = JsonSerializer.SerializeToElement(bindingScope.ItemId, PluginJsonContext.Default.String);
                }
                _onAction(id, node.Id, "context_action", p);
            };
            menu.Items.Add(mi);
        }
        control.ContextMenu = menu;
    }

    private void SubscribeBinding(PluginUiV2Binding binding, PluginRenderScope scope, Action callback)
    {
        var deps = PluginDataModel.CollectDependencies(binding);
        foreach (var dep in deps)
            scope.Add(_model.Subscribe(dep, _ => RunOnUi(callback)));
    }

    private void BindTextProperty(TextBlock tb, PluginUiV2Node node, string propName, PluginRenderScope scope, PluginBindingScope? bindingScope)
    {
        if (!TryGetBinding(node, propName, out var binding) || binding == null) return;
        tb.Text = _model.EvaluateV2String(binding, tb.Text ?? "", bindingScope);
        SubscribeBinding(binding, scope, () => tb.Text = _model.EvaluateV2String(binding, "", bindingScope));
    }

    private void BindString(PluginUiV2Node node, string propName, PluginRenderScope scope, PluginBindingScope? bindingScope, Action<string> apply)
    {
        if (!TryGetBinding(node, propName, out var binding) || binding == null) return;
        apply(_model.EvaluateV2String(binding, "", bindingScope));
        SubscribeBinding(binding, scope, () => apply(_model.EvaluateV2String(binding, "", bindingScope)));
    }

    private void BindDouble(PluginUiV2Node node, string propName, PluginRenderScope scope, PluginBindingScope? bindingScope, Action<double> apply)
    {
        if (!TryGetBinding(node, propName, out var binding) || binding == null) return;
        apply(_model.EvaluateV2Double(binding, 0, bindingScope));
        SubscribeBinding(binding, scope, () => apply(_model.EvaluateV2Double(binding, 0, bindingScope)));
    }

    private void BindBool(PluginUiV2Node node, string propName, PluginRenderScope scope, PluginBindingScope? bindingScope, Action<bool> apply)
    {
        if (!TryGetBinding(node, propName, out var binding) || binding == null) return;
        apply(_model.EvaluateV2Bool(binding, bindingScope));
        SubscribeBinding(binding, scope, () => apply(_model.EvaluateV2Bool(binding, bindingScope)));
    }

    private static bool HasBinding(PluginUiV2Node node, string propName)
        => node.Bindings != null && node.Bindings.ContainsKey(propName);

    private static bool TryGetBinding(PluginUiV2Node node, string propName, out PluginUiV2Binding? binding)
    {
        if (node.Bindings != null && node.Bindings.TryGetValue(propName, out var b))
        {
            binding = b;
            return true;
        }
        binding = null;
        return false;
    }

    private static string? GetBindingPath(PluginUiV2Node node, string propName)
        => node.Bindings != null && node.Bindings.TryGetValue(propName, out var b) && !string.IsNullOrEmpty(b.Path) ? b.Path : null;

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    private static bool TryGetAction(PluginUiV2Node node, string eventName, out string actionId)
    {
        if (node.On != null && node.On.TryGetValue(eventName, out var a) && !string.IsNullOrWhiteSpace(a))
        {
            actionId = a;
            return true;
        }
        actionId = "";
        return false;
    }

    private Dictionary<string, JsonElement>? ExtractPayload(
        PluginUiV2Node node,
        PluginBindingScope? bindingScope)
    {
        if (node.Props == null || !node.Props.TryGetValue("payload", out var el) || el.ValueKind != JsonValueKind.Object)
            return null;
        var dict = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in el.EnumerateObject())
        {
            if (ResolveEventPayloadValue(p.Value, bindingScope) is { } resolved)
                dict[p.Name] = resolved;
        }
        return dict.Count > 0 ? dict : null;
    }

    private JsonElement? ResolveEventPayloadValue(
        JsonElement el,
        PluginBindingScope? bindingScope)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("$bind", out var bindEl) && bindEl.ValueKind == JsonValueKind.String)
                return _model.Get(bindEl.GetString()!, bindingScope)?.Clone();

            if (el.TryGetProperty("$expr", out var exprEl) && exprEl.ValueKind == JsonValueKind.String &&
                PluginSafeExpression.TryCompile(exprEl.GetString(), out var compiled) && compiled != null)
                return compiled.Evaluate(p => _model.Get(p, bindingScope))?.Clone();

            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartObject();
                foreach (var prop in el.EnumerateObject())
                {
                    if (ResolveEventPayloadValue(prop.Value, bindingScope) is not { } resolved) continue;
                    writer.WritePropertyName(prop.Name);
                    resolved.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            using var document = JsonDocument.Parse(ms.ToArray());
            return document.RootElement.Clone();
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartArray();
                foreach (var item in el.EnumerateArray())
                {
                    if (ResolveEventPayloadValue(item, bindingScope) is { } resolved)
                        resolved.WriteTo(writer);
                }
                writer.WriteEndArray();
            }
            using var document = JsonDocument.Parse(ms.ToArray());
            return document.RootElement.Clone();
        }

        return el.Clone();
    }

    private static string GetString(PluginUiV2Node node, string key, string fallback = "")
        => node.Props != null && node.Props.TryGetValue(key, out var el) && el.ValueKind == JsonValueKind.String
            ? (el.GetString() ?? fallback) : fallback;

    private static string? GetJsonString(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool? TryGetBool(PluginUiV2Node node, string key)
        => node.Props != null && node.Props.TryGetValue(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean() : null;

    private static bool GetBool(PluginUiV2Node node, string key, bool fallback)
        => node.Props != null && node.Props.TryGetValue(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean() : fallback;

    private static double GetDouble(PluginUiV2Node node, string key, double fallback)
        => TryGetDouble(node, key, out var d) ? d : fallback;

    private static bool TryGetDouble(PluginUiV2Node node, string key, out double value)
    {
        value = 0;
        return node.Props != null && node.Props.TryGetValue(key, out var el) &&
               el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value);
    }

    private static bool TryGetInt(PluginUiV2Node node, string key, out int value)
    {
        value = 0;
        return node.Props != null && node.Props.TryGetValue(key, out var el) &&
               el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    private static string[] GetStringArray(PluginUiV2Node node, string key)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        return el.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToArray();
    }

    private static double[] GetDoubleArray(PluginUiV2Node node, string key)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<double>();
        foreach (var x in el.EnumerateArray())
            if (x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out var d)) list.Add(d);
        return list.ToArray();
    }

    private static List<PluginSelectOption> ParseOptionsElement(JsonElement? el)
    {
        var list = new List<PluginSelectOption>();
        if (el is not { ValueKind: JsonValueKind.Array } arr) return list;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            list.Add(new PluginSelectOption
            {
                Value = GetJsonString(item, "value") ?? "",
                Label = GetJsonString(item, "label") ?? "",
                Description = GetJsonString(item, "description")
            });
        }
        return list;
    }

    private static List<PluginSelectOption> GetOptions(PluginUiV2Node node)
        => node.Props != null && node.Props.TryGetValue("options", out var el) ? ParseOptionsElement(el) : [];

    private static Thickness ParseThickness(PluginUiV2Node node, string key, Thickness fallback)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el)) return fallback;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var uniform)) return new Thickness(uniform);
        if (el.ValueKind == JsonValueKind.String) return ParseThicknessString(el.GetString(), fallback);
        return fallback;
    }

    private static Thickness ParseThicknessString(string? raw, Thickness fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        double[] nums = parts.Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray();
        return nums.Length switch
        {
            1 => new Thickness(nums[0]),
            2 => new Thickness(nums[0], nums[1]),
            4 => new Thickness(nums[0], nums[1], nums[2], nums[3]),
            _ => fallback
        };
    }

    private static ColumnDefinition ParseColumnDef(string spec, double minWidth)
    {
        spec = spec.Trim();
        if (spec.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return new ColumnDefinition(GridLength.Auto);
        if (spec.EndsWith('*'))
        {
            var starText = spec[..^1];
            double weight = string.IsNullOrEmpty(starText) ? 1 : (double.TryParse(starText, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 1);
            return new ColumnDefinition(weight, GridUnitType.Star) { MinWidth = minWidth };
        }
        if (double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
            return new ColumnDefinition(px, GridUnitType.Pixel) { MinWidth = minWidth };
        return new ColumnDefinition(1, GridUnitType.Star) { MinWidth = minWidth };
    }

    private static RowDefinition ParseRowDef(string spec, double minHeight)
    {
        spec = spec.Trim();
        if (spec.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            return new RowDefinition(GridLength.Auto);
        if (spec.EndsWith('*'))
        {
            var starText = spec[..^1];
            double weight = string.IsNullOrEmpty(starText) ? 1 : (double.TryParse(starText, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 1);
            return new RowDefinition(weight, GridUnitType.Star) { MinHeight = minHeight };
        }
        if (double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
            return new RowDefinition(px, GridUnitType.Pixel) { MinHeight = minHeight };
        return new RowDefinition(1, GridUnitType.Star) { MinHeight = minHeight };
    }

    private static HorizontalAlignment ParseHAlign(string v) => v.ToLowerInvariant() switch
    {
        "left" or "start" => HorizontalAlignment.Left,
        "center" => HorizontalAlignment.Center,
        "right" or "end" => HorizontalAlignment.Right,
        _ => HorizontalAlignment.Stretch
    };

    private static VerticalAlignment ParseVAlign(string v) => v.ToLowerInvariant() switch
    {
        "top" or "start" => VerticalAlignment.Top,
        "center" => VerticalAlignment.Center,
        "bottom" or "end" => VerticalAlignment.Bottom,
        _ => VerticalAlignment.Stretch
    };

    private static Dock ParseDock(string v) => v.ToLowerInvariant() switch
    {
        "top" => Dock.Top,
        "right" => Dock.Right,
        "bottom" => Dock.Bottom,
        _ => Dock.Left
    };

    private static Cursor ParseCursor(string v) => v.ToLowerInvariant() switch
    {
        "hand" or "pointer" => new Cursor(StandardCursorType.Hand),
        "cross" or "crosshair" => new Cursor(StandardCursorType.Cross),
        "text" => new Cursor(StandardCursorType.Ibeam),
        "ew" => new Cursor(StandardCursorType.SizeWestEast),
        "ns" => new Cursor(StandardCursorType.SizeNorthSouth),
        _ => Cursor.Default
    };

    private static FontWeight ParseFontWeight(string? v) => (v ?? "").ToLowerInvariant() switch
    {
        "bold" => FontWeight.Bold,
        "semibold" => FontWeight.SemiBold,
        "medium" => FontWeight.Medium,
        "light" => FontWeight.Light,
        _ => FontWeight.Normal
    };

    private static TextAlignment ParseTextAlign(string? v) => (v ?? "").ToLowerInvariant() switch
    {
        "center" => TextAlignment.Center,
        "right" or "end" => TextAlignment.Right,
        _ => TextAlignment.Left
    };

    private static double NormalizeFraction(double value, bool asPercent)
        => Math.Clamp(asPercent ? value / 100.0 : value, 0.0, 1.0);

    private static string GetBrushKey(string? tone, string fallback) => (tone ?? "").ToLowerInvariant() switch
    {
        "accent" => "AccentBrush",
        "success" => "SuccessBrush",
        "warning" => "WarningBrush",
        "danger" or "error" => "DangerBrush",
        "muted" => "TextMutedBrush",
        _ => fallback
    };

    private static bool TryParseBrush(string? value, out IBrush brush)
    {
        brush = Brushes.Transparent;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (string.Equals(value.Trim(), "transparent", StringComparison.OrdinalIgnoreCase))
        {
            brush = Brushes.Transparent;
            return true;
        }
        if (!value.StartsWith('#')) return false;
        try { brush = Brush.Parse(value); return true; }
        catch { return false; }
    }

    private static string FileCacheIdentity(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch { return path; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { }
        _rootScope.Dispose();
        _registry.Clear();
        _aspectGroups.Clear();
        _bitmapCache.Dispose();
        _disposeCts.Dispose();
    }
}
