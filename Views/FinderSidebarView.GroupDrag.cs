using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views;

public partial class FinderSidebarView
{
    private IPointer? _groupPointer;
    private PinnedFolderGroup? _pressedCustomGroup;
    private string? _pressedSectionKey;
    private Control? _pressedGroupHeader;
    private Control? _draggedGroupContainer;
    private Point _groupPressPosition;
    private Point _groupPosition;
    private bool _draggingGroup;
    private GroupDrop? _groupPreview;
    private DispatcherTimer? _groupScrollTimer;

    private readonly record struct GroupDrop(
        bool IsSectionDrop,
        int? AnchorCustomGroupId,
        string? AnchorSectionKey,
        bool After,
        Control Guide);

    private void OnCustomGroupHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Grid { DataContext: PinnedFolderGroup group } header
            || IsRailMode
            || _pinPointer != null
            || _pluginItemPointer != null
            || _groupPointer != null
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        header.Focus();
        _pressedCustomGroup = group;
        _pressedSectionKey = null;
        _pressedGroupHeader = header;
        _draggedGroupContainer = header.Parent as Control;
        _groupPointer = e.Pointer;
        _groupPosition = _groupPressPosition = e.GetPosition(this);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void OnSectionHeaderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Grid { Tag: string sectionKey } header
            || IsRailMode
            || _pinPointer != null
            || _pluginItemPointer != null
            || _groupPointer != null
            || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        if (header.Focusable)
            header.Focus();
        _pressedCustomGroup = null;
        _pressedSectionKey = sectionKey;
        _pressedGroupHeader = header;
        _draggedGroupContainer = header.Parent as Control;
        _groupPointer = e.Pointer;
        _groupPosition = _groupPressPosition = e.GetPosition(this);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    private void TryHandleGroupDragMoved(PointerEventArgs e)
    {
        if (_groupPointer != e.Pointer) return;
        _groupPosition = e.GetPosition(this);
        if (!_draggingGroup)
        {
            var threshold = Application.Current?.TryGetFeature<IPlatformSettings>()?.GetTapSize(e.Pointer.Type) ?? new Size(4, 4);
            var delta = _groupPosition - _groupPressPosition;
            if (Math.Abs(delta.X) <= threshold.Width && Math.Abs(delta.Y) <= threshold.Height) return;
            _draggingGroup = true;
            if (_draggedGroupContainer != null)
                _draggedGroupContainer.Opacity = 0.55;
            Focus(NavigationMethod.Pointer);
        }

        UpdateGroupDropLine();
        if (GroupScrollStep() != 0)
        {
            if (_groupScrollTimer == null)
            {
                _groupScrollTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(32) };
                _groupScrollTimer.Tick += ScrollDuringGroupDrag;
            }
            _groupScrollTimer.Start();
        }
        else
        {
            _groupScrollTimer?.Stop();
        }

