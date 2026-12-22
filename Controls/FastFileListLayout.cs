using Avalonia;
using MacExplorer.Models;
using MacExplorer.Services.Impl;

namespace MacExplorer.Controls;

internal readonly record struct FastFileListGroup(string Name, int Count, int? DisplayCount = null);

internal readonly record struct FastFileListDetailColumn(FileListColumn Column, double Left, double Width)
{
    public double TextWidth => Width - (Column == FileListColumn.Size ? 12 : 8);

    public double TextX(double textWidth) => Column == FileListColumn.Size
        ? Left + Width - 12 - Math.Ceiling(textWidth)
        : Left;

    public static FastFileListDetailColumn[] Build(
        FileListColumnWidths widths,
        double firstColumnX,
        IReadOnlyList<FileListColumn>? order = null,
        double nameIconSlot = 0)
    {
        var sequence = order ?? FileListColumnLayoutService.DefaultOrder;
        var details = new List<FastFileListDetailColumn>(sequence.Count);
        var x = firstColumnX;
        foreach (var column in sequence)
        {
            var width = widths[column];
            if (width <= 0) continue;
            if (column == FileListColumn.Name)
            {
                x += width + nameIconSlot;
                continue;
            }
            details.Add(new(column, x, width));
            x += width;
        }
        return details.ToArray();
    }

    public static double FindNameLeft(
        FileListColumnWidths widths,
        double firstColumnX,
        IReadOnlyList<FileListColumn>? order = null)
    {
        var sequence = order ?? FileListColumnLayoutService.DefaultOrder;
        var x = firstColumnX;
        foreach (var column in sequence)
        {
            if (column == FileListColumn.Name) return x;
            var width = widths[column];
            if (width > 0) x += width;
        }
        return firstColumnX;
    }
}

/// <summary>One section per group; file positions are calculated without per-file layout objects.</summary>
internal sealed class FastFileListLayout
{
    internal const double HeaderHeight = 34;
    internal const double DefaultCellWidth = 120;
    internal const double GridInset = 0;
    internal const double CardSidePadding = 8;
    internal const double CardTopPadding = 4;
    internal const double DefaultPhotoRatio = 1.35;
    internal const double MinAspectRatio = 0.6;
    internal const double MaxAspectRatio = 2.4;

    internal readonly record struct Section(
        int First,
        int Count,
        double Top,
        double ContentTop,
        double Bottom,
        string? Name,
        double[] RowOffsets,
        int FirstWaterfallRow = 0,
        int WaterfallRowCount = 0);

    private readonly record struct WaterfallRow(int Start, int Count, double Y, double UnitWidth);

    private Section[] _sections = [];
    private WaterfallRow[] _waterfallRows = [];
    private double[] _ratioPrefix = [];
    private double _uniformRowHeight = FastFileList.RowHeight;
    public int Columns { get; private set; } = 1;
    public double CellWidth { get; private set; } = DefaultCellWidth;
    public double ItemHeight { get; private set; } = FastFileList.RowHeight;
    public double Gap { get; private set; }
    public double HorizontalPadding { get; private set; }
    public double Height { get; private set; }
    public double Width { get; private set; }
    public bool IsGrid { get; private set; }
    public GridLayoutStyle LayoutStyle { get; private set; } = GridLayoutStyle.Standard;
    public GridDensity Density { get; private set; } = GridDensity.UltraCompact;
    public int Count { get; private set; }
    public bool IsCardGrid => IsGrid && LayoutStyle != GridLayoutStyle.Standard;
    public bool IsWaterfall => IsGrid && LayoutStyle == GridLayoutStyle.Waterfall;
    public double RowStride => IsCardGrid ? ItemHeight + Gap : _uniformRowHeight;

    public static double GetGap(GridDensity density) => density switch
    {
        GridDensity.Compact => 4,
        GridDensity.Comfortable => 8,
        _ => 0
    };

