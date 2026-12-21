using System.Collections.ObjectModel;
using Avalonia;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MacExplorer.Models;

public sealed class SidebarFolderTreeNode : ObservableObject
{
    private bool _isExpanded;
    private bool _canExpand = true;
    private bool _hasLoadedChildren;
    private bool _isLoading;

    public string FullPath { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public int Depth { get; init; } = 1;

    public Thickness RowPadding => new(10 + Math.Min(Depth, 8) * 14, 3, 8, 3);

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public bool CanExpand
    {
        get => _canExpand;
        set => SetProperty(ref _canExpand, value);
    }

    public bool HasLoadedChildren
    {
        get => _hasLoadedChildren;
        private set => SetProperty(ref _hasLoadedChildren, value);
    }

    public ObservableCollection<SidebarFolderTreeNode> Children { get; } = [];

    public async Task ToggleExpandAsync(bool hideDotFolders = true)
    {
        if (IsExpanded)
        {
            IsExpanded = false;
            return;
        }

        if (_isLoading) return;
        _isLoading = true;
        try
        {
            var path = FullPath;
            var nextDepth = Depth + 1;
            var dirs = await Task.Run(() => EnumerateSubdirectories(path, hideDotFolders));
            SyncChildren(Children, dirs, nextDepth);
            HasLoadedChildren = true;
            CanExpand = Children.Count > 0;
        }
        finally
        {
            _isLoading = false;
        }

        if (Children.Count > 0)
            IsExpanded = true;
    }

    internal static void SyncChildren(
        ObservableCollection<SidebarFolderTreeNode> target,
        IReadOnlyList<SubdirectoryInfo> dirs,
        int depth)
    {
        var previous = target.ToDictionary(node => node.FullPath, StringComparer.Ordinal);
        target.Clear();
        foreach (var dir in dirs)
        {
            if (previous.TryGetValue(dir.FullPath, out var existing))
            {
                existing.CanExpand = dir.HasSubdirectories;
                if (!dir.HasSubdirectories)
                    existing.IsExpanded = false;
                target.Add(existing);
            }
            else
            {
                target.Add(new SidebarFolderTreeNode
                {
                    FullPath = dir.FullPath,
                    Name = dir.Name,
                    Depth = depth,
                    CanExpand = dir.HasSubdirectories
                });
            }
        }
    }

    internal readonly record struct SubdirectoryInfo(string FullPath, string Name, bool HasSubdirectories);

    internal static bool HasAnySubdirectory(string folderPath, bool hideDotFolders)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return false;

        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.System
            };

            foreach (var dirPath in Directory.EnumerateDirectories(folderPath, "*", options))
            {
                var name = Path.GetFileName(dirPath);
                if (IsVisibleTreeDirectory(name, hideDotFolders))
                    return true;
            }
        }
        catch
        {
            return false;
        }

        return false;
    }

    internal static bool ShouldProbeSubdirectoriesEagerly(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath)) return false;
        // Avoid touching mounted network shares or external volumes on initial sidebar load.
        if (folderPath.StartsWith("/Volumes/", StringComparison.Ordinal)) return false;
        return Directory.Exists(folderPath);
    }

    internal static IReadOnlyList<SubdirectoryInfo> EnumerateSubdirectories(
        string folderPath,
        bool hideDotFolders)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            return [];

        var result = new List<SubdirectoryInfo>();
        try
        {
            var options = new EnumerationOptions
            {
                IgnoreInaccessible = true,
                RecurseSubdirectories = false,
                AttributesToSkip = FileAttributes.System
            };

            foreach (var dirPath in Directory.EnumerateDirectories(folderPath, "*", options))
            {
                var name = Path.GetFileName(dirPath);
                if (!IsVisibleTreeDirectory(name, hideDotFolders)) continue;
                var hasChildren = string.Equals(dirPath, "/Volumes", StringComparison.Ordinal)
                    ? true
                    : HasAnySubdirectory(dirPath, hideDotFolders);
                result.Add(new SubdirectoryInfo(dirPath, name, hasChildren));
            }
        }
        catch
        {
            return [];
        }

        result.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name));
        return result;
    }

    private static bool IsVisibleTreeDirectory(string name, bool hideDotFolders)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (hideDotFolders && name.StartsWith('.')) return false;
        if (name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }
}
