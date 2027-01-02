using Avalonia.Platform.Storage;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
#if !WINDOWS
using MacExplorer.AwAUI.Platform.MacOS;
#endif
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.AwAUI.Views.Dialogs;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Toggleable macOS vertical tab rail matching Controls/VerticalTabBar.axaml,
/// Assets/VerticalTabBarStyles.axaml, and Assets/VerticalTabBarButtonStyles.axaml:
/// - 228px expanded width / 60px collapsed rail width
/// - 40px header row with traffic-light safe padding and collapse/horizontal toggle
/// - Solid colored collapsible tab group header pills (28px height, 7px radius) +
///   3px left group accent lines with rounded outer ends
/// - 34px tab cards (8px radius, VerticalTabActiveShadow when selected)
/// - 16px location icon, 13px title, hover/active 20x20 close button
/// - Dedicated "+ 新建页签" row above bottom utility bar
/// - Green update capsule (vertical-tab-utility.update-available) when UpdateVersion or ShowUpdateBadge is set
/// </summary>
public sealed class VerticalTabBar : global::AwAUI.UI.Component
{
    public const float ExpandedWidth = (float)VerticalTabBarPreferences.DefaultExpandedWidth;
    public const float CollapsedWidth = (float)VerticalTabBarPreferences.CollapsedWidth;
    public const float MinRailWidth = (float)VerticalTabBarPreferences.MinExpandedWidth;
    public const float MaxRailWidth = (float)VerticalTabBarPreferences.MaxExpandedWidth;
    private const double DoubleClickThresholdMs = 400.0;
    private const float DoubleClickMaxDeltaPx = 6f;

    public IReadOnlyList<ChromiumTabItem> Tabs { get; set; } = [];
    public IReadOnlyList<TabGroupInfo>? Groups { get; set; }
    public string? UpdateVersion { get; set; }
    public bool ShowUpdateBadge { get; set; }
    public string? UpdateBadgeText { get; set; }
    public bool IsCollapsed { get; set; }
    public bool IsPinned { get; set; } = true;
    public float RailWidth { get; set; } = ExpandedWidth;
    public bool HasWallpaper { get; set; }
    public Action<int>? OnSelect { get; set; }
    public Action<int>? OnClose { get; set; }
    public Action? OnNewTab { get; set; }
    public Action? OnToggleHorizontal { get; set; }
    public Action? OnTogglePinned { get; set; }
    public Action<float>? OnWidthChanged { get; set; }
    public Action? OnToggleCopilot { get; set; }
    public Action? OnOpenUpdate { get; set; }
    public Func<bool, Node>? WindowControls { get; set; }
    public Action? OnDragWindow { get; set; }
    public Action? OnDoubleClickTitleBar { get; set; }
    public Action<global::AwAUI.Point>? OnBlankContextMenu { get; set; }
    public Action<int, global::AwAUI.Point>? OnTabContextMenu { get; set; }
    public Action<string>? OnToggleGroup { get; set; }
    public Action<string>? OnGroupToggleCollapse { get; set; }
    public Action<string, global::AwAUI.Point>? OnGroupContextMenu { get; set; }

    private int _dropHoverTabIndex = -1;
    private bool _isHoverExpanded;
    private bool _suppressHoverUntilExit;
    private bool _resizing;
    private long _resizePointerId = -1L;
    private float _resizeStartX;
    private float _resizeStartWidth;
    private float? _dragWidth;
    private bool _resizeMoved;
    private long _lastHandleDownTimestamp;
    private float _lastHandleDownX;
    private readonly Action<bool> _themeChanged;
    private Action<bool>? _dragStateChangedHandler;
    private readonly FileDragService.HoverOpenScheduler _tabHoverSwitch = new(FileDragService.HoverOpenDelayMs);
    private readonly TabGroupSlideController _groupMotion;
    private static bool _stylesRegistered;

    internal Func<long>? TimestampProvider { get; set; }
    internal bool IsHoverExpanded => _isHoverExpanded;
    internal bool IsResizing => _resizing;
    internal float EffectiveRailWidth => CurrentExpandedWidth;

    private float CurrentExpandedWidth => _dragWidth ?? ClampRailWidth(RailWidth);

    public static float ClampRailWidth(float width)
        => (float)VerticalTabBarPreferences.ClampWidth(width);

    internal Node BuildTree() => Build();
    internal bool PropsEqualForTest(VerticalTabBar next) => PropsEqual(next);
    internal void AdoptPropsForTest(VerticalTabBar next) => AdoptProps(next);

    public VerticalTabBar()
    {
        EnsureStyles();
        _themeChanged = _ => Invalidate();
        _groupMotion = new TabGroupSlideController(Invalidate, () => IsMounted);
    }

