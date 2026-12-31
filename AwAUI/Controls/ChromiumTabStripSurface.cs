using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia.Threading;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.UI;
using AppIcons = MacExplorer.Assets.Icons;
using MacExplorer.AwAUI.Services;
using MacExplorer.Styles;
using SkiaSharp;

namespace MacExplorer.AwAUI.Controls;

public sealed record TabGroupInfo(
    string Id,
    string Name,
    string ColorHex,
    bool IsCollapsed = false);

/// <summary>
/// Structured drag-and-drop move request produced by <see cref="ChromiumTabStripSurface"/>,
/// mirroring <c>MainWindowViewModel.MoveStripItem(item, anchor, after, ungroup)</c>.
/// </summary>
public sealed record TabStripMoveRequest(
    bool DraggedIsGroup,
    int DraggedTabIndex,
    string? DraggedGroupId,
    bool AnchorIsGroup,
    int AnchorTabIndex,
    string? AnchorGroupId,
    bool After,
    bool Ungroup);

/// <summary>
/// Snapshot slot used by <see cref="ChromiumTabStripSurface.ComputeDragPreview"/> to compute
/// 1:1 <c>Controls/AdaptiveTabPanel.cs</c> drag reordering and group enter/exit previews.
/// </summary>
internal readonly record struct StripDragSlot(
    bool IsGroupHeader,
    int TabIndex,
    string? GroupId,
    string? GroupColorHex,
    float BaseX,
    float Width);

internal readonly record struct StripDragPreview(
    float[] TargetPositions,
    string? PreviewGroupId,
    string? PreviewGroupColor,
    TabStripMoveRequest? MoveRequest);

/// <summary>
/// Tab item model for <see cref="ChromiumTabStripSurface"/> and <see cref="VerticalTabBar"/>.
/// Preserves the original positional constructor overload for backwards compatibility while
/// exposing optional TabGroup metadata (header pills, collapsed state, group accent lines).
/// </summary>
public sealed record ChromiumTabItem(
    string Id,
    string Title,
    string IconPath,
    bool IsActive,
    bool CanClose,
    string? GroupColor = null,
    string? Tooltip = null,
    string? GroupId = null,
    string? GroupName = null,
    bool GroupCollapsed = false,
    bool IsPinned = false,
    bool IsGroupHeader = false,
    string? GroupLineColorHex = null,
    bool IsGroupStart = false,
    bool IsGroupEnd = false,
    bool IsDragPreview = false)
{
    /// <summary>Alias matching Avalonia TabGroup color naming.</summary>
    public string? GroupColorHex => GroupColor;

    /// <summary>Alias matching Avalonia TabGroup collapse naming.</summary>
    public bool IsGroupCollapsed => GroupCollapsed;
}

/// <summary>
/// Chromium-style curved tab strip matching Views/MainWindow.axaml, Controls/AdaptiveTabPanel.cs,
/// Controls/TabGroupStripMotion.cs, and Controls/ChromiumTabStripSurface.cs:
/// - 36px tab height, 8px top margin inside a 44px titlebar row
/// - Preferred tab widths clamped to 180..280px, proportional shrink down to 112px, reserving 40px for '+'
/// - Horizontal scroll container when tabs overflow
/// - Seamless curved active tab (10px top corners, 8px C2-like concave bottom fillets) with 4x-downsampled soft shadow
/// - 1px x 16px inactive divider at current tab's left edge between adjacent plain ungrouped tabs
/// - Sharp 2px top group accent line (full-width on members/expanded header, inset 6px on active/drag-preview)
/// - 20px rectangular-rounded (4px radius) group pill header with 8px inter-group gap and zero opacity-fade slide motion
/// - 14px PathIcon location icon, 13px title, 22x22 4px-radius close button with 10px glyph
/// - 32x32 '+' NewTabButton vertically centered in the 44px row (center y=22px)
/// </summary>
public sealed class ChromiumTabStripSurface : global::AwAUI.UI.Component
{
    public const float StripHeight = 44f;
    public const float TopMargin = 8f;
    public const float TabHeight = 36f;
    public const float ContentBandHeight = 2f;
    public const float ContentJoinHeight = 8f;
    public const float BottomRadius = 8f;
    public const float TopRadius = 10f;
    public const float MinPreferredTabWidth = 180f;
    public const float MaxPreferredTabWidth = 280f;
    public const float MinTabWidth = 112f;
    public const float PinnedTabWidth = 42f;
    public const float NewTabReserveWidth = 40f;
    public const float GroupPillMinWidth = 40f;
    public const float GroupPillMaxWidth = 148f;
    public const float GroupPillRightMargin = 4f;
    public const float GroupSeparatorGap = 8f;

    /// <summary>Exact Avalonia TabGroupViewModel color palette.</summary>
    public static readonly string[] GroupPalette =
    [
        "#286BF5", "#D90083", "#287B59", "#884DB3",
        "#AF512C", "#7B652C", "#36747F", "#5E5DB9"
    ];

    public IReadOnlyList<ChromiumTabItem> Tabs { get; set; } = [];
    public IReadOnlyList<TabGroupInfo>? Groups { get; set; }
    public float ViewportWidth { get; set; }
    public bool HasWallpaper { get; set; }
    public int WallpaperRevision { get; set; }
    public global::AwAUI.Graphics.Bitmap? WallpaperBitmap { get; set; }
    public Action<int>? OnSelect { get; set; }
    public Action<int>? OnClose { get; set; }
    public Action? OnNewTab { get; set; }
    public Action<int, int>? OnReorder { get; set; }
    public Action<TabStripMoveRequest>? OnMoveStripItem { get; set; }
    public Action<string>? OnToggleGroup { get; set; }
    public Action<string>? OnGroupToggleCollapse { get; set; }
    public Action<string, global::AwAUI.Point>? OnGroupContextMenu { get; set; }
    public Action<int, global::AwAUI.Point>? OnTabContextMenu { get; set; }
    public Action<ChromiumTabStripSurface?>? OnBind { get; set; }

    private int _dragIndex = -1;
    private int _dragSlotIndex = -1;
    private bool _dragSlotIsGroup;
    private string? _dragGroupId;
    private float _dragStartX;
    private float _dragStartY;
    private float _grabOffset;
    private float _dragPointerX;
    private float _dragPointerY;
    private float _dragTrackOriginX;
    private float _dragTrackOriginY;
    private float _dragTrackTotalWidth;
    private int _dragOutsideEdge;
    private bool _isReordering;
    private bool _suppressClickAfterDrag;
    private long _suppressClickUntilTickMs;
    private StripDragSlot[] _dragSnapshotSlots = [];
    private StripDragPreview? _liveDragPreview;
    private readonly List<StripDragSlot> _renderedSlots = [];
    private readonly List<Ref<Element>> _renderedSlotRefs = [];
    private int _hoverIndex = -1;
    private int _hoverCloseIndex = -1;
    private int _dropHoverTabIndex = -1;
    private int _paintSeq;
    private float _measuredStripWidth;
    private bool _measureQueued;
    private readonly Action<bool> _themeChanged;
    private Action<bool>? _dragStateChangedHandler;
    private readonly FileDragService.HoverOpenScheduler _tabHoverSwitch = new(FileDragService.HoverOpenDelayMs);
    private readonly TabGroupSlideController _groupMotion;
    private readonly Ref<Element> _activeTabSurfaceRef = new();
    private readonly Ref<Element> _stripRef = new();
    private readonly Ref<Element> _trackRef = new();
    private long _dragPointerId = -1;
    private readonly List<(int Index, Ref<Element> Ref)> _tabRefs = [];
    private readonly List<(string GroupId, string ColorHex, Ref<Element> Ref)> _groupHeaderRefs = [];

    public bool IsDragging => _isReordering;

    public bool CancelActiveDrag()
    {
        if (_dragSlotIndex < 0 && !_isReordering) return false;
        ClearDragState(releaseCapture: true, invalidate: true);
        return true;
    }

    private void ClearDragState(bool releaseCapture, bool invalidate)
    {
        if (releaseCapture && _dragPointerId >= 0)
            _stripRef.Current?.ReleasePointerCapture(_dragPointerId);
        _dragIndex = -1;
        _dragSlotIndex = -1;
        _dragSlotIsGroup = false;
        _dragGroupId = null;
        _dragPointerId = -1;
        _dragOutsideEdge = 0;
        _isReordering = false;
        _suppressClickAfterDrag = false;
        _suppressClickUntilTickMs = 0;
        _dragSnapshotSlots = [];
        _liveDragPreview = null;
        if (invalidate && IsMounted) Invalidate();
    }

    private bool ConsumeSuppressedClickAfterDrag()
    {
        if (!_suppressClickAfterDrag)
            return false;
        var suppress = Environment.TickCount64 <= _suppressClickUntilTickMs;
        _suppressClickAfterDrag = false;
        _suppressClickUntilTickMs = 0;
        return suppress;
    }

    private const float ActiveShadowPad = 7f;
    private const int SilhouetteScale = 2;
    private const int ShadowOversample = 4;

    private readonly record struct SilhouetteCacheKey(
        int WidthPx,
        int HeightPx,
        bool Dark,
        bool IsActive,
        bool HasWallpaper,
        bool IsHovered,
        bool IsLineInset,
        string GroupLineColor);

    private static readonly ConcurrentDictionary<SilhouetteCacheKey, global::AwAUI.Graphics.Bitmap> SilhouetteCache = new();

    public ChromiumTabStripSurface()
    {
        _themeChanged = _ =>
        {
            _paintSeq++;
            Invalidate();
        };
        _groupMotion = new TabGroupSlideController(Invalidate, () => IsMounted);
    }

    public double GetGroupExpansion(string groupId) => _groupMotion.GetExpansion(groupId);

    public bool IsGroupAnimating(string groupId) => _groupMotion.IsAnimating(groupId);

    internal bool PropsEqualForTest(ChromiumTabStripSurface next) => PropsEqual(next);

    internal void AdoptPropsForTest(ChromiumTabStripSurface next) => AdoptProps(next);

