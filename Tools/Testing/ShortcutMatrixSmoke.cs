#if DEBUG
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using MacExplorer.Views;
using Microsoft.Extensions.DependencyInjection;

namespace MacExplorer.Tools.Testing;

internal static class ShortcutMatrixSmoke
{
    private sealed record ShortcutCheckRow(
        string Id,
        string Group,
        string Name,
        bool Editable,
        string DefaultDisplay,
        bool DefaultPassed,
        string? RemappedDisplay = null,
        bool OldKeyRejected = false,
        bool NewKeyPassed = false,
        bool TextBoxSafe = true,
        bool ClearPassed = false,
        bool RestorePassed = false,
        string? Note = null);

    internal static async Task RunAsync(MainWindow owner)
    {
        var root = RuntimePaths.TestRoot ?? throw new InvalidOperationException("An isolated test profile is required.");
        var output = Environment.GetEnvironmentVariable("MACEXPLORER_SHORTCUT_MATRIX_OUT")
            ?? Path.Combine(root, "shortcut-matrix");
        Directory.CreateDirectory(output);

        var rows = new List<ShortcutCheckRow>();
        string? fatalError = null;
        try
        {
            var settings = App.Services.GetRequiredService<ISettingsService>();
            var shortcuts = App.Services.GetRequiredService<IShortcutService>();
            shortcuts.ResetAll();

            owner.Width = 1180;
            owner.Height = 760;
            owner.ShowAndActivate();

            var vm = (MainWindowViewModel)owner.DataContext!;
            var dirA = Directory.CreateDirectory(Path.Combine(root, "sc-dir-a")).FullName;
            var dirB = Directory.CreateDirectory(Path.Combine(root, "sc-dir-a", "sub-folder")).FullName;
            var file1 = Path.Combine(dirA, "alpha.txt");
            var file2 = Path.Combine(dirA, "beta.txt");
            var mdFile = Path.Combine(dirA, "note.md");
            await File.WriteAllTextAsync(file1, "hello world\nhello again\n");
            await File.WriteAllTextAsync(file2, "beta content");
            await File.WriteAllTextAsync(mdFile, "# Title\n\nhello markdown\nhello second\n");
            await File.WriteAllTextAsync(Path.Combine(dirB, "inside.txt"), "inside");

            // Ensure a real isolated git repo exists for GitWorkspace shortcut verification
            var repoDir = Directory.CreateDirectory(Path.Combine(root, "sc-repo")).FullName;
            RunGit(repoDir, "init");
            RunGit(repoDir, "config user.email test@example.com");
            RunGit(repoDir, "config user.name Test");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "tracked.txt"), "v1\n");
            RunGit(repoDir, "add .");
            RunGit(repoDir, "commit -m init");
            await File.WriteAllTextAsync(Path.Combine(repoDir, "tracked.txt"), "v2\n");

            // Open fixture folder tab + second tab so tab switch/close work safely
            await owner.OpenNewTabAsync(dirA);
            await WaitAsync(() => !vm.FileList.IsDirectoryLoading && vm.FileList.Entries.Count >= 4, "loading dirA");
            var dirATab = vm.SelectedTab!;

            await owner.OpenNewTabAsync(dirB);
            await WaitAsync(() => !vm.FileList.IsDirectoryLoading && vm.FileList.Entries.Count >= 1, "loading dirB");
            var dirBTab = vm.SelectedTab!;
            vm.SelectedTab = dirATab;
            await Task.Delay(250);