    internal static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.vtab-card:hover {
  background: var(--interaction-hover);
}
.vtab-close-btn {
  opacity: 0;
  pointer-events: none;
  transition: opacity 110ms ease;
}
.vtab-card:hover .vtab-close-btn,
.vtab-card:focus-within .vtab-close-btn,
.vtab-close-btn.visible {
  opacity: 1;
  pointer-events: auto;
}
.vtab-resize-handle {
  position: absolute;
  top: 0;
  right: 0;
  bottom: 0;
  width: 6px;
  cursor: col-resize;
  background: transparent;
  z-index: 25;
}
""", "macexplorer.vertical-tab-bar");
    }

    public double GetGroupExpansion(string groupId) => _groupMotion.GetExpansion(groupId);
    public bool IsGroupAnimating(string groupId) => _groupMotion.IsAnimating(groupId);

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is VerticalTabBar;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not VerticalTabBar next) return false;
        return IsCollapsed == next.IsCollapsed
            && IsPinned == next.IsPinned
            && MathF.Abs(ClampRailWidth(RailWidth) - ClampRailWidth(next.RailWidth)) < 0.5f
            && HasWallpaper == next.HasWallpaper
            && ShowUpdateBadge == next.ShowUpdateBadge
            && ReferenceEquals(WindowControls, next.WindowControls)
            && (OnToggleHorizontal != null) == (next.OnToggleHorizontal != null)
            && (OnTogglePinned != null) == (next.OnTogglePinned != null)
            && (OnToggleCopilot != null) == (next.OnToggleCopilot != null)
            && (OnOpenUpdate != null) == (next.OnOpenUpdate != null)
            && (OnNewTab != null) == (next.OnNewTab != null)
            && string.Equals(UpdateVersion, next.UpdateVersion, StringComparison.Ordinal)
            && string.Equals(UpdateBadgeText, next.UpdateBadgeText, StringComparison.Ordinal)
            && TabsEqual(Tabs, next.Tabs)
            && GroupsEqual(Groups, next.Groups);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not VerticalTabBar next) return;
        var needsRender = !PropsEqual(next);

        OnSelect = next.OnSelect;
        OnClose = next.OnClose;
        OnNewTab = next.OnNewTab;
        OnToggleHorizontal = next.OnToggleHorizontal;
        OnTogglePinned = next.OnTogglePinned;
        OnWidthChanged = next.OnWidthChanged;
        OnToggleCopilot = next.OnToggleCopilot;
        OnOpenUpdate = next.OnOpenUpdate;
        WindowControls = next.WindowControls;
        OnDragWindow = next.OnDragWindow;
        OnDoubleClickTitleBar = next.OnDoubleClickTitleBar;
        OnBlankContextMenu = next.OnBlankContextMenu;
        OnTabContextMenu = next.OnTabContextMenu;
        OnToggleGroup = next.OnToggleGroup;
        OnGroupToggleCollapse = next.OnGroupToggleCollapse;
        OnGroupContextMenu = next.OnGroupContextMenu;

        if (!needsRender) return;

        var wasPinned = IsPinned;
        IsCollapsed = next.IsCollapsed;
        IsPinned = next.IsPinned;
        RailWidth = next.RailWidth;
        HasWallpaper = next.HasWallpaper;
        ShowUpdateBadge = next.ShowUpdateBadge;
        UpdateVersion = next.UpdateVersion;
        UpdateBadgeText = next.UpdateBadgeText;
        Tabs = next.Tabs;
        Groups = next.Groups;

        if (!wasPinned && IsPinned)
        {
            _isHoverExpanded = false;
            _suppressHoverUntilExit = false;
        }
        else if (wasPinned && !IsPinned)
        {
            _isHoverExpanded = false;
        }

        if (IsCollapsed)
        {
            _isHoverExpanded = false;
            if (_resizing)
                EndResize(commit: false);
        }
        else if (!_resizing)
        {
            _dragWidth = null;
        }

        if (_dropHoverTabIndex >= Tabs.Count)
        {
            _dropHoverTabIndex = -1;
            _tabHoverSwitch.Cancel();
        }
        SyncGroupAnimations(BuildGroupLookup());
        if (IsMounted) Invalidate();
    }

    private static bool TabsEqual(IReadOnlyList<ChromiumTabItem>? a, IReadOnlyList<ChromiumTabItem>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static bool GroupsEqual(IReadOnlyList<TabGroupInfo>? a, IReadOnlyList<TabGroupInfo>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return a == null && b == null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private Dictionary<string, TabGroupInfo> BuildGroupLookup()
    {
        var dict = new Dictionary<string, TabGroupInfo>(StringComparer.Ordinal);
        if (Groups != null)
        {
            foreach (var g in Groups)
                dict[g.Id] = g;
        }
        foreach (var t in Tabs)
        {
            if (string.IsNullOrEmpty(t.GroupId) && !t.IsGroupHeader) continue;
            var gid = !string.IsNullOrEmpty(t.GroupId) ? t.GroupId : t.Id;
            if (dict.ContainsKey(gid)) continue;
            dict[gid] = new TabGroupInfo(
                gid,
                !string.IsNullOrEmpty(t.GroupName) ? t.GroupName : (t.IsGroupHeader ? t.Title : gid),
                t.GroupColor ?? t.GroupLineColorHex ?? "#286BF5",
                t.GroupCollapsed);
        }
        return dict;
    }

    protected override void OnMount()
    {
        base.OnMount();
        ThemeStylesheet.Changed += _themeChanged;
        _dragStateChangedHandler = active =>
        {
            if (!active)
            {
                _tabHoverSwitch.Cancel();
                if (_dropHoverTabIndex >= 0)
                {
                    _dropHoverTabIndex = -1;
                    if (IsMounted) Invalidate();
                }
            }
        };
        FileDragService.DragStateChanged += _dragStateChangedHandler;
    }

    protected override void OnUnmount()
    {
        ThemeStylesheet.Changed -= _themeChanged;
        if (_dragStateChangedHandler != null)
        {
            FileDragService.DragStateChanged -= _dragStateChangedHandler;
            _dragStateChangedHandler = null;
        }
        _resizing = false;
        _resizePointerId = -1L;
        _dragWidth = null;
        _resizeMoved = false;
        _lastHandleDownTimestamp = 0;
        _tabHoverSwitch.Dispose();
        _groupMotion.Dispose();
        base.OnUnmount();
    }

    private long GetTimestamp() => TimestampProvider?.Invoke() ?? Stopwatch.GetTimestamp();

    private void RequestInvalidate()
    {
        if (IsMounted) Invalidate();
    }

    private void HandleTogglePinned()
    {
        if (IsPinned)
        {
            _isHoverExpanded = false;
            _suppressHoverUntilExit = true;
            if (_resizing)
                EndResize(commit: false);
        }
        else
        {
            _isHoverExpanded = false;
            _suppressHoverUntilExit = false;
        }
        OnTogglePinned?.Invoke();
        RequestInvalidate();
    }

    private void HandleHoverEnter()
    {
        if (IsPinned || IsCollapsed || _suppressHoverUntilExit)
            return;
        if (!_isHoverExpanded)
        {
            _isHoverExpanded = true;
            RequestInvalidate();
        }
    }

    private void HandleHoverLeave()
    {
        _suppressHoverUntilExit = false;
        if (IsPinned || _resizing)
            return;
        if (_isHoverExpanded)
        {
            _isHoverExpanded = false;
            RequestInvalidate();
        }
    }

    private void HandleResizeHandlePointerDown(long pointerId, float clientX)
    {
        var now = GetTimestamp();
        var elapsedMs = _lastHandleDownTimestamp > 0
            ? Stopwatch.GetElapsedTime(_lastHandleDownTimestamp, now).TotalMilliseconds
            : double.MaxValue;

        if (elapsedMs >= 0
            && elapsedMs <= DoubleClickThresholdMs
            && MathF.Abs(clientX - _lastHandleDownX) <= DoubleClickMaxDeltaPx)
        {
            _lastHandleDownTimestamp = 0;
            ResetWidthToDefault();
            return;
        }

        _lastHandleDownTimestamp = now;
        _lastHandleDownX = clientX;
        _resizing = true;
        _resizePointerId = pointerId;
        _resizeStartX = clientX;
        _resizeStartWidth = CurrentExpandedWidth;
        _dragWidth = _resizeStartWidth;
        _resizeMoved = false;
        RequestInvalidate();
    }

    private void UpdateResize(float clientX)
    {
        if (!_resizing) return;
        var delta = clientX - _resizeStartX;
        if (MathF.Abs(delta) >= 0.5f)
        {
            _resizeMoved = true;
            _lastHandleDownTimestamp = 0;
        }

        var next = ClampRailWidth(_resizeStartWidth + delta);
        if (_dragWidth.HasValue && MathF.Abs(_dragWidth.Value - next) < 0.5f)
            return;

        _dragWidth = next;
        RequestInvalidate();
    }

    private void EndResize(bool commit)
    {
        if (!_resizing) return;
        var finalWidth = ClampRailWidth(_dragWidth ?? _resizeStartWidth);
        var startWidth = _resizeStartWidth;
        _resizing = false;
        _resizePointerId = -1L;
        _dragWidth = null;
        _resizeMoved = false;

        if (commit && MathF.Abs(finalWidth - startWidth) >= 0.5f)
        {
            RailWidth = finalWidth;
            OnWidthChanged?.Invoke(finalWidth);
        }

        RequestInvalidate();
    }

    private void ResetWidthToDefault()
    {
        var prevWidth = CurrentExpandedWidth;
        _resizing = false;
        _resizePointerId = -1L;
        _dragWidth = null;
        _resizeMoved = false;
        RailWidth = ExpandedWidth;
        if (MathF.Abs(prevWidth - ExpandedWidth) >= 0.5f)
            OnWidthChanged?.Invoke(ExpandedWidth);
        RequestInvalidate();
    }

    private static string Loc(string key, string fallback)
    {
        var text = LocalizationText.Get(key);
        return string.IsNullOrWhiteSpace(text) || string.Equals(text, key, StringComparison.Ordinal)
            ? fallback
            : text;
    }

    private static bool IsBlankAreaDoubleClick(int clickCount)
    {
        if (clickCount >= 2)
            return true;
#if !WINDOWS
        try
        {
            if (MacWindowChromeBridge.TryIsCurrentMouseDoubleClick() == true)
                return true;
        }
        catch
        {
        }
#endif
        return false;
    }

    private bool HandleBlankAreaPointerDown(PointerButtons button, int clickCount, global::AwAUI.Point position)
    {
        if (button == PointerButtons.Right)
        {
            if (OnBlankContextMenu == null)
                return false;
            OnBlankContextMenu.Invoke(position);
            return true;
        }

        if (button != PointerButtons.Left)
            return false;

        if (IsBlankAreaDoubleClick(clickCount))
        {
            if (OnDoubleClickTitleBar != null)
                OnDoubleClickTitleBar.Invoke();
            else
                AwHostBridge.MainWindow?.ToggleMaximize();
        }
        else
        {
            if (OnDragWindow != null)
                OnDragWindow.Invoke();
            else
                AwHostBridge.MainWindow?.BeginDragMove();
        }
        return true;
    }

    private void SyncGroupAnimations(Dictionary<string, TabGroupInfo> groupLookup)
    {
        var currentStates = new Dictionary<string, bool>(groupLookup.Count, StringComparer.Ordinal);
        foreach (var kv in groupLookup)
            currentStates[kv.Key] = kv.Value.IsCollapsed;
        _groupMotion.Sync(currentStates);
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var overlayExpanded = !IsPinned && _isHoverExpanded && !IsCollapsed;
        var collapsed = IsCollapsed || (!IsPinned && !_isHoverExpanded);
        var expandedW = CurrentExpandedWidth;
        var railW = collapsed ? CollapsedWidth : expandedW;
        var surfaceBg = HasWallpaper
            ? (dark ? "rgba(32,35,41,0.68)" : "rgba(247,247,248,0.68)")
            : "var(--titlebar-bg)";
        var backdrop = HasWallpaper || overlayExpanded ? "backdrop-filter:blur(20px);" : "";
        var widthTransition = _resizing
            ? "transition:none;"
            : "transition:width 160ms cubic-bezier(0.16, 1, 0.3, 1);";
        var railStyle = !IsPinned
            ? $"position:relative;z-index:1;width:100%;height:100%;display:flex;flex-direction:column;background:{surfaceBg};{backdrop}border-right:1px solid var(--workspace-divider);min-height:0;overflow:hidden;"
            : $"position:relative;width:{railW:0.#}px;min-width:{railW:0.#}px;display:flex;flex-direction:column;background:{surfaceBg};{backdrop}border-right:1px solid var(--workspace-divider);min-height:0;overflow:hidden;{widthTransition}";

        var rail = new Div
        {
            Class = _resizing ? "vtab-rail resizing" : "vtab-rail",
            Style = railStyle,
            OnPointerDown = !_resizing ? e =>
            {
                if (HandleBlankAreaPointerDown(e.Button, e.ClickCount, e.Position))
                    e.StopPropagation();
            } : null,
            OnPointerEnter = !IsPinned ? _ => HandleHoverEnter() : null,
            OnPointerLeave = !IsPinned ? _ => HandleHoverLeave() : null,
            OnPointerMove = _resizing ? e =>
            {
                if (TryHandleActiveResizeMove(e.PointerId, e.Buttons, e.Position.X))
                    e.StopPropagation();
            } : null,
            OnPointerUp = _resizing ? e =>
            {
                if (TryHandleActiveResizeUp(e.PointerId))
                    e.StopPropagation();
            } : null,
            OnPointerCancel = _resizing ? _ => EndResize(commit: false) : null
        };

        // Row 0: 40px header matching VerticalTabBar.axaml (window controls + draggable blank area + header actions, no title label)
        var hasWindowControls = WindowControls != null;
        var hdr = new Div
        {
            Class = collapsed ? "vtab-header collapsed" : "vtab-header",
            Style = "position:relative;height:40px;min-height:40px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;padding:0;flex-shrink:0;",
            OnPointerDown = e =>
            {
                if (HandleBlankAreaPointerDown(e.Button, e.ClickCount, e.Position))
                    e.StopPropagation();
            }
        };
        hdr.Attributes["data-vtab-part"] = "header";

        if (hasWindowControls)
        {
            var controlsContent = WindowControls!(collapsed);
            var isMac = OperatingSystem.IsMacOS();
            var controlsHostStyle = collapsed
                ? "flex:1;height:40px;display:flex;flex-direction:row;align-items:center;justify-content:center;padding:0 3px;position:relative;z-index:2;"
                : (isMac
                    ? "height:40px;display:flex;flex-direction:row;align-items:center;margin-left:3px;flex-shrink:0;position:relative;z-index:2;"
                    : "height:40px;display:flex;flex-direction:row;align-items:center;gap:4px;margin-left:5px;flex-shrink:0;position:relative;z-index:2;");
            var controlsHost = new Div
            {
                Class = collapsed ? "vtab-window-controls collapsed" : "vtab-window-controls",
                Style = controlsHostStyle,
                OnPointerDown = e => e.StopPropagation()
            };
            controlsHost.Attributes["data-vtab-part"] = "window-controls";
            controlsHost.Attributes["data-collapsed"] = collapsed ? "true" : "false";
            if (controlsContent != null)
                controlsHost.Children.Add(controlsContent);
            hdr.Children.Add(controlsHost);
        }

        if (!collapsed)
        {
            var headerDrag = new Div
            {
                Class = "vtab-header-drag",
                Style = "flex:1;min-width:8px;height:40px;align-self:stretch;",
                OnPointerDown = e =>
                {
                    if (HandleBlankAreaPointerDown(e.Button, e.ClickCount, e.Position))
                        e.StopPropagation();
                }
            };
            headerDrag.Attributes["data-vtab-part"] = "header-drag";
            hdr.Children.Add(headerDrag);
        }

        // Right header actions: always visible when expanded; when collapsed, hidden if window controls occupy the 60px header
        // (matching VerticalTabBar.axaml RevealOpacity=0 when collapsed), or centered if WindowControls is not supplied.
        var showHeaderActions = !collapsed || !hasWindowControls;
        if (showHeaderActions && (OnToggleHorizontal != null || OnTogglePinned != null))
        {
            var hdrBtns = new Div
            {
                Class = "vtab-header-actions",
                Style = collapsed
                    ? "flex:1;display:flex;flex-direction:row;align-items:center;justify-content:center;gap:2px;position:relative;z-index:2;"
                    : "display:flex;flex-direction:row;align-items:center;gap:2px;margin-right:6px;flex-shrink:0;position:relative;z-index:2;",
                OnPointerDown = e => e.StopPropagation()
            };
            hdrBtns.Attributes["data-vtab-part"] = "header-actions";
            if (OnToggleHorizontal != null && (!collapsed || OnTogglePinned == null))
            {
                var toggleBtn = GlobalControls.Button(
                    null,
                    OnToggleHorizontal,
                    "ghost",
                    iconPath: OnTogglePinned != null ? AppIcons.Gallery : (IsPinned ? AppIcons.PanelLeftContract : AppIcons.Pin),
                    iconSize: 14,
                    title: "切换为顶部页签栏",
                    isIconOnly: true);
                toggleBtn.Style = "width:28px;height:28px;min-width:28px;min-height:28px;border-radius:7px;";
                toggleBtn.Attributes["data-vtab-action"] = "toggle-horizontal";
                hdrBtns.Children.Add(toggleBtn);
            }
            if (OnTogglePinned != null)
            {
                var pinTitle = IsPinned
                    ? Loc("tabs.vertical.collapse", "收起侧边页签栏")
                    : Loc("tabs.vertical.pin", "固定侧边页签栏");
                var pinBtn = GlobalControls.Button(
                    null,
                    HandleTogglePinned,
                    "ghost",
                    iconPath: IsPinned ? AppIcons.PanelLeftContract : AppIcons.Pin,
                    iconSize: 14,
                    title: pinTitle,
                    isIconOnly: true);
                pinBtn.Style = "width:28px;height:28px;min-width:28px;min-height:28px;border-radius:7px;";
                pinBtn.Attributes["data-vtab-action"] = "toggle-pinned";
                pinBtn.Attributes["data-pinned"] = IsPinned ? "true" : "false";
                hdrBtns.Children.Add(pinBtn);
            }
            hdr.Children.Add(hdrBtns);
        }
        rail.Children.Add(hdr);

        // Precompute group lookup and counts.
        var groupLookup = BuildGroupLookup();
        SyncGroupAnimations(groupLookup);
        var groupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in Tabs)
        {
            if (t.IsGroupHeader) continue;
            if (!string.IsNullOrEmpty(t.GroupId))
                groupCounts[t.GroupId] = groupCounts.GetValueOrDefault(t.GroupId) + 1;
        }

        // Row 1: Scrollable vertical tab list + New Tab row.
        var list = new Div
        {
            Style = "flex:1;min-height:0;overflow-y:auto;display:flex;flex-direction:column;gap:0;padding:2px 0;"
        };

        string? lastGroupId = null;
        var tabIndex = 0;
        while (tabIndex < Tabs.Count)
        {
            var tab = Tabs[tabIndex];

            if (tab.IsGroupHeader)
            {
                var headerId = !string.IsNullOrEmpty(tab.GroupId) ? tab.GroupId : tab.Id;
                var headerColor = tab.GroupColor ?? tab.GroupLineColorHex ?? "#286BF5";
                var headerName = !string.IsNullOrEmpty(tab.GroupName) ? tab.GroupName : tab.Title;
                var headerCollapsed = groupLookup.TryGetValue(headerId, out var foundHeader)
                    ? foundHeader.IsCollapsed
                    : tab.GroupCollapsed;
                var count = groupCounts.GetValueOrDefault(headerId, 0);
                list.Children.Add(BuildGroupHeader(headerId, headerName, headerColor, headerCollapsed, count, collapsed));
                lastGroupId = headerId;
                tabIndex++;
                continue;
            }

            TabGroupInfo? group = null;
            if (!string.IsNullOrEmpty(tab.GroupId))
            {
                group = groupLookup.TryGetValue(tab.GroupId, out var found)
                    ? found
                    : new TabGroupInfo(
                        tab.GroupId,
                        !string.IsNullOrEmpty(tab.GroupName) ? tab.GroupName : tab.GroupId,
                        tab.GroupColor ?? "#286BF5",
                        tab.GroupCollapsed);
            }

            var groupId = group?.Id;
            var groupColor = group?.ColorHex ?? tab.GroupColor;
            var isGroupCollapsed = group?.IsCollapsed ?? tab.GroupCollapsed;

            if (!string.IsNullOrEmpty(groupId) && !string.Equals(lastGroupId, groupId, StringComparison.Ordinal))
            {
                var count = groupCounts.GetValueOrDefault(groupId, 1);
                list.Children.Add(BuildGroupHeader(groupId, group!.Name, groupColor ?? "#286BF5", isGroupCollapsed, count, collapsed));
            }

            if (!string.IsNullOrEmpty(groupId))
            {
                var runStart = tabIndex;
                var runEnd = runStart;
                while (runEnd < Tabs.Count && !Tabs[runEnd].IsGroupHeader && string.Equals(Tabs[runEnd].GroupId, groupId, StringComparison.Ordinal))
                    runEnd++;

                var isAnimatingGroup = _groupMotion.IsAnimating(groupId);
                var expansion = _groupMotion.GetExpansion(groupId);
                lastGroupId = groupId;
                tabIndex = runEnd;

                if (isGroupCollapsed && !isAnimatingGroup)
                    continue;
                if (isAnimatingGroup && expansion <= 0.001 && isGroupCollapsed)
                    continue;

                if (isAnimatingGroup)
                {
                    const float rowH = 38f;
                    var totalH = (runEnd - runStart) * rowH;
                    var clipH = totalH * (float)expansion;
                    var clipHost = new Div
                    {
                        Style = $"display:flex;flex-direction:column;overflow:hidden;flex-shrink:0;height:{clipH:0.##}px;max-height:{clipH:0.##}px;opacity:1;{(isGroupCollapsed ? "pointer-events:none;" : "")}"
                    };
                    var innerTrack = new Div
                    {
                        Style = $"display:flex;flex-direction:column;flex-shrink:0;height:{totalH:0.##}px;opacity:1;transform:none;"
                    };
                    for (var r = runStart; r < runEnd; r++)
                    {
                        var rTab = Tabs[r];
                        var rGroupColor = groupColor ?? rTab.GroupColor;
                        innerTrack.Children.Add(BuildTabRow(r, rTab, groupId, rGroupColor, r == runStart, r == runEnd - 1, dark, collapsed));
                    }
                    clipHost.Children.Add(innerTrack);
                    list.Children.Add(clipHost);
                }
                else
                {
                    for (var r = runStart; r < runEnd; r++)
                    {
                        var rTab = Tabs[r];
                        var rGroupColor = groupColor ?? rTab.GroupColor;
                        list.Children.Add(BuildTabRow(r, rTab, groupId, rGroupColor, r == runStart, r == runEnd - 1, dark, collapsed));
                    }
                }
                continue;
            }

            lastGroupId = null;
            list.Children.Add(BuildTabRow(tabIndex, tab, null, groupColor, isFirstInGroup: false, isLastInGroup: false, dark, collapsed));
            tabIndex++;
        }

        // Blank drag fill below tab list matching VerticalTabBar.axaml BlankDragArea.
        var blankDragArea = new Div
        {
            Class = "vtab-blank-drag",
            Style = "flex:1;min-height:12px;width:100%;",
            OnPointerDown = e =>
            {
                if (HandleBlankAreaPointerDown(e.Button, e.ClickCount, e.Position))
                    e.StopPropagation();
            }
        };
        blankDragArea.Attributes["data-vtab-part"] = "blank-drag";
        list.Children.Add(blankDragArea);

        rail.Children.Add(AppScrollArea.Wrap(list, key: "vertical-tab-list-scroll"));

        // New Tab footer row matching VerticalNewTabButton.
        if (OnNewTab != null)
        {
            rail.Children.Add(new Div
            {
                Style = "height:1px;margin:4px 11px;background:var(--workspace-divider);flex-shrink:0;"
            });
            var newTabBtn = new Div
            {
                Style = collapsed
                    ? "width:38px;height:34px;margin:2px 11px 4px 11px;border-radius:8px;display:flex;align-items:center;justify-content:center;cursor:pointer;flex-shrink:0;"
                    : "height:34px;margin:2px 8px 4px 11px;padding:0 10px 0 12px;border-radius:8px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;cursor:pointer;flex-shrink:0;",
                OnPointerDown = e => e.StopPropagation(),
                OnClick = _ => OnNewTab()
            };
            newTabBtn.Attributes["title"] = "新建页签 (⌘T)";

            var leftNew = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:10px;min-width:0;" };
            leftNew.Children.Add(FluentIcon.Create(AppIcons.Plus, 14, dark ? "#A4AAB5" : "#4A505A"));
            if (!collapsed)
            {
                leftNew.Children.Add(new Span("新建页签")
                {
                    Style = "font-size:13px;color:var(--text-primary);white-space:nowrap;overflow:hidden;text-overflow:ellipsis;"
                });
            }
            newTabBtn.Children.Add(leftNew);
            if (!collapsed)
            {
                newTabBtn.Children.Add(new Span("⌘T")
                {
                    Style = "font-family:var(--font-shortcut);font-size:11px;color:var(--text-muted);flex-shrink:0;"
                });
            }
            rail.Children.Add(newTabBtn);
        }

        // Row 2: Bottom utility bar matching vertical-tab-utility (Copilot & update-available capsule).
        var shouldShowCopilot = OnToggleCopilot != null;
        var shouldShowUpdate = (ShowUpdateBadge || !string.IsNullOrEmpty(UpdateVersion)) && OnOpenUpdate != null;
        if (shouldShowCopilot || shouldShowUpdate)
        {
            rail.Children.Add(new Div
            {
                Style = "height:1px;margin:0 11px;background:var(--workspace-divider);flex-shrink:0;"
            });
            var utilityBar = new Div
            {
                Class = "vtab-utility-bar",
                Style = collapsed
                    ? "display:flex;flex-direction:column;align-items:center;padding:6px 14px 8px 14px;gap:4px;flex-shrink:0;"
                    : "display:flex;flex-direction:row;align-items:center;padding:6px 10px 8px 14px;gap:6px;flex-shrink:0;",
                OnPointerDown = e => e.StopPropagation()
            };

            if (shouldShowCopilot)
            {
                var copilotBtn = GlobalControls.Button(
                    null,
                    OnToggleCopilot!,
                    "ghost",
                    compact: true,
                    iconPath: AppIcons.Copilot,
                    iconSize: 14,
                    title: "Copilot",
                    isIconOnly: true);
                copilotBtn.Style = "width:32px;height:28px;min-width:32px;min-height:28px;border-radius:7px;padding:0;flex-shrink:0;";
                copilotBtn.Attributes["data-vtab-action"] = "toggle-copilot";
                utilityBar.Children.Add(copilotBtn);
            }

            if (shouldShowUpdate)
            {
                var label = !string.IsNullOrEmpty(UpdateBadgeText)
                    ? UpdateBadgeText
                    : !string.IsNullOrEmpty(UpdateVersion)
                        ? $"发现更新 {UpdateVersion}"
                        : "发现新版本";

                var updatePill = GlobalControls.Button(
                    collapsed ? null : label,
                    OnOpenUpdate!,
                    "title-update-button",
                    compact: true,
                    iconPath: AppIcons.Download,
                    iconSize: 13,
                    title: label,
                    isIconOnly: collapsed);
                updatePill.Style = collapsed
                    ? "width:32px;height:28px;min-width:32px;min-height:28px;border-radius:7px;padding:0;background:var(--update-badge-bg);color:var(--update-badge-fg);flex-shrink:0;"
                    : "flex:1;min-width:0;height:28px;justify-content:center;border-radius:999px;background:var(--update-badge-bg);color:var(--update-badge-fg);font-size:11.5px;font-weight:600;padding:0 10px;gap:5px;";
                updatePill.Attributes["data-vtab-action"] = "open-update";
                utilityBar.Children.Add(updatePill);
            }

            rail.Children.Add(utilityBar);
        }

        if (!collapsed)
        {
            var resizeHandle = new Div
            {
                Class = "vtab-resize-handle",
                OnPointerDown = e =>
                {
                    if (e.Button != PointerButtons.Left) return;
                    e.StopPropagation();
                    HandleResizeHandlePointerDown(e.PointerId, e.Position.X);
                },
                OnPointerMove = e =>
                {
                    if (TryHandleActiveResizeMove(e.PointerId, e.Buttons, e.Position.X))
                        e.StopPropagation();
                },
                OnPointerUp = e =>
                {
                    if (TryHandleActiveResizeUp(e.PointerId))
                        e.StopPropagation();
                },
                OnPointerCancel = _ => EndResize(commit: false)
            };
            resizeHandle.Attributes["title"] = "拖动调整页签栏宽度（双击恢复默认）";
            resizeHandle.Attributes["data-vtab-action"] = "resize-handle";
            rail.Children.Add(resizeHandle);
        }

        if (_resizing)
        {
            rail.Children.Add(new Div
            {
                Class = "vtab-resize-overlay",
                Style = "position:fixed;inset:0;z-index:9999;cursor:col-resize;background:transparent;",
                OnPointerMove = e =>
                {
                    if (TryHandleActiveResizeMove(e.PointerId, e.Buttons, e.Position.X))
                        e.StopPropagation();
                },
                OnPointerUp = e =>
                {
                    if (TryHandleActiveResizeUp(e.PointerId))
                        e.StopPropagation();
                },
                OnPointerCancel = _ => EndResize(commit: false)
            });
        }

        if (!IsPinned)
        {
            var hostW = overlayExpanded ? expandedW : CollapsedWidth;
            var hostZ = overlayExpanded ? 200 : 1;
            var overlayHost = new Div
            {
                Class = overlayExpanded ? "vtab-overlay-host expanded" : "vtab-overlay-host",
                Style = $"position:absolute;left:0;top:0;bottom:0;width:{hostW:0.#}px;min-width:{hostW:0.#}px;overflow:visible;z-index:{hostZ};{widthTransition}"
            };
            overlayHost.Children.Add(new Div
            {
                Style = $"position:absolute;inset:0;pointer-events:none;opacity:{(overlayExpanded ? "1" : "0")};transition:opacity 140ms ease;",
                Children = { OuterShadowSurface.CreateLayer(ShadowPreset.PopupGlass, 0f, isDarkOverride: dark) }
            });
            overlayHost.Children.Add(rail);

            return new Div
            {
                Class = "vtab-unpinned-slot",
                Style = $"position:relative;width:{CollapsedWidth:0.#}px;min-width:{CollapsedWidth:0.#}px;min-height:0;flex-shrink:0;overflow:visible;",
                OnPointerEnter = _ => HandleHoverEnter(),
                OnPointerLeave = _ => HandleHoverLeave(),
                Children = { overlayHost }
            };
        }

        return rail;
    }

    private bool TryHandleActiveResizeMove(long pointerId, PointerButtons buttons, float clientX)
    {
        if (!_resizing) return false;
        if (_resizePointerId >= 0 && pointerId != _resizePointerId) return false;
        if ((buttons & PointerButtons.Left) == 0)
        {
            EndResize(commit: true);
            return false;
        }
        UpdateResize(clientX);
        return true;
    }

    private bool TryHandleActiveResizeUp(long pointerId)
    {
        if (!_resizing) return false;
        if (_resizePointerId >= 0 && pointerId != _resizePointerId) return false;
        EndResize(commit: true);
        return true;
    }

    private Node BuildTabRow(
        int idx,
        ChromiumTabItem tab,
        string? groupId,
        string? groupColor,
        bool isFirstInGroup,
        bool isLastInGroup,
        bool dark,
        bool collapsed)
    {
        var isDropHovered = _dropHoverTabIndex == idx;

        var activeBg = dark ? "#2B3038" : "#FFFFFF";
        var activeShadow = dark
            ? "0 1px 4px 0 rgba(0,0,0,0.40), inset 0 0 0 0.5px rgba(255,255,255,0.12)"
            : "0 1px 3px 0 rgba(0,0,0,0.125), 0 0 1px 0 rgba(0,0,0,0.08)";

        var rowHost = new Div
        {
            Style = "position:relative;display:flex;align-items:center;flex-shrink:0;height:38px;"
        };

        // 3px vertical colored group accent line locked to x = 3..6px matching VerticalTabBarStyles.axaml.
        if (!string.IsNullOrEmpty(groupColor) && !string.IsNullOrEmpty(groupId))
        {
            var topMargin = isFirstInGroup ? "3px" : "0";
            var botMargin = isLastInGroup ? "3px" : "0";
            var radius = isFirstInGroup && isLastInGroup
                ? "1.5px"
                : isFirstInGroup
                    ? "1.5px 1.5px 0 0"
                    : isLastInGroup
                        ? "0 0 1.5px 1.5px"
                        : "0";
            rowHost.Children.Add(new Div
            {
                Style = $"position:absolute;left:3px;top:{topMargin};bottom:{botMargin};width:3px;border-radius:{radius};background:{groupColor};pointer-events:none;"
            });
        }

        var cardShadow = isDropHovered
            ? (tab.IsActive ? $"inset 0 0 0 1.5px var(--accent), {activeShadow}" : "inset 0 0 0 1.5px var(--accent)")
            : (tab.IsActive ? activeShadow : "none");
        var cardMargin = collapsed ? "2px 11px" : "2px 8px 2px 11px";
        var cardPad = collapsed ? "0" : "0 6px 0 11px";
        var cardWidth = collapsed ? "width:38px;" : "flex:1;min-width:0;";
        var cardBgStyle = tab.IsActive ? $"background:{activeBg};" : "";
        var capturedTabId = tab.Id;
        var capturedIsActive = tab.IsActive;

        void HandleTabDragOver(global::AwAUI.UI.DragEvent e)
        {
            e.Effect = DragDropEffects.None;
            e.StopPropagation();
            e.PreventDefault();
            if (!IsPinned && !IsCollapsed && !_isHoverExpanded)
            {
                _isHoverExpanded = true;
                RequestInvalidate();
            }
            if (_dropHoverTabIndex != idx)
            {
                _dropHoverTabIndex = idx;
                RequestInvalidate();
            }
            if (!capturedIsActive)
            {
                _tabHoverSwitch.Schedule($"vtab:{capturedTabId}:{idx}", () => OnSelect?.Invoke(idx));
            }
        }

        var card = new Div
        {
            Class = "vtab-card",
            Style = $"{cardWidth}height:34px;margin:{cardMargin};padding:{cardPad};border-radius:8px;{cardBgStyle}box-shadow:{cardShadow};display:flex;flex-direction:row;align-items:center;justify-content:{(collapsed ? "center" : "space-between")};gap:6px;cursor:pointer;transition:background-color 110ms ease;",
            OnPointerDown = e =>
            {
                e.StopPropagation();
                if (e.Button == PointerButtons.Right)
                    OnTabContextMenu?.Invoke(idx, e.Position);
            },
            OnClick = _ => OnSelect?.Invoke(idx),
            OnDragEnter = HandleTabDragOver,
            OnDragOver = HandleTabDragOver,
            OnDragLeave = _ =>
            {
                if (_dropHoverTabIndex == idx)
                {
                    _dropHoverTabIndex = -1;
                    _tabHoverSwitch.Cancel();
                    Invalidate();
                }
            },
            OnDrop = e =>
            {
                e.Effect = DragDropEffects.None;
                _tabHoverSwitch.Cancel();
                if (_dropHoverTabIndex == idx)
                {
                    _dropHoverTabIndex = -1;
                    Invalidate();
                }
            }
        };
        card.Attributes["title"] = !string.IsNullOrEmpty(tab.Tooltip) ? tab.Tooltip : tab.Title;

        var iconColor = tab.IsActive
            ? (dark ? "#ECEEF2" : "#1D1D1F")
            : (dark ? "#A4AAB5" : "#4A505A");

        if (collapsed)
        {
            card.Children.Add(FluentIcon.CreatePathIcon(tab.IconPath, 16, iconColor));
        }
        else
        {
            var left = new Div { Style = "display:flex;flex-direction:row;align-items:center;gap:9px;flex:1;min-width:0;overflow:hidden;" };
            if (!string.IsNullOrEmpty(groupColor) && string.IsNullOrEmpty(groupId))
                left.Children.Add(new Div { Style = $"width:6px;height:6px;border-radius:999px;background:{groupColor};flex-shrink:0;" });
            left.Children.Add(FluentIcon.CreatePathIcon(tab.IconPath, 16, iconColor));
            left.Children.Add(new Span(tab.Title)
            {
                Style = $"flex:1;min-width:0;font-size:13px;line-height:20px;font-weight:{(tab.IsActive ? "500" : "400")};color:{(tab.IsActive ? "var(--text-primary)" : "var(--text-secondary)")};overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            card.Children.Add(left);

            if (tab.IsPinned)
            {
                card.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Pin, 11, dark ? "#8AB4FF" : "#2463D4"));
            }
            else if (tab.CanClose)
            {
                var closeBtn = new Div
                {
                    Class = tab.IsActive ? "vtab-close-btn visible" : "vtab-close-btn",
                    Style = "width:20px;height:20px;min-width:20px;min-height:20px;display:flex;align-items:center;justify-content:center;border-radius:5px;flex-shrink:0;",
                    OnPointerDown = e => e.StopPropagation(),
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        OnClose?.Invoke(idx);
                    }
                };
                closeBtn.Attributes["title"] = "关闭页签";
                closeBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Close, 10, dark ? "#A4AAB5" : "#59606B"));
                card.Children.Add(closeBtn);
            }
        }

        rowHost.Children.Add(card);
        return rowHost;
    }

    private void RaiseToggleGroup(string groupId)
    {
        OnGroupToggleCollapse?.Invoke(groupId);
        OnToggleGroup?.Invoke(groupId);
    }

    private Node BuildGroupHeader(
        string groupId,
        string name,
        string colorHex,
        bool isCollapsed,
        int count,
        bool railCollapsed)
    {
        var wrap = new Div
        {
            Style = railCollapsed
                ? "margin:6px 15px 3px 15px;display:flex;align-items:center;"
                : "margin:6px 8px 3px 15px;display:flex;flex-direction:row;align-items:center;justify-content:space-between;min-height:28px;"
        };

        var pill = new Div
        {
            Style = railCollapsed
                ? $"width:30px;height:28px;border-radius:7px;background:{colorHex};display:flex;align-items:center;justify-content:center;cursor:pointer;"
                : $"height:28px;min-width:30px;max-width:100%;padding:0 10px;border-radius:7px;background:{colorHex};display:flex;flex-direction:row;align-items:center;gap:6px;cursor:pointer;",
            OnClick = e =>
            {
                e.StopPropagation();
                RaiseToggleGroup(groupId);
            },
            OnPointerDown = e =>
            {
                e.StopPropagation();
                if (e.Button == global::AwAUI.Platform.PointerButtons.Right)
                    OnGroupContextMenu?.Invoke(groupId, e.Position);
            }
        };
        pill.Attributes["title"] = isCollapsed ? $"展开分组「{name}」（{count}）" : $"折叠分组「{name}」";

        pill.Children.Add(FluentIcon.Create(
            isCollapsed ? AppIcons.ChevronRight : AppIcons.ChevronDown,
            FluentIcon.TreeChevronSize,
            "#FFFFFF"));

        if (!railCollapsed)
        {
            pill.Children.Add(new Span(name)
            {
                Style = "min-width:0;font-size:13px;font-weight:500;color:#FFFFFF;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            if (isCollapsed && count > 0)
            {
                pill.Children.Add(new Span($"{count}")
                {
                    Style = "font-size:10.5px;font-weight:600;color:rgba(255,255,255,0.88);flex-shrink:0;"
                });
            }
        }

        wrap.Children.Add(pill);
        return wrap;
    }
}