    internal int PaintSeqForTest => _paintSeq;

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is ChromiumTabStripSurface;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not ChromiumTabStripSurface next) return false;
        return HasWallpaper == next.HasWallpaper
            && WallpaperRevision == next.WallpaperRevision
            && ReferenceEquals(WallpaperBitmap, next.WallpaperBitmap)
            && MathF.Abs(ViewportWidth - next.ViewportWidth) < 0.5f
            && TabsEqual(Tabs, next.Tabs)
            && GroupsEqual(Groups, next.Groups);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not ChromiumTabStripSurface next) return;
        OnSelect = next.OnSelect;
        OnClose = next.OnClose;
        OnNewTab = next.OnNewTab;
        OnReorder = next.OnReorder;
        OnMoveStripItem = next.OnMoveStripItem;
        OnToggleGroup = next.OnToggleGroup;
        OnGroupToggleCollapse = next.OnGroupToggleCollapse;
        OnGroupContextMenu = next.OnGroupContextMenu;
        OnTabContextMenu = next.OnTabContextMenu;
        OnBind = next.OnBind;

        var visualChanged = HasWallpaper != next.HasWallpaper
            || WallpaperRevision != next.WallpaperRevision
            || !ReferenceEquals(WallpaperBitmap, next.WallpaperBitmap)
            || MathF.Abs(ViewportWidth - next.ViewportWidth) >= 0.5f
            || !TabsEqual(Tabs, next.Tabs)
            || !GroupsEqual(Groups, next.Groups);
        if (!visualChanged) return;

        HasWallpaper = next.HasWallpaper;
        WallpaperRevision = next.WallpaperRevision;
        WallpaperBitmap = next.WallpaperBitmap;
        ViewportWidth = next.ViewportWidth;
        Tabs = next.Tabs;
        Groups = next.Groups;
        if (_dropHoverTabIndex >= Tabs.Count)
        {
            _dropHoverTabIndex = -1;
            _tabHoverSwitch.Cancel();
        }
        _paintSeq++;
        SyncGroupAnimations(BuildGroupLookup());
        if (IsMounted)
        {
            ScheduleStripMeasure();
            Invalidate();
        }
    }

    private static bool TabsEqual(IReadOnlyList<ChromiumTabItem>? a, IReadOnlyList<ChromiumTabItem>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    private static bool GroupsEqual(IReadOnlyList<TabGroupInfo>? a, IReadOnlyList<TabGroupInfo>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return a == null && b == null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i]) return false;
        }
        return true;
    }

    /// <summary>
    /// Creates the seamless 8px top band placed inside RootLayout directly beneath the tab strip
    /// so the active curved tab joins into the content surface without a dark seam.
    /// Equivalent to <c>&lt;Border x:Name="TabContentJoin" Height="8" VerticalAlignment="Top" /&gt;</c>
    /// in <c>Views/MainWindow.axaml</c>.
    /// </summary>
    public static Div CreateTabContentJoin(bool hasWallpaper = false) => new()
    {
        Style = hasWallpaper
            ? $"height:{ContentJoinHeight:0.#}px;min-height:{ContentJoinHeight:0.#}px;width:100%;background:transparent;pointer-events:none;flex-shrink:0;"
            : $"height:{ContentJoinHeight:0.#}px;min-height:{ContentJoinHeight:0.#}px;width:100%;background:var(--workspace-content-bg);pointer-events:none;flex-shrink:0;"
    };

    public IReadOnlyList<(string GroupId, global::AwAUI.Rect Rect)> GetGroupHeaderRects()
    {
        var list = new List<(string, global::AwAUI.Rect)>(_groupHeaderRefs.Count);
        foreach (var (gid, _, r) in _groupHeaderRefs)
        {
            if (r.Current is { } el)
                list.Add((gid, el.GetBoundingClientRect()));
        }
        return list;
    }

    public IReadOnlyList<(int Index, global::AwAUI.Rect Rect)> GetTabRects()
    {
        var list = new List<(int, global::AwAUI.Rect)>(_tabRefs.Count);
        foreach (var (idx, r) in _tabRefs)
        {
            if (r.Current is { } el)
                list.Add((idx, el.GetBoundingClientRect()));
        }
        return list;
    }

    protected override void OnMount()
    {
        base.OnMount();
        OnBind?.Invoke(this);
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
        ScheduleStripMeasure();
    }

    protected override void OnUnmount()
    {
        OnBind?.Invoke(null);
        ThemeStylesheet.Changed -= _themeChanged;
        if (_dragStateChangedHandler != null)
        {
            FileDragService.DragStateChanged -= _dragStateChangedHandler;
            _dragStateChangedHandler = null;
        }
        _tabHoverSwitch.Dispose();
        _groupMotion.Dispose();
        _measureQueued = false;
        base.OnUnmount();
    }

    private void ScheduleStripMeasure()
    {
        if (ViewportWidth > 0f || _measureQueued) return;
        _measureQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _measureQueued = false;
            if (!IsMounted || ViewportWidth > 0f) return;
            var w = _stripRef.Current?.GetBoundingClientRect().Width ?? 0f;
            if (w > 1f && MathF.Abs(w - _measuredStripWidth) > 1f)
            {
                _measuredStripWidth = w;
                Invalidate();
            }
        });
    }

    private void SyncGroupAnimations(Dictionary<string, TabGroupInfo> groupLookup)
    {
        var currentStates = new Dictionary<string, bool>(groupLookup.Count, StringComparer.Ordinal);
        foreach (var kv in groupLookup)
            currentStates[kv.Key] = kv.Value.IsCollapsed;
        _groupMotion.Sync(currentStates);
    }

    internal static float EstimatePreferredTabWidth(ChromiumTabItem tab)
    {
        if (tab.IsPinned) return PinnedTabWidth;
        var textWidth = EstimateTextWidth(tab.Title, 13f);
        var closeWidth = tab.CanClose ? (7f + 22f) : 0f;
        // 10px left pad + 14px icon + 7px gap + title + optional close + 4px right pad
        var raw = 10f + 14f + 7f + textWidth + closeWidth + 4f;
        return Math.Clamp(raw, MinPreferredTabWidth, MaxPreferredTabWidth);
    }

    private static float EstimateGroupPillWidth(string name)
    {
        var raw = EstimateTextWidth(name, 13f) + 12f;
        return Math.Clamp(raw, GroupPillMinWidth, GroupPillMaxWidth);
    }

    private static float EstimateTextWidth(string? text, float fontSize)
    {
        if (string.IsNullOrEmpty(text)) return 0f;
        var total = 0f;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c >= 0x2E80 && c <= 0x9FFF || c >= 0xAC00 && c <= 0xD7AF || c >= 0xF900 && c <= 0xFAFF || c >= 0xFF00 && c <= 0xFFEF)
                total += fontSize * 1.0f;
            else if (char.IsUpper(c) || c is 'm' or 'w' or 'M' or 'W')
                total += fontSize * 0.68f;
            else if (char.IsWhiteSpace(c) || c is 'i' or 'l' or 'I' or '.' or ',' or ':')
                total += fontSize * 0.34f;
            else
                total += fontSize * 0.56f;
        }
        return total;
    }

    /// <summary>
    /// Computes adaptive tab widths mirroring <c>Controls/AdaptiveTabPanel.cs</c>:
    /// preferred tab width clamped 180..280px, proportional shrink down to 112px,
    /// reserving 40px for the '+' button. Member tabs of collapsed (non-animating) groups
    /// yield width 0 so they do not consume horizontal budget.
    /// </summary>
    internal static float[] ComputeAdaptiveTabWidths(
        IReadOnlyList<ChromiumTabItem> tabs,
        IReadOnlyDictionary<string, TabGroupInfo> groupLookup,
        float viewportWidth,
        out bool isOverflowing,
        Func<string, bool>? isGroupAnimating = null)
    {
        var count = tabs.Count;
        var widths = new float[count];
        var labelsWidth = 0f;
        var tabsWidth = 0f;
        var flexibleCount = 0;
        var seenHeaders = new HashSet<string>(StringComparer.Ordinal);
        string? lastGroupId = null;

        for (var i = 0; i < count; i++)
        {
            var tab = tabs[i];
            if (tab.IsGroupHeader)
            {
                var headerGid = !string.IsNullOrEmpty(tab.GroupId) ? tab.GroupId : tab.Id;
                var headerName = !string.IsNullOrEmpty(tab.GroupName) ? tab.GroupName : tab.Title;
                var sep = i > 0 && !string.Equals(lastGroupId, headerGid, StringComparison.Ordinal) ? GroupSeparatorGap : 0f;
                var pillW = EstimateGroupPillWidth(headerName) + GroupPillRightMargin + sep;
                widths[i] = pillW;
                labelsWidth += pillW;
                seenHeaders.Add(headerGid);
                lastGroupId = headerGid;
                continue;
            }

            var group = ResolveGroup(tab, groupLookup);
            var gid = group?.Id;
            var enteringGroup = !string.IsNullOrEmpty(gid) &&
                (!string.Equals(lastGroupId, gid, StringComparison.Ordinal) || tab.IsGroupStart);
            if (enteringGroup && seenHeaders.Add(gid!))
            {
                var sep = i > 0 ? GroupSeparatorGap : 0f;
                var name = !string.IsNullOrEmpty(group?.Name) ? group.Name : gid!;
                labelsWidth += EstimateGroupPillWidth(name) + GroupPillRightMargin + sep;
            }
            else if (string.IsNullOrEmpty(gid) && !string.IsNullOrEmpty(lastGroupId))
            {
                labelsWidth += GroupSeparatorGap;
            }

            lastGroupId = gid;
            var collapsed = group?.IsCollapsed ?? tab.GroupCollapsed;
            var animating = !string.IsNullOrEmpty(gid) && (isGroupAnimating?.Invoke(gid) ?? false);
            if (collapsed && !animating)
            {
                widths[i] = 0f;
                continue;
            }

            if (tab.IsPinned)
            {
                widths[i] = PinnedTabWidth;
                labelsWidth += PinnedTabWidth;
            }
            else
            {
                var pref = EstimatePreferredTabWidth(tab);
                widths[i] = pref;
                tabsWidth += pref;
                flexibleCount++;
            }
        }

        var hasLimit = viewportWidth > 0f;
        var limit = hasLimit ? Math.Max(0f, viewportWidth - NewTabReserveWidth) : float.PositiveInfinity;
        var minTotal = labelsWidth + flexibleCount * MinTabWidth;
        var targetTotal = Math.Max(minTotal, Math.Min(labelsWidth + tabsWidth, limit));
        var scale = tabsWidth > 0f ? Math.Min(1f, Math.Max(0f, targetTotal - labelsWidth) / tabsWidth) : 1f;

        for (var i = 0; i < count; i++)
        {
            var tab = tabs[i];
            if (tab.IsGroupHeader || tab.IsPinned || widths[i] <= 0f) continue;
            widths[i] = Math.Max(MinTabWidth, widths[i] * scale);
        }

        isOverflowing = hasLimit && minTotal > limit;
        return widths;
    }

    /// <summary>
    /// Exact 1:1 port of <c>Controls/AdaptiveTabPanel.cs</c> (<c>ArrangeOverride</c>, <c>GroupRanges</c>,
    /// <c>GroupAtPointer</c>, <c>InsertionIndex</c>). Computes target X for every slot, live group
    /// accent preview, and the structured move request committed on pointer release.
    /// </summary>
    internal static StripDragPreview ComputeDragPreview(
        IReadOnlyList<StripDragSlot> slots,
        int dragSlotIndex,
        float dragX,
        float pointerLocalX,
        bool forceUngroup)
    {
        var count = slots.Count;
        var targets = new float[count];
        for (var k = 0; k < count; k++) targets[k] = slots[k].BaseX;
        if (count == 0 || dragSlotIndex < 0 || dragSlotIndex >= count)
            return new StripDragPreview(targets, null, null, null);

        var draggedSlot = slots[dragSlotIndex];
        var isDraggingGroup = draggedSlot.IsGroupHeader;
        var draggedGroupId = isDraggingGroup ? draggedSlot.GroupId : null;

        var order = new List<int>(count);
        var dragged = new List<int>();
        for (var k = 0; k < count; k++)
        {
            var isMember = k == dragSlotIndex ||
                (isDraggingGroup && !string.IsNullOrEmpty(draggedGroupId) &&
                 string.Equals(slots[k].GroupId, draggedGroupId, StringComparison.Ordinal));
            if (isMember) dragged.Add(k);
            else order.Add(k);
        }

        // Partition remaining slots into atomic blocks (other groups stay atomic when dragging a group).
        var blocks = new List<List<int>>();
        foreach (var k in order)
        {
            if (isDraggingGroup && !string.IsNullOrEmpty(slots[k].GroupId) &&
                blocks.Count > 0 && string.Equals(slots[blocks[^1][0]].GroupId, slots[k].GroupId, StringComparison.Ordinal))
            {
                blocks[^1].Add(k);
            }
            else
            {
                blocks.Add([k]);
            }
        }

        var x = 0f;
        var insertion = 0;
        var dropAnchorSlot = blocks.Count > 0 ? blocks[0][0] : -1;
        var dropAfter = false;
        foreach (var block in blocks)
        {
            var bw = 0f;
            for (var bi = 0; bi < block.Count; bi++) bw += slots[block[bi]].Width;
            if (dragX > x + bw * 0.5f)
            {
                insertion += block.Count;
                dropAnchorSlot = block[0];
                dropAfter = true;
            }
            x += bw;
        }

        var dropUngroup = false;
        string? previewGroupId = null;
        string? previewGroupColor = null;

        if (!isDraggingGroup)
        {
            var ranges = new Dictionary<string, (float Start, float End, string? Color)>(StringComparer.Ordinal);
            var pos = 0f;
            for (var k = 0; k < count; k++)
            {
                var gid = slots[k].GroupId;
                if (!string.IsNullOrEmpty(gid))
                {
                    if (ranges.TryGetValue(gid, out var existing))
                        ranges[gid] = (existing.Start, pos + slots[k].Width, existing.Color ?? slots[k].GroupColorHex);
                    else
                        ranges[gid] = (pos, pos + slots[k].Width, slots[k].GroupColorHex);
                }
                pos += slots[k].Width;
            }

            if (!forceUngroup)
            {
                var srcGroup = draggedSlot.GroupId;
                if (!string.IsNullOrEmpty(srcGroup) && ranges.TryGetValue(srcGroup, out var orig)
                    && pointerLocalX >= orig.Start && pointerLocalX <= orig.End)
                {
                    previewGroupId = srcGroup;
                    previewGroupColor = orig.Color;
                }
                else
                {
                    foreach (var (gid, range) in ranges)
                    {
                        if (pointerLocalX >= range.Start + 8f && pointerLocalX <= range.End - 8f)
                        {
                            previewGroupId = gid;
                            previewGroupColor = range.Color;
                            break;
                        }
                    }
                }
            }

            dropUngroup = previewGroupId == null;
            var anchorGroupId = dropAnchorSlot >= 0 ? slots[dropAnchorSlot].GroupId : null;

            if (previewGroupId != null && !string.Equals(previewGroupId, anchorGroupId, StringComparison.Ordinal))
            {
                var headerSlot = FindGroupHeaderSlot(slots, previewGroupId);
                if (headerSlot >= 0)
                {
                    dropAnchorSlot = headerSlot;
                    var range = ranges[previewGroupId];
                    dropAfter = pointerLocalX > (range.Start + range.End) * 0.5f;
                }
            }
            else if (dropUngroup && !string.IsNullOrEmpty(anchorGroupId))
            {
                var headerSlot = FindGroupHeaderSlot(slots, anchorGroupId);
                if (headerSlot >= 0)
                {
                    dropAnchorSlot = headerSlot;
                    var range = ranges[anchorGroupId];
                    dropAfter = pointerLocalX >= (range.Start + range.End) * 0.5f;
                }
            }

            insertion = ComputeInsertionIndex(slots, order, dropAnchorSlot, dropAfter, dropUngroup);
        }
        else
        {
            previewGroupId = draggedGroupId;
            previewGroupColor = draggedSlot.GroupColorHex;
        }

        insertion = Math.Clamp(insertion, 0, order.Count);
        order.InsertRange(insertion, dragged);

        var clampedDragX = dragX;
        if (!isDraggingGroup && previewGroupId != null)
        {
            var headerOrderIdx = order.FindIndex(idx => slots[idx].IsGroupHeader && string.Equals(slots[idx].GroupId, previewGroupId, StringComparison.Ordinal));
            if (headerOrderIdx >= 0)
            {
                var minX = 0f;
                for (var oi = 0; oi <= headerOrderIdx; oi++) minX += slots[order[oi]].Width;
                if (clampedDragX < minX) clampedDragX = minX;
            }
        }

        var cursor = 0f;
        var dragOffset = 0f;
        var draggedSet = new HashSet<int>(dragged);
        foreach (var k in order)
        {
            var w = slots[k].Width;
            if (draggedSet.Contains(k))
            {
                targets[k] = clampedDragX + dragOffset;
                dragOffset += w;
            }
            else
            {
                targets[k] = cursor;
            }
            cursor += w;
        }

        var anchorSlotInfo = dropAnchorSlot >= 0 ? slots[dropAnchorSlot] : (StripDragSlot?)null;
        var moveReq = new TabStripMoveRequest(
            DraggedIsGroup: isDraggingGroup,
            DraggedTabIndex: isDraggingGroup ? -1 : draggedSlot.TabIndex,
            DraggedGroupId: isDraggingGroup ? draggedGroupId : null,
            AnchorIsGroup: anchorSlotInfo?.IsGroupHeader == true,
            AnchorTabIndex: anchorSlotInfo is { IsGroupHeader: false } ? anchorSlotInfo.Value.TabIndex : -1,
            AnchorGroupId: anchorSlotInfo?.IsGroupHeader == true ? anchorSlotInfo.Value.GroupId : null,
            After: dropAfter,
            Ungroup: dropUngroup);

        return new StripDragPreview(targets, previewGroupId, previewGroupColor, moveReq);
    }

    private static int FindGroupHeaderSlot(IReadOnlyList<StripDragSlot> slots, string groupId)
    {
        for (var k = 0; k < slots.Count; k++)
        {
            if (slots[k].IsGroupHeader && string.Equals(slots[k].GroupId, groupId, StringComparison.Ordinal))
                return k;
        }
        return -1;
    }

    private static int ComputeInsertionIndex(
        IReadOnlyList<StripDragSlot> slots,
        List<int> order,
        int anchorSlot,
        bool after,
        bool dropUngroup)
    {
        if (anchorSlot < 0) return after ? order.Count : 0;
        var anchor = slots[anchorSlot];
        if (!string.IsNullOrEmpty(anchor.GroupId) && (dropUngroup || anchor.IsGroupHeader))
        {
            if (after)
                return order.FindLastIndex(idx => string.Equals(slots[idx].GroupId, anchor.GroupId, StringComparison.Ordinal)) + 1;
            var header = order.FindIndex(idx => idx == anchorSlot);
            return Math.Max(0, header + (dropUngroup ? 0 : 1));
        }
        var orderIdx = order.FindIndex(idx => idx == anchorSlot);
        return Math.Clamp(orderIdx + (after ? 1 : 0), 0, order.Count);
    }

    private void BeginDragMove(PointerEvent e)
    {
        if (!_dragSlotIsGroup && _dragSlotIndex < 0 && _dragIndex < 0) return;
        if ((e.Buttons & PointerButtons.Left) == 0)
        {
            ClearDragState(releaseCapture: true, invalidate: _isReordering);
            return;
        }
        _dragPointerX = e.Position.X;
        _dragPointerY = e.Position.Y;

        if (!_isReordering)
        {
            if (Math.Abs(e.Position.X - _dragStartX) <= FileDragService.DragStartThresholdPx
                && Math.Abs(e.Position.Y - _dragStartY) <= FileDragService.DragStartThresholdPx)
                return;

            // Snapshot exact rendered positions of every visible slot right as drag starts.
            var trackRect = _trackRef.Current?.GetBoundingClientRect() ?? default;
            _dragTrackOriginX = trackRect.X;
            _dragTrackOriginY = trackRect.Y;
            var snap = new StripDragSlot[_renderedSlots.Count];
            var totalW = 0f;
            var matchedSlot = -1;
            var pressedRectX = 0f;
            for (var k = 0; k < _renderedSlots.Count; k++)
            {
                var meta = _renderedSlots[k];
                var rect = k < _renderedSlotRefs.Count && _renderedSlotRefs[k].Current is { } el
                    ? el.GetBoundingClientRect()
                    : default;
                var baseX = rect.Width > 0 ? rect.X - trackRect.X : totalW;
                var w = rect.Width > 0 ? rect.Width : meta.Width;
                snap[k] = meta with { BaseX = baseX, Width = w };
                totalW += w;
                if ((_dragSlotIsGroup && meta.IsGroupHeader && string.Equals(meta.GroupId, _dragGroupId, StringComparison.Ordinal))
                    || (!_dragSlotIsGroup && !meta.IsGroupHeader && meta.TabIndex == _dragIndex))
                {
                    matchedSlot = k;
                    pressedRectX = rect.Width > 0 ? rect.X : trackRect.X + baseX;
                }
            }
            if (matchedSlot < 0 || snap.Length == 0)
            {
                ClearDragState(releaseCapture: false, invalidate: false);
                return;
            }
            _dragSnapshotSlots = snap;
            _dragSlotIndex = matchedSlot;
            _dragTrackTotalWidth = totalW;
            _grabOffset = _dragStartX - pressedRectX;
            _isReordering = true;
            if (_dragPointerId >= 0)
                _stripRef.Current?.SetPointerCapture(_dragPointerId);
        }

        var localX = e.Position.X - _dragTrackOriginX;
        var localY = e.Position.Y - _dragTrackOriginY;
        var draggedW = 0f;
        var draggedSlot = _dragSnapshotSlots[_dragSlotIndex];
        for (var k = 0; k < _dragSnapshotSlots.Length; k++)
        {
            var s = _dragSnapshotSlots[k];
            if (k == _dragSlotIndex || (draggedSlot.IsGroupHeader && !string.IsNullOrEmpty(draggedSlot.GroupId)
                && string.Equals(s.GroupId, draggedSlot.GroupId, StringComparison.Ordinal)))
                draggedW += s.Width;
        }
        _dragOutsideEdge = localX < 0f ? -1 : localX > _dragTrackTotalWidth ? 1 : 0;
        var forceUngroup = _dragOutsideEdge != 0 || localY < -8f || localY > TabHeight + 12f;
        var dragX = Math.Clamp(localX - _grabOffset, 0f, Math.Max(0f, _dragTrackTotalWidth - draggedW));
        _liveDragPreview = ComputeDragPreview(_dragSnapshotSlots, _dragSlotIndex, dragX, localX, forceUngroup);
        Invalidate();
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        var hasWallpaper = HasWallpaper;
        var strip = new Div
        {
            Ref = _stripRef,
            Style = $"flex:1;min-width:0;height:{StripHeight:0.#}px;display:flex;flex-direction:row;align-items:flex-end;gap:0;overflow:visible;position:relative;z-index:0;",
            OnPointerMove = BeginDragMove,
            OnPointerUp = e =>
            {
                var wasDragging = _isReordering;
                var moveReq = _liveDragPreview?.MoveRequest;
                var outside = _dragOutsideEdge;
                ClearDragState(releaseCapture: true, invalidate: wasDragging);
                if (!wasDragging) return;

                _suppressClickAfterDrag = true;
                _suppressClickUntilTickMs = Environment.TickCount64 + 120;
                if (moveReq == null) return;
                if (outside != 0 && !moveReq.DraggedIsGroup)
                {
                    moveReq = moveReq with
                    {
                        AnchorIsGroup = false,
                        AnchorTabIndex = -1,
                        AnchorGroupId = null,
                        After = outside > 0,
                        Ungroup = true
                    };
                }
                if (OnMoveStripItem != null)
                {
                    OnMoveStripItem(moveReq);
                }
                else if (!moveReq.DraggedIsGroup && !moveReq.AnchorIsGroup && moveReq.AnchorTabIndex >= 0
                    && moveReq.AnchorTabIndex != moveReq.DraggedTabIndex)
                {
                    OnReorder?.Invoke(moveReq.DraggedTabIndex, moveReq.AnchorTabIndex);
                }
            },
            OnPointerCancel = _ => ClearDragState(releaseCapture: true, invalidate: true)
        };

        _tabRefs.Clear();
        _groupHeaderRefs.Clear();
        _renderedSlots.Clear();
        _renderedSlotRefs.Clear();
        var groupLookup = BuildGroupLookup();
        SyncGroupAnimations(groupLookup);

        var hasExplicitViewport = ViewportWidth > 0f;
        var effectiveViewport = hasExplicitViewport ? ViewportWidth : _measuredStripWidth;
        var hasViewport = effectiveViewport > 0f;
        var widths = ComputeAdaptiveTabWidths(
            Tabs,
            groupLookup,
            effectiveViewport,
            out var isOverflowing,
            _groupMotion.IsAnimating);

        if (!hasExplicitViewport)
        {
            // Zero-interaction width probe tracks live strip resizes (window resize, right cluster updates)
            // when the host does not pass ViewportWidth explicitly.
            strip.Children.Add(new DrawingSurface
            {
                Style = "position:absolute;left:0;right:0;top:0;height:1px;pointer-events:none;",
                Draw = ctx =>
                {
                    if (ViewportWidth > 0f) return;
                    var w = ctx.ContentBox.Width;
                    if (w <= 1f || MathF.Abs(w - _measuredStripWidth) <= 1f || _measureQueued) return;
                    _measureQueued = true;
                    Dispatcher.UIThread.Post(() =>
                    {
                        _measureQueued = false;
                        if (!IsMounted || ViewportWidth > 0f) return;
                        var measured = _stripRef.Current?.GetBoundingClientRect().Width ?? 0f;
                        var liveW = measured > 1f ? measured : w;
                        if (liveW > 1f && MathF.Abs(liveW - _measuredStripWidth) > 1f)
                        {
                            _measuredStripWidth = liveW;
                            Invalidate();
                        }
                    });
                }
            });
        }

        // Compute concrete widths for animating group clips even before ViewportWidth is measured.
        var fallbackViewport = effectiveViewport > 0f ? effectiveViewport : (Root?.ViewportSize.Width ?? 0f);
        var slideWidths = effectiveViewport > 0f || fallbackViewport <= 0f
            ? widths
            : ComputeAdaptiveTabWidths(Tabs, groupLookup, fallbackViewport, out _, _groupMotion.IsAnimating);

        var scrollerOverflow = isOverflowing ? "overflow-x:auto;overflow-y:hidden;" : "overflow:visible;";
        var scrollerFlex = isOverflowing ? "flex:1 1 0%;" : "flex:0 1 auto;";
        var scroller = new Div
        {
            Style = $"{scrollerFlex}min-width:0;max-width:calc(100% - {NewTabReserveWidth:0.#}px);height:{StripHeight:0.#}px;padding-top:{TopMargin:0.#}px;box-sizing:border-box;display:flex;flex-direction:row;align-items:flex-end;{scrollerOverflow}"
        };

        var track = new Div
        {
            Ref = _trackRef,
            Style = $"display:flex;flex-direction:row;align-items:flex-end;height:{TabHeight:0.#}px;gap:0;flex-shrink:0;min-width:0;overflow:visible;"
        };

        var slotCursor = 0;
        var neighborTrans = MotionHelpers.PrefersReducedMotion
            ? ""
            : "transition:transform 160ms cubic-bezier(0.2, 0.9, 0.2, 1);";
        string ComputeSlotDragStyle(int slotIdx, bool isDragged)
        {
            if (!_isReordering || _liveDragPreview is not { } preview
                || slotIdx < 0 || slotIdx >= preview.TargetPositions.Length
                || slotIdx >= _dragSnapshotSlots.Length)
                return "";
            var dx = preview.TargetPositions[slotIdx] - _dragSnapshotSlots[slotIdx].BaseX;
            if (isDragged)
                return $"transform:translateX({dx:0.##}px);z-index:20;";
            return $"transform:translateX({dx:0.##}px);{neighborTrans}";
        }

        var groupCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in Tabs)
        {
            if (t.IsGroupHeader) continue;
            if (!string.IsNullOrEmpty(t.GroupId))
                groupCounts[t.GroupId] = groupCounts.GetValueOrDefault(t.GroupId) + 1;
        }

        string? lastGroupId = null;
        var prevPlainUngrouped = false;
        var isDragging = _dragIndex >= 0 || _isReordering;
        var tabCount = Tabs.Count;
        var i = 0;
        while (i < tabCount)
        {
            var tab = Tabs[i];

            if (tab.IsGroupHeader)
            {
                var headerGroupId = !string.IsNullOrEmpty(tab.GroupId) ? tab.GroupId : tab.Id;
                var headerColor = tab.GroupColor ?? tab.GroupLineColorHex ?? "#286BF5";
                var headerName = !string.IsNullOrEmpty(tab.GroupName) ? tab.GroupName : tab.Title;
                var headerCollapsed = groupLookup.TryGetValue(headerGroupId, out var gInfo)
                    ? gInfo.IsCollapsed
                    : tab.GroupCollapsed;
                var headerCount = groupCounts.GetValueOrDefault(headerGroupId, 0);
                var headerSeparated = i > 0 && !string.Equals(lastGroupId, headerGroupId, StringComparison.Ordinal);
                var headerAnimating = _groupMotion.IsAnimating(headerGroupId);
                var headerExpansion = _groupMotion.GetExpansion(headerGroupId);
                var headerSlotIdx = slotCursor++;
                var isDraggedHeader = _isReordering && _dragSlotIsGroup && string.Equals(_dragGroupId, headerGroupId, StringComparison.Ordinal);
                var isDropPreviewHeader = _isReordering && !_dragSlotIsGroup && headerCollapsed
                    && string.Equals(_liveDragPreview?.PreviewGroupId, headerGroupId, StringComparison.Ordinal);
                var headerDragStyle = ComputeSlotDragStyle(headerSlotIdx, isDraggedHeader);
                var headerEl = BuildGroupHeaderPill(
                    headerGroupId,
                    headerName,
                    headerColor,
                    headerCollapsed,
                    tab.IsActive || GroupContainsActiveTab(headerGroupId),
                    headerCount,
                    headerSeparated,
                    showTopLine: !headerCollapsed || isDropPreviewHeader || (headerAnimating && headerExpansion > 0.001),
                    extraStyle: headerDragStyle,
                    isDropPreview: isDropPreviewHeader,
                    out var headerRef);
                _renderedSlots.Add(new StripDragSlot(true, -1, headerGroupId, headerColor, 0f, EstimateGroupPillWidth(headerName) + GroupPillRightMargin));
                _renderedSlotRefs.Add(headerRef);
                track.Children.Add(headerEl);
                lastGroupId = headerGroupId;
                prevPlainUngrouped = false;
                i++;
                continue;
            }

            var group = ResolveGroup(tab, groupLookup);
            var groupId = group?.Id;
            var groupColor = group?.ColorHex ?? tab.GroupColor;
            var isGroupCollapsed = group?.IsCollapsed ?? tab.GroupCollapsed;

            if (!string.IsNullOrEmpty(groupId))
            {
                var enteringGroup = !string.Equals(lastGroupId, groupId, StringComparison.Ordinal) || tab.IsGroupStart;
                var isAnimatingGroup = _groupMotion.IsAnimating(groupId);
                var expansion = _groupMotion.GetExpansion(groupId);
                if (enteringGroup)
                {
                    var countInGroup = groupCounts.GetValueOrDefault(groupId, 1);
                    var pillLabel = !string.IsNullOrEmpty(group?.Name) ? group.Name : groupId;
                    var groupHasActive = GroupContainsActiveTab(groupId);
                    var headerSlotIdx = slotCursor++;
                    var isDraggedHeader = _isReordering && _dragSlotIsGroup && string.Equals(_dragGroupId, groupId, StringComparison.Ordinal);
                    var isDropPreviewHeader = _isReordering && !_dragSlotIsGroup && isGroupCollapsed
                        && string.Equals(_liveDragPreview?.PreviewGroupId, groupId, StringComparison.Ordinal);
                    var headerDragStyle = ComputeSlotDragStyle(headerSlotIdx, isDraggedHeader);
                    var headerEl = BuildGroupHeaderPill(
                        groupId,
                        pillLabel,
                        groupColor ?? "#286BF5",
                        isGroupCollapsed,
                        groupHasActive,
                        countInGroup,
                        i > 0,
                        showTopLine: !isGroupCollapsed || isDropPreviewHeader || (isAnimatingGroup && expansion > 0.001),
                        extraStyle: headerDragStyle,
                        isDropPreview: isDropPreviewHeader,
                        out var headerRef);
                    _renderedSlots.Add(new StripDragSlot(true, -1, groupId, groupColor ?? "#286BF5", 0f, EstimateGroupPillWidth(pillLabel) + GroupPillRightMargin));
                    _renderedSlotRefs.Add(headerRef);
                    track.Children.Add(headerEl);
                }

                // Collect contiguous member run for this group so animating members slide rigidly together.
                var runStart = i;
                var runEnd = runStart;
                while (runEnd < tabCount)
                {
                    var candidate = Tabs[runEnd];
                    if (candidate.IsGroupHeader) break;
                    var candGroup = ResolveGroup(candidate, groupLookup);
                    if (!string.Equals(candGroup?.Id, groupId, StringComparison.Ordinal)) break;
                    if (runEnd > runStart && candidate.IsGroupStart) break;
                    runEnd++;
                }

                lastGroupId = groupId;
                prevPlainUngrouped = false;
                i = runEnd;

                if (isGroupCollapsed && !isAnimatingGroup)
                    continue;
                if (isAnimatingGroup && expansion <= 0.001 && isGroupCollapsed)
                    continue;

                if (isAnimatingGroup)
                {
                    var totalW = 0f;
                    for (var r = runStart; r < runEnd; r++)
                        totalW += slideWidths[r] > 0f ? slideWidths[r] : EstimatePreferredTabWidth(Tabs[r]);
                    var clipW = totalW * (float)expansion;

                    var groupClip = new Div
                    {
                        Style = $"display:flex;flex-direction:row;align-items:flex-end;height:{TabHeight:0.#}px;width:{clipW:0.##}px;min-width:0;max-width:{clipW:0.##}px;flex:0 0 {clipW:0.##}px;overflow:hidden;opacity:1;{(isGroupCollapsed ? "pointer-events:none;" : "")}"
                    };
                    var innerTrack = new Div
                    {
                        Style = $"display:flex;flex-direction:row;align-items:flex-end;height:{TabHeight:0.#}px;width:{totalW:0.##}px;flex:0 0 {totalW:0.##}px;opacity:1;transform:translateX({clipW - totalW:0.##}px);"
                    };
                    for (var r = runStart; r < runEnd; r++)
                    {
                        var rTab = Tabs[r];
                        var rWidth = slideWidths[r] > 0f ? slideWidths[r] : EstimatePreferredTabWidth(rTab);
                        var rLineColor = rTab.GroupLineColorHex ?? groupColor;
                        var el = BuildTabElement(
                            r,
                            rTab,
                            groupId,
                            groupColor,
                            rLineColor,
                            rWidth,
                            forceFixedWidth: true,
                            isOverflowing: false,
                            isGroupSeparated: false,
                            showLeftDivider: false,
                            dark: dark,
                            hasWallpaper: hasWallpaper,
                            dragExtraStyle: "",
                            isDraggedMember: false,
                            out _);
                        innerTrack.Children.Add(el);
                    }
                    groupClip.Children.Add(innerTrack);
                    track.Children.Add(groupClip);
                }
                else
                {
                    for (var r = runStart; r < runEnd; r++)
                    {
                        var rTab = Tabs[r];
                        var rLineColor = rTab.GroupLineColorHex ?? groupColor;
                        var mSlotIdx = slotCursor++;
                        var isDraggedMember = _isReordering && (
                            (_dragSlotIsGroup && string.Equals(_dragGroupId, groupId, StringComparison.Ordinal)) ||
                            (!_dragSlotIsGroup && _dragIndex == r));
                        var mDragStyle = ComputeSlotDragStyle(mSlotIdx, isDraggedMember);
                        var el = BuildTabElement(
                            r,
                            rTab,
                            groupId,
                            groupColor,
                            rLineColor,
                            widths[r],
                            forceFixedWidth: hasViewport,
                            isOverflowing: isOverflowing,
                            isGroupSeparated: false,
                            showLeftDivider: false,
                            dark: dark,
                            hasWallpaper: hasWallpaper,
                            dragExtraStyle: mDragStyle,
                            isDraggedMember: isDraggedMember,
                            out var mRef);
                        _renderedSlots.Add(new StripDragSlot(false, r, groupId, groupColor, 0f, widths[r]));
                        _renderedSlotRefs.Add(mRef);
                        track.Children.Add(el);
                    }
                }
                continue;
            }

            // Plain ungrouped tab.
            var isGroupSeparated = !string.IsNullOrEmpty(lastGroupId);
            var isCurrentHovered = _hoverIndex == i || _dropHoverTabIndex == i;
            var isCurrentPlain = !tab.IsActive && !isCurrentHovered;
            var showLeftDivider = !isDragging && prevPlainUngrouped && isCurrentPlain;

            var uSlotIdx = slotCursor++;
            var isDraggedUngrouped = _isReordering && !_dragSlotIsGroup && _dragIndex == i;
            var uDragStyle = ComputeSlotDragStyle(uSlotIdx, isDraggedUngrouped);
            var ungroupedEl = BuildTabElement(
                i,
                tab,
                groupId: null,
                groupColor: tab.GroupColor,
                groupLineColor: tab.GroupLineColorHex ?? tab.GroupColor,
                computedWidth: widths[i],
                forceFixedWidth: hasViewport,
                isOverflowing: isOverflowing,
                isGroupSeparated: isGroupSeparated,
                showLeftDivider: showLeftDivider,
                dark: dark,
                hasWallpaper: hasWallpaper,
                dragExtraStyle: uDragStyle,
                isDraggedMember: isDraggedUngrouped,
                out var uRef);
            _renderedSlots.Add(new StripDragSlot(false, i, null, null, 0f, widths[i]));
            _renderedSlotRefs.Add(uRef);
            track.Children.Add(ungroupedEl);

            lastGroupId = null;
            prevPlainUngrouped = isCurrentPlain;
            i++;
        }

        scroller.Children.Add(track);
        strip.Children.Add(scroller);

        // 32x32 '+' NewTabButton vertically centered inside the 44px row (center y=22px).
        if (OnNewTab != null)
        {
            var addWrap = new Div
            {
                Style = "width:32px;height:32px;margin:6px 2px 6px 6px;align-self:center;display:flex;align-items:center;justify-content:center;flex-shrink:0;position:relative;z-index:2;",
                OnPointerDown = e => e.StopPropagation()
            };
            var addBtn = GlobalControls.Button(
                null,
                OnNewTab,
                "ghost",
                iconPath: AppIcons.Plus,
                iconSize: 14,
                title: "新建页签 (⌘T)",
                isIconOnly: true);
            addBtn.Style = "width:32px;height:32px;min-width:32px;min-height:32px;border-radius:8px;padding:0;";
            addWrap.Children.Add(addBtn);
            strip.Children.Add(addWrap);
        }

        return strip;
    }

    private Div BuildTabElement(
        int idx,
        ChromiumTabItem tab,
        string? groupId,
        string? groupColor,
        string? groupLineColor,
        float computedWidth,
        bool forceFixedWidth,
        bool isOverflowing,
        bool isGroupSeparated,
        bool showLeftDivider,
        bool dark,
        bool hasWallpaper,
        string dragExtraStyle,
        bool isDraggedMember,
        out Ref<Element> tabRefOut)
    {
        var isHovered = _hoverIndex == idx;
        var isDropHovered = _dropHoverTabIndex == idx;
        var isActiveDragTab = _isReordering && !_dragSlotIsGroup && _dragIndex == idx;
        var isDragPreview = tab.IsDragPreview || isActiveDragTab;
        var effectiveLineColor = isActiveDragTab
            ? _liveDragPreview?.PreviewGroupColor
            : (isDraggedMember ? groupLineColor : groupLineColor);

        string widthStyle;
        if (tab.IsPinned)
        {
            widthStyle = $"flex:0 0 {PinnedTabWidth:0.#}px;width:{PinnedTabWidth:0.#}px;min-width:{PinnedTabWidth:0.#}px;max-width:{PinnedTabWidth:0.#}px;";
        }
        else if (forceFixedWidth || isOverflowing)
        {
            var w = Math.Max(MinTabWidth, computedWidth);
            widthStyle = $"flex:0 0 {w:0.##}px;width:{w:0.##}px;min-width:{w:0.##}px;max-width:{w:0.##}px;";
        }
        else
        {
            var pref = EstimatePreferredTabWidth(tab);
            widthStyle = $"flex:0 0 {pref:0.##}px;width:{pref:0.##}px;min-width:{pref:0.##}px;max-width:{pref:0.##}px;";
        }

        var sepMargin = isGroupSeparated ? $"margin-left:{GroupSeparatorGap:0.#}px;" : "";
        var zIndex = isDraggedMember ? 20 : (tab.IsActive ? 3 : isHovered || isDropHovered ? 2 : 0);

        var capturedTabId = tab.Id;
        var capturedIsActive = tab.IsActive;
        var capturedCanClose = tab.CanClose;
        void HandleTabDragOver(global::AwAUI.UI.DragEvent e)
        {
            e.Effect = DragDropEffects.None;
            e.StopPropagation();
            e.PreventDefault();
            if (_dropHoverTabIndex != idx)
            {
                _dropHoverTabIndex = idx;
                Invalidate();
            }
            if (!capturedIsActive)
            {
                _tabHoverSwitch.Schedule($"tab:{capturedTabId}:{idx}", () => OnSelect?.Invoke(idx));
            }
        }

        var tabRef = new Ref<Element>();
        tabRefOut = tabRef;
        _tabRefs.Add((idx, tabRef));
        var wrap = new Div
        {
            Ref = tabRef,
            Style = $"position:relative;{widthStyle}{sepMargin}height:{TabHeight:0.#}px;display:flex;align-items:center;cursor:pointer;z-index:{zIndex};box-sizing:border-box;{dragExtraStyle}",
            OnClick = e =>
            {
                e.StopPropagation();
                if (ConsumeSuppressedClickAfterDrag())
                    return;
                OnSelect?.Invoke(idx);
            },
            OnPointerEnter = _ =>
            {
                if (_hoverIndex != idx)
                {
                    _hoverIndex = idx;
                    _paintSeq++;
                    Invalidate();
                }
            },
            OnPointerLeave = _ =>
            {
                if (_hoverIndex == idx || _hoverCloseIndex == idx)
                {
                    if (_hoverIndex == idx) _hoverIndex = -1;
                    if (_hoverCloseIndex == idx) _hoverCloseIndex = -1;
                    _paintSeq++;
                    Invalidate();
                }
            },
            OnPointerDown = e =>
            {
                if (e.Button == PointerButtons.Right)
                {
                    e.StopPropagation();
                    OnTabContextMenu?.Invoke(idx, e.Position);
                    return;
                }
                if (e.Button == PointerButtons.Middle)
                {
                    e.StopPropagation();
                    if (capturedCanClose) OnClose?.Invoke(idx);
                    return;
                }
                if (e.Button == PointerButtons.Left)
                {
                    e.StopPropagation();
                    _dragIndex = idx;
                    _dragSlotIndex = -1;
                    _dragSlotIsGroup = false;
                    _dragGroupId = groupId;
                    _dragStartX = e.Position.X;
                    _dragStartY = e.Position.Y;
                    _dragPointerX = e.Position.X;
                    _dragPointerY = e.Position.Y;
                    _isReordering = false;
                    _suppressClickAfterDrag = false;
                    _suppressClickUntilTickMs = 0;
                    _liveDragPreview = null;
                    _dragPointerId = e.PointerId;
                }
            },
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
        if (!string.IsNullOrEmpty(tab.Tooltip))
            wrap.Attributes["title"] = tab.Tooltip;
        else if (!string.IsNullOrEmpty(tab.Title))
            wrap.Attributes["title"] = tab.Title;

        // Stable keyed background slot so hovering or switching active state never shifts inner/closeBtn index.
        var bgLayer = new Div
        {
            Key = "tab-bg",
            Style = "position:absolute;inset:0;pointer-events:none;overflow:visible;"
        };

        // Active or hovered curved Chromium silhouette rendered via 4x-downsampled cached bitmap.
        if (tab.IsActive)
        {
            var capturedLineColor = effectiveLineColor ?? "";
            var capturedWallpaper = hasWallpaper;
            var capturedWallpaperBitmap = capturedWallpaper ? WallpaperBitmap : null;
            var capturedWallpaperRevision = capturedWallpaper ? WallpaperRevision : 0;
            var paintVersion = _paintSeq * 131
                + capturedWallpaperRevision * 17
                + (dark ? 1 : 0)
                + (capturedWallpaper ? 2 : 0)
                + (capturedWallpaperBitmap != null ? 4 : 0)
                + StringComparer.Ordinal.GetHashCode(capturedLineColor) * 7;
            bgLayer.Children.Add(new DrawingSurface
            {
                Key = "tab-bg-active",
                Ref = _activeTabSurfaceRef,
                Style = $"position:absolute;top:-{ActiveShadowPad:0.#}px;bottom:-1px;left:-{BottomRadius + ActiveShadowPad:0.#}px;right:-{BottomRadius + ActiveShadowPad:0.#}px;pointer-events:none;",
                ClipToBounds = false,
                PaintVersion = paintVersion,
                Draw = ctx =>
                {
                    var isDarkNow = ThemeStylesheet.IsDark;
                    var w = ctx.ContentBox.Width;
                    var h = ctx.ContentBox.Height;
                    if (w <= 1f || h <= 1f) return;

                    if (capturedWallpaper)
                    {
                        PaintWallpaperActiveTab(
                            ctx.DrawingContext,
                            w,
                            h,
                            isDarkNow,
                            capturedLineColor,
                            _activeTabSurfaceRef.Current,
                            Root?.ViewportSize ?? default,
                            capturedWallpaperBitmap);
                    }
                    else
                    {
                        var bmp = GetOrBuildSilhouetteBitmap(
                            w,
                            h,
                            isDarkNow,
                            isActive: true,
                            hasWallpaper: false,
                            isHovered: false,
                            isLineInset: true,
                            capturedLineColor);
                        ctx.DrawingContext.DrawImage(
                            bmp,
                            new global::AwAUI.Rect(0f, 0f, w, h),
                            ImageSampling.Linear,
                            1f);
                    }
                }
            });
        }
        else if (isHovered || isActiveDragTab)
        {
            var capturedLineColor = effectiveLineColor ?? "";
            var capturedInset = isDragPreview;
            var useElevatedSurface = isActiveDragTab;
            var paintVersion = _paintSeq * 131
                + (dark ? 1 : 0)
                + (useElevatedSurface ? 16 : 4)
                + (capturedInset ? 8 : 0)
                + StringComparer.Ordinal.GetHashCode(capturedLineColor) * 7;
            var surfaceStyle = useElevatedSurface
                ? $"position:absolute;top:-{ActiveShadowPad:0.#}px;bottom:-1px;left:-{BottomRadius + ActiveShadowPad:0.#}px;right:-{BottomRadius + ActiveShadowPad:0.#}px;pointer-events:none;"
                : $"position:absolute;top:0;bottom:{ContentBandHeight:0.#}px;left:-{BottomRadius:0.#}px;right:-{BottomRadius:0.#}px;pointer-events:none;";
            bgLayer.Children.Add(new DrawingSurface
            {
                Key = "tab-bg-hover",
                Style = surfaceStyle,
                ClipToBounds = false,
                PaintVersion = paintVersion,
                Draw = ctx =>
                {
                    var isDarkNow = ThemeStylesheet.IsDark;
                    var w = ctx.ContentBox.Width;
                    var h = ctx.ContentBox.Height;
                    if (w <= 1f || h <= 1f) return;
                    var bmp = GetOrBuildSilhouetteBitmap(
                        w,
                        h,
                        isDarkNow,
                        isActive: useElevatedSurface,
                        hasWallpaper: false,
                        isHovered: !useElevatedSurface,
                        isLineInset: capturedInset,
                        capturedLineColor);
                    ctx.DrawingContext.DrawImage(
                        bmp,
                        new global::AwAUI.Rect(0f, 0f, w, h),
                        ImageSampling.Linear,
                        1f);
                }
            });
        }
        else
        {
            // 1px x 16px inactive divider at current tab's left edge between plain ungrouped tabs.
            if (showLeftDivider)
            {
                bgLayer.Children.Add(new Div
                {
                    Key = "tab-bg-divider",
                    Style = $"position:absolute;left:0;top:{(TabHeight - ContentBandHeight - 16f) / 2f:0.#}px;width:1px;height:16px;background:var(--workspace-divider);pointer-events:none;"
                });
            }

            // Sharp 2px top group accent line (full-width on ordinary members, inset 6px on drag-preview).
            if (!string.IsNullOrEmpty(effectiveLineColor))
            {
                var lineInset = isDragPreview ? "6px" : "0";
                bgLayer.Children.Add(new Div
                {
                    Key = "tab-bg-line",
                    Style = $"position:absolute;left:{lineInset};right:{lineInset};top:2px;height:2px;background:{effectiveLineColor};pointer-events:none;"
                });
            }
        }

        wrap.Children.Add(bgLayer);

        // Tab title content matching Grid.tab-title-content (Margin="10,0,4,2", ColumnSpacing="7").
        var innerPad = tab.IsPinned ? "0 6px 2px 6px" : "0 4px 2px 10px";
        var inner = new Div
        {
            Key = "tab-inner",
            Style = $"position:relative;z-index:2;flex:1;min-width:0;height:100%;display:flex;flex-direction:row;align-items:center;justify-content:{(tab.IsPinned ? "center" : "flex-start")};gap:7px;padding:{innerPad};overflow:hidden;box-sizing:border-box;"
        };

        var iconFg = tab.IsActive
            ? (dark ? "#D1D5DB" : "#4A505A")
            : (dark ? "#A4AAB5" : "#4A505A");
        inner.Children.Add(FluentIcon.CreatePathIcon(tab.IconPath, 14, iconFg));

        if (tab.IsPinned)
        {
            inner.Children.Add(new Div
            {
                Key = "tab-pin-badge",
                Style = "position:absolute;top:4px;right:4px;display:flex;align-items:center;justify-content:center;pointer-events:none;",
                Children = { FluentIcon.CreatePathIcon(AppIcons.Pin, 8, dark ? "#8AB4FF" : "#2463D4") }
            });
        }
        else
        {
            var titleFg = tab.IsActive || isHovered ? "var(--text-primary)" : "var(--text-secondary)";
            inner.Children.Add(new Span(tab.Title)
            {
                Key = "tab-title",
                Style = $"display:block;flex:1;min-width:0;font-size:13px;line-height:20px;font-weight:{(tab.IsActive ? "500" : "400")};color:{titleFg};overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });

            if (tab.CanClose)
            {
                var isCloseHovered = _hoverCloseIndex == idx;
                var closeBg = isCloseHovered
                    ? (dark ? "#363D48" : "#E0E4EA")
                    : "transparent";
                var closeGlyphColor = isCloseHovered
                    ? (dark ? "#ECEEF2" : "#1D1D1F")
                    : (dark ? "#A4AAB5" : "#59606B");

                var closeBtn = new Div
                {
                    Key = "tab-close",
                    Style = $"width:22px;height:22px;min-width:22px;min-height:22px;display:flex;align-items:center;justify-content:center;border-radius:4px;background:{closeBg};flex-shrink:0;transition:background-color 110ms ease;",
                    OnPointerDown = e => e.StopPropagation(),
                    OnPointerEnter = _ =>
                    {
                        if (_hoverCloseIndex != idx)
                        {
                            _hoverCloseIndex = idx;
                            Invalidate();
                        }
                    },
                    OnPointerLeave = _ =>
                    {
                        if (_hoverCloseIndex == idx)
                        {
                            _hoverCloseIndex = -1;
                            Invalidate();
                        }
                    },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        OnClose?.Invoke(idx);
                    }
                };
                closeBtn.Attributes["title"] = "关闭页签";
                closeBtn.Children.Add(FluentIcon.CreatePathIcon(AppIcons.Close, 10, closeGlyphColor));
                inner.Children.Add(closeBtn);
            }
        }

        wrap.Children.Add(inner);
        if (isDropHovered)
        {
            wrap.Children.Add(new Div
            {
                Key = "tab-drop-ring",
                Style = "position:absolute;inset:0;border-radius:10px 10px 0 0;box-shadow:inset 0 0 0 1.5px var(--accent);pointer-events:none;z-index:5;"
            });
        }

        return wrap;
    }

    private void RaiseToggleGroup(string groupId)
    {
        OnGroupToggleCollapse?.Invoke(groupId);
        OnToggleGroup?.Invoke(groupId);
    }

    private Node BuildGroupHeaderPill(
        string groupId,
        string name,
        string colorHex,
        bool isCollapsed,
        bool isActive,
        int tabCount,
        bool separateBefore,
        bool showTopLine,
        string extraStyle,
        bool isDropPreview,
        out Ref<Element> headerRefOut)
    {
        var sepMargin = separateBefore ? $"margin-left:{GroupSeparatorGap:0.#}px;" : "";
        var headerRef = new Ref<Element>();
        headerRefOut = headerRef;
        _groupHeaderRefs.Add((groupId, colorHex, headerRef));
        var pillWrap = new Div
        {
            Ref = headerRef,
            Style = $"display:flex;flex-direction:column;align-items:stretch;justify-content:center;height:{TabHeight:0.#}px;padding:6px {GroupPillRightMargin:0.#}px 8px 0;{sepMargin}flex-shrink:0;position:relative;z-index:3;box-sizing:border-box;{extraStyle}"
        };

        // Sharp 2px top accent line in a stable keyed slot so collapse/expand never shifts pill index.
        var headerBg = new Div
        {
            Key = "group-bg",
            Style = "position:absolute;inset:0;pointer-events:none;overflow:visible;"
        };
        if (showTopLine)
        {
            headerBg.Children.Add(new Div
            {
                Key = "group-top-line",
                Style = $"position:absolute;left:0;right:0;top:2px;height:2px;background:{colorHex};pointer-events:none;"
            });
        }
        pillWrap.Children.Add(headerBg);

        var activeRing = isCollapsed && isActive
            ? "box-shadow:0 0 0 1.5px rgba(255,255,255,0.72),0 1px 4px rgba(0,0,0,0.22);"
            : (isDropPreview ? "box-shadow:0 0 0 2px var(--accent);" : "");
        var pill = new Div
        {
            Key = "group-pill",
            Style = $"height:20px;min-width:{GroupPillMinWidth:0.#}px;max-width:{GroupPillMaxWidth:0.#}px;padding:0 6px;border-radius:4px;background:{colorHex};{activeRing}display:flex;flex-direction:row;align-items:center;justify-content:center;cursor:pointer;box-sizing:border-box;",
            OnClick = e =>
            {
                e.StopPropagation();
                if (ConsumeSuppressedClickAfterDrag())
                    return;
                RaiseToggleGroup(groupId);
            },
            OnPointerDown = e =>
            {
                e.StopPropagation();
                if (e.Button == global::AwAUI.Platform.PointerButtons.Right)
                {
                    OnGroupContextMenu?.Invoke(groupId, e.Position);
                    return;
                }
                if (e.Button == global::AwAUI.Platform.PointerButtons.Left)
                {
                    _dragIndex = -1;
                    _dragSlotIndex = -1;
                    _dragSlotIsGroup = true;
                    _dragGroupId = groupId;
                    _dragStartX = e.Position.X;
                    _dragStartY = e.Position.Y;
                    _dragPointerX = e.Position.X;
                    _dragPointerY = e.Position.Y;
                    _isReordering = false;
                    _suppressClickAfterDrag = false;
                    _suppressClickUntilTickMs = 0;
                    _liveDragPreview = null;
                    _dragPointerId = e.PointerId;
                }
            }
        };
        pill.Attributes["title"] = isCollapsed
            ? $"展开分组「{name}」（{tabCount}）"
            : $"折叠分组「{name}」";

        pill.Children.Add(new Span(name)
        {
            Key = "group-pill-label",
            Style = $"display:block;min-width:0;font-size:13px;line-height:20px;font-weight:{(isActive ? "600" : "500")};color:#FFFFFF;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
        });

        pillWrap.Children.Add(pill);
        return pillWrap;
    }

    private bool GroupContainsActiveTab(string groupId)
    {
        for (var i = 0; i < Tabs.Count; i++)
        {
            var t = Tabs[i];
            if (!t.IsGroupHeader && t.IsActive && string.Equals(t.GroupId, groupId, StringComparison.Ordinal))
                return true;
        }
        return false;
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

    private static TabGroupInfo? ResolveGroup(ChromiumTabItem tab, IReadOnlyDictionary<string, TabGroupInfo> lookup)
    {
        if (string.IsNullOrEmpty(tab.GroupId))
            return null;
        if (lookup.TryGetValue(tab.GroupId, out var info))
            return info;
        return new TabGroupInfo(
            tab.GroupId,
            !string.IsNullOrEmpty(tab.GroupName) ? tab.GroupName : tab.GroupId,
            tab.GroupColor ?? tab.GroupLineColorHex ?? "#286BF5",
            tab.GroupCollapsed);
    }

    private static global::AwAUI.Graphics.Bitmap GetOrBuildSilhouetteBitmap(
        float width,
        float height,
        bool dark,
        bool isActive,
        bool hasWallpaper,
        bool isHovered,
        bool isLineInset,
        string groupLineColor)
    {
        var widthPx = Math.Max(1, (int)MathF.Round(width * SilhouetteScale));
        var heightPx = Math.Max(1, (int)MathF.Round(height * SilhouetteScale));
        var key = new SilhouetteCacheKey(widthPx, heightPx, dark, isActive, hasWallpaper, isHovered, isLineInset, groupLineColor);
        if (SilhouetteCache.TryGetValue(key, out var cached))
            return cached;

        if (SilhouetteCache.Count > 128)
            SilhouetteCache.Clear();

        var built = BuildSilhouetteBitmap(widthPx, heightPx, width, height, dark, isActive, hasWallpaper, isHovered, isLineInset, groupLineColor);
        SilhouetteCache[key] = built;
        return built;
    }

    private static void PaintWallpaperActiveTab(
        DrawingContext dc,
        float width,
        float height,
        bool dark,
        string groupLineColor,
        Element? surfaceEl,
        global::AwAUI.Size viewport,
        global::AwAUI.Graphics.Bitmap? wallpaperBitmap)
    {
        if (wallpaperBitmap == null || surfaceEl == null || viewport.Width <= 1f || viewport.Height <= 1f)
        {
            var shadowOnly = GetOrBuildSilhouetteBitmap(
                width, height, dark, isActive: true, hasWallpaper: true, isHovered: false, isLineInset: true, groupLineColor);
            dc.DrawImage(shadowOnly, new global::AwAUI.Rect(0f, 0f, width, height), ImageSampling.Linear, 1f);
            return;
        }

        var shadowOnlyBitmap = GetOrBuildSilhouetteBitmap(
            width, height, dark, isActive: true, hasWallpaper: true, isHovered: false, isLineInset: true, groupLineColor: "");
        dc.DrawImage(shadowOnlyBitmap, new global::AwAUI.Rect(0f, 0f, width, height), ImageSampling.Linear, 1f);

        var surfaceRect = surfaceEl.GetBoundingClientRect();
        var pad = ActiveShadowPad;
        var tabLeft = pad + BottomRadius;
        var tabRight = MathF.Max(tabLeft + 1f, width - pad - BottomRadius);
        var tabTop = pad;
        var join = MathF.Max(tabTop + 1f, height - 1f - ContentBandHeight);
        var outline = CreateTabOutlineVectorPath(tabLeft, tabTop, tabRight, height, join);
        dc.Save();
        dc.ClipPath(outline, true);
        dc.DrawImage(
            wallpaperBitmap,
            new global::AwAUI.Rect(-surfaceRect.X, -surfaceRect.Y, viewport.Width, viewport.Height),
            ImageSampling.Linear,
            1f);
        dc.Restore();

        if (!string.IsNullOrEmpty(groupLineColor))
        {
            const float inset = 6f;
            var barLeft = tabLeft + inset;
            var barRight = MathF.Max(barLeft + 8f, tabRight - inset);
            dc.FillRect(new global::AwAUI.Rect(barLeft, tabTop + 2f, barRight - barLeft, 2f), ParseHexColor(groupLineColor));
        }
    }

    private static void DrawDownsampledActiveShadow(
        SKCanvas targetCanvas,
        int targetWidthPx,
        int targetHeightPx,
        float logicalW,
        float join,
        SKPath outline,
        bool dark)
    {
        var hiW = Math.Max(1, (int)MathF.Round(logicalW * ShadowOversample));
        var hiH = Math.Max(1, targetHeightPx * (ShadowOversample / SilhouetteScale));
        var hiInfo = new SKImageInfo(hiW, hiH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var hiBmp = new SKBitmap(hiInfo);
        using (var hiCanvas = new SKCanvas(hiBmp))
        {
            hiCanvas.Clear(SKColors.Transparent);
            hiCanvas.Scale(ShadowOversample, ShadowOversample);
            hiCanvas.ClipRect(new SKRect(0f, 0f, logicalW, join));
            var shadowColor = dark ? new SKColor(0, 0, 0, 0x80) : new SKColor(0, 0, 0, 0x40);
            // Sigma 1.0 matches Avalonia BlurEffect { Radius = 2 } rendered at 4x then downsampled.
            using var blur = SKImageFilter.CreateBlur(1.0f, 1.0f);
            using var shadowPaint = new SKPaint
            {
                IsAntialias = true,
                Color = shadowColor,
                ImageFilter = blur
            };
            hiCanvas.DrawPath(outline, shadowPaint);
        }

        using var hiImg = SKImage.FromBitmap(hiBmp);
        using var blitPaint = new SKPaint { IsAntialias = true };
        targetCanvas.Save();
        targetCanvas.SetMatrix(SKMatrix.Identity);
        targetCanvas.DrawImage(
            hiImg,
            new SKRect(0f, 0f, hiW, hiH),
            new SKRect(0f, 0f, targetWidthPx, targetHeightPx),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None),
            blitPaint);
        targetCanvas.Restore();
    }

    private static global::AwAUI.Graphics.Bitmap BuildSilhouetteBitmap(
        int widthPx,
        int heightPx,
        float logicalW,
        float logicalH,
        bool dark,
        bool isActive,
        bool hasWallpaper,
        bool isHovered,
        bool isLineInset,
        string groupLineColor)
    {
        var info = new SKImageInfo(widthPx, heightPx, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var sk = new SKBitmap(info);
        using (var canvas = new SKCanvas(sk))
        {
            canvas.Clear(SKColors.Transparent);
            canvas.Scale(SilhouetteScale, SilhouetteScale);

            var pad = isActive ? ActiveShadowPad : 0f;
            var tabLeft = pad + BottomRadius;
            var tabRight = MathF.Max(tabLeft + 1f, logicalW - pad - BottomRadius);
            var tabTop = pad;
            var join = isActive
                ? MathF.Max(tabTop + 1f, logicalH - 1f - ContentBandHeight)
                : logicalH;
            var tabRect = new SKRect(tabLeft, tabTop, tabRight, logicalH);

            using var outline = CreateTabOutlinePath(tabRect, join);

            if (isActive)
            {
                DrawDownsampledActiveShadow(canvas, widthPx, heightPx, logicalW, join, outline, dark);

                if (hasWallpaper)
                {
                    using var clearPaint = new SKPaint
                    {
                        IsAntialias = true,
                        BlendMode = SKBlendMode.Clear
                    };
                    canvas.DrawPath(outline, clearPaint);
                }
                else
                {
                    var fillColor = dark ? new SKColor(0x1B, 0x1D, 0x21, 0xFF) : SKColors.White;
                    using var fillPaint = new SKPaint
                    {
                        IsAntialias = true,
                        Style = SKPaintStyle.Fill,
                        Color = fillColor
                    };
                    canvas.DrawPath(outline, fillPaint);
                }

                DrawGroupAccentBar(canvas, tabRect, isInset: true, groupLineColor);
            }
            else if (isHovered)
            {
                var hoverColor = dark ? new SKColor(0x2B, 0x30, 0x38, 0xFF) : new SKColor(0xEC, 0xEE, 0xF2, 0xFF);
                using var fillPaint = new SKPaint
                {
                    IsAntialias = true,
                    Style = SKPaintStyle.Fill,
                    Color = hoverColor
                };
                canvas.DrawPath(outline, fillPaint);

                DrawGroupAccentBar(canvas, tabRect, isInset: isLineInset, groupLineColor);
            }
        }

        return CopySkToAwBitmap(sk);
    }

    private static void DrawGroupAccentBar(SKCanvas canvas, SKRect tabRect, bool isInset, string groupLineColor)
    {
        if (string.IsNullOrEmpty(groupLineColor))
            return;
        var parsed = ParseHexColor(groupLineColor);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Fill,
            Color = new SKColor(
                (byte)Math.Clamp((int)MathF.Round(parsed.R * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(parsed.G * 255f), 0, 255),
                (byte)Math.Clamp((int)MathF.Round(parsed.B * 255f), 0, 255),
                0xFF)
        };
        if (isInset)
        {
            const float inset = 6f;
            var stripe = new SKRect(
                tabRect.Left + inset,
                tabRect.Top + 2f,
                MathF.Max(tabRect.Left + inset + 8f, tabRect.Right - inset),
                tabRect.Top + 4f);
            canvas.DrawRect(stripe, paint);
        }
        else
        {
            canvas.DrawRect(new SKRect(tabRect.Left, tabRect.Top + 2f, tabRect.Right, tabRect.Top + 4f), paint);
        }
    }

    // Exact SKPath mirror of Controls/ChromiumTabStripSurface.cs CreateOutline & CreateCornerCurves:
    // Two C2-continuous cubics with zero curvature where they meet the straight edges.
    // middle = start + along * 0.775 + across * 0.225
    // first:  (0, 0), (0.1, 0), (0.55, 0), (0.775, 0.225)
    // second: (0.775, 0.225), (1, 0.45), (1, 0.9), (1, 1)
    private static SKPath CreateTabOutlinePath(SKRect tab, float join)
    {
        var bottom = MathF.Min(BottomRadius, MathF.Max(0f, (join - tab.Top) * 0.5f));
        var top = MathF.Min(TopRadius, MathF.Min(tab.Width * 0.5f, MathF.Max(0f, join - tab.Top - bottom)));
        var path = new SKPath();
        path.MoveTo(tab.Left - bottom, tab.Bottom);
        path.LineTo(tab.Left - bottom, join);
        SmoothCornerSk(path, new SKPoint(tab.Left - bottom, join), new SKPoint(bottom, 0f), new SKPoint(0f, -bottom));
        path.LineTo(tab.Left, tab.Top + top);
        SmoothCornerSk(path, new SKPoint(tab.Left, tab.Top + top), new SKPoint(0f, -top), new SKPoint(top, 0f));
        path.LineTo(tab.Right - top, tab.Top);
        SmoothCornerSk(path, new SKPoint(tab.Right - top, tab.Top), new SKPoint(top, 0f), new SKPoint(0f, top));
        path.LineTo(tab.Right, join - bottom);
        SmoothCornerSk(path, new SKPoint(tab.Right, join - bottom), new SKPoint(0f, bottom), new SKPoint(bottom, 0f));
        path.LineTo(tab.Right + bottom, tab.Bottom);
        path.Close();
        return path;
    }

    private static global::AwAUI.Graphics.VectorPath CreateTabOutlineVectorPath(
        float left, float top, float right, float bottom, float join)
    {
        var bottomRadius = MathF.Min(BottomRadius, MathF.Max(0f, (join - top) * 0.5f));
        var topRadius = MathF.Min(TopRadius, MathF.Min((right - left) * 0.5f, MathF.Max(0f, join - top - bottomRadius)));
        var path = new global::AwAUI.Graphics.PathBuilder();
        path.MoveTo(new global::AwAUI.Point(left - bottomRadius, bottom));
        path.LineTo(new global::AwAUI.Point(left - bottomRadius, join));
        SmoothCornerVector(path, new global::AwAUI.Point(left - bottomRadius, join),
            new global::AwAUI.Point(bottomRadius, 0f), new global::AwAUI.Point(0f, -bottomRadius));
        path.LineTo(new global::AwAUI.Point(left, top + topRadius));
        SmoothCornerVector(path, new global::AwAUI.Point(left, top + topRadius),
            new global::AwAUI.Point(0f, -topRadius), new global::AwAUI.Point(topRadius, 0f));
        path.LineTo(new global::AwAUI.Point(right - topRadius, top));
        SmoothCornerVector(path, new global::AwAUI.Point(right - topRadius, top),
            new global::AwAUI.Point(topRadius, 0f), new global::AwAUI.Point(0f, topRadius));
        path.LineTo(new global::AwAUI.Point(right, join - bottomRadius));
        SmoothCornerVector(path, new global::AwAUI.Point(right, join - bottomRadius),
            new global::AwAUI.Point(0f, bottomRadius), new global::AwAUI.Point(bottomRadius, 0f));
        path.LineTo(new global::AwAUI.Point(right + bottomRadius, bottom));
        path.Close();
        return path.ToPath();
    }

    private static void SmoothCornerVector(
        global::AwAUI.Graphics.PathBuilder path,
        global::AwAUI.Point start,
        global::AwAUI.Point along,
        global::AwAUI.Point across)
    {
        var middle = new global::AwAUI.Point(
            start.X + along.X * 0.775f + across.X * 0.225f,
            start.Y + along.Y * 0.775f + across.Y * 0.225f);
        path.CubicTo(
            new global::AwAUI.Point(start.X + along.X * 0.1f, start.Y + along.Y * 0.1f),
            new global::AwAUI.Point(start.X + along.X * 0.55f, start.Y + along.Y * 0.55f),
            middle);
        path.CubicTo(
            new global::AwAUI.Point(start.X + along.X + across.X * 0.45f, start.Y + along.Y + across.Y * 0.45f),
            new global::AwAUI.Point(start.X + along.X + across.X * 0.9f, start.Y + along.Y + across.Y * 0.9f),
            new global::AwAUI.Point(start.X + along.X + across.X, start.Y + along.Y + across.Y));
    }

    private static void SmoothCornerSk(SKPath path, SKPoint start, SKPoint along, SKPoint across)
    {
        var middle = new SKPoint(
            start.X + along.X * 0.775f + across.X * 0.225f,
            start.Y + along.Y * 0.775f + across.Y * 0.225f);
        path.CubicTo(
            start.X + along.X * 0.1f, start.Y + along.Y * 0.1f,
            start.X + along.X * 0.55f, start.Y + along.Y * 0.55f,
            middle.X, middle.Y);
        path.CubicTo(
            start.X + along.X + across.X * 0.45f, start.Y + along.Y + across.Y * 0.45f,
            start.X + along.X + across.X * 0.9f, start.Y + along.Y + across.Y * 0.9f,
            start.X + along.X + across.X, start.Y + along.Y + across.Y);
    }

    private static global::AwAUI.Graphics.Bitmap CopySkToAwBitmap(SKBitmap src)
    {
        var w = src.Width;
        var h = src.Height;
        var aw = new global::AwAUI.Graphics.Bitmap(
            new PixelSize(w, h),
            global::AwAUI.Graphics.PixelFormat.Bgra8888);
        var srcBase = src.GetPixels();
        var srcStride = src.RowBytes;
        var rowBytes = w * 4;
        var copyBytes = Math.Min(rowBytes, aw.RowBytes);
        for (var row = 0; row < h; row++)
        {
            var dstSpan = aw.GetRow(row);
            var srcPtr = IntPtr.Add(srcBase, row * srcStride);
            unsafe
            {
                Buffer.MemoryCopy(
                    (void*)srcPtr,
                    Unsafe.AsPointer(ref MemoryMarshal.GetReference(dstSpan)),
                    dstSpan.Length,
                    copyBytes);
            }
        }
        aw.Invalidate();
        return aw;
    }

    internal static global::AwAUI.Color ParseHexColor(string hex)
    {
        hex = hex.TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex[..2], System.Globalization.NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(hex[2..4], System.Globalization.NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(hex[4..6], System.Globalization.NumberStyles.HexNumber, null, out var b))
        {
            return global::AwAUI.Color.FromRgb(r, g, b);
        }
        return global::AwAUI.Color.FromRgb(40, 107, 245);
    }
}