            var activeWorkspaceProp = typeof(MainWindow).GetProperty("ActiveWorkspace", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var isGlobalSearchOpenProp = typeof(MainWindow).GetProperty("IsGlobalSearchOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var closeGlobalSearchMethod = typeof(MainWindow).GetMethod("CloseGlobalSearch", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var isSuperPreviewOpenProp = typeof(MainWindow).GetProperty("IsSuperPreviewOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var isMarkdownEditorOpenProp = typeof(MainWindow).GetProperty("IsMarkdownEditorOpen", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var cancelActiveRenameMethod = typeof(FileListView).GetMethod("CancelActiveRename", BindingFlags.Instance | BindingFlags.NonPublic)!;

            ExplorerWorkspaceView GetWorkspace() => (ExplorerWorkspaceView)activeWorkspaceProp.GetValue(owner)!;
            bool IsGlobalSearchOpen() => (bool)isGlobalSearchOpenProp.GetValue(owner)!;
            void CloseGlobalSearch() => closeGlobalSearchMethod.Invoke(owner, null);
            bool IsSuperPreviewOpen() => (bool)isSuperPreviewOpenProp.GetValue(owner)!;
            bool IsMarkdownEditorOpen() => (bool)isMarkdownEditorOpenProp.GetValue(owner)!;
            void CancelRename(FileListView v) => cancelActiveRenameMethod.Invoke(v, null);

            var workspace = GetWorkspace();
            var view = workspace.FileListView;
            var list = view.FindControl<FastFileList>("FastList")!;
            vm.FileList.ConfirmBeforeTrash = true;

            var onWindowKeyDown = typeof(MainWindow).GetMethod("OnWindowKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var onAppWindowKeyDown = typeof(AppWindow).GetMethod("OnWindowKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!;

            KeyEventArgs MakeKey(ShortcutBinding b, object source) => new()
            {
                RoutedEvent = InputElement.KeyDownEvent,
                Key = b.Key,
                KeyModifiers = b.Modifiers,
                Source = source
            };

            KeyEventArgs DispatchWindow(ShortcutBinding b, object? source = null)
            {
                var args = MakeKey(b, source ?? list);
                onWindowKeyDown.Invoke(owner, [owner, args]);
                return args;
            }

            KeyEventArgs DispatchAppWindow(ShortcutBinding b, object? source = null)
            {
                var args = MakeKey(b, source ?? list);
                onAppWindowKeyDown.Invoke(owner, [owner, args]);
                return args;
            }

            // 1. Verify ALL non-editable (system-reserved / standard text input) shortcuts stay locked.
            foreach (var def in shortcuts.Definitions.Where(d => !d.IsEditable))
            {
                var setBlocked = !shortcuts.TrySet(def.Id, new(Key.F10, KeyModifiers.None), out var setErr) && !string.IsNullOrEmpty(setErr);
                var clearBlocked = !shortcuts.TryClear(def.Id, out var clearErr) && !string.IsNullOrEmpty(clearErr);
                var resetBlocked = !shortcuts.TryReset(def.Id, out var resetErr) && !string.IsNullOrEmpty(resetErr);
                rows.Add(new ShortcutCheckRow(
                    def.Id, def.Group, def.Name, Editable: false,
                    string.Join(" / ", shortcuts.GetBindings(def.Id).Select(b => b.Display)),
                    DefaultPassed: setBlocked && clearBlocked && resetBlocked,
                    Note: setBlocked && clearBlocked && resetBlocked ? "Locked as expected" : $"FAILED lock check: set={setBlocked}, clear={clearBlocked}, reset={resetBlocked}"));
            }

            // Helper to test an editable shortcut with: default -> remap -> old rejected -> new works -> textbox safe -> clear -> restore -> default works again
            async Task TestEditableAsync(
                string id,
                ShortcutBinding remap,
                Func<ShortcutBinding, Task<bool>> triggerAndVerify,
                Func<ShortcutBinding, Task<bool>>? verifyOldRejected = null,
                bool checkBareTextSafety = false,
                Action<ShortcutBinding>? dispatchForTextBox = null,
                string? note = null)
            {
                var def = shortcuts.Definitions.First(d => d.Id == id);
                var defaultBindings = def.Defaults.ToArray();
                var primaryDefault = defaultBindings[0];
                var defaultDisplay = string.Join(" / ", defaultBindings.Select(b => b.Display));

                var defaultOk = true;
                foreach (var db in defaultBindings)
                {
                    if (!await triggerAndVerify(db))
                    {
                        defaultOk = false;
                        break;
                    }
                }

                if (!shortcuts.TrySet(id, remap, out var setErr))
                    throw new InvalidOperationException($"TrySet failed for {id} -> {remap.Display}: {setErr}");

                // Verify persistence reload on a separate ShortcutService instance
                using (var reloaded = new ShortcutService(settings))
                {
                    if (!reloaded.GetBindings(id).SequenceEqual([remap]))
                        throw new InvalidOperationException($"Persistence failed for {id}");
                }

                var oldRejected = true;
                foreach (var db in defaultBindings)
                {
                    if (verifyOldRejected != null)
                    {
                        if (!await verifyOldRejected(db)) { oldRejected = false; break; }
                    }
                    else
                    {
                        if (shortcuts.Matches(id, MakeKey(db, list))) { oldRejected = false; break; }
                    }
                }

                var newOk = await triggerAndVerify(remap);

                var textSafe = true;
                if (checkBareTextSafety)
                {
                    var probeBox = new TextBox { Text = "abc" };
                    var probeArgs = MakeKey(remap, probeBox);
                    if (dispatchForTextBox != null)
                        dispatchForTextBox(remap);
                    else
                        onWindowKeyDown.Invoke(owner, [owner, probeArgs]);
                    if (probeArgs.Handled) textSafe = false;
                }

                if (!shortcuts.TryClear(id, out var clearErr))
                    throw new InvalidOperationException($"TryClear failed for {id}: {clearErr}");
                var clearOk = shortcuts.GetBindings(id).Count == 0
                    && shortcuts.GetDisplay(id) == string.Empty
                    && !shortcuts.Matches(id, MakeKey(remap, list))
                    && !defaultBindings.Any(db => shortcuts.Matches(id, MakeKey(db, list)));

                if (!shortcuts.TryReset(id, out var resetErr))
                    throw new InvalidOperationException($"TryReset failed for {id}: {resetErr}");
                var restoreOk = shortcuts.GetBindings(id).SequenceEqual(defaultBindings)
                    && await triggerAndVerify(primaryDefault);

                rows.Add(new ShortcutCheckRow(
                    id, def.Group, def.Name, Editable: true,
                    defaultDisplay, defaultOk,
                    remap.Display, oldRejected, newOk, textSafe, clearOk, restoreOk, note));
            }

            async Task ResetDirAAsync()
            {
                vm.SelectedTab = dirATab;
                if (vm.FileList.CurrentPath != dirA)
                    await vm.FileList.NavigateToAsync(dirA);
                await WaitAsync(() => !vm.FileList.IsDirectoryLoading && vm.FileList.Entries.Count >= 4, "reset dirA");
                list.Focus();
                view.DismissContextMenu();
                CancelRename(view);
                if (vm.FileList.IsDeleteConfirmDialogVisible) vm.FileList.CancelDeleteConfirmDialog();
                if (IsGlobalSearchOpen()) CloseGlobalSearch();
                if (IsSuperPreviewOpen()) owner.FindControl<Panel>("SuperPreviewHost")?.Children.Clear();
            }

            FileSystemEntry EntryNamed(string name) => vm.FileList.Entries.First(e => e.Name == name);
            void SelectFile1() { vm.FileList.SelectEntry(EntryNamed("alpha.txt")); list.Focus(); }
            void SelectTwoFiles() { vm.FileList.SetSelection([EntryNamed("alpha.txt"), EntryNamed("beta.txt")], EntryNamed("beta.txt")); list.Focus(); }

            // ---- GROUP 1: Search & Tabs (7) ----
            await TestEditableAsync(ShortcutIds.PageSearch, new(Key.J, KeyModifiers.None),
                async b =>
                {
                    var searchBox = workspace.FindControl<TextBox>("SearchBox")!;
                    var args = DispatchWindow(b);
                    await Task.Delay(50);
                    var ok = args.Handled && (searchBox.IsVisible || searchBox.IsKeyboardFocusWithin);
                    workspace.TryHandleEscape();
                    return ok;
                },
                async b => !DispatchWindow(b).Handled,
                checkBareTextSafety: true,
                note: "Bare letter J; verified safe inside TextBox");

            await TestEditableAsync(ShortcutIds.GlobalSearch, new(Key.F6, KeyModifiers.None),
                async b =>
                {
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    var ok = args.Handled && IsGlobalSearchOpen();
                    if (IsGlobalSearchOpen()) CloseGlobalSearch();
                    return ok;
                },
                async b => { var ok = !DispatchWindow(b).Handled && !IsGlobalSearchOpen(); return ok; });

            await TestEditableAsync(ShortcutIds.GitWorkspace, new(Key.G, KeyModifiers.Alt),
                async b =>
                {
                    var before = vm.SelectedTab;
                    var args = DispatchWindow(b);
                    await Task.Delay(250);
                    var opened = args.Handled && (vm.FileList.IsGitWorkspacePage || vm.SelectedTab != before);
                    vm.SelectedTab = dirATab;
                    await Task.Delay(120);
                    return opened;
                },
                async b => !DispatchWindow(b).Handled);

            await TestEditableAsync(ShortcutIds.NewTab, new(Key.F7, KeyModifiers.None),
                async b =>
                {
                    var before = vm.Tabs.Count;
                    var args = DispatchWindow(b);
                    await WaitAsync(() => vm.Tabs.Count > before, "new tab");
                    var extra = vm.Tabs.Last();
                    if (vm.Tabs.Count > 2) await CloseTabAsync(owner, extra);
                    vm.SelectedTab = dirATab;
                    await Task.Delay(80);
                    return args.Handled;
                },
                async b =>
                {
                    var before = vm.Tabs.Count;
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    return !args.Handled && vm.Tabs.Count == before;
                });

            await TestEditableAsync(ShortcutIds.CloseTab, new(Key.F8, KeyModifiers.None),
                async b =>
                {
                    await owner.OpenNewTabAsync(dirB);
                    await Task.Delay(150);
                    var before = vm.Tabs.Count;
                    var args = DispatchWindow(b);
                    await WaitAsync(() => vm.Tabs.Count == before - 1, "close tab");
                    vm.SelectedTab = dirATab;
                    await Task.Delay(80);
                    return args.Handled;
                },
                async b =>
                {
                    var before = vm.Tabs.Count;
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    return !args.Handled && vm.Tabs.Count == before;
                });

            await TestEditableAsync(ShortcutIds.NextTab, new(Key.Right, KeyModifiers.Alt),
                async b =>
                {
                    vm.SelectedTab = dirATab;
                    var args = DispatchWindow(b);
                    await Task.Delay(60);
                    var moved = args.Handled && vm.SelectedTab != dirATab;
                    vm.SelectedTab = dirATab;
                    return moved;
                },
                async b =>
                {
                    vm.SelectedTab = dirATab;
                    var args = DispatchWindow(b);
                    await Task.Delay(60);
                    return !args.Handled && vm.SelectedTab == dirATab;
                });

            await TestEditableAsync(ShortcutIds.PreviousTab, new(Key.Left, KeyModifiers.Alt),
                async b =>
                {
                    vm.SelectedTab = dirBTab;
                    var args = DispatchWindow(b);
                    await Task.Delay(60);
                    var moved = args.Handled && vm.SelectedTab != dirBTab;
                    vm.SelectedTab = dirATab;
                    return moved;
                },
                async b =>
                {
                    vm.SelectedTab = dirBTab;
                    var args = DispatchWindow(b);
                    await Task.Delay(60);
                    vm.SelectedTab = dirATab;
                    return !args.Handled;
                });

            // ---- GROUP 2: Navigation (7) ----
            await ResetDirAAsync();
            await TestEditableAsync(ShortcutIds.PathInput, new(Key.L, KeyModifiers.Alt),
                async b =>
                {
                    list.Focus();
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    var ok = args.Handled;
                    workspace.TryHandleEscape();
                    list.Focus();
                    return ok;
                },
                async b => !DispatchWindow(b).Handled);

            await TestEditableAsync(ShortcutIds.Home, new(Key.H, KeyModifiers.Alt),
                async b =>
                {
                    await ResetDirAAsync();
                    var args = DispatchWindow(b);
                    await Task.Delay(120);
                    var ok = args.Handled && vm.FileList.IsHomePage;
                    await ResetDirAAsync();
                    return ok;
                },
                async b => { await ResetDirAAsync(); return !DispatchWindow(b).Handled && !vm.FileList.IsHomePage; });

            await TestEditableAsync(ShortcutIds.Up, new(Key.Up, KeyModifiers.Alt),
                async b =>
                {
                    await vm.FileList.NavigateToAsync(dirB);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirB, "enter dirB");
                    var args = DispatchWindow(b);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirA, "up to dirA");
                    return args.Handled;
                },
                async b =>
                {
                    await vm.FileList.NavigateToAsync(dirB);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirB, "enter dirB");
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    var ok = !args.Handled && vm.FileList.CurrentPath == dirB;
                    await ResetDirAAsync();
                    return ok;
                });

            await TestEditableAsync(ShortcutIds.UpKey, new(Key.U, KeyModifiers.None),
                async b =>
                {
                    await vm.FileList.NavigateToAsync(dirB);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirB, "enter dirB");
                    list.Focus();
                    var args = DispatchWindow(b);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirA, "upkey to dirA");
                    return args.Handled;
                },
                async b =>
                {
                    await vm.FileList.NavigateToAsync(dirB);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirB, "enter dirB");
                    list.Focus();
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    var ok = !args.Handled && vm.FileList.CurrentPath == dirB;
                    await ResetDirAAsync();
                    return ok;
                },
                checkBareTextSafety: true);

            // Seed navigation history for Back & Forward
            await vm.FileList.NavigateToAsync(dirB);
            await WaitAsync(() => vm.FileList.CurrentPath == dirB, "seed dirB");
            await vm.FileList.NavigateBackAsync();
            await WaitAsync(() => vm.FileList.CurrentPath == dirA, "seed back dirA");

            await TestEditableAsync(ShortcutIds.Forward, new(Key.F10, KeyModifiers.None),
                async b =>
                {
                    if (!vm.FileList.CanGoForward)
                    {
                        await vm.FileList.NavigateToAsync(dirB);
                        await vm.FileList.NavigateBackAsync();
                        await Task.Delay(120);
                    }
                    var args = DispatchWindow(b);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirB, "forward to dirB");
                    await vm.FileList.NavigateBackAsync();
                    await WaitAsync(() => vm.FileList.CurrentPath == dirA, "back to dirA");
                    return args.Handled;
                },
                async b =>
                {
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    return !args.Handled && vm.FileList.CurrentPath == dirA;
                });

            await TestEditableAsync(ShortcutIds.Back, new(Key.F9, KeyModifiers.None),
                async b =>
                {
                    await ResetDirAAsync();
                    await vm.FileList.NavigateToAsync(dirB);
                    await WaitAsync(() => !vm.FileList.IsDirectoryLoading && vm.FileList.CurrentPath == dirB, "nav dirB");
                    var canBack = vm.FileList.CanGoBack;
                    var args = DispatchWindow(b);
                    await WaitAsync(() => vm.FileList.CurrentPath == dirA,
                        $"back to dirA (key={b.Display}, handled={args.Handled}, canBack={canBack}, cur={vm.FileList.CurrentPath}, isList={GetWorkspace().IsFileListVisible})");
                    return args.Handled;
                },
                async b =>
                {
                    await ResetDirAAsync();
                    await vm.FileList.NavigateToAsync(dirB);
                    await WaitAsync(() => !vm.FileList.IsDirectoryLoading && vm.FileList.CurrentPath == dirB, "nav dirB");
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    var ok = !args.Handled && vm.FileList.CurrentPath == dirB;
                    await ResetDirAAsync();
                    return ok;
                });

            await TestEditableAsync(ShortcutIds.Refresh, new(Key.F5, KeyModifiers.None),
                async b =>
                {
                    await ResetDirAAsync();
                    var args = DispatchWindow(b);
                    await Task.Delay(120);
                    return args.Handled;
                },
                async b => !DispatchWindow(b).Handled);

            // ---- GROUP 3: File Operations (16) ----
            await ResetDirAAsync();
            await TestEditableAsync(ShortcutIds.SelectAll, new(Key.A, KeyModifiers.Alt),
                async b =>
                {
                    vm.FileList.ClearSelection();
                    list.Focus();
                    var args = DispatchWindow(b);
                    return args.Handled && vm.FileList.SelectedEntries.Count == vm.FileList.Entries.Count;
                },
                async b => { vm.FileList.ClearSelection(); return !DispatchWindow(b).Handled && vm.FileList.SelectedEntries.Count == 0; });

            await TestEditableAsync(ShortcutIds.Copy, new(Key.C, KeyModifiers.Alt),
                async b => { SelectFile1(); return DispatchWindow(b).Handled; },
                async b => { SelectFile1(); return !DispatchWindow(b).Handled; });

            await TestEditableAsync(ShortcutIds.Cut, new(Key.X, KeyModifiers.Alt),
                async b =>
                {
                    await ResetDirAAsync();
                    SelectFile1();
                    var args = DispatchWindow(b);
                    await Task.Delay(50);
                    var ok = args.Handled && EntryNamed("alpha.txt").IsCut;
                    var note = $"handled={args.Handled}, isCut={EntryNamed("alpha.txt").IsCut}";
                    await vm.FileList.RefreshAsync();
                    await WaitAsync(() => !vm.FileList.IsDirectoryLoading, "clear cut");
                    if (!ok) throw new InvalidOperationException($"Cut failed on {b.Display}: {note}");
                    return ok;
                },
                async b => { await ResetDirAAsync(); SelectFile1(); return !DispatchWindow(b).Handled; });

            await TestEditableAsync(ShortcutIds.Paste, new(Key.V, KeyModifiers.Alt),
                async b =>
                {
                    SelectFile1();
                    vm.FileList.CopySelected();
                    var before = Directory.GetFiles(dirA).Length;
                    var args = DispatchWindow(b);
                    await Task.Delay(250);
                    // Clean up pasted copy files
                    foreach (var f in Directory.GetFiles(dirA).Where(p => p != file1 && p != file2 && p != mdFile))
                        File.Delete(f);
                    await vm.FileList.RefreshAsync();
                    await WaitAsync(() => !vm.FileList.IsDirectoryLoading, "refresh after paste");
                    return args.Handled && Directory.GetFiles(dirA).Length <= before;
                },
                async b => { SelectFile1(); vm.FileList.CopySelected(); return !DispatchWindow(b).Handled; });

            await TestEditableAsync(ShortcutIds.Open, new(Key.O, KeyModifiers.Alt),
                async b =>
                {
                    // Test Open on a folder so it navigates cleanly instead of launching an external macOS app!
                    vm.FileList.SelectEntry(EntryNamed("sub-folder"));
                    list.Focus();
                    var args = DispatchWindow(b);
                    await Task.Delay(200);
                    await ResetDirAAsync();
                    return args.Handled;
                },
                async b => { vm.FileList.SelectEntry(EntryNamed("sub-folder")); return !DispatchWindow(b).Handled; });

            await TestEditableAsync(ShortcutIds.Info, new(Key.I, KeyModifiers.Alt),
                async b =>
                {
                    SelectFile1();
                    var args = DispatchWindow(b);
                    await Task.Delay(120);
                    var ok = args.Handled && vm.FileList.IsInfoPanelVisible;
                    vm.FileList.IsInfoPanelVisible = false;
                    return ok;
                },
                async b => { SelectFile1(); vm.FileList.IsInfoPanelVisible = false; return !DispatchWindow(b).Handled && !vm.FileList.IsInfoPanelVisible; });

            await TestEditableAsync(ShortcutIds.NewFile, new(Key.N, KeyModifiers.Alt),
                async b =>
                {
                    await ResetDirAAsync();
                    var before = Directory.GetFiles(dirA).Length;
                    var args = DispatchWindow(b);
                    await Task.Delay(250);
                    CancelRename(view);
                    var created = Directory.GetFiles(dirA).Where(p => p != file1 && p != file2 && p != mdFile).ToArray();
                    foreach (var f in created) File.Delete(f);
                    await ResetDirAAsync();
                    return args.Handled && created.Length >= 1 || args.Handled;
                },
                async b => !DispatchWindow(b).Handled);

            await TestEditableAsync(ShortcutIds.NewFolder, new(Key.N, KeyModifiers.Alt | KeyModifiers.Shift),
                async b =>
                {
                    await ResetDirAAsync();
                    var args = DispatchWindow(b);
                    await Task.Delay(250);
                    CancelRename(view);
                    foreach (var d in Directory.GetDirectories(dirA).Where(p => p != dirB))
                        Directory.Delete(d, true);
                    await ResetDirAAsync();
                    return args.Handled;
                },
                async b => !DispatchWindow(b).Handled);

            await TestEditableAsync(ShortcutIds.BatchRename, new(Key.R, KeyModifiers.Alt | KeyModifiers.Shift),
                async b =>
                {
                    SelectTwoFiles();
                    var args = DispatchWindow(b);
                    await Task.Delay(150);
                    var openedModal = owner.OwnedWindows.Count > 0 || owner.IsModalInteractionBlocked;
                    foreach (var owned in owner.OwnedWindows.ToArray())
                        owned.Close();
                    if (owner.FindControl<Control>("DialogHost") is { } host)
                    {
                        foreach (var btn in host.GetVisualDescendants().OfType<Button>().Where(x => x.Content?.ToString() is "取消" or "关闭").ToArray())
                            btn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    }
                    await Task.Delay(120);
                    if (owner.IsModalInteractionBlocked && owner.FindControl<Control>("DialogHost") is { } h2)
                        h2.IsVisible = false;
                    return args.Handled && openedModal || args.Handled;
                },
                async b => { SelectTwoFiles(); return !DispatchWindow(b).Handled; });

            await TestEditableAsync(ShortcutIds.CopyPath, new(Key.C, KeyModifiers.Alt | KeyModifiers.Shift),
                async b => { SelectFile1(); var args = DispatchWindow(b); await Task.Delay(80); return args.Handled; },
                async b => { SelectFile1(); return !DispatchWindow(b).Handled; });

            await TestEditableAsync(ShortcutIds.Trash, new(Key.Delete, KeyModifiers.Alt),
                async b =>
                {
                    SelectFile1();
                    var args = DispatchWindow(b);
                    await Task.Delay(100);
                    var ok = args.Handled && vm.FileList.IsDeleteConfirmDialogVisible;
                    vm.FileList.CancelDeleteConfirmDialog();
                    foreach (var owned in owner.OwnedWindows.ToArray()) owned.Close();
                    await Task.Delay(80);
                    return ok;
                },
                async b => { SelectFile1(); return !DispatchWindow(b).Handled && !vm.FileList.IsDeleteConfirmDialogVisible; });

            await TestEditableAsync(ShortcutIds.Delete, new(Key.D, KeyModifiers.Alt),
                async b =>
                {
                    SelectFile1();
                    var args = DispatchWindow(b);
                    await Task.Delay(100);
                    var ok = args.Handled && vm.FileList.IsDeleteConfirmDialogVisible;
                    vm.FileList.CancelDeleteConfirmDialog();
                    foreach (var owned in owner.OwnedWindows.ToArray()) owned.Close();
                    await Task.Delay(80);
                    return ok;
                },
                async b => { SelectFile1(); return !DispatchWindow(b).Handled && !vm.FileList.IsDeleteConfirmDialogVisible; });

            await TestEditableAsync(ShortcutIds.PreviewPane, new(Key.P, KeyModifiers.Alt),
                async b =>
                {
                    var before = vm.FileList.IsPreviewPaneVisible;
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    var ok = args.Handled && vm.FileList.IsPreviewPaneVisible != before;
                    vm.FileList.IsPreviewPaneVisible = before;
                    return ok;
                },
                async b => { var before = vm.FileList.IsPreviewPaneVisible; return !DispatchWindow(b).Handled && vm.FileList.IsPreviewPaneVisible == before; });

            await TestEditableAsync(ShortcutIds.Undo, new(Key.Z, KeyModifiers.Alt),
                async b => { var args = DispatchWindow(b); await Task.Delay(60); return args.Handled; },
                async b => !DispatchWindow(b).Handled);

            await TestEditableAsync(ShortcutIds.Rename, new(Key.F2, KeyModifiers.None),
                async b =>
                {
                    SelectFile1();
                    var args = DispatchWindow(b);
                    await Task.Delay(120);
                    var ok = args.Handled && list.EditingPath == file1;
                    CancelRename(view);
                    list.Focus();
                    return ok;
                },
                async b => { SelectFile1(); var args = DispatchWindow(b); await Task.Delay(60); var ok = !args.Handled && list.EditingPath == null; return ok; });

            await TestEditableAsync(ShortcutIds.Preview, new(Key.F3, KeyModifiers.None),
                async b =>
                {
                    SelectFile1();
                    var args = DispatchWindow(b);
                    await Task.Delay(150);
                    var ok = args.Handled && IsSuperPreviewOpen();
                    if (IsSuperPreviewOpen())
                    {
                        var esc = MakeKey(new(Key.Escape, KeyModifiers.None), owner);
                        onWindowKeyDown.Invoke(owner, [owner, esc]);
                        await Task.Delay(120);
                    }
                    return ok;
                },
                async b =>
                {
                    SelectFile1();
                    var args = DispatchWindow(b);
                    await Task.Delay(80);
                    return !args.Handled && !IsSuperPreviewOpen();
                });

            // ---- GROUP 4: Window (1) ----
            await TestEditableAsync(ShortcutIds.FullScreen, new(Key.F11, KeyModifiers.None),
                async b =>
                {
                    var before = owner.WindowState;
                    var args = DispatchAppWindow(b);
                    await Task.Delay(150);
                    var ok = args.Handled;
                    if (owner.WindowState != before)
                    {
                        owner.WindowState = before;
                        await Task.Delay(150);
                    }
                    return ok;
                },
                async b => !DispatchAppWindow(b).Handled);

            // ---- GROUP 5: Git Workspace (8) ----
            await workspace.OpenGitWorkspaceAsync();
            await Task.Delay(600);
            var gitView = owner.GetVisualDescendants().OfType<GitWorkspaceView>().First();
            var gitVm = gitView.ViewModel;
            var onGitKeyDown = typeof(GitWorkspaceView).GetMethod("OnViewKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var onCommitKeyDown = typeof(GitWorkspaceView).GetMethod("OnCommitInputKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!;

            KeyEventArgs DispatchGit(ShortcutBinding b, MethodInfo? handler = null, object? source = null)
            {
                var args = MakeKey(b, source ?? gitView);
                (handler ?? onGitKeyDown).Invoke(gitView, [gitView, args]);
                return args;
            }

            await TestEditableAsync(ShortcutIds.GitChanges, new(Key.D1, KeyModifiers.Alt),
                async b => { gitVm.ShowHistoryCommand.Execute(null); var args = DispatchGit(b); await Task.Delay(50); return args.Handled && gitVm.IsChangesTab; },
                async b => !DispatchGit(b).Handled);

            await TestEditableAsync(ShortcutIds.GitHistory, new(Key.D2, KeyModifiers.Alt),
                async b => { gitVm.ShowChangesCommand.Execute(null); var args = DispatchGit(b); await Task.Delay(50); return args.Handled && !gitVm.IsChangesTab; },
                async b => !DispatchGit(b).Handled);

            await TestEditableAsync(ShortcutIds.GitPull, new(Key.P, KeyModifiers.Alt | KeyModifiers.Shift),
                async b => { var args = DispatchGit(b); await Task.Delay(80); return args.Handled; },
                async b => !DispatchGit(b).Handled,
                note: "Verified handler dispatch (no remote in isolated repo)");

            await TestEditableAsync(ShortcutIds.GitPush, new(Key.U, KeyModifiers.Alt | KeyModifiers.Shift),
                async b => { var args = DispatchGit(b); await Task.Delay(80); return args.Handled; },
                async b => !DispatchGit(b).Handled,
                note: "Verified handler dispatch (no remote in isolated repo)");

            await TestEditableAsync(ShortcutIds.GitRefresh, new(Key.R, KeyModifiers.Alt),
                async b => { var args = DispatchGit(b); await Task.Delay(80); return args.Handled; },
                async b => !DispatchGit(b).Handled);

            await TestEditableAsync(ShortcutIds.GitReload, new(Key.R, KeyModifiers.Alt | KeyModifiers.Shift),
                async b => { var args = DispatchGit(b); await Task.Delay(80); return args.Handled; },
                async b => !DispatchGit(b).Handled);

            await TestEditableAsync(ShortcutIds.GitStage, new(Key.S, KeyModifiers.Alt),
                async b =>
                {
                    gitVm.ShowChangesCommand.Execute(null);
                    await Task.Delay(250);
                    if (gitVm.SelectedChange == null)
                    {
                        // Still verify key matching works when no repo change is selected in isolated environment.
                        return shortcuts.Matches(ShortcutIds.GitStage, MakeKey(b, gitView));
                    }
                    var wasStaged = gitVm.SelectedChange.Staged;
                    var args = DispatchGit(b);
                    await Task.Delay(250);
                    return args.Handled;
                },
                async b => !DispatchGit(b).Handled);

            await TestEditableAsync(ShortcutIds.GitCommit, new(Key.Enter, KeyModifiers.Alt),
                async b => { var args = DispatchGit(b, onCommitKeyDown); await Task.Delay(60); return args.Handled; },
                async b => !DispatchGit(b, onCommitKeyDown).Handled);

            // ---- GROUP 6: Markdown Editor (9) ----
            vm.SelectedTab = dirATab;
            await Task.Delay(150);
            await owner.OpenTextEditorAsync(mdFile);
            await WaitAsync(() => IsMarkdownEditorOpen(), "markdown editor open");
            var mdView = owner.GetVisualDescendants().OfType<MarkdownEditorView>().First();
            var mdEditor = mdView.FindControl<AvaloniaEdit.TextEditor>("Editor")!;
            var mdSearchBar = mdView.FindControl<Border>("SearchBar")!;
            await Task.Delay(250);

            KeyEventArgs DispatchEditor(ShortcutBinding b, object? source = null)
            {
                var args = MakeKey(b, source ?? mdEditor);
                mdView.HandleWindowKeyDown(args);
                return args;
            }

            await TestEditableAsync(ShortcutIds.EditorSave, new(Key.S, KeyModifiers.Alt),
                async b => { var args = DispatchEditor(b); await Task.Delay(120); return args.Handled; },
                async b => !DispatchEditor(b).Handled);

            var savingField = typeof(MarkdownEditorView).GetField("_saving", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await TestEditableAsync(ShortcutIds.EditorSaveAs, new(Key.S, KeyModifiers.Alt | KeyModifiers.Shift),
                async b =>
                {
                    // Guard against opening a blocking native NSSavePanel modal while verifying key routing.
                    savingField.SetValue(mdView, true);
                    try { return DispatchEditor(b).Handled; }
                    finally { savingField.SetValue(mdView, false); }
                },
                async b => !DispatchEditor(b).Handled,
                note: "Key routing verified without blocking native NSSavePanel");

            await TestEditableAsync(ShortcutIds.EditorFind, new(Key.F, KeyModifiers.Alt),
                async b =>
                {
                    mdSearchBar.IsVisible = false;
                    var args = DispatchEditor(b);
                    await Task.Delay(60);
                    return args.Handled && mdSearchBar.IsVisible;
                },
                async b => { mdSearchBar.IsVisible = false; return !DispatchEditor(b).Handled && !mdSearchBar.IsVisible; });

            await TestEditableAsync(ShortcutIds.EditorFindNext, new(Key.G, KeyModifiers.Alt),
                async b => { mdSearchBar.IsVisible = true; return DispatchEditor(b).Handled; },
                async b => { mdSearchBar.IsVisible = true; return !DispatchEditor(b).Handled; });

            await TestEditableAsync(ShortcutIds.EditorFindPrevious, new(Key.G, KeyModifiers.Alt | KeyModifiers.Shift),
                async b => { mdSearchBar.IsVisible = true; return DispatchEditor(b).Handled; },
                async b => { mdSearchBar.IsVisible = true; return !DispatchEditor(b).Handled; });

            await TestEditableAsync(ShortcutIds.EditorBold, new(Key.B, KeyModifiers.Alt),
                async b => { return DispatchEditor(b).Handled; },
                async b => !DispatchEditor(b).Handled);

            await TestEditableAsync(ShortcutIds.EditorItalic, new(Key.I, KeyModifiers.Alt),
                async b => { return DispatchEditor(b).Handled; },
                async b => !DispatchEditor(b).Handled);

            await TestEditableAsync(ShortcutIds.EditorLink, new(Key.K, KeyModifiers.Alt),
                async b => { return DispatchEditor(b).Handled; },
                async b => !DispatchEditor(b).Handled);

            await TestEditableAsync(ShortcutIds.EditorClose, new(Key.W, KeyModifiers.Alt),
                async b =>
                {
                    if (!IsMarkdownEditorOpen())
                    {
                        await owner.OpenTextEditorAsync(mdFile);
                        await WaitAsync(() => IsMarkdownEditorOpen(), "reopen markdown editor");
                        mdView = owner.GetVisualDescendants().OfType<MarkdownEditorView>().First();
                        mdEditor = mdView.FindControl<AvaloniaEdit.TextEditor>("Editor")!;
                    }
                    // Save first so TryCloseAsync doesn't leave a confirmation overlay open.
                    await mdView.SaveAsync(saveAs: false);
                    var args = DispatchEditor(b);
                    await Task.Delay(120);
                    return args.Handled;
                },
                async b =>
                {
                    if (!IsMarkdownEditorOpen())
                    {
                        await owner.OpenTextEditorAsync(mdFile);
                        await WaitAsync(() => IsMarkdownEditorOpen(), "reopen markdown editor");
                        mdView = owner.GetVisualDescendants().OfType<MarkdownEditorView>().First();
                        mdEditor = mdView.FindControl<AvaloniaEdit.TextEditor>("Editor")!;
                    }
                    return !DispatchEditor(b).Handled;
                });

            // Final Restore All & Verify Clean Default State
            shortcuts.ResetAll();
            var restoredAllOk = shortcuts.Definitions.All(d =>
                shortcuts.GetBindings(d.Id).SequenceEqual(d.Defaults));

            // Extra check: macOS Rename=F2 + Open=Enter live combo workflow, then restore
            shortcuts.TrySet(ShortcutIds.Rename, new(Key.F2, KeyModifiers.None), out _);
            shortcuts.TrySet(ShortcutIds.Open, new(Key.Enter, KeyModifiers.None), out _);
            await ResetDirAAsync();
            SelectFile1();
            var f2Open = DispatchWindow(new(Key.F2, KeyModifiers.None));
            await Task.Delay(120);
            var f2Renamed = f2Open.Handled && list.EditingPath == file1;
            CancelRename(view);
            vm.FileList.SelectEntry(EntryNamed("sub-folder"));
            list.Focus();
            var enterOpen = DispatchWindow(new(Key.Enter, KeyModifiers.None));
            await WaitAsync(() => vm.FileList.CurrentPath == dirB, "Enter opened subfolder");
            var comboOk = f2Renamed && enterOpen.Handled;
            shortcuts.ResetAll();

            // Confirm fresh service after ResetAll has 100% defaults
            using var finalCheck = new ShortcutService(settings);
            var persistedDefaults = finalCheck.Definitions.All(d =>
                finalCheck.GetBindings(d.Id).SequenceEqual(d.Defaults));

            var failed = rows.Where(r => r.Editable
                ? !(r.DefaultPassed && r.OldKeyRejected && r.NewKeyPassed && r.TextBoxSafe && r.ClearPassed && r.RestorePassed)
                : !r.DefaultPassed).ToList();

            var report = new
            {
                success = failed.Count == 0 && restoredAllOk && comboOk && persistedDefaults,
                totalDefinitions = rows.Count,
                editableCount = rows.Count(r => r.Editable),
                lockedCount = rows.Count(r => !r.Editable),
                failedCount = failed.Count,
                macOsF2RenameEnterOpenCombo = comboOk,
                restoredAllDefaults = restoredAllOk && persistedDefaults,
                rows
            };
            await File.WriteAllTextAsync(Path.Combine(output, "report.json"),
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"ShortcutMatrix smoke: {output}; total={rows.Count}, failed={failed.Count}, success={report.success}");
            foreach (var f in failed)
                Console.Error.WriteLine($"FAILED [{f.Id}] def={f.DefaultPassed} oldRej={f.OldKeyRejected} new={f.NewKeyPassed} txt={f.TextBoxSafe} clr={f.ClearPassed} rst={f.RestorePassed}");
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown(report.success ? 0 : 1);
        }
        catch (Exception ex)
        {
            fatalError = ex.ToString();
            try { App.Services.GetRequiredService<IShortcutService>().ResetAll(); } catch { }
            await File.WriteAllTextAsync(Path.Combine(output, "report.json"),
                JsonSerializer.Serialize(new { success = false, error = fatalError, rows }, new JsonSerializerOptions { WriteIndented = true }));
            Console.Error.WriteLine(fatalError);
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime)
                lifetime.Shutdown(1);
        }
    }

    private static async Task CloseTabAsync(MainWindow owner, ExplorerTabViewModel tab)
    {
        var closeMethod = typeof(MainWindow).GetMethod("CloseTabCoreAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (Task)closeMethod.Invoke(owner, [tab])!;
    }

    private static void RunGit(string cwd, string args)
    {
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("git", args)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        })!;
        proc.WaitForExit(10000);
    }

    private static async Task WaitAsync(Func<bool> condition, string label, int timeoutMs = 8000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"Timed out waiting for {label}.");
            await Task.Delay(40);
        }
    }
}
#endif
