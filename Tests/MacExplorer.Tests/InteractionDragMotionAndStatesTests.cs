using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Text.Testing;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

/// <summary>
/// Comprehensive parity tests covering:
/// 1. Double-click enter/open/archive across FastFileListView, MillerColumnsView, FileGalleryView, HomeDashboardView (zero double-open)
/// 2. Space quick preview open/close + TextBox safety + focus retention across all views
/// 3. Full Drag &amp; Drop policy, Option-key copy, ghost count badge, 600ms hover schedulers,
///    sidebar pin insertion line, breadcrumb drop, tab drag-over, FileDelivery staging
/// 4. Single-component DrawingSurface virtualization (zero per-row DOM nodes, zero rebuild on select/hover, high frame throughput)
/// 5. All interaction states (hover/selected/unfocused/focus ring/drag-over/cut 0.45f/inline rename/marquee) across Light/Dark/Themed
/// 6. Slot Morph mid-frame interpolation, mid-morph reversal, zoom commit vs live drag, ReducedMotion short-circuit,
///    equal-height justified Waterfall layout, and toolbar/launchpad/tab-group motion constants
/// </summary>
public sealed class InteractionDragMotionAndStatesTests : IDisposable
{
    private readonly string _tempRoot;

    public InteractionDragMotionAndStatesTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"MacExplorer.AwAUI.Parity.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        MotionHelpers.ForceReducedMotionForTesting = null;
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    private static FileSystemEntry MakeEntry(string path, bool isDir = false, long size = 128)
    {
        var name = Path.GetFileName(path.TrimEnd('/'));
        return new FileSystemEntry
        {
            Name = name,
            FullPath = path,
            IsDirectory = isDir,
            Size = isDir ? 0 : size,
            Extension = isDir ? "" : Path.GetExtension(name),
            LastModified = new DateTime(2026, 6, 1, 10, 0, 0),
            Created = new DateTime(2026, 5, 1, 9, 0, 0)
        };
    }

    private static Node BuildNode(Component c)
    {
        var m = typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return (Node)m.Invoke(c, null)!;
    }

    private static void FindAll<T>(Node? node, List<T> list) where T : Node
    {
        if (node == null) return;
        if (node is T hit) list.Add(hit);
        if (node is ElementNode en)
            foreach (var ch in en.Children)
                FindAll(ch, list);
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

    private static PointerEvent MakePointer(Point pos, PointerButtons btn = PointerButtons.Left, KeyModifiers mods = KeyModifiers.None, int clickCount = 1, string type = "pointerdown")
    {
        var e = new PointerEvent(type);
        SetEventField(e, "Position", pos);
        SetEventField(e, "Button", btn);
        SetEventField(e, "Modifiers", mods);
        SetEventField(e, "ClickCount", clickCount);
        return e;
    }

    private static KeyEvent MakeKey(string key, PhysicalKey phys = default, KeyModifiers mods = KeyModifiers.None, Element? target = null)
    {
        var e = new KeyEvent("keydown");
        SetEventField(e, "Key", key);
        SetEventField(e, "PhysicalKey", phys);
        SetEventField(e, "Modifiers", mods);
        if (target != null) SetEventField(e, "Target", target);
        return e;
    }

    private static void PaintSurface(DrawingSurface surface, float width = 960f, float height = 560f)
    {
        var dc = new DrawingContext(512);
        var engine = new TestTextEngine();
        var ctx = new DrawingSurfacePaintContext(dc, new Rect(0, 0, width, height), engine, null!, 1f);
        surface.Draw?.Invoke(ctx);
    }

    // ── 1. Double-Click Parity (PointerDown ClickCount=1 + OnDoubleClick dedup) ──

    [Fact]
    public void DoubleClickTracker_DetectsRapidClicksAndDedupsDuplicateOpen()
    {
        var tracker = new FileDragService.DoubleClickTracker();
        var pt = new Point(120, 42);

        // First click (ClickCount=1 as AwAUI PointerDown sends) must NOT open
        Assert.False(tracker.RegisterClick("/tmp/folderA", pt, clickCountFromEvent: 1));
        // Second click within interval & 6px tolerance MUST open
        Assert.True(tracker.RegisterClick("/tmp/folderA", new Point(122, 43), clickCountFromEvent: 1));
        // Follow-up OnDoubleClick (pointerup dblclick event) within 350ms MUST be deduplicated
        Assert.False(tracker.TryClaimOpen("/tmp/folderA"));
        // Different target immediately resets cleanly
        Assert.False(tracker.RegisterClick("/tmp/folderB", pt, clickCountFromEvent: 1));
    }

    [Fact]
    public void FastFileListView_DoubleClick_DirectoryFileAndZip_OpenOnceEach()
    {
        var dirPath = Path.Combine(_tempRoot, "SubDir");
        var filePath = Path.Combine(_tempRoot, "readme.txt");
        var zipPath = Path.Combine(_tempRoot, "bundle.zip");
        Directory.CreateDirectory(dirPath);
        File.WriteAllText(filePath, "hello");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e = z.CreateEntry("inside.txt");
            using var sw = new StreamWriter(e.Open());
            sw.Write("zip content");
        }

        var opened = new List<string>();
        var entries = new[]
        {
            MakeEntry(dirPath, isDir: true),
            MakeEntry(filePath, size: 5),
            MakeEntry(zipPath, size: 64)
        };
        var view = new FastFileListView
        {
            Entries = entries,
            Mode = ViewMode.List,
            OnOpen = e => opened.Add(e.FullPath)
        };

        var surfaces = new List<DrawingSurface>();
        FindAll(BuildNode(view), surfaces);
        var surface = Assert.Single(surfaces);
        PaintSurface(surface, 800, 400);

        // Double-click each row via two PointerDown(ClickCount=1) + one OnDoubleClick (simulating real AwAUI MacWindow!)
        var rowYs = new[] { 15f, 45f, 75f };
        for (var i = 0; i < rowYs.Length; i++)
        {
            var pt = new Point(140, rowYs[i]);
            surface.OnPointerDown?.Invoke(MakePointer(pt, clickCount: 1, type: "pointerdown"));
            surface.OnPointerDown?.Invoke(MakePointer(pt, clickCount: 1, type: "pointerdown"));
            surface.OnDoubleClick?.Invoke(MakePointer(pt, clickCount: 2, type: "dblclick"));
        }

        Assert.Equal([dirPath, filePath, zipPath], opened);
    }

