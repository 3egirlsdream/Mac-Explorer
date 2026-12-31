using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Platform.MacOS;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class RenameColumnReorderAndInactiveContextMenuTests : IDisposable
{
    private readonly string _tempDir;

    public RenameColumnReorderAndInactiveContextMenuTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"macexp-awaui-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    // ── Reflection helpers ──

    private static Node InvokeBuild(Component component)
    {
        var mi = component.GetType().GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Node)mi.Invoke(component, null)!;
    }

    private static void InvokeNonPublic(object target, string methodName, params object?[] args)
    {
        var mi = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        mi.Invoke(target, args);
    }

    private static T GetField<T>(object target, string fieldName)
    {
        var fi = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (T)fi.GetValue(target)!;
    }

    private static void SetField(object target, string fieldName, object? value)
    {
        var fi = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)!;
        fi.SetValue(target, value);
    }

    private static void FindAll<T>(Node root, List<T> results) where T : Node
    {
        if (root is T match)
            results.Add(match);
        if (root is AwBackdropGlassSurface glass && glass.Child != null)
            FindAll(glass.Child, results);
        else if (root is Component comp)
            FindAll(InvokeBuild(comp), results);
        if (root is ElementNode el)
        {
            foreach (var child in el.Children)
                FindAll(child, results);
        }
    }

    private static void SetEventProp(object evt, string propName, object? value)
    {
        var type = evt.GetType();
        while (type != null)
        {
            var field = type.GetField($"<{propName}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (field != null) { field.SetValue(evt, value); return; }
            type = type.BaseType;
        }
        var prop = evt.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        prop?.SetValue(evt, value);
    }

    private static KeyEvent MakeKeyEvent(string key)
    {
        var evt = new KeyEvent("keydown");
        SetEventProp(evt, "Key", key);
        return evt;
    }

    private static PointerEvent MakePointerEvent(string type, PointerButtons button)
    {
        var evt = new PointerEvent(type);
        SetEventProp(evt, "Button", button);
        return evt;
    }

    private static float ParseCssPx(StyleValue style, string propName)
    {
        var rawStyle = style.ToString() ?? string.Empty;
        var prefix = propName + ":";
        foreach (var part in rawStyle.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var raw = part[prefix.Length..].Trim();
                if (raw.EndsWith("px", StringComparison.OrdinalIgnoreCase))
                    raw = raw[..^2];
                if (float.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var val))
                    return val;
            }
        }
        return -1f;
    }

    private FileSystemEntry MakeEntry(string name, bool isDir = false)
    {
        var full = Path.Combine(_tempDir, name);
        if (isDir) Directory.CreateDirectory(full);
        else if (!File.Exists(full)) File.WriteAllText(full, "test");
        return new FileSystemEntry
        {
            FullPath = full,
            Name = name,
            IsDirectory = isDir,
            Extension = isDir ? string.Empty : Path.GetExtension(name),
            Size = isDir ? 0 : 4,
            LastModified = DateTime.UtcNow
        };
    }

    private static List<ContextMenuEntry> SampleMenuItems() =>
    [
        new("打开", null, () => { }),
        new("重命名", null, () => { })
    ];

    // ── 1. Inline Rename: Dynamic Width / Grid Wrap / Commit / Cancel / Slow-Rename ──

    [Fact]
    public void ListRenameEditor_ExpandsAndShrinksLiveWithinViewport()
    {
        var entry = MakeEntry("a.txt");
        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [entry],
            PendingRenamePath = entry.FullPath
        };
        SetField(view, "_lastWidth", 900f);
        SetField(view, "_lastHeight", 600f);

        var tree1 = InvokeBuild(view);
        var inputs1 = new List<Input>();
        FindAll(tree1, inputs1);
        var ed1 = Assert.Single(inputs1);
        var initialW = ParseCssPx(ed1.Style, "width");
        var initialLeft = ParseCssPx(ed1.Style, "left");
        Assert.DoesNotContain("bordered", ed1.Class.ToString() ?? string.Empty);

        // Medium name expands width dynamically
        ed1.OnInput!(new InputEvent("input", "medium_length_filename_preview.txt"));
        var tree2 = InvokeBuild(view);
        var inputs2 = new List<Input>();
        FindAll(tree2, inputs2);
        var ed2 = Assert.Single(inputs2);
        var mediumW = ParseCssPx(ed2.Style, "width");
        Assert.True(mediumW > initialW + 60f, $"Expected mediumW ({mediumW}) > initialW+60 ({initialW + 60f})");

        // Very long name clamps within viewport and turns bordered on when overflowing Name column
        ed2.OnInput!(new InputEvent("input", new string('W', 120) + ".txt"));
        var tree3 = InvokeBuild(view);
        var inputs3 = new List<Input>();
        FindAll(tree3, inputs3);
        var ed3 = Assert.Single(inputs3);
        var expandedW = ParseCssPx(ed3.Style, "width");
        Assert.True(expandedW > mediumW);
        Assert.Contains("bordered", ed3.Class.ToString() ?? string.Empty);
        Assert.True(initialLeft + expandedW <= 900f, $"Editor overflowed viewport: {initialLeft} + {expandedW} > 900");

        // Deleting back to short name shrinks back and removes bordered class
        ed3.OnInput!(new InputEvent("input", "a.txt"));
        var tree4 = InvokeBuild(view);
        var inputs4 = new List<Input>();
        FindAll(tree4, inputs4);
        var ed4 = Assert.Single(inputs4);
        Assert.Equal(initialW, ParseCssPx(ed4.Style, "width"), precision: 1);
        Assert.DoesNotContain("bordered", ed4.Class.ToString() ?? string.Empty);
    }

    [Fact]
    public void GridRenameEditor_UsesTextAreaWrapsAndGrowsVertically()
    {
        var entry = MakeEntry("a.txt");
        var view = new FastFileListView
        {
            Mode = ViewMode.Grid,
            GridLayout = GridLayoutMode.Standard,
            Entries = [entry],
            PendingRenamePath = entry.FullPath
        };
        SetField(view, "_lastWidth", 900f);
        SetField(view, "_lastHeight", 600f);

        var tree1 = InvokeBuild(view);
        var editors1 = new List<TextArea>();
        FindAll(tree1, editors1);
        var ed1 = Assert.Single(editors1);
        var initialW = ParseCssPx(ed1.Style, "width");
        var initialH = ParseCssPx(ed1.Style, "height");
        Assert.Contains("text-align:center", ed1.Style.ToString() ?? string.Empty);
        Assert.Contains("bordered", ed1.Class.ToString() ?? string.Empty);

        ed1.OnInput!(new InputEvent("input", "这是一个非常非常长用于验证网格视图自动换行与高度增长的测试文件名.txt"));
        var tree2 = InvokeBuild(view);
        var editors2 = new List<TextArea>();
        FindAll(tree2, editors2);
        var ed2 = Assert.Single(editors2);
        var grownW = ParseCssPx(ed2.Style, "width");
        var grownH = ParseCssPx(ed2.Style, "height");
        var grownTop = ParseCssPx(ed2.Style, "top");
        Assert.Equal(initialW, grownW, precision: 1);
        Assert.True(grownH > initialH + 10f, $"Expected grownH ({grownH}) > initialH+10 ({initialH + 10f})");
        Assert.True(grownTop + grownH <= 600f);
    }

    [Fact]
    public void FastFileListView_EnterBlurEscapeAndEmptyCommit_WorkWithoutDeadlock()
    {
        var entry = MakeEntry("note.txt");
        var commits = new List<(FileSystemEntry Entry, string NewName)>();
        var cancelCount = 0;
        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [entry],
            PendingRenamePath = entry.FullPath,
            OnRenameCommitted = (e, next) => commits.Add((e, next)),
            OnRenameCancelled = () => cancelCount++
        };
        SetField(view, "_lastWidth", 900f);
        SetField(view, "_lastHeight", 500f);

        // Enter commits once even if trailing OnBlur fires
        var ed = Assert.Single(GetInputs(InvokeBuild(view)));
        ed.OnInput!(new InputEvent("input", "renamed.txt"));
        ed.OnKeyDown!(MakeKeyEvent("Enter"));
        ed.OnBlur!(new FocusEvent("blur", bubbles: false));
        Assert.Single(commits);
        Assert.Equal("renamed.txt", commits[0].NewName);
        Assert.Equal(0, cancelCount);

        // Clear PendingRenamePath as parent does, then open again and commit via OnBlur
        view.PendingRenamePath = null;
        InvokeBuild(view);
        view.PendingRenamePath = entry.FullPath;
        var ed2 = Assert.Single(GetInputs(InvokeBuild(view)));
        ed2.OnInput!(new InputEvent("input", "blurred.txt"));
        ed2.OnBlur!(new FocusEvent("blur", bubbles: false));
        Assert.Equal(2, commits.Count);
        Assert.Equal("blurred.txt", commits[1].NewName);

        // Unchanged name fires OnRenameCancelled so parent clears PendingRenamePath (no deadlock!)
        view.PendingRenamePath = null;
        InvokeBuild(view);
        view.PendingRenamePath = entry.FullPath;
        var ed3 = Assert.Single(GetInputs(InvokeBuild(view)));
        ed3.OnKeyDown!(MakeKeyEvent("Enter"));
        Assert.Equal(2, commits.Count);
        Assert.Equal(1, cancelCount);

        // Escape cancels and suppresses trailing OnBlur commit
        view.PendingRenamePath = null;
        InvokeBuild(view);
        view.PendingRenamePath = entry.FullPath;
        var ed4 = Assert.Single(GetInputs(InvokeBuild(view)));
        ed4.OnInput!(new InputEvent("input", "should-not-commit.txt"));
        ed4.OnKeyDown!(MakeKeyEvent("Escape"));
        ed4.OnBlur!(new FocusEvent("blur", bubbles: false));
        Assert.Equal(2, commits.Count);
        Assert.Equal(2, cancelCount);
    }

    [Fact]
    public async Task FileOps_RenameEntryAsync_CommitsRealDiskRenameAndRejectsInvalidOrDuplicate()
    {
        var a = MakeEntry("alpha.txt");
        var b = MakeEntry("beta.txt");
        string? selectedPath = null;
        var coordinator = new FileOperationsCoordinator(
            services: null,
            getActiveList: () => null!,
            onSelectPath: p => selectedPath = p,
            onPendingRename: _ => { },
            onInvalidate: () => { });

        var newPath = await coordinator.RenameEntryAsync(a, "alpha-renamed.txt");
        Assert.NotNull(newPath);
        Assert.False(File.Exists(a.FullPath));
        Assert.True(File.Exists(newPath));
        Assert.Equal(newPath, selectedPath);

        // Duplicate name rejected
        var renamedEntry = new FileSystemEntry { FullPath = newPath!, Name = "alpha-renamed.txt" };
        Assert.Null(await coordinator.RenameEntryAsync(renamedEntry, b.Name));
        Assert.True(File.Exists(newPath));

        // Slash rejected
        Assert.Null(await coordinator.RenameEntryAsync(renamedEntry, "bad/name.txt"));
        Assert.True(File.Exists(newPath));
    }

    [Fact]
    public void FastFileListView_SlowRenameCooldown_SuppressesImmediateReopen()
    {
        var entry = MakeEntry("slow.txt");
        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [entry],
            PendingRenamePath = entry.FullPath
        };
        InvokeBuild(view);
        view.CancelInlineRename();

        var mi = typeof(FastFileListView).GetMethod("ConsumeImmediateSlowRenameSuppression", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)mi.Invoke(view, [entry])!);
        Assert.False((bool)mi.Invoke(view, [entry])!);
    }

    [Fact]
    public void MillerColumnsView_InlineRename_DynamicWidthCommitAndCancel()
    {
        var entry = MakeEntry("col-item.txt");
        var commits = new List<string>();
        var cancels = 0;
        var col = new MillerColumnState { DirectoryPath = _tempDir, Entries = [entry] };
        var miller = new MillerColumnsView
        {
            Columns = [col],
            ActiveColumnIndex = 0,
            PendingRenamePath = entry.FullPath,
            OnRenameCommitted = (_, next) => commits.Add(next),
            OnRenameCancelled = () => cancels++
        };

        var ed = Assert.Single(GetInputs(InvokeBuild(miller)));
        Assert.Equal("col-item.txt", ed.Value);
        var shortW = ParseCssPx(ed.Style, "width");

        ed.OnInput!(new InputEvent("input", new string('M', 60) + ".txt"));
        var edWide = Assert.Single(GetInputs(InvokeBuild(miller)));
        Assert.True(ParseCssPx(edWide.Style, "width") > shortW);

        edWide.OnKeyDown!(MakeKeyEvent("Enter"));
        Assert.Single(commits);
        Assert.Equal(new string('M', 60) + ".txt", commits[0]);

        miller.PendingRenamePath = null;
        InvokeBuild(miller);
        miller.PendingRenamePath = entry.FullPath;
        var edCancel = Assert.Single(GetInputs(InvokeBuild(miller)));
        edCancel.OnInput!(new InputEvent("input", "discard.txt"));
        edCancel.OnKeyDown!(MakeKeyEvent("Escape"));
        edCancel.OnBlur!(new FocusEvent("blur", bubbles: false));
        Assert.Single(commits);
        Assert.Equal(1, cancels);
    }

    [Fact]
    public async Task HomeFolderTransitionView_AsyncRenameFailure_PreservesOriginalTitle()
    {
        var view = new HomeFolderTransitionView
        {
            Title = "原收藏夹",
            OnRenameTitleAsync = _ => Task.FromResult(false)
        };
        SetField(view, "_editingTitle", true);
        SetField(view, "_titleDraft", "重名收藏夹");

        InvokeNonPublic(view, "CommitTitleRename");
        await Task.Delay(30);
        Assert.Equal("原收藏夹", view.Title);
    }

    // ── 2. Column Header Drag Reordering & Layout Synchronization ──

    [Fact]
    public void ColumnHeader_OrderMovesLayoutInsertIndexAndRenameFollowsNameColumn()
    {
        var widths = FileListHeaderView.CreateDefaultWidthMap();
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Created", "Extension" };
        var order = new[] { "Modified", "Size", "Name", "Type", "Created", "Extension" };

        var layout = FileListHeaderView.ComputeColumnLayout(1000f, widths, hidden, order);
        Assert.Equal(["Modified", "Size", "Name", "Type"], layout.Select(c => c.Key).ToArray());

        // Name column shifts right past Modified + Size
        var nameCol = FileListHeaderView.FindNameColumn(layout, 13f, 200f);
        Assert.Equal(layout[2].X, nameCol.X);
        Assert.True(nameCol.X > layout[0].X + layout[0].Width);

        // Insert index follows visible column midpoints (legacy parity)
        Assert.Equal(0, FileListHeaderView.ComputeInsertIndex(layout, order, layout[0].X + 1f));
        Assert.Equal(2, FileListHeaderView.ComputeInsertIndex(layout, order, layout[2].X + 1f));
        Assert.Equal(order.Length, FileListHeaderView.ComputeInsertIndex(layout, order, 5000f));

        // FastFileListView inline rename input tracks the reordered Name column X!
        var entry = MakeEntry("shifted.txt");
        var listDefault = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [entry],
            ColumnWidths = widths,
            HiddenColumns = hidden,
            ColumnOrder = FileListHeaderView.OrderedColumnKeys,
            PendingRenamePath = entry.FullPath
        };
        SetField(listDefault, "_lastWidth", 1000f);
        SetField(listDefault, "_lastHeight", 500f);
        var defaultInputLeft = ParseCssPx(Assert.Single(GetInputs(InvokeBuild(listDefault))).Style, "left");

        var listReordered = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [entry],
            ColumnWidths = widths,
            HiddenColumns = hidden,
            ColumnOrder = order,
            PendingRenamePath = entry.FullPath
        };
        SetField(listReordered, "_lastWidth", 1000f);
        SetField(listReordered, "_lastHeight", 500f);
        var reorderedInputLeft = ParseCssPx(Assert.Single(GetInputs(InvokeBuild(listReordered))).Style, "left");
        Assert.True(reorderedInputLeft > defaultInputLeft + 150f,
            $"Expected reordered input left ({reorderedInputLeft}) >> default ({defaultInputLeft})");
    }

    [Fact]
    public void ColumnHeader_ReorderPersistsViaFileListColumnLayoutServiceAndResetsCleanly()
    {
        var settings = new InMemorySettings();
        var service = new FileListColumnLayoutService(settings);

        var header = new FileListHeaderView
        {
            ColumnOrder = FileListHeaderView.FromServiceOrder(service.ColumnOrder),
            OnColumnMoveRequested = (sourceKey, insertIdx) =>
            {
                if (Enum.TryParse<FileListColumn>(sourceKey, ignoreCase: true, out var col))
                    service.MoveColumn(col, insertIdx);
            }
        };

        Assert.Equal(6f, FileListHeaderView.ReorderDragThresholdPx);
        Assert.True(header.ApplyMove("Name", 3));
        Assert.Equal(
            [FileListColumn.Modified, FileListColumn.Size, FileListColumn.Name, FileListColumn.Type, FileListColumn.Created, FileListColumn.Extension],
            service.ColumnOrder);

        // Reloading service restores persisted order
        var reloaded = new FileListColumnLayoutService(settings);
        Assert.Equal(service.ColumnOrder, reloaded.ColumnOrder);

        reloaded.ResetAllLayout();
        Assert.Equal(FileListColumnLayoutService.DefaultOrder, reloaded.ColumnOrder);
    }

    // ── 3. Inactive Window Right-Click Context Menu Stability ──

    [Fact]
    public void NativeContextMenu_PollDecision_KeepsInactiveOpenStableAndDismissesOnSwitch()
    {
        // Opened inactive, still inactive, same frontmost app -> MUST stay open!
        Assert.False(MacNativeContextMenuHost.ShouldDismissOnPoll(
            sawAppActive: false, isAppActiveNow: false, initialFrontmostPid: 100, currentFrontmostPid: 100));

        // Opened inactive, user clicks a different app (frontmost PID changed) -> dismiss!
        Assert.True(MacNativeContextMenuHost.ShouldDismissOnPoll(
            sawAppActive: false, isAppActiveNow: false, initialFrontmostPid: 100, currentFrontmostPid: 200));

        // Opened inactive, later activated, then Cmd+Tab away -> dismiss!
        Assert.True(MacNativeContextMenuHost.ShouldDismissOnPoll(
            sawAppActive: true, isAppActiveNow: false, initialFrontmostPid: 100, currentFrontmostPid: 100));

        // Opened active, still active -> stay open!
        Assert.False(MacNativeContextMenuHost.ShouldDismissOnPoll(
            sawAppActive: true, isAppActiveNow: true, initialFrontmostPid: 50, currentFrontmostPid: 50));

        // Opened active, deactivated -> dismiss!
        Assert.True(MacNativeContextMenuHost.ShouldDismissOnPoll(
            sawAppActive: true, isAppActiveNow: false, initialFrontmostPid: 50, currentFrontmostPid: 50));
    }

    [Fact]
    public void ContextMenuFallbackBackdrop_IgnoresRightClickAndDismissesOnLeftClick()
    {
        var dismissed = 0;
        var menu = new AwContextMenuView
        {
            Items = SampleMenuItems(),
            X = 100,
            Y = 100,
            IsNativePopupHost = false,
            OnDismiss = () => dismissed++
        };
        var backdrop = Assert.IsType<Div>(InvokeBuild(menu));

        backdrop.OnClick!(MakePointerEvent("click", PointerButtons.Right));
        Assert.Equal(0, dismissed);

        backdrop.OnClick!(MakePointerEvent("click", PointerButtons.Left));
        Assert.Equal(1, dismissed);
    }

    [Fact]
    public async Task NativeMenuLateHydrationAndDismiss_CannotReplaceCurrentMenu()
    {
        var dir = Path.Combine(_tempDir, "menu-generations");
        Directory.CreateDirectory(dir);
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        using var fl = new FileListViewModel(new NavigationViewModel(fs), new FileOpsViewModel(fileService: fs),
            new SearchViewModel(), new ArchiveViewModel(), new AiViewModel(), new PinnedFoldersViewModel(),
            new SortFilterViewModel(), fs, null, null, null, null, null, null, null, new InMemorySettings());
        var shell = new MainShellView(new MainWindowViewModel(fl), provider, initialPath: dir);
        try
        {
            await WaitUntilAsync(() => string.Equals(fl.CurrentPath, dir, StringComparison.Ordinal));
            var host = new FakeNativeMenuHost();
            shell.NativeContextMenuHostForTests = host;
            var field = typeof(MainShellView).GetField("_activeContextMenuSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var apply = typeof(MainShellView).GetMethod("TryApplyHydratedContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)!;
            IReadOnlyList<ContextMenuEntry> itemsA = [new("A", null, () => { })];
            IReadOnlyList<ContextMenuEntry> itemsB = [new("B", null, () => { })];
            IReadOnlyList<ContextMenuEntry> hydratedA = [new("A updated", null, () => { })];
            IReadOnlyList<ContextMenuEntry> hydratedB = [new("B updated", null, () => { })];
            shell.ShowContextMenuForTests(itemsA, new global::AwAUI.Point(10, 10));
            var sessionA = field.GetValue(shell); Assert.NotNull(sessionA);
            var oldDismiss = Assert.Single(host.DismissCallbacks);
            var generationA = shell.ContextMenuGenerationForTests;
            shell.ShowContextMenuForTests(itemsB, new global::AwAUI.Point(20, 20));
            var sessionB = field.GetValue(shell); Assert.NotNull(sessionB);
            Assert.True(shell.ContextMenuGenerationForTests > generationA);
            oldDismiss?.Invoke();
            Assert.True(host.IsOpen);
            Assert.False((bool)apply.Invoke(shell, [sessionA, hydratedA])!);
            Assert.Equal("B", Assert.Single(host.Items).Label);
            Assert.True((bool)apply.Invoke(shell, [sessionB, hydratedB])!);
            Assert.Equal("B updated", Assert.Single(host.Items).Label);
            Assert.True(shell.DismissContextMenuForTests());
            Assert.False((bool)apply.Invoke(shell, [sessionB, hydratedB])!);
            Assert.False(host.IsOpen);
            Assert.Equal(1, host.UpdateCount);
        }
        finally { shell.DisposeSessionForTests(); App.ResetSessionStateForTests(); }
    }

    private sealed class FakeNativeMenuHost : MainShellView.INativeContextMenuHostForTests
    {
        public bool IsOpen { get; private set; }
        public IReadOnlyList<ContextMenuEntry> Items { get; private set; } = [];
        public List<Action?> DismissCallbacks { get; } = [];
        public int UpdateCount { get; private set; }
        public void Show(IReadOnlyList<ContextMenuEntry> items, global::AwAUI.Point pos, Action? onDismiss, Action<global::AwAUI.Point>? onRightClickElsewhere)
        { Items = items; DismissCallbacks.Add(onDismiss); IsOpen = true; }
        public void UpdateItems(IReadOnlyList<ContextMenuEntry> items) { Items = items; UpdateCount++; }
        public void Hide() => IsOpen = false;
    }

    // ── 4. Mouse Side Buttons (X1 Back / X2 Forward) ──

    [Fact]
    public async Task MainShellView_MouseSideButtons_NavigateBackAndForward()
    {
        var dirA = Path.Combine(_tempDir, "nav-a");
        var dirB = Path.Combine(_tempDir, "nav-b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        await using var provider = new ServiceCollection().BuildServiceProvider();
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        var fl = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            new InMemorySettings());
        var mainVm = new MainWindowViewModel(fl);
        var shell = new MainShellView(mainVm, provider, initialPath: dirA);

        await WaitUntilAsync(() => string.Equals(mainVm.FileList.CurrentPath, dirA, StringComparison.Ordinal));
        await mainVm.FileList.NavigateToAsync(dirB);
        Assert.Equal(dirB, mainVm.FileList.CurrentPath);
        Assert.True(mainVm.FileList.CanGoBack);

        // Normal left/right click does not trigger history navigation
        Assert.False(shell.HandleRootPreviewPointerDown(MakePointerEvent("pointerdown", PointerButtons.Left)));
        Assert.False(shell.HandleRootPreviewPointerDown(MakePointerEvent("pointerdown", PointerButtons.Right)));
        Assert.Equal(dirB, mainVm.FileList.CurrentPath);

        // X1 navigates back to dirA
        var x1 = MakePointerEvent("pointerdown", PointerButtons.X1);
        Assert.True(shell.HandleRootPreviewPointerDown(x1));
        Assert.True(x1.DefaultPrevented);
        Assert.True(x1.IsPropagationStopped);
        await WaitUntilAsync(() => string.Equals(mainVm.FileList.CurrentPath, dirA, StringComparison.Ordinal));
        Assert.Equal(dirA, mainVm.FileList.CurrentPath);
        Assert.True(mainVm.FileList.CanGoForward);

        // X2 (including fallback via Buttons bitmask when Button == None) navigates forward to dirB
        var x2Fallback = MakePointerEvent("pointerdown", PointerButtons.None);
        SetEventProp(x2Fallback, "Buttons", PointerButtons.X2);
        Assert.True(shell.HandleRootPreviewPointerDown(x2Fallback));
        await WaitUntilAsync(() => string.Equals(mainVm.FileList.CurrentPath, dirB, StringComparison.Ordinal));
        Assert.Equal(dirB, mainVm.FileList.CurrentPath);

        // Blocked while SuperPreview is open
        SetField(shell, "_showSuperPreview", true);
        Assert.False(shell.HandleRootPreviewPointerDown(MakePointerEvent("pointerdown", PointerButtons.X1)));
    }

    // ── 5. Grid Hover Sub-Target & Smooth Folder-to-Folder Closing Animation ──

    [Fact]
    public void PortfolioHoverMotion_MovingRightToAdjacentFolder_ClosesPreviousSmoothlyInsteadOfSnapping()
    {
        var dirA = MakeEntry("folder-a", isDir: true);
        var dirB = MakeEntry("folder-b", isDir: true);
        var cards = new List<FrostedFolderCard> { FrostedFolderCard.CreateArchivalPlaceholder(0) };

        using var motion = new PortfolioHoverMotion
        {
            CardsProvider = (_, _, _) => Task.FromResult<IReadOnlyList<FrostedFolderCard>?>(cards)
        };

        // Pre-seed cache so transitions start synchronously
        var cacheField = typeof(PortfolioHoverMotion).GetField("_cardCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cache = (List<(string Path, IReadOnlyList<FrostedFolderCard>? Cards)>)cacheField.GetValue(motion)!;
        cache.Add((dirA.FullPath, cards));
        cache.Add((dirB.FullPath, cards));

        // Open folder A halfway
        motion.Update(dirA, 96, FolderPhotoCoverStyle.PortfolioMacBlue, () => { });
        for (var i = 0; i < 12; i++) motion.Advance(16.0);
        Assert.True(motion.HoverProgress > 0.2f);
        Assert.True(motion.IsLive(dirA));

        // Move horizontally onto adjacent folder B: folder A must stay live & closing smoothly!
        motion.Update(dirB, 96, FolderPhotoCoverStyle.PortfolioMacBlue, () => { });
        Assert.Equal(dirB.FullPath, motion.ActivePath);
        Assert.Equal(1, motion.ClosingCount);
        Assert.True(motion.IsLive(dirA));
        Assert.True(motion.IsLive(dirB));
        Assert.NotNull(motion.GetFrameBitmap(dirA, 96, FolderPhotoCoverStyle.PortfolioMacBlue));

        // Advancing a few frames keeps folder A animating down, then eventually settles & clears
        motion.Advance(16.0);
        Assert.True(motion.IsLive(dirA));
        for (var i = 0; i < 60; i++) motion.Advance(16.0);
        Assert.Equal(0, motion.ClosingCount);
        Assert.False(motion.IsLive(dirA));
        Assert.True(motion.IsLive(dirB));
    }

    [Fact]
    public void FastFileListView_GridHover_OnlyHighlightsIconTargetAndClosesFolderWhenMovingToName()
    {
        var dirA = MakeEntry("folder-a", isDir: true);
        var view = new FastFileListView
        {
            Mode = ViewMode.Grid,
            GridLayout = GridLayoutMode.Standard,
            Entries = [dirA]
        };
        SetField(view, "_lastWidth", 800f);
        SetField(view, "_lastHeight", 500f);
        InvokeNonPublic(view, "EnsureLayout", 800f);

        var moveMethod = typeof(FastFileListView).GetMethod("UpdateHoverState", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var getIconTarget = typeof(FastFileListView).GetMethod("GetStandardGridIconTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var slotsObj = typeof(FastFileListView).GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        var firstSlot = ((System.Collections.IList)slotsObj)[0]!;
        var cellRect = (Rect)firstSlot.GetType().GetProperty("Bounds")!.GetValue(firstSlot)!;
        var iconTarget = (Rect)getIconTarget.Invoke(view, [cellRect])!;

        // Hovering inside icon target -> subTarget = 1 (icon only)
        moveMethod.Invoke(view, [new Point(iconTarget.X + iconTarget.Width * 0.5f, iconTarget.Y + iconTarget.Height * 0.5f), false]);
        Assert.Equal(0, GetField<int>(view, "_hoveredSlotIndex"));
        Assert.Equal(1, GetField<int>(view, "_hoveredSubTarget"));

        // Moving down onto filename below iconTarget -> subTarget = 2 (name only, closes folder icon hover)
        moveMethod.Invoke(view, [new Point(cellRect.X + cellRect.Width * 0.5f, iconTarget.Bottom + 6f), false]);
        Assert.Equal(0, GetField<int>(view, "_hoveredSlotIndex"));
        Assert.Equal(2, GetField<int>(view, "_hoveredSubTarget"));

        // Moving into empty cell top-left corner outside iconTarget -> subTarget = 0
        moveMethod.Invoke(view, [new Point(cellRect.X + 1f, cellRect.Y + 1f), false]);
        Assert.Equal(0, GetField<int>(view, "_hoveredSlotIndex"));
        Assert.Equal(0, GetField<int>(view, "_hoveredSubTarget"));
    }

    // ── 6. Bottom-Right Display Options Popup & Standard Grid Legacy 1:1 Metrics ──

    [Fact]
    public void WorkspaceStatusBar_DisplayOptionsPopup_MatchesLegacyLabelsDisabledDensityAndPtPill()
    {
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        var fl = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            new InMemorySettings());
        fl.SetViewMode(ViewMode.Grid);

        var bar = new WorkspaceStatusBarView(fl)
        {
            GridLayoutStyle = GridLayoutStyle.Standard,
            GridDensity = MacExplorer.Models.GridDensity.Comfortable,
            ThumbnailZoomSize = 64
        };
        SetField(bar, "_showDisplayPopup", true);

        var root = InvokeBuild(bar);
        var spans = new List<Span>();
        FindAll(root, spans);
        var labels = spans.Select(s =>
            s.Children.OfType<TextNode>().FirstOrDefault()?.Text
            ?? s.Children.OfType<Text>().FirstOrDefault()?.Content
            ?? string.Empty).ToList();
        Assert.Contains("布局方式", labels);
        Assert.Contains("标准", labels);
        Assert.Contains("紧凑网格", labels);
        Assert.Contains("瀑布流", labels);
        Assert.Contains("紧凑程度", labels);
        Assert.Contains("缩略图大小", labels);
        Assert.Contains("64 pt", labels);

        // Density section is disabled (opacity:0.42; pointer-events:none) in Standard mode
        var divs = new List<Div>();
        FindAll(root, divs);
        Assert.Contains(divs, d => (d.Style.ToString() ?? string.Empty).Contains("opacity:0.42", StringComparison.Ordinal));

        // Switching to CompactGrid enables Density section
        bar.GridLayoutStyle = GridLayoutStyle.CompactGrid;
        var rootCompact = InvokeBuild(bar);
        var divsCompact = new List<Div>();
        FindAll(rootCompact, divsCompact);
        Assert.DoesNotContain(divsCompact, d => (d.Style.ToString() ?? string.Empty).Contains("opacity:0.42", StringComparison.Ordinal));
    }

    [Fact]
    public void FastFileListView_StandardGridMetrics_MatchLegacyExactDimensionsAndGaps()
    {
        var entry = MakeEntry("epic-plugin-embed-agent", isDir: true);
        var view = new FastFileListView
        {
            Mode = ViewMode.Grid,
            GridLayoutStyle = GridLayoutStyle.Standard,
            ThumbnailZoomSize = 64,
            Entries = [entry]
        };
        SetField(view, "_lastWidth", 800f);
        SetField(view, "_lastHeight", 600f);
        InvokeNonPublic(view, "EnsureLayout", 800f);

        var slotsObj = typeof(FastFileListView).GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        var firstSlot = ((System.Collections.IList)slotsObj)[0]!;
        var cellRect = (Rect)firstSlot.GetType().GetProperty("Bounds")!.GetValue(firstSlot)!;

        // Legacy: CellWidth = GridIconSize + 64 = 128, CellHeight = GridIconSize + 50 + 29 = 143, GridInset = 0
        Assert.Equal(0f, cellRect.X, precision: 1);
        Assert.Equal(0f, cellRect.Y, precision: 1);
        Assert.Equal(128f, cellRect.Width, precision: 1);
        Assert.Equal(143f, cellRect.Height, precision: 1);

        // Legacy: Icon at rowY + 22, IconTarget inflated by 8 => Top = 14, Bottom = 94
        var getIconTarget = typeof(FastFileListView).GetMethod("GetStandardGridIconTarget", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var iconTarget = (Rect)getIconTarget.Invoke(view, [cellRect])!;
        Assert.Equal(14f, iconTarget.Top, precision: 1);
        Assert.Equal(80f, iconTarget.Height, precision: 1);
    }

    // ── 7. Sidebar Card Layout Sync, Pin Drop Slot Placeholder, & Legacy Header Parity ──

    [Fact]
    public void FinderSidebarView_CardLayoutSync_AndNoExtraGroupButtons()
    {
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        var settings = new InMemorySettings();
        settings.Set(FileListViewModel.SidebarLayoutModeSettingKey, FileListViewModel.SidebarLayoutCards);
        var pinnedVm = new PinnedFoldersViewModel();
        typeof(PinnedFoldersViewModel).GetProperty(nameof(PinnedFoldersViewModel.CustomGroups))!
            .SetValue(pinnedVm, new PinnedFolderGroup[] { new() { Id = 10, Name = "工作项目", SortOrder = 0, Folders = [] } });
        var fl = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            pinnedVm,
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            settings);
        fl.LoadSidebarVisibility();

        var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .BuildServiceProvider();

        var sidebar = new FinderSidebarView(
            fl, services, "Files", _ => { }, _ => { }, (_, _) => { });

        var root = InvokeBuild(sidebar);
        var divs = new List<Div>();
        FindAll(root, divs);

        // Card layout active: 2-column grid host + grid items rendered
        Assert.Contains(divs, d => (d.Class.ToString() ?? string.Empty).Contains("card-mode", StringComparison.Ordinal));
        Assert.Contains(divs, d => (d.Class.ToString() ?? string.Empty).Contains("fsb-grid-host", StringComparison.Ordinal));
        Assert.Contains(divs, d => (d.Class.ToString() ?? string.Empty).Contains("fsb-grid-item", StringComparison.Ordinal));

        // Legacy parity: NO extra "+", rename, or delete buttons on Favorites or Custom Group headers
        Assert.DoesNotContain(divs, d => d.Attributes["title"] is "新建自定义分组" or "新建分组" or "重命名分组" or "删除分组");

        // Narrow width (< 185px) falls back to single column
        sidebar.SidebarWidth = 180;
        var narrowRoot = InvokeBuild(sidebar);
        var narrowDivs = new List<Div>();
        FindAll(narrowRoot, narrowDivs);
        Assert.DoesNotContain(narrowDivs, d => (d.Class.ToString() ?? string.Empty).Contains("card-mode", StringComparison.Ordinal));
        Assert.DoesNotContain(narrowDivs, d => (d.Class.ToString() ?? string.Empty).Contains("fsb-grid-host", StringComparison.Ordinal));
    }

    [Fact]
    public void FinderSidebarView_ExternalFolderDrag_ShowsDashedPinSlotPlaceholder()
    {
        var fs = new MacExplorer.Platforms.MacCatalyst.Services.MacFileService();
        var settings = new InMemorySettings();
        var fl = new FileListViewModel(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            settings);
        var dragFolder = Path.Combine(_tempDir, "epic-plugin-embed-agent");
        Directory.CreateDirectory(dragFolder);
        var pinnedDir = Path.Combine(_tempDir, "existing-pin");
        Directory.CreateDirectory(pinnedDir);
        fl.PinnedFolders.Add(new PinnedFolder { Id = 1, FolderPath = pinnedDir, DisplayName = "existing-pin", GroupId = 0, SortOrder = 0 });

        var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .BuildServiceProvider();

        var sidebar = new FinderSidebarView(
            fl, services, "Files", _ => { }, _ => { }, (_, _) => { });

        var initialRoot = InvokeBuild(sidebar);
        var initialDivs = new List<Div>();
        FindAll(initialRoot, initialDivs);
        var favHeader = initialDivs.First(d => d.Attributes["title"] == "常用位置");
        Assert.NotNull(favHeader.OnDragOver);

        var data = new DataTransfer();
        data.Custom[FileDragService.CustomPathsFormat] = System.Text.Encoding.UTF8.GetBytes(dragFolder);
        var dragEvt = new global::AwAUI.UI.DragEvent(
            "dragover",
            data,
            new Point(40f, 12f),
            DragDropEffects.Copy | DragDropEffects.Move | DragDropEffects.Link,
            KeyModifiers.None);
        favHeader.OnDragOver!(dragEvt);

        var afterRoot = InvokeBuild(sidebar);
        var afterDivs = new List<Div>();
        FindAll(afterRoot, afterDivs);
        Assert.Contains(afterDivs, d => (d.Class.ToString() ?? string.Empty).Contains("fsb-pin-slot", StringComparison.Ordinal));

        var spans = new List<Span>();
        FindAll(afterRoot, spans);
        var texts = spans.Select(s =>
            s.Children.OfType<TextNode>().FirstOrDefault()?.Text
            ?? s.Children.OfType<Text>().FirstOrDefault()?.Content
            ?? string.Empty).ToList();
        Assert.Contains(texts, t => t.Contains("epic-plugin-embed-agent", StringComparison.Ordinal));
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 2000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate() && Environment.TickCount64 < deadline)
            await Task.Delay(20);
    }

    private static List<Input> GetInputs(Node root)
    {
        var list = new List<Input>();
        FindAll(root, list);
        return list;
    }

    private sealed class InMemorySettings : ISettingsService
    {
        private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged { add { } remove { } }
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v?.ToString() : null;
        public T Get<T>(string key, T defaultValue) => _values.TryGetValue(key, out var v) && v is T typed ? typed : defaultValue;
        public void Set(string key, string value) => _values[key] = value;
        public void Set<T>(string key, T value) => _values[key] = value;
        public Dictionary<string, string> GetAll() => _values.ToDictionary(k => k.Key, k => k.Value?.ToString() ?? "", StringComparer.Ordinal);
    }
}
