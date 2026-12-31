using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class VerticalRailTests
{
    [Fact]
    public void DefaultRailWidth_Is228_AndClampsToPreferencesRange()
    {
        var bar = new VerticalTabBar();
        Assert.Equal(228f, bar.RailWidth);
        Assert.Equal(228f, VerticalTabBar.ExpandedWidth);
        Assert.Equal(60f, VerticalTabBar.CollapsedWidth);
        Assert.Equal(180f, VerticalTabBar.MinRailWidth);
        Assert.Equal(360f, VerticalTabBar.MaxRailWidth);

        Assert.Equal(180f, VerticalTabBar.ClampRailWidth(120f));
        Assert.Equal(360f, VerticalTabBar.ClampRailWidth(480f));
        Assert.Equal(228f, VerticalTabBar.ClampRailWidth(0f));
        Assert.Equal(228f, VerticalTabBar.ClampRailWidth(-40f));
        Assert.Equal(228f, VerticalTabBar.ClampRailWidth(float.NaN));
        Assert.Equal(250f, VerticalTabBar.ClampRailWidth(250.4f));

        bar.RailWidth = 284f;
        var root = BuildTree(bar);
        var rail = FindByClass(root, "vtab-rail");
        Assert.NotNull(rail);
        Assert.Contains("width:284px;min-width:284px;", rail!.Style.Text ?? string.Empty);
    }

    [Fact]
    public void PinToggleButton_TogglesPinned_AndPreservesHorizontalToggle()
    {
        var horizontalCount = 0;
        var pinCount = 0;
        var bar = new VerticalTabBar
        {
            IsPinned = true,
            OnToggleHorizontal = () => horizontalCount++,
            OnTogglePinned = () => pinCount++
        };

        var root = BuildTree(bar);
        var horizontalBtn = FindByAttr(root, "data-vtab-action", "toggle-horizontal");
        var pinBtn = FindByAttr(root, "data-vtab-action", "toggle-pinned");

        Assert.NotNull(horizontalBtn);
        Assert.NotNull(pinBtn);
        Assert.Equal("true", GetAttr(pinBtn!, "data-pinned"));
        Assert.False(string.IsNullOrWhiteSpace(GetAttr(pinBtn!, "title")));
        Assert.Equal("切换为顶部页签栏", GetAttr(horizontalBtn!, "title"));

        InvokeClick(horizontalBtn!);
        Assert.Equal(1, horizontalCount);
        Assert.Equal(0, pinCount);

        InvokeClick(pinBtn!);
        Assert.Equal(1, horizontalCount);
        Assert.Equal(1, pinCount);

        // Unpinned collapsed rail keeps pin button accessible; hovering reveals horizontal button too.
        InvokeAdoptProps(bar, new VerticalTabBar
        {
            IsPinned = false,
            OnToggleHorizontal = () => horizontalCount++,
            OnTogglePinned = () => pinCount++
        });

        var collapsedRoot = BuildTree(bar);
        var collapsedPinBtn = FindByAttr(collapsedRoot, "data-vtab-action", "toggle-pinned");
        Assert.NotNull(collapsedPinBtn);
        Assert.Equal("false", GetAttr(collapsedPinBtn!, "data-pinned"));
        Assert.Null(FindByAttr(collapsedRoot, "data-vtab-action", "toggle-horizontal"));

        // Leave once (unpin suppressed hover until exit) then enter to hover-expand.
        var slot = FindByClass(collapsedRoot, "vtab-unpinned-slot");
        Assert.NotNull(slot);
        InvokePointerLeave(slot!);
        InvokePointerEnter(slot!);

        var expandedRoot = BuildTree(bar);
        Assert.NotNull(FindByAttr(expandedRoot, "data-vtab-action", "toggle-horizontal"));
        var expandedPinBtn = FindByAttr(expandedRoot, "data-vtab-action", "toggle-pinned");
        Assert.NotNull(expandedPinBtn);
        InvokeClick(expandedPinBtn!);
        Assert.Equal(2, pinCount);
    }

    [Fact]
    public void UnpinnedRail_HoverExpandsAsOverlay_WithoutSqueezingContentLayout()
    {
        var bar = new VerticalTabBar
        {
            IsPinned = false,
            RailWidth = 272f,
            OnTogglePinned = () => { }
        };

        var collapsedRoot = BuildTree(bar);
        var slot = FindByClass(collapsedRoot, "vtab-unpinned-slot");
        var overlayHost = FindByClass(collapsedRoot, "vtab-overlay-host");

        Assert.NotNull(slot);
        Assert.NotNull(overlayHost);
        Assert.Contains("width:60px;min-width:60px;", slot!.Style.Text ?? string.Empty);
        Assert.Contains("position:absolute;", overlayHost!.Style.Text ?? string.Empty);
        Assert.Contains("width:60px;", overlayHost.Style.Text ?? string.Empty);
        Assert.DoesNotContain("expanded", overlayHost.Class.Text ?? string.Empty);
        Assert.Null(FindByAttr(collapsedRoot, "data-vtab-action", "resize-handle"));

        // Hover enters -> overlay expands to RailWidth while outer slot stays locked at 60px.
        InvokePointerEnter(slot);
        var expandedRoot = BuildTree(bar);
        var expandedSlot = FindByClass(expandedRoot, "vtab-unpinned-slot");
        var expandedOverlay = FindByClass(expandedRoot, "vtab-overlay-host");

        Assert.NotNull(expandedSlot);
        Assert.NotNull(expandedOverlay);
        Assert.Contains("width:60px;min-width:60px;", expandedSlot!.Style.Text ?? string.Empty);
        Assert.Contains("position:absolute;", expandedOverlay!.Style.Text ?? string.Empty);
        Assert.Contains("width:272px;", expandedOverlay.Style.Text ?? string.Empty);
        Assert.Contains("z-index:200;", expandedOverlay.Style.Text ?? string.Empty);
        Assert.Contains("expanded", expandedOverlay.Class.Text ?? string.Empty);
        Assert.NotNull(FindByAttr(expandedRoot, "data-vtab-action", "resize-handle"));

        // Hover leaves -> collapses back cleanly.
        InvokePointerLeave(expandedSlot);
        var collapsedAgainRoot = BuildTree(bar);
        var collapsedAgainOverlay = FindByClass(collapsedAgainRoot, "vtab-overlay-host");
        Assert.NotNull(collapsedAgainOverlay);
        Assert.Contains("width:60px;", collapsedAgainOverlay!.Style.Text ?? string.Empty);
        Assert.DoesNotContain("expanded", collapsedAgainOverlay.Class.Text ?? string.Empty);
    }

    [Fact]
    public void UnpinClick_SuppressesImmediateHoverReExpand_UntilPointerLeaves()
    {
        var bar = new VerticalTabBar
        {
            IsPinned = true,
            OnTogglePinned = () => { }
        };

        var root = BuildTree(bar);
        var pinBtn = FindByAttr(root, "data-vtab-action", "toggle-pinned");
        Assert.NotNull(pinBtn);
        InvokeClick(pinBtn!);

        InvokeAdoptProps(bar, new VerticalTabBar
        {
            IsPinned = false,
            OnTogglePinned = () => { }
        });

        var unpinnedRoot = BuildTree(bar);
        var slot = FindByClass(unpinnedRoot, "vtab-unpinned-slot");
        Assert.NotNull(slot);

        // Pointer enter before leaving is suppressed.
        InvokePointerEnter(slot!);
        var stillCollapsed = BuildTree(bar);
        var overlay1 = FindByClass(stillCollapsed, "vtab-overlay-host");
        Assert.NotNull(overlay1);
        Assert.DoesNotContain("expanded", overlay1!.Class.Text ?? string.Empty);
        Assert.Contains("width:60px;", overlay1.Style.Text ?? string.Empty);

        // After leaving and re-entering, hover expansion works normally.
        InvokePointerLeave(slot!);
        InvokePointerEnter(slot!);
        var expanded = BuildTree(bar);
        var overlay2 = FindByClass(expanded, "vtab-overlay-host");
        Assert.NotNull(overlay2);
        Assert.Contains("expanded", overlay2!.Class.Text ?? string.Empty);
        Assert.Contains("width:228px;", overlay2.Style.Text ?? string.Empty);
    }

    [Fact]
    public void ResizeDrag_UpdatesPreviewWidthLive_AndOnlyCommitsOnPointerUp()
    {
        var committed = new List<float>();
        var bar = new VerticalTabBar
        {
            IsPinned = true,
            RailWidth = 228f,
            OnWidthChanged = w => committed.Add(w)
        };

        var initialRoot = BuildTree(bar);
        var handle = FindByAttr(initialRoot, "data-vtab-action", "resize-handle");
        Assert.NotNull(handle);
        Assert.Contains("vtab-resize-handle", handle!.Class.Text ?? string.Empty);

        // Pointer down starts resize without invoking callback.
        InvokePointerDown(handle, 228f, PointerButtons.Left, pointerId: 7L);
        Assert.Empty(committed);

        var draggingStartRoot = BuildTree(bar);
        var draggingRail = FindByClass(draggingStartRoot, "vtab-rail");
        Assert.NotNull(draggingRail);
        Assert.Contains("resizing", draggingRail!.Class.Text ?? string.Empty);
        Assert.Contains("transition:none;", draggingRail.Style.Text ?? string.Empty);
        Assert.NotNull(FindByClass(draggingStartRoot, "vtab-resize-overlay"));

        // Move right +50px -> preview updates live, callback still not called.
        var activeHandle = FindByAttr(draggingStartRoot, "data-vtab-action", "resize-handle");
        Assert.NotNull(activeHandle);
        InvokePointerMove(activeHandle!, 278f, PointerButtons.Left, pointerId: 7L);
        Assert.Empty(committed);
        var midRoot = BuildTree(bar);
        Assert.Contains("width:278px;min-width:278px;", FindByClass(midRoot, "vtab-rail")!.Style.Text ?? string.Empty);

        // Move past max -> clamped to 360px live, callback still not called.
        InvokePointerMove(activeHandle!, 600f, PointerButtons.Left, pointerId: 7L);
        Assert.Empty(committed);
        var maxRoot = BuildTree(bar);
        Assert.Contains("width:360px;min-width:360px;", FindByClass(maxRoot, "vtab-rail")!.Style.Text ?? string.Empty);

        // Move to 292px and release -> OnWidthChanged fires ONCE with 292f.
        InvokePointerMove(activeHandle!, 292f, PointerButtons.Left, pointerId: 7L);
        Assert.Empty(committed);
        InvokePointerUp(activeHandle!, 292f, PointerButtons.Left, pointerId: 7L);

        Assert.Single(committed);
        Assert.Equal(292f, committed[0]);
        Assert.Equal(292f, bar.RailWidth);

        var settledRoot = BuildTree(bar);
        var settledRail = FindByClass(settledRoot, "vtab-rail");
        Assert.NotNull(settledRail);
        Assert.DoesNotContain("resizing", settledRail!.Class.Text ?? string.Empty);
        Assert.Contains("width:292px;min-width:292px;", settledRail.Style.Text ?? string.Empty);
        Assert.Null(FindByClass(settledRoot, "vtab-resize-overlay"));
    }

    [Fact]
    public void ResizeDrag_ClampsMinWidth_IgnoresRightClick_AndCancelDoesNotCommit()
    {
        var committed = new List<float>();
        var bar = new VerticalTabBar
        {
            IsPinned = true,
            RailWidth = 228f,
            OnWidthChanged = w => committed.Add(w)
        };

        var root = BuildTree(bar);
        var handle = FindByAttr(root, "data-vtab-action", "resize-handle")!;

        // Right-click on handle does not start resizing.
        InvokePointerDown(handle, 228f, PointerButtons.Right, pointerId: 2L);
        Assert.DoesNotContain("resizing", FindByClass(BuildTree(bar), "vtab-rail")!.Class.Text ?? string.Empty);

        // Drag far left -> clamps to 180px on commit.
        InvokePointerDown(handle, 228f, PointerButtons.Left, pointerId: 3L);
        InvokePointerMove(handle, 40f, PointerButtons.Left, pointerId: 3L);
        Assert.Empty(committed);
        InvokePointerUp(handle, 40f, PointerButtons.Left, pointerId: 3L);
        Assert.Single(committed);
        Assert.Equal(180f, committed[0]);

        // Start a second drag and cancel -> no new commit, reverts to 180px.
        var handle2 = FindByAttr(BuildTree(bar), "data-vtab-action", "resize-handle")!;
        InvokePointerDown(handle2, 180f, PointerButtons.Left, pointerId: 4L);
        InvokePointerMove(handle2, 260f, PointerButtons.Left, pointerId: 4L);
        Assert.Contains("width:260px;", FindByClass(BuildTree(bar), "vtab-rail")!.Style.Text ?? string.Empty);

        InvokePointerCancel(handle2, pointerId: 4L);
        Assert.Single(committed);
        Assert.Equal(180f, bar.RailWidth);
        Assert.Contains("width:180px;", FindByClass(BuildTree(bar), "vtab-rail")!.Style.Text ?? string.Empty);
    }

    [Fact]
    public void ResizeHandle_DoubleClick_ResetsWidthToDefault228()
    {
        var committed = new List<float>();
        var nowTicks = Stopwatch.GetTimestamp();
        var bar = new VerticalTabBar
        {
            IsPinned = true,
            RailWidth = 310f,
            OnWidthChanged = w => committed.Add(w)
        };
        SetTimestampProvider(bar, () => nowTicks);

        var handle = FindByAttr(BuildTree(bar), "data-vtab-action", "resize-handle")!;

        // First click (down + up without moving) does not fire callback.
        InvokePointerDown(handle, 310f, PointerButtons.Left, pointerId: 10L);
        InvokePointerUp(handle, 310f, PointerButtons.Left, pointerId: 10L);
        Assert.Empty(committed);

        // Second click within 150ms at nearly the same X -> double-click restores 228px.
        nowTicks += (long)(Stopwatch.Frequency * 0.15);
        InvokePointerDown(handle, 312f, PointerButtons.Left, pointerId: 10L);
        InvokePointerUp(handle, 312f, PointerButtons.Left, pointerId: 10L);

        Assert.Single(committed);
        Assert.Equal(228f, committed[0]);
        Assert.Equal(228f, bar.RailWidth);
        Assert.Contains("width:228px;min-width:228px;", FindByClass(BuildTree(bar), "vtab-rail")!.Style.Text ?? string.Empty);

        // Slow clicks (> 400ms apart) do NOT trigger double-click reset.
        InvokeAdoptProps(bar, new VerticalTabBar
        {
            IsPinned = true,
            RailWidth = 300f,
            OnWidthChanged = w => committed.Add(w)
        });
        var handle2 = FindByAttr(BuildTree(bar), "data-vtab-action", "resize-handle")!;
        nowTicks += (long)(Stopwatch.Frequency * 1.0);
        InvokePointerDown(handle2, 300f, PointerButtons.Left, pointerId: 11L);
        InvokePointerUp(handle2, 300f, PointerButtons.Left, pointerId: 11L);
        nowTicks += (long)(Stopwatch.Frequency * 0.6);
        InvokePointerDown(handle2, 300f, PointerButtons.Left, pointerId: 11L);
        InvokePointerUp(handle2, 300f, PointerButtons.Left, pointerId: 11L);

        Assert.Single(committed);
        Assert.Equal(300f, bar.RailWidth);
    }

    [Fact]
    public void CopilotButton_ShownOnlyWhenOnToggleCopilotProvided()
    {
        var bar = new VerticalTabBar
        {
            IsPinned = true,
            OnToggleCopilot = null
        };

        var rootWithout = BuildTree(bar);
        Assert.Null(FindByClass(rootWithout, "vtab-utility-bar"));
        Assert.Null(FindByAttr(rootWithout, "data-vtab-action", "toggle-copilot"));

        var copilotClicks = 0;
        var next = new VerticalTabBar
        {
            IsPinned = true,
            OnToggleCopilot = () => copilotClicks++
        };
        Assert.False(InvokePropsEqual(bar, next));
        InvokeAdoptProps(bar, next);

        var rootWith = BuildTree(bar);
        Assert.NotNull(FindByClass(rootWith, "vtab-utility-bar"));
        var copilotBtn = FindByAttr(rootWith, "data-vtab-action", "toggle-copilot");
        Assert.NotNull(copilotBtn);
        Assert.Equal("Copilot", GetAttr(copilotBtn!, "title"));

        InvokeClick(copilotBtn!);
        Assert.Equal(1, copilotClicks);
    }

    [Fact]
    public void CopilotAndUpdateButtons_CoexistInExpandedAndCollapsedModes()
    {
        var copilotClicks = 0;
        var updateClicks = 0;
        var bar = new VerticalTabBar
        {
            IsPinned = true,
            UpdateVersion = "2.1.0",
            ShowUpdateBadge = true,
            OnToggleCopilot = () => copilotClicks++,
            OnOpenUpdate = () => updateClicks++
        };

        // Expanded mode: horizontal utility bar with both buttons.
        var expandedRoot = BuildTree(bar);
        var expandedUtility = FindByClass(expandedRoot, "vtab-utility-bar");
        var expandedCopilot = FindByAttr(expandedRoot, "data-vtab-action", "toggle-copilot");
        var expandedUpdate = FindByAttr(expandedRoot, "data-vtab-action", "open-update");

        Assert.NotNull(expandedUtility);
        Assert.NotNull(expandedCopilot);
        Assert.NotNull(expandedUpdate);
        Assert.Contains("flex-direction:row;", expandedUtility!.Style.Text ?? string.Empty);

        InvokeClick(expandedCopilot!);
        Assert.Equal(1, copilotClicks);
        Assert.Equal(0, updateClicks);

        InvokeClick(expandedUpdate!);
        Assert.Equal(1, copilotClicks);
        Assert.Equal(1, updateClicks);

        // Collapsed mode: vertical stacked utility bar with both buttons still clickable.
        InvokeAdoptProps(bar, new VerticalTabBar
        {
            IsPinned = false,
            UpdateVersion = "2.1.0",
            ShowUpdateBadge = true,
            OnToggleCopilot = () => copilotClicks++,
            OnOpenUpdate = () => updateClicks++
        });

        var collapsedRoot = BuildTree(bar);
        var collapsedUtility = FindByClass(collapsedRoot, "vtab-utility-bar");
        var collapsedCopilot = FindByAttr(collapsedRoot, "data-vtab-action", "toggle-copilot");
        var collapsedUpdate = FindByAttr(collapsedRoot, "data-vtab-action", "open-update");

        Assert.NotNull(collapsedUtility);
        Assert.NotNull(collapsedCopilot);
        Assert.NotNull(collapsedUpdate);
        Assert.Contains("flex-direction:column;", collapsedUtility!.Style.Text ?? string.Empty);

        InvokeClick(collapsedCopilot!);
        InvokeClick(collapsedUpdate!);
        Assert.Equal(2, copilotClicks);
        Assert.Equal(2, updateClicks);
    }

    [Fact]
    public void Header_HasNoRedundantTabsTitle_AndMountsWindowControlsWithCollapsedState()
    {
        var seenCollapsedArgs = new List<bool>();
        Node CreateControls(bool collapsed)
        {
            seenCollapsedArgs.Add(collapsed);
            var marker = new Div { Class = collapsed ? "mock-win-controls compact" : "mock-win-controls" };
            marker.Attributes["data-mock-collapsed"] = collapsed ? "true" : "false";
            return marker;
        }

        var bar = new VerticalTabBar
        {
            IsPinned = true,
            WindowControls = CreateControls,
            OnToggleHorizontal = () => { },
            OnTogglePinned = () => { }
        };

        // Expanded pinned header: no "页签" Span, WindowControls(false) on left, drag spacer in middle, actions on right.
        var expandedRoot = BuildTree(bar);
        var expandedHeader = FindByClass(expandedRoot, "vtab-header");
        Assert.NotNull(expandedHeader);
        Assert.DoesNotContain(expandedHeader!.Children, c => c is Span);
        Assert.Equal([false], seenCollapsedArgs);

        var controlsHost = FindByAttr(expandedRoot, "data-vtab-part", "window-controls");
        Assert.NotNull(controlsHost);
        Assert.Equal("false", GetAttr(controlsHost!, "data-collapsed"));
        Assert.DoesNotContain("collapsed", controlsHost!.Class.Text ?? string.Empty);
        Assert.NotNull(controlsHost.OnPointerDown);

        var mockControls = FindByClass(controlsHost, "mock-win-controls");
        Assert.NotNull(mockControls);
        Assert.Equal("false", GetAttr(mockControls!, "data-mock-collapsed"));

        var dragSpacer = FindByAttr(expandedRoot, "data-vtab-part", "header-drag");
        Assert.NotNull(dragSpacer);
        Assert.Contains("flex:1;", dragSpacer!.Style.Text ?? string.Empty);

        var actions = FindByAttr(expandedRoot, "data-vtab-part", "header-actions");
        Assert.NotNull(actions);
        Assert.Contains("margin-right:6px;", actions!.Style.Text ?? string.Empty);
        Assert.NotNull(FindByAttr(actions, "data-vtab-action", "toggle-horizontal"));
        Assert.NotNull(FindByAttr(actions, "data-vtab-action", "toggle-pinned"));

        // Collapsed unpinned header: WindowControls(true) centered in 60px rail, right actions hidden to avoid overlap.
        seenCollapsedArgs.Clear();
        InvokeAdoptProps(bar, new VerticalTabBar
        {
            IsPinned = false,
            WindowControls = CreateControls,
            OnToggleHorizontal = () => { },
            OnTogglePinned = () => { }
        });

        var collapsedRoot = BuildTree(bar);
        Assert.Equal([true], seenCollapsedArgs);
        var collapsedControlsHost = FindByAttr(collapsedRoot, "data-vtab-part", "window-controls");
        Assert.NotNull(collapsedControlsHost);
        Assert.Equal("true", GetAttr(collapsedControlsHost!, "data-collapsed"));
        Assert.Contains("collapsed", collapsedControlsHost!.Class.Text ?? string.Empty);
        Assert.Contains("justify-content:center;", collapsedControlsHost.Style.Text ?? string.Empty);
        Assert.Null(FindByAttr(collapsedRoot, "data-vtab-part", "header-actions"));
        Assert.Null(FindByAttr(collapsedRoot, "data-vtab-part", "header-drag"));

        // Hover-expanding the unpinned rail switches WindowControls back to expanded (false) and reveals header actions.
        seenCollapsedArgs.Clear();
        var slot = FindByClass(collapsedRoot, "vtab-unpinned-slot");
        Assert.NotNull(slot);
        InvokePointerEnter(slot!);

        var hoverExpandedRoot = BuildTree(bar);
        Assert.Equal([false], seenCollapsedArgs);
        Assert.Equal("false", GetAttr(FindByAttr(hoverExpandedRoot, "data-vtab-part", "window-controls")!, "data-collapsed"));
        Assert.NotNull(FindByAttr(hoverExpandedRoot, "data-vtab-part", "header-drag"));
        Assert.NotNull(FindByAttr(hoverExpandedRoot, "data-vtab-part", "header-actions"));
        Assert.NotNull(FindByAttr(hoverExpandedRoot, "data-vtab-action", "toggle-pinned"));
    }

    [Fact]
    public void HeaderAndBlankArea_SupportDragWindow_DoubleClickZoom_AndRightClickContextMenu()
    {
        var dragCount = 0;
        var doubleClickCount = 0;
        var contextMenuPoints = new List<Point>();

        var bar = new VerticalTabBar
        {
            IsPinned = true,
            WindowControls = _ => new Div { Class = "mock-lights" },
            OnTogglePinned = () => { },
            OnDragWindow = () => dragCount++,
            OnDoubleClickTitleBar = () => doubleClickCount++,
            OnBlankContextMenu = pt => contextMenuPoints.Add(pt)
        };

        var root = BuildTree(bar);
        var headerDrag = FindByAttr(root, "data-vtab-part", "header-drag");
        var header = FindByAttr(root, "data-vtab-part", "header");
        var rail = FindByClass(root, "vtab-rail");
        var controlsHost = FindByAttr(root, "data-vtab-part", "window-controls");
        var headerActions = FindByAttr(root, "data-vtab-part", "header-actions");

        Assert.NotNull(headerDrag);
        Assert.NotNull(header);
        Assert.NotNull(rail);
        Assert.NotNull(controlsHost);
        Assert.NotNull(headerActions);

        // Single left-click in header blank drag area starts window drag.
        InvokePointerDown(headerDrag!, 120f, PointerButtons.Left, pointerId: 1L, clickCount: 1, y: 20f);
        Assert.Equal(1, dragCount);
        Assert.Equal(0, doubleClickCount);
        Assert.Empty(contextMenuPoints);

        // Double left-click in header blank drag area zooms/maximizes window.
        InvokePointerDown(headerDrag!, 120f, PointerButtons.Left, pointerId: 1L, clickCount: 2, y: 20f);
        Assert.Equal(1, dragCount);
        Assert.Equal(1, doubleClickCount);
        Assert.Empty(contextMenuPoints);

        // Right-click in header opens blank context menu at pointer position.
        InvokePointerDown(header!, 84f, PointerButtons.Right, pointerId: 1L, clickCount: 1, y: 18f);
        Assert.Equal(1, dragCount);
        Assert.Equal(1, doubleClickCount);
        Assert.Single(contextMenuPoints);
        Assert.Equal(new Point(84f, 18f), contextMenuPoints[0]);

        // Blank area on rail (below tabs) also supports drag, double-click zoom, and right-click context menu.
        InvokePointerDown(rail!, 90f, PointerButtons.Left, pointerId: 2L, clickCount: 1, y: 320f);
        InvokePointerDown(rail!, 90f, PointerButtons.Left, pointerId: 2L, clickCount: 2, y: 320f);
        InvokePointerDown(rail!, 95f, PointerButtons.Right, pointerId: 2L, clickCount: 1, y: 330f);
        Assert.Equal(2, dragCount);
        Assert.Equal(2, doubleClickCount);
        Assert.Equal(2, contextMenuPoints.Count);
        Assert.Equal(new Point(95f, 330f), contextMenuPoints[1]);

        // Window controls container and header actions block propagation and never trigger drag/zoom/menu.
        InvokePointerDown(controlsHost!, 16f, PointerButtons.Left, pointerId: 3L, clickCount: 1, y: 20f);
        InvokePointerDown(headerActions!, 200f, PointerButtons.Left, pointerId: 3L, clickCount: 1, y: 20f);
        Assert.Equal(2, dragCount);
        Assert.Equal(2, doubleClickCount);
        Assert.Equal(2, contextMenuPoints.Count);
    }

    [Fact]
    public void WindowControlsDelegateChange_TriggersPropsDiff_AndAdoptsUpdatedControls()
    {
        Func<bool, Node> sharedFactory = _ => new Div { Class = "wc-shared" };
        var bar = new VerticalTabBar { IsPinned = true, WindowControls = sharedFactory };

        Assert.True(InvokePropsEqual(bar, new VerticalTabBar { IsPinned = true, WindowControls = sharedFactory }));

        Func<bool, Node> updatedFactory = _ => new Div { Class = "wc-updated" };
        var next = new VerticalTabBar { IsPinned = true, WindowControls = updatedFactory };
        Assert.False(InvokePropsEqual(bar, next));

        InvokeAdoptProps(bar, next);
        var root = BuildTree(bar);
        Assert.NotNull(FindByClass(root, "wc-updated"));
        Assert.Null(FindByClass(root, "wc-shared"));
    }

    private static Node BuildTree(VerticalTabBar bar)
    {
        var method = typeof(VerticalTabBar).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Node)method.Invoke(bar, null)!;
    }

    private static bool InvokePropsEqual(VerticalTabBar current, VerticalTabBar next)
    {
        var method = typeof(VerticalTabBar).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (bool)method.Invoke(current, [next])!;
    }

    private static void InvokeAdoptProps(VerticalTabBar current, VerticalTabBar next)
    {
        var method = typeof(VerticalTabBar).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        method.Invoke(current, [next]);
    }

    private static void SetTimestampProvider(VerticalTabBar bar, Func<long>? provider)
    {
        var prop = typeof(VerticalTabBar).GetProperty("TimestampProvider", BindingFlags.Instance | BindingFlags.NonPublic)!;
        prop.SetValue(bar, provider);
    }

    private static Div? FindByClass(Node root, string className)
        => FindFirst(root, el => HasClass(el, className));

    private static Div? FindByAttr(Node root, string key, string expectedValue)
        => FindFirst(root, el => string.Equals(GetAttr(el, key), expectedValue, StringComparison.Ordinal));

    private static Div? FindFirst(Node node, Func<Div, bool> predicate)
    {
        if (node is Div el)
        {
            if (predicate(el))
                return el;
            foreach (var child in el.Children)
            {
                var found = FindFirst(child, predicate);
                if (found != null)
                    return found;
            }
        }
        return null;
    }

    private static bool HasClass(Div el, string className)
    {
        var text = el.Class.Text;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        foreach (var token in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(token, className, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static string? GetAttr(Div el, string key)
    {
        try
        {
            return el.Attributes[key];
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static void InvokeClick(Div el)
    {
        Assert.NotNull(el.OnClick);
        InvokeEventHandler(el.OnClick!);
    }

    private static void InvokePointerEnter(Div el)
    {
        Assert.NotNull(el.OnPointerEnter);
        InvokeEventHandler(el.OnPointerEnter!);
    }

    private static void InvokePointerLeave(Div el)
    {
        Assert.NotNull(el.OnPointerLeave);
        InvokeEventHandler(el.OnPointerLeave!);
    }

    private static void InvokePointerDown(
        Div el,
        float x,
        PointerButtons button,
        long pointerId,
        int clickCount = 1,
        float y = 120f)
    {
        Assert.NotNull(el.OnPointerDown);
        InvokeEventHandler(el.OnPointerDown!, new Point(x, y), button, button, pointerId, clickCount);
    }

    private static void InvokePointerMove(Div el, float x, PointerButtons buttons, long pointerId)
    {
        Assert.NotNull(el.OnPointerMove);
        InvokeEventHandler(el.OnPointerMove!, new Point(x, 120f), PointerButtons.Left, buttons, pointerId);
    }

    private static void InvokePointerUp(Div el, float x, PointerButtons button, long pointerId)
    {
        Assert.NotNull(el.OnPointerUp);
        InvokeEventHandler(el.OnPointerUp!, new Point(x, 120f), button, default(PointerButtons), pointerId);
    }

    private static void InvokePointerCancel(Div el, long pointerId)
    {
        Assert.NotNull(el.OnPointerCancel);
        InvokeEventHandler(el.OnPointerCancel!, new Point(0f, 0f), default(PointerButtons), default(PointerButtons), pointerId);
    }

    private static void InvokeEventHandler(
        Delegate handler,
        Point? position = null,
        PointerButtons? button = null,
        PointerButtons? buttons = null,
        long? pointerId = null,
        int? clickCount = null)
    {
        var delegateType = handler.GetType();
        var argType = delegateType.IsGenericType
            ? delegateType.GetGenericArguments()[0]
            : handler.Method.GetParameters()[0].ParameterType;

        var evt = CreateEventInstance(argType, position, button, buttons, pointerId, clickCount);
        handler.DynamicInvoke(evt);
    }

    private static object CreateEventInstance(
        Type eventType,
        Point? position,
        PointerButtons? button,
        PointerButtons? buttons,
        long? pointerId,
        int? clickCount)
    {
        object? instance = null;
        var emptyCtor = eventType.GetConstructor(
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            Type.EmptyTypes,
            modifiers: null);
        if (emptyCtor != null)
        {
            instance = emptyCtor.Invoke(null);
        }
        else
        {
            var ctors = eventType.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Array.Sort(ctors, (a, b) => a.GetParameters().Length.CompareTo(b.GetParameters().Length));
            foreach (var ctor in ctors)
            {
                try
                {
                    var ps = ctor.GetParameters();
                    var args = new object?[ps.Length];
                    for (var i = 0; i < ps.Length; i++)
                    {
                        var p = ps[i];
                        var pType = p.ParameterType;
                        var pName = p.Name ?? string.Empty;
                        if (pType == typeof(Point) && position.HasValue)
                            args[i] = position.Value;
                        else if (pType == typeof(PointerButtons))
                            args[i] = pName.Contains("buttons", StringComparison.OrdinalIgnoreCase)
                                ? (buttons ?? default(PointerButtons))
                                : (button ?? default(PointerButtons));
                        else if (pType == typeof(long) && pointerId.HasValue && pName.Contains("pointer", StringComparison.OrdinalIgnoreCase))
                            args[i] = pointerId.Value;
                        else if (pType == typeof(int) && pointerId.HasValue && pName.Contains("pointer", StringComparison.OrdinalIgnoreCase))
                            args[i] = (int)pointerId.Value;
                        else if (pType == typeof(int) && clickCount.HasValue && pName.Contains("click", StringComparison.OrdinalIgnoreCase))
                            args[i] = clickCount.Value;
                        else if (pType == typeof(string))
                            args[i] = string.Empty;
                        else if (p.HasDefaultValue)
                            args[i] = p.DefaultValue;
                        else if (pType.IsValueType)
                            args[i] = Activator.CreateInstance(pType);
                        else
                            args[i] = null;
                    }
                    instance = ctor.Invoke(args);
                    break;
                }
                catch
                {
                }
            }
        }

        instance ??= RuntimeHelpers.GetUninitializedObject(eventType);

        if (position.HasValue) SetMemberValue(instance, "Position", position.Value);
        if (button.HasValue) SetMemberValue(instance, "Button", button.Value);
        if (buttons.HasValue) SetMemberValue(instance, "Buttons", buttons.Value);
        if (pointerId.HasValue) SetMemberValue(instance, "PointerId", pointerId.Value);
        if (clickCount.HasValue) SetMemberValue(instance, "ClickCount", clickCount.Value);

        return instance;
    }

    private static void SetMemberValue(object target, string propName, object value)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
        {
            var prop = type.GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (prop != null)
            {
                var converted = prop.PropertyType == typeof(int) && value is long l ? (object)(int)l : value;
                var setter = prop.GetSetMethod(nonPublic: true);
                if (setter != null)
                {
                    setter.Invoke(target, [converted]);
                    return;
                }
            }

            var backing = type.GetField($"<{propName}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (backing != null)
            {
                var converted = backing.FieldType == typeof(int) && value is long l ? (object)(int)l : value;
                backing.SetValue(target, converted);
                return;
            }
        }
    }
}