        e.Handled = true;
    }

    private double GroupScrollStep()
    {
        var bounds = SidebarScroll.Bounds;
        if (!bounds.Contains(_groupPosition)) return 0;
        if (_groupPosition.Y < bounds.Y + 24 && SidebarScroll.Offset.Y > 0) return -12;
        if (_groupPosition.Y > bounds.Bottom - 24 && SidebarScroll.Offset.Y < SidebarScroll.ScrollBarMaximum.Y) return 12;
        return 0;
    }

    private void ScrollDuringGroupDrag(object? sender, EventArgs e)
    {
        var step = GroupScrollStep();
        if (step == 0)
        {
            _groupScrollTimer?.Stop();
            return;
        }
        SidebarScroll.Offset += new Vector(0, step);
        SidebarScroll.UpdateLayout();
        UpdateGroupDropLine();
    }

    private GroupDrop? FindGroupDrop(Point position)
    {
        if (ViewModel == null || !SidebarScroll.Bounds.Contains(position))
            return null;

        var hit = this.InputHitTest(position) as Visual;
        if (_pressedCustomGroup is { } sourceGroup)
        {
            for (Visual? current = hit; current != null && current != this; current = current.GetVisualParent())
            {
                if (current is StackPanel { DataContext: PinnedFolderGroup targetGroup } container
                    && container.Classes.Contains("pinned-folder-group"))
                {
                    if (targetGroup.Id == sourceGroup.Id) return null;
                    var local = this.TranslatePoint(position, container);
                    return new GroupDrop(
                        IsSectionDrop: false,
                        AnchorCustomGroupId: targetGroup.Id,
                        AnchorSectionKey: null,
                        After: local?.Y >= container.Bounds.Height / 2,
                        Guide: container);
                }

                if (current is StackPanel { Tag: string sectionKey } section
                    && ReferenceEquals(section.Parent, SidebarSectionsHost)
                    && sectionKey != "custom_groups")
                {
                    var local = this.TranslatePoint(position, section);
                    return new GroupDrop(
                        IsSectionDrop: true,
                        AnchorCustomGroupId: null,
                        AnchorSectionKey: sectionKey,
                        After: local?.Y >= section.Bounds.Height / 2,
                        Guide: section);
                }
            }

            return FindBoundarySectionDrop(position, excludeSectionKey: "custom_groups");
        }

        if (_pressedSectionKey is { } sourceSectionKey)
        {
            for (Visual? current = hit; current != null && current != this; current = current.GetVisualParent())
            {
                if (current is StackPanel { Tag: string anchorSectionKey } section
                    && ReferenceEquals(section.Parent, SidebarSectionsHost))
                {
                    if (anchorSectionKey == sourceSectionKey) return null;
                    var local = this.TranslatePoint(position, section);
                    return new GroupDrop(
                        IsSectionDrop: true,
                        AnchorCustomGroupId: null,
                        AnchorSectionKey: anchorSectionKey,
                        After: local?.Y >= section.Bounds.Height / 2,
                        Guide: section);
                }
            }

            return FindBoundarySectionDrop(position, excludeSectionKey: sourceSectionKey);
        }

        return null;
    }

    private GroupDrop? FindBoundarySectionDrop(Point position, string excludeSectionKey)
    {
        var visibleSections = SidebarSectionsHost.Children
            .OfType<StackPanel>()
            .Where(section => section.Tag is string key && IsSectionCurrentlyVisible(key) && section.Bounds.Height > 0)
            .ToArray();
        if (visibleSections.Length == 0) return null;

        var first = visibleSections[0];
        var firstTop = first.TranslatePoint(new Point(0, 0), this);
        if (firstTop.HasValue && position.Y <= firstTop.Value.Y && first.Tag is string firstKey && firstKey != excludeSectionKey)
            return new GroupDrop(true, null, firstKey, After: false, Guide: first);

        var last = visibleSections[^1];
        var lastBottom = last.TranslatePoint(new Point(0, last.Bounds.Height), this);
        if (lastBottom.HasValue && position.Y >= lastBottom.Value.Y && last.Tag is string lastKey && lastKey != excludeSectionKey)
            return new GroupDrop(true, null, lastKey, After: true, Guide: last);

        return null;
    }

    private void UpdateGroupDropLine()
    {
        _groupPreview = FindGroupDrop(_groupPosition);
        PinDropLine.IsVisible = _groupPreview.HasValue;
        if (_groupPreview is not { } target) return;
        var guide = target.Guide;
        var edge = guide.TranslatePoint(new Point(0, target.After ? guide.Bounds.Height : 0), PinDropOverlay);
        if (edge == null) { PinDropLine.IsVisible = false; return; }
        Canvas.SetLeft(PinDropLine, edge.Value.X);
        Canvas.SetTop(PinDropLine, edge.Value.Y - 1);
        PinDropLine.Width = Math.Max(0, guide.Bounds.Width);
    }

    private async Task TryHandleGroupDragReleasedAsync(PointerReleasedEventArgs e)
    {
        if (_groupPointer != e.Pointer || e.InitialPressMouseButton != MouseButton.Left)
            return;

        var customGroup = _pressedCustomGroup;
        var sectionKey = _pressedSectionKey;
        var header = _pressedGroupHeader;
        var position = e.GetPosition(this);
        GroupDrop? drop = null;
        if (_draggingGroup)
            drop = position == _groupPosition ? _groupPreview : FindGroupDrop(position);

        var isClick = !_draggingGroup && header != null && this.InputHitTest(position) is Visual hit
            && hit.GetSelfAndVisualAncestors().Any(v => ReferenceEquals(v, header));

        var vm = ViewModel;
        CancelGroupDrag();
        e.Handled = true;
        if (vm == null) return;

        try
        {
            if (drop is { } target)
            {
                if (!target.IsSectionDrop && customGroup != null && target.AnchorCustomGroupId is int anchorGroupId)
                {
                    await vm.MoveCustomGroupAsync(customGroup.Id, anchorGroupId, target.After);
                }
                else if (target.IsSectionDrop && target.AnchorSectionKey is { } anchorSection)
                {
                    var movingSection = sectionKey ?? (customGroup != null ? "custom_groups" : null);
                    if (movingSection != null)
                        vm.MoveSidebarSection(movingSection, anchorSection, target.After);
                }
            }
            else if (isClick)
            {
                if (customGroup != null)
                    vm.ToggleCustomGroupCollapsed(customGroup.Id);
                else if (sectionKey == "favorites")
                    vm.ToggleFavoritesCollapsedCommand.Execute(null);
                else if (sectionKey == "recent_files")
                    vm.ToggleRecentFilesCollapsedCommand.Execute(null);
                else if (sectionKey == "locations")
                    vm.ToggleLocationsCollapsedCommand.Execute(null);
                else if (sectionKey == "mounts")
                    vm.ToggleMountsCollapsedCommand.Execute(null);
                else if (sectionKey == "plugins")
                    vm.TogglePluginsCollapsedCommand.Execute(null);
                else if (sectionKey == "ai")
                    vm.ToggleAiCollapsedCommand.Execute(null);
            }
        }
        catch (Exception ex)
        {
            vm.StatusText = LocalizationText.Get("sidebar.groups.operation_failed", ex.Message);
        }
    }

    private void TryHandleGroupDragCaptureLost(PointerCaptureLostEventArgs e)
    {
        if (_groupPointer == e.Pointer && e.Pointer.Captured != this)
            CancelGroupDrag();
    }

    internal bool CancelGroupDrag()
    {
        if (_groupPointer is not { } pointer) return false;
        _draggedGroupContainer?.ClearValue(OpacityProperty);
        _draggedGroupContainer = null;
        _groupPointer = null;
        _pressedCustomGroup = null;
        _pressedSectionKey = null;
        _pressedGroupHeader = null;
        _groupPreview = null;
        _draggingGroup = false;
        _groupScrollTimer?.Stop();
        PinDropLine.IsVisible = false;
        if (pointer.Captured == this) pointer.Capture(null);
        return true;
    }
}
