using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia.Threading;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using SkiaSharp;

namespace MacExplorer.AwAUI.Views;

/// <summary>
/// Frosted 38px file list column header matching FileListView.axaml, FileListHeaderStyles.axaml,
/// and light-files.png 1:1. Shares exact column geometry with <see cref="FastFileListView"/>
/// via <see cref="ComputeColumnLayout"/>.
/// </summary>
public sealed class FileListHeaderView : global::AwAUI.UI.Component
{
    public const float HeaderHeight = 38f;
    // Keep the same gap below the floating header as FileListView.ApplyViewSettings.
    public const float ListTopInset = HeaderHeight + 6f;
    public const float OuterInset = 13f;
    public const float NameTextInset = 28f; // 13 + 28 + 2 = 43px aligns "名称" above file text
    public const float CellPadX = 6f;
    internal const float HeaderIconSize = 12f;
    internal const float FilterButtonWidth = 22f;
    internal const float FilterButtonHeight = 24f;

    // Fluent UI System Icons 16px regular (matching Assets/FileListHeaderIcons.cs)
    internal const string SortUpPath =
        "M7.14645 2.14645C7.34171 1.95118 7.65829 1.95118 7.85355 2.14645L10.8536 5.14645C11.0488 5.34171 11.0488 5.65829 10.8536 5.85355C10.6583 6.04882 10.3417 6.04882 10.1464 5.85355L8 3.70711V13.5C8 13.7761 7.77614 14 7.5 14C7.22386 14 7 13.7761 7 13.5V3.70711L4.85355 5.85355C4.65829 6.04882 4.34171 6.04882 4.14645 5.85355C3.95118 5.65829 3.95118 5.34171 4.14645 5.14645L7.14645 2.14645Z";
    internal const string SortDownPath =
        "M7.14645 13.8536C7.34171 14.0488 7.65829 14.0488 7.85355 13.8536L10.8536 10.8536C11.0488 10.6583 11.0488 10.3417 10.8536 10.1464C10.6583 9.95118 10.3417 9.95118 10.1464 10.1464L8 12.2929V2.5C8 2.22386 7.77614 2 7.5 2C7.22386 2 7 2.22386 7 2.5V12.2929L4.85355 10.1464C4.65829 9.95118 4.34171 9.95118 4.14645 10.1464C3.95118 10.3417 3.95118 10.6583 4.14645 10.8536L7.14645 13.8536Z";
    internal const string SortBothPath =
        "M4.85355 2.14645C4.65829 1.95118 4.34171 1.95118 4.14645 2.14645L1.14645 5.14645C0.951184 5.34171 0.951184 5.65829 1.14645 5.85355C1.34171 6.04882 1.65829 6.04882 1.85355 5.85355L4 3.70711V13.5C4 13.7761 4.22386 14 4.5 14C4.77614 14 5 13.7761 5 13.5V3.70711L7.14645 5.85355C7.34171 6.04882 7.65829 6.04882 7.85355 5.85355C8.04882 5.65829 8.04882 5.34171 7.85355 5.14645L4.85355 2.14645ZM11.1525 13.8595C11.3463 14.0468 11.6537 14.0468 11.8475 13.8595L14.8475 10.9594C15.0461 10.7675 15.0514 10.4509 14.8595 10.2524C14.6676 10.0538 14.351 10.0485 14.1525 10.2404L12 12.3212L12 2.5001C12 2.22395 11.7761 2.0001 11.5 2.0001C11.2239 2.0001 11 2.22395 11 2.5001L11 12.3212L8.84752 10.2404C8.64898 10.0485 8.33244 10.0538 8.14051 10.2524C7.94858 10.4509 7.95394 10.7675 8.15248 10.9594L11.1525 13.8595Z";
    internal const string FilterPath =
        "M2 3.5C2 3.22386 2.22386 3 2.5 3H13.5C13.7761 3 14 3.22386 14 3.5C14 3.77614 13.7761 4 13.5 4H2.5C2.22386 4 2 3.77614 2 3.5ZM4 7.5C4 7.22386 4.22386 7 4.5 7H11.5C11.7761 7 12 7.22386 12 7.5C12 7.77614 11.7761 8 11.5 8H4.5C4.22386 8 4 7.77614 4 7.5ZM6 11.5C6 11.2239 6.22386 11 6.5 11H9.5C9.77614 11 10 11.2239 10 11.5C10 11.7761 9.77614 12 9.5 12H6.5C6.22386 12 6 11.7761 6 11.5Z";
    internal const string ChevronDownPath =
        "M3.14645 5.64645C3.34171 5.45118 3.65829 5.45118 3.85355 5.64645L8 9.79289L12.1464 5.64645C12.3417 5.45118 12.6583 5.45118 12.8536 5.64645C13.0488 5.84171 13.0488 6.15829 12.8536 6.35355L8.35355 10.8536C8.15829 11.0488 7.84171 11.0488 7.64645 10.8536L3.14645 6.35355C2.95118 6.15829 2.95118 5.84171 3.14645 5.64645Z";

    private const string StyleSheetName = "macexplorer.file-list-header";
    private static bool _stylesRegistered;

