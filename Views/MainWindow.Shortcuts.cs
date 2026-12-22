using Avalonia.Controls;
using Avalonia.VisualTree;
using MacExplorer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Views;

public partial class MainWindow
{
    internal override bool IsShortcutAvailable(ShortcutDefinition definition)
    {
        if (IsUpgradeOpen) return definition.Id is "native.quit" or "native.hide" or "native.hide-others";
        if (base.IsShortcutAvailable(definition)) return true;
        var focused = FocusManager?.GetFocusedElement() as Avalonia.Visual;
        var text = IsInsideTextInput(focused);
        if (definition.Id.StartsWith("editor."))
            return IsMarkdownEditorOpen || text && definition.Id is "editor.copy" or "editor.cut" or "editor.paste" or "editor.all" or "editor.undo" or "editor.redo";
        if (IsModalInteractionBlocked || IsMarkdownEditorOpen || _homeFolderTransition != null
            || IsSuperPreviewOpen) return false;
        if (IsGlobalSearchOpen) return definition.Id == ShortcutIds.GlobalSearch;
        if (definition.Id.StartsWith("fixed.git-", StringComparison.Ordinal) || definition.Id == ShortcutIds.GitReload)
            return !text && ActiveWorkspace?.Tab?.FileList.IsGitWorkspacePage == true;
        if (text && Shortcuts.GetBindings(definition.Id).Any(b => Services.Impl.ShortcutService.IsTextEditingGesture(
            new Avalonia.Input.KeyEventArgs { Key = b.Key, KeyModifiers = b.Modifiers }))) return false;
        return definition.Id switch
        {
            ShortcutIds.GlobalSearch or ShortcutIds.NewTab => true,
            ShortcutIds.GitWorkspace or ShortcutIds.PageSearch or ShortcutIds.PathInput => ActiveWorkspace != null,
            ShortcutIds.CloseTab or ShortcutIds.NextTab or ShortcutIds.PreviousTab => _vm?.SelectedTab != null,
            ShortcutIds.Back => !text && _vm?.FileList.CanGoBack == true,
            ShortcutIds.Forward => !text && _vm?.FileList.CanGoForward == true,
            ShortcutIds.Refresh => !text && ActiveWorkspace?.Tab?.FileList is { IsHomePage: false },
            ShortcutIds.Undo => !text && App.Services?.GetService<IFileOperationHistoryService>()?.CanUndo == true,
            "fixed.preview" or "fixed.rename" or "fixed.delete" => !text && ActiveWorkspace?.IsFileListVisible == true
                && _vm?.FileList.SelectedEntries.Count > 0,
            "fixed.up" => !text && ActiveWorkspace?.IsFileListVisible == true,
            _ => !text && ActiveWorkspace?.IsFileListVisible == true
                && ActiveWorkspace.FileListView.CanExecuteShortcut(definition.Id)
        };
    }
}
