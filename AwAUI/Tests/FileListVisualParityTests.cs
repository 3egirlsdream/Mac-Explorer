using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Text;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services.Impl;
using MacExplorer.ViewModels;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class FileListVisualParityTests
{
    private static FileSystemEntry MakeEntry(
        string fullPath,
        bool isDirectory = false,
        long size = 1024,
        DateTime? lastModified = null,
        DateTime? created = null)
    {
        var slash = fullPath.LastIndexOf('/');
        var name = slash >= 0 ? fullPath[(slash + 1)..] : fullPath;
        var dot = isDirectory ? -1 : name.LastIndexOf('.');
        var ext = dot >= 0 ? name[dot..] : string.Empty;
        return new FileSystemEntry
        {
            Name = name,
            FullPath = fullPath,
            IsDirectory = isDirectory,
            Size = size,
            Extension = ext,
            LastModified = lastModified ?? new DateTime(2026, 3, 15, 10, 30, 0),
            Created = created ?? new DateTime(2026, 3, 1, 9, 0, 0)
        };
    }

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

    private static List<object> GetSlots(FastFileListView view)
    {
        var raw = (System.Collections.IEnumerable)GetField(view, "_slots")!;
        return raw.Cast<object>().ToList();
    }

    private static T GetSlotProp<T>(object slot, string propName)
        => (T)slot.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(slot)!;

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

    private static Element MakeRectElement(Rect rect)
    {
        var el = new Element("div");
        var backing = typeof(Element).GetField("<BoundingRect>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("BoundingRect backing field not found on Element.");
        backing.SetValue(el, rect);
        return el;
    }

    private static PointerEvent MakePointerEvent(
        Point pos,
        Element? currentTarget = null,
        PointerButtons button = PointerButtons.Left,
        string type = "pointermove")
    {
        var evt = new PointerEvent(type);
        SetEventProp(evt, "Position", pos);
        SetEventProp(evt, "Button", button);
        SetEventProp(evt, "Modifiers", KeyModifiers.None);
        SetEventProp(evt, "ClickCount", 1);
        if (currentTarget != null)
            SetEventProp(evt, "CurrentTarget", currentTarget);
        return evt;
    }

    private static void SetEventProp(object evt, string name, object? value)
    {
        var type = evt.GetType();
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
        var field = type.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Cannot set '{name}' on {type.Name}.");
        field.SetValue(evt, value);
    }

    // 1. Grid 56x56 document/image thumbnail uses square shadow & uniform aspect fit without rounded clipping;
    //    outer Standard / CompactCard / Waterfall card styles remain intact.
    [Fact]
    public void StandardGridThumbnail_UsesSquareShadowAndUniformFit_WhilePreservingOuterCardStyles()
    {
        Assert.Equal(0f, FastFileListView.ThumbnailCornerRadius);

        var cellIconBox = new Rect(283f, 161f, 56f, 56f);

        // Square document/icon bitmap fills 56x56 exactly
        var squareDest = FastFileListView.ComputeUniformThumbnailRect(cellIconBox, 112f, 112f);
        Assert.Equal(283f, squareDest.X, 3);
        Assert.Equal(161f, squareDest.Y, 3);
        Assert.Equal(56f, squareDest.Width, 3);
        Assert.Equal(56f, squareDest.Height, 3);

        // Portrait document thumbnail (e.g. A4 ratio 80x112) fits height=56, width=40, centered horizontally
        var portraitDest = FastFileListView.ComputeUniformThumbnailRect(cellIconBox, 80f, 112f);
        Assert.Equal(291f, portraitDest.X, 3);
        Assert.Equal(161f, portraitDest.Y, 3);
        Assert.Equal(40f, portraitDest.Width, 3);
        Assert.Equal(56f, portraitDest.Height, 3);

        // Landscape image thumbnail (160x100) fits width=56, height=35, centered vertically
        var landscapeDest = FastFileListView.ComputeUniformThumbnailRect(cellIconBox, 160f, 100f);
        Assert.Equal(283f, landscapeDest.X, 3);
        Assert.Equal(171.5f, landscapeDest.Y, 3);
        Assert.Equal(56f, landscapeDest.Width, 3);
        Assert.Equal(35f, landscapeDest.Height, 3);

        // Rendering with square shadow executes cleanly without rounded clip
        var icon = SvgIconCache.GetFileIcon("file", ".pdf", 128);
        Assert.NotNull(icon.NativeBitmap);
        var dc = new DrawingContext(256);
        FastFileListView.DrawBitmap(dc, icon.NativeBitmap!, cellIconBox, withShadow: true, Color.FromRgba(0, 0, 0, 40));

        // Verify all three Grid view card styles still keep their outer card corner radii & layout geometry
        var entries = new[]
        {
            MakeEntry("/virtual/fixture/doc.pdf", size: 4096),
            MakeEntry("/virtual/fixture/photo.png", size: 8192)
        };
        var view = new FastFileListView { Mode = ViewMode.Grid, Entries = entries, ThumbnailZoomSize = 56 };

        view.GridLayout = GridLayoutMode.Standard;
        InvokePrivateVoid(view, "EnsureLayout", 1000f);
        Assert.Equal(2, GetSlots(view).Count);

        view.GridLayout = GridLayoutMode.CompactCard;
        view.Density = global::MacExplorer.AwAUI.Controls.GridDensity.UltraCompact;
        Assert.Equal(5f, InvokePrivate<float>(view, "GetCardCornerRadius"));
        view.Density = global::MacExplorer.AwAUI.Controls.GridDensity.Comfortable;
        Assert.Equal(8f, InvokePrivate<float>(view, "GetCardCornerRadius"));
        InvokePrivateVoid(view, "EnsureLayout", 1000f);
        Assert.Equal(2, GetSlots(view).Count);

        view.GridLayout = GridLayoutMode.Waterfall;
        InvokePrivateVoid(view, "EnsureLayout", 1000f);
        Assert.Equal(2, GetSlots(view).Count);
    }

    // 2. List/Tree header dropdown chevron uses tight viewBox at 12px (~11.4px effective width vs legacy ~11px)
    //    while keeping the 22x24 filter button click target unchanged.
    [Fact]
    public void FileListHeader_FilterChevronUsesTight12pxGeometry_AndPreservesClickTargetArea()
    {
        Assert.Equal(12f, FileListHeaderView.HeaderIconSize);
        Assert.Equal(22f, FileListHeaderView.FilterButtonWidth);
        Assert.Equal(24f, FileListHeaderView.FilterButtonHeight);

        var (chevSide, chevW, chevH) = FileListHeaderView.MeasureTightHeaderIcon(
            FileListHeaderView.ChevronDownPath,
            FileListHeaderView.HeaderIconSize);

        // Tight viewBox side (~10.5) replaces the old 16x16 viewBox that shrank the chevron to ~7.2px
        Assert.InRange(chevSide, 10.0f, 11.0f);
        Assert.InRange(chevW, 11.0f, 12.0f);
        Assert.InRange(chevH, 6.0f, 6.8f);

        // Filter & sort header icons also scale cleanly to ~11.5px major axis
        foreach (var path in new[]
        {
            FileListHeaderView.FilterPath,
            FileListHeaderView.SortUpPath,
            FileListHeaderView.SortDownPath,
            FileListHeaderView.SortBothPath
        })
        {
            var (_, w, h) = FileListHeaderView.MeasureTightHeaderIcon(path, FileListHeaderView.HeaderIconSize);
            Assert.InRange(MathF.Max(w, h), 11.0f, 12.0f);
        }

        var header = new FileListHeaderView
        {
            SortField = SortField.Name,
            SortAscending = true
        };
        var tree = InvokeBuild(header);

        var divs = new List<Div>();
        FindAll(tree, divs);
        var filterButtons = divs.Where(d => d.Class.ToString().Contains("fl-hdr-filter-btn", StringComparison.Ordinal)).ToList();
        Assert.Equal(4, filterButtons.Count);

        foreach (var btn in filterButtons)
        {
            Assert.NotNull(btn.OnClick);
            var icons = new List<Image>();
            FindAll(btn, icons);
            var icon = Assert.Single(icons);
            Assert.Equal(12f, icon.Width);
            Assert.Equal(12f, icon.Height);
            Assert.Contains("width:12px;height:12px;", icon.Style.ToString(), StringComparison.Ordinal);
        }

        // Verify the 22x24 click target hit area remains intact on filter buttons
        var filterBtnEl = MakeRectElement(new Rect(677f, 7f, FileListHeaderView.FilterButtonWidth, FileListHeaderView.FilterButtonHeight));
        Assert.True(GlobalControls.IsPointInElement(filterBtnEl, new Point(678f, 8f)));
        Assert.True(GlobalControls.IsPointInElement(filterBtnEl, new Point(698f, 30f)));
        Assert.False(GlobalControls.IsPointInElement(filterBtnEl, new Point(676f, 18f)));
        Assert.False(GlobalControls.IsPointInElement(filterBtnEl, new Point(700f, 18f)));
    }

    // 3. List/Tree row stripes, selection, and hit-test stop at ContentRight (viewportWidth - 13px),
    //    matching legacy FastFileList.ContentRight while preserving header column positions.
    [Fact]
    public void ListAndTreeRows_RightBoundaryMatchesContentRight_AndExcludesRightGutterFromHits()
    {
        // Mirrors 1240x760 fixture geometry: surface [228..1228] (width 1000), ContentRight = 987 (window x=1215, deflated right 1214.5)
        const float surfaceLeft = 228f;
        const float viewportWidth = 1000f;
        var entries = new[]
        {
            MakeEntry("/virtual/fixture/FolderA", isDirectory: true),
            MakeEntry("/virtual/fixture/notes.md", size: 2048),
            MakeEntry("/virtual/fixture/photo.png", size: 65536)
        };

        var columns = FileListHeaderView.ComputeColumnLayout(
            viewportWidth,
            FileListHeaderView.DefaultColumnWidths,
            FileListHeaderView.DefaultHiddenColumns);

        // Header columns still span [13 .. viewportWidth - 13] unchanged
        Assert.Equal(13f, columns[0].X, 3);
        Assert.Equal(viewportWidth - 13f, columns[^1].X + columns[^1].Width, 3);

        var contentRight = FastFileListView.ComputeListRowRight(viewportWidth, columns);
        Assert.Equal(viewportWidth - 13f, contentRight, 3);
        Assert.Equal(1215f, surfaceLeft + contentRight, 3);

        // Verify List mode slot width, deflated stripe/selection right edge, and hit-test boundary
        var listView = new FastFileListView
        {
            Mode = ViewMode.List,
            Entries = entries,
            TopInset = 0f
        };
        SetField(listView, "_lastWidth", viewportWidth);
        SetField(listView, "_lastHeight", 500f);
        InvokePrivateVoid(listView, "EnsureLayout", viewportWidth);

        var listSlots = GetSlots(listView);
        Assert.Equal(3, listSlots.Count);
        foreach (var slot in listSlots)
        {
            var bounds = GetSlotProp<Rect>(slot, "Bounds");
            Assert.Equal(0f, bounds.X, 3);
            Assert.Equal(contentRight, bounds.Width, 3);

            var highlightRect = FastFileListView.ComputeListRowHighlightRect(bounds);
            Assert.Equal(0.5f, highlightRect.Left, 3);
            Assert.Equal(contentRight - 0.5f, highlightRect.Right, 3);
            Assert.Equal(1214.5f, surfaceLeft + highlightRect.Right, 3);
        }

        // Hit-test inside content row hits row 0; inside 13px right gutter misses
        var surface = MakeRectElement(new Rect(surfaceLeft, 100f, viewportWidth, 500f));
        Assert.Equal(0, InvokePrivate<int>(listView, "HitTestSlot", new Point(contentRight - 1f, 15f)));
        Assert.Equal(-1, InvokePrivate<int>(listView, "HitTestSlot", new Point(contentRight + 1f, 15f)));
        Assert.Equal(-1, InvokePrivate<int>(listView, "HitTestSlot", new Point(viewportWidth - 2f, 15f)));

        // Pointer hover/click in right gutter does not hover or select row 0
        InvokePrivateVoid(listView, "HandlePointerMove", MakePointerEvent(new Point(surfaceLeft + contentRight + 4f, 115f), surface));
        Assert.Equal(-1, (int)GetField(listView, "_hoveredSlotIndex")!);
        InvokePrivateVoid(listView, "HandlePointerDown", MakePointerEvent(new Point(surfaceLeft + contentRight + 4f, 115f), surface, PointerButtons.Left, "pointerdown"));
        Assert.Null(listView.SelectedPath);

        // Pointer click inside row selects row 0
        InvokePrivateVoid(listView, "HandlePointerDown", MakePointerEvent(new Point(surfaceLeft + contentRight - 4f, 115f), surface, PointerButtons.Left, "pointerdown"));
        Assert.Equal(entries[0].FullPath, listView.SelectedPath);

        // Marquee drag wholly inside the 13px right gutter selects nothing
        InvokePrivateVoid(listView, "HandlePointerDown", MakePointerEvent(new Point(surfaceLeft + contentRight + 2f, 105f), surface, PointerButtons.Left, "pointerdown"));
        InvokePrivateVoid(listView, "HandlePointerMove", MakePointerEvent(new Point(surfaceLeft + viewportWidth - 2f, 185f), surface, PointerButtons.Left, "pointermove"));
        InvokePrivateVoid(listView, "HandlePointerUp", MakePointerEvent(new Point(surfaceLeft + viewportWidth - 2f, 185f), surface, PointerButtons.Left, "pointerup"));
        Assert.Empty(listView.SelectedPaths);

        // Verify Tree mode (including expanded child rows) uses the same ContentRight boundary
        var childEntry = MakeEntry("/virtual/fixture/FolderA/child.txt", size: 64);
        var treeView = new FastFileListView
        {
            Mode = ViewMode.Tree,
            Entries = entries,
            TopInset = 0f
        };
        var expanded = (HashSet<string>)GetField(treeView, "_expandedTreePaths")!;
        expanded.Add(entries[0].FullPath);
        var childrenCache = (System.Collections.IDictionary)GetField(treeView, "_treeChildrenCache")!;
        childrenCache[entries[0].FullPath] = new List<FileSystemEntry> { childEntry };
        var hasChildrenCache = (System.Collections.IDictionary)GetField(treeView, "_treeHasChildrenCache")!;
        hasChildrenCache[entries[0].FullPath] = true;

        SetField(treeView, "_lastWidth", viewportWidth);
        SetField(treeView, "_lastHeight", 500f);
        InvokePrivateVoid(treeView, "EnsureLayout", viewportWidth);

        var treeSlots = GetSlots(treeView);
        Assert.Equal(4, treeSlots.Count);
        foreach (var slot in treeSlots)
        {
            var bounds = GetSlotProp<Rect>(slot, "Bounds");
            Assert.Equal(contentRight, bounds.Width, 3);
        }
    }

    // 4. Detail column cell values match legacy FastFileListDetailColumn geometry:
    //    Modified/Type/Created/Extension start at col.X (0 left pad, width - 8);
    //    Size right-aligns with 12px right inset (right edge = col.X + col.Width - 12).
    [Fact]
    public void ListDetailColumnValues_AlignWithLegacyFastFileListDetailColumnGeometry()
    {
        const float surfaceLeft = 228f;
        const float viewportWidth = 1000f;

        var columns = FileListHeaderView.ComputeColumnLayout(
            viewportWidth,
            FileListHeaderView.DefaultColumnWidths,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase));

        // Also check default 4-column layout matching 1240x760 fixture (Modified=170, Size=110, Type=230)
        var defaultCols = FileListHeaderView.ComputeColumnLayout(
            viewportWidth,
            FileListHeaderView.DefaultColumnWidths,
            FileListHeaderView.DefaultHiddenColumns);

        var modCol = defaultCols.Single(c => c.Key == "Modified");
        var sizeCol = defaultCols.Single(c => c.Key == "Size");
        var typeCol = defaultCols.Single(c => c.Key == "Type");

        var (modX, modW, modAlign) = FastFileListView.ComputeDetailCellTextBox(modCol);
        Assert.Equal(modCol.X, modX, 3);
        Assert.Equal(modCol.Width - 8f, modW, 3);
        Assert.Equal(TextAlign.Left, modAlign);
        Assert.Equal(705f, surfaceLeft + modX, 3);

        var (sizeX, sizeW, sizeAlign) = FastFileListView.ComputeDetailCellTextBox(sizeCol);
        Assert.Equal(sizeCol.X, sizeX, 3);
        Assert.Equal(sizeCol.Width - 12f, sizeW, 3);
        Assert.Equal(TextAlign.Right, sizeAlign);
        // Right edge of Size text box sits 12px left of Size column right edge (window x = 973, last glyph pixel 972)
        Assert.Equal(sizeCol.X + sizeCol.Width - 12f, sizeX + sizeW, 3);
        Assert.Equal(973f, surfaceLeft + sizeX + sizeW, 3);

        var (typeX, typeW, typeAlign) = FastFileListView.ComputeDetailCellTextBox(typeCol);
        Assert.Equal(typeCol.X, typeX, 3);
        Assert.Equal(typeCol.Width - 8f, typeW, 3);
        Assert.Equal(TextAlign.Left, typeAlign);
        Assert.Equal(985f, surfaceLeft + typeX, 3);

        // Optional Created & Extension columns follow the same left-aligned rule (Left + 0, Width - 8)
        var createdCol = columns.Single(c => c.Key == "Created");
        var extCol = columns.Single(c => c.Key == "Extension");

        var (createdX, createdW, createdAlign) = FastFileListView.ComputeDetailCellTextBox(createdCol);
        Assert.Equal(createdCol.X, createdX, 3);
        Assert.Equal(createdCol.Width - 8f, createdW, 3);
        Assert.Equal(TextAlign.Left, createdAlign);

        var (extX, extW, extAlign) = FastFileListView.ComputeDetailCellTextBox(extCol);
        Assert.Equal(extCol.X, extX, 3);
        Assert.Equal(extCol.Width - 8f, extW, 3);
        Assert.Equal(TextAlign.Left, extAlign);
    }
}
