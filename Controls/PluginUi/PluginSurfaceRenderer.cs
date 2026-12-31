using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using AwAUI;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.PluginSdk;
using MacExplorer.Styles;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.AwAUI.Controls.PluginUi;

/// <summary>
/// Event callback raised by rendered A2UI controls when an interactive node triggers an action.
/// </summary>
public delegate void PluginSurfaceActionCallback(
    string actionId,
    string? nodeId,
    string eventType,
    Dictionary<string, JsonElement>? payload);

/// <summary>
/// Unified AOT-safe native AwAUI renderer for A2UI v1 &amp; v2 Plugin Surfaces.
/// Renders all 47 composable catalog nodes using MacExplorer's compact macOS CSS tokens,
/// binds properties reactively to <see cref="MacExplorer.Controls.PluginUi.PluginDataModel"/>
/// with scoped templates, evaluates safe non-JS expressions, executes zero-IPC local actions,
/// maintains renderer-local UI state (zero DataModel pollution), and applies incremental
/// `patchNodes` updates with clean lifecycle disposal.
/// </summary>
public sealed partial class PluginSurfaceRenderer : IDisposable
{
    private const int MaxSurfaceImageEdge = 2048;

    private readonly MacExplorer.Controls.PluginUi.PluginDataModel _model;
    private readonly Func<string?, string?> _resolveImagePath;
    private readonly PluginSurfaceActionCallback _onAction;
    private readonly bool _allowNetworkImages;
    private readonly Func<string?, CancellationToken, Task<string?>>? _pickDirectory;
    private readonly Func<string?, bool, string[]?, CancellationToken, Task<string[]>>? _pickFiles;
    private readonly Func<string?, string?, string[]?, CancellationToken, Task<string?>>? _saveFile;
    private readonly Action<string[]>? _onDropPaths;
    private readonly Action<string>? _onCopyText;
    private readonly Action<string>? _onOpenUrl;
    private readonly Action? _requestRebuild;

    private readonly PluginBitmapCache _bitmapCache = new(96L * 1024 * 1024, maxEntries: 256, shareGlobalBudget: true);
    private readonly SemaphoreSlim _imageLoadGate = new(2, 2);
    private readonly PluginNodeRegistry _registry = new();
    private readonly PluginRenderScope _rootScope = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private PluginRenderScope? _renderCycleScope;
    private PluginUiV2Node? _rootNode;
    private bool _needsRender;

    // Renderer-local UI state (never written to _model!)
    private readonly Dictionary<string, string> _localTabs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _localExpanders = new(StringComparer.Ordinal);
    private readonly HashSet<string> _localCollapsedGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double[]> _localSplitRatios = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ListLocalState> _listLocalStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TableLocalState> _tableStates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _selectTriggerRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _colorTriggerRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScrollController> _scrollControllers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _scrollLoadMoreArmed = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AspectGroupEntry>> _aspectGroups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DispatcherTimer> _inputDebounceTimers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DispatcherTimer> _copyResetTimers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _copiedCodeKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _lastSelectedListIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> _localSliderValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Ref<Element>> _nodeFocusRefs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PluginLiveCanvas> _liveCanvases = new(StringComparer.Ordinal);
    private readonly HashSet<string> _usedCanvasKeys = new(StringComparer.Ordinal);
    private string? _selectOpenKey;
    private string? _colorOpenKey;
    private string? _dropHoverNodeKey;
    private string? _hoveredBoxKey;
    private AwContextMenuView? _activeContextMenu;
    private bool _syncingAspect;
    private bool _active;
    private bool _disposed;
    private int _coalescedRebuildQueued;
    private int _suppressBindingRebuildDepth;
    private int _anonIdCounter;

    private sealed record AspectGroupEntry(string Id, double Initial, double Min, double Max, Action<double> UpdateValue);

    private sealed class ListLocalState
    {
        public string? SelectedId;
        public string? PendingScrollId;
        public double LastScrollSeq;
        public string LastScrollToId = "";
        public int WindowStart;
        public bool LoadMoreTriggered;
        public ScrollController? ScrollController;
    }

    private sealed class TableLocalState
    {
        public string SortKey = "";
        public string SortDir = "asc";
        public string SelectedId = "";
        public string LastColumnsSignature = "";
        public readonly Dictionary<string, double> CustomColumnWidths = new(StringComparer.Ordinal);
        public (int Row, int Col)? SelAnchor;
        public (int Row, int Col)? SelEnd;
        public int ContextRow = -1;
        public bool IsDraggingCells;
        public bool DragMoved;
        public int MinDataCol;
        public double[] ResolvedWidths = [];
        public double ViewportWidth;
        public int WindowStart;
        public ScrollController? VScroll;
        public ScrollController? HScroll;
        public Ref<Element> TableRef = new();
    }

    public PluginNodeRegistry Registry => _registry;
    public int ActiveRegistryCount => _registry.Count;

