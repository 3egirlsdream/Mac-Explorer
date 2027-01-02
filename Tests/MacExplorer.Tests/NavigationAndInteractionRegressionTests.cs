using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Graphics.Text;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.Text.Testing;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUI.SerialUI")]
public sealed class NavigationAndInteractionRegressionTests : IDisposable
{
    private readonly string _tempRoot;

    public NavigationAndInteractionRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"awaui-nav-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, true); }
        catch { }
    }

    private static void SetEventField<T>(T evt, string name, object? value)
    {
        var type = typeof(T);
        var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true) { prop.SetValue(evt, value); return; }
        var backing = type.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backing != null) { backing.SetValue(evt, value); return; }
        throw new InvalidOperationException($"Cannot set {name} on {type.Name}");
    }

    private static Node BuildNode(Component c)
    {
        var build = typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Node)build.Invoke(c, null)!;
    }

    private static void Adopt(Component target, Component next)
    {
        var adopt = typeof(Component).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        adopt.Invoke(target, [next]);
    }

    private static void FindAll<T>(Node? node, List<T> results) where T : Node
    {
        if (node == null) return;
        if (node is T match) results.Add(match);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children) FindAll(child, results);
        }
    }

    private static void PaintSurface(DrawingSurface surface, float width = 800, float height = 300)
    {
        var dc = new DrawingContext(512);
        var engine = new TestTextEngine();
        var ctx = new DrawingSurfacePaintContext(dc, new Rect(0, 0, width, height), engine, null!, 1f);
        surface.Draw?.Invoke(ctx);
    }

    private static PointerEvent MakePointer(Point pos, int clickCount = 1, string type = "pointerdown")
    {
        var e = new PointerEvent(type);
        SetEventField(e, "Position", pos);
        SetEventField(e, "Button", PointerButtons.Left);
        SetEventField(e, "Modifiers", KeyModifiers.None);
        SetEventField(e, "ClickCount", clickCount);
        return e;
    }

    private static FileSystemEntry MakeEntry(string fullPath, bool isDir = false, long size = 0) => new()
    {
        Name = Path.GetFileName(fullPath),
        FullPath = fullPath,
        IsDirectory = isDir,
        Size = size,
        LastModified = DateTime.UtcNow,
        Extension = isDir ? string.Empty : Path.GetExtension(fullPath),
        IconKey = isDir ? "folder" : "file"
    };

    // ── Bug 1: Double-clicking a folder must never open a file that lands under the cursor on the next page ──

    [Fact]
    public void DoubleClickTracker_FolderOpenFollowedByTrailingDoubleClickOnDifferentFile_DoesNotOpenNewFile()
    {
        var tracker = new FileDragService.DoubleClickTracker();
        var pt = new Point(140, 15);

        Assert.False(tracker.RegisterClick("/dir/SubFolder", pt, clickCountFromEvent: 1));
        Assert.True(tracker.RegisterClick("/dir/SubFolder", pt, clickCountFromEvent: 1));

        // Directory navigated immediately; a file now sits at the exact same coordinates.
        tracker.NotifyNavigation();

        // Trailing native OnDoubleClick from the same gesture MUST NOT open the new file.
        Assert.False(tracker.TryClaimOpenFromDoubleClick("/dir/SubFolder/report.pdf", pt));

        // An accidental rapid 3rd click (ClickCount=3) at the same coordinates MUST NOT open the new file either.
        Assert.False(tracker.RegisterClick("/dir/SubFolder/report.pdf", pt, clickCountFromEvent: 3));

        // A subsequent deliberate second click on report.pdf SHOULD open it.
        Assert.True(tracker.RegisterClick("/dir/SubFolder/report.pdf", pt, clickCountFromEvent: 1));
    }

    [Fact]
    public void FastFileListView_DoubleClickFolder_TrailingDoubleClickOnNewPageFile_DoesNotOpenFile()
    {
        var folderPath = Path.Combine(_tempRoot, "AlphaFolder");
        Directory.CreateDirectory(folderPath);
        var childFilePath = Path.Combine(folderPath, "AutoOpenTrap.txt");
        File.WriteAllText(childFilePath, "must not auto-open");

        var opened = new List<string>();
        var parentEntries = new[] { MakeEntry(folderPath, isDir: true) };
        var childEntries = new[] { MakeEntry(childFilePath, isDir: false, size: 18) };

        FastFileListView? view = null;
        view = new FastFileListView
        {
            Entries = parentEntries,
            EntriesVersion = 1,
            CurrentDirectoryPath = _tempRoot,
            Mode = ViewMode.List,
            OnOpen = entry =>
            {
                opened.Add(entry.FullPath);
                if (entry.IsDirectory && view != null)
                {
                    // Simulate fast directory switch completing before OnDoubleClick fires.
                    Adopt(view, new FastFileListView
                    {
                        Entries = childEntries,
                        EntriesVersion = 2,
                        CurrentDirectoryPath = folderPath,
                        Mode = ViewMode.List,
                        OnOpen = view.OnOpen
                    });
                }
            }
        };

        var surfaces = new List<DrawingSurface>();
        FindAll(BuildNode(view), surfaces);
        var surface = Assert.Single(surfaces);
        PaintSurface(surface, 800, 300);

        var row0 = new Point(140, 15);
        surface.OnPointerDown?.Invoke(MakePointer(row0, clickCount: 1, type: "pointerdown"));
        surface.OnPointerDown?.Invoke(MakePointer(row0, clickCount: 1, type: "pointerdown"));
        // Real AwAUI dispatches OnDoubleClick right after the 2nd click at the exact same position.
        surface.OnDoubleClick?.Invoke(MakePointer(row0, clickCount: 2, type: "dblclick"));
        // Even a rapid 3rd click on the newly shown file must only select it, not open it.
        surface.OnPointerDown?.Invoke(MakePointer(row0, clickCount: 3, type: "pointerdown"));

        Assert.Equal([folderPath], opened);
    }

    // ── Bug 2: Context menu measured size helper is safe before mount ──

    [Fact]
    public void ContextMenuView_TryGetMeasuredSurfaceSize_ReturnsFalseBeforeMount()
    {
        var menu = new AwContextMenuView
        {
            IsNativePopupHost = true,
            Items = [new ContextMenuEntry("打开", null, () => { })]
        };
        Assert.False(menu.TryGetMeasuredSurfaceSize(out var w, out var h));
        Assert.Equal(0f, w);
        Assert.Equal(0f, h);
    }

    // ── Bug 3: Clicking a recent file selects it and scrolls it into view ──

    [Fact]
    public async Task OpenRecentFileAsync_SelectsTargetEntryAndScrollsIntoView()
    {
        var dir = Path.Combine(_tempRoot, "RecentTargetDir");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < 50; i++)
            File.WriteAllText(Path.Combine(dir, $"item-{i:D2}.txt"), "data");

        var targetPath = Path.Combine(dir, "item-42.txt");

        using var vm = CreateFileListViewModel();
        await vm.NavigateToAsync(dir);

        var scrollRequested = 0;
        vm.ScrollToSelectionRequested += () => scrollRequested++;

        await vm.OpenRecentFileAsync(targetPath);

        Assert.Single(vm.SelectedEntries);
        Assert.Equal(targetPath, vm.SelectedEntries[0].FullPath);
        Assert.True(scrollRequested >= 1);

        // Verify FastFileListView scrolls to reveal item-42.txt inside a 300px viewport.
        var listView = new FastFileListView
        {
            Entries = vm.Entries.ToList(),
            EntriesVersion = 1,
            CurrentDirectoryPath = dir,
            Mode = ViewMode.List,
            SelectedPath = targetPath,
            SelectedPaths = new HashSet<string>(StringComparer.Ordinal) { targetPath }
        };
        var surfaces = new List<DrawingSurface>();
        FindAll(BuildNode(listView), surfaces);
        PaintSurface(Assert.Single(surfaces), 800, 300);

        Assert.Equal(0f, listView.ScrollOffsetY);
        Assert.True(listView.ScrollToEntry(targetPath));
        Assert.True(listView.ScrollOffsetY > 0f);
        Assert.True(listView.TryGetEntryViewportY(targetPath, out var viewportY));
        Assert.InRange(viewportY, 0f, 300f - FastFileListView.RowHeight);
    }

    // ── Bug 4: Entering a subfolder and navigating back restores scroll offset & selection ──

    [Fact]
    public async Task NavigateIntoSubfolderAndBack_RestoresSavedScrollOffsetAndSelection()
    {
        var parentDir = Path.Combine(_tempRoot, "ParentDir");
        Directory.CreateDirectory(parentDir);
        for (var i = 0; i < 60; i++)
        {
            if (i == 35)
            {
                var sub = Path.Combine(parentDir, $"item-{i:D2}-folder");
                Directory.CreateDirectory(sub);
                File.WriteAllText(Path.Combine(sub, "child.txt"), "inside");
            }
            else
            {
                File.WriteAllText(Path.Combine(parentDir, $"item-{i:D2}.txt"), "file");
            }
        }

        var subFolderPath = Path.Combine(parentDir, "item-35-folder");
        using var vm = CreateFileListViewModel();
        await vm.NavigateToAsync(parentDir);

        var listView = new FastFileListView
        {
            Entries = vm.Entries.ToList(),
            EntriesVersion = 1,
            CurrentDirectoryPath = parentDir,
            Mode = ViewMode.List
        };
        var surfaces = new List<DrawingSurface>();
        FindAll(BuildNode(listView), surfaces);
        PaintSurface(Assert.Single(surfaces), 800, 300);

        // Wire CaptureNavigationAnchorRequested identically to MainShellView.
        vm.CaptureNavigationAnchorRequested += () =>
        {
            var selected = vm.SelectedEntries.FirstOrDefault();
            double? viewportY = selected != null && listView.TryGetEntryViewportY(selected.FullPath, out var vy)
                ? vy + 4d
                : null;
            vm.SaveCurrentNavigationAnchor(viewportY, listView.ScrollOffsetY);
        };

        // Scroll down so item-35-folder is mid-viewport, then select & enter it.
        var targetEntry = Assert.Single(vm.Entries, e => string.Equals(e.FullPath, subFolderPath, StringComparison.Ordinal));
        Assert.True(listView.ScrollToEntry(subFolderPath, preferredViewportY: 120f));
        var savedScrollBeforeEnter = listView.ScrollOffsetY;
        Assert.True(savedScrollBeforeEnter > 100f);
        Assert.True(listView.TryGetEntryViewportY(subFolderPath, out var savedViewportYBeforeEnter));

        vm.SelectedEntries.Clear();
        vm.SelectedEntries.Add(targetEntry);

        // Navigate into child folder -> resets scroll to top.
        await vm.NavigateToAsync(subFolderPath);
        Adopt(listView, new FastFileListView
        {
            Entries = vm.Entries.ToList(),
            EntriesVersion = 2,
            CurrentDirectoryPath = subFolderPath,
            SuppressScrollResetOnDirChange = false,
            Mode = ViewMode.List
        });
        Assert.Equal(0f, listView.ScrollOffsetY);

        // Navigate back -> must restore selection AND saved scroll position.
        await vm.NavigateBackAsync();
        Assert.Equal(parentDir, vm.CurrentPath);
        Assert.Equal(FileListViewModel.ScrollMode.RestoreNavigation, vm.ScrollBehaviorAfterLoad);
        Assert.NotNull(vm.RestoredNavigationScrollOffsetY);
        Assert.InRange(vm.RestoredNavigationScrollOffsetY!.Value, savedScrollBeforeEnter - 1, savedScrollBeforeEnter + 1);
        Assert.Single(vm.SelectedEntries);
        Assert.Equal(subFolderPath, vm.SelectedEntries[0].FullPath);

        var restoreReq = new FastFileListView.ScrollRestoreRequest(
            Token: 42,
            DirectoryPath: parentDir,
            EntriesVersion: 3,
            RestoreSavedViewport: true,
            SavedScrollOffsetY: (float)vm.RestoredNavigationScrollOffsetY!.Value,
            TargetEntryPath: vm.RestoredNavigationAnchorPath,
            TargetEntryName: vm.RestoredNavigationAnchorName,
            PreferredViewportY: vm.RestoredNavigationAnchorViewportY.HasValue
                ? (float)(vm.RestoredNavigationAnchorViewportY.Value - 4d)
                : null);

        // Stale child entries with an older EntriesVersion must not consume the restore request.
        Adopt(listView, new FastFileListView
        {
            Entries = vm.Entries.ToList(),
            EntriesVersion = 2,
            CurrentDirectoryPath = parentDir,
            SuppressScrollResetOnDirChange = true,
            PendingScrollRestore = restoreReq,
            Mode = ViewMode.List
        });
        Assert.False(listView.HasAppliedScrollRestore(restoreReq.Token));

        // Once the parent snapshot arrives, scroll position is restored BEFORE any deferred dispatcher tick or paint.
        Adopt(listView, new FastFileListView
        {
            Entries = vm.Entries.ToList(),
            EntriesVersion = 3,
            CurrentDirectoryPath = parentDir,
            SuppressScrollResetOnDirChange = true,
            PendingScrollRestore = restoreReq,
            Mode = ViewMode.List
        });
        Assert.True(listView.HasAppliedScrollRestore(restoreReq.Token));
        Assert.InRange(listView.ScrollOffsetY, savedScrollBeforeEnter - 1f, savedScrollBeforeEnter + 1f);
        Assert.True(listView.TryGetEntryViewportY(subFolderPath, out var restoredViewportY));
        Assert.InRange(restoredViewportY, savedViewportYBeforeEnter - 1f, savedViewportYBeforeEnter + 1f);

        // User scrolling afterwards must not snap back on repaint.
        listView.ScrollToOffset(0f);
        PaintSurface(Assert.Single(surfaces), 800, 300);
        Assert.Equal(0f, listView.ScrollOffsetY);

        // Brand-new FastFileListView (e.g. returning from Home/Gallery/Column) must paint its very first frame at the saved offset.
        var freshListView = new FastFileListView
        {
            Entries = vm.Entries.ToList(),
            EntriesVersion = 3,
            CurrentDirectoryPath = parentDir,
            SuppressScrollResetOnDirChange = true,
            PendingScrollRestore = restoreReq,
            Mode = ViewMode.List
        };
        var freshSurfaces = new List<DrawingSurface>();
        FindAll(BuildNode(freshListView), freshSurfaces);
        PaintSurface(Assert.Single(freshSurfaces), 800, 300);
        Assert.True(freshListView.HasAppliedScrollRestore(restoreReq.Token));
        Assert.InRange(freshListView.ScrollOffsetY, savedScrollBeforeEnter - 1f, savedScrollBeforeEnter + 1f);
        Assert.True(freshListView.TryGetEntryViewportY(subFolderPath, out var freshViewportY));
        Assert.InRange(freshViewportY, savedViewportYBeforeEnter - 1f, savedViewportYBeforeEnter + 1f);
    }

    private sealed class TabSnapshotHostShell : Component
    {
        public string CurrentDir { get; set; } = "/Users/me/Downloads";
        public IReadOnlyList<FileSystemEntry> Entries { get; set; } = [];
        public string? SelectedPath { get; set; }
        public FastFileListView.TabViewSnapshot? FileListSnapshot { get; set; }
        public int TabSwitchToken { get; set; }
        public FastFileListView? MountedList { get; private set; }
        public int AppliedToken { get; private set; } = -1;

        public void TriggerInvalidate() => Invalidate();

        protected override Node Build() => new Div
        {
            Key = "files-page",
            Children =
            {
                new FastFileListView
                {
                    Key = "fl:slot-0",
                    Entries = Entries,
                    EntriesVersion = 1,
                    Mode = ViewMode.List,
                    CurrentDirectoryPath = CurrentDir,
                    SelectedPath = SelectedPath,
                    SelectedPaths = SelectedPath != null ? new HashSet<string>([SelectedPath]) : new HashSet<string>(),
                    PendingTabSnapshot = FileListSnapshot,
                    TabSwitchToken = TabSwitchToken,
                    OnTabSnapshotApplied = token =>
                    {
                        AppliedToken = token;
                        if (TabSwitchToken == token)
                            FileListSnapshot = null;
                    },
                    TopInset = 38f,
                    OnBind = v => MountedList = v
                }
            }
        };
    }

    [Fact]
    public void TabSnapshot_FreshMount_RestoresImmediatelyClearsSnapshotAndDoesNotJumpOnFirstClick()
    {
        var dir = Path.Combine(_tempRoot, "Downloads");
        var entries = Enumerable.Range(0, 80)
            .Select(i => MakeEntry(Path.Combine(dir, i == 0 ? "app.log" : $"file_{i:D3}.bin")))
            .ToList();

        var shell = new TabSnapshotHostShell
        {
            CurrentDir = dir,
            Entries = entries,
            FileListSnapshot = new FastFileListView.TabViewSnapshot(
                DirectoryPath: dir,
                ScrollY: 420f,
                SelectionAnchorPath: entries[10].FullPath,
                ExpandedTreePaths: [],
                TreeChildrenCache: new(StringComparer.Ordinal),
                TreeHasChildrenCache: new(StringComparer.Ordinal)),
            TabSwitchToken = 2
        };

        var root = new UIRoot();
        root.Mount(shell);
        try
        {
            var list = shell.MountedList!;
            list.PaintCore(new TestTextEngine(), new DrawingContext(512), 800f, 300f);

            // Snapshot restored immediately on mount and cleared from host state.
            Assert.Equal(420f, list.ScrollOffsetY);
            Assert.Equal(2, shell.AppliedToken);
            Assert.Null(shell.FileListSnapshot);

            // User scrolls back to top and clicks app.log -> must stay at top, not snap back.
            list.ScrollToOffset(0f);
            shell.SelectedPath = entries[0].FullPath;
            shell.TriggerInvalidate();
            root.RunFrame();
            list.PaintCore(new TestTextEngine(), new DrawingContext(512), 800f, 300f);

            Assert.Equal(0f, list.ScrollOffsetY);
        }
        finally
        {
            root.Unmount();
        }
    }

    [Fact]
    public void TabSnapshot_MismatchedDirectory_ResetsToTopAndClearsSnapshotOnMount()
    {
        var dir = Path.Combine(_tempRoot, "Downloads");
        var otherDir = Path.Combine(_tempRoot, "OtherHugeFolder");
        var entries = Enumerable.Range(0, 80)
            .Select(i => MakeEntry(Path.Combine(dir, i == 0 ? "app.log" : $"file_{i:D3}.bin")))
            .ToList();

        var shell = new TabSnapshotHostShell
        {
            CurrentDir = dir,
            Entries = entries,
            FileListSnapshot = new FastFileListView.TabViewSnapshot(
                DirectoryPath: otherDir,
                ScrollY: 9999f,
                SelectionAnchorPath: Path.Combine(otherDir, "old.bin"),
                ExpandedTreePaths: [],
                TreeChildrenCache: new(StringComparer.Ordinal),
                TreeHasChildrenCache: new(StringComparer.Ordinal)),
            TabSwitchToken = 3
        };

        var root = new UIRoot();
        root.Mount(shell);
        try
        {
            var list = shell.MountedList!;
            list.PaintCore(new TestTextEngine(), new DrawingContext(512), 800f, 300f);

            Assert.Equal(0f, list.ScrollOffsetY);
            Assert.Equal(3, shell.AppliedToken);
            Assert.Null(shell.FileListSnapshot);

            // Clicking app.log afterwards must stay at 0.
            shell.SelectedPath = entries[0].FullPath;
            shell.TriggerInvalidate();
            root.RunFrame();
            list.PaintCore(new TestTextEngine(), new DrawingContext(512), 800f, 300f);

            Assert.Equal(0f, list.ScrollOffsetY);
        }
        finally
        {
            root.Unmount();
        }
    }

    [Fact]
    public void TabSnapshot_ReusedListAdoptProps_IgnoresMismatchedDirectoryAndInvokesAppliedCallback()
    {
        var dir = Path.Combine(_tempRoot, "Downloads");
        var otherDir = Path.Combine(_tempRoot, "OtherHugeFolder");
        var entries = Enumerable.Range(0, 80)
            .Select(i => MakeEntry(Path.Combine(dir, i == 0 ? "app.log" : $"file_{i:D3}.bin")))
            .ToList();

        var shell = new TabSnapshotHostShell
        {
            CurrentDir = dir,
            Entries = entries,
            TabSwitchToken = 1
        };

        var root = new UIRoot();
        root.Mount(shell);
        try
        {
            var list = shell.MountedList!;
            list.PaintCore(new TestTextEngine(), new DrawingContext(512), 800f, 300f);

            // Switch token with mismatched snapshot -> must stay at 0 and clear snapshot.
            shell.FileListSnapshot = new FastFileListView.TabViewSnapshot(
                DirectoryPath: otherDir,
                ScrollY: 9999f,
                SelectionAnchorPath: null,
                ExpandedTreePaths: [],
                TreeChildrenCache: new(StringComparer.Ordinal),
                TreeHasChildrenCache: new(StringComparer.Ordinal));
            shell.TabSwitchToken = 2;
            shell.TriggerInvalidate();
            root.RunFrame();
            list.PaintCore(new TestTextEngine(), new DrawingContext(512), 800f, 300f);

            Assert.Equal(0f, list.ScrollOffsetY);
            Assert.Equal(2, shell.AppliedToken);
            Assert.Null(shell.FileListSnapshot);

            // Switch token with matching snapshot -> restores once and clears snapshot.
            shell.FileListSnapshot = new FastFileListView.TabViewSnapshot(
                DirectoryPath: dir,
                ScrollY: 300f,
                SelectionAnchorPath: null,
                ExpandedTreePaths: [],
                TreeChildrenCache: new(StringComparer.Ordinal),
                TreeHasChildrenCache: new(StringComparer.Ordinal));
            shell.TabSwitchToken = 3;
            shell.TriggerInvalidate();
            root.RunFrame();
            list.PaintCore(new TestTextEngine(), new DrawingContext(512), 800f, 300f);

            Assert.Equal(300f, list.ScrollOffsetY);
            Assert.Equal(3, shell.AppliedToken);
            Assert.Null(shell.FileListSnapshot);
        }
        finally
        {
            root.Unmount();
        }
    }

    private FileListViewModel CreateFileListViewModel()
    {
        var trash = Path.Combine(_tempRoot, ".trash");
        Directory.CreateDirectory(trash);
        var fileService = new DeleteParityTests.FakeLocalFileService(_tempRoot, _tempRoot, trash);
        var sortFilter = new SortFilterViewModel();
        var navigation = new NavigationViewModel(fileService);
        var fileOps = new FileOpsViewModel(fileService: fileService);
        var search = new SearchViewModel();
        var archive = new ArchiveViewModel();
        var ai = new AiViewModel();
        var pinned = new PinnedFoldersViewModel();
        return new FileListViewModel(navigation, fileOps, search, archive, ai, pinned, sortFilter, fileService);
    }
}
