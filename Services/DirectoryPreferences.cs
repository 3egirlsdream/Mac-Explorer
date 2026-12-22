using System.Text.Json.Serialization;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;

namespace MacExplorer.Services;

internal sealed record DirectoryDefaults(
    bool OverrideLocal,
    ViewMode ViewMode,
    GridLayoutStyle GridLayoutStyle,
    GridDensity GridDensity,
    SortField SortField,
    bool SortAscending,
    SortPriority SortPriority,
    GroupField GroupField);

internal static class DirectoryDefaultsSettings
{
    internal const string Prefix = "directory_defaults.";
    internal const string OverrideLocalKey = Prefix + "override_local";
    internal const string ViewModeKey = Prefix + "view_mode";
    internal const string GridLayoutStyleKey = Prefix + "grid_layout";
    internal const string GridDensityKey = Prefix + "grid_density";
    internal const string SortFieldKey = Prefix + "sort_field";
    internal const string SortAscendingKey = Prefix + "sort_ascending";
    internal const string SortPriorityKey = Prefix + "sort_priority";
    internal const string GroupFieldKey = Prefix + "group_field";

    internal static DirectoryDefaults Default { get; } = new(
        OverrideLocal: false,
        ViewMode: ViewMode.List,
        GridLayoutStyle: GridLayoutStyle.Standard,
        GridDensity: GridDensity.UltraCompact,
        SortField: SortField.Name,
        SortAscending: true,
        SortPriority: SortPriority.Files,
        GroupField: GroupField.None);

    internal static bool IsSettingKey(string key) => key.StartsWith(Prefix, StringComparison.Ordinal);

    internal static bool IsOverrideLocal(ISettingsService? settings)
        => settings?.Get(OverrideLocalKey, false) ?? false;

    internal static DirectoryDefaults Read(ISettingsService? settings)
    {
        if (settings == null) return Default;
        var viewMode = settings.Get(ViewModeKey, Default.ViewMode);
        if (!Enum.IsDefined(viewMode)) viewMode = Default.ViewMode;
        var gridLayout = settings.Get(GridLayoutStyleKey, Default.GridLayoutStyle);
        if (!Enum.IsDefined(gridLayout)) gridLayout = Default.GridLayoutStyle;
        var gridDensity = settings.Get(GridDensityKey, Default.GridDensity);
        if (!Enum.IsDefined(gridDensity)) gridDensity = Default.GridDensity;
        var sortField = settings.Get(SortFieldKey, Default.SortField);
        if (!Enum.IsDefined(sortField)) sortField = Default.SortField;
        var sortPriority = settings.Get(SortPriorityKey, Default.SortPriority);
        if (!Enum.IsDefined(sortPriority)) sortPriority = Default.SortPriority;
        var groupField = settings.Get(GroupFieldKey, Default.GroupField);
        if (!Enum.IsDefined(groupField)) groupField = Default.GroupField;

        return new DirectoryDefaults(
            OverrideLocal: settings.Get(OverrideLocalKey, Default.OverrideLocal),
            ViewMode: viewMode,
            GridLayoutStyle: gridLayout,
            GridDensity: gridDensity,
            SortField: sortField,
            SortAscending: settings.Get(SortAscendingKey, Default.SortAscending),
            SortPriority: sortPriority,
            GroupField: groupField);
    }

    internal static void SetOverrideLocal(ISettingsService settings, bool value) => settings.Set(OverrideLocalKey, value);
    internal static void SetViewMode(ISettingsService settings, ViewMode value) => settings.Set(ViewModeKey, value);
    internal static void SetGridLayoutStyle(ISettingsService settings, GridLayoutStyle value) => settings.Set(GridLayoutStyleKey, value);
    internal static void SetGridDensity(ISettingsService settings, GridDensity value) => settings.Set(GridDensityKey, value);
    internal static void SetSortField(ISettingsService settings, SortField value) => settings.Set(SortFieldKey, value);
    internal static void SetSortAscending(ISettingsService settings, bool value) => settings.Set(SortAscendingKey, value);
    internal static void SetSortPriority(ISettingsService settings, SortPriority value) => settings.Set(SortPriorityKey, value);
    internal static void SetGroupField(ISettingsService settings, GroupField value) => settings.Set(GroupFieldKey, value);
}

internal sealed record DirectoryPreferences(SortField Sort, bool Ascending, SortPriority Priority,
    double[] Columns, bool PreviewPane, bool MetadataPanel, bool InfoPanel,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] FileListColumns HiddenColumns = FileListColumns.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileListColumns? ResizedColumns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ViewMode? ViewMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupField? GroupField = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GridLayoutStyle? GridLayoutStyle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GridDensity? GridDensity = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileListColumns? VisibleColumns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileListColumn[]? ColumnOrder = null);

internal sealed record FolderTabViewState(ViewMode ViewMode, GroupField GroupField, DirectoryPreferences Preferences);

internal interface IDirectoryPreferencesService
{
    Task<DirectoryPreferences?> ReadAsync(string path);
    Task SaveAsync(string path, DirectoryPreferences preferences);
    Task RemoveAsync(string path);
    Task FlushAsync() => Task.CompletedTask;
}

internal static class DirectoryPreferencesPath
{
    internal static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return path;

        if (VirtualPath.IsRemotePath(path))
        {
            var (serverId, remotePath) = VirtualPath.ParseRemotePath(path);
            var trimmed = remotePath.Replace('\\', '/').TrimEnd('/');
            if (string.IsNullOrEmpty(trimmed))
                trimmed = "/";
            return VirtualPath.BuildRemotePath(serverId, trimmed);
        }

        if (Path.IsPathFullyQualified(path))
            return Platforms.Abstractions.PlatformPath.Normalize(path);

        return path;
    }
}
