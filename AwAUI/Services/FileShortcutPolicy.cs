using Avalonia.Input;
using MacExplorer.Services;
using MacExplorer.ViewModels;

namespace MacExplorer.AwAUI.Services;

/// <summary>
/// Snapshot of file-list state evaluated by <see cref="FileShortcutPolicy"/>.
/// Mirrors the properties inspected by legacy <c>FileListView.CanExecuteShortcut</c>.
/// </summary>
internal readonly record struct FileShortcutState(
    bool IsDirectoryLoading,
    bool IsBrowseOnly,
    bool IsArchiveView,
    bool CanCopySelection,
    bool CanModifyArchive,
    bool HasPasteableContent,
    bool CanCreateItems,
    bool CanBatchRename,
    bool CanGoBack,
    bool CanGoForward,
    int SelectedCount,
    string? CurrentPath);

/// <summary>
/// Scope and availability policy for file-list shortcuts in the AwAUI shell.
/// Replicates legacy <c>Views/FileListView.Shortcuts.cs</c> and <c>Views/MainWindow.Shortcuts.cs</c>
/// rules so background file lists never execute actions behind non-file pages or overlays.
/// </summary>
internal static class FileShortcutPolicy
{
    internal static bool CanExecute(FileListViewModel? vm, string id)
    {
        if (vm is null || string.IsNullOrEmpty(id)) return false;
        return CanExecute(new FileShortcutState(
            IsDirectoryLoading: vm.IsDirectoryLoading,
            IsBrowseOnly: vm.IsBrowseOnly,
            IsArchiveView: vm.IsArchiveView,
            CanCopySelection: vm.CanCopySelection,
            CanModifyArchive: vm.CanModifyArchive,
            HasPasteableContent: vm.HasPasteableContent,
            CanCreateItems: vm.CanCreateItems,
            CanBatchRename: vm.CanBatchRename,
            CanGoBack: vm.CanGoBack,
            CanGoForward: vm.CanGoForward,
            SelectedCount: vm.SelectedEntries.Count,
            CurrentPath: vm.CurrentPath), id);
    }

    internal static bool CanExecute(in FileShortcutState state, string id)
    {
        if (string.IsNullOrEmpty(id)) return false;

        if (state.IsDirectoryLoading
            && id is not (ShortcutIds.Home or ShortcutIds.Up or ShortcutIds.UpKey
                or ShortcutIds.Back or ShortcutIds.Forward or ShortcutIds.Refresh))
        {
            return false;
        }

        if (state.IsBrowseOnly
            && id is not (ShortcutIds.SelectAll or ShortcutIds.Refresh or ShortcutIds.Up or ShortcutIds.UpKey
                or ShortcutIds.Back or ShortcutIds.Forward or ShortcutIds.Open or ShortcutIds.Preview))
        {
            return false;
        }

        return id switch
        {
            ShortcutIds.Copy => state.CanCopySelection,
            ShortcutIds.Cut => !state.IsArchiveView && state.SelectedCount > 0,
            ShortcutIds.Trash or ShortcutIds.Delete => (!state.IsArchiveView || state.CanModifyArchive) && state.SelectedCount > 0,
            ShortcutIds.Paste => (!state.IsArchiveView || state.CanModifyArchive) && state.HasPasteableContent,
            ShortcutIds.NewFile or ShortcutIds.NewFolder => state.CanCreateItems,
            ShortcutIds.Open => state.SelectedCount >= 1,
            ShortcutIds.Preview => state.SelectedCount == 1,
            ShortcutIds.Rename => (state.SelectedCount > 1 && state.CanBatchRename)
                || (state.SelectedCount == 1 && !state.IsArchiveView),
            ShortcutIds.Info => state.SelectedCount == 1,
            ShortcutIds.BatchRename => state.CanBatchRename,
            ShortcutIds.Back => state.CanGoBack,
            ShortcutIds.Forward => state.CanGoForward,
            ShortcutIds.UpKey => !state.IsArchiveView,
            ShortcutIds.CopyPath => state.SelectedCount > 0 || !string.IsNullOrEmpty(state.CurrentPath),
            ShortcutIds.SelectAll or ShortcutIds.Refresh or ShortcutIds.Home or ShortcutIds.Up or ShortcutIds.PreviewPane => true,
            _ => false
        };
    }

    internal static bool CanInvokeFileCommand(string id, KeyEventArgs args, ShortcutCallbacks callbacks)
    {
        if (callbacks.IsOverlayOpen || !callbacks.IsFilePage) return false;
        var canExecute = callbacks.CanExecuteFileShortcut;
        if (canExecute is null) return true;
        if (canExecute(id)) return true;

        // Legacy archive Enter special case: in archive view, bare Enter bound to Rename
        // still reaches the shell's Rename callback so the shell can open selected archive entries.
        // Archive view is uniquely identified by Open being executable while UpKey (!IsArchiveView) is not.
        if (id == ShortcutIds.Rename
            && args.Key == Key.Enter
            && args.KeyModifiers == KeyModifiers.None
            && canExecute(ShortcutIds.Open)
            && !canExecute(ShortcutIds.UpKey))
        {
            return true;
        }

        return false;
    }

    internal static bool CanInvokeDuplicate(ShortcutCallbacks callbacks)
    {
        if (callbacks.IsOverlayOpen || !callbacks.IsFilePage) return false;
        var canExecute = callbacks.CanExecuteFileShortcut;
        return canExecute is null
            || (canExecute(ShortcutIds.Copy) && canExecute(ShortcutIds.NewFile));
    }

    internal static bool CanInvokeHistoryNavigation(string id, ShortcutCallbacks callbacks)
    {
        if (callbacks.IsOverlayOpen) return false;
        return callbacks.CanExecuteFileShortcut?.Invoke(id) ?? true;
    }

    internal static bool CanInvokeHome(ShortcutCallbacks callbacks)
    {
        if (callbacks.IsOverlayOpen) return false;
        if (!callbacks.IsFilePage) return true;
        return callbacks.CanExecuteFileShortcut?.Invoke(ShortcutIds.Home) ?? true;
    }
}
