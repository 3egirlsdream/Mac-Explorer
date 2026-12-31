using System;
using System.Collections.Generic;
using AwAUI;

namespace MacExplorer.AwAUI.Controls;

/// <summary>
/// Section-based O(groups) layout calculator ported from legacy <c>Controls/FastFileListLayout.cs</c>.
/// Computes row/cell/header bounds mathematically with zero per-file layout object allocations
/// across List, Standard Grid, CompactCard, and justified Waterfall layouts.
/// </summary>
internal sealed class FastFileListLayout
{
    internal const float DefaultHeaderHeight = 34f;
    internal const float CardSidePadding = 8f;
    internal const float CardTopPadding = 4f;
    internal const float DefaultPhotoRatio = 1.35f;
    internal const float MinAspectRatio = 0.6f;
    internal const float MaxAspectRatio = 2.4f;

    internal readonly record struct Section(
        int First,
        int Count,
        int DisplayCount,
        float Top,
        float ContentTop,
        float Bottom,
        string? Name,
        int FirstGlobalRowIndex,
        int FirstSlotIndex,
        int FirstWaterfallRow = 0,
        int WaterfallRowCount = 0);

    internal readonly record struct WaterfallRow(int Start, int Count, float Y, float UnitWidth);

    private Section[] _sections = [];
    private WaterfallRow[] _waterfallRows = [];
    private float[] _ratioPrefix = [];

    public int Count { get; private set; }
    public int TotalSlotCount { get; private set; }
    public float Width { get; private set; }
    public float Height { get; private set; }
    public float TopInset { get; private set; }
    public float ListRowWidth { get; private set; }
    public bool IsGrid { get; private set; }
    public GridLayoutMode GridMode { get; private set; }
    public GridDensity Density { get; private set; }
    public int Columns { get; private set; } = 1;
    public float CellWidth { get; private set; } = 120f;
    public float ItemHeight { get; private set; } = FastFileListView.RowHeight;
    public float Gap { get; private set; }
    public float HorizontalPadding { get; private set; }
    public float HeaderHeight { get; private set; } = DefaultHeaderHeight;
    public float MaxItemHeight { get; private set; } = FastFileListView.RowHeight;

    public bool IsCardGrid => IsGrid && GridMode != GridLayoutMode.Standard;
    public bool IsWaterfall => IsGrid && GridMode == GridLayoutMode.Waterfall;
    public float RowStride => IsCardGrid ? ItemHeight + Gap : ItemHeight;
    public int SectionCount => _sections.Length;
    public bool HasSections => _sections.Length > 0;
    public bool HasGroups { get; private set; }

    internal Section GetSection(int sectionIndex) => _sections[sectionIndex];
    internal WaterfallRow GetWaterfallRow(int rowIndex) => _waterfallRows[rowIndex];
    internal ReadOnlySpan<float> RatioPrefix => _ratioPrefix;

    internal static float GetCardGap(GridDensity density) => density switch
    {
        GridDensity.Compact => 4f,
        GridDensity.Comfortable => 8f,
        _ => 0f
    };

