using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MacExplorer.Models;

/// <summary>
/// Represents a local disk root in the sidebar that supports lazy inline directory-tree expansion.
/// </summary>
public sealed class SidebarDiskTreeItem : ObservableObject
{
    private string _displayName = string.Empty;
    private bool _isExpanded;
    private bool _canExpand = true;
    private bool _hasLoadedChildren;
    private bool _isLoading;
    private bool _isVisibleInSidebar = true;

    public string Path { get; init; } = string.Empty;
    public bool IsSystemDisk { get; init; }

    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, value);
    }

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

    public bool IsVisibleInSidebar
    {
        get => _isVisibleInSidebar;
        set => SetProperty(ref _isVisibleInSidebar, value);
    }

    internal bool IsLoading => _isLoading;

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
            var path = Path;
            var dirs = await Task.Run(() => SidebarFolderTreeNode.EnumerateSubdirectories(path, hideDotFolders));
            SidebarFolderTreeNode.SyncChildren(Children, dirs, depth: 1);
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

    internal void CopyTreeStateFrom(SidebarDiskTreeItem previous)
    {
        if (!previous.HasLoadedChildren && !previous.IsExpanded) return;
        Children.Clear();
        foreach (var child in previous.Children)
            Children.Add(child);
        _hasLoadedChildren = previous._hasLoadedChildren;
        CanExpand = previous.CanExpand;
        IsExpanded = previous.IsExpanded;
    }
}
