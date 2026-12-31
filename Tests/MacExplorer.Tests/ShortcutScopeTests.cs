using System;
using System.Collections.Generic;
using Avalonia.Input;
using MacExplorer.AwAUI.Services;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;
using AwKeyModifiers = global::AwAUI.Platform.KeyModifiers;

namespace MacExplorer.AwAUI.Tests;

public sealed class ShortcutScopeTests
{
    private static AwKeyModifiers PrimaryAw => OperatingSystem.IsMacOS() ? AwKeyModifiers.Meta : AwKeyModifiers.Control;
    private static KeyModifiers PrimaryAv => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    private static (ShortcutCallbacks Callbacks, List<string> Fired) CreateRecorder(
        bool isFilePage = true,
        bool isOverlayOpen = false,
        Func<string, bool>? canExecuteFileShortcut = null,
        bool wireSetViewMode = true)
    {
        var fired = new List<string>();
        var cb = new ShortcutCallbacks
        {
            IsFilePage = isFilePage,
            IsOverlayOpen = isOverlayOpen,
            CanExecuteFileShortcut = canExecuteFileShortcut,
            PageSearch = () => fired.Add(ShortcutIds.PageSearch),
            GlobalSearch = () => fired.Add(ShortcutIds.GlobalSearch),
            GitWorkspace = () => fired.Add(ShortcutIds.GitWorkspace),
            NewTab = () => fired.Add(ShortcutIds.NewTab),
            CloseTab = () => fired.Add(ShortcutIds.CloseTab),
            NextTab = () => fired.Add(ShortcutIds.NextTab),
            PreviousTab = () => fired.Add(ShortcutIds.PreviousTab),
            SelectTabByNumber = n => fired.Add($"tab:{n}"),
            PathInput = () => fired.Add(ShortcutIds.PathInput),
            Home = () => fired.Add(ShortcutIds.Home),
            Up = () => fired.Add(ShortcutIds.Up),
            Back = () => fired.Add(ShortcutIds.Back),
            Forward = () => fired.Add(ShortcutIds.Forward),
            Refresh = () => fired.Add(ShortcutIds.Refresh),
            Copy = () => fired.Add(ShortcutIds.Copy),
            Cut = () => fired.Add(ShortcutIds.Cut),
            Paste = () => fired.Add(ShortcutIds.Paste),
            Duplicate = () => fired.Add("duplicate"),
            Rename = () => fired.Add(ShortcutIds.Rename),
            Delete = () => fired.Add(ShortcutIds.Delete),
            SelectAll = () => fired.Add(ShortcutIds.SelectAll),
            Undo = () => fired.Add(ShortcutIds.Undo),
            Open = () => fired.Add(ShortcutIds.Open),
            NewFolder = () => fired.Add(ShortcutIds.NewFolder),
            NewFile = () => fired.Add(ShortcutIds.NewFile),
            CopyPath = () => fired.Add(ShortcutIds.CopyPath),
            BatchRename = () => fired.Add(ShortcutIds.BatchRename),
            QuickPreview = () => fired.Add(ShortcutIds.Preview),
            TogglePreviewPane = () => fired.Add(ShortcutIds.PreviewPane),
            ToggleInfoPanel = () => fired.Add(ShortcutIds.Info),
            OpenSettings = () => fired.Add("settings"),
            SetViewMode = wireSetViewMode ? mode => fired.Add($"view:{mode}") : null,
            ToggleSidebar = () => fired.Add("sidebar"),
            DismissModal = () =>
            {
                if (!isOverlayOpen) return false;
                fired.Add("escape:modal");
                return true;
            },
            ClearSearch = () =>
            {
                fired.Add("escape:search");
                return true;
            }
        };
        return (cb, fired);
    }

