using MacExplorer.Services;

namespace MacExplorer.Services.Impl;

internal enum FileListColumn
{
    Name,
    Modified,
    Size,
    Type,
    Created,
    Extension
}

[Flags]
internal enum FileListColumns
{
    None = 0,
    Name = 1 << FileListColumn.Name,
    Modified = 1 << FileListColumn.Modified,
    Size = 1 << FileListColumn.Size,
    Type = 1 << FileListColumn.Type,
    Created = 1 << FileListColumn.Created,
    Extension = 1 << FileListColumn.Extension,
    DefaultVisible = Name | Modified | Size | Type,
    DefaultHidden = Created | Extension,
    Metadata = Modified | Size | Type | Created | Extension,
    All = Name | Metadata
}

internal readonly record struct FileListColumnWidths(
    double Name,
    double Modified,
    double Size,
    double Type,
    double Created = 0,
    double Extension = 0)
{
    public double Total => Name + Modified + Size + Type + Created + Extension;

    public double this[FileListColumn column] => column switch
    {
        FileListColumn.Name => Name,
        FileListColumn.Modified => Modified,
        FileListColumn.Size => Size,
        FileListColumn.Type => Type,
        FileListColumn.Created => Created,
        FileListColumn.Extension => Extension,
        _ => throw new ArgumentOutOfRangeException(nameof(column))
    };

    public FileListColumnWidths With(FileListColumn column, double value) => column switch
    {
        FileListColumn.Name => this with { Name = value },
        FileListColumn.Modified => this with { Modified = value },
        FileListColumn.Size => this with { Size = value },
        FileListColumn.Type => this with { Type = value },
        FileListColumn.Created => this with { Created = value },
        FileListColumn.Extension => this with { Extension = value },
        _ => throw new ArgumentOutOfRangeException(nameof(column))
    };

    public double[] ToArray() => [Name, Modified, Size, Type, Created, Extension];
}

internal sealed class FileListColumnLayoutService
{
    internal const string NameWidthKey = "file_list.column.name_width";
    internal const string ModifiedWidthKey = "file_list.column.modified_width";
    internal const string SizeWidthKey = "file_list.column.size_width";
    internal const string TypeWidthKey = "file_list.column.type_width";
    internal const string CreatedWidthKey = "file_list.column.created_width";
    internal const string ExtensionWidthKey = "file_list.column.extension_width";
    private const string HiddenColumnsKey = "file_list.column.hidden";
    private const string VisibleColumnsKey = "file_list.column.visible_v2";
    private const string OrderKey = "file_list.column.order";
    private const string ResizedColumnsKey = "file_list.column.resized";

    internal static readonly IReadOnlyList<FileListColumn> Columns = Enum.GetValues<FileListColumn>();
    internal static readonly FileListColumn[] DefaultOrder =
    [
        FileListColumn.Name,
        FileListColumn.Modified,
        FileListColumn.Size,
        FileListColumn.Type,
        FileListColumn.Created,
        FileListColumn.Extension
    ];

    internal static readonly FileListColumnWidths Defaults = new(420, 170, 110, 230, 170, 90);
    // Manual drag bounds are intentionally permissive; automatic narrow-window squeezing uses AutoShrinkMinimums.
    internal static readonly FileListColumnWidths Minimums = new(80, 60, 50, 50, 60, 50);
    internal static readonly FileListColumnWidths AutoShrinkMinimums = new(220, 140, 80, 80, 140, 60);
    internal static readonly FileListColumnWidths Maximums = new(8192, 8192, 8192, 8192, 8192, 8192);

    private readonly ISettingsService? _settings;

    public FileListColumnLayoutService(ISettingsService? settings = null)
    {
        _settings = settings;
        PreferredWidths = Clamp(new FileListColumnWidths(
            settings?.Get(NameWidthKey, Defaults.Name) ?? Defaults.Name,
            settings?.Get(ModifiedWidthKey, Defaults.Modified) ?? Defaults.Modified,
            settings?.Get(SizeWidthKey, Defaults.Size) ?? Defaults.Size,
            settings?.Get(TypeWidthKey, Defaults.Type) ?? Defaults.Type,
            settings?.Get(CreatedWidthKey, Defaults.Created) ?? Defaults.Created,
            settings?.Get(ExtensionWidthKey, Defaults.Extension) ?? Defaults.Extension));
        var savedVisible = settings?.Get(VisibleColumnsKey, -1) ?? -1;
        if (savedVisible >= 0)
            VisibleColumns = ((FileListColumns)savedVisible & FileListColumns.Metadata) | FileListColumns.Name;
        else
        {
            var legacyHidden = (FileListColumns)(settings?.Get(HiddenColumnsKey, 0) ?? 0) & FileListColumns.Metadata;
            VisibleColumns = (FileListColumns.DefaultVisible & ~legacyHidden) | FileListColumns.Name;
        }
        ColumnOrder = ParseOrder(settings?.Get(OrderKey));
        var resized = settings?.Get(ResizedColumnsKey, -1) ?? -1;
        ResizedColumns = resized < 0 ? InferResizedColumns(PreferredWidths) : (FileListColumns)resized & FileListColumns.All;
    }

