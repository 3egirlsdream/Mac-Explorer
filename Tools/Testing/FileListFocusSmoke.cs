#if DEBUG
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Copilot;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using MacExplorer.Views.Dialogs;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Tools.Testing;

internal static class FileListFocusSmoke
{
    private const nuint Shift = 1 << 17;
    private const nuint ControlModifier = 1 << 18;
    private const nuint Command = 1 << 20;

    internal static async Task RunAsync(MainWindow window, string fixtures, List<object> results)
    {
        var directory = Directory.CreateDirectory(Path.Combine(fixtures, "keyboard-return")).FullName;
        await File.WriteAllTextAsync(Path.Combine(directory, "alpha.txt"), "alpha");
        await File.WriteAllTextAsync(Path.Combine(directory, "beta.txt"), "beta");
        var model = (MainWindowViewModel)window.DataContext!;
        var tab = model.SelectedTab!;
        var vm = tab.FileList;
        await vm.NavigateToAsync(directory);
        vm.SetViewMode(ViewMode.List);
        var view = window.GetVisualDescendants().OfType<FileListView>()
            .Single(candidate => candidate.IsEffectivelyVisible && ReferenceEquals(candidate.DataContext, vm));
        var list = view.FindControl<FastFileList>("FastList")!;
        await WaitAsync(() => list.Rows.Count == 2, "loading the fixture");
        var first = list.Rows[0];
        var second = list.Rows[1];
        SelectFirst();

        await VerifyAsync("initial native keyboard");

        vm.ConfirmBeforeTrash = true;
        foreach (var (mode, code, text, modifiers, name) in new (ViewMode, ushort, string, nuint, string)[]
        {
            (ViewMode.List, 117, "\uf728", 0, "Del in list view"),
            (ViewMode.Grid, 117, "\uf728", 0, "Del in icon view"),
            (ViewMode.Tree, 117, "\uf728", 0, "Del in tree view"),
            (ViewMode.List, 51, "\u007f", Command, "Cmd+Delete in list view")
        })
        {
            vm.SetViewMode(mode);
            SelectFirst();
            SendKey(window, code, text, modifiers);
            await CancelDeleteAsync(name);
        }

        SelectFirst();
        SendKey(window, 117, "\uf728");
        await CancelDeleteAsync("Del after losing the native responder", resetNativeResponder: true);

        SelectFirst();
        var toolbar = view.FindAncestorOfType<ExplorerWorkspaceView>()!.GetVisualDescendants().OfType<FinderToolbar>()
            .Single(control => control.IsEffectivelyVisible);
        Click(toolbar.FindControl<Button>("DeleteButton")!);
        await CancelDeleteAsync("toolbar Delete");

        SelectFirst();
        var openMenu = typeof(FileListView).GetMethod("ShowMenuAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var menuField = typeof(FileListView).GetField("_openMenu", BindingFlags.NonPublic | BindingFlags.Instance)!;
        await (Task)openMenu.Invoke(view, [list, first])!;
        var deleteMenu = (ContextMenu)menuField.GetValue(view)!;
        var deleteAction = deleteMenu.GetVisualDescendants().OfType<Button>()
            .Single(button => button.Tag is ContextMenuAction { ShortcutId: ShortcutIds.Trash });
        Click(deleteAction);
        await CancelDeleteAsync("context menu Delete");

        SelectFirst();
        if (!view.FindControl<Button>("NameSortButton")!.Focus())
            throw new InvalidOperationException("The progress window fixture could not start with focus on the toolbar.");
        var display = new FileOperationDisplay(FileOperationPresentation.Copy) { Preparing = false, TotalItems = 2, DoneItems = 1 };
        var request = new FileTaskRequest(BackgroundTaskKind.Copy, "", [first.FullPath], directory) { Operation = display };
        var task = new BackgroundTaskInfo { Request = request, Kind = BackgroundTaskKind.Copy, CurrentFile = first.Name };
        var progress = new FileOperationWindow(App.Services.GetRequiredService<IBackgroundTaskManager>(), task);
        progress.Show(window);
        await WaitAsync(() => progress.IsActive, "activating the progress window");
        progress.DismissAndClose();
        await VerifyAsync("file operation progress");

        SelectFirst();
        SendKey(window, 40, "k", Command);
        var global = window.FindControl<Border>("GlobalSearchOverlay")!;
        await WaitAsync(() => global.IsVisible, "opening Cmd+K search");
        SendKey(window, 53, "\u001b");
        await WaitAsync(() => !global.IsVisible, "closing Cmd+K search");
        await VerifyAsync("Cmd+K search");

        SelectFirst();
        SendKey(window, 3, "f", Command);
        var workspace = view.FindAncestorOfType<ExplorerWorkspaceView>()!;
        var pageSearch = workspace.FindControl<TextBox>("SearchBox")!;
        await WaitAsync(() => pageSearch.IsKeyboardFocusWithin, "opening page search");
        SendKey(window, 53, "\u001b");
        await VerifyAsync("page search");

        SelectFirst();
        await window.OpenTextEditorAsync(first.FullPath);
        SendKey(window, 53, "\u001b");
        await WaitAsync(() => !window.GetVisualDescendants().OfType<MarkdownEditorView>().Any(), "closing the editor");
        await VerifyAsync("text editor");

        SelectFirst();
        SendKey(window, 49, " ");
        var preview = window.FindControl<SuperPreviewView>("SuperPreviewControl")!;
        await WaitAsync(() => preview.IsVisible, "opening Space preview");
        SendKey(window, 53, "\u001b");
        await WaitAsync(() => !preview.IsVisible, "closing Space preview");
        await VerifyAsync("Space preview");

        SelectFirst();
        await (Task)openMenu.Invoke(view, [list, first])!;
        var menu = (ContextMenu)menuField.GetValue(view)!;
        await WaitAsync(() => menu.IsOpen, "opening the context menu");
        SendKey(TopLevel.GetTopLevel(menu) ?? window, 53, "\u001b");
        await WaitAsync(() => !menu.IsOpen, "closing the context menu");
        await VerifyAsync("context menu");

        foreach (var (buttonName, popupName) in new[] { ("NameFilterButton", "ColumnFilterPopup"), ("ListColumnsButton", "ColumnVisibilityPopup") })
        {
            SelectFirst();
            Click(view.FindControl<Button>(buttonName)!);
            var popup = view.FindControl<Avalonia.Controls.Primitives.Popup>(popupName)!;
            await WaitAsync(() => popup.IsOpen, $"opening {popupName}");
            SendKey(TopLevel.GetTopLevel(popup.Child!) ?? window, 53, "\u001b");
            await WaitAsync(() => !popup.IsOpen, $"closing {popupName}");
            await VerifyAsync(popupName);
        }

        SelectFirst();
        App.Services.GetRequiredService<ISettingsService>().Set(CopilotSettings.EnabledKey, true);
        Click(window.FindControl<Button>("CopilotStatusButton")!);
        var copilot = window.FindControl<Control>("CopilotPanel")!;
        await WaitAsync(() => copilot.IsVisible, "opening Copilot");
        var closeCopilot = copilot.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("copilot-close"));
        closeCopilot.Focus();
        SendKey(window, 36, "\r");
        await WaitAsync(() => !copilot.IsVisible, "closing Copilot with Return");
        await VerifyAsync("Copilot");

        SelectFirst();
        SendKey(window, 17, "t", Command);
        await WaitAsync(() => !ReferenceEquals(model.SelectedTab, tab), "opening another tab");
        SendKey(window, 48, "\t", ControlModifier | Shift);
        await WaitAsync(() => ReferenceEquals(model.SelectedTab, tab), "returning with Control+Shift+Tab");
        await VerifyAsync("returning to a tab");

        SendKey(window, 36, "\r");
        await WaitAsync(() => view.GetVisualDescendants().OfType<TextBox>().Any(box => box.Classes.Contains("inline-rename-editor")),
            "starting rename with Return");
        SendKey(window, 53, "\u001b");
        await WaitAsync(() => list.IsKeyboardFocusWithin, "cancelling rename");
        results.Add(new { name = "file-list-focus", returnedFrom = "Return and Escape in the file list" });

        // Exercise confirmation without putting anything into the system Trash.
        var zipPath = Path.Combine(directory, "delete-confirmation.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            zip.CreateEntry("delete.txt");
            zip.CreateEntry("keep.txt");
        }
        await vm.OpenEntryAsync(new FileSystemEntry { Name = Path.GetFileName(zipPath), FullPath = zipPath });
        await WaitAsync(() => vm.CanModifyArchive && list.Rows.Any(entry => entry.Name == "delete.txt"), "opening the editable ZIP fixture");
        vm.SelectEntry(list.Rows.Single(entry => entry.Name == "delete.txt"));
        view.TryFocusFileItems();
        SendKey(window, 117, "\uf728");
        var zipConfirmation = await WaitForDeleteConfirmationAsync("Del in an editable ZIP");
        ResetNativeResponder(zipConfirmation);
        SendKey(zipConfirmation, 36, "\r");
        await WaitAsync(() => !zipConfirmation.IsVisible && !vm.IsDeleteConfirmDialogVisible
            && vm.Entries.Count == 1 && vm.Entries[0].Name == "keep.txt", "confirming Del with Return in the editable ZIP");
        using (var zip = ZipFile.OpenRead(zipPath))
            if (zip.GetEntry("delete.txt") != null || zip.GetEntry("keep.txt") == null)
                throw new InvalidOperationException("Return did not remove exactly the selected ZIP entry.");
        results.Add(new { name = "file-list-focus", returnedFrom = "Del in editable ZIP -> Return after losing the native responder" });
        await vm.NavigateToAsync(directory);

        async Task CancelDeleteAsync(string trigger, bool resetNativeResponder = false)
        {
            var confirmation = await WaitForDeleteConfirmationAsync(trigger);
            if (resetNativeResponder) ResetNativeResponder(confirmation);
            SendKey(confirmation, 53, "\u001b");
            await WaitAsync(() => !confirmation.IsVisible && !vm.IsDeleteConfirmDialogVisible, $"cancelling {trigger} with Escape");
            if (!File.Exists(first.FullPath)) throw new InvalidOperationException($"{trigger} removed the file after Escape.");
            await VerifyAsync($"{trigger} -> Escape");
        }

        async Task<ConfirmDialog> WaitForDeleteConfirmationAsync(string trigger)
        {
            ConfirmDialog? dialog = null;
            await WaitAsync(() => (dialog = window.OwnedWindows.OfType<ConfirmDialog>().SingleOrDefault())?.IsActive == true,
                $"opening delete confirmation from {trigger}");
            return dialog!;
        }

        void SelectFirst()
        {
            vm.SelectEntry(first);
            view.TryFocusFileItems();
        }

        async Task VerifyAsync(string path)
        {
            await WaitAsync(() => window.IsActive && list.IsKeyboardFocusWithin, $"returning focus after {path}");
            if (vm.SelectedEntries.Count != 1 || vm.SelectedEntries[0].FullPath != first.FullPath || !first.IsSelected)
                throw new InvalidOperationException($"{path} changed the selected file before any new keyboard input.");
            if (vm.ViewMode == ViewMode.Grid) SendKey(window, 124, "\uf703");
            else SendKey(window, 125, "\uf701");
            await WaitAsync(() => vm.SelectedEntries.Count == 1 && vm.SelectedEntries[0].FullPath == second.FullPath,
                $"moving selection with a native arrow key after {path}");
            results.Add(new { name = "file-list-focus", returnedFrom = path });
        }
    }

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void ResetNativeResponder(Window window)
    {
        var native = (IMacOSTopLevelPlatformHandle)window.TryGetPlatformHandle()!;
        var selector = RegisterSelector("makeFirstResponder:");
        if (!MakeFirstResponder(native.NSWindow, selector, IntPtr.Zero))
            throw new InvalidOperationException("Could not reproduce the window losing its native keyboard responder.");
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
    private static extern IntPtr RegisterSelector(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool MakeFirstResponder(IntPtr window, IntPtr selector, IntPtr responder);

    private static void SendKey(TopLevel window, ushort code, string text, nuint modifiers = 0)
    {
        var native = (IMacOSTopLevelPlatformHandle)window.TryGetPlatformHandle()!;
        VideoPreviewSmoke.SendNativeKeyDown(native.NSWindow, code, text, queue: true, modifiers: modifiers);
    }

    private static async Task WaitAsync(Func<bool> condition, string action)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            if (timer.Elapsed > TimeSpan.FromSeconds(4)) throw new TimeoutException($"Timed out {action}.");
            await Task.Delay(20);
        }
    }
}
#endif