    public void Build(int count, IReadOnlyList<FastFileListGroup> groups, bool grid, double width, bool hasVirtualRows,
        Func<int, double>? gridHeight = null, double headerHeight = HeaderHeight,
        double cellWidth = DefaultCellWidth, double? uniformGridHeight = null, double topInset = 0)
    {
        Count = count;
        Width = width;
        IsGrid = grid;
        LayoutStyle = GridLayoutStyle.Standard;
        Density = GridDensity.UltraCompact;
        Gap = 0;
        HorizontalPadding = GridInset;
        _waterfallRows = [];
        _ratioPrefix = [];
        CellWidth = cellWidth;
        Columns = grid ? Math.Max(1, (int)Math.Floor(Math.Max(CellWidth, width - 16) / CellWidth)) : 1;
        ItemHeight = grid ? (hasVirtualRows ? 136 : 116) + cellWidth - DefaultCellWidth : FastFileList.RowHeight;
        _uniformRowHeight = grid ? uniformGridHeight ?? ItemHeight : ItemHeight;
        var sections = new List<Section>(Math.Max(1, groups.Count));
        var first = 0;
        double top = Math.Max(0, topInset);
        if (groups.Count == 0) Add(null, count);
        else foreach (var group in groups) Add(group.Name, group.Count);
        _sections = sections.ToArray();
        Height = count == 0 ? 0 : top;

        void Add(string? name, int size)
        {
            var contentTop = top + (name == null ? 0 : headerHeight);
            var rowCount = (size + Columns - 1) / Columns;
            var offsets = grid && gridHeight != null ? new double[rowCount + 1] : [];
            for (var row = 0; row + 1 < offsets.Length; row++)
            {
                double height = 0;
                for (var column = 0; column < Columns && row * Columns + column < size; column++)
                    height = Math.Max(height, gridHeight!(first + row * Columns + column));
                offsets[row + 1] = offsets[row] + height;
            }
            var bottom = contentTop + (offsets.Length > 0 ? offsets[^1] : rowCount * _uniformRowHeight);
            sections.Add(new Section(first, size, top, contentTop, bottom, name, offsets));
            first += size;
            top = bottom;
        }
    }

