using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace MacExplorer.Models;

public class PinnedFolder : ObservableObject
{
    private bool _isExpanded;
    private bool _canExpand = true;
    private bool _hasLoadedChildren;
    private bool _isLoading;

    public int GroupId { get; init; }
    public int Id { get; init; }
    public string FolderPath { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public int SortOrder { get; init; }
    public DateTime PinnedAt { get; init; }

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
            var path = FolderPath;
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

    internal void CopyTreeStateFrom(PinnedFolder previous)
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