    [Fact]
    public void NonFilePage_BlocksBackgroundFileShortcutsAndDoesNotConsume()
    {
        using var service = new ShortcutService(null);
        var dispatcher = new ShortcutDispatcher(service);
        var (cb, fired) = CreateRecorder(isFilePage: false);

        // Destructive & file-list-only operations must not leak behind Git / Settings / Home / custom pages.
        Assert.False(dispatcher.HandleKeyDown("Delete", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("Backspace", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("v", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("c", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("x", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("a", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("z", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("d", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown(OperatingSystem.IsMacOS() ? "Enter" : "F2", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("Space", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("r", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("F5", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("r", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.False(dispatcher.HandleKeyDown("p", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.False(dispatcher.HandleKeyDown("n", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("n", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.False(dispatcher.HandleKeyDown("i", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("Backspace", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("1", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("2", PrimaryAw, false, cb));

        Assert.Empty(fired);
    }

    [Fact]
    public void NonFilePage_KeepsGlobalAndHistoryShortcutsActive()
    {
        using var service = new ShortcutService(null);
        var dispatcher = new ShortcutDispatcher(service);
        var state = new FileShortcutState(
            IsDirectoryLoading: false,
            IsBrowseOnly: false,
            IsArchiveView: false,
            CanCopySelection: true,
            CanModifyArchive: false,
            HasPasteableContent: true,
            CanCreateItems: true,
            CanBatchRename: true,
            CanGoBack: true,
            CanGoForward: false,
            SelectedCount: 1,
            CurrentPath: "/tmp");
        var (cb, fired) = CreateRecorder(
            isFilePage: false,
            canExecuteFileShortcut: id => FileShortcutPolicy.CanExecute(state, id));

        Assert.True(dispatcher.HandleKeyDown("k", PrimaryAw, false, cb));
        Assert.True(dispatcher.HandleKeyDown("t", PrimaryAw, false, cb));
        Assert.True(dispatcher.HandleKeyDown("w", PrimaryAw, false, cb));
        Assert.True(dispatcher.HandleKeyDown("l", PrimaryAw, false, cb));
        Assert.True(dispatcher.HandleKeyDown(",", PrimaryAw, false, cb));
        Assert.True(dispatcher.HandleKeyDown("h", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.True(dispatcher.HandleKeyDown("s", PrimaryAw | AwKeyModifiers.Alt, false, cb));
        Assert.True(dispatcher.HandleKeyDown("1", AwKeyModifiers.Alt, false, cb));
        Assert.True(dispatcher.HandleKeyDown("6", PrimaryAw, false, cb));

        // Back is available (CanGoBack == true), Forward is blocked (CanGoForward == false).
        Assert.True(dispatcher.HandleKeyDown("[", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("]", PrimaryAw, false, cb));

        Assert.Equal(
            new[]
            {
                ShortcutIds.GlobalSearch,
                ShortcutIds.NewTab,
                ShortcutIds.CloseTab,
                ShortcutIds.PathInput,
                "settings",
                ShortcutIds.Home,
                "sidebar",
                "tab:1",
                "tab:6",
                ShortcutIds.Back
            },
            fired);
    }

    [Fact]
    public void OverlayOpen_BlocksFileAndShellShortcuts_ButAllowsEscapeCascade()
    {
        using var service = new ShortcutService(null);
        var dispatcher = new ShortcutDispatcher(service);
        var (cb, fired) = CreateRecorder(isFilePage: true, isOverlayOpen: true);

        Assert.False(dispatcher.HandleKeyDown("Delete", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("Backspace", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("v", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("c", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("Enter", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("Space", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("k", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("t", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("w", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown(",", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("1", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("F5", AwKeyModifiers.None, false, cb));
        Assert.Empty(fired);

        Assert.True(dispatcher.HandleKeyDown("Escape", AwKeyModifiers.None, false, cb));
        Assert.Equal(new[] { "escape:modal" }, fired);
    }

    [Fact]
    public void CanExecuteFileCommand_NullViewModel_ReturnsFalse()
    {
        Assert.False(ShortcutDispatcher.CanExecuteFileCommand(null!, ShortcutIds.Copy));
        Assert.False(ShortcutDispatcher.CanExecuteFileCommand(null!, ShortcutIds.SelectAll));
    }

    [Fact]
    public void FilePolicy_MultiSelect_AllowsBatchRenameAndOpen_BlocksSingleOnlyActions()
    {
        var withBatch = new FileShortcutState(
            IsDirectoryLoading: false,
            IsBrowseOnly: false,
            IsArchiveView: false,
            CanCopySelection: true,
            CanModifyArchive: false,
            HasPasteableContent: false,
            CanCreateItems: true,
            CanBatchRename: true,
            CanGoBack: false,
            CanGoForward: false,
            SelectedCount: 3,
            CurrentPath: "/work");

        Assert.True(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Copy));
        Assert.True(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Cut));
        Assert.True(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Delete));
        Assert.True(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Trash));
        Assert.True(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Open));
        Assert.True(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Rename));
        Assert.True(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.BatchRename));
        Assert.False(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Preview));
        Assert.False(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Info));
        Assert.False(FileShortcutPolicy.CanExecute(withBatch, ShortcutIds.Paste));

        var withoutBatch = withBatch with { CanBatchRename = false };
        Assert.False(FileShortcutPolicy.CanExecute(withoutBatch, ShortcutIds.Rename));
        Assert.False(FileShortcutPolicy.CanExecute(withoutBatch, ShortcutIds.BatchRename));

        // Verify dispatch honors multi-select guards on file page.
        using var service = new ShortcutService(null);
        var dispatcher = new ShortcutDispatcher(service);
        var (cb, fired) = CreateRecorder(
            isFilePage: true,
            canExecuteFileShortcut: id => FileShortcutPolicy.CanExecute(withBatch, id));

        Assert.False(dispatcher.HandleKeyDown("Space", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("i", PrimaryAw, false, cb));
        Assert.True(dispatcher.HandleKeyDown(OperatingSystem.IsMacOS() ? "Enter" : "F2", AwKeyModifiers.None, false, cb));
        Assert.Equal(new[] { ShortcutIds.Rename }, fired);
    }

    [Fact]
    public void FilePolicy_ReadOnlyBrowseOnly_BlocksMutationsAndAllowsBrowseCommands()
    {
        var readOnly = new FileShortcutState(
            IsDirectoryLoading: false,
            IsBrowseOnly: true,
            IsArchiveView: false,
            CanCopySelection: true,
            CanModifyArchive: true,
            HasPasteableContent: true,
            CanCreateItems: true,
            CanBatchRename: true,
            CanGoBack: true,
            CanGoForward: true,
            SelectedCount: 1,
            CurrentPath: "/readonly");

        // Mutations & unsupported browse-only actions are blocked.
        foreach (var blocked in new[]
        {
            ShortcutIds.Copy, ShortcutIds.Cut, ShortcutIds.Paste,
            ShortcutIds.Delete, ShortcutIds.Trash,
            ShortcutIds.NewFile, ShortcutIds.NewFolder,
            ShortcutIds.Rename, ShortcutIds.BatchRename,
            ShortcutIds.Info, ShortcutIds.CopyPath,
            ShortcutIds.Home, ShortcutIds.PreviewPane
        })
        {
            Assert.False(FileShortcutPolicy.CanExecute(readOnly, blocked));
        }

        // Browse-only allowed actions remain available.
        foreach (var allowed in new[]
        {
            ShortcutIds.SelectAll, ShortcutIds.Refresh,
            ShortcutIds.Up, ShortcutIds.UpKey,
            ShortcutIds.Back, ShortcutIds.Forward,
            ShortcutIds.Open, ShortcutIds.Preview
        })
        {
            Assert.True(FileShortcutPolicy.CanExecute(readOnly, allowed));
        }

        // Dispatcher also blocks Duplicate (Cmd+D) and Delete/Paste/Rename on read-only file page.
        using var service = new ShortcutService(null);
        var dispatcher = new ShortcutDispatcher(service);
        var (cb, fired) = CreateRecorder(
            isFilePage: true,
            canExecuteFileShortcut: id => FileShortcutPolicy.CanExecute(readOnly, id));

        Assert.False(dispatcher.HandleKeyDown("Delete", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("v", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("d", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown(OperatingSystem.IsMacOS() ? "Enter" : "F2", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("h", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.True(dispatcher.HandleKeyDown("Space", AwKeyModifiers.None, false, cb));
        Assert.True(dispatcher.HandleKeyDown("a", PrimaryAw, false, cb));
        Assert.Equal(new[] { ShortcutIds.Preview, ShortcutIds.SelectAll }, fired);
    }

    [Fact]
    public void FilePolicy_DirectoryLoading_OnlyAllowsNavigationAndRefresh()
    {
        var loading = new FileShortcutState(
            IsDirectoryLoading: true,
            IsBrowseOnly: false,
            IsArchiveView: false,
            CanCopySelection: true,
            CanModifyArchive: true,
            HasPasteableContent: true,
            CanCreateItems: true,
            CanBatchRename: true,
            CanGoBack: true,
            CanGoForward: true,
            SelectedCount: 1,
            CurrentPath: "/loading");

        Assert.True(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Home));
        Assert.True(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Up));
        Assert.True(FileShortcutPolicy.CanExecute(loading, ShortcutIds.UpKey));
        Assert.True(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Back));
        Assert.True(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Forward));
        Assert.True(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Refresh));

        Assert.False(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Copy));
        Assert.False(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Paste));
        Assert.False(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Delete));
        Assert.False(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Open));
        Assert.False(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Preview));
        Assert.False(FileShortcutPolicy.CanExecute(loading, ShortcutIds.Rename));
        Assert.False(FileShortcutPolicy.CanExecute(loading, ShortcutIds.SelectAll));
    }

    [Fact]
    public void ArchiveView_EnterRenameReachesCallbackForShellOpen_NonEnterRenameAndMutationsBlocked()
    {
        using var service = new ShortcutService(null);
        // Bind Rename explicitly to bare Enter so test is platform-deterministic.
        Assert.True(service.TrySetReplacingConflict(ShortcutIds.Rename, new ShortcutBinding(Key.Enter, KeyModifiers.None), out _));

        var dispatcher = new ShortcutDispatcher(service);
        var readOnlyArchive = new FileShortcutState(
            IsDirectoryLoading: false,
            IsBrowseOnly: false,
            IsArchiveView: true,
            CanCopySelection: true,
            CanModifyArchive: false,
            HasPasteableContent: true,
            CanCreateItems: false,
            CanBatchRename: false,
            CanGoBack: true,
            CanGoForward: false,
            SelectedCount: 1,
            CurrentPath: "archive:///demo.zip");

        // Policy matches legacy FileListView.CanExecuteShortcut: Rename, Cut, Delete, Paste, UpKey are false.
        Assert.False(FileShortcutPolicy.CanExecute(readOnlyArchive, ShortcutIds.Rename));
        Assert.False(FileShortcutPolicy.CanExecute(readOnlyArchive, ShortcutIds.Cut));
        Assert.False(FileShortcutPolicy.CanExecute(readOnlyArchive, ShortcutIds.Delete));
        Assert.False(FileShortcutPolicy.CanExecute(readOnlyArchive, ShortcutIds.Paste));
        Assert.False(FileShortcutPolicy.CanExecute(readOnlyArchive, ShortcutIds.UpKey));
        Assert.True(FileShortcutPolicy.CanExecute(readOnlyArchive, ShortcutIds.Open));

        var (cb, fired) = CreateRecorder(
            isFilePage: true,
            canExecuteFileShortcut: id => FileShortcutPolicy.CanExecute(readOnlyArchive, id));

        // Bare Enter bound to Rename enters callbacks.Rename so the shell can open the archive entry.
        Assert.True(dispatcher.HandleKeyDown("Enter", AwKeyModifiers.None, false, cb));
        Assert.Equal(new[] { ShortcutIds.Rename }, fired);

        // Mutations in read-only archive remain blocked.
        fired.Clear();
        Assert.False(dispatcher.HandleKeyDown("Delete", AwKeyModifiers.None, false, cb));
        Assert.False(dispatcher.HandleKeyDown("v", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("x", PrimaryAw, false, cb));
        Assert.Empty(fired);

        // With 0 selection in archive view, bare Enter must NOT fire Rename.
        var emptyArchive = readOnlyArchive with { SelectedCount = 0 };
        cb.CanExecuteFileShortcut = id => FileShortcutPolicy.CanExecute(emptyArchive, id);
        Assert.False(dispatcher.HandleKeyDown("Enter", AwKeyModifiers.None, false, cb));
        Assert.Empty(fired);

        // Non-Enter custom Rename binding (F2) in archive view must NOT bypass CanExecute.
        Assert.True(service.TrySet(ShortcutIds.Rename, new ShortcutBinding(Key.F2, KeyModifiers.None), out _));
        cb.CanExecuteFileShortcut = id => FileShortcutPolicy.CanExecute(readOnlyArchive, id);
        Assert.False(dispatcher.HandleKeyDown("F2", AwKeyModifiers.None, false, cb));
        Assert.Empty(fired);

        // Writable archive allows Delete and Paste, but still blocks Cut and Rename.
        var writableArchive = readOnlyArchive with { CanModifyArchive = true };
        Assert.True(FileShortcutPolicy.CanExecute(writableArchive, ShortcutIds.Delete));
        Assert.True(FileShortcutPolicy.CanExecute(writableArchive, ShortcutIds.Paste));
        Assert.False(FileShortcutPolicy.CanExecute(writableArchive, ShortcutIds.Cut));
        Assert.False(FileShortcutPolicy.CanExecute(writableArchive, ShortcutIds.Rename));
    }

    [Fact]
    public void DisabledAndCustomReboundShortcuts_AreNeverOverriddenByConvenienceDefaults()
    {
        using var service = new ShortcutService(null);
        var dispatcher = new ShortcutDispatcher(service);
        var (cb, fired) = CreateRecorder(isFilePage: true);

        // 1. Clearing Refresh disables both Cmd+R and F5 convenience fallback.
        Assert.True(service.TryClear(ShortcutIds.Refresh, out _));
        Assert.False(dispatcher.HandleKeyDown("r", PrimaryAw, false, cb));
        Assert.False(dispatcher.HandleKeyDown("F5", AwKeyModifiers.None, false, cb));
        Assert.Empty(fired);

        // 2. Clearing NextTab / PreviousTab disables Ctrl+Tab and Cmd+Shift+]/[ convenience fallbacks.
        Assert.True(service.TryClear(ShortcutIds.NextTab, out _));
        Assert.True(service.TryClear(ShortcutIds.PreviousTab, out _));
        Assert.False(dispatcher.HandleKeyDown("Tab", AwKeyModifiers.Control, false, cb));
        Assert.False(dispatcher.HandleKeyDown("]", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.False(dispatcher.HandleKeyDown("[", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.Empty(fired);

        // 3. Rebinding NextTab to Cmd+J disables the old Cmd+Shift+] convenience alias.
        Assert.True(service.TrySet(ShortcutIds.NextTab, new ShortcutBinding(Key.J, PrimaryAv), out _));
        Assert.False(dispatcher.HandleKeyDown("]", PrimaryAw | AwKeyModifiers.Shift, false, cb));
        Assert.True(dispatcher.HandleKeyDown("j", PrimaryAw, false, cb));
        Assert.Equal(new[] { ShortcutIds.NextTab }, fired);

        // 4. Rebinding Delete to Cmd+D prevents fallback to Duplicate even when Delete cannot execute!
        fired.Clear();
        Assert.True(service.TrySet(ShortcutIds.Delete, new ShortcutBinding(Key.D, PrimaryAv), out _));
        cb.CanExecuteFileShortcut = _ => false;
        Assert.False(dispatcher.HandleKeyDown("d", PrimaryAw, false, cb));
        Assert.Empty(fired);

        // When Delete is executable, Cmd+D invokes Delete (not Duplicate).
        cb.CanExecuteFileShortcut = _ => true;
        Assert.True(dispatcher.HandleKeyDown("d", PrimaryAw, false, cb));
        Assert.Equal(new[] { ShortcutIds.Delete }, fired);

        // 5. Rebinding Copy to Cmd+, prevents fallback to OpenSettings even in text input.
        fired.Clear();
        Assert.True(service.TrySet(ShortcutIds.Copy, new ShortcutBinding(Key.OemComma, PrimaryAv), out _));
        Assert.False(dispatcher.HandleKeyDown(",", PrimaryAw, isTextInput: true, cb));
        Assert.Empty(fired);
    }

    [Fact]
    public void TextInputAndRecording_PreserveNativeEditingAndSuppressDispatch()
    {
        using var service = new ShortcutService(null);
        var dispatcher = new ShortcutDispatcher(service);
        var (cb, fired) = CreateRecorder(isFilePage: true);

        // Inside text input: editing chords, bare keys, Delete, Refresh/F5, Duplicate are NOT hijacked.
        Assert.False(dispatcher.HandleKeyDown("c", PrimaryAw, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("v", PrimaryAw, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("x", PrimaryAw, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("a", PrimaryAw, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("z", PrimaryAw, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("Delete", AwKeyModifiers.None, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("Space", AwKeyModifiers.None, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("Enter", AwKeyModifiers.None, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("r", PrimaryAw, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("F5", AwKeyModifiers.None, isTextInput: true, cb));
        Assert.False(dispatcher.HandleKeyDown("d", PrimaryAw, isTextInput: true, cb));
        Assert.Empty(fired);

        // Global non-text shortcuts still work inside text input.
        Assert.True(dispatcher.HandleKeyDown("k", PrimaryAw, isTextInput: true, cb));
        Assert.True(dispatcher.HandleKeyDown(",", PrimaryAw, isTextInput: true, cb));
        Assert.Equal(new[] { ShortcutIds.GlobalSearch, "settings" }, fired);

        // Recording mode suppresses everything including Escape and FullScreen.
        fired.Clear();
        Key capturedKey = Key.None;
        using (service.BeginRecording((k, _) => capturedKey = k))
        {
            Assert.False(dispatcher.HandleKeyDown("Escape", AwKeyModifiers.None, false, cb));
            Assert.False(dispatcher.HandleKeyDown("k", PrimaryAw, false, cb));
            Assert.False(dispatcher.HandleKeyDown("Delete", AwKeyModifiers.None, false, cb));
            Assert.False(dispatcher.MatchesFullScreen(
                OperatingSystem.IsMacOS() ? "f" : "F11",
                OperatingSystem.IsMacOS() ? AwKeyModifiers.Meta | AwKeyModifiers.Control : AwKeyModifiers.None,
                isTextInput: false));
            Assert.True(dispatcher.CaptureRecording("Shift", AwKeyModifiers.Shift));
            Assert.Equal(Key.None, capturedKey);
            Assert.True(dispatcher.CaptureRecording("k", PrimaryAw));
            Assert.Equal(Key.K, capturedKey);
        }
        Assert.Empty(fired);
    }
}
