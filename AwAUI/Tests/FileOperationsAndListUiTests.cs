using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class FileOperationsAndListUiTests : IDisposable
{
    private readonly string _tempRoot;

    public FileOperationsAndListUiTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"MacExplorer.AwAUI.C1.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    private string CreateSubDir(string name)
    {
        var path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static FileSystemEntry MakeEntry(
        string fullPath,
        bool isDirectory = false,
        long size = 0,
        DateTime? lastModified = null,
        DateTime? created = null)
    {
        var name = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var ext = isDirectory ? string.Empty : Path.GetExtension(name);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = fullPath,
            IsDirectory = isDirectory,
            Size = size,
            Extension = ext,
            LastModified = lastModified ?? new DateTime(2025, 5, 10, 12, 0, 0),
            Created = created ?? new DateTime(2025, 5, 1, 9, 0, 0)
        };
    }

    private static FileOperationsCoordinator CreateCoordinator(
        List<string>? selected = null,
        List<string>? pendingRenames = null)
        => new(
            services: null,
            getActiveList: () => null!,
            onSelectPath: p => selected?.Add(p),
            onPendingRename: p => pendingRenames?.Add(p));

    private static Node InvokeBuild(global::AwAUI.UI.Component component)
    {
        var method = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Build method not found on {component.GetType().Name}.");
        return (Node)method.Invoke(component, null)!;
    }

    private static object? GetField(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        return field.GetValue(target);
    }

    private static void SetField(object target, string fieldName, object? value)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        field.SetValue(target, value);
    }

    private static T InvokePrivate<T>(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Method '{methodName}' not found on {target.GetType().Name}.");
        return (T)method.Invoke(target, args)!;
    }

    private static void InvokePrivateVoid(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Method '{methodName}' not found on {target.GetType().Name}.");
        method.Invoke(target, args);
    }

    private static T GetSlotProp<T>(object slot, string propName)
        => (T)slot.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(slot)!;

    private static List<object> GetSlots(FastFileListView view)
    {
        var raw = (System.Collections.IEnumerable)GetField(view, "_slots")!;
        return raw.Cast<object>().ToList();
    }

    private static void FindAll<T>(Node? node, List<T> results) where T : Node
    {
        if (node == null) return;
        if (node is T match) results.Add(match);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                FindAll(child, results);
        }
    }

    private static Element MakeOffsetTarget(Rect rect)
    {
        var el = new Element("div");
        var backing = typeof(Element).GetField("<BoundingRect>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BoundingRect backing field not found on Element.");
        backing.SetValue(el, rect);
        return el;
    }

    private static void SetEventField<T>(T evt, string name, object? value)
    {
        var type = typeof(T);
        var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true)
        {
            prop.SetValue(evt, value);
            return;
        }
        var backing = type.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backing != null)
        {
            backing.SetValue(evt, value);
            return;
        }
        var field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (field != null)
        {
            field.SetValue(evt, value);
            return;
        }
        throw new InvalidOperationException($"Cannot set '{name}' on {type.Name}.");
    }

    private static PointerEvent MakePointerEvent(
        Point windowPos,
        Element? currentTarget = null,
        PointerButtons button = PointerButtons.Left,
        KeyModifiers modifiers = KeyModifiers.None,
        int clickCount = 1,
        string type = "pointermove")
    {
        var evt = new PointerEvent(type);
        SetEventField(evt, "Position", windowPos);
        SetEventField(evt, "Button", button);
        SetEventField(evt, "Modifiers", modifiers);
        SetEventField(evt, "ClickCount", clickCount);
        if (currentTarget != null)
            SetEventField(evt, "CurrentTarget", currentTarget);
        return evt;
    }

    private static KeyEvent MakeKeyEvent(string key, KeyModifiers modifiers = KeyModifiers.None, string? text = null)
    {
        var evt = new KeyEvent("keydown");
        SetEventField(evt, "Key", key);
        SetEventField(evt, "Modifiers", modifiers);
        if (text != null)
            SetEventField(evt, "Text", text);
        return evt;
    }

    // 1. Create folder & .txt/.md/.json files with unique names & undo
    [Fact]
    public async Task FileOps_CreateFolderAndFile_CreatesUniqueNamesAndSupportsUndo()
    {
        var workDir = CreateSubDir("create-test");
        var selected = new List<string>();
        var pending = new List<string>();
        var ops = CreateCoordinator(selected, pending);

        var folder1 = await ops.CreateFolderAsync(workDir, "新建文件夹");
        var folder2 = await ops.CreateFolderAsync(workDir, "新建文件夹");
        var txt1 = await ops.CreateFileAsync(workDir, ".txt");
        var txt2 = await ops.CreateFileAsync(workDir, ".txt");
        var md = await ops.CreateFileAsync(workDir, ".md");
        var json = await ops.CreateFileAsync(workDir, ".json");

        Assert.NotNull(folder1);
        Assert.NotNull(folder2);
        Assert.NotNull(txt1);
        Assert.NotNull(txt2);
        Assert.NotNull(md);
        Assert.NotNull(json);

        Assert.True(Directory.Exists(folder1));
        Assert.True(Directory.Exists(folder2));
        Assert.Equal("新建文件夹", Path.GetFileName(folder1));
        Assert.Equal("新建文件夹 2", Path.GetFileName(folder2));

        Assert.True(File.Exists(txt1));
        Assert.True(File.Exists(txt2));
        Assert.NotEqual(txt1, txt2);
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(txt1!));
        Assert.Equal("# 新建文档\n\n", await File.ReadAllTextAsync(md!));
        Assert.Equal("{\n  \n}\n", await File.ReadAllTextAsync(json!));
        Assert.Equal(6, selected.Count);
        Assert.Equal(6, pending.Count);
        Assert.True(ops.CanUndo);

        // Undo all 6 creations cleanly
        for (var i = 0; i < 6; i++)
            Assert.True(await ops.UndoLastAsync());

        Assert.False(ops.CanUndo);
        Assert.False(Directory.Exists(folder1));
        Assert.False(Directory.Exists(folder2));
        Assert.False(File.Exists(txt1));
        Assert.False(File.Exists(txt2));
        Assert.False(File.Exists(md));
        Assert.False(File.Exists(json));
    }

    // 2. Copy → Paste (KeepBoth/Skip/Replace) → Duplicate → Cut/Move → Delete → Undo
    [Fact]
    public async Task FileOps_CopyCutPasteDuplicateDeleteUndo_RealFilesystem()
    {
        var srcDir = CreateSubDir("src");
        var dstDir = CreateSubDir("dst");
        var moveDir = CreateSubDir("move");

        var srcFile = Path.Combine(srcDir, "note.txt");
        await File.WriteAllTextAsync(srcFile, "v1-source", Encoding.UTF8);

        var nestedDir = Path.Combine(srcDir, "bundle");
        Directory.CreateDirectory(Path.Combine(nestedDir, "sub"));
        await File.WriteAllTextAsync(Path.Combine(nestedDir, "sub", "deep.txt"), "deep-data", Encoding.UTF8);

        var existingDst = Path.Combine(dstDir, "note.txt");
        await File.WriteAllTextAsync(existingDst, "v0-existing", Encoding.UTF8);

        // Use the shared trash/undo path with an isolated trash provider.
        var files = new DeleteParityTests.FakeLocalFileService(_tempRoot, _tempRoot, CreateSubDir("trash"));
        using var services = new ServiceCollection()
            .AddSingleton<IFileService>(files)
            .AddSingleton<IFileOperationHistoryService>(new FileOperationHistoryService(files))
            .BuildServiceProvider();
        var ops = new FileOperationsCoordinator(services, () => null!);
        var srcFileEntry = MakeEntry(srcFile, size: 9);
        var srcDirEntry = MakeEntry(nestedDir, isDirectory: true);

        // Copy file + nested dir
        Assert.Equal(2, await ops.CopySelectedAsync([srcFileEntry, srcDirEntry]));
        Assert.False(ops.IsCutOperation);

        // Conflict: Skip (existing file stays v0-existing, nested dir copies cleanly)
        var skipResult = await ops.PasteAsync(dstDir, (_, _) =>
            Task.FromResult(new FileConflictDecision(FileConflictAction.Skip, false)));
        Assert.Single(skipResult);
        Assert.Equal("v0-existing", await File.ReadAllTextAsync(existingDst));
        Assert.True(File.Exists(Path.Combine(dstDir, "bundle", "sub", "deep.txt")));

        // Conflict: KeepBoth on note.txt
        await ops.CopySelectedAsync([srcFileEntry]);
        var keepBothResult = await ops.PasteAsync(dstDir, (_, _) =>
            Task.FromResult(new FileConflictDecision(FileConflictAction.KeepBoth, false)));
        Assert.Single(keepBothResult);
        Assert.NotEqual(existingDst, keepBothResult[0]);
        Assert.Equal("v1-source", await File.ReadAllTextAsync(keepBothResult[0]));
        Assert.Equal("v0-existing", await File.ReadAllTextAsync(existingDst));

        // Conflict: Replace on note.txt
        var replaceResult = await ops.PasteAsync(dstDir, (_, _) =>
            Task.FromResult(new FileConflictDecision(FileConflictAction.Replace, false)));
        Assert.Single(replaceResult);
        Assert.Equal(existingDst, replaceResult[0]);
        Assert.Equal("v1-source", await File.ReadAllTextAsync(existingDst));

        // Duplicate (副本, 副本 2)
        var dup1 = await ops.DuplicateSelectedAsync([srcFileEntry]);
        Assert.Single(dup1);
        Assert.EndsWith("note 副本.txt", dup1[0]);
        Assert.Equal("v1-source", await File.ReadAllTextAsync(dup1[0]));

        var dup2 = await ops.DuplicateSelectedAsync([srcFileEntry]);
        Assert.Single(dup2);
        Assert.EndsWith("note 副本 2.txt", dup2[0]);

        // Cut / Move file + nested dir into moveDir
        var dup1Entry = MakeEntry(dup1[0]);
        var dstBundleEntry = MakeEntry(Path.Combine(dstDir, "bundle"), isDirectory: true);
        Assert.Equal(2, await ops.CutSelectedAsync([dup1Entry, dstBundleEntry]));
        Assert.True(ops.IsCutOperation);

        var moved = await ops.PasteAsync(moveDir);
        Assert.Equal(2, moved.Count);
        Assert.Empty(ops.ClipboardPaths);
        Assert.False(File.Exists(dup1[0]));
        Assert.False(Directory.Exists(dstBundleEntry.FullPath));
        var movedFile = Path.Combine(moveDir, "note 副本.txt");
        var movedBundleDeep = Path.Combine(moveDir, "bundle", "sub", "deep.txt");
        Assert.True(File.Exists(movedFile));
        Assert.Equal("deep-data", await File.ReadAllTextAsync(movedBundleDeep));

        // Delete (soft, reversible)
        var movedEntry = MakeEntry(movedFile);
        Assert.Equal(1, await ops.DeleteSelectedAsync([movedEntry], confirm: false, permanent: false));
        Assert.False(File.Exists(movedFile));

        // Undo Delete restores file cleanly
        Assert.True(await ops.UndoLastAsync());
        Assert.True(File.Exists(movedFile));
        Assert.Equal("v1-source", await File.ReadAllTextAsync(movedFile));

        // Undo Move moves both back to original locations
        Assert.True(await ops.UndoLastAsync());
        Assert.True(File.Exists(dup1[0]));
        Assert.True(File.Exists(Path.Combine(dstDir, "bundle", "sub", "deep.txt")));
    }

    // 3. Inline rename validation, case-only rename, collision, and undo
    [Fact]
    public async Task FileOps_InlineRename_ValidatesAndRenamesOnDisk()
    {
        var dir = CreateSubDir("rename-test");
        var fileA = Path.Combine(dir, "alpha.txt");
        var fileB = Path.Combine(dir, "beta.txt");
        await File.WriteAllTextAsync(fileA, "alpha-content");
        await File.WriteAllTextAsync(fileB, "beta-content");

        var ops = CreateCoordinator();
        var entryA = MakeEntry(fileA);

        // Invalid names
        Assert.Null(await ops.RenameEntryAsync(entryA, ""));
        Assert.Null(await ops.RenameEntryAsync(entryA, "   "));
        Assert.Null(await ops.RenameEntryAsync(entryA, "."));
        Assert.Null(await ops.RenameEntryAsync(entryA, ".."));
        Assert.Null(await ops.RenameEntryAsync(entryA, "sub/file.txt"));
        Assert.Null(await ops.RenameEntryAsync(entryA, "bad\0name.txt"));

        // Collision with existing file
        Assert.Null(await ops.RenameEntryAsync(entryA, "beta.txt"));
        Assert.True(File.Exists(fileA));

        // Same name is a no-op returning existing path
        Assert.Equal(fileA, await ops.RenameEntryAsync(entryA, "alpha.txt"));

        // Case-only rename succeeds cleanly
        var casedPath = await ops.RenameEntryAsync(entryA, "Alpha.txt");
        Assert.NotNull(casedPath);
        Assert.Equal("Alpha.txt", Path.GetFileName(casedPath));
        Assert.Equal("alpha-content", await File.ReadAllTextAsync(casedPath!));

        // Standard rename + undo
        var casedEntry = MakeEntry(casedPath!);
        var renamedPath = await ops.RenameEntryAsync(casedEntry, "gamma.txt");
        Assert.NotNull(renamedPath);
        Assert.True(File.Exists(renamedPath));
        Assert.Equal("gamma.txt", Path.GetFileName(renamedPath));

        Assert.True(await ops.UndoLastAsync());
        Assert.False(File.Exists(renamedPath));
        Assert.True(File.Exists(casedPath));
        Assert.Contains("Alpha.txt", Directory.EnumerateFiles(dir).Select(Path.GetFileName));
    }

    // 4. Column filtering: OR within column, AND across columns, empty clears
    [Fact]
    public void ColumnFilter_FiltersByTypeExtensionSizeModifiedName_AndClears()
    {
        var entries = new List<FileSystemEntry>
        {
            MakeEntry("/tmp/Docs", isDirectory: true, size: 0, lastModified: new DateTime(2025, 1, 15)),
            MakeEntry("/tmp/alpha.txt", size: 200, lastModified: new DateTime(2025, 1, 20)),
            MakeEntry("/tmp/annual.pdf", size: 50_000, lastModified: new DateTime(2025, 2, 10)),
            MakeEntry("/tmp/beta.txt", size: 5 * 1024 * 1024, lastModified: new DateTime(2025, 2, 20)),
            MakeEntry("/tmp/backup.iso", size: 200L * 1024 * 1024, lastModified: new DateTime(2025, 3, 5))
        };

        // Empty / null filter returns all
        Assert.Equal(5, FileOperationsCoordinator.ApplyColumnFilters(entries, null).Count);
        Assert.Equal(5, FileOperationsCoordinator.ApplyColumnFilters(entries, new Dictionary<string, HashSet<string>>()).Count);

        // OR within a single column (name bucket A or B)
        var byName = FileOperationsCoordinator.ApplyColumnFilters(entries, new Dictionary<string, HashSet<string>>
        {
            ["name"] = ["A", "D"]
        });
        Assert.Equal(["Docs", "alpha.txt", "annual.pdf"], byName.Select(e => e.Name).ToArray());

        // Filter by Extension (OR)
        var txtExt = entries[1].ExtensionText;
        var pdfExt = entries[2].ExtensionText;
        var byExt = FileOperationsCoordinator.ApplyColumnFilters(entries, new Dictionary<string, HashSet<string>>
        {
            ["extension"] = [txtExt, pdfExt]
        });
        Assert.Equal(["alpha.txt", "annual.pdf", "beta.txt"], byExt.Select(e => e.Name).ToArray());

        // AND across columns (Extension + Size + Modified + Type)
        var pdfType = entries[2].KindText;
        var combined = FileOperationsCoordinator.ApplyColumnFilters(entries, new Dictionary<string, HashSet<string>>
        {
            ["extension"] = [txtExt, pdfExt],
            ["size"] = ["1 KB – 1 MB"],
            ["modified"] = ["2025-02"],
            ["type"] = [pdfType]
        });
        Assert.Single(combined);
        Assert.Equal("annual.pdf", combined[0].Name);

        // Size bucket for > 100 MB & folder
        var hugeOrFolder = FileOperationsCoordinator.ApplyColumnFilters(entries, new Dictionary<string, HashSet<string>>
        {
            ["size"] = ["> 100 MB", "文件夹"]
        });
        Assert.Equal(["Docs", "backup.iso"], hugeOrFolder.Select(e => e.Name).ToArray());
    }

    // 5. Archive browsing detection & virtual path construction
    [Fact]
    public void ArchiveBrowsing_DetectsSupportedArchivesAndBuildsVirtualPath()
    {
        var zipPath = Path.Combine(_tempRoot, "sample.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var e1 = archive.CreateEntry("root.md");
            using (var w1 = new StreamWriter(e1.Open())) w1.Write("# hello");
            var e2 = archive.CreateEntry("nested/info.txt");
            using (var w2 = new StreamWriter(e2.Open())) w2.Write("inside");
        }

        var fakeDirNamedZip = CreateSubDir("not-an-archive.zip");
        var plainTxt = Path.Combine(_tempRoot, "plain.txt");
        File.WriteAllText(plainTxt, "plain");

        Assert.True(FileOperationsCoordinator.IsArchiveFile(MakeEntry(zipPath)));
        Assert.False(FileOperationsCoordinator.IsArchiveFile(MakeEntry(fakeDirNamedZip, isDirectory: true)));
        Assert.False(FileOperationsCoordinator.IsArchiveFile(MakeEntry(plainTxt)));

        var vpath = FileOperationsCoordinator.ToArchiveVirtualPath(zipPath);
        Assert.StartsWith(VirtualPath.ArchivePrefix, vpath);
        Assert.True(ArchivePathHelper.IsArchivePath(vpath));
        var (parsedArchive, internalPath) = ArchivePathHelper.Parse(vpath);
        Assert.Equal(zipPath, parsedArchive);
        Assert.Equal(string.Empty, internalPath);
    }

    // 6. Tree mode expansion & collapse flattening nested depths
    [Fact]
    public async Task FastFileListView_TreeMode_ExpandsAndCollapsesNestedDirectories()
    {
        var rootDir = Path.Combine(_tempRoot, "tree-root");
        var subDir = Path.Combine(rootDir, "sub");
        var childFile = Path.Combine(subDir, "leaf.txt");

        var rootEntry = MakeEntry(rootDir, isDirectory: true);
        var subEntry = MakeEntry(subDir, isDirectory: true);
        var leafEntry = MakeEntry(childFile, size: 42);

        var tcsRoot = new TaskCompletionSource();
        var tcsSub = new TaskCompletionSource();

        var view = new FastFileListView
        {
            Mode = ViewMode.Tree,
            Entries = [rootEntry],
            OnLoadTreeChildren = path =>
            {
                if (path == rootDir)
                {
                    tcsRoot.TrySetResult();
                    return Task.FromResult<IReadOnlyList<FileSystemEntry>>([subEntry]);
                }
                if (path == subDir)
                {
                    tcsSub.TrySetResult();
                    return Task.FromResult<IReadOnlyList<FileSystemEntry>>([leafEntry]);
                }
                return Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
            }
        };

        Assert.False(view.IsTreeExpanded(rootDir));
        Assert.True(view.ToggleTreeExpand(rootDir));
        Assert.True(view.IsTreeExpanded(rootDir));

        await Task.WhenAny(tcsRoot.Task, Task.Delay(3000));
        await WaitForCacheKeyAsync(view, rootDir);

        InvokePrivateVoid(view, "EnsureLayout", 800f);
        var slotsExpanded1 = GetSlots(view);
        Assert.Equal(2, slotsExpanded1.Count);
        Assert.Equal(0, GetSlotProp<int>(slotsExpanded1[0], "TreeDepth"));
        Assert.Equal(1, GetSlotProp<int>(slotsExpanded1[1], "TreeDepth"));
        Assert.Equal(subDir, GetSlotProp<FileSystemEntry>(slotsExpanded1[1], "Entry").FullPath);

        // Expand nested child directory to depth 2
        Assert.True(view.ToggleTreeExpand(subDir));
        await Task.WhenAny(tcsSub.Task, Task.Delay(3000));
        await WaitForCacheKeyAsync(view, subDir);

        InvokePrivateVoid(view, "EnsureLayout", 800f);
        var slotsExpanded2 = GetSlots(view);
        Assert.Equal(3, slotsExpanded2.Count);
        Assert.Equal(2, GetSlotProp<int>(slotsExpanded2[2], "TreeDepth"));
        Assert.Equal(childFile, GetSlotProp<FileSystemEntry>(slotsExpanded2[2], "Entry").FullPath);

        // Collapse root hides all nested descendants cleanly
        Assert.False(view.ToggleTreeExpand(rootDir));
        Assert.False(view.IsTreeExpanded(rootDir));
        InvokePrivateVoid(view, "EnsureLayout", 800f);
        var slotsCollapsed = GetSlots(view);
        Assert.Single(slotsCollapsed);
        Assert.Equal(rootDir, GetSlotProp<FileSystemEntry>(slotsCollapsed[0], "Entry").FullPath);
    }

    private static async Task WaitForCacheKeyAsync(FastFileListView view, string key)
    {
        var cache = (System.Collections.IDictionary)GetField(view, "_treeChildrenCache")!;
        var deadline = Environment.TickCount64 + 3000;
        while (!cache.Contains(key) && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.True(cache.Contains(key), $"Tree children cache did not populate for {key}");
    }

    // 7. Pointer hover coordinate mapping (window -> local with offset surface)
    [Fact]
    public void FastFileListView_PointerHover_WindowToLocalCoords_HitsExactRow()
    {
        var entries = Enumerable.Range(0, 12)
            .Select(i => MakeEntry($"/tmp/item-{i:D2}.txt", size: 100 + i))
            .ToList();

        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = entries,
            TopInset = 0f
        };
        InvokePrivateVoid(view, "EnsureLayout", 800f);

        // Simulate a DrawingSurface placed at window offset (248, 124) — e.g. beside sidebar + chrome.
        var offsetSurface = MakeOffsetTarget(new Rect(248f, 124f, 800f, 500f));

        // Row 3 spans local Y = [90, 120) since RowHeight = 30.
        // Center of row 3 in window coords is (248 + 120, 124 + 105) = (368, 229).
        var moveEvent = MakePointerEvent(new Point(368f, 229f), currentTarget: offsetSurface);
        InvokePrivateVoid(view, "HandlePointerMove", moveEvent);

        var hoveredIndex = (int)GetField(view, "_hoveredSlotIndex")!;
        Assert.Equal(3, hoveredIndex);

        // Verify raw local hit test agrees exactly.
        Assert.Equal(3, InvokePrivate<int>(view, "HitTestSlot", new Point(120f, 105f)));

        // Move to row 0 center: local (120, 15) => window (368, 139)
        var moveRow0 = MakePointerEvent(new Point(368f, 139f), currentTarget: offsetSurface);
        InvokePrivateVoid(view, "HandlePointerMove", moveRow0);
        Assert.Equal(0, (int)GetField(view, "_hoveredSlotIndex")!);

        // Move above surface (window Y = 100 -> local Y = -24): must NOT hit any row
        var moveAbove = MakePointerEvent(new Point(368f, 100f), currentTarget: offsetSurface);
        InvokePrivateVoid(view, "HandlePointerMove", moveAbove);
        Assert.Equal(-1, (int)GetField(view, "_hoveredSlotIndex")!);
    }

    // 8. Grid layouts, densities, zoom clamping, and GroupField grouping & collapse
    [Fact]
    public void FastFileListView_GridLayoutsDensityZoomAndGrouping_BuildCleanly()
    {
        var entries = new List<FileSystemEntry>
        {
            MakeEntry("/tmp/FolderA", isDirectory: true, lastModified: DateTime.Now),
            MakeEntry("/tmp/small.txt", size: 128, lastModified: DateTime.Now.AddDays(-2)),
            MakeEntry("/tmp/medium.pdf", size: 40_000, lastModified: DateTime.Now.AddDays(-15)),
            MakeEntry("/tmp/large.bin", size: 10 * 1024 * 1024, lastModified: DateTime.Now.AddMonths(-3))
        };

        var view = new FastFileListView { Entries = entries, Mode = ViewMode.Grid };

        // ThumbnailZoomSize clamping [32..280]
        view.ThumbnailZoomSize = 8;
        Assert.Equal(32, view.ThumbnailZoomSize);
        view.ThumbnailZoomSize = 500;
        Assert.Equal(280, view.ThumbnailZoomSize);
        view.ThumbnailZoomSize = 96;
        Assert.Equal(96, view.ThumbnailZoomSize);

        // Every GridLayoutMode × GridDensity combination builds cleanly & lays out all entries
        foreach (var layout in Enum.GetValues<GridLayoutMode>())
        {
            foreach (var density in Enum.GetValues<global::MacExplorer.AwAUI.Controls.GridDensity>())
            {
                view.GridLayout = layout;
                view.Density = density;
                view.GroupField = GroupField.None;
                InvokePrivateVoid(view, "EnsureLayout", 800f);
                var slots = GetSlots(view);
                Assert.Equal(entries.Count, slots.Count);
                Assert.NotNull(InvokeBuild(view));
            }
        }

        // Grouping by Type, Modified, Size emits collapsible group headers
        view.GridLayout = GridLayoutMode.Standard;
        foreach (var gf in new[] { GroupField.Type, GroupField.Modified, GroupField.Size })
        {
            view.GroupField = gf;
            InvokePrivateVoid(view, "EnsureLayout", 800f);
            var slots = GetSlots(view);
            var headers = slots.Where(s => GetSlotProp<bool>(s, "IsGroupHeader")).ToList();
            Assert.NotEmpty(headers);
            Assert.Equal(entries.Count, slots.Count - headers.Count);
        }

        // Grouping headers are clean non-collapsible rows matching Controls/FastFileList.cs:1550-1577.
        view.GroupField = GroupField.Size;
        InvokePrivateVoid(view, "EnsureLayout", 800f);
        var beforeSlots = GetSlots(view);
        var firstHeader = beforeSlots.First(s => GetSlotProp<bool>(s, "IsGroupHeader"));
        var headerBounds = GetSlotProp<Rect>(firstHeader, "Bounds");
        var clickPt = new Point(headerBounds.X + 20f, headerBounds.Y + 10f);
        InvokePrivateVoid(view, "HandlePointerDown", MakePointerEvent(clickPt));

        var afterSlots = GetSlots(view);
        Assert.Equal(beforeSlots.Count, afterSlots.Count);
    }

    [Fact]
    public void FastFileListView_Grouping_MatchesSortFilterViewModelBucketsOrderAndCounts()
    {
        var today = new DateTime(2026, 12, 29, 0, 0, 0, DateTimeKind.Local);
        var entries = new List<FileSystemEntry>
        {
            MakeEntry("/tmp/future.txt", lastModified: today.AddDays(2)),
            MakeEntry("/tmp/today.txt", lastModified: today.AddHours(10)),
            MakeEntry("/tmp/yesterday.txt", lastModified: today.AddDays(-1).AddHours(15)),
            MakeEntry("/tmp/day6.txt", lastModified: today.AddDays(-6)),
            MakeEntry("/tmp/day7.txt", lastModified: today.AddDays(-7)), // strictly in 最近30天, NOT 最近7天
            MakeEntry("/tmp/day29.txt", lastModified: today.AddDays(-29)),
            MakeEntry("/tmp/day30.txt", lastModified: today.AddDays(-30)), // strictly in 最近3个月
            // 01:00 local on day -6 is 17:00 UTC on day -7 in UTC+8; must convert back to local day -6 -> 最近7天
            MakeEntry("/tmp/utc_day6.txt", lastModified: today.AddDays(-6).AddHours(1).ToUniversalTime()),
            MakeEntry("/tmp/earlier_year.txt", lastModified: new DateTime(2026, 2, 1)),
            MakeEntry("/tmp/older.txt", lastModified: new DateTime(2024, 5, 10))
        };

        var sections = FastFileListView.BuildGroupSections(entries, GroupField.Modified, SortPriority.Files, today);
        var counts = sections.ToDictionary(s => s.Name, s => s.Count);

        // Verify exact localized bucket names & strict < 7 / < 30 boundaries (no invented "过去 7 天")
        Assert.Equal(
            [
                LocalizationText.Get("ui.378"), // 未来
                LocalizationText.Get("ui.379"), // 今天
                LocalizationText.Get("ui.380"), // 昨天
                LocalizationText.Get("ui.381"), // 最近7天
                LocalizationText.Get("ui.382"), // 最近30天
                LocalizationText.Get("ui.383"), // 最近3个月
                LocalizationText.Get("ui.384"), // 今年更早
                LocalizationText.Get("ui.385")  // 更早
            ],
            sections.Select(s => s.Name).ToArray());

        Assert.Equal(2, counts[LocalizationText.Get("ui.381")]); // day6 + utc_day6 (local day -6)
        Assert.Equal(2, counts[LocalizationText.Get("ui.382")]); // day7 + day29
        Assert.DoesNotContain(sections, s => s.Name.Contains("过去", StringComparison.Ordinal));

        // Size grouping order & SortPriority (Folders first vs Files first)
        var sizeEntries = new List<FileSystemEntry>
        {
            MakeEntry("/tmp/empty.bin", size: 0),
            MakeEntry("/tmp/tiny.bin", size: 500),
            MakeEntry("/tmp/small.bin", size: 20_000),
            MakeEntry("/tmp/mid.bin", size: 5_000_000),
            MakeEntry("/tmp/big.bin", size: 200_000_000),
            MakeEntry("/tmp/huge.bin", size: 2_000_000_000),
            MakeEntry("/tmp/dirA", isDirectory: true)
        };
        var foldersFirst = FastFileListView.BuildGroupSections(sizeEntries, GroupField.Size, SortPriority.Folders, today);
        Assert.Equal(LocalizationText.Get("文件夹"), foldersFirst[0].Name);
        var filesFirst = FastFileListView.BuildGroupSections(sizeEntries, GroupField.Size, SortPriority.Files, today);
        Assert.NotEqual(LocalizationText.Get("文件夹"), filesFirst[0].Name);

        // Tree DisplayCount override & BrowseOnly guards
        var treeList = new FastFileListView
        {
            Mode = ViewMode.Tree,
            Entries = entries,
            Groups = [new FastFileListGroup(LocalizationText.Get("ui.381"), 2, DisplayCount: 9)],
            IsBrowseOnly = true
        };
        Assert.True(treeList.IsBrowseOnly);
        Assert.Equal(9, treeList.Groups[0].DisplayCount);
        var captured = treeList.CaptureScrollAnchor();
        treeList.RestoreScrollAnchor(captured.Anchor, captured.Offset);
        Assert.NotNull(InvokeBuild(treeList));
    }

    // 9. Multi-select: marquee rubber-band & Cmd+A fire OnSelectionChanged
    [Fact]
    public void FastFileListView_MultiSelect_MarqueeAndSelectAll_FireOnSelectionChanged()
    {
        var entries = Enumerable.Range(0, 6)
            .Select(i => MakeEntry($"/tmp/doc-{i}.txt", size: 500 + i))
            .ToList();

        var latestSelection = new List<FileSystemEntry>();
        var changeCalls = 0;

        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = entries,
            OnSelectionChanged = sel =>
            {
                changeCalls++;
                latestSelection = sel.ToList();
            }
        };
        InvokePrivateVoid(view, "EnsureLayout", 800f);

        // Cmd+A selects all entries
        var cmdA = MakeKeyEvent("a", OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        InvokePrivateVoid(view, "HandleKeyDown", cmdA);
        Assert.Equal(entries.Count, view.SelectedPaths.Count);
        Assert.Equal(entries.Count, latestSelection.Count);
        Assert.True(changeCalls >= 1);

        // Marquee drag starting on empty space below last row (Y = 260) up into rows 2..4 (Y = 75)
        var surface = MakeOffsetTarget(new Rect(0, 0, 800, 500));
        var callsBeforeMarquee = changeCalls;
        InvokePrivateVoid(view, "HandlePointerDown", MakePointerEvent(new Point(40f, 260f), surface));
        Assert.Empty(view.SelectedPaths);

        InvokePrivateVoid(view, "HandlePointerMove", MakePointerEvent(new Point(260f, 75f), surface));
        InvokePrivateVoid(view, "HandlePointerUp", MakePointerEvent(new Point(260f, 75f), surface));

        Assert.True(changeCalls > callsBeforeMarquee);
        Assert.Contains(entries[2].FullPath, view.SelectedPaths);
        Assert.Contains(entries[3].FullPath, view.SelectedPaths);
        Assert.Contains(entries[4].FullPath, view.SelectedPaths);
        Assert.DoesNotContain(entries[0].FullPath, view.SelectedPaths);
        Assert.Equal(view.SelectedPaths.Count, latestSelection.Count);
    }

    // 10. Declarative inline rename trigger via PendingRenamePath & Escape cancel
    [Fact]
    public void FastFileListView_InlineRenameTrigger_DeclarativeAndEscapeCancel()
    {
        var entry = MakeEntry("/tmp/rename-me.txt", size: 64);
        var cancelled = false;
        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [entry],
            PendingRenamePath = entry.FullPath,
            OnRenameCancelled = () => cancelled = true
        };

        var treeWithInput = InvokeBuild(view);
        var inputs = new List<Input>();
        FindAll(treeWithInput, inputs);
        Assert.Single(inputs);
        Assert.Equal("rename-me.txt", inputs[0].Value);

        // Escape cancel triggers callback and clears the inline input on next build
        view.CancelInlineRename();
        Assert.True(cancelled);
        view.PendingRenamePath = null;

        var treeAfterCancel = InvokeBuild(view);
        var inputsAfter = new List<Input>();
        FindAll(treeAfterCancel, inputsAfter);
        Assert.Empty(inputsAfter);
    }

    [Fact]
    public void FastFileListView_AdoptProps_UpdatesEntriesResetsScrollAndBumpsPaintVersion()
    {
        var first = new[] { MakeEntry("/tmp/a/one.txt"), MakeEntry("/tmp/a/two.txt") };
        var second = new[] { MakeEntry("/tmp/b/alpha.txt"), MakeEntry("/tmp/b/beta.txt"), MakeEntry("/tmp/b/gamma.txt") };

        var view = new FastFileListView { Mode = ViewMode.List, Entries = first };
        var next = new FastFileListView { Mode = ViewMode.List, Entries = second };

        SetField(view, "_scrollY", 140f);
        var paintBefore = (int)GetField(view, "_paintVersion")!;

        Assert.False(InvokePrivate<bool>(view, "PropsEqual", next));
        InvokePrivateVoid(view, "AdoptProps", next);

        Assert.Same(second, view.Entries);
        Assert.Equal(0f, (float)GetField(view, "_scrollY")!);
        Assert.True((int)GetField(view, "_paintVersion")! > paintBefore);
        Assert.True(InvokePrivate<bool>(view, "PropsEqual", next));
    }

    [Fact]
    public void FastFileListView_DoubleClick_OpensEntryAndDedupesBurst()
    {
        var folder = MakeEntry("/tmp/list-10k", isDirectory: true);
        var opened = new List<FileSystemEntry>();

        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [folder],
            OnOpen = e => opened.Add(e)
        };
        InvokePrivateVoid(view, "EnsureLayout", 800f);

        var surface = MakeOffsetTarget(new Rect(0, 0, 800, 500));
        var dbl = MakePointerEvent(new Point(80f, 12f), surface);
        InvokePrivateVoid(view, "HandleDoubleClick", dbl);
        InvokePrivateVoid(view, "HandleDoubleClick", dbl);

        Assert.Single(opened);
        Assert.Equal(folder.FullPath, opened[0].FullPath);
    }

    [Fact]
    public void BoundedLruDictionary_EvictsOldestEntriesAtCapacity()
    {
        var cache = new BoundedLruDictionary<string, int>(4, StringComparer.Ordinal);
        cache.Set("a", 1);
        cache.Set("b", 2);
        cache.Set("c", 3);
        cache.Set("d", 4);
        Assert.True(cache.TryGetValue("a", out _)); // refresh "a" so "b" is oldest
        cache.Set("e", 5);

        Assert.False(cache.TryGetValue("b", out _));
        Assert.True(cache.TryGetValue("a", out var av) && av == 1);
        Assert.True(cache.TryGetValue("e", out var ev) && ev == 5);
    }

    private sealed class ManualUIClock : UIClock
    {
        private readonly Queue<Action> _frames = new();
        private TimeSpan _now = TimeSpan.Zero;
        public int ScheduledFrameCount { get; private set; }
        public override TimeSpan Now => _now;

        public override IDisposable Schedule(TimeSpan delay, Action callback)
            => new NoopDisposable();

        public override IDisposable ScheduleFrame(Action callback)
        {
            ScheduledFrameCount++;
            _frames.Enqueue(callback);
            return new NoopDisposable();
        }

        public bool PumpOne(TimeSpan dt)
        {
            if (_frames.Count == 0) return false;
            _now += dt;
            var cb = _frames.Dequeue();
            cb();
            return true;
        }

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    [Fact]
    public void FastFileListView_BinarySearch_HitTestAndVisibleRange_MatchBruteForceAcrossModes()
    {
        var entries = Enumerable.Range(0, 1200)
            .Select(i => MakeEntry($"/tmp/bench/item-{i:0000}{(i % 5 == 0 ? ".png" : ".txt")}", isDirectory: i % 17 == 0, size: 100 + i * 13))
            .ToList();

        var configs = new (ViewMode Mode, GridLayoutMode Grid, GroupField Group)[]
        {
            (ViewMode.List, GridLayoutMode.Standard, GroupField.None),
            (ViewMode.List, GridLayoutMode.Standard, GroupField.Type),
            (ViewMode.Tree, GridLayoutMode.Standard, GroupField.None),
            (ViewMode.Grid, GridLayoutMode.Standard, GroupField.None),
            (ViewMode.Grid, GridLayoutMode.CompactCard, GroupField.None),
            (ViewMode.Grid, GridLayoutMode.Waterfall, GroupField.None),
        };

        foreach (var (mode, grid, group) in configs)
        {
            var view = new FastFileListView
            {
                Mode = mode,
                GridLayout = grid,
                GroupField = group,
                Entries = entries
            };
            InvokePrivateVoid(view, "EnsureLayout", 960f);

            var slots = GetSlots(view);
            Assert.True(slots.Count >= entries.Count);

            // Verify monotonic Bounds.Top invariant required by binary search
            double prevTop = double.MinValue;
            foreach (var s in slots)
            {
                var b = GetSlotProp<global::AwAUI.Rect>(s, "Bounds");
                Assert.True(b.Top >= prevTop - 0.001, $"Bounds.Top not monotonic in {mode}/{grid}/{group}");
                prevTop = b.Top;
            }

            // Sample HitTestSlot at several scroll offsets against brute-force reverse scan
            var contentH = (float)GetField(view, "_contentHeight")!;
            foreach (var frac in new[] { 0.0f, 0.25f, 0.5f, 0.75f })
            {
                var scrollY = Math.Max(0f, contentH * frac - 200f);
                SetField(view, "_scrollY", scrollY);
                foreach (var (px, py) in new[] { (80f, 12f), (260f, 120f), (520f, 340f) })
                {
                    var expected = -1;
                    var pt = new global::AwAUI.Point(px, py + scrollY);
                    for (var i = slots.Count - 1; i >= 0; i--)
                    {
                        if (GetSlotProp<global::AwAUI.Rect>(slots[i], "Bounds").Contains(pt))
                        {
                            expected = i;
                            break;
                        }
                    }
                    var actual = InvokePrivate<int>(view, "HitTestSlot", new global::AwAUI.Point(px, py));
                    Assert.Equal(expected, actual);
                }
            }
        }
    }

    [Fact]
    public void PortfolioHoverMotion_UsesProvidedUIClock_ScheduleFrameUntilSettled()
    {
        var clock = new ManualUIClock();
        var frames = 0;
        var folder = MakeEntry("/tmp/pp-folder", isDirectory: true);
        using var motion = new PortfolioHoverMotion
        {
            ClockProvider = () => clock,
            CardsProvider = (_, _, _) => Task.FromResult<IReadOnlyList<MacExplorer.Controls.FrostedFolderCard>?>(
                [MacExplorer.Controls.FrostedFolderCard.CreateArchivalPlaceholder(0)])
        };

        // Pre-seed card cache so Update() starts transition synchronously without async I/O
        var cardCache = (System.Collections.IList)GetField(motion, "_cardCache")!;
        cardCache.Add((folder.FullPath, (IReadOnlyList<MacExplorer.Controls.FrostedFolderCard>?)[MacExplorer.Controls.FrostedFolderCard.CreateArchivalPlaceholder(0)]));

        motion.Update(folder, 96, FolderPhotoCoverStyle.PortfolioMacBlue, () => frames++);
        Assert.True(clock.ScheduledFrameCount >= 1);
        Assert.Null(GetField(motion, "_timer"));

        var ticks = 0;
        while (ticks < 200 && clock.PumpOne(TimeSpan.FromMilliseconds(8)))
            ticks++;

        Assert.True(ticks >= 1);
        Assert.True(motion.IsSettled);
        Assert.True(frames >= 1);
        Assert.Null(GetField(motion, "_timer"));
    }

    [Fact]
    public void FastFileListView_TextLayoutCache_ReusesLayoutsAndStaysBounded()
    {
        var view = new FastFileListView { Mode = ViewMode.List };
        var engine = new global::AwAUI.Text.Testing.TestTextEngine();
        var dc = new global::AwAUI.Graphics.DrawingContext(256);
        var color = global::AwAUI.Color.FromRgb(20, 20, 20);
        var drawText = typeof(FastFileListView).GetMethod("DrawText", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Same text painted with different colors should reuse a single cached TextLayout entry
        drawText.Invoke(view, [engine, dc, "report.pdf", 13f, color, 10f, 10f, 200f, global::AwAUI.Text.TextAlign.Left]);
        drawText.Invoke(view, [engine, dc, "report.pdf", 13f, global::AwAUI.Color.FromRgb(255, 255, 255), 10f, 10f, 200f, global::AwAUI.Text.TextAlign.Left]);

        var cacheObj = GetField(view, "_textLayoutCache")!;
        var countProp = cacheObj.GetType().GetProperty("Count")!;
        Assert.Equal(1, (int)countProp.GetValue(cacheObj)!);

        // Flood cache past 1024 entries and confirm it stays bounded at 1024
        for (var i = 0; i < 1150; i++)
            drawText.Invoke(view, [engine, dc, $"file-{i:0000}.txt", 13f, color, 10f, 10f, 200f, global::AwAUI.Text.TextAlign.Left]);

        Assert.Equal(1024, (int)countProp.GetValue(cacheObj)!);
    }

    [Fact]
    public async Task FastFileListView_TreeMode_EmptyFolderHidesChevron_RespectsHiddenRules_AndInvalidatesOnMutation()
    {
        var root = Path.Combine(_tempRoot, "tree-empty-probe");
        var nonEmptyDir = Path.Combine(root, "NonEmptyDir");
        var emptyDir = Path.Combine(root, "EmptyDir");
        var dotOnlyDir = Path.Combine(root, "DotOnlyDir");
        var appDir = Path.Combine(root, "SampleApp.app");
        Directory.CreateDirectory(nonEmptyDir);
        Directory.CreateDirectory(emptyDir);
        Directory.CreateDirectory(dotOnlyDir);
        Directory.CreateDirectory(Path.Combine(appDir, "Contents"));
        File.WriteAllText(Path.Combine(nonEmptyDir, "hello.txt"), "hi");
        File.WriteAllText(Path.Combine(dotOnlyDir, ".hidden"), "secret");
        File.WriteAllText(Path.Combine(dotOnlyDir, ".DS_Store"), "sys");
        File.WriteAllText(Path.Combine(appDir, "Contents", "Info.plist"), "<plist/>");

        var nonEmptyEntry = MakeEntry(nonEmptyDir, isDirectory: true);
        var emptyEntry = MakeEntry(emptyDir, isDirectory: true);
        var dotOnlyEntry = MakeEntry(dotOnlyDir, isDirectory: true);
        var appEntry = new FileSystemEntry
        {
            Name = "SampleApp.app",
            FullPath = appDir,
            IsDirectory = true,
            IconKey = "app-bundle"
        };

        var view = new FastFileListView
        {
            Mode = ViewMode.Tree,
            HideDotFiles = true,
            HideDotFolders = true,
            HideSystemFiles = true,
            Entries = [nonEmptyEntry, emptyEntry, dotOnlyEntry, appEntry]
        };

        // Trigger background probe for each local directory
        _ = view.CanDisplayTreeDisclosure(nonEmptyEntry);
        _ = view.CanDisplayTreeDisclosure(emptyEntry);
        _ = view.CanDisplayTreeDisclosure(dotOnlyEntry);
        Assert.False(view.CanDisplayTreeDisclosure(appEntry));

        await WaitForHasChildrenCacheKeyAsync(view, nonEmptyDir);
        await WaitForHasChildrenCacheKeyAsync(view, emptyDir);
        await WaitForHasChildrenCacheKeyAsync(view, dotOnlyDir);

        Assert.True(view.CanDisplayTreeDisclosure(nonEmptyEntry));
        Assert.False(view.CanDisplayTreeDisclosure(emptyEntry));
        Assert.False(view.CanDisplayTreeDisclosure(dotOnlyEntry));
        Assert.False(view.CanDisplayTreeDisclosure(appEntry));
        Assert.False(view.ToggleTreeExpand(emptyDir));

        // Ensure chevron rendering executes cleanly onto DrawingContext (vector path, no Unicode text fallback)
        var dc = new global::AwAUI.Graphics.DrawingContext(256);
        FluentIcon.DrawChevron(dc, expanded: false, 21f, 15f, FluentIcon.TreeChevronSize, FluentIcon.TreeChevronColorLight);
        FluentIcon.DrawChevron(dc, expanded: true, 21f, 15f, FluentIcon.TreeChevronSize, FluentIcon.TreeChevronColorDark);

        // Showing dot files makes DotOnlyDir expandable after cache invalidation
        view.HideDotFiles = false;
        view.InvalidateTreeCache();
        _ = view.CanDisplayTreeDisclosure(dotOnlyEntry);
        await WaitForHasChildrenCacheKeyAsync(view, dotOnlyDir);
        Assert.True(view.CanDisplayTreeDisclosure(dotOnlyEntry));

        // Creating a file inside EmptyDir makes it expandable after targeted invalidation
        var addedFile = Path.Combine(emptyDir, "added.txt");
        File.WriteAllText(addedFile, "content");
        view.InvalidateTreeCache(emptyDir);
        _ = view.CanDisplayTreeDisclosure(emptyEntry);
        await WaitForHasChildrenCacheKeyAsync(view, emptyDir);
        Assert.True(view.CanDisplayTreeDisclosure(emptyEntry));

        // Deleting the last file hides EmptyDir's chevron again after targeted invalidation
        File.Delete(addedFile);
        view.InvalidateTreeCache(emptyDir);
        _ = view.CanDisplayTreeDisclosure(emptyEntry);
        await WaitForHasChildrenCacheKeyAsync(view, emptyDir);
        Assert.False(view.CanDisplayTreeDisclosure(emptyEntry));
    }

    [Fact]
    public async Task FastFileListView_TreeMode_ExpandingEmptyCustomFolder_HidesChevronAndCollapses()
    {
        var emptyDir = Path.Combine(_tempRoot, "virtual-empty");
        var nonEmptyDir = Path.Combine(_tempRoot, "virtual-nonempty");
        var childFile = Path.Combine(nonEmptyDir, "child.txt");
        var emptyEntry = MakeEntry(emptyDir, isDirectory: true);
        var nonEmptyEntry = MakeEntry(nonEmptyDir, isDirectory: true);
        var childEntry = MakeEntry(childFile, size: 12);

        var view = new FastFileListView
        {
            Mode = ViewMode.Tree,
            Entries = [emptyEntry, nonEmptyEntry],
            OnLoadTreeChildren = path => path == nonEmptyDir
                ? Task.FromResult<IReadOnlyList<FileSystemEntry>>([childEntry])
                : Task.FromResult<IReadOnlyList<FileSystemEntry>>([])
        };

        // Unknown custom loader entries stay expandable until loaded
        Assert.True(view.CanDisplayTreeDisclosure(emptyEntry));
        Assert.True(view.CanDisplayTreeDisclosure(nonEmptyEntry));

        // Expanding empty folder caches Count == 0, hides disclosure, and refuses re-expansion
        Assert.True(view.ToggleTreeExpand(emptyDir));
        await WaitForCacheKeyAsync(view, emptyDir);
        await WaitForHasChildrenCacheKeyAsync(view, emptyDir);

        // Empty folder immediately reports collapsed and hides disclosure
        Assert.False(view.CanDisplayTreeDisclosure(emptyEntry));
        Assert.False(view.ToggleTreeExpand(emptyDir));
        Assert.False(view.IsTreeExpanded(emptyDir));

        // Non-empty folder stays expandable and expanded
        Assert.True(view.ToggleTreeExpand(nonEmptyDir));
        await WaitForCacheKeyAsync(view, nonEmptyDir);
        Assert.True(view.CanDisplayTreeDisclosure(nonEmptyEntry));
        Assert.True(view.IsTreeExpanded(nonEmptyDir));
    }

    [Fact]
    public void AwAUI_TreeAndExpanderControls_HaveNoRoughUnicodeArrows()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "AwAUI", "MacExplorer.AwAUI.csproj")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var awauiRoot = Path.Combine(dir!.FullName, "AwAUI");

        char[] forbidden = ['›', '‹', '⌄', '⌃', '▾', '▸', '▶', '▼', '►', '◄', '◀', '▴', '◂', '❯', '❮'];
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(awauiRoot, "*.cs", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(awauiRoot, file);
            if (rel.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || rel.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || rel.StartsWith("Tests" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                foreach (var ch in forbidden)
                {
                    if (line.Contains(ch))
                    {
                        offenders.Add($"{rel}:{i + 1}: U+{(int)ch:X4} ({ch}) -> {line.Trim()}");
                        break;
                    }
                }
                if (line.Contains("AppIcons.CaretRight", StringComparison.Ordinal)
                    || line.Contains("AppIcons.CaretDown", StringComparison.Ordinal))
                {
                    offenders.Add($"{rel}:{i + 1}: Caret icon -> {line.Trim()}");
                }
            }
        }

        Assert.True(offenders.Count == 0, "Found rough Unicode/caret disclosure arrows in AwAUI:\n" + string.Join("\n", offenders));

        // Verify key controls use Fluent vector chevron APIs
        var fastList = File.ReadAllText(Path.Combine(awauiRoot, "Controls", "FastFileListView.cs"));
        Assert.Contains("FluentIcon.DrawChevron", fastList);
        Assert.Contains("CanExpandTreeEntry", fastList);
        Assert.DoesNotContain("dc.DrawLine", File.ReadAllText(Path.Combine(awauiRoot, "Controls", "MillerColumnsView.cs")).Split("if (showChevron)")[1].Split("if (isCut)")[0]);
        Assert.Contains("FluentIcon.DrawChevron", File.ReadAllText(Path.Combine(awauiRoot, "Controls", "MillerColumnsView.cs")));
        Assert.Contains("AppIcons.ChevronDown", File.ReadAllText(Path.Combine(awauiRoot, "Views", "FinderSidebarView.cs")));
        Assert.Contains("FluentIcon.TreeChevronSize", File.ReadAllText(Path.Combine(awauiRoot, "Controls", "PluginUi", "PluginSurfaceRenderer.cs")));
    }

    private static async Task WaitForHasChildrenCacheKeyAsync(FastFileListView view, string key)
    {
        var cache = (System.Collections.IDictionary)GetField(view, "_treeHasChildrenCache")!;
        var deadline = Environment.TickCount64 + 3000;
        while (!cache.Contains(key) && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.True(cache.Contains(key), $"Tree has-children probe cache did not populate for {key}");
    }

    [Fact]
    public void FastFileListView_Scrollbar_ClickAndDrag_DoesNotClickUnderlyingFile_AndScrollsSmoothly()
    {
        var entries = Enumerable.Range(0, 80)
            .Select(i => MakeEntry($"/tmp/sb-item-{i:D3}.txt", size: 128 + i))
            .ToList();

        var selectedCount = 0;
        var openedCount = 0;
        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = entries,
            TopInset = 38f,
            OnSelect = (_, _) => selectedCount++,
            OnOpen = _ => openedCount++
        };

        SetField(view, "_lastWidth", 800f);
        SetField(view, "_lastHeight", 400f);
        InvokePrivateVoid(view, "EnsureLayout", 800f);

        var pointerDown = typeof(FastFileListView).GetMethod("HandlePointerDown", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pointerMove = typeof(FastFileListView).GetMethod("HandlePointerMove", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pointerUp = typeof(FastFileListView).GetMethod("HandlePointerUp", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var doubleClick = typeof(FastFileListView).GetMethod("HandleDoubleClick", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Hover over scrollbar right edge: must NOT hover underlying file row
        pointerMove.Invoke(view, [MakePointerEvent(new Point(794f, 60f), type: "pointermove")]);
        Assert.Equal(-1, (int)GetField(view, "_hoveredSlotIndex")!);

        // Click on scrollbar thumb (right edge, near top): must NOT select any file
        pointerDown.Invoke(view, [MakePointerEvent(new Point(794f, 60f), button: PointerButtons.Left, type: "pointerdown")]);
        Assert.Equal(0, selectedCount);
        Assert.Null(view.SelectedPath);

        // Drag scrollbar downward -> scroll offset advances proportionally
        pointerMove.Invoke(view, [MakePointerEvent(new Point(794f, 240f), button: PointerButtons.Left, type: "pointermove")]);
        var draggedScrollY = (float)GetField(view, "_scrollY")!;
        Assert.True(draggedScrollY > 400f, $"Expected dragged scrollY > 400, got {draggedScrollY}");
        Assert.Equal(0, selectedCount);

        pointerUp.Invoke(view, [MakePointerEvent(new Point(794f, 240f), button: PointerButtons.Left, type: "pointerup")]);

        // Double-clicking on scrollbar track must NOT open underlying file
        doubleClick.Invoke(view, [MakePointerEvent(new Point(794f, 320f), button: PointerButtons.Left, clickCount: 2, type: "dblclick")]);
        Assert.Equal(0, openedCount);
        Assert.Equal(0, selectedCount);

        // Clicking lower down on track jumps scroll position without touching files
        pointerDown.Invoke(view, [MakePointerEvent(new Point(794f, 360f), button: PointerButtons.Left, type: "pointerdown")]);
        var jumpedScrollY = (float)GetField(view, "_scrollY")!;
        Assert.True(jumpedScrollY > draggedScrollY, $"Expected track click to jump further down ({jumpedScrollY} > {draggedScrollY})");
        Assert.Equal(0, selectedCount);
        Assert.Null(view.SelectedPath);
    }

    [Fact]
    public void AppScrollBarController_HoverAndPressed_SmoothlyAnimateThicknessAndColor()
    {
        var repaints = 0;
        using var sb = new AppScrollBarController(() => repaints++, horizontal: false);

        // Idle state: slim & faint
        Assert.Equal(AppScrollBarTheme.IdleThickness, sb.CurrentThickness);
        var idleLight = AppScrollBarTheme.ResolveColor(dark: false, 0f, 0f);
        var hoverLight = AppScrollBarTheme.ResolveColor(dark: false, 1f, 0f);
        var pressedLight = AppScrollBarTheme.ResolveColor(dark: false, 1f, 1f);
        Assert.True(idleLight.A < hoverLight.A && hoverLight.A < pressedLight.A);

        var idleDark = AppScrollBarTheme.ResolveColor(dark: true, 0f, 0f);
        var hoverDark = AppScrollBarTheme.ResolveColor(dark: true, 1f, 0f);
        var pressedDark = AppScrollBarTheme.ResolveColor(dark: true, 1f, 1f);
        Assert.True(idleDark.A < hoverDark.A && hoverDark.A < pressedDark.A);

        // Trigger hover & step frames: thickness expands continuously (strictly monotonic, no instant jump)
        sb.HandlePointerMove(
            MakePointerEvent(new Point(194f, 40f), type: "pointermove"),
            new Point(194f, 40f),
            viewWidth: 200f, viewHeight: 300f,
            trackLeadInset: 0f, crossTrailingInset: 0f,
            scrollOffset: 0f, contentLength: 1200f,
            setScrollOffset: _ => { });
        Assert.True(sb.IsHovered);

        var prevW = sb.CurrentThickness;
        var midW = prevW;
        for (var i = 0; i < 6; i++)
        {
            sb.StepAnimation(0.016f);
            var w = sb.CurrentThickness;
            Assert.True(w > prevW, $"Expected smooth hover expansion on frame {i}: {w} > {prevW}");
            if (i == 2) midW = w;
            prevW = w;
        }
        Assert.True(midW > AppScrollBarTheme.IdleThickness && midW < AppScrollBarTheme.HoverThickness);

        // Settle hover
        for (var i = 0; i < 40; i++) sb.StepAnimation(0.016f);
        Assert.Equal(AppScrollBarTheme.HoverThickness, sb.CurrentThickness, 2);

        // Press/drag expands smoothly further to PressedThickness
        var scrollValue = 0f;
        sb.HandlePointerDown(
            MakePointerEvent(new Point(194f, 40f), button: PointerButtons.Left, type: "pointerdown"),
            new Point(194f, 40f),
            viewWidth: 200f, viewHeight: 300f,
            trackLeadInset: 0f, crossTrailingInset: 0f,
            scrollOffset: scrollValue, contentLength: 1200f,
            setScrollOffset: v => scrollValue = v);
        Assert.True(sb.IsDragging);

        sb.StepAnimation(0.016f);
        Assert.True(sb.CurrentThickness > AppScrollBarTheme.HoverThickness && sb.CurrentThickness < AppScrollBarTheme.PressedThickness);
        for (var i = 0; i < 40; i++) sb.StepAnimation(0.016f);
        Assert.Equal(AppScrollBarTheme.PressedThickness, sb.CurrentThickness, 2);

        // Release & leave smoothly shrinks back to IdleThickness
        sb.HandlePointerUp(
            MakePointerEvent(new Point(10f, 40f), button: PointerButtons.Left, type: "pointerup"),
            new Point(10f, 40f),
            viewWidth: 200f, viewHeight: 300f,
            trackLeadInset: 0f, crossTrailingInset: 0f,
            scrollOffset: scrollValue, contentLength: 1200f);
        Assert.False(sb.IsDragging);
        Assert.False(sb.IsHovered);
        for (var i = 0; i < 40; i++) sb.StepAnimation(0.016f);
        Assert.Equal(AppScrollBarTheme.IdleThickness, sb.CurrentThickness, 2);
    }
}