    public void Build(
        int count,
        IReadOnlyList<SectionSpec>? groupSpecs,
        bool isGrid,
        GridLayoutMode gridMode,
        GridDensity density,
        float width,
        float topInset,
        float listRowWidth,
        float cellWidth,
        float itemHeight,
        float headerHeight = DefaultHeaderHeight,
        Func<int, float>? aspectRatioProvider = null)
    {
        Count = count;
        Width = MathF.Max(120f, width);
        TopInset = MathF.Max(0f, topInset);
        ListRowWidth = listRowWidth > 0f ? listRowWidth : Width;
        IsGrid = isGrid;
        GridMode = isGrid ? gridMode : GridLayoutMode.Standard;
        Density = density;
        HeaderHeight = headerHeight;
        HasGroups = groupSpecs is { Count: > 0 };

        if (count == 0)
        {
            _sections = [];
            _waterfallRows = [];
            TotalSlotCount = 0;
            Height = TopInset;
            MaxItemHeight = FastFileListView.RowHeight;
            Columns = 1;
            return;
        }

        if (isGrid && gridMode == GridLayoutMode.Waterfall)
        {
            BuildWaterfall(count, groupSpecs, density, itemHeight, headerHeight, aspectRatioProvider);
            return;
        }

        _waterfallRows = [];
        if (isGrid && gridMode == GridLayoutMode.CompactCard)
        {
            Gap = GetCardGap(density);
            HorizontalPadding = CardSidePadding;
            var innerW = MathF.Max(1f, Width - CardSidePadding * 2f);
            var edge = MathF.Min(innerW, MathF.Max(24f, cellWidth));
            Columns = Math.Max(1, (int)MathF.Floor((innerW + Gap) / (edge + Gap)));
            CellWidth = (innerW - Gap * (Columns - 1)) / Columns;
            ItemHeight = CellWidth;
            MaxItemHeight = MathF.Max(ItemHeight, headerHeight);

            var top = TopInset + (HasGroups ? 0f : CardTopPadding);
            BuildUniformSections(count, groupSpecs, ref top, headerHeight, isCompactCard: true);
            Height = top;
            return;
        }

        Gap = 0f;
        HorizontalPadding = 0f;
        if (isGrid)
        {
            CellWidth = MathF.Max(1f, cellWidth);
            ItemHeight = MathF.Max(1f, itemHeight);
            Columns = Math.Max(1, (int)MathF.Floor(MathF.Max(CellWidth, Width - 16f) / CellWidth));
        }
        else
        {
            CellWidth = ListRowWidth;
            ItemHeight = FastFileListView.RowHeight;
            Columns = 1;
        }
        MaxItemHeight = MathF.Max(ItemHeight, headerHeight);

        var y = TopInset;
        BuildUniformSections(count, groupSpecs, ref y, headerHeight, isCompactCard: false);
        Height = isGrid ? y : y + 8f;
    }

    internal readonly record struct SectionSpec(string? Name, int Count, int DisplayCount);

    private void BuildUniformSections(
        int totalCount,
        IReadOnlyList<SectionSpec>? specs,
        ref float top,
        float headerHeight,
        bool isCompactCard)
    {
        var sectionCount = specs is { Count: > 0 } ? specs.Count : 1;
        var sections = _sections.Length == sectionCount ? _sections : new Section[sectionCount];
        var first = 0;
        var firstSlot = 0;
        var globalRow = 0;
        var stride = RowStride;

        if (specs is { Count: > 0 })
        {
            for (var i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                var size = Math.Clamp(spec.Count, 0, Math.Max(0, totalCount - first));
                var hasHeader = spec.Name != null;
                var contentTop = top + (hasHeader ? headerHeight : 0f);
                var rowCount = size == 0 ? 0 : (size + Columns - 1) / Columns;
                var isLast = i == specs.Count - 1;
                var contentH = isCompactCard
                    ? (rowCount == 0 ? 0f : rowCount * ItemHeight + (rowCount - 1) * Gap)
                    : rowCount * stride;
                var bottom = contentTop + contentH + (isCompactCard && rowCount > 0 ? (isLast ? CardTopPadding : 8f) : 0f);
                sections[i] = new Section(first, size, spec.DisplayCount, top, contentTop, bottom, spec.Name, globalRow, firstSlot);
                first += size;
                firstSlot += size + (hasHeader ? 1 : 0);
                globalRow += size;
                top = bottom;
            }
        }
        else
        {
            var rowCount = totalCount == 0 ? 0 : (totalCount + Columns - 1) / Columns;
            var contentH = isCompactCard
                ? (rowCount == 0 ? 0f : rowCount * ItemHeight + (rowCount - 1) * Gap)
                : rowCount * stride;
            var bottom = top + contentH + (isCompactCard && rowCount > 0 ? CardTopPadding : 0f);
            sections[0] = new Section(0, totalCount, totalCount, top, top, bottom, null, 0, 0);
            firstSlot = totalCount;
            top = bottom;
        }

        _sections = sections;
        TotalSlotCount = firstSlot;
    }

