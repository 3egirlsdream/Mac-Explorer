using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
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
        Panel Host,
        int InsertIndex,
        string Label);

    private Border? _externalPinSlot;
    private TextBlock? _externalPinSlotText;
    private ExternalPinDropSlot? _activePinSlot;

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
            Data = Avalonia.Media.Geometry.Parse(Assets.Icons.Pin)
        };

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(10, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children = { icon, _externalPinSlotText }
        };

        var border = new Rectangle
        {
            Classes = { "sidebar-pin-slot-border" }
        };

        var grid = new Grid
        {
            Children = { border, content }
        };

        _externalPinSlot = new Border
        {
            Classes = { "sidebar-pin-slot" },
            Child = grid,
            IsHitTestVisible = true,
            Opacity = 1
        };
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
            // Keep current slot stable while pointer moves over the newly opened gap.
            if (_externalPinSlot != null && ReferenceEquals(visual, _externalPinSlot) && _activePinSlot != null)
                return _activePinSlot;

            if (visual is Border { DataContext: PinnedFolder pin } row && row.Classes.Contains("sidebar-item"))
            {
                var local = this.TranslatePoint(position, row);
                if (local == null || row.Bounds.Height <= 0)
                    return null;
                var ratio = local.Value.Y / row.Bounds.Height;
                // Middle 50% keeps move-into-folder semantics; top/bottom 25% opens a pin insertion slot.
                if (ratio >= 0.25 && ratio <= 0.75)
                    return null;

                if (row.Parent is not Panel rowHost)
                    return null;

                var after = ratio > 0.75;
                return new ExternalPinDropSlot(
                    pin.GroupId,
                    pin.Id,
                    after,
                    rowHost,
                    after ? rowHost.Children.Count : 0,
                    label);
            }

            // Do not hijack drags over system folders, disks, network, trash, etc.
            if (visual is Border item && item.Classes.Contains("sidebar-item"))
                return null;

            if (ReferenceEquals(visual, PinnedFoldersHeaderRow) || ReferenceEquals(visual, FavoritesPinDivider))
            {
                var firstPin = ViewModel.PinnedFolders.FirstOrDefault();
                return new ExternalPinDropSlot(
                    0,
                    firstPin?.Id,
                    AfterAnchor: firstPin == null,
                    FavoritesTopSlotHost,
                    0,
                    label);
            }

            if (ReferenceEquals(visual, FavoritesTopSlotHost))
            {
                var firstPin = ViewModel.PinnedFolders.FirstOrDefault();
                return new ExternalPinDropSlot(0, firstPin?.Id, firstPin == null, FavoritesTopSlotHost, 0, label);
            }

            if (ReferenceEquals(visual, PinnedFoldersControl) || ReferenceEquals(visual, FavoritesTailSlotHost))
            {
                return new ExternalPinDropSlot(0, null, AfterAnchor: true, FavoritesTailSlotHost, 0, label);
            }

            if (visual is Grid { DataContext: PinnedFolderGroup headerGroup } header
                && header.Classes.Contains("custom-group-header"))
            {
                var container = header.Parent as StackPanel;
                var topHost = container?.GetVisualDescendants().OfType<StackPanel>()
                    .FirstOrDefault(p => p.Classes.Contains("custom-group-top-slot"));
                var first = headerGroup.Folders.FirstOrDefault();
                // Collapsed groups still accept drop on header without forcing layout expansion.
                var host = topHost is { IsEffectivelyVisible: true } ? topHost : FavoritesTailSlotHost;
                return new ExternalPinDropSlot(headerGroup.Id, first?.Id, first == null, host, 0, label);
            }

            if (visual is StackPanel { DataContext: PinnedFolderGroup bodyGroup } body
                && body.Classes.Contains("pinned-folder-group"))
            {
                var tailHost = body.GetVisualDescendants().OfType<StackPanel>()
                    .FirstOrDefault(p => p.Classes.Contains("custom-group-tail-slot"));
                if (tailHost is { IsEffectivelyVisible: true })
                    return new ExternalPinDropSlot(bodyGroup.Id, null, AfterAnchor: true, tailHost, 0, label);
                return new ExternalPinDropSlot(bodyGroup.Id, null, AfterAnchor: true, FavoritesTailSlotHost, 0, label);
            }
        }

        return null;
    }

    private void ShowExternalPinDropSlot(ExternalPinDropSlot slot)
    {
        var showVisualHost = !ReferenceEquals(slot.Host, FavoritesTailSlotHost)
            || slot.GroupId == 0;

        if (_activePinSlot != null
            && _activePinSlot.GroupId == slot.GroupId
            && _activePinSlot.AnchorId == slot.AnchorId
            && _activePinSlot.AfterAnchor == slot.AfterAnchor
            && ReferenceEquals(_activePinSlot.Host, slot.Host)
            && _activePinSlot.InsertIndex == slot.InsertIndex)
        {
            if (_externalPinSlotText != null) _externalPinSlotText.Text = slot.Label;
            return;
        }

        ClearExternalPinDropSlot();
        _activePinSlot = slot;

        if (!showVisualHost)
            return;

        var indicator = EnsureExternalPinSlot();
        if (_externalPinSlotText != null)
            _externalPinSlotText.Text = slot.Label;

        DetachExternalPinSlot();
        var clamped = Math.Clamp(slot.InsertIndex, 0, slot.Host.Children.Count);
        slot.Host.Children.Insert(clamped, indicator);
    }

    private void DetachExternalPinSlot()
    {
        if (_externalPinSlot?.Parent is Panel oldParent)
            oldParent.Children.Remove(_externalPinSlot);
    }

    private void ClearExternalPinDropSlot()
    {
        _activePinSlot = null;
        DetachExternalPinSlot();
    }

    private void ApplyFavoritesItemOrder()
    {
        if (FavoritesSystemItemsHost == null) return;
        var order = ViewModel?.SidebarFavoritesItemOrder ?? FileListViewModel.DefaultSidebarFavoritesItemOrder;
        ReorderChildrenByTag(FavoritesSystemItemsHost, order);
    }

    private void ApplyLocationsItemOrder()
    {
        if (LocationsItemsHost == null) return;
        var order = ViewModel?.SidebarLocationsItemOrder ?? FileListViewModel.DefaultSidebarLocationsItemOrder;
        ReorderChildrenByTag(LocationsItemsHost, order);
    }

    private void ApplyAiItemOrder()
    {
        if (AiPanel == null) return;
        var order = ViewModel?.SidebarAiItemOrder ?? FileListViewModel.DefaultSidebarAiItemOrder;
        ReorderChildrenByTag(AiPanel, order);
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
                byTag[tag] = child;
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
