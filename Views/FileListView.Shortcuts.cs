using Avalonia.Input;
using MacExplorer.Services;
using MacExplorer.Services.Impl;

namespace MacExplorer.Views;

public partial class FileListView
{
    internal IShortcutService Shortcuts { get; set; } = ShortcutService.Resolve();

    private void RefreshOpenMenuShortcuts()
    {
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        { Avalonia.Threading.Dispatcher.UIThread.Post(RefreshOpenMenuShortcuts); return; }
        if (_openMenu == null) return;
        void Refresh(Avalonia.Controls.ItemsControl menu)
        {
            foreach (var item in menu.Items.OfType<Avalonia.Controls.MenuItem>())
            {
                if (item.Tag is Models.ContextMenuAction { ShortcutId: { } id })
                    item.InputGesture = Shortcuts.GetBindings(id).FirstOrDefault()?.Gesture;
                Refresh(item);
            }
        }
        Refresh(_openMenu);
        foreach (var button in Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(_openMenu).OfType<Avalonia.Controls.Button>())
            if (button.Tag is Models.ContextMenuAction { ShortcutId: { } id } action)
            {
                var display = Shortcuts.GetDisplay(id);
                Avalonia.Controls.ToolTip.SetTip(button, string.IsNullOrEmpty(display) ? action.Label : $"{action.Label} {display}");
            }
    }

    internal bool CanExecuteShortcut(string id)
    {
        var vm = ViewModel;
        if (vm == null || HasOpenHeaderPopup) return false;
        if ((vm.IsDirectoryLoading || FastListActive && FastList.IsLoading)
            && id is not (ShortcutIds.Home or ShortcutIds.Up or ShortcutIds.UpKey or ShortcutIds.Back or ShortcutIds.Forward or ShortcutIds.Refresh))
            return false;
        if (vm.IsBrowseOnly && id is not (ShortcutIds.SelectAll or ShortcutIds.Refresh or ShortcutIds.Up or ShortcutIds.UpKey
            or ShortcutIds.Back or ShortcutIds.Forward or ShortcutIds.Open or ShortcutIds.Preview)) return false;
        return id switch
        {
            ShortcutIds.Copy => vm.CanCopySelection,
            ShortcutIds.Cut => !vm.IsArchiveView && vm.SelectedEntries.Count > 0,
            ShortcutIds.Trash or ShortcutIds.Delete => (!vm.IsArchiveView || vm.CanModifyArchive) && vm.SelectedEntries.Count > 0,
            ShortcutIds.Paste => (!vm.IsArchiveView || vm.CanModifyArchive) && vm.HasPasteableContent,
            ShortcutIds.NewFile or ShortcutIds.NewFolder => vm.CanCreateItems,
            ShortcutIds.Open => vm.SelectedEntries.Count >= 1,
            ShortcutIds.Preview => vm.SelectedEntries.Count == 1,
            ShortcutIds.Rename => (vm.SelectedEntries.Count > 1 && vm.CanBatchRename)
                || (vm.SelectedEntries.Count == 1 && !vm.IsArchiveView),
            ShortcutIds.Info => vm.SelectedEntries.Count == 1,
            ShortcutIds.BatchRename => vm.CanBatchRename,
            ShortcutIds.Back => vm.CanGoBack,
            ShortcutIds.Forward => vm.CanGoForward,
            ShortcutIds.UpKey => !vm.IsArchiveView,
            ShortcutIds.CopyPath => vm.SelectedEntries.Count > 0 || !string.IsNullOrEmpty(vm.CurrentPath),
            ShortcutIds.SelectAll or ShortcutIds.Refresh or ShortcutIds.Home or ShortcutIds.Up or ShortcutIds.PreviewPane => true,
            _ => false
        };
    }