    public static readonly IReadOnlyDictionary<string, double> DefaultColumnWidths =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = 420,
            ["Modified"] = 170,
            ["Size"] = 110,
            ["Type"] = 230,
            ["Created"] = 170,
            ["Extension"] = 90
        };

    public static readonly IReadOnlyDictionary<string, double> MinColumnWidths =
        new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["Name"] = 80,
            ["Modified"] = 60,
            ["Size"] = 50,
            ["Type"] = 50,
            ["Created"] = 60,
            ["Extension"] = 50
        };

    public readonly record struct ColumnLayoutItem(string Key, float X, float Width);

    private readonly record struct ColumnDef(string Key, string Label, SortField Sort, bool HasFilter, bool HiddenByDefault);

    private static readonly ColumnDef[] AllColumns =
    [
        new("Name", "名称", SortField.Name, HasFilter: true, HiddenByDefault: false),
        new("Modified", "修改日期", SortField.Modified, HasFilter: true, HiddenByDefault: false),
        new("Size", "大小", SortField.Size, HasFilter: true, HiddenByDefault: false),
        new("Type", "种类", SortField.Type, HasFilter: true, HiddenByDefault: false),
        new("Created", "创建时间", SortField.Created, HasFilter: false, HiddenByDefault: true),
        new("Extension", "扩展名", SortField.Extension, HasFilter: false, HiddenByDefault: true)
    ];

    public static readonly string[] OrderedColumnKeys =
        ["Name", "Modified", "Size", "Type", "Created", "Extension"];

    private const double MaxColumnWidth = 8192;
    internal const float ReorderDragThresholdPx = 6f;

    public static readonly HashSet<string> DefaultHiddenColumns =
        new(StringComparer.OrdinalIgnoreCase) { "Created", "Extension" };

    public FileListViewModel? FileList { get; set; }
    public IReadOnlyList<FileSystemEntry> Entries { get; set; } = [];
    public SortField SortField { get; set; } = SortField.Name;
    public bool SortAscending { get; set; } = true;
    public Dictionary<string, double> ColumnWidths { get; set; } = CreateDefaultWidthMap();
    public HashSet<string> HiddenColumns { get; set; } = new(DefaultHiddenColumns, StringComparer.OrdinalIgnoreCase);
    public IReadOnlyList<string>? ColumnOrder { get; set; }
    public Dictionary<string, HashSet<string>> ActiveFilters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool FloatingOverlay { get; set; }

    public Action<SortField, bool>? OnSortChanged { get; set; }
    public Action<string, double>? OnColumnWidthChanged { get; set; }
    public Action<IReadOnlyDictionary<string, double>>? OnColumnWidthsChanged { get; set; }
    public Action<string>? OnColumnWidthCommitted { get; set; }
    public Action<string>? OnAutoFitColumn { get; set; }
    public Action<string, int>? OnColumnMoveRequested { get; set; }
    public Action<string[]>? OnColumnOrderChanged { get; set; }
    public Action<string, HashSet<string>>? OnFilterChanged { get; set; }
    public Action<global::AwAUI.Point>? OnHeaderContextMenu { get; set; }
    public Action<FileListHeaderView?>? OnBind { get; set; }
    public Action? OnBeforeOpenPopup { get; set; }
    public Func<global::AwAUI.Point, bool>? OnExternalTriggerClick { get; set; }

    public bool HasOpenPopup => _openFilterKey != null;

    // Resize drag state
    private string? _resizingKey;
    private long? _resizePointerId;
    private float _resizeStartX;
    private double _resizeStartWidth;
    private float _measuredWidth;

    // Column reorder drag state
    private string? _dragPendingKey;
    private string? _draggingKey;
    private long? _dragPointerId;
    private float _dragStartX;
    private float _dragCurrentLocalX;
    private int _dragTargetInsertIndex = -1;
    private float _dragIndicatorX = -1f;
    private bool _suppressNextSortClick;
    private readonly Ref<Element> _barRef = new();

    // Filter popup state
    private string? _openFilterKey;
    private global::AwAUI.Rect? _filterAnchorRect;
    private readonly Dictionary<string, Ref<Element>> _filterBtnRefs = new(StringComparer.OrdinalIgnoreCase);

    // VM reactive tracking & rendered snapshot
    private FileListViewModel? _subscribedFileList;
    private FileListFilterState? _renderedVmFilters;
    private SortField _renderedVmSortField;
    private bool _renderedVmSortAscending;
    private int _renderedVmEntryCount = -1;
    private string? _renderedVmFirstEntryPath;
    private string? _renderedVmLastEntryPath;

    protected override void OnMount()
    {
        base.OnMount();
        SyncFileListSubscription(FileList);
        OnBind?.Invoke(this);
        Dispatcher.UIThread.Post(RefreshMeasuredWidth, DispatcherPriority.Loaded);
    }

    protected override void OnUnmount()
    {
        SyncFileListSubscription(null);
        CancelActiveReorder();
        OnBind?.Invoke(null);
        base.OnUnmount();
    }

    public bool CancelActiveReorder()
    {
        var wasDragging = _draggingKey != null;
        var pointerId = _dragPointerId;
        if (wasDragging && pointerId.HasValue)
            _barRef.Current?.ReleasePointerCapture(pointerId.Value);
        _dragPendingKey = null;
        _draggingKey = null;
        _dragPointerId = null;
        _dragTargetInsertIndex = -1;
        _dragIndicatorX = -1f;
        if (wasDragging && IsMounted) Invalidate();
        return wasDragging;
    }

    public void DismissPopup()
    {
        if (_openFilterKey == null) return;
        _openFilterKey = null;
        _filterAnchorRect = null;
        if (IsMounted) Invalidate();
    }

    public bool TryHandleTriggerClick(global::AwAUI.Point windowPos)
    {
        foreach (var kv in _filterBtnRefs)
        {
            if (GlobalControls.IsPointInElement(kv.Value.Current, windowPos))
            {
                if (string.Equals(_openFilterKey, kv.Key, StringComparison.OrdinalIgnoreCase))
                {
                    _openFilterKey = null;
                    _filterAnchorRect = null;
                }
                else
                {
                    OnBeforeOpenPopup?.Invoke();
                    _openFilterKey = kv.Key;
                    var rect = kv.Value.Current?.GetBoundingClientRect();
                    _filterAnchorRect = rect is { Width: > 0, Height: > 0 } ? rect : null;
                }
                Invalidate();
                return true;
            }
        }
        return false;
    }

    private void RefreshMeasuredWidth()
    {
        if (!IsMounted) return;
        foreach (var el in GetRootElements())
        {
            var w = el.GetBoundingClientRect().Width;
            if (w > 100f && Math.Abs(w - _measuredWidth) > 1f)
            {
                _measuredWidth = w;
                Invalidate();
            }
            break;
        }
    }

    static FileListHeaderView()
    {
        EnsureStyles();
    }

    public FileListHeaderView()
    {
    }

    public FileListHeaderView(FileListViewModel fileList)
    {
        FileList = fileList;
        SortField = fileList.SortField;
        SortAscending = fileList.SortAscending;
        Entries = fileList.Entries;
    }

    protected override bool CanAdoptProps(global::AwAUI.UI.Component other) => other is FileListHeaderView;

    protected override bool PropsEqual(global::AwAUI.UI.Component other)
    {
        if (other is not FileListHeaderView next) return false;
        if (!ReferenceEquals(FileList, next.FileList)) return false;

        if (next.FileList is { } vm)
        {
            if (!FilterStateEquals(_renderedVmFilters, vm.ColumnFilters)) return false;
            if (_renderedVmSortField != vm.SortField || _renderedVmSortAscending != vm.SortAscending) return false;
            var vmEntries = vm.Entries;
            if (_renderedVmEntryCount != vmEntries.Count) return false;
            if (vmEntries.Count > 0)
            {
                if (!string.Equals(_renderedVmFirstEntryPath, vmEntries[0].FullPath, StringComparison.Ordinal)
                    || !string.Equals(_renderedVmLastEntryPath, vmEntries[^1].FullPath, StringComparison.Ordinal))
                    return false;
            }
        }
        else
        {
            if (!EntriesEqual(Entries, next.Entries)) return false;
            if (SortField != next.SortField || SortAscending != next.SortAscending) return false;
            if (!FilterDictEquals(ActiveFilters, next.ActiveFilters)) return false;
        }

        return FloatingOverlay == next.FloatingOverlay
            && HiddenColumns.SetEquals(next.HiddenColumns)
            && OrderEquals(ColumnOrder, next.ColumnOrder)
            && DictEquals(ColumnWidths, next.ColumnWidths);
    }

    protected override void AdoptProps(global::AwAUI.UI.Component other)
    {
        if (other is not FileListHeaderView next) return;
        FileList = next.FileList;
        Entries = next.Entries;
        SortField = next.SortField;
        SortAscending = next.SortAscending;
        ColumnWidths = next.ColumnWidths;
        HiddenColumns = next.HiddenColumns;
        ColumnOrder = next.ColumnOrder;
        ActiveFilters = next.ActiveFilters;
        FloatingOverlay = next.FloatingOverlay;
        OnSortChanged = next.OnSortChanged;
        OnColumnWidthChanged = next.OnColumnWidthChanged;
        OnColumnWidthsChanged = next.OnColumnWidthsChanged;
        OnColumnWidthCommitted = next.OnColumnWidthCommitted;
        OnAutoFitColumn = next.OnAutoFitColumn;
        OnColumnMoveRequested = next.OnColumnMoveRequested;
        OnColumnOrderChanged = next.OnColumnOrderChanged;
        OnFilterChanged = next.OnFilterChanged;
        OnHeaderContextMenu = next.OnHeaderContextMenu;
        OnBind = next.OnBind;
        OnBeforeOpenPopup = next.OnBeforeOpenPopup;
        OnExternalTriggerClick = next.OnExternalTriggerClick;
        if (IsMounted)
        {
            SyncFileListSubscription(FileList);
            Invalidate();
        }
    }

    private void SyncFileListSubscription(FileListViewModel? target)
    {
        if (ReferenceEquals(_subscribedFileList, target)) return;
        if (_subscribedFileList != null)
            _subscribedFileList.PropertyChanged -= OnFileListPropertyChanged;
        _subscribedFileList = target;
        if (_subscribedFileList != null)
            _subscribedFileList.PropertyChanged += OnFileListPropertyChanged;
    }

    private void OnFileListPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!IsMounted) return;
        var prop = e.PropertyName;
        if (string.IsNullOrEmpty(prop)
            || prop == nameof(FileListViewModel.ColumnFilters)
            || prop == nameof(FileListViewModel.HasFileListFilters)
            || prop == nameof(FileListViewModel.FileNameFilter)
            || prop == nameof(FileListViewModel.SortField)
            || prop == nameof(FileListViewModel.SortAscending)
            || prop == nameof(FileListViewModel.Entries)
            || (_openFilterKey != null && prop == nameof(FileListViewModel.StatusSummaryText)))
        {
            Invalidate();
        }
    }

    private void CaptureVmSnapshot(FileListViewModel? vm)
    {
        if (vm == null)
        {
            _renderedVmFilters = null;
            _renderedVmSortField = SortField;
            _renderedVmSortAscending = SortAscending;
            _renderedVmEntryCount = -1;
            _renderedVmFirstEntryPath = null;
            _renderedVmLastEntryPath = null;
            return;
        }

        _renderedVmFilters = vm.ColumnFilters;
        _renderedVmSortField = vm.SortField;
        _renderedVmSortAscending = vm.SortAscending;
        var vmEntries = vm.Entries;
        _renderedVmEntryCount = vmEntries.Count;
        _renderedVmFirstEntryPath = vmEntries.Count > 0 ? vmEntries[0].FullPath : null;
        _renderedVmLastEntryPath = vmEntries.Count > 0 ? vmEntries[^1].FullPath : null;
    }

    private static bool FilterStateEquals(FileListFilterState? a, FileListFilterState? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null || b is null) return false;
        if (!string.Equals(a.FileName, b.FileName, StringComparison.Ordinal)) return false;
        if (a.Columns.Count != b.Columns.Count) return false;
        foreach (var kv in a.Columns)
        {
            if (!b.Columns.TryGetValue(kv.Key, out var otherSet) || !kv.Value.SetEquals(otherSet))
                return false;
        }
        return true;
    }

    private void InvalidateIfMounted()
    {
        if (IsMounted) Invalidate();
    }

    internal Node BuildForTest() => Build();
    internal bool PropsEqualForTest(FileListHeaderView next) => PropsEqual(next);
    internal void AdoptPropsForTest(FileListHeaderView next) => AdoptProps(next);
    internal string? OpenFilterKeyForTest => _openFilterKey;
    internal void OpenFilterPopupForTest(string columnKey)
    {
        _openFilterKey = NormalizeColumnKey(columnKey) ?? columnKey;
        _filterAnchorRect = null;
        InvalidateIfMounted();
    }

    private static bool OrderEquals(IReadOnlyList<string>? a, IReadOnlyList<string>? b)
    {
        if (ReferenceEquals(a, b)) return true;
        var normA = NormalizeColumnOrder(a);
        var normB = NormalizeColumnOrder(b);
        if (normA.Length != normB.Length) return false;
        for (var i = 0; i < normA.Length; i++)
            if (!string.Equals(normA[i], normB[i], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static bool EntriesEqual(IReadOnlyList<FileSystemEntry> a, IReadOnlyList<FileSystemEntry> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        if (a.Count == 0) return true;
        return string.Equals(a[0].FullPath, b[0].FullPath, StringComparison.Ordinal)
            && string.Equals(a[^1].FullPath, b[^1].FullPath, StringComparison.Ordinal);
    }

    private static bool DictEquals(Dictionary<string, double> a, Dictionary<string, double> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out var v) || Math.Abs(kv.Value - v) > 0.25) return false;
        return true;
    }

    private static bool FilterDictEquals(Dictionary<string, HashSet<string>> a, Dictionary<string, HashSet<string>> b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Count != b.Count) return false;
        foreach (var kv in a)
            if (!b.TryGetValue(kv.Key, out var v) || !kv.Value.SetEquals(v)) return false;
        return true;
    }

    public static Dictionary<string, double> CreateDefaultWidthMap()
        => new(DefaultColumnWidths, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes both Avalonia column keys ("Modified", "Size", "Type", "Created", "Extension")
    /// and legacy AwAUI short aliases ("date", "size", "kind", "created", "extension").
    /// </summary>
    public static bool IsColumnHidden(string key, IReadOnlySet<string>? hiddenColumns)
    {
        if (string.Equals(key, "Name", StringComparison.OrdinalIgnoreCase)) return false;
        if (hiddenColumns == null) return DefaultHiddenColumns.Contains(key);
        if (hiddenColumns.Contains(key)) return true;
        return key.ToLowerInvariant() switch
        {
            "modified" => hiddenColumns.Contains("date"),
            "size" => hiddenColumns.Contains("size"),
            "type" => hiddenColumns.Contains("kind"),
            "created" => hiddenColumns.Contains("created"),
            "extension" => hiddenColumns.Contains("extension"),
            _ => false
        };
    }

    private static string? NormalizeColumnKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "date", StringComparison.OrdinalIgnoreCase)) return "Modified";
        if (string.Equals(trimmed, "kind", StringComparison.OrdinalIgnoreCase)) return "Type";
        for (var i = 0; i < OrderedColumnKeys.Length; i++)
        {
            if (string.Equals(OrderedColumnKeys[i], trimmed, StringComparison.OrdinalIgnoreCase))
                return OrderedColumnKeys[i];
        }
        return null;
    }

    public static string[] NormalizeColumnOrder(IReadOnlyList<string>? columnOrder)
    {
        if (columnOrder == null || columnOrder.Count == 0)
            return (string[])OrderedColumnKeys.Clone();

        var result = new List<string>(OrderedColumnKeys.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < columnOrder.Count; i++)
        {
            var canonical = NormalizeColumnKey(columnOrder[i]);
            if (canonical != null && seen.Add(canonical))
                result.Add(canonical);
        }
        for (var i = 0; i < OrderedColumnKeys.Length; i++)
        {
            if (seen.Add(OrderedColumnKeys[i]))
                result.Add(OrderedColumnKeys[i]);
        }
        return result.ToArray();
    }

    public static ColumnLayoutItem FindNameColumn(
        IReadOnlyList<ColumnLayoutItem> columns,
        float fallbackX,
        float fallbackWidth)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            if (string.Equals(columns[i].Key, "Name", StringComparison.OrdinalIgnoreCase))
                return columns[i];
        }
        return new ColumnLayoutItem("Name", fallbackX, fallbackWidth);
    }

    internal static string[] FromServiceOrder(IReadOnlyList<FileListColumn>? order)
    {
        if (order == null || order.Count == 0)
            return (string[])OrderedColumnKeys.Clone();
        var names = new string[order.Count];
        for (var i = 0; i < order.Count; i++)
            names[i] = order[i].ToString();
        return NormalizeColumnOrder(names);
    }

    internal static FileListColumn[] ToServiceOrder(IReadOnlyList<string>? order)
    {
        var normalized = NormalizeColumnOrder(order);
        var result = new FileListColumn[normalized.Length];
        for (var i = 0; i < normalized.Length; i++)
        {
            result[i] = Enum.TryParse<FileListColumn>(normalized[i], ignoreCase: true, out var col)
                ? col
                : FileListColumn.Name;
        }
        return result;
    }

    internal static int ComputeInsertIndex(
        IReadOnlyList<ColumnLayoutItem> layout,
        IReadOnlyList<string> normalizedOrder,
        float pointerLocalX)
        => ComputeDropIndicator(layout, normalizedOrder, pointerLocalX).InsertIndex;

    private static (int InsertIndex, float IndicatorX) ComputeDropIndicator(
        IReadOnlyList<ColumnLayoutItem> layout,
        IReadOnlyList<string> normalizedOrder,
        float pointerLocalX)
    {
        var endX = OuterInset;
        for (var i = 0; i < layout.Count; i++)
        {
            var col = layout[i];
            if (col.Width <= 0f) continue;
            if (pointerLocalX < col.X + col.Width * 0.5f)
            {
                var insertIdx = normalizedOrder.Count;
                for (var j = 0; j < normalizedOrder.Count; j++)
                {
                    if (string.Equals(normalizedOrder[j], col.Key, StringComparison.OrdinalIgnoreCase))
                    {
                        insertIdx = j;
                        break;
                    }
                }
                return (insertIdx, col.X);
            }
            endX = col.X + col.Width;
        }
        return (normalizedOrder.Count, endX);
    }

    private static string[]? ComputeMovedOrder(
        IReadOnlyList<string> normalizedOrder,
        string sourceKey,
        int insertIndex)
    {
        var canonical = NormalizeColumnKey(sourceKey);
        if (canonical == null) return null;
        var list = new List<string>(normalizedOrder);
        var oldIndex = list.FindIndex(k => string.Equals(k, canonical, StringComparison.OrdinalIgnoreCase));
        if (oldIndex < 0) return null;
        var targetIndex = Math.Clamp(insertIndex, 0, list.Count);
        if (targetIndex > oldIndex) targetIndex--;
        if (targetIndex == oldIndex) return null;
        var item = list[oldIndex];
        list.RemoveAt(oldIndex);
        list.Insert(targetIndex, item);
        return list.ToArray();
    }

    internal bool ApplyMove(string sourceKey, int insertIndex)
    {
        var canonical = NormalizeColumnKey(sourceKey);
        if (canonical == null) return false;
        var normalized = NormalizeColumnOrder(ColumnOrder);
        var moved = ComputeMovedOrder(normalized, canonical, insertIndex);
        if (moved == null) return false;

        if (OnColumnMoveRequested != null)
        {
            OnColumnMoveRequested(canonical, insertIndex);
        }
        else
        {
            ColumnOrder = moved;
            OnColumnOrderChanged?.Invoke(moved);
        }
        if (IsMounted) Invalidate();
        return true;
    }

    /// <summary>
    /// Computes exact pixel X coordinates and widths for every visible column so
    /// <see cref="FileListHeaderView"/> and <see cref="FastFileListView"/> align 1:1.
    /// </summary>
    public static ColumnLayoutItem[] ComputeColumnLayout(
        float totalWidth,
        IReadOnlyDictionary<string, double>? columnWidths,
        IReadOnlySet<string>? hiddenColumns)
        => ComputeColumnLayout(totalWidth, columnWidths, hiddenColumns, columnOrder: null);

    /// <summary>
    /// Computes exact pixel X coordinates and widths for every visible column in normalized
    /// <paramref name="columnOrder"/> order so <see cref="FileListHeaderView"/> and
    /// <see cref="FastFileListView"/> align 1:1 even when <c>Name</c> is reordered.
    /// </summary>
    public static ColumnLayoutItem[] ComputeColumnLayout(
        float totalWidth,
        IReadOnlyDictionary<string, double>? columnWidths,
        IReadOnlySet<string>? hiddenColumns,
        IReadOnlyList<string>? columnOrder)
    {
        var normalizedOrder = NormalizeColumnOrder(columnOrder);
        var usable = Math.Max(120f, totalWidth - OuterInset * 2f);
        var visibleMeta = new List<string>(5);
        double metaSum = 0;

        for (var i = 0; i < normalizedOrder.Length; i++)
        {
            var k = normalizedOrder[i];
            if (string.Equals(k, "Name", StringComparison.OrdinalIgnoreCase) || IsColumnHidden(k, hiddenColumns))
                continue;
            visibleMeta.Add(k);
            metaSum += GetWidth(k, columnWidths);
        }

        const float minNameW = 140f;
        var resolvedWidths = new Dictionary<string, float>(visibleMeta.Count + 1, StringComparer.OrdinalIgnoreCase);
        var scale = 1.0;
        if (usable - metaSum < minNameW && metaSum > 1)
            scale = Math.Clamp((usable - minNameW) / metaSum, 0.45, 1.0);

        float usedMeta = 0;
        for (var i = 0; i < visibleMeta.Count; i++)
        {
            var key = visibleMeta[i];
            var minW = (float)(MinColumnWidths.TryGetValue(key, out var m) ? m : 50);
            var w = Math.Max(minW, (float)Math.Round(GetWidth(key, columnWidths) * scale));
            resolvedWidths[key] = w;
            usedMeta += w;
        }

        resolvedWidths["Name"] = Math.Max(120f, usable - usedMeta);

        var items = new List<ColumnLayoutItem>(1 + visibleMeta.Count);
        var x = OuterInset;
        for (var i = 0; i < normalizedOrder.Length; i++)
        {
            var key = normalizedOrder[i];
            if (!resolvedWidths.TryGetValue(key, out var w)) continue;
            items.Add(new ColumnLayoutItem(key, x, w));
            x += w;
        }
        return items.ToArray();
    }

    private static double GetWidth(string key, IReadOnlyDictionary<string, double>? map)
    {
        if (map != null && map.TryGetValue(key, out var val) && val > 0)
            return val;
        return DefaultColumnWidths.TryGetValue(key, out var def) ? def : 120;
    }

    private static void EnsureStyles()
    {
        if (_stylesRegistered) return;
        _stylesRegistered = true;
        AppStyleSheets.RegisterOrUpdate("""
.fl-hdr-bar {
  height: 38px;
  min-height: 38px;
  display: flex;
  flex-direction: row;
  align-items: stretch;
  padding: 0 13px;
  background: var(--file-list-header-glass-bg);
  border: none;
  border-bottom: none;
  position: relative;
  z-index: 30;
  user-select: none;
}
.fl-hdr-bar.overlay {
  position: absolute;
  top: 0;
  left: 0;
  right: 0;
}
.fl-hdr-cell {
  position: relative;
  display: flex;
  flex-direction: row;
  align-items: center;
  min-width: 0;
  padding: 0 6px;
  overflow: hidden;
}
.fl-hdr-cell.name-cell {
  padding-left: 28px;
}
.fl-hdr-sort-btn {
  display: inline-flex;
  flex-direction: row;
  align-items: center;
  justify-content: flex-start;
  text-align: left;
  gap: 4px;
  height: 28px;
  padding: 0 2px;
  border-radius: 6px;
  background: transparent;
  border: none;
  font-size: 12px;
  font-weight: 500;
  color: var(--text-muted);
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  cursor: pointer;
  flex: 1;
  min-width: 0;
  transition: background-color 110ms ease, color 110ms ease;
}
.fl-hdr-sort-btn:hover {
  background: var(--interaction-hover);
  color: var(--text-primary);
}
.fl-hdr-sort-btn.active {
  color: var(--accent);
  font-weight: 600;
}
.fl-hdr-sort-btn.active:hover {
  color: var(--accent-hover);
}
.fl-hdr-filter-btn {
  width: 22px;
  height: 24px;
  flex-shrink: 0;
  display: inline-flex;
  align-items: center;
  justify-content: center;
  border-radius: 5px;
  background: transparent;
  cursor: pointer;
  opacity: 0.72;
  transition: background-color 110ms ease, opacity 110ms ease;
}
.fl-hdr-filter-btn:hover {
  background: var(--interaction-hover);
  opacity: 1;
}
.fl-hdr-filter-btn:focus {
  outline: 1.5px solid var(--accent);
  outline-offset: -1px;
  opacity: 1;
}
.fl-hdr-filter-btn.filter-open {
  background: var(--interaction-hover);
  opacity: 1;
}
.fl-hdr-filter-btn.has-filter {
  background: var(--interaction-selected);
  opacity: 1;
}
.fl-hdr-resize {
  position: absolute;
  top: 6px;
  bottom: 6px;
  right: 0;
  width: 8px;
  cursor: col-resize;
  z-index: 4;
  border-radius: 2px;
}
.fl-hdr-resize:hover {
  background: var(--accent-medium);
}
.fl-filter-popup {
  position: relative;
  z-index: 1;
  width: 100%;
  padding: 10px;
  border-radius: 12px;
  background: transparent;
  border: none;
  backdrop-filter: none;
  box-shadow: none;
  display: flex;
  flex-direction: column;
  gap: 8px;
  box-sizing: border-box;
}
.fl-filter-name-chip {
  display: flex;
  flex-direction: row;
  align-items: center;
  justify-content: space-between;
  gap: 6px;
  padding: 4px 8px;
  border-radius: 6px;
  background: var(--interaction-selected);
  font-size: 11px;
  color: var(--text-primary);
}
.fl-filter-opt {
  min-height: 28px;
  display: flex;
  flex-direction: row;
  align-items: center;
  gap: 8px;
  padding: 4px 8px;
  border-radius: 6px;
  cursor: pointer;
  font-size: 12px;
  color: var(--text-primary);
  transition: background-color 100ms ease;
}
.fl-filter-opt:hover {
  background: var(--interaction-hover);
}
.fl-filter-opt:focus {
  background: var(--interaction-hover);
  outline: 1.5px solid var(--accent);
  outline-offset: -1.5px;
}
""", StyleSheetName);
    }

    protected override Node Build()
    {
        var dark = ThemeStylesheet.IsDark;
        CaptureVmSnapshot(FileList);
        var activeSort = FileList?.SortField ?? SortField;
        var ascending = FileList?.SortAscending ?? SortAscending;

        var liveWidth = 0f;
        if (IsMounted)
        {
            foreach (var el in GetRootElements())
            {
                liveWidth = el.GetBoundingClientRect().Width;
                break;
            }
        }
        if (liveWidth > 100f)
            _measuredWidth = liveWidth;

        var layout = ComputeCurrentLayout(out _);

        var wrapper = new Div
        {
            Style = FloatingOverlay
                ? "position:absolute;top:0;left:0;right:0;height:38px;z-index:30;"
                : "position:relative;height:38px;min-height:38px;flex-shrink:0;z-index:30;"
        };

        var bar = new Div
        {
            Ref = _barRef,
            Class = "fl-hdr-bar",
            OnPointerEnter = _ => RefreshMeasuredWidth(),
            OnPointerDown = e =>
            {
                if (e.Button == global::AwAUI.Platform.PointerButtons.Right)
                {
                    e.StopPropagation();
                    OnHeaderContextMenu?.Invoke(e.Position);
                }
            },
            OnPointerMove = HandleBarPointerMove,
            OnPointerUp = HandleBarPointerUp,
            OnPointerCancel = HandleBarPointerCancel
        };

        for (var i = 0; i < layout.Length; i++)
        {
            var layoutItem = layout[i];
            if (!TryGetColumnDef(layoutItem.Key, out var col)) continue;

            var colKey = col.Key;
            var colSort = col.Sort;
            var isName = string.Equals(colKey, "Name", StringComparison.OrdinalIgnoreCase);
            var width = layoutItem.Width;
            var minW = MinColumnWidths.TryGetValue(colKey, out var mw) ? mw : 50;
            var isDragging = _draggingKey != null && string.Equals(_draggingKey, colKey, StringComparison.OrdinalIgnoreCase);
            var isActive = activeSort == colSort;
            var hasFilter = IsColumnFiltered(colKey, colSort, out var activeFilterCount, out var hasNameTextFilter);
            var isPopupOpen = _openFilterKey != null && string.Equals(_openFilterKey, colKey, StringComparison.OrdinalIgnoreCase);
            var opacityStyle = isDragging ? "opacity:0.5;" : "";

            var cell = new Div
            {
                Class = isName ? "fl-hdr-cell name-cell" : "fl-hdr-cell",
                Style = isName
                    ? $"width:{width:0.#}px;min-width:{minW:0.#}px;flex:0 0 {width:0.#}px;padding-left:{NameTextInset:0.#}px;padding-right:6px;{opacityStyle}"
                    : $"width:{width:0.#}px;min-width:{minW:0.#}px;flex:0 0 {width:0.#}px;padding:0 6px;{opacityStyle}",
                OnPointerDown = e => BeginPendingReorder(colKey, e)
            };

            // Clickable sort button
            Action triggerSort = () =>
            {
                var nextAsc = isActive ? !ascending : true;
                SortField = colSort;
                SortAscending = nextAsc;
                if (OnSortChanged != null)
                    OnSortChanged(colSort, nextAsc);
                else
                    FileList?.SetSort(colSort, nextAsc);
                InvalidateIfMounted();
            };
            var sortBtn = new Div
            {
                TabIndex = 0,
                Class = isActive ? "fl-hdr-sort-btn active" : "fl-hdr-sort-btn",
                OnClick = _ =>
                {
                    if (_suppressNextSortClick)
                    {
                        _suppressNextSortClick = false;
                        return;
                    }
                    triggerSort();
                },
                OnKeyDown = ke =>
                {
                    if (ke.HasPrimaryModifier) return;
                    if (IsActivationKey(ke))
                    {
                        ke.PreventDefault();
                        ke.StopPropagation();
                        triggerSort();
                    }
                }
            };
            var sortTip = $"按「{col.Label}」排序";
            sortBtn.Attributes["role"] = "button";
            sortBtn.Attributes["title"] = sortTip;
            sortBtn.Attributes["aria-label"] = sortTip;
            sortBtn.Children.Add(new Span(col.Label)
            {
                Style = "overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            var sortPath = isActive ? (ascending ? SortUpPath : SortDownPath) : SortBothPath;
            var sortColor = isActive
                ? (dark ? "#8AB4FF" : "#2463D4")
                : (dark ? "rgba(164,170,181,0.52)" : "rgba(89,96,107,0.45)");
            sortBtn.Children.Add(CreateHeaderIcon(sortPath, HeaderIconSize, sortColor));
            cell.Children.Add(sortBtn);

            // Right-aligned filter chevron button
            if (col.HasFilter)
            {
                var capturedKey = colKey;
                if (!_filterBtnRefs.TryGetValue(capturedKey, out var filterBtnRef))
                {
                    filterBtnRef = new Ref<Element>();
                    _filterBtnRefs[capturedKey] = filterBtnRef;
                }
                Action<Element?> toggleFilterPopup = anchorEl =>
                {
                    if (_openFilterKey != null && string.Equals(_openFilterKey, capturedKey, StringComparison.OrdinalIgnoreCase))
                    {
                        _openFilterKey = null;
                        _filterAnchorRect = null;
                    }
                    else
                    {
                        OnBeforeOpenPopup?.Invoke();
                        _openFilterKey = capturedKey;
                        var rect = (anchorEl ?? filterBtnRef.Current)?.GetBoundingClientRect();
                        _filterAnchorRect = rect is { Width: > 0, Height: > 0 } ? rect : null;
                    }
                    InvalidateIfMounted();
                };
                var filterBtnClass = hasFilter
                    ? (isPopupOpen ? "fl-hdr-filter-btn has-filter filter-open" : "fl-hdr-filter-btn has-filter")
                    : (isPopupOpen ? "fl-hdr-filter-btn filter-open" : "fl-hdr-filter-btn");
                var filterBtn = new Div
                {
                    Ref = filterBtnRef,
                    TabIndex = 0,
                    Class = filterBtnClass,
                    OnPointerDown = e =>
                    {
                        if (e.Button != global::AwAUI.Platform.PointerButtons.Right)
                            e.StopPropagation();
                    },
                    OnClick = e =>
                    {
                        e.StopPropagation();
                        toggleFilterPopup(e.CurrentTarget);
                    },
                    OnKeyDown = ke =>
                    {
                        if (ke.Key == "Escape" && _openFilterKey != null)
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            DismissPopup();
                            return;
                        }
                        if (ke.HasPrimaryModifier) return;
                        if (IsActivationKey(ke) || ke.Key == "ArrowDown")
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            toggleFilterPopup(filterBtnRef.Current);
                        }
                    }
                };
                var filterTip = hasFilter
                    ? $"筛选{col.Label} · 已选 {activeFilterCount} 项{(hasNameTextFilter ? "，含文件名条件" : "")}"
                    : $"筛选{col.Label}";
                filterBtn.Attributes["role"] = "button";
                filterBtn.Attributes["title"] = filterTip;
                filterBtn.Attributes["aria-label"] = filterTip;
                filterBtn.Attributes["aria-expanded"] = isPopupOpen ? "true" : "false";
                filterBtn.Attributes["aria-haspopup"] = "dialog";
                var chevColor = hasFilter
                    ? (dark ? "#8AB4FF" : "#2463D4")
                    : (dark ? "#B8BEC8" : "#4A505A");
                filterBtn.Children.Add(CreateHeaderIcon(hasFilter ? FilterPath : ChevronDownPath, HeaderIconSize, chevColor));
                cell.Children.Add(filterBtn);
            }

            // 8px right-edge resize handle (drag to resize with pointer capture, double-click auto-fits or resets default width)
            var resizeKey = colKey;
            var handle = new Div
            {
                Class = "fl-hdr-resize",
                OnPointerDown = e =>
                {
                    if (e.Button != global::AwAUI.Platform.PointerButtons.Left) return;
                    e.StopPropagation();
                    if (_draggingKey != null) CancelActiveReorder();
                    if (e.ClickCount >= 2)
                    {
                        if (OnAutoFitColumn != null)
                        {
                            OnAutoFitColumn(resizeKey);
                        }
                        else
                        {
                            var defW = DefaultColumnWidths.TryGetValue(resizeKey, out var d) ? d : 120;
                            ColumnWidths[resizeKey] = defW;
                            OnColumnWidthChanged?.Invoke(resizeKey, defW);
                            OnColumnWidthsChanged?.Invoke(ColumnWidths);
                            OnColumnWidthCommitted?.Invoke(resizeKey);
                        }
                        Invalidate();
                        return;
                    }
                    _resizingKey = resizeKey;
                    _resizePointerId = e.PointerId;
                    _resizeStartX = e.Position.X;
                    _resizeStartWidth = GetWidth(resizeKey, ColumnWidths);
                    e.CurrentTarget?.SetPointerCapture(e.PointerId);
                },
                OnPointerMove = e =>
                {
                    if (_resizingKey != resizeKey) return;
                    e.StopPropagation();
                    ApplyResizeMove(e.Position.X);
                },
                OnPointerUp = e =>
                {
                    if (_resizingKey != resizeKey) return;
                    e.StopPropagation();
                    EndResize(e, commit: true);
                },
                OnPointerCancel = e =>
                {
                    if (_resizingKey != resizeKey) return;
                    e.StopPropagation();
                    EndResize(e, commit: false);
                }
            };
            handle.Attributes["title"] = "拖动调整列宽，双击恢复默认";
            cell.Children.Add(handle);

            bar.Children.Add(cell);
        }

        if (_draggingKey != null && _dragTargetInsertIndex >= 0 && _dragIndicatorX >= 0f)
        {
            var indicatorLeft = Math.Max(0f, _dragIndicatorX - 1f);
            bar.Children.Add(new Div
            {
                Style = $"position:absolute;top:2px;bottom:2px;left:{indicatorLeft:0.#}px;width:2px;border-radius:1px;background:var(--accent);pointer-events:none;z-index:20;"
            });
        }

        wrapper.Children.Add(bar);

        // Floating column filter popup
        if (_openFilterKey != null)
        {
            wrapper.Children.Add(BuildFilterBackdrop());
            wrapper.Children.Add(BuildFilterPopup(_openFilterKey, dark));
        }

        return wrapper;
    }

    private float GetEffectiveWidth()
    {
        var vpW = Root?.ViewportSize.Width ?? 0f;
        return _measuredWidth > 100f
            ? _measuredWidth
            : (vpW > 200f ? Math.Max(320f, vpW - 260f) : 1020f);
    }

    private ColumnLayoutItem[] ComputeCurrentLayout(out string[] normalizedOrder)
    {
        normalizedOrder = NormalizeColumnOrder(ColumnOrder);
        return ComputeColumnLayout(GetEffectiveWidth(), ColumnWidths, HiddenColumns, normalizedOrder);
    }

    private static bool TryGetColumnDef(string key, out ColumnDef def)
    {
        for (var i = 0; i < AllColumns.Length; i++)
        {
            if (string.Equals(AllColumns[i].Key, key, StringComparison.OrdinalIgnoreCase))
            {
                def = AllColumns[i];
                return true;
            }
        }
        def = default;
        return false;
    }

    private float ToBarLocalX(float pointerX)
    {
        var rect = _barRef.Current?.GetBoundingClientRect();
        return rect is { Width: > 0 } r ? pointerX - r.X : pointerX;
    }

    internal string? GetColumnAtPoint(global::AwAUI.Point position)
    {
        var x = ToBarLocalX(position.X);
        foreach (var column in ComputeCurrentLayout(out _))
            if (x >= column.X && x < column.X + column.Width) return column.Key;
        return null;
    }

    private void BeginPendingReorder(string columnKey, PointerEvent e)
    {
        _suppressNextSortClick = false;
        if (e.Button != global::AwAUI.Platform.PointerButtons.Left || _resizingKey != null)
            return;
        _dragPendingKey = columnKey;
        _draggingKey = null;
        _dragPointerId = e.PointerId;
        _dragStartX = e.Position.X;
        _dragCurrentLocalX = ToBarLocalX(e.Position.X);
        _dragTargetInsertIndex = -1;
        _dragIndicatorX = -1f;
    }

    private void UpdateDropIndicator(
        float pointerX,
        IReadOnlyList<ColumnLayoutItem> layout,
        IReadOnlyList<string> normalizedOrder)
    {
        _dragCurrentLocalX = ToBarLocalX(pointerX);
        var (insertIndex, indicatorX) = ComputeDropIndicator(layout, normalizedOrder, _dragCurrentLocalX);
        _dragTargetInsertIndex = insertIndex;
        _dragIndicatorX = indicatorX;
    }

    private void HandleBarPointerMove(PointerEvent e)
    {
        if (_resizingKey != null)
        {
            ApplyResizeMove(e.Position.X);
            return;
        }
        if (_dragPendingKey == null) return;
        if (_dragPointerId.HasValue && e.PointerId != _dragPointerId.Value) return;

        if (_draggingKey == null)
        {
            if (MathF.Abs(e.Position.X - _dragStartX) < ReorderDragThresholdPx)
                return;
            _draggingKey = _dragPendingKey;
            (_barRef.Current ?? e.CurrentTarget)?.SetPointerCapture(e.PointerId);
        }

        var layout = ComputeCurrentLayout(out var normalizedOrder);
        var prevIdx = _dragTargetInsertIndex;
        var prevX = _dragIndicatorX;
        UpdateDropIndicator(e.Position.X, layout, normalizedOrder);
        e.StopPropagation();
        if (prevIdx != _dragTargetInsertIndex || MathF.Abs(prevX - _dragIndicatorX) > 0.25f)
            Invalidate();
    }

    private void HandleBarPointerUp(PointerEvent e)
    {
        if (_resizingKey != null)
        {
            EndResize(e, commit: true);
            return;
        }
        if (_draggingKey != null)
        {
            var dragged = _draggingKey;
            var layout = ComputeCurrentLayout(out var normalizedOrder);
            var insertIndex = ComputeInsertIndex(layout, normalizedOrder, ToBarLocalX(e.Position.X));
            var pointerId = _dragPointerId;
            if (pointerId.HasValue)
                (_barRef.Current ?? e.CurrentTarget)?.ReleasePointerCapture(pointerId.Value);

            _dragPendingKey = null;
            _draggingKey = null;
            _dragPointerId = null;
            _dragTargetInsertIndex = -1;
            _dragIndicatorX = -1f;
            _suppressNextSortClick = true;

            var moved = ComputeMovedOrder(normalizedOrder, dragged, insertIndex);
            if (moved != null)
            {
                if (OnColumnMoveRequested != null)
                    OnColumnMoveRequested(dragged, insertIndex);
                else
                {
                    ColumnOrder = moved;
                    OnColumnOrderChanged?.Invoke(moved);
                }
            }

            e.StopPropagation();
            Invalidate();
            return;
        }
        if (_dragPendingKey != null)
        {
            _dragPendingKey = null;
            _dragPointerId = null;
        }
    }

    private void HandleBarPointerCancel(PointerEvent e)
    {
        if (_resizingKey != null)
        {
            EndResize(e, commit: false);
            return;
        }
        if (_draggingKey != null || _dragPendingKey != null)
            CancelActiveReorder();
    }

    private void ApplyResizeMove(float pointerX)
    {
        if (_resizingKey == null) return;
        var delta = pointerX - _resizeStartX;
        var minW = MinColumnWidths.TryGetValue(_resizingKey, out var m) ? m : 50;
        var nextW = Math.Clamp(Math.Round(_resizeStartWidth + delta), minW, MaxColumnWidth);
        ColumnWidths[_resizingKey] = nextW;
        OnColumnWidthChanged?.Invoke(_resizingKey, nextW);
        OnColumnWidthsChanged?.Invoke(ColumnWidths);
        Invalidate();
    }

    private void EndResize(PointerEvent e, bool commit)
    {
        if (_resizePointerId.HasValue)
        {
            e.CurrentTarget?.ReleasePointerCapture(_resizePointerId.Value);
            _resizePointerId = null;
        }
        if (_resizingKey != null)
        {
            var resizedKey = _resizingKey;
            _resizingKey = null;
            if (commit)
                OnColumnWidthCommitted?.Invoke(resizedKey);
            Invalidate();
        }
    }

    private bool IsColumnFiltered(string colKey, SortField colSort, out int selectedCount, out bool hasNameTextFilter)
    {
        if (FileList is { } vm)
        {
            selectedCount = vm.ColumnFilters.Selection(colSort).Count;
            hasNameTextFilter = colSort == SortField.Name && !string.IsNullOrWhiteSpace(vm.FileNameFilter);
            return selectedCount > 0 || hasNameTextFilter;
        }

        selectedCount = ActiveFilters.TryGetValue(colKey, out var filterSet) ? filterSet.Count : 0;
        hasNameTextFilter = false;
        return selectedCount > 0;
    }

    private void ToggleFilterOption(string columnKey, SortField sortField, string optionKey, bool currentlySelected)
    {
        if (FileList is { } vm)
        {
            vm.SetColumnFilter(sortField, optionKey, !currentlySelected);
            InvalidateIfMounted();
            return;
        }

        if (!ActiveFilters.TryGetValue(columnKey, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ActiveFilters[columnKey] = set;
        }
        if (currentlySelected)
            set.Remove(optionKey);
        else
            set.Add(optionKey);
        if (set.Count == 0)
            ActiveFilters.Remove(columnKey);
        OnFilterChanged?.Invoke(columnKey, new HashSet<string>(set, StringComparer.OrdinalIgnoreCase));
        InvalidateIfMounted();
    }

    private void ClearColumnFilter(string columnKey, SortField sortField)
    {
        if (FileList is { } vm)
        {
            vm.ClearColumnFilter(sortField);
            InvalidateIfMounted();
            return;
        }

        ActiveFilters.Remove(columnKey);
        OnFilterChanged?.Invoke(columnKey, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        InvalidateIfMounted();
    }

    private static bool IsSpaceKey(KeyEvent ke)
        => ke.Key is " " or "Space" or "Spacebar";

    private static bool IsActivationKey(KeyEvent ke)
        => ke.Key == "Enter" || IsSpaceKey(ke);

    private void HandlePopupKeyDown(KeyEvent ke)
    {
        if (ke.Key == "Escape")
        {
            ke.PreventDefault();
            ke.StopPropagation();
            DismissPopup();
            return;
        }
        if (ke.Key != "Tab")
            ke.StopPropagation();
    }

    private Div MakeAccessiblePopupButton(Div button, string ariaLabel, Action action)
    {
        button.TabIndex = 0;
        button.Attributes["role"] = "button";
        button.Attributes["aria-label"] = ariaLabel;
        button.OnKeyDown = ke =>
        {
            if (ke.Key == "Escape")
            {
                ke.PreventDefault();
                ke.StopPropagation();
                DismissPopup();
                return;
            }
            if (!ke.HasPrimaryModifier && IsActivationKey(ke))
            {
                ke.PreventDefault();
                ke.StopPropagation();
                action();
                return;
            }
            if (ke.Key != "Tab")
                ke.StopPropagation();
        };
        return button;
    }

    private Node BuildFilterBackdrop()
    {
        return new Div
        {
            TabIndex = 0,
            Style = "position:fixed;inset:0;z-index:529;background:transparent;outline:none;",
            OnClick = e =>
            {
                if (e.Button == global::AwAUI.Platform.PointerButtons.Right) return;
                e.StopPropagation();
                if (TryHandleTriggerClick(e.Position))
                    return;
                if (OnExternalTriggerClick?.Invoke(e.Position) == true)
                    return;
                DismissPopup();
            },
            OnKeyDown = ke =>
            {
                if (ke.Key == "Escape")
                {
                    ke.PreventDefault();
                    ke.StopPropagation();
                    DismissPopup();
                }
            }
        };
    }

    private Node BuildFilterPopup(string columnKey, bool dark)
    {
        var canonicalKey = NormalizeColumnKey(columnKey) ?? columnKey;
        var hasColDef = TryGetColumnDef(canonicalKey, out var colDef);
        var label = hasColDef ? colDef.Label : canonicalKey;
        var sortField = hasColDef ? colDef.Sort : SortField.Type;
        var vm = FileList;

        IReadOnlyList<FileColumnFilterOption> options;
        if (vm != null)
        {
            options = vm.GetColumnFilterOptions(sortField);
        }
        else
        {
            var selectedFallback = ActiveFilters.TryGetValue(canonicalKey, out var s)
                ? s
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            options = BuildFallbackFilterOptions(canonicalKey, Entries, selectedFallback);
        }

        var selectedCount = 0;
        for (var i = 0; i < options.Count; i++)
        {
            if (options[i].IsSelected) selectedCount++;
        }

        var popupTitle = vm != null
            ? sortField switch
            {
                SortField.Name => LocalizationText.Get("名称 · 首字母范围"),
                SortField.Modified => LocalizationText.Get("修改日期 · 日期分组"),
                SortField.Size => LocalizationText.Get("大小 · 大小范围"),
                _ => LocalizationText.Get("类型 · 文件后缀")
            }
            : $"筛选：{label}";

        var vp = Root?.ViewportSize ?? default;
        var vpW = vp.Width > 0 ? vp.Width : 1280f;
        var vpH = vp.Height > 0 ? vp.Height : 800f;
        string posStyle;
        if (_filterAnchorRect is { Width: > 0, Height: > 0 } anchor)
        {
            var left = Math.Clamp(anchor.Right - 272f, 12f, Math.Max(12f, vpW - 284f));
            var top = Math.Clamp(anchor.Bottom + 6f, 8f, Math.Max(8f, vpH - 360f));
            posStyle = $"position:fixed;top:{top:0.#}px;left:{left:0.#}px;";
        }
        else
        {
            posStyle = "position:fixed;top:164px;right:16px;";
        }

        var popupHost = new Div
        {
            Style = $"{posStyle}width:272px;overflow:visible;z-index:530;",
            OnClick = e => e.StopPropagation(),
            OnKeyDown = HandlePopupKeyDown
        };

        var popup = new Div
        {
            Class = "fl-filter-popup",
            Style = "position:relative;z-index:1;width:100%;border-radius:12px;background:transparent;border:none;backdrop-filter:none;box-shadow:none;box-sizing:border-box;",
            OnClick = e => e.StopPropagation(),
            OnKeyDown = HandlePopupKeyDown
        };
        popup.Attributes["role"] = "dialog";
        popup.Attributes["aria-label"] = popupTitle;

        var header = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;"
        };
        header.Children.Add(new Span(popupTitle)
        {
            Style = "font-size:13px;font-weight:600;color:var(--text-primary);"
        });
        Action clearAction = () => ClearColumnFilter(canonicalKey, sortField);
        var clearBtn = MakeAccessiblePopupButton(
            GlobalControls.Button("清除", clearAction, "ghost", compact: true),
            $"清除{label}筛选",
            clearAction);
        clearBtn.Attributes["data-filter-action"] = "clear";
        header.Children.Add(clearBtn);
        popup.Children.Add(header);

        if (vm != null && sortField == SortField.Name && !string.IsNullOrWhiteSpace(vm.FileNameFilter))
        {
            var trimmedNameFilter = vm.FileNameFilter.Trim();
            var nameChip = new Div { Class = "fl-filter-name-chip" };
            nameChip.Attributes["data-filter-name-text"] = trimmedNameFilter;
            nameChip.Attributes["title"] = $"当前文件名筛选：{trimmedNameFilter}";
            nameChip.Children.Add(new Span($"文件名：{trimmedNameFilter}")
            {
                Style = "flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
            });
            Action clearNameText = () =>
            {
                vm.FileNameFilter = string.Empty;
                InvalidateIfMounted();
            };
            var clearNameBtn = MakeAccessiblePopupButton(
                GlobalControls.Button("清除条件", clearNameText, "ghost", compact: true),
                "清除文件名筛选条件",
                clearNameText);
            clearNameBtn.Attributes["data-filter-action"] = "clear-name-text";
            nameChip.Children.Add(clearNameBtn);
            popup.Children.Add(nameChip);
        }

        var list = new Div
        {
            Style = "display:flex;flex-direction:column;gap:2px;max-height:288px;overflow-y:auto;"
        };
        list.Attributes["role"] = "group";
        list.Attributes["aria-label"] = popupTitle;

        if (options.Count == 0)
        {
            list.Children.Add(new Span("暂无可筛选选项")
            {
                Style = "font-size:12px;color:var(--text-muted);padding:8px;"
            });
        }
        else
        {
            foreach (var opt in options)
            {
                var optKey = opt.Key;
                var isChecked = opt.IsSelected;
                var countText = opt.Count.ToString("N0");
                Action toggleAction = () => ToggleFilterOption(canonicalKey, sortField, optKey, isChecked);
                var row = new Div
                {
                    TabIndex = 0,
                    Class = "fl-filter-opt",
                    OnClick = _ => toggleAction(),
                    OnKeyDown = ke =>
                    {
                        if (ke.Key == "Escape")
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            DismissPopup();
                            return;
                        }
                        if (!ke.HasPrimaryModifier && IsActivationKey(ke))
                        {
                            ke.PreventDefault();
                            ke.StopPropagation();
                            toggleAction();
                            return;
                        }
                        if (ke.Key != "Tab")
                            ke.StopPropagation();
                    }
                };
                row.Attributes["role"] = "checkbox";
                row.Attributes["aria-checked"] = isChecked ? "true" : "false";
                row.Attributes["aria-label"] = LocalizationText.Get("{0}，{1} 项", opt.Label, opt.Count);
                row.Attributes["data-filter-key"] = optKey;

                var boxStyle = isChecked
                    ? "width:15px;height:15px;border-radius:4px;background:var(--accent);display:flex;align-items:center;justify-content:center;flex-shrink:0;"
                    : "width:15px;height:15px;border-radius:4px;background:var(--checkbox-surface);flex-shrink:0;";
                var box = new Div { Style = boxStyle };
                if (isChecked)
                    box.Children.Add(FluentIcon.Create(MacExplorer.Assets.Icons.Checkmark, 11, "#FFFFFF"));
                row.Children.Add(box);
                row.Children.Add(new Span(opt.Label)
                {
                    Style = "flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;"
                });
                row.Children.Add(new Span(countText)
                {
                    Style = "font-size:11px;color:var(--text-muted);"
                });
                list.Children.Add(row);
            }
        }
        popup.Children.Add(list);

        popup.Children.Add(new Div { Style = "height:1px;background:var(--dialog-divider);" });
        var footer = new Div
        {
            Style = "display:flex;flex-direction:row;align-items:center;justify-content:space-between;"
        };
        var footerSummary = vm != null
            ? LocalizationText.Get("显示 {0:N0} 项", vm.Entries.Count)
            : (selectedCount > 0 ? $"已选 {selectedCount} 项" : $"共 {options.Count} 项");
        footer.Children.Add(new Span(footerSummary)
        {
            Style = "font-size:11px;color:var(--text-secondary);"
        });
        Action doneAction = DismissPopup;
        var doneBtn = MakeAccessiblePopupButton(
            GlobalControls.Button("完成", doneAction, "primary", compact: true),
            "完成筛选",
            doneAction);
        doneBtn.Attributes["data-filter-action"] = "done";
        footer.Children.Add(doneBtn);
        popup.Children.Add(footer);

        popupHost.Children.Add(new AwBackdropGlassSurface
        {
            CornerRadius = 12f,
            IsPopupGlass = true,
            ForceLiveBlur = true,
            BlurRadius = dark ? 24f : 18f,
            OuterShadow = ShadowPreset.PopupGlass,
            RimThickness = 0.5f,
            InlineStyle = "width:100%;",
            Child = popup
        });
        return popupHost;
    }

    private static List<FileColumnFilterOption> BuildFallbackFilterOptions(
        string columnKey,
        IReadOnlyList<FileSystemEntry> entries,
        IReadOnlySet<string> selected)
    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            var key = columnKey.ToLowerInvariant() switch
            {
                "name" => e.Name.Length > 0 ? e.Name[..1].ToUpperInvariant() : "#",
                "type" => string.IsNullOrWhiteSpace(e.KindText) ? "文件" : e.KindText,
                "size" => e.IsDirectory ? "文件夹" : e.Size switch
                {
                    < 1024 => "< 1 KB",
                    < 1024 * 1024 => "1 KB – 1 MB",
                    < 100 * 1024 * 1024 => "1 MB – 100 MB",
                    _ => "> 100 MB"
                },
                "modified" => e.LastModified == default ? "未知" : e.LastModified.ToString("yyyy-MM"),
                "created" => e.Created == default ? "未知" : e.Created.ToString("yyyy-MM"),
                "extension" => e.IsDirectory
                    ? "文件夹"
                    : string.IsNullOrWhiteSpace(e.Extension)
                        ? "无扩展名"
                        : e.Extension.ToLowerInvariant(),
                _ => e.KindText
            };
            counts[key] = counts.TryGetValue(key, out var c) ? c + 1 : 1;
        }
        return counts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => new FileColumnFilterOption(kv.Key, kv.Key, kv.Value, selected.Contains(kv.Key)))
            .ToList();
    }

    internal static (float ViewBoxSide, float EffectiveWidth, float EffectiveHeight) MeasureTightHeaderIcon(
        string pathData,
        float size = HeaderIconSize)
    {
        using var skPath = SKPath.ParseSvgPathData(pathData);
        if (skPath == null)
            return (24f, size, size);
        var bounds = skPath.TightBounds;
        if (bounds.IsEmpty)
            return (24f, size, size);
        var side = MathF.Max(MathF.Max(bounds.Width, bounds.Height), 0.1f) + 0.5f;
        var scale = size / side;
        return (side, bounds.Width * scale, bounds.Height * scale);
    }

    internal static Image CreateHeaderIcon(string pathData, float size, string color)
        => FluentIcon.CreatePathIcon(pathData, size, color);
}