    private void BuildWaterfall(
        int count,
        IReadOnlyList<SectionSpec>? specs,
        GridDensity density,
        float edge,
        float headerHeight,
        Func<int, float>? aspectRatioProvider)
    {
        Gap = GetCardGap(density);
        HorizontalPadding = CardSidePadding;
        var innerW = MathF.Max(1f, Width - CardSidePadding * 2f);
        edge = MathF.Min(innerW, MathF.Max(24f, edge));
        ItemHeight = edge;
        CellWidth = edge;
        MaxItemHeight = MathF.Max(edge, headerHeight);
        Columns = Math.Max(1, (int)MathF.Round((innerW + Gap) / (edge * DefaultPhotoRatio + Gap)));

        if (_ratioPrefix.Length != count + 1)
            _ratioPrefix = new float[count + 1];
        _ratioPrefix[0] = 0f;
        for (var i = 0; i < count; i++)
        {
            var raw = aspectRatioProvider?.Invoke(i) ?? DefaultPhotoRatio;
            var clamped = float.IsFinite(raw) && raw > 0f
                ? Math.Clamp(raw, MinAspectRatio, MaxAspectRatio)
                : DefaultPhotoRatio;
            _ratioPrefix[i + 1] = _ratioPrefix[i] + clamped;
        }

        var rowList = new List<WaterfallRow>(Math.Max(1, count / Math.Max(1, Columns)));
        var sectionCount = specs is { Count: > 0 } ? specs.Count : 1;
        var sections = _sections.Length == sectionCount ? _sections : new Section[sectionCount];
        var sectionFirst = 0;
        var firstSlot = 0;
        var globalRow = 0;
        var sectionTop = TopInset + (HasGroups ? 0f : CardTopPadding);

        if (specs is { Count: > 0 })
        {
            for (var si = 0; si < specs.Count; si++)
            {
                var spec = specs[si];
                var size = Math.Clamp(spec.Count, 0, Math.Max(0, count - sectionFirst));
                var isLast = si == specs.Count - 1;
                sections[si] = BuildWaterfallSection(spec.Name, size, spec.DisplayCount, isLast, innerW, edge, headerHeight, rowList, ref sectionFirst, ref firstSlot, ref sectionTop, ref globalRow);
            }
        }
        else
        {
            sections[0] = BuildWaterfallSection(null, count, count, isLast: true, innerW, edge, headerHeight, rowList, ref sectionFirst, ref firstSlot, ref sectionTop, ref globalRow);
        }

        _waterfallRows = rowList.ToArray();
        _sections = sections;
        TotalSlotCount = firstSlot;
        Height = sectionTop;
    }

    private Section BuildWaterfallSection(
        string? name,
        int size,
        int displayCount,
        bool isLast,
        float innerW,
        float edge,
        float headerHeight,
        List<WaterfallRow> rows,
        ref int sectionFirst,
        ref int firstSlot,
        ref float sectionTop,
        ref int globalRow)
    {
        var hasHeader = name != null;
        var contentTop = sectionTop + (hasHeader ? headerHeight : 0f);
        var firstRow = rows.Count;
        var end = sectionFirst + size;
        var y = contentTop;
        for (var i = sectionFirst; i < end;)
        {
            var rowItems = 1;
            var used = edge * (_ratioPrefix[i + 1] - _ratioPrefix[i]);
            while (i + rowItems < end && used < innerW)
            {
                var next = used + Gap + edge * (_ratioPrefix[i + rowItems + 1] - _ratioPrefix[i + rowItems]);
                if (next > innerW && next - innerW > innerW - used) break;
                used = next;
                rowItems++;
            }
            var sumRatio = MathF.Max(0.001f, _ratioPrefix[i + rowItems] - _ratioPrefix[i]);
            var fitted = (innerW - (rowItems - 1) * Gap) / sumRatio;
            var unitWidth = i + rowItems == end ? MathF.Min(edge, fitted) : fitted;
            rows.Add(new WaterfallRow(i, rowItems, y, unitWidth));
            y += ItemHeight + Gap;
            i += rowItems;
        }
        var rowCount = rows.Count - firstRow;
        var contentH = rowCount == 0 ? 0f : rowCount * ItemHeight + (rowCount - 1) * Gap;
        var bottom = contentTop + contentH + (rowCount > 0 ? (isLast ? CardTopPadding : 8f) : 0f);
        var section = new Section(sectionFirst, size, displayCount, sectionTop, contentTop, bottom, name, globalRow, firstSlot, firstRow, rowCount);
        sectionFirst += size;
        firstSlot += size + (hasHeader ? 1 : 0);
        globalRow += size;
        sectionTop = bottom;
        return section;
    }

    public int SlotIndexForEntry(int entryIndex)
    {
        if (entryIndex < 0 || entryIndex >= Count || _sections.Length == 0) return -1;
        var s = _sections[SectionForEntry(entryIndex)];
        return s.FirstSlotIndex + (s.Name != null ? 1 : 0) + (entryIndex - s.First);
    }