    public PluginSurfaceRenderer(
        MacExplorer.Controls.PluginUi.PluginDataModel model,
        Func<string?, string?> resolveImagePath,
        PluginSurfaceActionCallback onAction,
        bool active = true,
        bool allowNetworkImages = false,
        Func<string?, CancellationToken, Task<string?>>? pickDirectory = null,
        Func<string?, bool, string[]?, CancellationToken, Task<string[]>>? pickFiles = null,
        Func<string?, string?, string[]?, CancellationToken, Task<string?>>? saveFile = null,
        Action<string[]>? onDropPaths = null,
        Action<string>? onCopyText = null,
        Action<string>? onOpenUrl = null,
        Action? requestRebuild = null)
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
        _requestRebuild = requestRebuild;
    }

    // Backwards-compat convenience overload (fixes swapped nodeId/eventType internally!)
    public PluginSurfaceRenderer(
        MacExplorer.Controls.PluginUi.PluginDataModel dataModel,
        Action<string, string, string?, Dictionary<string, JsonElement>?> dispatchEvent,
        Action requestRebuild)
        : this(
            model: dataModel,
            resolveImagePath: static p => p,
            onAction: (actionId, nodeId, eventType, payload) => dispatchEvent(actionId, eventType, nodeId, payload),
            active: true,
            allowNetworkImages: false,
            requestRebuild: requestRebuild)
    {
    }

    public void SetActive(bool active)
    {
        if (_disposed || _active == active) return;
        _active = active;
        _rootScope.SetActive(active);
        if (!active)
        {
            _bitmapCache.TrimMemory(DateTime.UtcNow.AddTicks(1));
            CloseTransientPopovers();
        }
    }

    public Node Render(PluginUiNode node)
        => RenderV2(SurfaceV1ToV2Adapter.ConvertNode(node));

    private void InvalidateBindings()
    {
        _needsRender = true;
        ScheduleRebuild();
    }

    internal Node? RefreshBindings()
        => _needsRender && _rootNode != null ? RenderV2(_rootNode) : null;

    public Node RenderV2(PluginUiV2Node node)
        => Render(node, scope: null);

    public Node Render(PluginUiV2Node node, MacExplorer.Controls.PluginUi.PluginBindingScope? scope = null)
    {
        if (scope == null)
        {
            _needsRender = false;
            _rootNode = node;
            _anonIdCounter = 0;
            _renderCycleScope?.Dispose();
            _renderCycleScope = _rootScope.CreateChild();
            _registry.Clear();
            _aspectGroups.Clear();
            _usedCanvasKeys.Clear();

            var built = RenderNode(node, _renderCycleScope, bindingScope: null, parentContainer: null);
            PruneUnusedLiveCanvases();
            if (_activeContextMenu == null)
                return built;

            var overlayRoot = new Div { Style = "position:relative;display:flex;flex-direction:column;flex:1;width:100%;height:100%;min-width:0;min-height:0;" };
            overlayRoot.Children.Add(built);
            overlayRoot.Children.Add(_activeContextMenu);
            return overlayRoot;
        }

        var parentScope = _renderCycleScope ?? _rootScope;
        return RenderNode(node, parentScope, scope, parentContainer: null);
    }

    public bool FocusNode(string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId)) return false;
        if (_registry.TryGet(nodeId, out var entry) && entry != null)
        {
            RunOnUi(() =>
            {
                if (entry.FocusAction != null)
                    entry.FocusAction();
                else if (entry.Element is ElementNode en)
                    en.Ref?.Current?.Focus();
            });
            return true;
        }
        if (_nodeFocusRefs.TryGetValue(nodeId, out var rf))
        {
            RunOnUi(() => rf.Current?.Focus());
            return true;
        }
        return false;
    }

    public void ApplyPatches(PluginNodePatch[] patches)
    {
        if (_disposed || patches.Length == 0) return;
        var anyChanged = false;

        foreach (var patch in patches)
        {
            if (string.IsNullOrWhiteSpace(patch.TargetId)) continue;
            var op = (patch.Op ?? "update").ToLowerInvariant();
            _registry.TryGet(patch.TargetId, out var entry);

            if (_rootNode != null)
            {
                var (nextRoot, treeChanged) = ApplyPatchToTree(_rootNode, patch.TargetId, op, patch.Node, patch.Index);
                if (treeChanged)
                {
                    _rootNode = nextRoot;
                    anyChanged = true;
                }
            }

            if (entry == null)
            {
                System.Diagnostics.Debug.WriteLine($"PluginSurfaceRenderer: patch target '{patch.TargetId}' not found.");
                continue;
            }

            switch (op)
            {
                case "remove":
                    entry.Scope.Dispose();
                    _registry.UnregisterSubtree(entry.Node);
                    anyChanged = true;
                    break;
                case "replace":
                    if (patch.Node != null)
                    {
                        _registry.UnregisterSubtree(entry.Node);
                        var nextScope = (_renderCycleScope ?? _rootScope).CreateChild();
                        entry.Node = patch.Node;
                        entry.Scope.Dispose();
                        entry.Scope = nextScope;
                        if (!string.IsNullOrWhiteSpace(patch.Node.Id))
                            _registry.Register(patch.Node.Id, entry.Element, patch.Node, nextScope, entry.BindingScope, entry.ParentContainer, entry.FocusAction);
                        anyChanged = true;
                    }
                    break;
                case "update":
                    if (patch.Node != null)
                    {
                        var merged = PluginNodeRegistry.MergeNodeUpdate(entry.Node, patch.Node);
                        entry.Node = merged;
                        _registry.Register(entry.Id, entry.Element, merged, entry.Scope, entry.BindingScope, entry.ParentContainer, entry.FocusAction);
                        anyChanged = true;
                    }
                    break;
                case "appendchild":
                    if (patch.Node != null)
                    {
                        var children = (entry.Node.Children ?? []).ToList();
                        children.Add(patch.Node);
                        entry.Node = entry.Node with { Children = children.ToArray() };
                        if (!string.IsNullOrWhiteSpace(patch.Node.Id))
                            _registry.Register(patch.Node.Id, new Div { Style = "display:none;" }, patch.Node, entry.Scope.CreateChild(), entry.BindingScope, entry.Element);
                        anyChanged = true;
                    }
                    break;
                case "insertchild":
                    if (patch.Node != null)
                    {
                        var children = (entry.Node.Children ?? []).ToList();
                        if (patch.Index is { } ins && ins >= 0 && ins <= children.Count)
                            children.Insert(ins, patch.Node);
                        else
                            children.Add(patch.Node);
                        entry.Node = entry.Node with { Children = children.ToArray() };
                        if (!string.IsNullOrWhiteSpace(patch.Node.Id))
                            _registry.Register(patch.Node.Id, new Div { Style = "display:none;" }, patch.Node, entry.Scope.CreateChild(), entry.BindingScope, entry.Element);
                        anyChanged = true;
                    }
                    break;
                case "clearchildren":
                    if (entry.Node.Children != null)
                    {
                        foreach (var c in entry.Node.Children)
                            _registry.UnregisterSubtree(c);
                    }
                    entry.Node = entry.Node with { Children = [] };
                    anyChanged = true;
                    break;
            }
        }

        if (anyChanged)
        {
            _needsRender = true;
            TriggerRebuildImmediate();
        }
    }

    private static (PluginUiV2Node Node, bool Changed) ApplyPatchToTree(
        PluginUiV2Node current,
        string targetId,
        string op,
        PluginUiV2Node? patchNode,
        int? index)
    {
        if (string.Equals(current.Id, targetId, StringComparison.Ordinal))
        {
            return op switch
            {
                "replace" when patchNode != null => (patchNode, true),
                "update" when patchNode != null => (PluginNodeRegistry.MergeNodeUpdate(current, patchNode), true),
                "appendchild" when patchNode != null => (current with { Children = [..(current.Children ?? []), patchNode] }, true),
                "insertchild" when patchNode != null => (InsertChildNode(current, patchNode, index), true),
                "clearchildren" => (current with { Children = [] }, true),
                _ => (current, false)
            };
        }

        if (current.Children is not { Length: > 0 } children)
            return (current, false);

        for (var i = 0; i < children.Length; i++)
        {
            if (op == "remove" && string.Equals(children[i].Id, targetId, StringComparison.Ordinal))
            {
                var next = new PluginUiV2Node[children.Length - 1];
                Array.Copy(children, 0, next, 0, i);
                Array.Copy(children, i + 1, next, i, children.Length - i - 1);
                return (current with { Children = next }, true);
            }

            var (updatedChild, changed) = ApplyPatchToTree(children[i], targetId, op, patchNode, index);
            if (changed)
            {
                var next = (PluginUiV2Node[])children.Clone();
                next[i] = updatedChild;
                return (current with { Children = next }, true);
            }
        }
        return (current, false);
    }

    private static PluginUiV2Node InsertChildNode(PluginUiV2Node parent, PluginUiV2Node child, int? index)
    {
        var list = (parent.Children ?? []).ToList();
        if (index is { } idx && idx >= 0 && idx <= list.Count)
            list.Insert(idx, child);
        else
            list.Add(child);
        return parent with { Children = list.ToArray() };
    }

    // ── Core Render Pipeline ─────────────────────────────────────────────────

    private Node RenderNode(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        Node? parentContainer)
    {
        var nodeScope = scope.CreateChild();
        var visible = IsNodeVisible(node, bindingScope);
        void OnVisibilityChanged()
        {
            // Hidden nodes are placeholders. Re-evaluate the cached tree on the next frame.
            if (IsNodeVisible(node, bindingScope) == visible) return;
            InvalidateBindings();
        }
        if (node.Visible != null)
            SubscribeBinding(node.Visible, nodeScope, OnVisibilityChanged);
        if (TryGetBinding(node, "visible", out var visBind) && visBind != null)
            SubscribeBinding(visBind, nodeScope, OnVisibilityChanged);

        if (!visible)
        {
            var hidden = new Div { Style = "display:none;" };
            if (!string.IsNullOrWhiteSpace(node.Id))
                _registry.Register(node.Id, hidden, node, nodeScope, bindingScope, parentContainer);
            return hidden;
        }

        var enabled = IsNodeEnabled(node, bindingScope);
        void OnEnabledChanged()
        {
            if (IsNodeEnabled(node, bindingScope) != enabled) InvalidateBindings();
        }
        if (node.Enabled != null)
            SubscribeBinding(node.Enabled, nodeScope, OnEnabledChanged);
        if (TryGetBinding(node, "enabled", out var enBind) && enBind != null)
            SubscribeBinding(enBind, nodeScope, OnEnabledChanged);

        var built = BuildNode(node, nodeScope, bindingScope, enabled);
        // Media callbacks belong to this scope. Remount only ephemeral media components;
        // PluginLiveCanvas keeps a stable renderer-owned key so hover/click/patch never flashes blank.
        if (built is PluginZoomViewport or PluginVisualImage or PluginCurtainHandle)
            built.Key = nodeScope;
        built = ApplyStyleAndLayout(built, node, nodeScope, bindingScope, enabled);
        AttachContextMenu(built, node, bindingScope);

        Action? focusAction = null;
        if (!string.IsNullOrWhiteSpace(node.Id))
        {
            var rf = GetOrCreateFocusRef(node.Id);
            if (built is ElementNode en)
            {
                if (en.Ref != null)
                {
                    var existingRef = en.Ref;
                    focusAction = () => existingRef.Current?.Focus();
                }
                else
                {
                    en.Ref = rf;
                    focusAction = () => rf.Current?.Focus();
                }
            }
            _registry.Register(node.Id, built, node, nodeScope, bindingScope, parentContainer, focusAction);
        }

        return built;
    }

    private Node BuildNode(
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
        => (node.Type ?? "column").ToLowerInvariant() switch
        {
            // Layout (21)
            "flex" => BuildFlex(node, scope, bindingScope, defaultColumn: false, defaultWrap: false),
            "wrap" => BuildFlex(node, scope, bindingScope, defaultColumn: false, defaultWrap: true),
            "row" => BuildStack(node, scope, bindingScope, horizontal: true),
            "column" => BuildStack(node, scope, bindingScope, horizontal: false),
            "grid" => BuildGrid(node, scope, bindingScope),
            "responsive_grid" => BuildResponsiveGrid(node, scope, bindingScope),
            "dock" => BuildDock(node, scope, bindingScope),
            "split_pane" => BuildSplitPane(node, scope, bindingScope),
            "overlay" => BuildOverlay(node, scope, bindingScope),
            "box" => BuildBox(node, scope, bindingScope),
            "card" => BuildCard(node, scope, bindingScope),
            "pane" => BuildPane(node, scope, bindingScope),
            "pane_header" => BuildPaneBand(node, scope, bindingScope, bottomBorder: true),
            "pane_footer" => BuildPaneBand(node, scope, bindingScope, bottomBorder: false),
            "tabs" => BuildTabs(node, scope, bindingScope),
            "expander" => BuildExpander(node, scope, bindingScope),
            "scroll" => BuildScroll(node, scope, bindingScope),
            "divider" => BuildDivider(node),
            "spacer" => BuildSpacer(node),
            "empty_state" => BuildEmptyState(node, scope, bindingScope),
            "drop_zone" => BuildDropZone(node, scope, bindingScope),

            // Data & Templates (3)
            "repeat" => BuildRepeat(node, scope, bindingScope),
            "list" => BuildList(node, scope, bindingScope),
            "table" => BuildTable(node, scope, bindingScope),

            // Display & Feedback (6)
            "text" => BuildText(node, scope, bindingScope),
            "icon" => BuildIcon(node, scope, bindingScope),
            "badge" => BuildBadge(node, scope, bindingScope),
            "chip" => BuildChip(node, scope, bindingScope),
            "banner" => BuildBanner(node, scope, bindingScope),
            "progress" => BuildProgress(node, scope, bindingScope),

            // Inputs & Actions (10)
            "button" => BuildButton(node, scope, bindingScope, enabled),
            "segmented" => BuildSegmented(node, scope, bindingScope, enabled),
            "slider" => BuildSlider(node, scope, bindingScope, enabled),
            "toggle" => BuildToggle(node, scope, bindingScope, enabled),
            "checkbox" => BuildCheckbox(node, scope, bindingScope, enabled),
            "text_input" => BuildTextInput(node, scope, bindingScope, enabled),
            "number_input" => BuildNumberInput(node, scope, bindingScope, enabled),
            "select" => BuildSelect(node, scope, bindingScope, enabled),
            "color_picker" => BuildColorPicker(node, scope, bindingScope, enabled),
            "file_picker" => BuildFilePicker(node, scope, bindingScope, enabled),

            // Visual & Media (7)
            "image" => BuildImage(node, scope, bindingScope),
            "canvas" => BuildCanvas(node, scope, bindingScope),
            "zoom_viewport" => BuildZoomViewport(node, scope, bindingScope),
            "compare_slider" => BuildCompareSlider(node, scope, bindingScope),
            "diff_viewer" => BuildDiffViewer(node, scope, bindingScope),
            "markdown" => BuildMarkdown(node, scope, bindingScope),
            "code_block" => BuildCodeBlock(node, scope, bindingScope),

            _ => BuildStack(node, scope, bindingScope, horizontal: false)
        };

    // ── Common Style, Layout, Bindings & Events ──────────────────────────────

    private Node ApplyStyleAndLayout(
        Node built,
        PluginUiV2Node node,
        PluginRenderScope scope,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope,
        bool enabled)
    {
        var type = (node.Type ?? "").ToLowerInvariant();
        var isCanvas = type == "canvas";
        var isNumberInput = type == "number_input";
        var isImage = type == "image";

        // Subscribe dynamic style bindings once per render cycle
        SubscribeIfBound(node, "width", scope);
        SubscribeIfBound(node, "height", scope);
        SubscribeIfBound(node, "style.opacity", scope);
        SubscribeIfBound(node, "background", scope);
        SubscribeIfBound(node, "style.background", scope);
        SubscribeIfBound(node, "borderColor", scope);
        SubscribeIfBound(node, "style.borderColor", scope);
        SubscribeIfBound(node, "tooltip", scope);

        var inline = BuildInlineStyle(
            node.Style,
            node,
            bindingScope,
            includePadding: false,
            includeGap: false,
            suppressSize: isCanvas || isNumberInput || isImage,
            suppressMinWidth: isNumberInput);

        if (built is ElementNode en)
        {
            if (inline.Length > 0)
                en.Style = AppendStyle(en.Style, inline);
            AttachTooltip(en, node, bindingScope);
        }
        else if (inline.Length > 0 || !enabled || HasStaticOrBoundTooltip(node))
        {
            var isFillMedia = type is "image" or "canvas" or "zoom_viewport" or "compare_slider";
            var hasExplicitHeight = node.Style?.Height is > 0 || TryGetDouble(node, "height", out _);
            var hasExplicitWidth = node.Style?.Width is > 0 || TryGetDouble(node, "width", out _);
            var fillBase = isFillMedia && !hasExplicitHeight
                ? (hasExplicitWidth ? "display:flex;flex-direction:column;flex:1;min-width:0;min-height:0;height:100%;" : "display:flex;flex-direction:column;flex:1;width:100%;height:100%;min-width:0;min-height:0;")
                : "display:flex;flex-direction:column;min-width:0;";
            var host = new Div { Style = AppendStyle(fillBase, inline) };
            AttachTooltip(host, node, bindingScope);
            host.Children.Add(built);
            built = host;
        }

        if (!enabled && type is not ("button" or "text_input" or "number_input" or "toggle" or "checkbox" or "segmented" or "slider" or "select" or "color_picker" or "file_picker"))
        {
            var wrap = new Div
            {
                Style = AppendStyle("opacity:0.45;pointer-events:none;min-width:0;", BuildFlexHintCss(node))
            };
            wrap.Attributes["aria-disabled"] = "true";
            wrap.Children.Add(built);
            return wrap;
        }

        if (!enabled && built is ElementNode disabledEl)
        {
            disabledEl.Style = AppendStyle(disabledEl.Style, "opacity:0.45;pointer-events:none;");
            disabledEl.TabIndex = -1;
            disabledEl.Attributes["aria-disabled"] = "true";
        }

        return built;
    }

    private void AttachContextMenu(Node built, PluginUiV2Node node, MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        if (string.Equals(node.Type, "list", StringComparison.OrdinalIgnoreCase)) return;
        if (string.Equals(node.Type, "table", StringComparison.OrdinalIgnoreCase)) return;
        if (node.ContextMenu is not { Length: > 0 } items) return;
        if (built is not ElementNode el) return;

        var prev = el.OnPointerDown;
        el.OnPointerDown = e =>
        {
            if (e.Button == global::AwAUI.Platform.PointerButtons.Right)
            {
                e.StopPropagation();
                var entries = BuildPluginContextEntries(node, items, bindingScope);
                OpenContextMenu(entries, e.Position);
                return;
            }
            prev?.Invoke(e);
        };
    }

    private List<ContextMenuEntry> BuildPluginContextEntries(
        PluginUiV2Node node,
        PluginUiAction[] actions,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        var entries = new List<ContextMenuEntry>(actions.Length);
        foreach (var act in actions)
        {
            var id = act.Id;
            var payload = act.Payload;
            var isDanger = string.Equals(act.Style, "danger", StringComparison.OrdinalIgnoreCase);
            entries.Add(new ContextMenuEntry(
                Label: act.Label,
                IconPath: null,
                OnClick: () =>
                {
                    CloseContextMenu();
                    var p = payload != null
                        ? new Dictionary<string, JsonElement>(payload, StringComparer.Ordinal)
                        : null;
                    if (bindingScope?.ItemId != null)
                    {
                        p ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                        p["itemId"] = ToJsonElement(bindingScope.ItemId);
                    }
                    _onAction(id, node.Id, "context_action", p);
                },
                IsDanger: isDanger,
                IsDisabled: !act.Enabled));
        }
        return entries;
    }

    private void OpenContextMenu(IReadOnlyList<ContextMenuEntry> entries, global::AwAUI.Point position)
    {
        if (entries.Count == 0) return;
        _activeContextMenu = new AwContextMenuView
        {
            X = position.X,
            Y = position.Y,
            Items = entries,
            OnDismiss = CloseContextMenu
        };
        TriggerRebuildImmediate();
    }

    private void CloseContextMenu()
    {
        if (_activeContextMenu == null) return;
        _activeContextMenu = null;
        TriggerRebuildImmediate();
    }

    private void CloseTransientPopovers()
    {
        var changed = false;
        if (_selectOpenKey != null) { _selectOpenKey = null; changed = true; }
        if (_colorOpenKey != null) { _colorOpenKey = null; changed = true; }
        if (_activeContextMenu != null) { _activeContextMenu = null; changed = true; }
        if (changed) ScheduleRebuild();
    }

    private void FireEvent(
        PluginUiV2Node node,
        string eventName,
        JsonElement? eventValue = null,
        Dictionary<string, JsonElement>? extraPayload = null,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope = null)
    {
        if (node.LocalOn != null && node.LocalOn.TryGetValue(eventName, out var localActions) && localActions is { Length: > 0 })
        {
            _model.ExecuteLocalActions(localActions, eventValue, bindingScope?.ItemId, bindingScope);
            ScheduleRebuild();
        }

        if (TryGetAction(node, eventName, out var actionId))
        {
            var payload = ExtractPayload(node, bindingScope);
            if (extraPayload != null)
            {
                payload ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (k, v) in extraPayload)
                    payload[k] = v;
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
                    payload["itemId"] = ToJsonElement(bindingScope.ItemId);
            }
            _onAction(actionId, node.Id, eventName, payload);
        }
    }

    private Dictionary<string, JsonElement>? ExtractPayload(
        PluginUiV2Node node,
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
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
        MacExplorer.Controls.PluginUi.PluginBindingScope? bindingScope)
    {
        if (el.ValueKind == JsonValueKind.Object)
        {
            if (el.TryGetProperty("$bind", out var bindEl) && bindEl.ValueKind == JsonValueKind.String)
                return _model.Get(bindEl.GetString()!, bindingScope)?.Clone();

            if (el.TryGetProperty("$expr", out var exprEl) && exprEl.ValueKind == JsonValueKind.String &&
                MacExplorer.Controls.PluginUi.PluginSafeExpression.TryCompile(exprEl.GetString(), out var compiled) && compiled != null)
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

    // ── Reactive Binding & Subscription Helpers ──────────────────────────────

    private void SubscribeBinding(PluginUiV2Binding binding, PluginRenderScope scope, Action callback)
    {
        var deps = MacExplorer.Controls.PluginUi.PluginDataModel.CollectDependencies(binding);
        foreach (var dep in deps)
            scope.Add(_model.Subscribe(dep, _ => callback()));
    }

    private void SubscribeIfBound(PluginUiV2Node node, string propName, PluginRenderScope scope)
    {
        if (TryGetBinding(node, propName, out var b) && b != null)
        {
            // These values are materialized at build time. Live media and text bindings
            // already update their controls in place without calling ScheduleRebuild.
            var snapshot = (node.Type?.ToLowerInvariant(), propName) is
                ("markdown", "text" or "markdown") or ("table", "items" or "rows" or "columns") or
                ("repeat", "items") or ("text", "tone" or "color");
            SubscribeBinding(b, scope, snapshot ? InvalidateBindings : OnBoundPropertyChanged);
        }
    }

    private void OnBoundPropertyChanged()
    {
        if (_suppressBindingRebuildDepth > 0) return;
        ScheduleRebuild();
    }

    private void SubscribeKey(string key, PluginRenderScope scope, Action callback)
        => scope.Add(_model.Subscribe(key, _ => callback()));

    private void TriggerRebuildImmediate()
    {
        if (_disposed) return;
        _needsRender = true;
        Interlocked.Exchange(ref _coalescedRebuildQueued, 0);
        _requestRebuild?.Invoke();
    }

    private void ScheduleRebuild()
    {
        if (_disposed || _requestRebuild == null) return;
        _needsRender = true;
        if (Interlocked.CompareExchange(ref _coalescedRebuildQueued, 1, 0) != 0)
            return;
        RunOnUi(() =>
        {
            Interlocked.Exchange(ref _coalescedRebuildQueued, 0);
            if (!_disposed)
                _requestRebuild.Invoke();
        });
    }

    private bool IsNodeVisible(PluginUiV2Node node, MacExplorer.Controls.PluginUi.PluginBindingScope? scope)
    {
        if (node.Visible != null && !EvalBool(node.Visible, scope, defaultValue: true))
            return false;
        if (node.Bindings != null && node.Bindings.TryGetValue("visible", out var visBind) && !EvalBool(visBind, scope, defaultValue: true))
            return false;
        return true;
    }

    private bool IsNodeEnabled(PluginUiV2Node node, MacExplorer.Controls.PluginUi.PluginBindingScope? scope)
    {
        if (node.Enabled != null && !EvalBool(node.Enabled, scope, defaultValue: true))
            return false;
        if (node.Bindings != null && node.Bindings.TryGetValue("enabled", out var enBind) && !EvalBool(enBind, scope, defaultValue: true))
            return false;
        return true;
    }

    private bool EvalBool(PluginUiV2Binding binding, MacExplorer.Controls.PluginUi.PluginBindingScope? scope, bool defaultValue)
    {
        try { return _model.EvaluateV2Bool(binding, scope); }
        catch { return defaultValue; }
    }

    private void WriteBinding(PluginUiV2Node node, string propName, JsonElement value, bool suppressRebuild = false)
    {
        if (node.Bindings == null || !node.Bindings.TryGetValue(propName, out var b) || string.IsNullOrEmpty(b.Path))
            return;
        if (!suppressRebuild)
        {
            _model.TrySet(b.Path, value);
            return;
        }
        _suppressBindingRebuildDepth++;
        try { _model.TrySet(b.Path, value); }
        finally { _suppressBindingRebuildDepth--; }
    }

    private string? ResolveString(PluginUiV2Node node, string prop, MacExplorer.Controls.PluginUi.PluginBindingScope? scope)
    {
        if (TryGetBinding(node, prop, out var b) && b != null)
        {
            try { return _model.EvaluateV2String(b, GetString(node, prop, ""), scope); }
            catch { }
        }
        if (node.Props != null && node.Props.TryGetValue(prop, out var p))
            return FormatJson(p);
        return null;
    }

    private double ResolveDouble(PluginUiV2Node node, string prop, MacExplorer.Controls.PluginUi.PluginBindingScope? scope, double fallback)
    {
        if (TryGetBinding(node, prop, out var b) && b != null)
        {
            try { return _model.EvaluateV2Double(b, GetDouble(node, prop, fallback), scope); }
            catch { }
        }
        return GetDouble(node, prop, fallback);
    }

    private bool ResolveBool(PluginUiV2Node node, string prop, MacExplorer.Controls.PluginUi.PluginBindingScope? scope, bool fallback)
    {
        if (TryGetBinding(node, prop, out var b) && b != null)
        {
            try { return _model.EvaluateV2Bool(b, scope); }
            catch { }
        }
        if (node.Props != null && node.Props.TryGetValue(prop, out var p))
        {
            if (p.ValueKind == JsonValueKind.True) return true;
            if (p.ValueKind == JsonValueKind.False) return false;
        }
        return fallback;
    }

    private List<JsonElement> ResolveArray(PluginUiV2Node node, string prop, MacExplorer.Controls.PluginUi.PluginBindingScope? scope)
    {
        if (TryGetBinding(node, prop, out var b) && b != null)
        {
            try
            {
                if (_model.EvaluateV2Element(b, scope) is { ValueKind: JsonValueKind.Array } arr)
                    return arr.EnumerateArray().ToList();
            }
            catch { }
        }
        if (node.Props != null && node.Props.TryGetValue(prop, out var p) && p.ValueKind == JsonValueKind.Array)
            return p.EnumerateArray().ToList();
        return [];
    }

    private List<PluginSelectOption> ResolveOptions(PluginUiV2Node node, MacExplorer.Controls.PluginUi.PluginBindingScope? scope)
    {
        var list = new List<PluginSelectOption>();
        var items = ResolveArray(node, "options", scope);
        foreach (var item in items)
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString() ?? "";
                list.Add(new PluginSelectOption { Value = s, Label = s });
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                list.Add(new PluginSelectOption
                {
                    Value = item.TryGetProperty("value", out var ve) ? FormatJson(ve) : "",
                    Label = item.TryGetProperty("label", out var le) ? FormatJson(le) : (item.TryGetProperty("value", out var ve2) ? FormatJson(ve2) : ""),
                    Description = item.TryGetProperty("description", out var de) ? FormatJson(de) : null
                });
            }
        }
        return list;
    }

    private string StableNodeKey(PluginUiV2Node node, string prefix, MacExplorer.Controls.PluginUi.PluginBindingScope? scope)
    {
        var raw = !string.IsNullOrEmpty(node.Id) ? node.Id : $"{prefix}:{++_anonIdCounter}";
        return scope?.ItemId is { Length: > 0 } iid ? $"{raw}@{iid}" : raw;
    }

    private Ref<Element> GetOrCreateFocusRef(string id)
    {
        if (!_nodeFocusRefs.TryGetValue(id, out var rf))
        {
            rf = new Ref<Element>();
            _nodeFocusRefs[id] = rf;
        }
        return rf;
    }

    private static Image CreateTreeChevron(bool expanded)
        => FluentIcon.Create(
            expanded ? AppIcons.ChevronDown : AppIcons.ChevronRight,
            FluentIcon.TreeChevronSize,
            FluentIcon.ResolveTreeChevronHex(ThemeStylesheet.IsDark));

    private static bool HasEvent(PluginUiV2Node node, string eventName)
        => TryGetAction(node, eventName, out _) || (node.LocalOn != null && node.LocalOn.TryGetValue(eventName, out var l) && l is { Length: > 0 });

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

    private static bool HasStaticOrBoundTooltip(PluginUiV2Node node)
        => HasBinding(node, "tooltip") || !string.IsNullOrEmpty(GetString(node, "tooltip", ""));

    private void AttachTooltip(ElementNode target, PluginUiV2Node node, MacExplorer.Controls.PluginUi.PluginBindingScope? scope)
    {
        var tip = ResolveString(node, "tooltip", scope);
        if (!string.IsNullOrEmpty(tip))
            target.Attributes["title"] = tip;
    }

    private static void RunOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }

    // ── Style & CSS Translation Helpers ──────────────────────────────────────

    private string BuildInlineStyle(
        PluginUiStyle? s,
        PluginUiV2Node node,
        MacExplorer.Controls.PluginUi.PluginBindingScope? scope,
        bool includePadding = true,
        bool includeGap = true,
        bool suppressSize = false,
        bool suppressMinWidth = false)
    {
        var sb = new StringBuilder();
        var isCanvas = string.Equals(node.Type, "canvas", StringComparison.OrdinalIgnoreCase);

        if (!suppressSize)
        {
            var w = s?.Width ?? (!isCanvas && TryGetDouble(node, "width", out var pw) ? pw : null);
            var h = s?.Height ?? (!isCanvas && TryGetDouble(node, "height", out var ph) ? ph : null);
            var mw = s?.MinWidth ?? (TryGetDouble(node, "minWidth", out var pmw) ? pmw : null);
            var mh = s?.MinHeight ?? (TryGetDouble(node, "minHeight", out var pmh) ? pmh : null);
            var xw = s?.MaxWidth ?? (TryGetDouble(node, "maxWidth", out var pxw) ? pxw : null);
            var xh = s?.MaxHeight ?? (TryGetDouble(node, "maxHeight", out var pxh) ? pxh : null);

            if (HasBinding(node, "width")) w = ResolveDouble(node, "width", scope, w ?? 0);
            if (HasBinding(node, "height")) h = ResolveDouble(node, "height", scope, h ?? 0);

            if (w is > 0 && double.IsFinite(w.Value)) sb.Append("width:").Append(FmtPx(w.Value)).Append(';');
            if (h is > 0 && double.IsFinite(h.Value)) sb.Append("height:").Append(FmtPx(h.Value)).Append(';');
            if (!suppressMinWidth && mw is >= 0 && double.IsFinite(mw.Value)) sb.Append("min-width:").Append(FmtPx(mw.Value)).Append(';');
            if (mh is >= 0 && double.IsFinite(mh.Value)) sb.Append("min-height:").Append(FmtPx(mh.Value)).Append(';');
            if (xw is > 0 && double.IsFinite(xw.Value)) sb.Append("max-width:").Append(FmtPx(xw.Value)).Append(';');
            if (xh is > 0 && double.IsFinite(xh.Value)) sb.Append("max-height:").Append(FmtPx(xh.Value)).Append(';');
        }

        if (includePadding)
        {
            var pad = ResolvePaddingCss(node, null);
            if (pad.Length > 0) sb.Append(pad);
        }

        var margin = s?.Margin != null
            ? FormatThicknessString(s.Margin)
            : (node.Props != null && node.Props.TryGetValue("margin", out var mel) ? FormatThicknessElement(mel) : "");
        if (margin.Length > 0) sb.Append("margin:").Append(margin).Append(';');

        if (includeGap && s?.Gap is { } g && double.IsFinite(g))
            sb.Append("gap:").Append(FmtPx(g)).Append(';');

        if (s?.CornerRadius is { } cr && double.IsFinite(cr))
            sb.Append("border-radius:").Append(FmtPx(Math.Clamp(cr, 0, 999))).Append(';');
        else if (TryGetDouble(node, "cornerRadius", out var pcr) && pcr > 0)
            sb.Append("border-radius:").Append(FmtPx(Math.Clamp(pcr, 0, 999))).Append(';');

        string? bg = null;
        if (TryGetBinding(node, "background", out var bgB) && bgB != null)
            bg = _model.EvaluateV2String(bgB, "", scope);
        else if (TryGetBinding(node, "style.background", out var sbgB) && sbgB != null)
            bg = _model.EvaluateV2String(sbgB, "", scope);
        if (string.IsNullOrEmpty(bg))
            bg = s?.Background ?? (node.Props != null && node.Props.TryGetValue("background", out var bgEl) ? FormatJson(bgEl) : null);
        if (!string.IsNullOrEmpty(bg))
            sb.Append("background:").Append(ResolveColorCss(bg)).Append(';');

        if (s?.Color is { Length: > 0 } fg)
            sb.Append("color:").Append(ResolveColorCss(fg)).Append(';');

        var borderWidth = s?.BorderWidth ?? (TryGetDouble(node, "borderWidth", out var pbw) ? pbw : 0);
        string? borderColor = null;
        if (TryGetBinding(node, "borderColor", out var bcB) && bcB != null)
            borderColor = _model.EvaluateV2String(bcB, "", scope);
        else if (TryGetBinding(node, "style.borderColor", out var sbcB) && sbcB != null)
            borderColor = _model.EvaluateV2String(sbcB, "", scope);
        if (string.IsNullOrEmpty(borderColor))
            borderColor = s?.BorderColor ?? (node.Props != null && node.Props.TryGetValue("borderColor", out var bcEl) ? FormatJson(bcEl) : null);
        if (borderWidth > 0 && !string.IsNullOrEmpty(borderColor))
            sb.Append("border:").Append(FmtPx(Math.Clamp(borderWidth, 0, 24))).Append(" solid ").Append(ResolveColorCss(borderColor)).Append(';');

        if (s?.Shadow is { Length: > 0 } sh)
        {
            var shCss = sh.ToLowerInvariant() switch
            {
                "none" => "none",
                "sm" => "var(--shadow-control)",
                "surface" => "var(--shadow-settings)",
                "card" => "var(--shadow-card)",
                _ => ""
            };
            if (shCss.Length > 0) sb.Append("box-shadow:").Append(shCss).Append(';');
        }

        double? op = s?.Opacity;
        if (TryGetBinding(node, "style.opacity", out var opBind) && opBind != null)
            op = _model.EvaluateV2Double(opBind, op ?? 1.0, scope);
        if (op is { } opVal && double.IsFinite(opVal))
            sb.Append("opacity:").Append(FmtNum(Math.Clamp(opVal, 0, 1))).Append(';');

        if (s?.ZIndex is { } zi)
            sb.Append("z-index:").Append(zi.ToString(CultureInfo.InvariantCulture)).Append(';');
        if (s?.ClipToBounds == true)
            sb.Append("overflow:hidden;");
        if (s?.Cursor is { Length: > 0 } cur)
        {
            var curCss = cur.ToLowerInvariant() switch
            {
                "hand" or "pointer" => "pointer",
                "cross" or "crosshair" => "crosshair",
                "text" => "text",
                "ew" => "ew-resize",
                "ns" => "ns-resize",
                _ => "default"
            };
            sb.Append("cursor:").Append(curCss).Append(';');
        }

        if (s?.FontSize is { } sfs && sfs > 0)
            sb.Append("font-size:").Append(FmtPx(Math.Clamp(sfs, 8, 96))).Append(';');
        if (s?.FontWeight is { Length: > 0 } fw)
            sb.Append("font-weight:").Append(MapFontWeightCss(fw)).Append(';');
        if (s?.FontFamily is { Length: > 0 } ff)
            sb.Append("font-family:").Append(ff).Append(';');
        if (s?.TextAlign is { Length: > 0 } ta)
            sb.Append("text-align:").Append(MapTextAlignCss(ta)).Append(';');

        sb.Append(BuildFlexHintCss(node));
        return sb.ToString();
    }

    private static string BuildFlexHintCss(PluginUiV2Node node)
    {
        var s = node.Style;
        var sb = new StringBuilder();
        var type = (node.Type ?? "").ToLowerInvariant();
        var grow = s?.FlexGrow ?? (TryGetDouble(node, "flexGrow", out var pfg) ? pfg : (double?)null);
        var shrink = s?.FlexShrink;
        var basis = s?.FlexBasis;

        if (grow is > 0)
            sb.Append("flex:").Append(FmtNum(grow.Value)).Append(' ').Append(FmtNum(shrink ?? 1)).Append(' ').Append(NormalizeFlexBasis(basis ?? "0")).Append(';').Append("min-width:0;");
        else if (shrink is not null)
            sb.Append("flex-shrink:").Append(FmtNum(shrink.Value)).Append(';');
        else if (type is "button" or "badge" or "chip" or "icon" or "progress")
            sb.Append("flex-shrink:0;");

        if (grow is not > 0 && !string.IsNullOrEmpty(basis))
            sb.Append("flex-basis:").Append(NormalizeFlexBasis(basis)).Append(';');

        if (s?.AlignSelf is { Length: > 0 } als)
            sb.Append(MapAlignSelfCss(als));

        return sb.ToString();
    }

    private static string NormalizeFlexBasis(string raw)
    {
        raw = raw.Trim();
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            return n == 0 ? "0" : FmtPx(n);
        return raw;
    }

    private static string ResolvePaddingCss(PluginUiV2Node node, string? defaultCss)
    {
        if (node.Style?.Padding != null)
        {
            var p = FormatThicknessString(node.Style.Padding);
            if (p.Length > 0) return $"padding:{p};";
        }
        if (node.Props != null && node.Props.TryGetValue("padding", out var el))
        {
            var p = FormatThicknessElement(el);
            if (p.Length > 0) return $"padding:{p};";
        }
        return !string.IsNullOrEmpty(defaultCss) ? $"padding:{defaultCss};" : "";
    }

    private static string FormatThicknessProp(PluginUiV2Node node, string key, string fallback)
    {
        if (node.Props != null && node.Props.TryGetValue(key, out var el))
        {
            var formatted = FormatThicknessElement(el);
            if (formatted.Length > 0) return formatted;
        }
        return fallback;
    }

    private static string FormatThicknessElement(JsonElement el)
    {
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var n))
            return FmtPx(n);
        if (el.ValueKind == JsonValueKind.String)
            return FormatThicknessString(el.GetString());
        return "";
    }

    // Converts Avalonia Thickness ("all", "h,v", "left,top,right,bottom") to CSS ("allpx", "vpx hpx", "toppx rightpx bottompx leftpx").
    private static string FormatThicknessString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var parts = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var nums = parts.Select(p => double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0).ToArray();
        return nums.Length switch
        {
            1 => FmtPx(nums[0]),
            2 => $"{FmtPx(nums[1])} {FmtPx(nums[0])}",
            4 => $"{FmtPx(nums[1])} {FmtPx(nums[2])} {FmtPx(nums[3])} {FmtPx(nums[0])}",
            _ => ""
        };
    }

    private static string[] SplitTracks(string raw)
        => raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string ParseGridTemplate(string raw)
        => string.Join(" ", SplitTracks(raw).Select(ParseTrackSpec));

    private static string ParseTrackSpec(string spec)
    {
        spec = spec.Trim();
        if (spec.Length == 0) return "minmax(0, 1fr)";
        if (spec.Equals("Auto", StringComparison.OrdinalIgnoreCase)) return "auto";
        if (spec.EndsWith('*'))
        {
            var num = spec[..^1].Trim();
            var w = string.IsNullOrEmpty(num) ? 1 : (double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 1);
            return $"minmax(0, {FmtNum(w)}fr)";
        }
        if (spec.EndsWith("fr", StringComparison.OrdinalIgnoreCase))
        {
            var num = spec[..^2].Trim();
            var w = double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 ? d : 1;
            return $"minmax(0, {FmtNum(w)}fr)";
        }
        if (spec.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            return spec;
        if (double.TryParse(spec, NumberStyles.Float, CultureInfo.InvariantCulture, out var px))
            return FmtPx(Math.Max(0, px));
        return "minmax(0, 1fr)";
    }

    private static string MapJustifyCss(string v) => v.ToLowerInvariant() switch
    {
        "center" => "justify-content:center;",
        "end" or "right" => "justify-content:flex-end;",
        "between" or "space-between" or "spacebetween" => "justify-content:space-between;",
        "around" or "space-around" or "spacearound" => "justify-content:space-around;",
        "evenly" or "space-evenly" or "spaceevenly" => "justify-content:space-evenly;",
        _ => "justify-content:flex-start;"
    };

    private static string MapAlignItemsCss(string v) => v.ToLowerInvariant() switch
    {
        "start" or "top" or "left" => "align-items:flex-start;",
        "center" => "align-items:center;",
        "end" or "bottom" or "right" => "align-items:flex-end;",
        _ => "align-items:stretch;"
    };

    private static string MapAlignSelfCss(string v) => v.ToLowerInvariant() switch
    {
        "start" or "top" or "left" => "align-self:flex-start;",
        "center" => "align-self:center;",
        "end" or "bottom" or "right" => "align-self:flex-end;",
        _ => "align-self:stretch;"
    };

    private static string MapJustifySelfCss(string v) => v.ToLowerInvariant() switch
    {
        "left" or "start" => "align-items:flex-start;",
        "center" => "align-items:center;",
        "right" or "end" => "align-items:flex-end;",
        _ => "align-items:stretch;"
    };

    private static string MapFontWeightCss(string v) => v.ToLowerInvariant() switch
    {
        "bold" => "700",
        "semibold" => "600",
        "medium" => "500",
        "light" => "300",
        _ => "400"
    };

    private static string MapTextAlignCss(string v) => v.ToLowerInvariant() switch
    {
        "center" => "center",
        "right" or "end" => "right",
        _ => "left"
    };

    private static string ResolveToneCssVar(string? tone) => (tone ?? "").ToLowerInvariant() switch
    {
        "accent" => "var(--accent)",
        "success" => "var(--success)",
        "warning" => "var(--warning)",
        "danger" or "error" => "var(--danger)",
        "muted" => "var(--text-muted)",
        _ => "var(--text-primary)"
    };

    private static string ResolveToneHex(string? tone) => (tone ?? "").ToLowerInvariant() switch
    {
        "accent" => ThemeStylesheet.IsDark ? "#60A5FA" : "#2463D4",
        "success" => ThemeStylesheet.IsDark ? "#34D399" : "#23784D",
        "warning" => ThemeStylesheet.IsDark ? "#FBBF24" : "#946200",
        "danger" or "error" => ThemeStylesheet.IsDark ? "#F87171" : "#BF3B43",
        "muted" => ThemeStylesheet.IsDark ? "#9CA3AF" : "#59606B",
        _ => ThemeStylesheet.IsDark ? "#D1D5DB" : "#4A505A"
    };

    private static string ResolveColorHexFallback(string raw)
    {
        if (raw.StartsWith('#')) return raw;
        return raw switch
        {
            "AccentBrush" => ResolveToneHex("accent"),
            "SuccessBrush" => ResolveToneHex("success"),
            "WarningBrush" => ResolveToneHex("warning"),
            "DangerBrush" => ResolveToneHex("danger"),
            "TextMutedBrush" => ResolveToneHex("muted"),
            "TextSecondaryBrush" => ThemeStylesheet.IsDark ? "#D1D5DB" : "#4A505A",
            _ => ThemeStylesheet.IsDark ? "#F3F4F6" : "#1D1D1F"
        };
    }

    private static string ResolveColorCss(string raw)
    {
        raw = raw.Trim();
        if (string.Equals(raw, "transparent", StringComparison.OrdinalIgnoreCase)) return "transparent";
        if (raw.StartsWith("var(", StringComparison.OrdinalIgnoreCase) || raw.StartsWith("rgb", StringComparison.OrdinalIgnoreCase))
            return raw;
        if (raw.StartsWith('#'))
        {
            // Avalonia uses #AARRGGBB; convert 8-digit hex to CSS rgba().
            if (raw.Length == 9 &&
                byte.TryParse(raw.AsSpan(1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var a) &&
                byte.TryParse(raw.AsSpan(3, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
                byte.TryParse(raw.AsSpan(5, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
                byte.TryParse(raw.AsSpan(7, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                return $"rgba({r},{g},{b},{(a / 255.0).ToString("0.###", CultureInfo.InvariantCulture)})";
            }
            return raw;
        }
        return raw switch
        {
            "WorkspaceContentBrush" => "var(--workspace-content-bg)",
            "WorkspaceSurfaceBrush" => "var(--workspace-surface-bg)",
            "WorkspaceDividerBrush" => "var(--workspace-divider)",
            "SurfaceMutedBrush" => "var(--surface-muted)",
            "SurfaceElevatedBrush" => "var(--surface-elevated)",
            "DialogContentBrush" => "var(--dialog-content-bg)",
            "DialogGroupBrush" => "var(--dialog-group-bg)",
            "DialogDividerBrush" => "var(--dialog-divider)",
            "InteractionSelectedBrush" => "var(--interaction-selected)",
            "InteractionHoverBrush" => "var(--interaction-hover)",
            "InteractionPressedBrush" => "var(--interaction-pressed)",
            "TextPrimaryBrush" => "var(--text-primary)",
            "TextSecondaryBrush" => "var(--text-secondary)",
            "TextMutedBrush" => "var(--text-muted)",
            "TextSubtleBrush" => "var(--text-subtle)",
            "AccentBrush" => "var(--accent)",
            "SuccessBrush" => "var(--success)",
            "WarningBrush" => "var(--warning)",
            "DangerBrush" => "var(--danger)",
            "GitSuccessBgBrush" => "var(--git-success-bg)",
            "GitWarningBgBrush" => "var(--git-warning-bg)",
            "GitDangerBgBrush" => "var(--git-danger-bg)",
            "ColorBorderSubtle" => "var(--border-color)",
            _ => raw
        };
    }

    private static (string Bg, string Fg, bool HasBorder) ResolveSoftBadgeColors(string? tone, string variant)
    {
        if (variant == "overlay")
        {
            var isAccent = string.Equals(tone, "accent", StringComparison.OrdinalIgnoreCase);
            return (isAccent ? "rgba(0,114,245,0.84)" : "rgba(24,24,28,0.72)", "#FFFFFF", false);
        }
        if (variant == "chip")
            return ("var(--surface-muted)", "var(--text-secondary)", false);

        return (tone ?? "neutral").ToLowerInvariant() switch
        {
            "accent" => ("var(--interaction-selected)", "var(--accent)", false),
            "success" => ("var(--git-success-bg)", "var(--success)", false),
            "warning" => ("var(--git-warning-bg)", "var(--warning)", false),
            "danger" or "error" => ("var(--git-danger-bg)", "var(--danger)", false),
            _ => ("var(--surface-muted)", "var(--text-muted)", true)
        };
    }

    private static string AppendStyle(StyleValue baseStyle, string? extraCss)
        => AppendStyle(baseStyle.Text, extraCss);

    private static string AppendStyle(string? baseCss, string? extraCss)
    {
        if (string.IsNullOrEmpty(extraCss)) return baseCss ?? "";
        if (string.IsNullOrEmpty(baseCss)) return extraCss;
        return baseCss.EndsWith(';') ? baseCss + extraCss : baseCss + ";" + extraCss;
    }

    private static string FmtPx(double value) => $"{FmtNum(value)}px";

    private static string FmtNum(double value)
        => double.IsFinite(value) ? value.ToString("0.##", CultureInfo.InvariantCulture) : "0";

    private static double NormalizeFraction(double value, bool asPercent)
        => Math.Clamp(asPercent ? value / 100.0 : value, 0.0, 1.0);

    private static Point ToLocalPoint(Element? el, Point windowPos)
    {
        if (el != null)
        {
            var r = el.GetBoundingClientRect();
            if (r.Width > 0 || r.Height > 0 || r.X != 0 || r.Y != 0)
                return new Point(windowPos.X - r.X, windowPos.Y - r.Y);
        }
        return windowPos;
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

    // ── JSON Property & AOT-safe Helpers ─────────────────────────────────────

    private static string GetString(PluginUiV2Node node, string prop, string fallback = "")
        => node.Props != null && node.Props.TryGetValue(prop, out var el) ? FormatJson(el) : fallback;

    private static string? GetJsonString(JsonElement obj, string key)
        => obj.TryGetProperty(key, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool? TryGetBool(PluginUiV2Node node, string key)
        => node.Props != null && node.Props.TryGetValue(key, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : null;

    private static bool GetBool(PluginUiV2Node node, string prop, bool fallback)
        => node.Props != null && node.Props.TryGetValue(prop, out var el) && el.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? el.GetBoolean()
            : fallback;

    private static double GetDouble(PluginUiV2Node node, string prop, double fallback)
        => TryGetDouble(node, prop, out var d) ? d : fallback;

    private static bool TryGetDouble(PluginUiV2Node node, string prop, out double value)
    {
        value = 0;
        return node.Props != null && node.Props.TryGetValue(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value);
    }

    private static bool TryGetInt(PluginUiV2Node node, string prop, out int value)
    {
        value = 0;
        return node.Props != null && node.Props.TryGetValue(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value);
    }

    private static string[] GetStringArray(PluginUiV2Node node, string key)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<string>();
        foreach (var x in el.EnumerateArray())
            if (x.ValueKind == JsonValueKind.String)
                list.Add(x.GetString() ?? "");
        return list.ToArray();
    }

    private static double[] GetDoubleArray(PluginUiV2Node node, string key)
    {
        if (node.Props == null || !node.Props.TryGetValue(key, out var el) || el.ValueKind != JsonValueKind.Array)
            return [];
        var list = new List<double>();
        foreach (var item in el.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var d))
                list.Add(d);
        return list.ToArray();
    }

    private static string FormatJson(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString() ?? "",
        JsonValueKind.Number => el.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => el.GetRawText()
    };

    private static JsonElement ToJsonElement(bool v)
        => JsonSerializer.SerializeToElement(v, PluginJsonContext.Default.Boolean);

    private static JsonElement ToJsonElement(int v)
        => JsonSerializer.SerializeToElement(v, PluginJsonContext.Default.Int32);

    private static JsonElement ToJsonElement(double v)
        => JsonSerializer.SerializeToElement(double.IsFinite(v) ? v : 0, PluginJsonContext.Default.Double);

    private static JsonElement ToJsonElement(string v)
        => JsonSerializer.SerializeToElement(v ?? "", PluginJsonContext.Default.String);

    private static JsonElement ToJsonElement(string[] values)
        => JsonSerializer.SerializeToElement(values, PluginJsonContext.Default.StringArray);

    private sealed class DisposableAction(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch { }

        foreach (var t in _inputDebounceTimers.Values) t.Stop();
        _inputDebounceTimers.Clear();
        foreach (var t in _copyResetTimers.Values) t.Stop();
        _copyResetTimers.Clear();

        _renderCycleScope?.Dispose();
        _renderCycleScope = null;
        _rootScope.Dispose();
        _registry.Clear();
        _aspectGroups.Clear();
        _localTabs.Clear();
        _localExpanders.Clear();
        _localCollapsedGroups.Clear();
        _localSplitRatios.Clear();
        _listLocalStates.Clear();
        _tableStates.Clear();
        _selectTriggerRefs.Clear();
        _colorTriggerRefs.Clear();
        _scrollControllers.Clear();
        _scrollLoadMoreArmed.Clear();
        _copiedCodeKeys.Clear();
        _lastSelectedListIds.Clear();
        _localSliderValues.Clear();
        _nodeFocusRefs.Clear();
        foreach (var canvas in _liveCanvases.Values)
            canvas.Dispose();
        _liveCanvases.Clear();
        _usedCanvasKeys.Clear();
        _hoveredBoxKey = null;
        _activeContextMenu = null;
        _bitmapCache.Dispose();
        _disposeCts.Dispose();
    }
}