    public event EventHandler? LayoutChanged;
    internal event Action? Committed;
    internal bool DirectoryScoped { get; set; }
    public FileListColumnWidths PreferredWidths { get; private set; }
    public FileListColumns VisibleColumns { get; private set; }
    public FileListColumns HiddenColumns => FileListColumns.Metadata & ~VisibleColumns;
    public IReadOnlyList<FileListColumn> ColumnOrder { get; private set; }
    public FileListColumns ResizedColumns { get; private set; }
    public FileListColumns? ResizedColumnsOverride
        => ResizedColumns == InferResizedColumns(PreferredWidths) ? null : ResizedColumns;
    internal FileListColumn[]? ColumnOrderOverride
        => IsDefaultOrder(ColumnOrder) ? null : ColumnOrder.ToArray();

    internal static FileListColumns Mask(FileListColumn column) => (FileListColumns)(1 << (int)column);
    public bool IsVisible(FileListColumn column) => column == FileListColumn.Name || (VisibleColumns & Mask(column)) != 0;

    internal void Restore(
        double[] widths,
        FileListColumns hidden,
        FileListColumns? resized,
        FileListColumns? visible = null,
        IReadOnlyList<FileListColumn>? order = null)
    {
        if (widths.Length == 6 && widths.All(double.IsFinite))
            PreferredWidths = Clamp(new(widths[0], widths[1], widths[2], widths[3], widths[4], widths[5]));
        else if (widths.Length == 4 && widths.All(double.IsFinite))
            PreferredWidths = Clamp(new(widths[0], widths[1], widths[2], widths[3], Defaults.Created, Defaults.Extension));

        VisibleColumns = visible is { } explicitVisible
            ? (explicitVisible & FileListColumns.Metadata) | FileListColumns.Name
            : (FileListColumns.DefaultVisible & ~(hidden & FileListColumns.Metadata)) | FileListColumns.Name;
        ColumnOrder = NormalizeOrder(order);
        ResizedColumns = (resized ?? InferResizedColumns(PreferredWidths)) & FileListColumns.All;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Preview(FileListColumn column, double width)
    {
        var next = PreferredWidths.With(column, ClampWidth(column, width));
        var resized = ResizedColumns | Mask(column);
        if (next == PreferredWidths && resized == ResizedColumns)
            return;

        PreferredWidths = next;
        ResizedColumns = resized;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetWidth(FileListColumn column, double width)
    {
        Preview(column, width);
        Commit(column);
    }

    public void Commit(FileListColumn column)
    {
        if (DirectoryScoped)
        {
            Committed?.Invoke();
            return;
        }

        _settings?.Set(GetSettingKey(column), PreferredWidths[column]);
        _settings?.Set(ResizedColumnsKey, (int)ResizedColumns);
    }

    public void Reset(FileListColumn column)
    {
        PreferredWidths = PreferredWidths.With(column, Defaults[column]);
        ResizedColumns &= ~Mask(column);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        Commit(column);
    }

    public void ResetAllLayout()
    {
        PreferredWidths = Defaults;
        VisibleColumns = FileListColumns.DefaultVisible;
        ColumnOrder = DefaultOrder;
        ResizedColumns = FileListColumns.None;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        if (DirectoryScoped)
        {
            Committed?.Invoke();
            return;
        }

        if (_settings == null) return;
        foreach (var column in Columns)
            _settings.Set(GetSettingKey(column), Defaults[column]);
        _settings.Set(VisibleColumnsKey, (int)VisibleColumns);
        _settings.Set(OrderKey, SerializeOrder(ColumnOrder));
        _settings.Set(ResizedColumnsKey, (int)ResizedColumns);
    }

    public void SetVisible(FileListColumn column, bool visible)
    {
        if (column == FileListColumn.Name) return;
        var mask = Mask(column) & FileListColumns.Metadata;
        var next = visible ? VisibleColumns | mask : VisibleColumns & ~mask;
        if (next == VisibleColumns)
            return;

        VisibleColumns = next;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        if (DirectoryScoped)
            Committed?.Invoke();
        else
            _settings?.Set(VisibleColumnsKey, (int)VisibleColumns);
    }

    public void SetOrder(IReadOnlyList<FileListColumn> order)
    {
        var normalized = NormalizeOrder(order);
        if (ColumnOrder.SequenceEqual(normalized))
            return;

        ColumnOrder = normalized;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
        if (DirectoryScoped)
            Committed?.Invoke();
        else
            _settings?.Set(OrderKey, SerializeOrder(ColumnOrder));
    }

    internal void MoveColumn(FileListColumn source, int insertIndex)
    {
        var list = ColumnOrder.ToList();
        var oldIndex = list.IndexOf(source);
        if (oldIndex < 0) return;
        var targetIndex = Math.Clamp(insertIndex, 0, list.Count);
        if (targetIndex > oldIndex) targetIndex--;
        if (targetIndex == oldIndex) return;
        list.RemoveAt(oldIndex);
        list.Insert(targetIndex, source);
        SetOrder(list);
    }

    internal static FileListColumnWidths CalculateEffective(
        FileListColumnWidths preferred, double availableWidth,
        FileListColumns hidden = FileListColumns.DefaultHidden, FileListColumns? resized = null)
    {
        hidden &= FileListColumns.Metadata;
        var effective = Defaults;
        foreach (var column in Columns)
            if ((hidden & Mask(column)) != 0)
                effective = effective.With(column, 0);

        var fixedColumns = (resized ?? InferResizedColumns(preferred)) & ~hidden;
        if (double.IsFinite(availableWidth) && availableWidth > 0)
        {
            // Fit the default layout first. Applying manual widths afterwards keeps
            // neighbouring dividers from moving in response to a drag.
            var overflow = effective.Total - availableWidth;
            if (overflow <= 0)
                effective = effective.With(FileListColumn.Name, effective.Name - overflow);
            else
            {
                effective = Shrink(effective, FileListColumn.Name, ref overflow);
                effective = Shrink(effective, FileListColumn.Type, ref overflow);
                effective = Shrink(effective, FileListColumn.Extension, ref overflow);
                effective = Shrink(effective, FileListColumn.Size, ref overflow);
                effective = Shrink(effective, FileListColumn.Created, ref overflow);
                effective = Shrink(effective, FileListColumn.Modified, ref overflow);
            }
        }

        foreach (var column in Columns)
            if ((fixedColumns & Mask(column)) != 0)
                effective = effective.With(column, ClampWidth(column, preferred[column]));
        return effective;
    }

    internal static double ClampWidth(FileListColumn column, double width)
        => double.IsFinite(width) ? Math.Clamp(width, Minimums[column], Maximums[column]) : Defaults[column];

    internal static FileListColumn[] NormalizeOrder(IReadOnlyList<FileListColumn>? order)
    {
        if (order == null || order.Count == 0) return DefaultOrder;
        var seen = new bool[Columns.Count];
        var result = new List<FileListColumn>(Columns.Count);
        foreach (var column in order)
        {
            if (!Enum.IsDefined(column)) continue;
            var index = (int)column;
            if (seen[index]) continue;
            seen[index] = true;
            result.Add(column);
        }
        foreach (var column in DefaultOrder)
        {
            var index = (int)column;
            if (seen[index]) continue;
            result.Add(column);
        }
        return IsDefaultOrder(result) ? DefaultOrder : result.ToArray();
    }

    private static bool IsDefaultOrder(IReadOnlyList<FileListColumn> order)
    {
        if (order.Count != DefaultOrder.Length) return false;
        for (var i = 0; i < DefaultOrder.Length; i++)
            if (order[i] != DefaultOrder[i]) return false;
        return true;
    }

    private static string SerializeOrder(IReadOnlyList<FileListColumn> order)
        => string.Join(',', order.Select(static c => c.ToString()));

    private static FileListColumn[] ParseOrder(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return DefaultOrder;
        var parsed = new List<FileListColumn>(Columns.Count);
        foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Enum.TryParse<FileListColumn>(token, ignoreCase: true, out var column) && Enum.IsDefined(column))
                parsed.Add(column);
        return NormalizeOrder(parsed);
    }

    private static FileListColumnWidths Clamp(FileListColumnWidths widths) => new(
        ClampWidth(FileListColumn.Name, widths.Name),
        ClampWidth(FileListColumn.Modified, widths.Modified),
        ClampWidth(FileListColumn.Size, widths.Size),
        ClampWidth(FileListColumn.Type, widths.Type),
        ClampWidth(FileListColumn.Created, widths.Created),
        ClampWidth(FileListColumn.Extension, widths.Extension));

    private static FileListColumns InferResizedColumns(FileListColumnWidths widths)
    {
        var resized = FileListColumns.None;
        foreach (var column in Columns)
            if (widths[column] != Defaults[column] && (widths[column] > 0 || column is not (FileListColumn.Created or FileListColumn.Extension)))
                resized |= Mask(column);
        return resized;
    }

    private static FileListColumnWidths Shrink(FileListColumnWidths widths, FileListColumn column, ref double overflow)
    {
        var current = widths[column];
        if (current == 0 || overflow <= 0)
            return widths;

        var reduction = Math.Min(Math.Max(0, current - AutoShrinkMinimums[column]), overflow);
        overflow -= reduction;
        return widths.With(column, current - reduction);
    }

    private static string GetSettingKey(FileListColumn column) => column switch
    {
        FileListColumn.Name => NameWidthKey,
        FileListColumn.Modified => ModifiedWidthKey,
        FileListColumn.Size => SizeWidthKey,
        FileListColumn.Type => TypeWidthKey,
        FileListColumn.Created => CreatedWidthKey,
        FileListColumn.Extension => ExtensionWidthKey,
        _ => throw new ArgumentOutOfRangeException(nameof(column))
    };
}
