using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using AwAUI;
using AwAUI.Graphics;
using AwAUI.Text;
using AwAUI.Text.Testing;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.Models;
using MacExplorer.Services;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class MillerTruncationLiveParityTests
{
    private const string TruncationSettingKey = "file_name_truncation_mode";
    private const string ColumnWidthSettingKey = "column_view_width";

    private sealed class TrackingSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        private Action<string>? _settingChanged;

        public int SubscriberCount { get; private set; }

        public event Action<string>? SettingChanged
        {
            add
            {
                _settingChanged += value;
                SubscriberCount++;
            }
            remove
            {
                var before = _settingChanged;
                _settingChanged -= value;
                if (!ReferenceEquals(before, _settingChanged) && SubscriberCount > 0)
                    SubscriberCount--;
            }
        }

        public string? Get(string key)
            => _values.TryGetValue(key, out var value) ? value : null;

        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var raw)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)raw;
            if (typeof(T) == typeof(double) && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return (T)(object)d;
            if (typeof(T) == typeof(int) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
                return (T)(object)i;
            if (typeof(T) == typeof(bool) && bool.TryParse(raw, out var b))
                return (T)(object)b;
            return defaultValue;
        }

        public void Set(string key, string value)
        {
            var changed = !_values.TryGetValue(key, out var prev) || !string.Equals(prev, value, StringComparison.Ordinal);
            _values[key] = value;
            if (changed) _settingChanged?.Invoke(key);
        }

        public void Set<T>(string key, T value)
            => Set(key, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);

        public void RaiseSettingChanged(string key)
            => _settingChanged?.Invoke(key);

        public Dictionary<string, string> GetAll() => new(_values, StringComparer.OrdinalIgnoreCase);
    }

    private static Node InvokeBuild(MillerColumnsView view)
    {
        var method = typeof(MillerColumnsView).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Build method not found on MillerColumnsView.");
        return (Node)method.Invoke(view, null)!;
    }

    private static void InvokeLifecycle(MillerColumnsView view, string methodName)
    {
        var method = typeof(MillerColumnsView).GetMethod(methodName, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"{methodName} method not found on MillerColumnsView.");
        method.Invoke(view, null);
    }

    private static bool InvokePropsEqual(MillerColumnsView view, MillerColumnsView next)
    {
        var method = typeof(MillerColumnsView).GetMethod("PropsEqual", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("PropsEqual method not found on MillerColumnsView.");
        return (bool)method.Invoke(view, [next])!;
    }

    private static void InvokeAdoptProps(MillerColumnsView view, MillerColumnsView next)
    {
        var method = typeof(MillerColumnsView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("AdoptProps method not found on MillerColumnsView.");
        method.Invoke(view, [next]);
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
        else if (node is AwBackdropGlassSurface glass)
        {
            FindAll(glass.Child, results);
        }
    }

    private static FileSystemEntry MakeEntry(string directory, string name, bool isDirectory = false)
    {
        var ext = isDirectory ? string.Empty : Path.GetExtension(name);
        return new FileSystemEntry
        {
            Name = name,
            FullPath = Path.Combine(directory, name),
            IsDirectory = isDirectory,
            Extension = ext,
            Size = isDirectory ? 0 : 4096,
            LastModified = new DateTime(2026, 6, 15, 10, 30, 0),
            IconKey = isDirectory ? "folder" : "file-generic"
        };
    }

    private static IReadOnlyList<MillerColumnState> CreateTwoColumnFixture(
        out FileSystemEntry col0File,
        out FileSystemEntry col1File)
    {
        const string rootDir = "/tmp/miller-truncation-root";
        const string childDir = "/tmp/miller-truncation-root/nested_folder";

        var subFolder = MakeEntry(rootDir, "nested_folder", isDirectory: true);
        col0File = MakeEntry(rootDir, "quarterly_product_roadmap_presentation_final_v2.pdf");
        col1File = MakeEntry(childDir, "annual_financial_summary_report_2026_final.docx");

        return
        [
            new MillerColumnState
            {
                Index = 0,
                DirectoryPath = rootDir,
                Entries = [subFolder, col0File],
                ExpandedChildPath = subFolder.FullPath
            },
            new MillerColumnState
            {
                Index = 1,
                DirectoryPath = childDir,
                Entries = [col1File]
            }
        ];
    }

    private static MillerColumnsView CreateView(
        IReadOnlyList<MillerColumnState> columns,
        FileSystemEntry selectedEntry,
        ISettingsService? settings)
    {
        var view = new MillerColumnsView
        {
            Columns = columns,
            ActiveColumnIndex = columns.Count - 1,
            SelectedEntry = selectedEntry,
            Settings = settings,
            ReducedMotionOverrideForTesting = true,
            CheckUiThreadAccessForTesting = () => true
        };
        view.SetViewportWidthForTesting(800f);
        return view;
    }

    private static string PaintColumnAndCaptureLastText(
        MillerColumnsView view,
        TextEngine engine,
        int colIndex,
        float width = 200f,
        float height = 260f,
        float trailingOverlap = 0f)
    {
        var dc = new DrawingContext(512);
        view.PaintColumnForTest(engine, dc, width, height, colIndex, trailingOverlap);
        return view.LastPaintedFittedTextForTest ?? string.Empty;
    }

    [Fact]
    public void MillerColumnsView_LiveTruncationSwitch_MiddleEndMiddle_RepaintsWithoutPropsOrPointer()
    {
        var settings = new TrackingSettingsService();
        settings.Set(TruncationSettingKey, "Middle");
        var columns = CreateTwoColumnFixture(out _, out var col1File);
        var view = CreateView(columns, col1File, settings);
        var engine = new TestTextEngine();

        var tree = InvokeBuild(view);
        var surfaces = new List<DrawingSurface>();
        FindAll(tree, surfaces);
        Assert.Contains(surfaces, s => Equals(s.Key, "miller-col:0"));
        Assert.Contains(surfaces, s => Equals(s.Key, "miller-col:1"));

        InvokeLifecycle(view, "OnMount");
        Assert.Equal(1, settings.SubscriberCount);
        Assert.True(view.LastMiddleTruncationModeForTest);

        var col0Middle = PaintColumnAndCaptureLastText(view, engine, 0, width: 200f, trailingOverlap: MillerColumnsView.StackOverlap);
        var col1Middle = PaintColumnAndCaptureLastText(view, engine, 1, width: 200f, trailingOverlap: 0f);

        Assert.Contains("…", col0Middle, StringComparison.Ordinal);
        Assert.EndsWith(".pdf", col0Middle, StringComparison.Ordinal);
        Assert.Contains("…", col1Middle, StringComparison.Ordinal);
        Assert.EndsWith(".docx", col1Middle, StringComparison.Ordinal);
        Assert.True(view.TextLayoutCacheCountForTest >= 2);

        // Props with the same Settings reference compare equal, proving live updates cannot rely on AdoptProps/Build.
        var identicalNext = CreateView(columns, col1File, settings);
        Assert.True(InvokePropsEqual(view, identicalNext));

        // Switch Middle -> End with zero props updates and zero pointer events.
        var repaintBeforeEnd = view.FastRepaintRequestCountForTest;
        var versionBeforeEnd = view.PaintVersionForTest;

        settings.Set(TruncationSettingKey, "End");

        Assert.False(view.LastMiddleTruncationModeForTest);
        Assert.Equal(0, view.TextLayoutCacheCountForTest);
        Assert.Equal(repaintBeforeEnd + 1, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionBeforeEnd + 1, view.PaintVersionForTest);

        var col0End = PaintColumnAndCaptureLastText(view, engine, 0, width: 200f, trailingOverlap: MillerColumnsView.StackOverlap);
        var col1End = PaintColumnAndCaptureLastText(view, engine, 1, width: 200f, trailingOverlap: 0f);

        Assert.NotEqual(col0Middle, col0End);
        Assert.NotEqual(col1Middle, col1End);
        Assert.EndsWith("…", col0End, StringComparison.Ordinal);
        Assert.DoesNotContain(".pdf", col0End, StringComparison.Ordinal);
        Assert.EndsWith("…", col1End, StringComparison.Ordinal);
        Assert.DoesNotContain(".docx", col1End, StringComparison.Ordinal);
        Assert.True(view.TextLayoutCacheCountForTest >= 2);

        // Switch End -> Middle with zero props updates and zero pointer events.
        var repaintBeforeMiddle = view.FastRepaintRequestCountForTest;
        var versionBeforeMiddle = view.PaintVersionForTest;

        settings.Set(TruncationSettingKey, "Middle");

        Assert.True(view.LastMiddleTruncationModeForTest);
        Assert.Equal(0, view.TextLayoutCacheCountForTest);
        Assert.Equal(repaintBeforeMiddle + 1, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionBeforeMiddle + 1, view.PaintVersionForTest);

        var col0Restored = PaintColumnAndCaptureLastText(view, engine, 0, width: 200f, trailingOverlap: MillerColumnsView.StackOverlap);
        var col1Restored = PaintColumnAndCaptureLastText(view, engine, 1, width: 200f, trailingOverlap: 0f);

        Assert.Equal(col0Middle, col0Restored);
        Assert.Equal(col1Middle, col1Restored);

        InvokeLifecycle(view, "OnUnmount");
        Assert.Equal(0, settings.SubscriberCount);
    }

    [Fact]
    public void MillerColumnsView_RebindAndUnmount_DetachOldSettingsAndPreventDuplicateSubscriptions()
    {
        var settingsA = new TrackingSettingsService();
        var settingsB = new TrackingSettingsService();
        settingsA.Set(TruncationSettingKey, "Middle");
        settingsB.Set(TruncationSettingKey, "Middle");

        var columns = CreateTwoColumnFixture(out _, out var col1File);
        var view = CreateView(columns, col1File, settingsA);
        var engine = new TestTextEngine();

        InvokeBuild(view);
        InvokeLifecycle(view, "OnMount");
        Assert.Equal(1, settingsA.SubscriberCount);
        Assert.Equal(0, settingsB.SubscriberCount);

        // Adopting props with the same settings or mounting again must never duplicate subscriptions.
        InvokeAdoptProps(view, CreateView(columns, col1File, settingsA));
        Assert.Equal(1, settingsA.SubscriberCount);

        InvokeLifecycle(view, "OnMount");
        Assert.Equal(1, settingsA.SubscriberCount);

        // Rebind to settingsB: old settingsA must detach immediately, settingsB attaches once.
        InvokeAdoptProps(view, CreateView(columns, col1File, settingsB));
        Assert.Equal(0, settingsA.SubscriberCount);
        Assert.Equal(1, settingsB.SubscriberCount);

        PaintColumnAndCaptureLastText(view, engine, 1, width: 200f);
        var repaintAfterRebind = view.FastRepaintRequestCountForTest;
        var versionAfterRebind = view.PaintVersionForTest;
        var cacheAfterRebind = view.TextLayoutCacheCountForTest;
        Assert.True(cacheAfterRebind > 0);

        // Mutating detached settingsA must have zero effect.
        settingsA.Set(TruncationSettingKey, "End");
        Assert.Equal(repaintAfterRebind, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionAfterRebind, view.PaintVersionForTest);
        Assert.Equal(cacheAfterRebind, view.TextLayoutCacheCountForTest);
        Assert.True(view.LastMiddleTruncationModeForTest);

        // Mutating active settingsB triggers exactly one cache clear + repaint.
        settingsB.Set(TruncationSettingKey, "End");
        Assert.Equal(repaintAfterRebind + 1, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionAfterRebind + 1, view.PaintVersionForTest);
        Assert.Equal(0, view.TextLayoutCacheCountForTest);
        Assert.False(view.LastMiddleTruncationModeForTest);

        // Unmount cleanly detaches settingsB; subsequent changes must not repaint.
        InvokeLifecycle(view, "OnUnmount");
        Assert.Equal(0, settingsA.SubscriberCount);
        Assert.Equal(0, settingsB.SubscriberCount);

        var repaintAfterUnmount = view.FastRepaintRequestCountForTest;
        var versionAfterUnmount = view.PaintVersionForTest;

        settingsB.Set(TruncationSettingKey, "Middle");
        Assert.Equal(repaintAfterUnmount, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionAfterUnmount, view.PaintVersionForTest);

        // Re-mounting subscribes once and picks up the latest settings value.
        InvokeLifecycle(view, "OnMount");
        Assert.Equal(1, settingsB.SubscriberCount);
        Assert.True(view.LastMiddleTruncationModeForTest);
        Assert.Equal(repaintAfterUnmount + 1, view.FastRepaintRequestCountForTest);

        InvokeLifecycle(view, "OnUnmount");
        Assert.Equal(0, settingsB.SubscriberCount);
    }

    [Fact]
    public void MillerColumnsView_OffUiThreadSettingChanged_MarshalsToUiThreadAndDropsLateCallbacks()
    {
        var settingsA = new TrackingSettingsService();
        var settingsB = new TrackingSettingsService();
        settingsA.Set(TruncationSettingKey, "Middle");
        settingsB.Set(TruncationSettingKey, "Middle");

        var columns = CreateTwoColumnFixture(out _, out var col1File);
        var view = CreateView(columns, col1File, settingsA);
        var engine = new TestTextEngine();
        var postedToUi = new Queue<Action>();

        view.CheckUiThreadAccessForTesting = () => false;
        view.PostToUiThreadForTesting = action => postedToUi.Enqueue(action);

        InvokeBuild(view);
        InvokeLifecycle(view, "OnMount");

        var middleText = PaintColumnAndCaptureLastText(view, engine, 1, width: 200f);
        Assert.EndsWith(".docx", middleText, StringComparison.Ordinal);
        var cacheBefore = view.TextLayoutCacheCountForTest;
        var repaintBefore = view.FastRepaintRequestCountForTest;
        var versionBefore = view.PaintVersionForTest;
        Assert.True(cacheBefore > 0);

        // 1. Background-thread notification must NOT mutate cache/mode/repaint before UI thread executes.
        settingsA.Set(TruncationSettingKey, "End");
        Assert.Single(postedToUi);
        Assert.True(view.LastMiddleTruncationModeForTest);
        Assert.Equal(cacheBefore, view.TextLayoutCacheCountForTest);
        Assert.Equal(repaintBefore, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionBefore, view.PaintVersionForTest);

        // Running posted callback on UI thread completes mode update, cache clear, and repaint.
        postedToUi.Dequeue().Invoke();
        Assert.False(view.LastMiddleTruncationModeForTest);
        Assert.Equal(0, view.TextLayoutCacheCountForTest);
        Assert.Equal(repaintBefore + 1, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionBefore + 1, view.PaintVersionForTest);

        var endText = PaintColumnAndCaptureLastText(view, engine, 1, width: 200f);
        Assert.EndsWith("…", endText, StringComparison.Ordinal);
        Assert.DoesNotContain(".docx", endText, StringComparison.Ordinal);

        // 2. Late callback queued before rebind to settingsB must be dropped on UI thread.
        settingsA.Set(TruncationSettingKey, "Middle");
        Assert.Single(postedToUi);

        // Rebind to settingsB (still "End" to distinguish from settingsA's "Middle") before draining queue.
        settingsB.Set(TruncationSettingKey, "End");
        InvokeAdoptProps(view, CreateView(columns, col1File, settingsB));
        var repaintAfterRebind = view.FastRepaintRequestCountForTest;
        var versionAfterRebind = view.PaintVersionForTest;
        Assert.False(view.LastMiddleTruncationModeForTest);

        postedToUi.Dequeue().Invoke();
        Assert.Equal(repaintAfterRebind, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionAfterRebind, view.PaintVersionForTest);
        Assert.False(view.LastMiddleTruncationModeForTest);

        // 3. Late callback queued before unmount must be dropped on UI thread.
        settingsB.Set(TruncationSettingKey, "Middle");
        Assert.Single(postedToUi);

        InvokeLifecycle(view, "OnUnmount");
        var repaintAfterUnmount = view.FastRepaintRequestCountForTest;
        var versionAfterUnmount = view.PaintVersionForTest;

        postedToUi.Dequeue().Invoke();
        Assert.Equal(repaintAfterUnmount, view.FastRepaintRequestCountForTest);
        Assert.Equal(versionAfterUnmount, view.PaintVersionForTest);
        Assert.False(view.LastMiddleTruncationModeForTest);
        Assert.Equal(0, settingsA.SubscriberCount);
        Assert.Equal(0, settingsB.SubscriberCount);
    }

    [Fact]
    public void MillerColumnsView_UnrelatedSettingsAndSameMode_DoNotRepaintOrAlterColumnWidths()
    {
        var settings = new TrackingSettingsService();
        settings.Set(ColumnWidthSettingKey, 280);
        settings.Set(TruncationSettingKey, "Middle");

        var columns = CreateTwoColumnFixture(out _, out var col1File);
        var view = CreateView(columns, col1File, settings);
        var engine = new TestTextEngine();

        InvokeBuild(view);
        InvokeLifecycle(view, "OnMount");

        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[0].DirectoryPath));
        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[1].DirectoryPath));

        PaintColumnAndCaptureLastText(view, engine, 0, width: 200f, trailingOverlap: MillerColumnsView.StackOverlap);
        PaintColumnAndCaptureLastText(view, engine, 1, width: 200f, trailingOverlap: 0f);

        var cacheCount = view.TextLayoutCacheCountForTest;
        var repaintCount = view.FastRepaintRequestCountForTest;
        var paintVersion = view.PaintVersionForTest;
        Assert.True(cacheCount >= 2);

        // Unrelated settings (including column_view_width) must be ignored by the truncation listener.
        settings.Set(ColumnWidthSettingKey, 360);
        settings.Set("theme", "Dark");
        settings.Set("sort_field", "Size");

        Assert.Equal(repaintCount, view.FastRepaintRequestCountForTest);
        Assert.Equal(paintVersion, view.PaintVersionForTest);
        Assert.Equal(cacheCount, view.TextLayoutCacheCountForTest);
        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[0].DirectoryPath));
        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[1].DirectoryPath));

        // Same effective truncation mode notification must be a no-op.
        settings.RaiseSettingChanged(TruncationSettingKey);
        settings.Set(TruncationSettingKey, "middle");
        Assert.Equal(repaintCount, view.FastRepaintRequestCountForTest);
        Assert.Equal(paintVersion, view.PaintVersionForTest);
        Assert.Equal(cacheCount, view.TextLayoutCacheCountForTest);

        // Toggling truncation mode must preserve loaded column widths.
        settings.Set(TruncationSettingKey, "End");
        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[0].DirectoryPath));
        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[1].DirectoryPath));

        settings.Set(TruncationSettingKey, "Middle");
        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[0].DirectoryPath));
        Assert.Equal(280f, view.GetWidthForColumnForTest(columns[1].DirectoryPath));

        InvokeLifecycle(view, "OnUnmount");
        Assert.Equal(0, settings.SubscriberCount);
    }

    [Fact]
    public void MillerColumnsView_MountWithPreExistingEndSetting_SyncsModeBeforePaint()
    {
        var settings = new TrackingSettingsService();
        settings.Set(TruncationSettingKey, "End");

        var columns = CreateTwoColumnFixture(out _, out var col1File);
        var view = CreateView(columns, col1File, settings);
        var engine = new TestTextEngine();

        InvokeLifecycle(view, "OnMount");
        InvokeBuild(view);

        Assert.False(view.LastMiddleTruncationModeForTest);
        var endText = PaintColumnAndCaptureLastText(view, engine, 1, width: 200f);
        Assert.EndsWith("…", endText, StringComparison.Ordinal);
        Assert.DoesNotContain(".docx", endText, StringComparison.Ordinal);

        settings.Set(TruncationSettingKey, "Middle");
        Assert.True(view.LastMiddleTruncationModeForTest);
        var middleText = PaintColumnAndCaptureLastText(view, engine, 1, width: 200f);
        Assert.Contains("…", middleText, StringComparison.Ordinal);
        Assert.EndsWith(".docx", middleText, StringComparison.Ordinal);

        InvokeLifecycle(view, "OnUnmount");
        Assert.Equal(0, settings.SubscriberCount);
    }
}
