using System.Text.Json.Serialization;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;

namespace MacExplorer.Services;

internal sealed record DirectoryPreferences(SortField Sort, bool Ascending, SortPriority Priority,
    FileListFilterState Filters, double[] Columns, bool PreviewPane, bool MetadataPanel, bool InfoPanel,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] FileListColumns HiddenColumns = FileListColumns.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FileListColumns? ResizedColumns = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ViewMode? ViewMode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GroupField? GroupField = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GridLayoutStyle? GridLayoutStyle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GridDensity? GridDensity = null);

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
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            }
            catch
            {
                return Path.TrimEndingDirectorySeparator(path);
            }
        }

        return path;
    }
}
