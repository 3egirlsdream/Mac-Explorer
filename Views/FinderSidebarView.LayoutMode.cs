using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class FinderSidebarView
{
    private const double NarrowLocationsTileThreshold = 212;
    private const double SingleColumnFallbackThreshold = 185;
    private bool _isCardLayoutApplied;
    private bool _isNarrowCards;
    private bool _locationsInCardGrid;

    private void UpdateSidebarLayoutMode(bool force = false)
    {
        var rawWantCards = !_isRailMode && (ViewModel?.UseSidebarCardLayout ?? false);
        var width = Bounds.Width;
        var wantCards = rawWantCards && (width <= 0 || width >= SingleColumnFallbackThreshold);
        var wantNarrow = wantCards && width > 0 && width < NarrowLocationsTileThreshold;

        var changed = force
            || _isCardLayoutApplied != wantCards
            || _isNarrowCards != wantNarrow;
        _isCardLayoutApplied = wantCards;
        _isNarrowCards = wantNarrow;

        Classes.Set("card-mode", wantCards);
        Classes.Set("narrow-cards", wantNarrow);

        if (changed)
            ApplyCardLayoutHosts(wantCards, wantNarrow);
    }

    private void OnSidebarSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_isRailMode || !(ViewModel?.UseSidebarCardLayout ?? false)) return;
        UpdateSidebarLayoutMode();
    }

    private void ApplyCardLayoutHosts(bool useCards, bool narrow)
    {
        ApplyFavoritesGridLayout(useCards);
        ApplyLocationsGridLayout(useCards, narrow);
        ApplyAiGridLayout(useCards);
    }

    private void ApplyFavoritesGridLayout(bool useCards)
    {
        if (FavoritesSystemItemsHost == null) return;
        if (!useCards)
        {
            ApplyVerticalGridLayout(FavoritesSystemItemsHost);
            return;
        }

        var visible = GetOrderedVisibleChildren(FavoritesSystemItemsHost);
        var cols = visible.Count <= 1 ? 1 : 2;
        ApplyMultiColumnGridLayout(FavoritesSystemItemsHost, visible, cols, colSpacing: 4, rowSpacing: 2, new Thickness(4, 0, 4, 0));
    }

    private void ApplyLocationsGridLayout(bool useCards, bool narrow)
    {
        if (LocationsItemsHost == null || LocationsQuickTilesHost == null) return;

        var shortItems = new[] { NetworkItem, ApplicationsItem, TrashItem }
            .Where(item => item != null)
            .Cast<Border>()
            .ToArray();

        if (!useCards)
        {
            if (_locationsInCardGrid)
            {
                foreach (var item in shortItems)
                {
                    LocationsQuickTilesHost.Children.Remove(item);
                    if (!LocationsItemsHost.Children.Contains(item))
                        LocationsItemsHost.Children.Add(item);
                }
                _locationsInCardGrid = false;
            }
            LocationsQuickTilesHost.IsVisible = false;
            LocationsQuickTilesHost.RowDefinitions.Clear();
            LocationsQuickTilesHost.ColumnDefinitions.Clear();
            ApplyLocationsItemOrder();
            return;
        }

        var order = ViewModel?.SidebarLocationsItemOrder ?? FileListViewModel.DefaultSidebarLocationsItemOrder;
        var orderedShort = new List<Border>(shortItems.Length);
        foreach (var key in order)
        {
            var match = shortItems.FirstOrDefault(item =>
                string.Equals(ReferenceEquals(item, NetworkItem) ? "network" : item.Tag as string, key, StringComparison.Ordinal));
            if (match != null) orderedShort.Add(match);
        }
        foreach (var item in shortItems)
        {
            if (!orderedShort.Contains(item)) orderedShort.Add(item);
        }

        if (!_locationsInCardGrid)
        {
            foreach (var item in orderedShort)
            {
                LocationsItemsHost.Children.Remove(item);
                if (!LocationsQuickTilesHost.Children.Contains(item))
                    LocationsQuickTilesHost.Children.Add(item);
            }
            _locationsInCardGrid = true;
        }
        else
        {
            ReorderChildrenByTag(LocationsQuickTilesHost, order);
        }

        var visible = orderedShort.Where(c => c.IsVisible).Cast<Control>().ToList();
        LocationsQuickTilesHost.IsVisible = visible.Count > 0;
        if (visible.Count == 0)
        {
            LocationsQuickTilesHost.RowDefinitions.Clear();
            LocationsQuickTilesHost.ColumnDefinitions.Clear();
            return;
        }

        var cols = visible.Count <= 1 ? 1 : (visible.Count == 2 || narrow ? 2 : 3);
        ApplyMultiColumnGridLayout(LocationsQuickTilesHost, visible, cols, colSpacing: 4, rowSpacing: 2, new Thickness(4, 2, 4, 0));
    }

    private void ApplyAiGridLayout(bool useCards)
    {
        if (AiPanel == null) return;
        if (!useCards)
        {
            ApplyVerticalGridLayout(AiPanel);
            return;
        }

        var visible = GetOrderedVisibleChildren(AiPanel);
        AiPanel.Margin = new Thickness(4, 0, 4, 0);
        AiPanel.ColumnSpacing = 4;
        AiPanel.RowSpacing = 2;
        AiPanel.RowDefinitions.Clear();
        AiPanel.ColumnDefinitions.Clear();

        if (visible.Count == 0) return;

        AiPanel.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        AiPanel.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        var row = 0;
        var i = 0;
        while (i < visible.Count)
        {
            AiPanel.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var current = visible[i];
            var isFullRow = ReferenceEquals(current, AiTextSearchItem);

            if (isFullRow)
            {
                Grid.SetRow(current, row);
                Grid.SetColumn(current, 0);
                Grid.SetColumnSpan(current, 2);
                Grid.SetRowSpan(current, 1);
                i++;
            }
            else if (i + 1 < visible.Count && !ReferenceEquals(visible[i + 1], AiTextSearchItem))
            {
                var next = visible[i + 1];
                Grid.SetRow(current, row);
                Grid.SetColumn(current, 0);
                Grid.SetColumnSpan(current, 1);
                Grid.SetRowSpan(current, 1);

                Grid.SetRow(next, row);
                Grid.SetColumn(next, 1);
                Grid.SetColumnSpan(next, 1);
                Grid.SetRowSpan(next, 1);
                i += 2;
            }
            else
            {
                Grid.SetRow(current, row);
                Grid.SetColumn(current, 0);
                Grid.SetColumnSpan(current, 2);
                Grid.SetRowSpan(current, 1);
                i++;
            }
            row++;
        }
    }

    private static List<Control> GetOrderedVisibleChildren(Panel host)
        => host.Children.Where(c => c.IsVisible).ToList();

    private static void ApplyVerticalGridLayout(Grid grid)
    {
        grid.Margin = default;
        grid.ColumnSpacing = 0;
        grid.RowSpacing = 0;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        for (var i = 0; i < grid.Children.Count; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            var child = grid.Children[i];
            Grid.SetColumn(child, 0);
            Grid.SetRow(child, i);
            Grid.SetColumnSpan(child, 1);
            Grid.SetRowSpan(child, 1);
        }
    }

    private static void ApplyMultiColumnGridLayout(
        Grid grid,
        IReadOnlyList<Control> visible,
        int cols,
        double colSpacing,
        double rowSpacing,
        Thickness margin)
    {
        grid.Margin = margin;
        grid.ColumnSpacing = colSpacing;
        grid.RowSpacing = rowSpacing;
        grid.ColumnDefinitions.Clear();
        grid.RowDefinitions.Clear();

        if (visible.Count == 0) return;

        for (var c = 0; c < cols; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));

        var rows = (int)Math.Ceiling(visible.Count / (double)cols);
        for (var r = 0; r < rows; r++)
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));

        for (var i = 0; i < visible.Count; i++)
        {
            var row = i / cols;
            var col = i % cols;
            var isLast = i == visible.Count - 1;
            var span = isLast ? cols - col : 1;

            var child = visible[i];
            Grid.SetRow(child, row);
            Grid.SetColumn(child, col);
            Grid.SetColumnSpan(child, span);
            Grid.SetRowSpan(child, 1);
        }
    }
}
