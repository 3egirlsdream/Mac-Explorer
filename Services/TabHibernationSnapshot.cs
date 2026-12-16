using MacExplorer.ViewModels;

namespace MacExplorer.Services;

internal sealed record TabHibernationHistoryItem(
    string Path,
    string? SelectedEntryPath,
    double? SelectedEntryViewportY,
    double? SelectedEntryScrollOffsetY,
    bool IsHomePage = false);

internal sealed record TabHibernationSnapshot(
    int Version,
    Guid TabId,
    string CurrentPath,
    string Title,
    FolderTabViewState? ViewState,
    FileListTabViewState? ListState,
    string[] SelectedPaths,
    string[] ExpandedTreePaths,
    string[] MillerColumnPaths,
    TabHibernationHistoryItem[] History,
    int HistoryIndex,
    DateTime HibernatedUtc,
    int ActiveColumnIndex = 0,
    bool? IsSplitSidebarOpen = null)
{
    internal const int CurrentVersion = 1;
}