    public int SectionForSlot(int slotIndex)
    {
        if (_sections.Length == 1) return 0;
        var lo = 0;
        var hi = _sections.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo + 1) >> 1);
            if (_sections[mid].FirstSlotIndex <= slotIndex) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    public int FirstSlotAtOrAfterTop(float minTop)
    {
        if (TotalSlotCount == 0 || _sections.Length == 0) return 0;
        var si = SectionAt(minTop);
        if (si >= _sections.Length) return TotalSlotCount;
        var s = _sections[si];
        if (s.Name != null && s.Top >= minTop)
            return s.FirstSlotIndex;
        if (s.Count == 0)
            return s.FirstSlotIndex + (s.Name != null ? 1 : 0);
        var localRow = Math.Max(0, (int)MathF.Floor((minTop - s.ContentTop) / RowStride));
        if (IsWaterfall)
        {
            if (s.WaterfallRowCount == 0) return s.FirstSlotIndex + (s.Name != null ? 1 : 0);
            var wr = _waterfallRows[Math.Clamp(s.FirstWaterfallRow + localRow, s.FirstWaterfallRow, s.FirstWaterfallRow + s.WaterfallRowCount - 1)];
            return s.FirstSlotIndex + (s.Name != null ? 1 : 0) + (wr.Start - s.First);
        }
        var localIdx = Math.Min(s.Count, localRow * Columns);
        return s.FirstSlotIndex + (s.Name != null ? 1 : 0) + localIdx;
    }

    public int SectionAt(float y)
    {
        var lo = 0;
        var hi = _sections.Length;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_sections[mid].Bottom <= y) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public int SectionForEntry(int index)
    {
        var lo = 0;
        var hi = _sections.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            if (_sections[mid].First + _sections[mid].Count <= index) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public int WaterfallRowForEntry(int index)
    {
        var lo = 0;
        var hi = _waterfallRows.Length - 1;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo + 1) >> 1);
            if (_waterfallRows[mid].Start <= index) lo = mid;
            else hi = mid - 1;
        }
        return lo;
    }

    public Rect HeaderBounds(int sectionIndex)
    {
        var s = _sections[sectionIndex];
        return new Rect(0f, s.Top, Width, HeaderHeight);
    }

    public Rect ItemBounds(int index)
    {
        if (Count == 0 || index < 0 || index >= Count || _sections.Length == 0)
            return default;

        if (IsWaterfall)
        {
            var row = _waterfallRows[WaterfallRowForEntry(index)];
            var col = index - row.Start;
            var x = HorizontalPadding + (_ratioPrefix[index] - _ratioPrefix[row.Start]) * row.UnitWidth + col * Gap;
            var w = (_ratioPrefix[index + 1] - _ratioPrefix[index]) * row.UnitWidth;
            return new Rect(x, row.Y, w, ItemHeight);
        }

        var s = _sections[SectionForEntry(index)];
        var local = index - s.First;
        var r = local / Columns;
        var c = local % Columns;

        if (IsCardGrid)
        {
            return new Rect(
                HorizontalPadding + c * (CellWidth + Gap),
                s.ContentTop + r * (ItemHeight + Gap),
                CellWidth,
                ItemHeight);
        }

        return new Rect(
            IsGrid ? c * CellWidth : 0f,
            s.ContentTop + r * ItemHeight,
            IsGrid ? CellWidth : ListRowWidth,
            ItemHeight);
    }

    public int HitTestEntry(Point contentPt)
    {
        if (Count == 0 || _sections.Length == 0 || contentPt.Y < 0f || contentPt.X < 0f || contentPt.X > Width)
            return -1;
        var si = SectionAt(contentPt.Y);
        if (si >= _sections.Length) return -1;
        var s = _sections[si];
        if (s.Count == 0 || contentPt.Y < s.ContentTop) return -1;

        if (IsWaterfall)
        {
            var localRow = (int)MathF.Floor((contentPt.Y - s.ContentTop) / RowStride);
            if (localRow < 0 || localRow >= s.WaterfallRowCount) return -1;
            var row = _waterfallRows[s.FirstWaterfallRow + localRow];
            if (contentPt.Y > row.Y + ItemHeight) return -1;
            for (var i = row.Start; i < row.Start + row.Count; i++)
            {
                if (ItemBounds(i).Contains(contentPt))
                    return i;
            }
            return -1;
        }

        if (IsCardGrid)
        {
            var relX = contentPt.X - HorizontalPadding;
            var relY = contentPt.Y - s.ContentTop;
            if (relX < 0f || relY < 0f) return -1;
            var colStep = CellWidth + Gap;
            var rowStep = ItemHeight + Gap;
            var col = (int)MathF.Floor(relX / colStep);
            var row = (int)MathF.Floor(relY / rowStep);
            if (col < 0 || col >= Columns || row < 0) return -1;
            if (relX - col * colStep > CellWidth || relY - row * rowStep > ItemHeight) return -1;
            var idx = s.First + row * Columns + col;
            return idx < s.First + s.Count ? idx : -1;
        }

        if (IsGrid)
        {
            var col = (int)MathF.Floor(contentPt.X / CellWidth);
            if (col < 0 || col >= Columns) return -1;
            var row = (int)MathF.Floor((contentPt.Y - s.ContentTop) / ItemHeight);
            if (row < 0) return -1;
            var idx = s.First + row * Columns + col;
            return idx < s.First + s.Count ? idx : -1;
        }
        else
        {
            if (contentPt.X > ListRowWidth) return -1;
            var row = (int)MathF.Floor((contentPt.Y - s.ContentTop) / ItemHeight);
            if (row < 0) return -1;
            var idx = s.First + row;
            return idx < s.First + s.Count ? idx : -1;
        }
    }

    public int HitTestHeader(Point contentPt)
    {
        if (Count == 0 || _sections.Length == 0 || contentPt.Y < 0f || contentPt.X < 0f || contentPt.X > Width)
            return -1;
        var si = SectionAt(contentPt.Y);
        if (si >= _sections.Length) return -1;
        var s = _sections[si];
        if (s.Name != null && contentPt.Y >= s.Top && contentPt.Y < s.ContentTop)
            return si;
        return -1;
    }

    /// <summary>
    /// Returns the half-open entry index range overlapping [top, bottom].
    /// For multi-section layouts, spans from first visible section start to last visible section end.
    /// </summary>
    public (int First, int End) VisibleEntryRange(float top, float bottom)
    {
        if (Count == 0 || _sections.Length == 0 || bottom <= 0f)
            return (Count, Count);
        var firstSi = SectionAt(top);
        if (firstSi >= _sections.Length) return (Count, Count);
        var lastSi = Math.Min(_sections.Length - 1, SectionAt(MathF.Max(top, bottom - 0.001f)));

        var firstSec = _sections[firstSi];
        var lastSec = _sections[lastSi];

        if (IsWaterfall)
        {
            if (_waterfallRows.Length == 0) return (Count, Count);
            var startRow = firstSec.WaterfallRowCount == 0
                ? firstSec.FirstWaterfallRow
                : Math.Clamp(firstSec.FirstWaterfallRow + Math.Max(0, (int)MathF.Floor((top - firstSec.ContentTop) / RowStride)),
                    firstSec.FirstWaterfallRow, firstSec.FirstWaterfallRow + firstSec.WaterfallRowCount - 1);
            var endRow = lastSec.WaterfallRowCount == 0
                ? lastSec.FirstWaterfallRow
                : Math.Clamp(lastSec.FirstWaterfallRow + (int)MathF.Floor((bottom - lastSec.ContentTop) / RowStride) + 1,
                    lastSec.FirstWaterfallRow, lastSec.FirstWaterfallRow + lastSec.WaterfallRowCount);
            if (startRow >= _waterfallRows.Length || endRow <= startRow)
                return (firstSec.First, firstSec.First);
            var f = _waterfallRows[startRow].Start;
            var lastRow = _waterfallRows[endRow - 1];
            var e = Math.Min(Count, lastRow.Start + lastRow.Count);
            return (f, Math.Max(f, e));
        }

        var stride = RowStride;
        var firstLocalRow = Math.Max(0, (int)MathF.Floor((top - firstSec.ContentTop) / stride));
        var lastLocalRow = Math.Max(0, (int)MathF.Floor((bottom - lastSec.ContentTop) / stride)) + 1;

        var firstIdx = Math.Min(firstSec.First + firstSec.Count, firstSec.First + firstLocalRow * Columns);
        var endIdx = Math.Min(lastSec.First + lastSec.Count, lastSec.First + lastLocalRow * Columns);
        return (Math.Min(firstIdx, endIdx), Math.Max(firstIdx, endIdx));
    }
}
