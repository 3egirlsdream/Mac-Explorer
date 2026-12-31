using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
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
using MacExplorer.Services;
using MacExplorer.ViewModels;
using Xunit;
using AwFontWeight = global::AwAUI.Graphics.Text.FontWeight;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class FileNameTruncationParityTests
{
    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

        public event Action<string>? SettingChanged;

        public string? Get(string key)
            => _values.TryGetValue(key, out var value) ? value : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw))
                return defaultValue;
            try
            {
                return (T)Convert.ChangeType(raw, typeof(T), CultureInfo.InvariantCulture);
            }
            catch
            {
                return defaultValue;
            }
        }

        public void Set(string key, string value)
        {
            _values[key] = value;
            SettingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
            => Set(key, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);

        public Dictionary<string, string> GetAll()
            => new(_values, StringComparer.OrdinalIgnoreCase);
    }

    private static FileSystemEntry MakeEntry(
        string name,
        bool isDirectory = false,
        long size = 2048,
        string? dir = null)
    {
        var root = dir ?? Path.Combine(Path.GetTempPath(), "trunc-parity");
        var fullPath = Path.Combine(root, name);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = fullPath,
            IsDirectory = isDirectory,
            Size = isDirectory ? 0 : size,
            Extension = isDirectory ? string.Empty : Path.GetExtension(name),
            LastModified = new DateTime(2026, 6, 15, 14, 30, 0),
            Created = new DateTime(2026, 6, 1, 9, 0, 0)
        };
    }

    private static float ComputeListNameWidth(FastFileListView view, float viewportWidth, float treeIndent = 0f)
    {
        var columns = FileListHeaderView.ComputeColumnLayout(viewportWidth, view.ColumnWidths, view.HiddenColumns, view.ColumnOrder);
        var nameCol = FileListHeaderView.FindNameColumn(columns, FileListHeaderView.OuterInset, Math.Max(120f, viewportWidth - FileListHeaderView.OuterInset * 2f));
        var textX = nameCol.X + (FileListHeaderView.NameTextInset + 2f) + treeIndent;
        return Math.Max(40f, nameCol.X + nameCol.Width - textX - FileListHeaderView.CellPadX);
    }

    private static bool HasUnpairedSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return true;
                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasOrphanedCombiningMarkAfterEllipsis(string text)
    {
        var idx = text.IndexOf('…');
        if (idx < 0 || idx + 1 >= text.Length) return false;
        var cat = CharUnicodeInfo.GetUnicodeCategory(text[idx + 1]);
        return cat is UnicodeCategory.NonSpacingMark
            or UnicodeCategory.SpacingCombiningMark
            or UnicodeCategory.EnclosingMark;
    }

    private static void InvokePrivateVoid(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Method '{methodName}' not found on {target.GetType().Name}.");
        method.Invoke(target, args);
    }

    private static T InvokePrivate<T>(object target, string methodName, params object?[] args)
    {
        var method = target.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Method '{methodName}' not found on {target.GetType().Name}.");
        return (T)method.Invoke(target, args)!;
    }

    private static object? GetField(object target, string fieldName)
    {
        var field = target.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Field '{fieldName}' not found on {target.GetType().Name}.");
        return field.GetValue(target);
    }

    private static List<object> GetSlots(FastFileListView view)
        => ((IEnumerable)GetField(view, "_slots")!).Cast<object>().ToList();

    private static T GetSlotProp<T>(object slot, string propName)
        => (T)slot.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(slot)!;

    [Fact]
    public void ListMode_MiddleVsEndTruncation_DiffersAndPreservesExtension()
    {
        const string longName = "quarterly_financial_summary_report_final_approved_2026.pdf";
        const string shortName = "a.md";
        var settings = new FakeSettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");

        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Settings = settings,
            ColumnWidths = new Dictionary<string, double> { ["Name"] = 180d },
            Entries = [MakeEntry(longName), MakeEntry(shortName)]
        };

        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        const float viewportWidth = 640f;
        var textW = ComputeListNameWidth(view, viewportWidth);

        // Middle mode preserves extension and places ellipsis inside the name
        view.PaintCore(engine, dc, viewportWidth, 240f);
        Assert.True(view.TryGetCachedFileNameForTest(longName, 13f, textW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.Middle, out var midLong));
        Assert.True(view.TryGetCachedFileNameForTest(shortName, 13f, textW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.Middle, out var midShort));

        Assert.Equal(shortName, midShort.FittedText);
        Assert.NotEqual(longName, midLong.FittedText);
        Assert.Contains("…", midLong.FittedText);
        Assert.EndsWith(".pdf", midLong.FittedText, StringComparison.Ordinal);
        Assert.False(midLong.FittedText.EndsWith("…", StringComparison.Ordinal));
        Assert.True(midLong.Layout.Width <= textW + 0.01f);

        // Switch to End mode -> trailing ellipsis, drops extension
        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        view.PaintCore(engine, dc, viewportWidth, 240f);
        Assert.True(view.TryGetCachedFileNameForTest(longName, 13f, textW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.End, out var endLong));
        Assert.True(view.TryGetCachedFileNameForTest(shortName, 13f, textW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.End, out var endShort));

        Assert.Equal(shortName, endShort.FittedText);
        Assert.NotEqual(longName, endLong.FittedText);
        Assert.EndsWith("…", endLong.FittedText, StringComparison.Ordinal);
        Assert.False(endLong.FittedText.EndsWith(".pdf", StringComparison.Ordinal));
        Assert.NotEqual(midLong.FittedText, endLong.FittedText);
        Assert.True(endLong.Layout.Width <= textW + 0.01f);
    }

    [Fact]
    public async Task TreeMode_IndentedChildren_ApplyMiddleAndEndTruncation()
    {
        const string folderName = "EngineeringDocuments";
        const string childName = "architecture_migration_specification_review_draft_2026.docx";
        var parent = MakeEntry(folderName, isDirectory: true, dir: Path.Combine(Path.GetTempPath(), "tree-trunc"));
        var child = MakeEntry(childName, dir: parent.FullPath);

        var settings = new FakeSettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");

        var view = new FastFileListView
        {
            Mode = ViewMode.Tree,
            Settings = settings,
            ColumnWidths = new Dictionary<string, double> { ["Name"] = 200d },
            Entries = [parent],
            OnLoadTreeChildren = path => path == parent.FullPath
                ? Task.FromResult<IReadOnlyList<FileSystemEntry>>([child])
                : Task.FromResult<IReadOnlyList<FileSystemEntry>>([])
        };

        Assert.True(view.ToggleTreeExpand(parent.FullPath));
        var cache = (IDictionary)GetField(view, "_treeChildrenCache")!;
        var deadline = Environment.TickCount64 + 3000;
        while (!cache.Contains(parent.FullPath) && Environment.TickCount64 < deadline)
            await Task.Delay(10);
        Assert.True(cache.Contains(parent.FullPath));

        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        const float viewportWidth = 640f;
        // Depth 1 tree indent = 1 * TreeIndentStep(16) + TreeDisclosureSlotWidth(16) = 32px
        var childTextW = ComputeListNameWidth(view, viewportWidth, treeIndent: 32f);

        view.PaintCore(engine, dc, viewportWidth, 240f);
        Assert.True(view.TryGetCachedFileNameForTest(childName, 13f, childTextW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.Middle, out var midChild));
        Assert.Contains("…", midChild.FittedText);
        Assert.EndsWith(".docx", midChild.FittedText, StringComparison.Ordinal);
        Assert.False(midChild.FittedText.EndsWith("…", StringComparison.Ordinal));

        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        view.PaintCore(engine, dc, viewportWidth, 240f);
        Assert.True(view.TryGetCachedFileNameForTest(childName, 13f, childTextW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.End, out var endChild));
        Assert.EndsWith("…", endChild.FittedText, StringComparison.Ordinal);
        Assert.False(endChild.FittedText.EndsWith(".docx", StringComparison.Ordinal));
        Assert.NotEqual(midChild.FittedText, endChild.FittedText);
    }

    [Fact]
    public void StandardGridMode_PreservesTwoLinesAndIconGeometry_AndTruncatesOverflowPerMode()
    {
        const string shortName = "a.txt";
        const string overflowName = "Quarterly Financial Summary Report Final Approved Archive Version 2026.pdf";
        var settings = new FakeSettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");

        var view = new FastFileListView
        {
            Mode = ViewMode.Grid,
            GridLayout = GridLayoutMode.Standard,
            ThumbnailZoomSize = 56,
            Settings = settings,
            Entries = [MakeEntry(shortName), MakeEntry(overflowName)]
        };

        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        var nameMaxW = Math.Max(20f, view.ThumbnailZoomSize + 36f); // 56 + 36 = 92px

        view.PaintCore(engine, dc, 600f, 400f);

        // Icon and cell geometry remain exact 1:1 Standard Grid (CellW = IconSize + 64, CellH >= IconSize + 50 + twoLineH)
        var slots = GetSlots(view);
        Assert.Equal(2, slots.Count);
        var firstBounds = GetSlotProp<Rect>(slots[0], "Bounds");
        Assert.Equal(56f + 64f, firstBounds.Width, 2);
        Assert.True(firstBounds.Height >= 56f + 50f + 20f);

        Assert.True(view.TryGetCachedFileNameForTest(shortName, 12f, nameMaxW, TextAlign.Left, AwFontWeight.Normal, 2, GalleryFileName.TruncationMode.Middle, out var shortEntry));
        Assert.Equal(shortName, shortEntry.FittedText);
        Assert.Equal(1, shortEntry.Layout.LineCount);

        Assert.True(view.TryGetCachedFileNameForTest(overflowName, 12f, nameMaxW, TextAlign.Left, AwFontWeight.Normal, 2, GalleryFileName.TruncationMode.Middle, out var midGrid));
        Assert.NotEqual(overflowName, midGrid.FittedText);
        Assert.Contains("…", midGrid.FittedText);
        Assert.EndsWith(".pdf", midGrid.FittedText, StringComparison.Ordinal);
        Assert.False(midGrid.FittedText.EndsWith("…", StringComparison.Ordinal));
        Assert.InRange(midGrid.Layout.LineCount, 1, 2);
        Assert.True(midGrid.Layout.Width <= nameMaxW + 0.01f);

        // Two-line text that fits within 2 lines is NOT truncated
        var twoLineFitName = "Alpha Beta Gamma.pdf";
        var twoLineRes = view.GetOrCreateFileNameLayoutEntry(engine, twoLineFitName, 12f, nameMaxW, TextAlign.Left, AwFontWeight.Normal, maxLines: 2, GalleryFileName.TruncationMode.Middle);
        Assert.InRange(twoLineRes.Layout.LineCount, 1, 2);
        if (twoLineRes.Layout.Width <= nameMaxW + 0.01f && !twoLineRes.FittedText.Contains('…'))
            Assert.Equal(twoLineFitName, twoLineRes.FittedText);

        // Switch to End mode -> 2-line overflow uses trailing ellipsis
        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        view.PaintCore(engine, dc, 600f, 400f);

        Assert.True(view.TryGetCachedFileNameForTest(overflowName, 12f, nameMaxW, TextAlign.Left, AwFontWeight.Normal, 2, GalleryFileName.TruncationMode.End, out var endGrid));
        Assert.NotEqual(overflowName, endGrid.FittedText);
        Assert.EndsWith("…", endGrid.FittedText, StringComparison.Ordinal);
        Assert.False(endGrid.FittedText.EndsWith(".pdf", StringComparison.Ordinal));
        Assert.NotEqual(midGrid.FittedText, endGrid.FittedText);
        Assert.InRange(endGrid.Layout.LineCount, 1, 2);
        Assert.True(endGrid.Layout.Width <= nameMaxW + 0.01f);
    }

    [Fact]
    public void CompactCardGrid_AppliesMiddleAndEndTruncationToCaption()
    {
        const string longPhoto = "summer_vacation_mountain_panorama_highres_2026.png";
        var settings = new FakeSettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");

        var view = new FastFileListView
        {
            Mode = ViewMode.Grid,
            GridLayout = GridLayoutMode.CompactCard,
            Density = global::MacExplorer.AwAUI.Controls.GridDensity.Comfortable,
            ThumbnailZoomSize = 90,
            Settings = settings,
            Entries = [MakeEntry(longPhoto)]
        };

        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        view.PaintCore(engine, dc, 400f, 300f);

        var slotBounds = GetSlotProp<Rect>(GetSlots(view)[0], "Bounds");
        var cardW = slotBounds.Width - 2f;
        var cardH = slotBounds.Height - 2f;
        var fontSize = cardH <= 96f ? 10.5f : cardH <= 140f ? 11.5f : 12.5f;
        var padX = cardW <= 64f ? 4f : 8f;
        var textMaxW = Math.Max(1f, cardW - padX * 2f);

        Assert.True(view.TryGetCachedFileNameForTest(longPhoto, fontSize, textMaxW, TextAlign.Left, AwFontWeight.Medium, 1, GalleryFileName.TruncationMode.Middle, out var midCard));
        Assert.Contains("…", midCard.FittedText);
        Assert.EndsWith(".png", midCard.FittedText, StringComparison.Ordinal);
        Assert.False(midCard.FittedText.EndsWith("…", StringComparison.Ordinal));

        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        view.PaintCore(engine, dc, 400f, 300f);

        Assert.True(view.TryGetCachedFileNameForTest(longPhoto, fontSize, textMaxW, TextAlign.Left, AwFontWeight.Medium, 1, GalleryFileName.TruncationMode.End, out var endCard));
        Assert.EndsWith("…", endCard.FittedText, StringComparison.Ordinal);
        Assert.False(endCard.FittedText.EndsWith(".png", StringComparison.Ordinal));
        Assert.NotEqual(midCard.FittedText, endCard.FittedText);
    }

    [Fact]
    public void GraphemeSafety_CjkEmojiCombiningMarksAndExtensions_NeverSplitClusters()
    {
        var view = new FastFileListView();
        var engine = new TestTextEngine();

        var cases = new (string Name, string? ExpectedMiddleSuffix)[]
        {
            ("年度季度财务分析汇总归档最终确认版本文档补充说明材料审核记录最终稿2026.xlsx", ".xlsx"),
            ("🎉🚀🔥🌟✨_summer_🌅🏖️_vacation_photos_mountain_panorama_archive_final_🌟✨_2026.png", ".png"),
            ("re\u0301sume\u0301_cafe\u0301_nai\u0308ve_re\u0301sume\u0301_cafe\u0301_presentation_final_review_2026.pdf", ".pdf"),
            ("project_release_snapshot_deployment_archive_backup_verified_2026.tar.gz", ".gz"),
            (".very_long_hidden_configuration_file_settings_profile_override_2026", null),
            ("VeryLongFolderNameWithoutAnyExtensionSuffixForTruncationParity2026", null)
        };

        foreach (var (name, expectedExt) in cases)
        {
            foreach (var maxLines in new[] { 1, 2 })
            {
                var width = maxLines == 1 ? 110f : 74f;
                var mid = view.GetOrCreateFileNameLayoutEntry(engine, name, 13f, width, TextAlign.Left, AwFontWeight.Normal, maxLines, GalleryFileName.TruncationMode.Middle);
                var end = view.GetOrCreateFileNameLayoutEntry(engine, name, 13f, width, TextAlign.Left, AwFontWeight.Normal, maxLines, GalleryFileName.TruncationMode.End);

                Assert.False(HasUnpairedSurrogate(mid.FittedText), $"Unpaired surrogate in Middle mode for '{name}': '{mid.FittedText}'");
                Assert.False(HasUnpairedSurrogate(end.FittedText), $"Unpaired surrogate in End mode for '{name}': '{end.FittedText}'");
                Assert.False(HasOrphanedCombiningMarkAfterEllipsis(mid.FittedText), $"Split combining mark in Middle mode for '{name}': '{mid.FittedText}'");
                Assert.False(HasOrphanedCombiningMarkAfterEllipsis(end.FittedText), $"Split combining mark in End mode for '{name}': '{end.FittedText}'");

                Assert.Contains("…", mid.FittedText);
                Assert.EndsWith("…", end.FittedText, StringComparison.Ordinal);
                Assert.NotEqual(mid.FittedText, end.FittedText);
                Assert.InRange(mid.Layout.LineCount, 1, maxLines);
                Assert.InRange(end.Layout.LineCount, 1, maxLines);

                if (expectedExt != null)
                {
                    Assert.EndsWith(expectedExt, mid.FittedText, StringComparison.Ordinal);
                    Assert.False(end.FittedText.EndsWith(expectedExt, StringComparison.Ordinal));
                }
                else
                {
                    Assert.False(mid.FittedText.EndsWith("…", StringComparison.Ordinal));
                }
            }
        }
    }

    [Fact]
    public void ModeSwitch_ViaSettingsEvent_InvalidatesFileNameCacheAndBumpsPaintVersion()
    {
        const string longName = "quarterly_financial_summary_report_final_approved_2026.pdf";
        var settings = new FakeSettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");

        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Settings = settings,
            ColumnWidths = new Dictionary<string, double> { ["Name"] = 180d },
            Entries = [MakeEntry(longName)]
        };

        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);

        InvokePrivateVoid(view, "OnMount");
        try
        {
            view.PaintCore(engine, dc, 640f, 240f);
            Assert.Equal(GalleryFileName.TruncationMode.Middle, view.AppliedTruncationModeForTest);
            Assert.True(view.FileNameCacheCountForTest > 0);
            Assert.True(view.TextLayoutCacheCountForTest > 0);

            var paintVersionBefore = view.PaintVersionForTest;
            var nameCacheBefore = view.FileNameCacheCountForTest;
            var textCacheBefore = view.TextLayoutCacheCountForTest;

            // Unrelated setting change must NOT clear cache or bump paint version
            settings.Set("unrelated_setting_key", "value");
            Assert.Equal(nameCacheBefore, view.FileNameCacheCountForTest);
            Assert.Equal(paintVersionBefore, view.PaintVersionForTest);

            // Switching truncation mode clears ONLY file name cache and bumps paint version
            settings.Set(GalleryFileName.TruncationSettingKey, "End");
            Assert.Equal(GalleryFileName.TruncationMode.End, view.AppliedTruncationModeForTest);
            Assert.Equal(0, view.FileNameCacheCountForTest);
            Assert.True(view.PaintVersionForTest > paintVersionBefore);
            Assert.Equal(textCacheBefore, view.TextLayoutCacheCountForTest);

            // Repaint repopulates cache with End mode
            view.PaintCore(engine, dc, 640f, 240f);
            Assert.True(view.FileNameCacheCountForTest > 0);

            // Switching back to Middle clears again and bumps paint version
            var paintVersionAfterEnd = view.PaintVersionForTest;
            settings.Set(GalleryFileName.TruncationSettingKey, "Middle");
            Assert.Equal(GalleryFileName.TruncationMode.Middle, view.AppliedTruncationModeForTest);
            Assert.Equal(0, view.FileNameCacheCountForTest);
            Assert.True(view.PaintVersionForTest > paintVersionAfterEnd);
        }
        finally
        {
            InvokePrivateVoid(view, "OnUnmount");
        }

        // After unmount, settings changes must not trigger updates on disposed view
        var paintVersionAfterUnmount = view.PaintVersionForTest;
        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        Assert.Equal(paintVersionAfterUnmount, view.PaintVersionForTest);
    }

    [Fact]
    public void MorphAndDropTargetPreview_UseActiveTruncationMode()
    {
        const string longFile = "annual_engineering_roadmap_presentation_final_2026.pptx";
        const string longAppearing = "newly_appearing_quarter_architecture_review_notes_2026.docx";
        const string longFolder = "super_long_destination_project_archive_folder_2026";
        var folderEntry = MakeEntry(longFolder, isDirectory: true);
        var fileEntry = MakeEntry(longFile);
        var appearingEntry = MakeEntry(longAppearing);

        var settings = new FakeSettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");

        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Settings = settings,
            ColumnWidths = new Dictionary<string, double> { ["Name"] = 180d },
            DragOverPath = folderEntry.FullPath,
            Entries = [folderEntry, fileEntry]
        };

        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);
        const float viewportWidth = 640f;
        var listTextW = ComputeListNameWidth(view, viewportWidth);

        InvokePrivateVoid(view, "OnMount");
        try
        {
            // 1. Drop target highlight in List mode uses file name truncation cache (Middle)
            view.PaintCore(engine, dc, viewportWidth, 300f);
            Assert.True(view.TryGetCachedFileNameForTest(longFolder, 13f, listTextW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.Middle, out var dropMid));
            Assert.Contains("…", dropMid.FittedText);
            Assert.False(dropMid.FittedText.EndsWith("…", StringComparison.Ordinal));

            // 2. Morph List -> Standard Grid: Pass 3A (outgoing List), Pass 3B (incoming Grid), and Pass 4 (appearing Grid)
            var snapshot = InvokePrivate<object>(view, "CaptureMorphSnapshot", false, false, view.ThumbnailZoomSize);
            view.Mode = ViewMode.Grid;
            view.GridLayout = GridLayoutMode.Standard;
            view.DragOverPath = null;
            view.Entries = [folderEntry, fileEntry, appearingEntry];
            InvokePrivateVoid(view, "EnsureLayout", viewportWidth);
            InvokePrivateVoid(view, "StartMorph", snapshot, false, false);

            // Switch to End mode before morph paint -> clears cache live via SettingChanged
            settings.Set(GalleryFileName.TruncationSettingKey, "End");
            Assert.Equal(0, view.FileNameCacheCountForTest);

            // Early morph frame (p = 0.06 -> t ~ 0.17 < 0.38): Pass 3A outgoing List label (1-line, Left) + Pass 4 appearing Grid label
            var gridNameW = Math.Max(20f, view.ThumbnailZoomSize + 36f);
            view.StepMorphForTesting(MotionHelpers.MorphDurationMs * 0.06);
            view.PaintCore(engine, dc, viewportWidth, 300f);
            Assert.True(view.TryGetCachedFileNameForTest(longFile, 13f, listTextW, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.End, out var morphOutEnd));
            Assert.EndsWith("…", morphOutEnd.FittedText, StringComparison.Ordinal);
            Assert.True(view.TryGetCachedFileNameForTest(longAppearing, 12f, gridNameW, TextAlign.Center, AwFontWeight.Normal, 2, GalleryFileName.TruncationMode.End, out var morphAppearEnd));
            Assert.EndsWith("…", morphAppearEnd.FittedText, StringComparison.Ordinal);

            // Later morph frame (p = 0.55 -> t ~ 0.91 > 0.38): Pass 3B incoming Standard Grid label (2-line, Center)
            view.StepMorphForTesting(MotionHelpers.MorphDurationMs * 0.55);
            view.PaintCore(engine, dc, viewportWidth, 300f);
            Assert.True(view.TryGetCachedFileNameForTest(longFile, 12f, gridNameW, TextAlign.Center, AwFontWeight.Normal, 2, GalleryFileName.TruncationMode.End, out var morphInEnd));
            Assert.EndsWith("…", morphInEnd.FittedText, StringComparison.Ordinal);

            // Switch morph to Middle mode mid-flight -> incoming Grid label & appearing Grid label switch to Middle preserving extensions
            settings.Set(GalleryFileName.TruncationSettingKey, "Middle");
            view.PaintCore(engine, dc, viewportWidth, 300f);
            Assert.True(view.TryGetCachedFileNameForTest(longFile, 12f, gridNameW, TextAlign.Center, AwFontWeight.Normal, 2, GalleryFileName.TruncationMode.Middle, out var morphInMid));
            Assert.Contains("…", morphInMid.FittedText);
            Assert.EndsWith(".pptx", morphInMid.FittedText, StringComparison.Ordinal);
            Assert.NotEqual(morphInEnd.FittedText, morphInMid.FittedText);

            Assert.True(view.TryGetCachedFileNameForTest(longAppearing, 12f, gridNameW, TextAlign.Center, AwFontWeight.Normal, 2, GalleryFileName.TruncationMode.Middle, out var morphAppearMid));
            Assert.EndsWith(".docx", morphAppearMid.FittedText, StringComparison.Ordinal);
            Assert.NotEqual(morphAppearEnd.FittedText, morphAppearMid.FittedText);
        }
        finally
        {
            InvokePrivateVoid(view, "OnUnmount");
        }
    }

    [Fact]
    public void OrdinaryNonFileNameFields_StayOnTrailingEllipsisAndUnaffectedByModeSwitch()
    {
        const string longName = "quarterly_financial_summary_report_final_approved_2026.pdf";
        var settings = new FakeSettingsService();
        settings.Set(GalleryFileName.TruncationSettingKey, "Middle");

        var entry = MakeEntry(longName, size: 12_345_678);
        var view = new FastFileListView
        {
            Mode = ViewMode.List,
            Settings = settings,
            ColumnWidths = new Dictionary<string, double> { ["Name"] = 180d },
            Entries = [entry]
        };

        var engine = new TestTextEngine();
        var dc = new DrawingContext(256);

        // Paint a List row -> populates _fileNameLayoutCache for Name and _textLayoutCache for Modified/Size/Type
        view.PaintCore(engine, dc, 800f, 240f);
        var detailCacheCountBefore = view.TextLayoutCacheCountForTest;
        Assert.True(detailCacheCountBefore >= 2);

        // Explicitly inspect GetOrCreateCachedLayout on an ordinary non-filename field across both modes
        var ordinaryField = "Very Long Ordinary Kind Description Value.extra";
        var layoutMiddle = InvokePrivate<TextLayout>(view, "GetOrCreateCachedLayout", engine, ordinaryField, 12f, 90f, TextAlign.Left);

        settings.Set(GalleryFileName.TruncationSettingKey, "End");
        view.PaintCore(engine, dc, 800f, 240f);

        var layoutEnd = InvokePrivate<TextLayout>(view, "GetOrCreateCachedLayout", engine, ordinaryField, 12f, 90f, TextAlign.Left);

        // Ordinary field returns the exact same cached TextLayout instance regardless of truncation mode
        Assert.Same(layoutMiddle, layoutEnd);
        Assert.Equal(detailCacheCountBefore + 1, view.TextLayoutCacheCountForTest);

        // And ordinary DrawText does NOT insert into _fileNameLayoutCache
        Assert.False(view.TryGetCachedFileNameForTest(ordinaryField, 12f, 90f, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.Middle, out _));
        Assert.False(view.TryGetCachedFileNameForTest(ordinaryField, 12f, 90f, TextAlign.Left, AwFontWeight.Normal, 1, GalleryFileName.TruncationMode.End, out _));
    }
}
