using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text;
using AwAUI.Text.Testing;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;
using AwFontWeight = global::AwAUI.Graphics.Text.FontWeight;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class FastListColumnAutoFitParityTests
{
    private static readonly string VirtualRoot = Path.Combine(Path.GetTempPath(), "fkfinder-autofit-virtual");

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
            LastModified = lastModified ?? new DateTime(2025, 5, 10, 12, 30, 0),
            Created = created ?? new DateTime(2024, 11, 2, 8, 15, 0)
        };
    }

    private static FastFileListView CreatePaintedList(TestTextEngine engine, ViewMode mode = ViewMode.List, float width = 900f, float height = 360f)
    {
        var view = new FastFileListView { Mode = mode };
        // Paint once with empty entries to capture the real AwAUI TextEngine and viewport dimensions safely.
        view.PaintCore(engine, new DrawingContext(256), width, height);
        return view;
    }

    private static double MeasureWithEngine(TestTextEngine engine, string text, float fontSize, AwFontWeight? weight = null)
    {
        var style = new ParagraphStyle
        {
            TextAlign = TextAlign.Left,
            MaxLines = 1,
            Ellipsis = null,
            TextStyle = new TextStyle
            {
                FontSize = fontSize,
                FontWeight = weight ?? AwFontWeight.Normal,
                Color = Color.FromRgb(0, 0, 0)
            }
        };
        return Math.Ceiling(engine.CreateLayout(text, style, 100000f).Width);
    }

    private static async Task WaitForTreeCacheKeyAsync(FastFileListView view, string key)
    {
        var field = typeof(FastFileListView).GetField("_treeChildrenCache", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("_treeChildrenCache not found.");
        var cache = (System.Collections.IDictionary)field.GetValue(view)!;
        var deadline = Environment.TickCount64 + 3000;
        while (!cache.Contains(key) && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.True(cache.Contains(key), $"Tree children cache did not populate for {key}");
    }

    [Fact]
    public void MeasureAutoFitColumnWidth_UsesCapturedTextEngine_AndMatchesExactColumnPadding()
    {
        var engine = new TestTextEngine();
        var view = CreatePaintedList(engine, ViewMode.List);

        var shortEntry = MakeEntry(Path.Combine(VirtualRoot, "a.txt"), size: 12);
        var wideEntry = MakeEntry(
            Path.Combine(VirtualRoot, "Quarterly_Financial_Consolidation_Report_2026_Final.tar.gz"),
            size: 1_572_864_000,
            lastModified: new DateTime(2026, 12, 29, 23, 59, 0),
            created: new DateTime(2020, 1, 15, 10, 45, 0));
        var longExtEntry = MakeEntry(Path.Combine(VirtualRoot, "archive.superlongextension"), size: 4096);

        view.Entries = [shortEntry, wideEntry, longExtEntry];

        // Name column: 13px regular + AwAUI name chrome (30px icon/gap + 6px right pad + 8px buffer = 44px)
        var expectedNameText = MeasureWithEngine(engine, wideEntry.DisplayName, 13f);
        var actualName = view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0);
        Assert.Equal(FileListColumnLayoutService.ClampWidth(FileListColumn.Name, expectedNameText + 44d), actualName);
        Assert.True(actualName - 36d >= expectedNameText, "Auto-fitted Name column must leave enough room without truncating full text.");

        // Size column: 12px regular + 20px padding (12 right pad + 8 buffer)
        var expectedSizeText = new[] { shortEntry, wideEntry, longExtEntry }
            .Max(e => MeasureWithEngine(engine, e.FormattedSize, 12f));
        var actualSize = view.MeasureAutoFitColumnWidth(FileListColumn.Size, headerMinWidth: 0);
        Assert.Equal(FileListColumnLayoutService.ClampWidth(FileListColumn.Size, expectedSizeText + 20d), actualSize);

        // Modified / Created / Type / Extension: 12px regular + 16px padding (8 right pad + 8 buffer)
        var expectedModifiedText = new[] { shortEntry, wideEntry, longExtEntry }
            .Max(e => MeasureWithEngine(engine, e.ModifiedText, 12f));
        Assert.Equal(
            FileListColumnLayoutService.ClampWidth(FileListColumn.Modified, expectedModifiedText + 16d),
            view.MeasureAutoFitColumnWidth(FileListColumn.Modified, headerMinWidth: 0));

        var expectedCreatedText = new[] { shortEntry, wideEntry, longExtEntry }
            .Max(e => MeasureWithEngine(engine, e.CreatedText, 12f));
        Assert.Equal(
            FileListColumnLayoutService.ClampWidth(FileListColumn.Created, expectedCreatedText + 16d),
            view.MeasureAutoFitColumnWidth(FileListColumn.Created, headerMinWidth: 0));

        var expectedTypeText = new[] { shortEntry, wideEntry, longExtEntry }
            .Max(e => MeasureWithEngine(engine, e.KindText, 12f));
        Assert.Equal(
            FileListColumnLayoutService.ClampWidth(FileListColumn.Type, expectedTypeText + 16d),
            view.MeasureAutoFitColumnWidth(FileListColumn.Type, headerMinWidth: 0));

        var expectedExtText = MeasureWithEngine(engine, longExtEntry.ExtensionText, 12f);
        Assert.Equal(
            FileListColumnLayoutService.ClampWidth(FileListColumn.Extension, expectedExtText + 16d),
            view.MeasureAutoFitColumnWidth(FileListColumn.Extension, headerMinWidth: 0));
    }

    [Fact]
    public void MeasureAutoFitColumnWidth_BeforePaintFallback_MeasuresRealContentAndRespectsClampBounds()
    {
        var shortView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [MakeEntry(Path.Combine(VirtualRoot, "a.txt"))]
        };
        var longView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [MakeEntry(Path.Combine(VirtualRoot, "very_long_descriptive_document_filename_for_autofit_check.markdown"))]
        };

        var shortWidth = shortView.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0);
        var longWidth = longView.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0);
        Assert.True(longWidth > shortWidth, $"Expected fallback width to grow with content length ({longWidth} > {shortWidth}).");

        // Empty list respects headerMinWidth and clamps to FileListColumnLayoutService.Minimums
        var emptyView = new FastFileListView { Mode = ViewMode.List, Entries = [] };
        Assert.Equal(FileListColumnLayoutService.Minimums[FileListColumn.Name], emptyView.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 10));
        Assert.Equal(FileListColumnLayoutService.Minimums[FileListColumn.Size], emptyView.MeasureAutoFitColumnWidth(FileListColumn.Size, headerMinWidth: 10));
        Assert.Equal(195d, emptyView.MeasureAutoFitColumnWidth(FileListColumn.Modified, headerMinWidth: 195));

        // Extremely long name clamps to FileListColumnLayoutService.Maximums (8192)
        var hugeName = new string('W', 4000) + ".txt";
        var hugeView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = [MakeEntry(Path.Combine(VirtualRoot, hugeName))]
        };
        Assert.Equal(
            FileListColumnLayoutService.Maximums[FileListColumn.Name],
            hugeView.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0));
    }

    [Fact]
    public async Task MeasureAutoFitColumnWidth_TreeMode_IncludesExpandedRowsDisclosureAndDepthIndent()
    {
        var engine = new TestTextEngine();
        var rootDir = Path.Combine(VirtualRoot, "tree-root");
        var subDir = Path.Combine(rootDir, "sub");
        var deepSameName = Path.Combine(subDir, "tree-root"); // Same display name as root, but at depth 2
        var deepWideLeaf = Path.Combine(subDir, "deeply_nested_specification_document_v2.customext");

        var rootEntry = MakeEntry(rootDir, isDirectory: true);
        var subEntry = MakeEntry(subDir, isDirectory: true);
        var deepSameNameEntry = MakeEntry(deepSameName, size: 100);
        var deepWideLeafEntry = MakeEntry(deepWideLeaf, size: 200);

        var view = CreatePaintedList(engine, ViewMode.Tree);
        view.Entries = [rootEntry];
        view.OnLoadTreeChildren = path =>
        {
            if (path == rootDir) return Task.FromResult<IReadOnlyList<FileSystemEntry>>([subEntry]);
            if (path == subDir) return Task.FromResult<IReadOnlyList<FileSystemEntry>>([deepSameNameEntry, deepWideLeafEntry]);
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        };

        // Collapsed: only depth-0 root row (+ 16px disclosure slot)
        var rootTextW = MeasureWithEngine(engine, rootEntry.DisplayName, 13f);
        var collapsedNameWidth = view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0);
        Assert.Equal(
            FileListColumnLayoutService.ClampWidth(FileListColumn.Name, rootTextW + 16d + 44d),
            collapsedNameWidth);

        // Expand depth 0 -> depth 1 -> depth 2
        Assert.True(view.ToggleTreeExpand(rootDir));
        await WaitForTreeCacheKeyAsync(view, rootDir);
        Assert.True(view.ToggleTreeExpand(subDir));
        await WaitForTreeCacheKeyAsync(view, subDir);

        var expandedNameWidth = view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0);
        var leafTextW = MeasureWithEngine(engine, deepWideLeafEntry.DisplayName, 13f);
        var expectedExpandedName = FileListColumnLayoutService.ClampWidth(FileListColumn.Name, leafTextW + 16d + 2 * 16d + 44d);
        Assert.Equal(expectedExpandedName, expandedNameWidth);
        Assert.True(expandedNameWidth > collapsedNameWidth);

        // Detail columns include expanded children without adding tree indent
        var extTextW = MeasureWithEngine(engine, deepWideLeafEntry.ExtensionText, 12f);
        Assert.Equal(
            FileListColumnLayoutService.ClampWidth(FileListColumn.Extension, extTextW + 16d),
            view.MeasureAutoFitColumnWidth(FileListColumn.Extension, headerMinWidth: 0));

        // Same-name child at depth 2 still gets +32px over depth 0 even when it's the only wide leaf
        var sameNameOnlyView = CreatePaintedList(engine, ViewMode.Tree);
        var wideRootName = "shared_tree_node_identifier_for_depth_check";
        var rDir = Path.Combine(VirtualRoot, "depth-dup", wideRootName);
        var sDir = Path.Combine(rDir, "mid");
        var dFile = Path.Combine(sDir, wideRootName);
        sameNameOnlyView.Entries = [MakeEntry(rDir, isDirectory: true)];
        sameNameOnlyView.OnLoadTreeChildren = path =>
        {
            if (path == rDir) return Task.FromResult<IReadOnlyList<FileSystemEntry>>([MakeEntry(sDir, isDirectory: true)]);
            if (path == sDir) return Task.FromResult<IReadOnlyList<FileSystemEntry>>([MakeEntry(dFile, size: 10)]);
            return Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);
        };
        var beforeSameName = sameNameOnlyView.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0);
        Assert.True(sameNameOnlyView.ToggleTreeExpand(rDir));
        await WaitForTreeCacheKeyAsync(sameNameOnlyView, rDir);
        Assert.True(sameNameOnlyView.ToggleTreeExpand(sDir));
        await WaitForTreeCacheKeyAsync(sameNameOnlyView, sDir);
        var afterSameName = sameNameOnlyView.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0);
        Assert.Equal(beforeSameName + 32d, afterSameName);

        // Collapsing root removes children from projected rows and shrinks back
        Assert.False(view.ToggleTreeExpand(rootDir));
        Assert.Equal(collapsedNameWidth, view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0));
    }

    [Fact]
    public void MeasureAutoFitColumnWidth_LargeList_SamplesVisibleWindowAndIsDeterministic()
    {
        var engine = new TestTextEngine();
        var view = CreatePaintedList(engine, ViewMode.List, width: 900f, height: 300f);

        const int total = 4000;
        const int visibleWideIndex = 2503; // Prime-like index unlikely to align with stride
        const string visibleWideName = "Visible_Viewport_Ultra_Wide_Document_Name_For_Large_List_Sampling_Check.pdf";

        var entries = new List<FileSystemEntry>(total);
        for (var i = 0; i < total; i++)
        {
            var name = i == visibleWideIndex ? visibleWideName : $"f{i:D4}.txt";
            entries.Add(MakeEntry(Path.Combine(VirtualRoot, "large", name), size: 100 + i));
        }

        view.Entries = entries;

        // Scroll directly to visibleWideIndex (RowHeight = 30 -> Y = 2503 * 30 = 75090)
        view.BenchSetScrollY(visibleWideIndex * FastFileListView.RowHeight);

        var expectedWide = FileListColumnLayoutService.ClampWidth(
            FileListColumn.Name,
            MeasureWithEngine(engine, visibleWideName, 13f) + 44d);

        var firstRun = view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0, maxSamples: 120);
        var secondRun = view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0, maxSamples: 120);
        Assert.Equal(expectedWide, firstRun);
        Assert.Equal(firstRun, secondRun);

        // With wide entry at index 0 and viewport scrolled far away, strided full-list sampling still captures index 0.
        entries[0] = MakeEntry(Path.Combine(VirtualRoot, "large", visibleWideName), size: 512);
        entries[visibleWideIndex] = MakeEntry(Path.Combine(VirtualRoot, "large", "short.txt"), size: 512);
        view.Entries = entries.ToList();
        view.BenchSetScrollY(visibleWideIndex * FastFileListView.RowHeight);

        var stridedRun = view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0, maxSamples: 120);
        Assert.Equal(expectedWide, stridedRun);
    }

    [Fact]
    public void MeasureAutoFitColumnWidth_GroupedList_SkipsGroupHeadersAndMeasuresDataRows()
    {
        var engine = new TestTextEngine();
        var view = CreatePaintedList(engine, ViewMode.List);
        view.GroupField = GroupField.Type;

        var longName = "Grouped_Section_Widest_Presentation_Deck_2026.pdf";
        view.Entries =
        [
            MakeEntry(Path.Combine(VirtualRoot, "FolderA"), isDirectory: true),
            MakeEntry(Path.Combine(VirtualRoot, "note.txt"), size: 64),
            MakeEntry(Path.Combine(VirtualRoot, longName), size: 1024)
        ];

        var expected = FileListColumnLayoutService.ClampWidth(
            FileListColumn.Name,
            MeasureWithEngine(engine, longName, 13f) + 44d);

        Assert.Equal(expected, view.MeasureAutoFitColumnWidth(FileListColumn.Name, headerMinWidth: 0));
    }

    [Fact]
    public void MeasureHeaderMinWidth_MatchesHeaderChromeAndActsAsAutoFitFloor()
    {
        var engine = new TestTextEngine();
        var view = CreatePaintedList(engine, ViewMode.List);

        var nameHeader = view.MeasureHeaderMinWidth(FileListColumn.Name);
        var modifiedHeader = view.MeasureHeaderMinWidth(FileListColumn.Modified);
        var createdHeader = view.MeasureHeaderMinWidth(FileListColumn.Created);
        var extHeader = view.MeasureHeaderMinWidth(FileListColumn.Extension);

        var nameLabelW = MeasureWithEngine(engine, FastFileListView.GetColumnDisplayName(FileListColumn.Name), 12f, AwFontWeight.SemiBold);
        var modLabelW = MeasureWithEngine(engine, FastFileListView.GetColumnDisplayName(FileListColumn.Modified), 12f, AwFontWeight.SemiBold);
        var createdLabelW = MeasureWithEngine(engine, FastFileListView.GetColumnDisplayName(FileListColumn.Created), 12f, AwFontWeight.SemiBold);
        var extLabelW = MeasureWithEngine(engine, FastFileListView.GetColumnDisplayName(FileListColumn.Extension), 12f, AwFontWeight.SemiBold);

        Assert.Equal(nameLabelW + 58d + (FileListHeaderView.NameTextInset - FileListHeaderView.CellPadX), nameHeader);
        Assert.Equal(modLabelW + 58d, modifiedHeader);
        Assert.Equal(createdLabelW + 34d, createdHeader);
        Assert.Equal(extLabelW + 34d, extHeader);

        // On short content, headerMinWidth acts as the minimum floor
        view.Entries = [MakeEntry(Path.Combine(VirtualRoot, "x.c"), size: 1)];
        var fittedExt = view.MeasureAutoFitColumnWidth(FileListColumn.Extension, extHeader);
        Assert.Equal(FileListColumnLayoutService.ClampWidth(FileListColumn.Extension, extHeader), fittedExt);
    }
}