    public void BuildCardGrid(int count, IReadOnlyList<FastFileListGroup> groups, GridLayoutStyle style,
        GridDensity density, double width, double targetSize, double headerHeight = HeaderHeight,
        Func<int, double>? aspectRatioProvider = null)
    {
        if (style == GridLayoutStyle.Standard)
        {
            Build(count, groups, grid: true, width, hasVirtualRows: false, headerHeight: headerHeight,
                cellWidth: targetSize + 64);
            return;
        }

        Count = count;
        Width = Math.Max(1, width);
        IsGrid = true;
        LayoutStyle = style;
        Density = density;
        Gap = GetGap(density);
        HorizontalPadding = CardSidePadding;
        var innerWidth = Math.Max(1, Width - HorizontalPadding * 2);
        var edge = Math.Min(innerWidth, Math.Max(24, targetSize));

        if (style == GridLayoutStyle.CompactGrid)
        {
            _waterfallRows = [];
            _ratioPrefix = [];
            Columns = Math.Max(1, (int)Math.Floor((innerWidth + Gap) / (edge + Gap)));
            CellWidth = (innerWidth - Gap * (Columns - 1)) / Columns;
            ItemHeight = CellWidth;
            _uniformRowHeight = ItemHeight + Gap;

            var sections = new List<Section>(Math.Max(1, groups.Count));
            var first = 0;
            double top = groups.Count == 0 ? CardTopPadding : 0;
            if (groups.Count == 0)
            {
                AddCompactSection(null, count, isLast: true);
            }
            else
            {
                for (var g = 0; g < groups.Count; g++)
                    AddCompactSection(groups[g].Name, groups[g].Count, isLast: g == groups.Count - 1);
            }
            _sections = sections.ToArray();
            Height = count == 0 ? 0 : top;

            void AddCompactSection(string? name, int size, bool isLast)
            {
                var contentTop = top + (name == null ? 0 : headerHeight);
                var rowCount = size == 0 ? 0 : (size + Columns - 1) / Columns;
                var contentHeight = rowCount == 0 ? 0 : rowCount * ItemHeight + (rowCount - 1) * Gap;
                var bottom = contentTop + contentHeight + (rowCount > 0 ? (isLast ? CardTopPadding : 8) : 0);
                sections.Add(new Section(first, size, top, contentTop, bottom, name, []));
                first += size;
                top = bottom;
            }
            return;
        }

        // Equal-height justified waterfall layout (ported from Watermark.Win PhotoGroupLayout).
        if (_ratioPrefix.Length != count + 1)
            _ratioPrefix = new double[count + 1];
        _ratioPrefix[0] = 0;
        for (var i = 0; i < count; i++)
        {
            var raw = aspectRatioProvider?.Invoke(i) ?? DefaultPhotoRatio;
            var clamped = double.IsFinite(raw) && raw > 0
                ? Math.Clamp(raw, MinAspectRatio, MaxAspectRatio)
                : DefaultPhotoRatio;
            _ratioPrefix[i + 1] = _ratioPrefix[i] + clamped;
        }

        ItemHeight = edge;
        CellWidth = edge;
        _uniformRowHeight = ItemHeight + Gap;
        Columns = Math.Max(1, (int)Math.Round((innerWidth + Gap) / (edge * DefaultPhotoRatio + Gap)));

        var waterfallRows = new List<WaterfallRow>(Math.Max(1, count / Math.Max(1, Columns)));
        var waterfallSections = new List<Section>(Math.Max(1, groups.Count));
        var sectionFirst = 0;
        double sectionTop = groups.Count == 0 ? CardTopPadding : 0;

        if (groups.Count == 0)
        {
            AddWaterfallSection(null, count, isLast: true);
        }
        else
        {
            for (var g = 0; g < groups.Count; g++)
                AddWaterfallSection(groups[g].Name, groups[g].Count, isLast: g == groups.Count - 1);
        }

        _waterfallRows = waterfallRows.ToArray();
        _sections = waterfallSections.ToArray();
        Height = count == 0 ? 0 : sectionTop;

        void AddWaterfallSection(string? name, int size, bool isLast)
        {
            var contentTop = sectionTop + (name == null ? 0 : headerHeight);
            var firstRow = waterfallRows.Count;
            var end = sectionFirst + size;
            var y = contentTop;
            for (var i = sectionFirst; i < end;)
            {
                // Choose the row break closest to the target height.
                var rowItems = 1;
                var used = edge * (_ratioPrefix[i + 1] - _ratioPrefix[i]);
                while (i + rowItems < end && used < innerWidth)
                {
                    var next = used + Gap + edge * (_ratioPrefix[i + rowItems + 1] - _ratioPrefix[i + rowItems]);
                    if (next > innerWidth && next - innerWidth > innerWidth - used) break;
                    used = next;
                    rowItems++;
                }
                var sumRatio = Math.Max(0.001, _ratioPrefix[i + rowItems] - _ratioPrefix[i]);
                var fitted = (innerWidth - (rowItems - 1) * Gap) / sumRatio;
                var unitWidth = i + rowItems == end ? Math.Min(edge, fitted) : fitted;
                waterfallRows.Add(new WaterfallRow(i, rowItems, y, unitWidth));
                y += ItemHeight + Gap;
                i += rowItems;
            }
            var rowCount = waterfallRows.Count - firstRow;
            var contentHeight = rowCount == 0 ? 0 : rowCount * ItemHeight + (rowCount - 1) * Gap;
            var bottom = contentTop + contentHeight + (rowCount > 0 ? (isLast ? CardTopPadding : 8) : 0);
            waterfallSections.Add(new Section(sectionFirst, size, sectionTop, contentTop, bottom, name, [], firstRow, rowCount));
            sectionFirst += size;
            sectionTop = bottom;
        }
    }

