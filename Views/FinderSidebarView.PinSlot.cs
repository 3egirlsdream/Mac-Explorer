using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class FinderSidebarView
{
    private sealed record ExternalPinDropSlot(
        int GroupId,
        int? AnchorId,
        bool AfterAnchor,
        Control Guide,
        string Label);

    private Border? _externalPinSlot;
    private TextBlock? _externalPinSlotText;
    private ExternalPinDropSlot? _activePinSlot;
    private DispatcherTimer? _pinSlotLeaveTimer;
    private static readonly TimeSpan PinSlotLeaveDebounce = TimeSpan.FromMilliseconds(140);

    private Border EnsureExternalPinSlot()
    {
        if (_externalPinSlot != null)
            return _externalPinSlot;

        _externalPinSlotText = new TextBlock
        {
            Classes = { "sidebar-pin-slot-text" },
            VerticalAlignment = VerticalAlignment.Center
        };

        var icon = new PathIcon
        {
            Classes = { "sidebar-pin-slot-icon" },
            Data = Geometry.Parse(Assets.Icons.Pin)
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, _externalPinSlotText }
        };

        var opaqueBacking = new Border
        {
            CornerRadius = new CornerRadius(8),
            IsHitTestVisible = false
        };
        opaqueBacking.Bind(Border.BackgroundProperty, new DynamicResourceExtension("WorkspaceSurfaceBrush"));

        var tintBacking = new Border
        {
            CornerRadius = new CornerRadius(8),
            IsHitTestVisible = false
        };
        tintBacking.Bind(Border.BackgroundProperty, new DynamicResourceExtension("SidebarPinSlotBgBrush"));

        var border = new Rectangle
        {
            Classes = { "sidebar-pin-slot-border" },
            IsHitTestVisible = false
        };

        var grid = new Grid
        {
            Children = { opaqueBacking, tintBacking, border, content }
        };

        // Host on PinDropOverlay so showing the slot never shifts rows under the pointer.
        _externalPinSlot = new Border
        {
            Classes = { "sidebar-pin-slot" },
            Height = 30,
            Margin = default,
            Background = Brushes.Transparent,
            ClipToBounds = false,
            Child = grid,
            IsHitTestVisible = false,
            Opacity = 1
        };
        _externalPinSlot.Bind(Border.BoxShadowProperty, new DynamicResourceExtension("ControlSurfaceShadow"));
        return _externalPinSlot;
    }

    private static string FormatPinSlotLabel(string[] folderPaths)
    {
        if (folderPaths.Length == 1)
        {
            var name = new DirectoryInfo(folderPaths[0]).Name;
            if (string.IsNullOrWhiteSpace(name)) name = folderPaths[0];
            return LocalizationText.Get("sidebar.drop.pin_single", name);
        }
        return LocalizationText.Get("sidebar.drop.pin_multiple", folderPaths.Length);
    }

    private ExternalPinDropSlot? FindExternalPinDropSlot(DragEventArgs e, string[] paths)
    {
        if (paths.Length == 0 || !paths.All(Directory.Exists) || ViewModel == null)
            return null;

        var position = e.GetPosition(this);
        var label = FormatPinSlotLabel(paths);

        for (var visual = this.InputHitTest(position) as Visual;
             visual != null && visual != this;
             visual = visual.GetVisualParent())
        {
            if (visual is Border { DataContext: PinnedFolder pin } row && row.Classes.Contains("sidebar-item"))
            {
                var local = this.TranslatePoint(position, row);
                if (local == null || row.Bounds.Height <= 0)
                    return null;
                var ratio = local.Value.Y / row.Bounds.Height;
                // Middle 50% keeps move-into-folder semantics; top/bottom 25% shows the pin insertion slot.
                if (ratio >= 0.25 && ratio <= 0.75)
                    return null;

                var after = ratio > 0.75;
                return new ExternalPinDropSlot(pin.GroupId, pin.Id, after, row, label);
            }

            // Do not hijack drags over system folders, disks, network, trash, etc.
            if (visual is Border item && item.Classes.Contains("sidebar-item"))
                return null;

            if (ReferenceEquals(visual, PinnedFoldersHeaderRow) || ReferenceEquals(visual, FavoritesPinDivider)
                || ReferenceEquals(visual, FavoritesTopSlotHost))
            {
                var firstPin = ViewModel.PinnedFolders.FirstOrDefault();
                var guide = ReferenceEquals(visual, FavoritesPinDivider) ? (Control)FavoritesPinDivider : PinnedFoldersHeaderRow;
                return new ExternalPinDropSlot(0, firstPin?.Id, AfterAnchor: firstPin == null, guide, label);
            }

            if (ReferenceEquals(visual, PinnedFoldersControl) || ReferenceEquals(visual, FavoritesTailSlotHost))
            {
                var nearest = FindNearestPinRowSlot(PinnedFoldersControl, 0, position, label);
                return nearest ?? new ExternalPinDropSlot(0, null, AfterAnchor: true,
                    PinnedFoldersHeaderRow, label);
            }

            if (visual is Grid { DataContext: PinnedFolderGroup headerGroup } header
                && header.Classes.Contains("custom-group-header"))
            {
                var first = headerGroup.Folders.FirstOrDefault();
                return new ExternalPinDropSlot(headerGroup.Id, first?.Id, AfterAnchor: first == null, header, label);
            }

            if (visual is StackPanel { DataContext: PinnedFolderGroup bodyGroup } body
                && body.Classes.Contains("pinned-folder-group"))
            {
                var items = body.GetVisualDescendants().OfType<ItemsControl>().FirstOrDefault();
                var headerGuide = body.GetVisualDescendants().OfType<Grid>()
                    .FirstOrDefault(g => g.Classes.Contains("custom-group-header")) ?? (Control)body;
                var nearest = items != null ? FindNearestPinRowSlot(items, bodyGroup.Id, position, label) : null;
                return nearest ?? new ExternalPinDropSlot(bodyGroup.Id, null, AfterAnchor: true, headerGuide, label);
            }
        }

        return null;
    }

    private ExternalPinDropSlot? FindNearestPinRowSlot(ItemsControl itemsControl, int groupId, Point sidebarPosition, string label)
    {
        var rows = itemsControl.GetVisualDescendants()
            .OfType<Border>()
            .Where(b => b.Classes.Contains("sidebar-item") && b.DataContext is PinnedFolder && b.IsEffectivelyVisible)
            .Select(b => (Row: b, Pin: (PinnedFolder)b.DataContext!, TopLeft: b.TranslatePoint(default, this)))
            .Where(t => t.TopLeft != null)
            .OrderBy(t => t.TopLeft!.Value.Y)
            .ToArray();

        if (rows.Length == 0)
            return null;

        // Snap margin gaps between rows to the adjacent row seam instead of jumping to the tail.
        for (var i = 0; i < rows.Length; i++)
        {
            var (row, pin, topLeft) = rows[i];
            var top = topLeft!.Value.Y;
            var mid = top + row.Bounds.Height / 2;
            if (sidebarPosition.Y < mid)
                return new ExternalPinDropSlot(groupId, pin.Id, AfterAnchor: false, row, label);
        }

        var last = rows[^1];
        return new ExternalPinDropSlot(groupId, last.Pin.Id, AfterAnchor: true, last.Row, label);
    }

    private bool IsSameLogicalPinSlot(ExternalPinDropSlot a, ExternalPinDropSlot b)
    {
        if (a.GroupId != b.GroupId) return false;
        if (a.AnchorId == b.AnchorId && a.AfterAnchor == b.AfterAnchor) return true;

        var folders = a.GroupId == 0
            ? ViewModel?.PinnedFolders
            : ViewModel?.CustomGroups.FirstOrDefault(g => g.Id == a.GroupId)?.Folders;
        if (folders == null || folders.Count == 0) return false;

        var indexA = ResolveSlotIndex(folders, a);
        var indexB = ResolveSlotIndex(folders, b);
        return indexA >= 0 && indexA == indexB;
    }

    private static int ResolveSlotIndex(IReadOnlyList<PinnedFolder> folders, ExternalPinDropSlot slot)
    {
        if (slot.AnchorId == null)
            return slot.AfterAnchor ? folders.Count : 0;

        for (var i = 0; i < folders.Count; i++)
        {
            if (folders[i].Id == slot.AnchorId.Value)
                return slot.AfterAnchor ? i + 1 : i;
        }
        return -1;
    }

    private void ShowExternalPinDropSlot(ExternalPinDropSlot slot)
    {
        CancelExternalPinSlotClear();
        if (PinDropOverlay == null) return;

        if (_activePinSlot != null && IsSameLogicalPinSlot(_activePinSlot, slot))
        {
            if (_externalPinSlotText != null) _externalPinSlotText.Text = slot.Label;
            if (_externalPinSlot != null) PositionExternalPinSlot(_externalPinSlot, _activePinSlot);
            return;
        }

        _activePinSlot = slot;
        var indicator = EnsureExternalPinSlot();
        if (_externalPinSlotText != null)
            _externalPinSlotText.Text = slot.Label;

        if (!ReferenceEquals(indicator.Parent, PinDropOverlay))
        {
            DetachExternalPinSlot();
            PinDropOverlay.Children.Add(indicator);
        }

        PositionExternalPinSlot(indicator, slot);
    }

    private void PositionExternalPinSlot(Border indicator, ExternalPinDropSlot slot)
    {
        var guide = slot.Guide;
        var useBottom = slot.AfterAnchor || ReferenceEquals(guide, PinnedFoldersHeaderRow)
            || ReferenceEquals(guide, FavoritesPinDivider) || guide.Classes.Contains("custom-group-header");
        var anchorPoint = new Point(0, useBottom ? guide.Bounds.Height : 0);
        var seam = guide.TranslatePoint(anchorPoint, PinDropOverlay);
        if (seam == null)
            return;

        var overlayWidth = PinDropOverlay.Bounds.Width > 0 ? PinDropOverlay.Bounds.Width : Bounds.Width;
        var overlayHeight = PinDropOverlay.Bounds.Height > 0 ? PinDropOverlay.Bounds.Height : Bounds.Height;
        var width = Math.Max(0, overlayWidth - 16);
        var maxTop = Math.Max(2, overlayHeight - indicator.Height - 2);
        var top = Math.Clamp(seam.Value.Y - indicator.Height / 2, 2, maxTop);

        if (Math.Abs(indicator.Width - width) > 0.5)
            indicator.Width = width;
        if (Math.Abs(Canvas.GetLeft(indicator) - 8) > 0.5)
            Canvas.SetLeft(indicator, 8);
        if (double.IsNaN(Canvas.GetTop(indicator)) || Math.Abs(Canvas.GetTop(indicator) - top) > 0.5)
            Canvas.SetTop(indicator, top);
    }

    private void ScheduleExternalPinSlotClear()
    {
        if (_activePinSlot == null) return;
        if (_pinSlotLeaveTimer == null)
        {
            _pinSlotLeaveTimer = new DispatcherTimer { Interval = PinSlotLeaveDebounce };
            _pinSlotLeaveTimer.Tick += (_, _) =>
            {
                _pinSlotLeaveTimer.Stop();
                ClearExternalPinDropSlot();
            };
        }
        _pinSlotLeaveTimer.Stop();
        _pinSlotLeaveTimer.Start();
    }

    private void CancelExternalPinSlotClear()
    {
        _pinSlotLeaveTimer?.Stop();
    }

    private void DetachExternalPinSlot()
    {
        if (_externalPinSlot?.Parent is Panel oldParent)
            oldParent.Children.Remove(_externalPinSlot);
    }

    private void ClearExternalPinDropSlot()
    {
        CancelExternalPinSlotClear();
        _activePinSlot = null;
        DetachExternalPinSlot();
    }

    private void ApplyFavoritesItemOrder()
    {
        if (FavoritesSystemItemsHost == null) return;
        var order = ViewModel?.SidebarFavoritesItemOrder ?? FileListViewModel.DefaultSidebarFavoritesItemOrder;
        ReorderChildrenByTag(FavoritesSystemItemsHost, order);
        ApplyFavoritesGridLayout(_isCardLayoutApplied);
    }

    private void ApplyLocationsItemOrder()
    {
        if (LocationsItemsHost == null) return;
        var order = ViewModel?.SidebarLocationsItemOrder ?? FileListViewModel.DefaultSidebarLocationsItemOrder;
        if (_locationsInCardGrid && LocationsQuickTilesHost != null)
        {
            ReorderChildrenByTag(LocationsQuickTilesHost, order);
            ApplyLocationsGridLayout(useCards: true, narrow: _isNarrowCards);
        }
        else
        {
            ReorderChildrenByTag(LocationsItemsHost, order);
        }
    }

    private void ApplyAiItemOrder()
    {
        if (AiPanel == null) return;
        var order = ViewModel?.SidebarAiItemOrder ?? FileListViewModel.DefaultSidebarAiItemOrder;
        ReorderChildrenByTag(AiPanel, order);
        ApplyAiGridLayout(_isCardLayoutApplied);
    }

    private void ApplyPluginItemsSplit()
    {
        if (PluginSidebarItemsBeforeGitList == null || PluginSidebarItemsList == null) return;
        var vm = ViewModel;
        if (vm == null)
        {
            PluginSidebarItemsBeforeGitList.ItemsSource = null;
            PluginSidebarItemsList.ItemsSource = null;
            return;
        }

        var visible = vm.PluginSidebarItems.ToArray();
        var order = vm.PluginSidebarItemOrder;
        var gitIndex = -1;
        for (var i = 0; i < order.Count; i++)
        {
            if (string.Equals(order[i], VirtualPath.Git, StringComparison.Ordinal))
            {
                gitIndex = i;
                break;
            }
        }

        if (gitIndex <= 0)
        {
            PluginSidebarItemsBeforeGitList.ItemsSource = Array.Empty<object>();
            PluginSidebarItemsBeforeGitList.IsVisible = false;
            PluginSidebarItemsList.ItemsSource = visible;
            PluginSidebarItemsList.IsVisible = visible.Length > 0;
            return;
        }

        var beforeRoutes = new HashSet<string>(order.Take(gitIndex), StringComparer.Ordinal);
        var before = visible.Where(item => beforeRoutes.Contains(item.VirtualRoute)).ToArray();
        var after = visible.Where(item => !beforeRoutes.Contains(item.VirtualRoute)).ToArray();

        PluginSidebarItemsBeforeGitList.ItemsSource = before;
        PluginSidebarItemsBeforeGitList.IsVisible = before.Length > 0;
        PluginSidebarItemsList.ItemsSource = after;
        PluginSidebarItemsList.IsVisible = after.Length > 0;
    }

    private static void ReorderChildrenByTag(Panel host, IReadOnlyList<string> order)
    {
        var byTag = new Dictionary<string, Control>(StringComparer.Ordinal);
        foreach (var child in host.Children)
        {
            if (child.Tag is string tag)
                byTag[string.Equals(tag, VirtualPath.Network, StringComparison.Ordinal) ? "network" : tag] = child;
        }

        var desired = new List<Control>(host.Children.Count);
        foreach (var key in order)
        {
            if (byTag.Remove(key, out var control))
                desired.Add(control);
        }
        foreach (var remaining in byTag.Values)
            desired.Add(remaining);

        for (var i = 0; i < desired.Count; i++)
        {
            var currentIndex = host.Children.IndexOf(desired[i]);
            if (currentIndex >= 0 && currentIndex != i)
                host.Children.Move(currentIndex, i);
        }
    }

    private void PlaceSidebarToggleButton(string? firstVisibleKey)
    {
        if (SidebarToggleButton == null || SidebarFallbackToggleRow == null) return;

        Grid targetHost;
        bool useFallback;

        if (_isRailMode || firstVisibleKey == null)
        {
            targetHost = SidebarFallbackToggleRow;
            useFallback = true;
        }
        else
        {
            targetHost = firstVisibleKey switch
            {
                "favorites" => PinnedFoldersHeaderRow,
                "recent_files" => RecentFilesSectionHeader,
                "locations" => LocationsSectionHeader,
                "mounts" => MountedLocationsHeader,
                "plugins" => PluginsSectionHeader,
                "ai" => AiSectionHeader,
                "custom_groups" => CustomGroupsControl.GetVisualDescendants()
                    .OfType<Grid>()
                    .FirstOrDefault(g => g.Classes.Contains("custom-group-header"))
                    ?? SidebarFallbackToggleRow,
                _ => SidebarFallbackToggleRow
            };
            useFallback = ReferenceEquals(targetHost, SidebarFallbackToggleRow);
        }

        SidebarFallbackToggleRow.IsVisible = useFallback;

        if (!ReferenceEquals(SidebarToggleButton.Parent, targetHost))
        {
            if (SidebarToggleButton.Parent is Panel oldParent)
                oldParent.Children.Remove(SidebarToggleButton);
            Grid.SetColumn(SidebarToggleButton, _isRailMode ? 0 : 1);
            Grid.SetColumnSpan(SidebarToggleButton, _isRailMode ? 2 : 1);
            targetHost.Children.Add(SidebarToggleButton);
        }
        else
        {
            Grid.SetColumn(SidebarToggleButton, _isRailMode ? 0 : 1);
            Grid.SetColumnSpan(SidebarToggleButton, _isRailMode ? 2 : 1);
        }
    }
}
