using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using MacExplorer.ViewModels;

namespace MacExplorer.Views;

public partial class FinderSidebarView
{
    private const double SingleColumnFallbackThreshold = 185;
    private bool _isCardLayoutApplied;

    private void UpdateSidebarLayoutMode(bool force = false)
    {
        var rawWantCards = !_isRailMode && (ViewModel?.UseSidebarCardLayout ?? false);
        var width = Bounds.Width;
        var wantCards = rawWantCards && (width <= 0 || width >= SingleColumnFallbackThreshold);

        var changed = force || _isCardLayoutApplied != wantCards;
        _isCardLayoutApplied = wantCards;

        Classes.Set("card-mode", wantCards);

        if (changed)
            ApplyCardLayoutHosts(wantCards);
    }

    private void OnSidebarSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_isRailMode || !(ViewModel?.UseSidebarCardLayout ?? false)) return;
        UpdateSidebarLayoutMode();
    }

    private void ApplyCardLayoutHosts(bool useCards)
    {
        ApplyFavoritesGridLayout(useCards);
        ApplyAiGridLayout(useCards);
        ApplyLocationsItemOrder();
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