    private int SectionAt(double y)
    {
        var low = 0;
        var high = _sections.Length;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_sections[middle].Bottom <= y) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private int SectionForEntry(int index)
    {
        var low = 0;
        var high = _sections.Length - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_sections[middle].First + _sections[middle].Count <= index) low = middle + 1;
            else high = middle;
        }
        return low;
    }

    private int WaterfallRowForEntry(int index)
    {
        var low = 0;
        var high = _waterfallRows.Length - 1;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (_waterfallRows[middle].Start <= index) low = middle;
            else high = middle - 1;
        }
        return low;
    }

    public Rect Bounds(int index)
    {
        if (IsWaterfall)
        {
            var row = _waterfallRows[WaterfallRowForEntry(index)];
            var col = index - row.Start;
            var x = HorizontalPadding + (_ratioPrefix[index] - _ratioPrefix[row.Start]) * row.UnitWidth + col * Gap;
            var width = (_ratioPrefix[index + 1] - _ratioPrefix[index]) * row.UnitWidth;
            return new Rect(x, row.Y, width, ItemHeight);
        }

        var section = _sections[SectionForEntry(index)];
        var local = index - section.First;
        if (IsCardGrid)
        {
            var row = local / Columns;
            var col = local % Columns;
            return new Rect(HorizontalPadding + col * (CellWidth + Gap),
                section.ContentTop + row * (ItemHeight + Gap),
                CellWidth, ItemHeight);
        }

        return new Rect(IsGrid ? GridInset + local % Columns * CellWidth : 0,
            section.ContentTop + RowTop(section, local / Columns), IsGrid ? CellWidth : Width,
            RowTop(section, local / Columns + 1) - RowTop(section, local / Columns));
    }

    public int IndexAt(Point point)
    {
        if (Count == 0 || point.Y < 0 || point.X < 0 || point.X >= Width) return -1;
        var sectionIndex = SectionAt(point.Y);
        if (sectionIndex >= _sections.Length) return -1;
        var section = _sections[sectionIndex];
        if (section.Count == 0 || point.Y < section.ContentTop) return -1;

        if (IsWaterfall)
        {
            var localRow = (int)Math.Floor((point.Y - section.ContentTop) / RowStride);
            if (localRow < 0 || localRow >= section.WaterfallRowCount) return -1;
            var row = _waterfallRows[section.FirstWaterfallRow + localRow];
            if (point.Y > row.Y + ItemHeight) return -1;
            for (var i = row.Start; i < row.Start + row.Count; i++)
                if (Bounds(i).Contains(point)) return i;
            return -1;
        }

        if (IsCardGrid)
        {
            var relX = point.X - HorizontalPadding;
            var relY = point.Y - section.ContentTop;
            if (relX < 0 || relY < 0) return -1;
            var colStep = CellWidth + Gap;
            var rowStep = ItemHeight + Gap;
            var column = (int)Math.Floor(relX / colStep);
            var row = (int)Math.Floor(relY / rowStep);
            if (column < 0 || column >= Columns || row < 0) return -1;
            if (relX - column * colStep > CellWidth || relY - row * rowStep > ItemHeight) return -1;
            var index = section.First + row * Columns + column;
            return index < section.First + section.Count ? index : -1;
        }

        var stdColumn = IsGrid ? (int)Math.Floor((point.X - GridInset) / CellWidth) : 0;
        if (stdColumn < 0 || stdColumn >= Columns) return -1;
        var stdIndex = section.First + RowAt(section, point.Y - section.ContentTop) * Columns + stdColumn;
        return stdIndex < section.First + section.Count ? stdIndex : -1;
    }

    public (int First, int End) VisibleRange(double top, double bottom)
    {
        if (Count == 0 || _sections.Length == 0 || bottom <= 0) return (Count, Count);
        var firstSection = SectionAt(top);
        if (firstSection >= _sections.Length) return (Count, Count);
        var lastSection = Math.Min(_sections.Length - 1, SectionAt(Math.Max(top, bottom - 0.0001)));

        if (IsWaterfall)
        {
            var start = _sections[firstSection];
            var end = _sections[lastSection];
            if (_waterfallRows.Length == 0) return (Count, Count);
            var firstRow = start.WaterfallRowCount == 0
                ? start.FirstWaterfallRow
                : start.FirstWaterfallRow + Math.Clamp((int)Math.Floor((top - start.ContentTop) / RowStride), 0, start.WaterfallRowCount - 1);
            var lastRow = end.WaterfallRowCount == 0
                ? Math.Max(0, end.FirstWaterfallRow - 1)
                : end.FirstWaterfallRow + Math.Clamp((int)Math.Floor((bottom - end.ContentTop - 0.0001) / RowStride), 0, end.WaterfallRowCount - 1);
            if (firstRow >= _waterfallRows.Length || lastRow < firstRow) return (Count, Count);
            var wfFirst = _waterfallRows[firstRow].Start;
            var wfLastRow = _waterfallRows[Math.Min(_waterfallRows.Length - 1, lastRow)];
            var wfLast = wfLastRow.Start + wfLastRow.Count;
            return (wfFirst, Math.Max(wfFirst, wfLast));
        }

        var startSection = _sections[firstSection];
        var endSection = _sections[lastSection];
        var first = startSection.First + Math.Clamp(RowAt(startSection, top - startSection.ContentTop) * Columns, 0, startSection.Count);
        var last = endSection.First + Math.Clamp((RowAt(endSection, bottom - endSection.ContentTop - 0.0001) + 1) * Columns, 0, endSection.Count);
        return (first, Math.Max(first, last));
    }

    public IEnumerable<Section> VisibleHeaders(double top, double bottom)
    {
        for (var i = SectionAt(top); i < _sections.Length && _sections[i].Top < bottom; i++)
            if (_sections[i].Name != null && _sections[i].ContentTop > top)
                yield return _sections[i];
    }

    private double RowTop(Section section, int row)
        => section.RowOffsets.Length > 0 ? section.RowOffsets[row] : row * _uniformRowHeight;

    private int RowAt(Section section, double y)
    {
        if (section.RowOffsets.Length == 0)
        {
            if (y < 0) return 0;
            return (int)Math.Floor(y / Math.Max(1, _uniformRowHeight));
        }
        if (y < 0) return -1;
        var index = Array.BinarySearch(section.RowOffsets, y);
        return index >= 0 ? index : ~index - 1;
    }

    public int MoveVertical(int index, int delta)
    {
        if (Count == 0) return 0;
        index = Math.Clamp(index, 0, Count - 1);
        if (!IsGrid) return Math.Clamp(index + delta, 0, Count - 1);
        if (IsWaterfall)
        {
            if (_waterfallRows.Length == 0) return index;
            var rowIdx = WaterfallRowForEntry(index);
            var targetRowIdx = Math.Clamp(rowIdx + delta, 0, _waterfallRows.Length - 1);
            var target = _waterfallRows[targetRowIdx];
            var centerX = Bounds(index).Center.X;
            for (var i = target.Start; i < target.Start + target.Count - 1; i++)
                if (Bounds(i).Right + Gap / 2 >= centerX) return i;
            return target.Start + target.Count - 1;
        }

        var sectionIndex = SectionForEntry(index);
        var section = _sections[sectionIndex];
        var column = (index - section.First) % Columns;
        var row = (index - section.First) / Columns + delta;
        while (row < 0 && sectionIndex > 0)
        {
            section = _sections[--sectionIndex];
            row += (section.Count + Columns - 1) / Columns;
        }
        while (row >= (section.Count + Columns - 1) / Columns && sectionIndex < _sections.Length - 1)
        {
            row -= (section.Count + Columns - 1) / Columns;
            section = _sections[++sectionIndex];
        }
        row = Math.Clamp(row, 0, Math.Max(0, (section.Count + Columns - 1) / Columns - 1));
        return Math.Clamp(section.First + row * Columns + column, section.First, Math.Max(section.First, section.First + section.Count - 1));
    }
}