    private bool TryHandleConfiguredFileShortcut(KeyEventArgs e)
    {
        if (e.Handled || Shortcuts.IsRecording || IsTextInputSource(e.Source) || ViewModel == null) return false;
        var requiredScope = ViewModel.IsBrowseOnly ? ShortcutScope.Delivery : ShortcutScope.Browser;
        var definition = Shortcuts.Definitions.FirstOrDefault(d => d.IsEditable
            && d.Id is not (ShortcutIds.FullScreen or ShortcutIds.NextTab or ShortcutIds.PreviousTab
                or ShortcutIds.PageSearch or ShortcutIds.GlobalSearch or ShortcutIds.GitWorkspace
                or ShortcutIds.NewTab or ShortcutIds.CloseTab or ShortcutIds.PathInput or ShortcutIds.Undo)
            && (d.Scope & requiredScope) != 0 && Shortcuts.Matches(d.Id, e));
        if (definition == null) return false;
        if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            var focused = Avalonia.Controls.TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Avalonia.Visual;
            if (focused == null || (!ReferenceEquals(focused, FastList)
                && !Avalonia.VisualTree.VisualExtensions.GetVisualAncestors(focused).Contains(FastList)))
                return false;
        }
        // In archive view, Enter always opens rather than triggering rename.
        if (definition.Id == ShortcutIds.Rename && ViewModel.IsArchiveView && e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            if (ViewModel.SelectedEntries.Count >= 1)
                _ = ViewModel.OpenEntriesAsync(ViewModel.SelectedEntries.ToList());
            return true;
        }
        // Consume matched commands even when unavailable, so they cannot leak into a lower-priority handler.
        e.Handled = true;
        if (!CanExecuteShortcut(definition.Id)) return true;
        DismissContextMenu();
        switch (definition.Id)
        {
            case ShortcutIds.Copy: ViewModel.CopySelected(); break;
            case ShortcutIds.Cut: ViewModel.CutSelected(); break;
            case ShortcutIds.Paste: _ = ViewModel.PasteAsync(); break;
            case ShortcutIds.SelectAll: ViewModel.SelectAll(); break;
            case ShortcutIds.Open: _ = ViewModel.OpenEntriesAsync(ViewModel.SelectedEntries.ToList()); break;
            case ShortcutIds.Preview:
                if (Avalonia.Controls.TopLevel.GetTopLevel(this) is MainWindow mainWindow
                    && ViewModel.SelectedEntries.Count == 1)
                    _ = mainWindow.OpenSuperPreviewForEntryAsync(ViewModel.SelectedEntries[0]);
                else
                    _ = ViewModel.QuickLookSelectedAsync();
                break;
            case ShortcutIds.Rename:
                if (ViewModel.SelectedEntries.Count > 1 && ViewModel.CanBatchRename)
                    ViewModel.RaiseRequestBatchRename();
                else if (ViewModel.SelectedEntries.Count == 1 && !ViewModel.IsArchiveView)
                    ViewModel.RequestRename(ViewModel.SelectedEntries[0]);
                break;
            case ShortcutIds.Refresh: _ = ViewModel.RefreshAsync(); break;
            case ShortcutIds.Info: _ = ViewModel.ShowMetadataAsync(ViewModel.SelectedEntries[0]); break;
            case ShortcutIds.NewFile: _ = ViewModel.CreateNewFileAsync(".txt"); break;
            case ShortcutIds.NewFolder: _ = ViewModel.CreateNewFolderAsync(); break;
            case ShortcutIds.BatchRename: ViewModel.RaiseRequestBatchRename(); break;
            case ShortcutIds.CopyPath: _ = ViewModel.CopyPathAsync(); break;
            case ShortcutIds.Home: ViewModel.GoHome(); break;
            case ShortcutIds.Up:
            case ShortcutIds.UpKey:
                _ = ViewModel.NavigateUpAsync();
                break;
            case ShortcutIds.Back: _ = ViewModel.NavigateBackAsync(); break;
            case ShortcutIds.Forward: _ = ViewModel.NavigateForwardAsync(); break;
            case ShortcutIds.PreviewPane: ViewModel.TogglePreviewPane(); break;
            case ShortcutIds.Trash:
            case ShortcutIds.Delete:
                ViewModel.ShowDeleteConfirmDialog();
                break;
        }
        return true;
    }
}
