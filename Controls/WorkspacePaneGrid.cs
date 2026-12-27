using Avalonia;
using Avalonia.Controls;
using MacExplorer.ViewModels;

namespace MacExplorer.Controls;

public sealed class WorkspacePaneGrid : Grid
{
    private TabGroupViewModel? _group;
    internal PaneLayout? RenderedLayout { get; private set; }

    internal void ApplyLayout(PaneLayout layout, PaneLayoutDefinition definition, TabGroupViewModel? group)
    {
        if (layout == RenderedLayout && group == _group) return;

        if (_group != null && RenderedLayout is { } previous && previous != PaneLayout.Single)
            _group.PaneWeights[previous] = (RowDefinitions.Select(row => row.Height.Value).ToArray(),
                ColumnDefinitions.Select(column => column.Width.Value).ToArray());

        foreach (var splitter in Children.OfType<GridSplitter>().ToArray())
            Children.Remove(splitter);
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        var rows = definition.RowWeights;
        var columns = definition.ColumnWeights;
        if (group != null && group.PaneWeights.TryGetValue(layout, out var weights))
            (rows, columns) = weights;
        for (var row = 0; row < definition.Rows; row++)
            RowDefinitions.Add(new RowDefinition(rows?[row] ?? 1, GridUnitType.Star));
        for (var column = 0; column < definition.Columns; column++)
            ColumnDefinitions.Add(new ColumnDefinition(columns?[column] ?? 1, GridUnitType.Star));

        // Only the leading edges of panes have neighbors. This leaves the full-height
        // pane in asymmetric layouts clear of horizontal resize targets.
        foreach (var slot in definition.Slots)
        {
            if (slot.Column > 0) AddSplitter(slot, GridResizeDirection.Columns);
            if (slot.Row > 0) AddSplitter(slot, GridResizeDirection.Rows);
        }
        RenderedLayout = layout;
        _group = group;
    }

    internal void Reset()
    {
        foreach (var splitter in Children.OfType<GridSplitter>().ToArray())
            Children.Remove(splitter);
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        RenderedLayout = null;
        _group = null;
    }

    private void AddSplitter(PaneSlotPlacement slot, GridResizeDirection direction)
    {
        var splitter = new GridSplitter
        {
            ResizeDirection = direction,
            ResizeBehavior = GridResizeBehavior.PreviousAndCurrent,
            Classes = { "workspace-splitter", direction == GridResizeDirection.Columns ? "columns" : "rows" }
        };
        SetColumn(splitter, slot.Column);
        SetRow(splitter, slot.Row);
        if (direction == GridResizeDirection.Columns) SetRowSpan(splitter, slot.RowSpan);
        else SetColumnSpan(splitter, slot.ColumnSpan);
        Children.Add(splitter);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // Keep neighboring panes reachable even when four share a narrow window.
        if (ColumnDefinitions.Count > 1)
        {
            var minimum = Math.Min(200, availableSize.Width / (2 * ColumnDefinitions.Count));
            foreach (var column in ColumnDefinitions) column.MinWidth = minimum;
        }
        if (RowDefinitions.Count > 1)
        {
            var minimum = Math.Min(120, availableSize.Height / (2 * RowDefinitions.Count));
            foreach (var row in RowDefinitions) row.MinHeight = minimum;
        }
        return base.MeasureOverride(availableSize);
    }
}