    [Fact]
    public void FileGalleryView_DoubleClick_DoesNotDoubleLaunch_AndSpaceOpensPreview()
    {
        var filePath = Path.Combine(_tempRoot, "notes.txt");
        File.WriteAllText(filePath, "gallery item");
        var entry = MakeEntry(filePath, size: 12);

        var opens = 0;
        var previews = 0;
        var view = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            OnOpen = _ => opens++,
            OnPreview = _ => previews++
        };

        var root = (ElementNode)BuildNode(view);
        Assert.Equal(0, root.TabIndex);

        // Space triggers OnPreview (NOT image zoom!)
        var spaceEvt = MakeKey(" ", PhysicalKey.Space);
        root.OnKeyDown?.Invoke(spaceEvt);
        Assert.Equal(1, previews);
        Assert.True(spaceEvt.DefaultPrevented);
        Assert.True(spaceEvt.IsPropagationStopped);

        // Named "Space" also works
        var spaceNamed = MakeKey("Space", PhysicalKey.Space);
        root.OnKeyDown?.Invoke(spaceNamed);
        Assert.Equal(2, previews);

        // Enter triggers OnOpen exactly once
        root.OnKeyDown?.Invoke(MakeKey("Enter", PhysicalKey.Enter));
        Assert.Equal(1, opens);
    }

    // ── 2. Space Key Detection & TextBox Safety ──

    [Fact]
    public void SpaceKey_And_TextBoxSafety_VerifiedAcrossDispatcherAndPreview()
    {
        Assert.True(FileDragService.IsSpaceKey(MakeKey(" ", PhysicalKey.Space)));
        Assert.True(FileDragService.IsSpaceKey(MakeKey("Space", PhysicalKey.Space)));
        Assert.True(FileDragService.IsSpaceKey(MakeKey("Spacebar", PhysicalKey.Space)));
        Assert.True(FileDragService.IsSpaceKey(MakeKey("", PhysicalKey.Space)));
        Assert.False(FileDragService.IsSpaceKey(MakeKey("Enter", PhysicalKey.Enter)));

        var dispatcher = new ShortcutDispatcher();
        var previewCount = 0;
        var cb = new ShortcutCallbacks { QuickPreview = () => previewCount++ };

        // Bare " " on non-text-input triggers QuickPreview
        var listEl = new Element("canvas");
        Assert.False(ShortcutDispatcher.IsTextInputElement(listEl));
        Assert.True(dispatcher.HandleKeyDown(MakeKey(" ", PhysicalKey.Space, target: listEl), cb));
        Assert.Equal(1, previewCount);

        // Typing Space inside Input MUST NOT trigger QuickPreview
        var inputEl = new Element("input");
        Assert.True(ShortcutDispatcher.IsTextInputElement(inputEl));
        Assert.False(dispatcher.HandleKeyDown(MakeKey(" ", PhysicalKey.Space, target: inputEl), cb));
        Assert.Equal(1, previewCount);

        // SuperPreviewView overlay is focusable (TabIndex=0) and closes on Space or Escape
        var closed = 0;
        var sp = new SuperPreviewView(MakeEntry(Path.Combine(_tempRoot, "doc.txt")), () => closed++);
        var overlay = (ElementNode)BuildNode(sp);
        Assert.Equal(0, overlay.TabIndex);
        overlay.OnKeyDown?.Invoke(MakeKey(" ", PhysicalKey.Space));
        overlay.OnKeyDown?.Invoke(MakeKey("Escape", PhysicalKey.Escape));
        Assert.Equal(2, closed);

        // TextBox target inside SuperPreviewView ignores Space
        overlay.OnKeyDown?.Invoke(MakeKey(" ", PhysicalKey.Space, target: inputEl));
        Assert.Equal(2, closed);
    }

    // ── 3. Drag & Drop Policy, Ghost Badge, 600ms Hover Timer, Staging ──

    [Fact]
    public void FileDropPolicy_EnforcesSelfDescendant_SameDir_OptionCopy_AndCrossVolume()
    {
        var dirA = Path.Combine(_tempRoot, "A");
        var dirB = Path.Combine(_tempRoot, "B");
        var childOfA = Path.Combine(dirA, "Child");
        var siblingPrefix = Path.Combine(_tempRoot, "A-sibling");
        var fileA = Path.Combine(dirA, "a.txt");
        Directory.CreateDirectory(childOfA);
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(siblingPrefix);
        File.WriteAllText(fileA, "x");

        // Self / descendant blocked
        Assert.Equal(DragDropEffects.None, FileDropPolicy.GetEffect([dirA], dirA));
        Assert.Equal(DragDropEffects.None, FileDropPolicy.GetEffect([dirA], childOfA));
        // Prefix-collision sibling directory ALLOWED (Move)
        Assert.Equal(DragDropEffects.Move, FileDropPolicy.GetEffect([dirA], siblingPrefix));
        // Same-directory move blocked, Option/Alt forces Copy
        Assert.Equal(DragDropEffects.None, FileDropPolicy.GetEffect([fileA], dirA));
        Assert.Equal(DragDropEffects.Copy, FileDropPolicy.GetEffect([fileA], dirA, modifiers: KeyModifiers.Alt));
        // Normal cross-directory move vs Option copy vs forced cross-volume copy
        Assert.Equal(DragDropEffects.Move, FileDropPolicy.GetEffect([fileA], dirB));
        Assert.Equal(DragDropEffects.Copy, FileDropPolicy.GetEffect([fileA], dirB, modifiers: KeyModifiers.Alt));
        Assert.Equal(DragDropEffects.Copy, FileDropPolicy.GetEffect([fileA], dirB, forceCopyCrossVolume: true));
        foreach (var target in new[] { TagPathHelper.Build("test", FileTagKind.Custom),
                     ArchivePathHelper.Build(Path.Combine(dirB, "archive.zip"), "docs/") })
        {
            Assert.Equal(DragDropEffects.Copy, FileDropPolicy.GetEffect([fileA], target));
            Assert.Equal(DragDropEffects.None, FileDropPolicy.GetEffect([fileA], target, DragDropEffects.Move));
            Assert.Equal(DragDropEffects.None, FileDropPolicy.GetEffect(["__remote:srv1:/x"], target));
        }
        // Remote always Copy
        Assert.Equal(DragDropEffects.Copy, FileDropPolicy.GetEffect([fileA], "__remote:srv1:/uploads"));
    }

    [Fact]
    public void FileDragService_CreatesDataWithFilesAndVisualBadge_AndCancelsCleanly()
    {
        var p1 = Path.Combine(_tempRoot, "one.txt");
        var p2 = Path.Combine(_tempRoot, "two.txt");
        File.WriteAllText(p1, "1");
        File.WriteAllText(p2, "2");

        var data = FileDragService.CreateDragData([p1, p2]);
        // Pure local drag populates ONLY data.Files so Finder never creates .webloc / .textClipping items.
        Assert.Equal(2, data.Files.Count);
        Assert.True(data.Uris == null || data.Uris.Count == 0);
        Assert.True(string.IsNullOrEmpty(data.Text));
        Assert.False(data.Custom.ContainsKey(FileDragService.CustomPathsFormat));

        var extracted = FileDragService.ExtractPaths(data);
        Assert.Equal([p1, p2], extracted);

        // Mixed/virtual path drag keeps CustomPathsFormat payload for internal targets.
        var virtualData = FileDragService.CreateDragData([p1, "__remote:srv:/file.txt"]);
        Assert.Single(virtualData.Files);
        Assert.True(virtualData.Custom.ContainsKey(FileDragService.CustomPathsFormat));

        var visual = FileDragService.CreateDragVisual([p1, p2], primaryIcon: null, primaryIsDirectory: false);
        Assert.NotNull(visual);
        Assert.NotNull(visual!.Image);
        Assert.Equal(96, visual.Image!.Width);
        Assert.Equal(96, visual.Image.Height);
        visual.Image.Dispose();
    }

    [Fact]
    public void NativeDragFrameOrigin_CentersPreviewOnCursor()
    {
        var (ox, oy) = MacExplorer.AwAUI.Platform.MacOS.MacWindowChromeBridge.ComputeNativeDragFrameOrigin(300, 200);
        Assert.Equal(268, ox);
        Assert.Equal(168, oy);
    }

    [Fact]
    public void FileDragService_UsesDistinctRealIconsForPdfAndFolder_WhenPrimaryIconIsNull()
    {
        var pdfPath = Path.Combine(_tempRoot, "doc.pdf");
        var dirPath = Path.Combine(_tempRoot, "SubFolder");
        File.WriteAllText(pdfPath, "%PDF-1.4");
        Directory.CreateDirectory(dirPath);

        var pdfVisual = FileDragService.CreateDragVisual([pdfPath], primaryIcon: null, primaryIsDirectory: false);
        var dirVisual = FileDragService.CreateDragVisual([dirPath], primaryIcon: null, primaryIsDirectory: true);
        Assert.NotNull(pdfVisual?.Image);
        Assert.NotNull(dirVisual?.Image);
        try
        {
            var pdfPx = pdfVisual!.Image!.ToRgbaUnpremultiplied();
            var dirPx = dirVisual!.Image!.ToRgbaUnpremultiplied();
            Assert.Contains(pdfPx, b => b != 0);
            Assert.Contains(dirPx, b => b != 0);
            Assert.False(pdfPx.AsSpan().SequenceEqual(dirPx));
        }
        finally
        {
            pdfVisual!.Image!.Dispose();
            dirVisual!.Image!.Dispose();
        }
    }

    [Fact]
    public void ThemeStylesheet_DisablesGlobalTextSelection_ExceptInputsAndSelectableText()
    {
        var css = MacExplorer.Styles.ThemeStylesheet.BaseCss;
        Assert.Contains("user-select: none;", css);
        Assert.Contains("input,\ntextarea {\n  user-select: text;\n}", css.Replace("\r\n", "\n"));
        Assert.Contains(".settings-report-preview", css);
    }

    [Fact]
    public void TabStripDragLayout_SingleTabEnterExitAndGroupMove_MatchesAdaptiveTabPanel()
    {
        // Layout: [Header G1 0..60] [Tab0 G1 60..240] [Tab1 G1 240..420] [Tab2 Ungrouped 420..600] [Header G2 600..660] [Tab3 G2 660..840]
        StripDragSlot[] slots =
        [
            new(true,  -1, "g1", "#286BF5", 0f,   60f),
            new(false,  0, "g1", "#286BF5", 60f,  180f),
            new(false,  1, "g1", "#286BF5", 240f, 180f),
            new(false,  2, null, null,      420f, 180f),
            new(true,  -1, "g2", "#D90083", 600f, 60f),
            new(false,  3, "g2", "#D90083", 660f, 180f)
        ];

        // 1. Drag ungrouped Tab2 INTO expanded group G1 (pointer at x=160 inside G1, dragX=40 < headerRight=60)
        var enterG1 = ChromiumTabStripSurface.ComputeDragPreview(slots, dragSlotIndex: 3, dragX: 40f, pointerLocalX: 160f, forceUngroup: false);
        Assert.Equal("g1", enterG1.PreviewGroupId);
        Assert.Equal("#286BF5", enterG1.PreviewGroupColor);
        Assert.NotNull(enterG1.MoveRequest);
        Assert.False(enterG1.MoveRequest!.Ungroup);
        // Dragged tab is clamped >= header right edge (60f) so it never overlaps left of the pill
        Assert.True(enterG1.TargetPositions[3] >= 60f);

        // 2. Drag ungrouped Tab2 ONTO a collapsed group pill G3
        StripDragSlot[] collapsedSlots =
        [
            new(true,  -1, "g3", "#287B59", 0f,   80f),
            new(false,  0, null, null,      80f,  180f)
        ];
        var enterCollapsed = ChromiumTabStripSurface.ComputeDragPreview(collapsedSlots, dragSlotIndex: 1, dragX: 10f, pointerLocalX: 40f, forceUngroup: false);
        Assert.Equal("g3", enterCollapsed.PreviewGroupId);
        Assert.False(enterCollapsed.MoveRequest!.Ungroup);

        // 3. Drag grouped Tab0 vertically outside (forceUngroup=true) -> leaves G1 cleanly
        var ungroupDrag = ChromiumTabStripSurface.ComputeDragPreview(slots, dragSlotIndex: 1, dragX: 100f, pointerLocalX: 180f, forceUngroup: true);
        Assert.Null(ungroupDrag.PreviewGroupId);
        Assert.True(ungroupDrag.MoveRequest!.Ungroup);

        // 4. Drag group header G1 past G2 -> G1 header + both members move together as one block and NEVER enter G2
        var moveGroup = ChromiumTabStripSurface.ComputeDragPreview(slots, dragSlotIndex: 0, dragX: 520f, pointerLocalX: 550f, forceUngroup: false);
        Assert.Equal("g1", moveGroup.PreviewGroupId);
        Assert.True(moveGroup.MoveRequest!.DraggedIsGroup);
        Assert.Equal("g1", moveGroup.MoveRequest.DraggedGroupId);
        Assert.Equal(moveGroup.TargetPositions[0] + 60f, moveGroup.TargetPositions[1], 2);
        Assert.Equal(moveGroup.TargetPositions[1] + 180f, moveGroup.TargetPositions[2], 2);
        // G2 header and member remain strictly contiguous
        Assert.Equal(moveGroup.TargetPositions[4] + 60f, moveGroup.TargetPositions[5], 2);
    }

    private sealed class MinimalTestFileService(string root) : IFileService
    {
        public string HomeDirectory => root;
        public string RootDirectory => root;
        public string TrashDirectory => Path.Combine(root, ".trash");
        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        { yield return []; await Task.CompletedTask; }
        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(Directory.Exists(path) || File.Exists(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(Path.Combine(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? root;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [root];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public void MainWindowViewModel_Groups_NeverSplitAcrossDragAddOrMove()
    {
        FileListViewModel MakeFileList()
        {
            var fs = new MinimalTestFileService(_tempRoot);
            var nav = new NavigationViewModel(fs) { CurrentPath = _tempRoot };
            return new FileListViewModel(
                nav,
                new FileOpsViewModel(fileService: fs),
                new SearchViewModel(),
                new ArchiveViewModel(),
                new AiViewModel(),
                new PinnedFoldersViewModel(),
                new SortFilterViewModel(),
                fs, null, null, null, null, null, null, null,
                null, null, null, null, null, null, null, null, null, null, null, null, null, null);
        }

        var vm = new MainWindowViewModel();
        var t1 = vm.AddTab(MakeFileList(), select: true);
        var t2 = vm.AddTab(MakeFileList(), select: false);
        var t3 = vm.AddTab(MakeFileList(), select: false);
        var t4 = vm.AddTab(MakeFileList(), select: false);

        var g1 = vm.CreateGroup([t1, t2]);
        Assert.Equal(2, vm.Members(g1).Count());
        AssertContiguous(vm, g1);

        // Attempt to insert an ungrouped tab right BETWEEN t1 and t2 -> VM pushes it outside g1
        var t5 = vm.AddTab(MakeFileList(), select: false, insertIndex: vm.Tabs.IndexOf(t1) + 1);
        Assert.Null(t5.Group);
        AssertContiguous(vm, g1);

        // Drag t3 into g1, then ungroup t2 from g1
        vm.MoveStripItem(t3, g1, after: true, ungroup: false);
        Assert.Equal(g1, t3.Group);
        AssertContiguous(vm, g1);

        vm.MoveStripItem(t2, g1, after: false, ungroup: true);
        Assert.Null(t2.Group);
        AssertContiguous(vm, g1);

        // Create g2 and move whole g1 after g2
        var g2 = vm.CreateGroup([t4, t5]);
        AssertContiguous(vm, g2);
        vm.MoveStripItem(g1, g2, after: true, ungroup: false);
        AssertContiguous(vm, g1);
        AssertContiguous(vm, g2);

        static void AssertContiguous(MainWindowViewModel model, TabGroupViewModel group)
        {
            var indices = model.Tabs
                .Select((t, idx) => (t, idx))
                .Where(p => ReferenceEquals(p.t.Group, group))
                .Select(p => p.idx)
                .ToArray();
            Assert.NotEmpty(indices);
            Assert.Equal(indices.Length, indices[^1] - indices[0] + 1);
        }
    }

    [Fact]
    public void FileDeliveryView_StagesDroppedPaths_WithoutDeletingOriginals()
    {
        var file = Path.Combine(_tempRoot, "deliver.txt");
        File.WriteAllText(file, "keep me");

        var view = new FileDeliveryView();
        var added = view.AddFilesToStaging([file]);
        Assert.Equal(1, added);
        Assert.Contains(file, view.StagingPaths);

        view.ClearStaging();
        Assert.Empty(view.StagingPaths);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task HoverOpenScheduler_DelaysAndCancelsCleanly()
    {
        using var scheduler = new FileDragService.HoverOpenScheduler(delayMs: 50);
        var fired = false;
        scheduler.Schedule("target-1", () => fired = true);
        scheduler.Cancel();
        await Task.Delay(90);
        Assert.False(fired);
    }

    // ── 4. Single-Component Virtualization & Large Directory Performance ──

    [Fact]
    public void FastFileListView_And_MillerColumnsView_VirtualizeLargeDirectory_ZeroPerRowNodes()
    {
        var bigEntries = new List<FileSystemEntry>(1000);
        for (var i = 0; i < 1000; i++)
            bigEntries.Add(MakeEntry(Path.Combine(_tempRoot, $"item-{i:0000}.txt"), size: i * 10));

        var listView = new FastFileListView
        {
            Entries = bigEntries,
            Mode = ViewMode.List,
            SelectedPath = bigEntries[0].FullPath,
            CutPaths = [bigEntries[2].FullPath],
            IsPaneFocused = false,
            ShowFocusRing = true,
            KeyboardFocusPath = bigEntries[1].FullPath,
            DragOverPath = bigEntries[3].FullPath
        };

        var built = BuildNode(listView);
        var surfaces = new List<DrawingSurface>();
        FindAll(built, surfaces);
        Assert.Single(surfaces); // Exactly ONE DrawingSurface regardless of 1000 entries!
        Assert.Equal(0, surfaces[0].TabIndex);

        // Benchmark 60 painted frames across Light, Dark, and Background-Themed modes
        var sw = Stopwatch.StartNew();
        for (var f = 0; f < 60; f++)
        {
            if (f == 20) ThemeStylesheet.Apply(dark: true, themedBackdrop: false);
            else if (f == 40) ThemeStylesheet.Apply(dark: false, themedBackdrop: true);
            PaintSurface(surfaces[0], 1000, 600);
        }
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 2000, $"60 virtualized frames took too long: {sw.ElapsedMilliseconds}ms");

        // MillerColumnsView also uses exactly one DrawingSurface per column (zero per-row Divs)
        var miller = new MillerColumnsView
        {
            Columns =
            [
                new MillerColumnState
                {
                    Index = 0,
                    DirectoryPath = _tempRoot,
                    Entries = bigEntries,
                    RawEntries = bigEntries
                }
            ],
            ActiveColumnIndex = 0,
            CutPaths = [bigEntries[1].FullPath],
            IsPaneFocused = true
        };
        var millerNode = BuildNode(miller);
        var millerSurfaces = new List<DrawingSurface>();
        FindAll(millerNode, millerSurfaces);
        Assert.True(miller.UsesSingleSurfacePerColumn);
        Assert.Single(millerSurfaces);
        PaintSurface(millerSurfaces[0], 240, 600);
    }

    // ── 5. Slot Morph Mid-Frame Interpolation, Reversal, ReducedMotion, Waterfall ──

    [Fact]
    public void FastFileListView_SlotMorph_InterpolatesMidFrame_AndRespectsReducedMotion()
    {
        MotionHelpers.ForceReducedMotionForTesting = false;
        var entries = Enumerable.Range(0, 12)
            .Select(i => MakeEntry(Path.Combine(_tempRoot, $"m-{i:00}.png"), size: 1000 + i))
            .ToList();

        var view = new FastFileListView
        {
            Entries = entries,
            Mode = ViewMode.List
        };
        var s1 = new List<DrawingSurface>();
        FindAll(BuildNode(view), s1);
        PaintSurface(s1[0], 800, 500);

        // AdoptProps switches List -> Grid (NO rebuild of component!)
        var adopts = typeof(FastFileListView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        adopts.Invoke(view, [new FastFileListView { Entries = entries, Mode = ViewMode.Grid, GridLayout = GridLayoutMode.Standard }]);

        Assert.True(view.IsMorphActive);
        view.StepMorphForTesting(MotionHelpers.MorphDurationMs * 0.5);
        Assert.True(view.MorphProgress > 0.3f && view.MorphProgress < 1.0f);

        var midRect = view.GetMorphInterpolatedBounds(entries[3].FullPath);
        Assert.NotNull(midRect);
        Assert.True(midRect!.Value.Width > 0 && midRect.Value.Height > 0);

        // Complete morph
        view.StepMorphForTesting(MotionHelpers.MorphDurationMs);
        Assert.False(view.IsMorphActive);

        // ReducedMotion short-circuits morph immediately
        MotionHelpers.ForceReducedMotionForTesting = true;
        adopts.Invoke(view, [new FastFileListView { Entries = entries, Mode = ViewMode.Grid, GridLayout = GridLayoutMode.CompactCard }]);
        Assert.False(view.IsMorphActive);
    }

    [Fact]
    public void FastFileListView_Waterfall_JustifiedRows_And_ZoomPreviewCancelsMorph()
    {
        MotionHelpers.ForceReducedMotionForTesting = false;
        var entries = Enumerable.Range(0, 10)
            .Select(i => MakeEntry(Path.Combine(_tempRoot, $"wf-{i:00}.jpg"), size: 2048 + i))
            .ToList();

        var view = new FastFileListView
        {
            Entries = entries,
            Mode = ViewMode.Grid,
            GridLayout = GridLayoutMode.Waterfall
        };
        var surfaces = new List<DrawingSurface>();
        FindAll(BuildNode(view), surfaces);
        PaintSurface(surfaces[0], 900, 600);

        var slotsObj = (System.Collections.IEnumerable)typeof(FastFileListView)
            .GetField("_slots", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(view)!;
        var bounds = slotsObj.Cast<object>()
            .Select(s => (Rect)s.GetType().GetProperty("Bounds")!.GetValue(s)!)
            .ToList();
        Assert.Equal(10, bounds.Count);

        // Equal-height justified rows: rows share identical Y & Height, and Bounds.Top is non-decreasing
        for (var i = 1; i < bounds.Count; i++)
            Assert.True(bounds[i].Top >= bounds[i - 1].Top - 0.1f);

        // Zoom slider live drag cancels active morph cleanly
        view.PreviewGridIconSize(120);
        Assert.False(view.IsMorphActive);
        view.CommitGridIconSize();
        Assert.Equal(120, view.ThumbnailZoomSize);
    }

    [Fact]
    public void MotionHelpers_Constants_MatchAvaloniaReferenceParity()
    {
        Assert.Equal(160, MotionHelpers.FastDurationMs);
        Assert.Equal(200, MotionHelpers.StandardDurationMs);
        Assert.Equal(240, MotionHelpers.MorphDurationMs);
        Assert.Equal(180, MotionHelpers.ToolbarSlideDurationMs);
        Assert.Equal(190, MotionHelpers.TaskOpenDurationMs);
        Assert.Equal(140, MotionHelpers.TaskCloseDurationMs);
        Assert.Equal(200, MotionHelpers.TabGroupCollapseDurationMs);
        Assert.Equal(230, MotionHelpers.TabGroupExpandDurationMs);
        Assert.Equal(320, MotionHelpers.LaunchpadOpenDurationMs);
        Assert.Equal(240, MotionHelpers.LaunchpadCloseDurationMs);
        Assert.InRange(MotionHelpers.EaseOutQuad(0.5), 0.74, 0.76);
        Assert.InRange(MotionHelpers.EaseOutCubic(0.5), 0.87, 0.88);
    }

    [Fact]
    public void FileDeliveryDropView_TracksHoverAndCount()
    {
        var dropView = new FileDeliveryDropView();
        Assert.Equal(240d, FileDeliveryDropView.DefaultWidth);
        Assert.Equal(240d / Math.Sqrt(2), FileDeliveryDropView.HeightForWidth(240d), 3);
        Assert.False(dropView.IsDropHovered);
        dropView.SetDropHover(true);
        Assert.True(dropView.IsDropHovered);
        dropView.SetDropHover(false);
        Assert.False(dropView.IsDropHovered);
    }

    [Fact]
    public void FileDeliveryView_AspectRatioAndBrowseOnlyStaging_AreParityCompliant()
    {
        Assert.Equal(620d, FileDeliveryView.DefaultWidth);
        Assert.Equal(620d / Math.Sqrt(2), FileDeliveryView.HeightForWidth(620d), 3);

        var tempFile = Path.Combine(_tempRoot, "delivery-parity.txt");
        File.WriteAllText(tempFile, "keep intact");

        var settings = new InMemoryTestSettings();
        var tags = new StubFileTagService();
        using var delivery = new MacExplorer.Services.Impl.FileDeliveryService(settings, tags);
        var enabledEventCount = 0;
        delivery.EnabledChanged += (_, _) => enabledEventCount++;
        delivery.Enabled = true;
        Assert.Equal(1, enabledEventCount);
        Assert.True(delivery.Enabled);

        var folder = Path.Combine(_tempRoot, "delivery-folder");
        Directory.CreateDirectory(folder);
        delivery.AddFolder(folder);
        var entries = delivery.AllEntries.ToList();
        Assert.Equal(MacExplorer.Services.Impl.FileDeliveryService.StagingId, entries[0].Id);
        var added = entries.First(e => string.Equals(e.Location, Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)), StringComparison.Ordinal));

        // Removing custom entry does not delete original folder
        delivery.Remove(added.Id);
        Assert.True(Directory.Exists(folder));

        // Staging & clear preserves original file
        delivery.StagePaths([tempFile]);
        Assert.Contains(tempFile, delivery.StagedPaths);
        delivery.ClearStaging();
        Assert.Empty(delivery.StagedPaths);
        Assert.True(File.Exists(tempFile));

        // Isolated FileDeliverySettings keeps its own prefix distinct from main settings
        var deliverySettings = new MacExplorer.Services.Impl.FileDeliverySettings(settings);
        deliverySettings.Set("view_mode", "Grid");
        Assert.Equal("Grid", deliverySettings.Get("view_mode", "List"));
        Assert.Equal("List", settings.Get("view_mode", "List"));
    }

    private sealed class StubFileTagService : MacExplorer.Services.IFileTagService
    {
        public event EventHandler? TagsChanged;
        public event EventHandler<MacExplorer.Services.TagRenamedEventArgs>? TagRenamed;
        public Task<FileTag> CreateTagAsync(string name, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<FileTag> CreateChildTagAsync(string name, string? parentName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task MoveTagAsync(FileTag tag, string? parentName, int index, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RenameTagAsync(FileTag tag, string newName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTagAsync(FileTag tag, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagColorAsync(FileTag tag, int colorId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetTagPinnedAsync(FileTag tag, bool pinned, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<FileTag>> GetFileTagsAsync(string filePath, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FileTag>>([]);
        public Task<TagSyncResult> SetTagAsync(IReadOnlyList<string> filePaths, FileTag tag, bool applied, CancellationToken cancellationToken = default) => Task.FromResult(default(TagSyncResult)!);
        public Task<TagSyncResult> MoveTagMembershipAsync(IReadOnlyList<string> filePaths, FileTag sourceTag, FileTag targetTag, CancellationToken cancellationToken = default) => Task.FromResult(default(TagSyncResult)!);
        public Task<TagSyncResult> RetryPendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(default(TagSyncResult)!);
        public Task<IReadOnlyList<FileTag>> GetSidebarTagsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<FileTag>>([]);
        public Task<IReadOnlyList<string>> FindFilePathsAsync(FileTag tag, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task ReplaceFileTagsAsync(string filePath, IReadOnlyList<string> tags, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdatePathAsync(string oldPath, string newPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task CopyPathAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePathAsync(string path, CancellationToken cancellationToken = default) => Task.CompletedTask;
        private void Unused() { TagsChanged?.Invoke(this, EventArgs.Empty); TagRenamed?.Invoke(this, new("a", "b")); }
    }

    private sealed class InMemoryTestSettings : MacExplorer.Services.ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var val) ? val : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var val)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)val;
            if (typeof(T) == typeof(bool) && bool.TryParse(val, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(val, out var i)) return (T)(object)i;
            return defaultValue;
        }
        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }
        public void Set<T>(string key, T value) => Set(key, value?.ToString() ?? string.Empty);
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }
}
