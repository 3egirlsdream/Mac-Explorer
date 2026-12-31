using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Plugins;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class WindowsTitleBarParityTests : IDisposable
{
    private static readonly MethodInfo ComponentBuildMethod =
        typeof(Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("Component.Build() not found.");

    private static readonly Lazy<Func<PointerEvent, bool>> PropagationStoppedReader = new(CreatePropagationStoppedReader);

    private readonly string _tempDir;
    private readonly List<MainShellView> _shells = [];
    private readonly List<ServiceProvider> _providers = [];

    public WindowsTitleBarParityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"macexplorer-win-titlebar-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
    }

    public void Dispose()
    {
        foreach (var shell in _shells)
        {
            try { shell.DisposeSessionForTests(); } catch { }
        }
        _shells.Clear();

        foreach (var sp in _providers)
        {
            try { sp.Dispose(); } catch { }
        }
        _providers.Clear();

        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch { }
    }

    [Fact]
    public void WindowsTitleBar_PlacesLeftLayoutClusterBeforeTabs_WithExactDimensionsDividerAndRightOrder()
    {
        var (shell, _, _) = CreateShell(copilotEnabled: true, availableUpdateVersion: "2.1.0");
        var bar = Assert.IsType<Div>(shell.BuildTitleBarForTests(isWindows: true, dark: false, hasWallpaper: false));

        Assert.Contains("titlebar", GetClasses(bar));
        Assert.Contains("padding-left:8px;", GetStyle(bar));
        Assert.Contains("gap:0;", GetStyle(bar));

        var leftActionsIndex = FindDirectChildIndex(bar, n => n is ElementNode el && TryGetAttribute(el, "name") == "WindowLayoutActions");
        var tabStripIndex = FindDirectChildIndex(bar, n => n is ChromiumTabStripSurface);
        var rightActionsIndex = FindDirectChildIndex(bar, n => n is ElementNode el && TryGetAttribute(el, "name") != "WindowLayoutActions" && GetClasses(el).Contains("title-actions"));
        var captionButtonsIndex = FindDirectChildIndex(bar, n => n is WindowsCaptionButtonsView);

        Assert.True(leftActionsIndex >= 0);
        Assert.True(tabStripIndex > leftActionsIndex, "Windows left layout cluster must appear before ChromiumTabStripSurface.");
        Assert.True(rightActionsIndex > tabStripIndex, "Windows right actions (Update/Copilot) must appear after ChromiumTabStripSurface.");
        Assert.True(captionButtonsIndex > rightActionsIndex, "WindowsCaptionButtons must remain rightmost.");

        // No macOS traffic lights on Windows.
        Assert.Empty(FindElements(bar, el => TryGetAttribute(el, "title") is "关闭" or "最小化" or "进入全屏"));

        var leftActions = Assert.IsType<Div>(bar.Children[leftActionsIndex]);
        Assert.Contains("gap:0;", GetStyle(leftActions));
        Assert.Contains("flex-shrink:0;", GetStyle(leftActions));
        Assert.Contains("z-index:2;", GetStyle(leftActions));
        Assert.Equal(3, leftActions.Children.Count);

        var presetsBtn = Assert.IsType<Div>(leftActions.Children[0]);
        var paneLayoutBtn = Assert.IsType<Div>(leftActions.Children[1]);
        var divider = Assert.IsType<Div>(leftActions.Children[2]);

        Assert.Equal("工作组预设", TryGetAttribute(presetsBtn, "title"));
        Assert.Equal("分屏布局", TryGetAttribute(paneLayoutBtn, "title"));
        Assert.Same(shell.PresetsButtonRefForTests, presetsBtn.Ref);
        Assert.Same(shell.PaneLayoutButtonRefForTests, paneLayoutBtn.Ref);

        foreach (var btn in new[] { presetsBtn, paneLayoutBtn })
        {
            Assert.Contains("win-caption-action", GetClasses(btn));
            var style = GetStyle(btn);
            Assert.Contains("width:32px;", style);
            Assert.Contains("height:32px;", style);
            Assert.Contains("margin:0 2px;", style);
            Assert.Contains("border-radius:5px;", style);

            var icon = Assert.Single(btn.Children.OfType<Image>());
            Assert.Equal(14f, Convert.ToSingle(icon.Width, CultureInfo.InvariantCulture));
            Assert.Equal(14f, Convert.ToSingle(icon.Height, CultureInfo.InvariantCulture));
            Assert.Contains("width:14px;height:14px;", GetStyle(icon));
        }

        Assert.Equal("WindowLayoutDivider", TryGetAttribute(divider, "name"));
        var dividerStyle = GetStyle(divider);
        Assert.Contains("width:1px;", dividerStyle);
        Assert.Contains("height:16px;", dividerStyle);
        Assert.Contains("margin:0 10px 0 6px;", dividerStyle);
        Assert.Contains("pointer-events:none;", dividerStyle);

        // Right cluster retains Update and Copilot in order, without duplicating GroupPresets/PaneLayout.
        var rightActions = Assert.IsType<Div>(bar.Children[rightActionsIndex]);
        Assert.Equal(2, rightActions.Children.Count);
        Assert.Contains("title-update-button", GetClasses(Assert.IsType<Div>(rightActions.Children[0])));
        Assert.Equal("Copilot", TryGetAttribute(Assert.IsType<Div>(rightActions.Children[1]), "title"));

        // Refs must be created and attached exactly once across the entire title bar.
        Assert.Single(FindElements(bar, el => ReferenceEquals(el.Ref, shell.PresetsButtonRefForTests)));
        Assert.Single(FindElements(bar, el => ReferenceEquals(el.Ref, shell.PaneLayoutButtonRefForTests)));

        // When Update and Copilot are absent on Windows, no empty right actions container is emitted.
        var (minimalShell, _, _) = CreateShell(copilotEnabled: false, availableUpdateVersion: null);
        var minimalBar = Assert.IsType<Div>(minimalShell.BuildTitleBarForTests(isWindows: true, dark: false, hasWallpaper: false));
        Assert.Equal(-1, FindDirectChildIndex(minimalBar, n => n is ElementNode el && TryGetAttribute(el, "name") != "WindowLayoutActions" && GetClasses(el).Contains("title-actions")));
        Assert.True(FindDirectChildIndex(minimalBar, n => n is WindowsCaptionButtonsView) > FindDirectChildIndex(minimalBar, n => n is ChromiumTabStripSurface));
    }

    [Fact]
    public void MacTitleBar_PreservesTrafficLightsRightActionOrderDimensionsAndSingleRefs()
    {
        var (shell, _, _) = CreateShell(copilotEnabled: true, availableUpdateVersion: "2.1.0");
        var bar = Assert.IsType<Div>(shell.BuildTitleBarForTests(isWindows: false, dark: false, hasWallpaper: false));

        Assert.Contains("padding-left:0;", GetStyle(bar));
        Assert.Contains("padding-right:12px;", GetStyle(bar));
        Assert.DoesNotContain("gap:0;", GetStyle(bar));

        var trafficIndex = FindDirectChildIndex(bar, n => n is ElementNode el && FindElements(el, c => TryGetAttribute(c, "title") == "关闭").Count == 1);
        var tabStripIndex = FindDirectChildIndex(bar, n => n is ChromiumTabStripSurface);
        var rightActionsIndex = FindDirectChildIndex(bar, n => n is ElementNode el && GetClasses(el).Contains("title-actions"));

        Assert.True(trafficIndex >= 0);
        Assert.True(tabStripIndex > trafficIndex, "macOS traffic lights must stay before ChromiumTabStripSurface.");
        Assert.True(rightActionsIndex > tabStripIndex, "macOS action buttons must stay after ChromiumTabStripSurface.");

        // No Windows-only left cluster, divider, or caption buttons on macOS.
        Assert.Empty(FindElements(bar, el => TryGetAttribute(el, "name") is "WindowLayoutActions" or "WindowLayoutDivider"));
        Assert.Equal(-1, FindDirectChildIndex(bar, n => n is WindowsCaptionButtonsView));

        var rightActions = Assert.IsType<Div>(bar.Children[rightActionsIndex]);
        Assert.Contains("padding-bottom:2px;", GetStyle(rightActions));
        Assert.Equal(4, rightActions.Children.Count);

        var updateBtn = Assert.IsType<Div>(rightActions.Children[0]);
        var presetsBtn = Assert.IsType<Div>(rightActions.Children[1]);
        var paneLayoutBtn = Assert.IsType<Div>(rightActions.Children[2]);
        var copilotBtn = Assert.IsType<Div>(rightActions.Children[3]);

        Assert.Contains("title-update-button", GetClasses(updateBtn));
        Assert.Equal("工作组预设", TryGetAttribute(presetsBtn, "title"));
        Assert.Equal("分屏布局", TryGetAttribute(paneLayoutBtn, "title"));
        Assert.Equal("Copilot", TryGetAttribute(copilotBtn, "title"));

        Assert.Same(shell.PresetsButtonRefForTests, presetsBtn.Ref);
        Assert.Same(shell.PaneLayoutButtonRefForTests, paneLayoutBtn.Ref);
        Assert.Single(FindElements(bar, el => ReferenceEquals(el.Ref, shell.PresetsButtonRefForTests)));
        Assert.Single(FindElements(bar, el => ReferenceEquals(el.Ref, shell.PaneLayoutButtonRefForTests)));

        foreach (var btn in new[] { presetsBtn, paneLayoutBtn })
        {
            Assert.DoesNotContain("win-caption-action", GetClasses(btn));
            Assert.DoesNotContain("width:32px;", GetStyle(btn));
            var icon = Assert.Single(btn.Children.OfType<Image>());
            Assert.Equal(15f, Convert.ToSingle(icon.Width, CultureInfo.InvariantCulture));
            Assert.Equal(15f, Convert.ToSingle(icon.Height, CultureInfo.InvariantCulture));
            Assert.Contains("width:15px;height:15px;", GetStyle(icon));
        }
    }

    [Fact]
    public void TitleActionPopups_WidthConstantsAndLeftToRightClamp_MatchPlatformRules()
    {
        // Shared source-of-truth width constants match rendered popup host widths.
        Assert.Equal(308f, GroupPresetsPopupView.PopupWidth);
        Assert.Equal(340f, PaneLayoutPopupView.PopupWidth);

        var presetsBuilt = BuildNode(new GroupPresetsPopupView { Top = 44f, Right = 922f });
        var presetsStyles = string.Join(" ; ", FindElements(presetsBuilt, _ => true).Select(GetStyle));
        Assert.Contains("right:922px;width:308px;", presetsStyles);

        var paneBuilt = BuildNode(new PaneLayoutPopupView { Top = 44f, Right = 854f });
        var paneStyles = string.Join(" ; ", FindElements(paneBuilt, _ => true).Select(GetStyle));
        Assert.Contains("right:854px;width:340px;", paneStyles);

        // Horizontal Windows: align popup left edge to button anchor X, then convert to right offset.
        const float viewport1240 = 1240f;
        var winGroupRight = MainShellView.ComputeTitleActionPopupRight(
            isWindows: true, useVerticalTabs: false, anchorX: 10f, anchorWidth: 32f,
            viewportWidth: viewport1240, popupWidth: GroupPresetsPopupView.PopupWidth);
        Assert.Equal(922f, winGroupRight);
        Assert.Equal(10f, viewport1240 - winGroupRight - GroupPresetsPopupView.PopupWidth);

        var winPaneRight = MainShellView.ComputeTitleActionPopupRight(
            isWindows: true, useVerticalTabs: false, anchorX: 46f, anchorWidth: 32f,
            viewportWidth: viewport1240, popupWidth: PaneLayoutPopupView.PopupWidth);
        Assert.Equal(854f, winPaneRight);
        Assert.Equal(46f, viewport1240 - winPaneRight - PaneLayoutPopupView.PopupWidth);

        // Left-edge clamp when anchorX < 8.
        var clampedLeftEdge = MainShellView.ComputeTitleActionPopupRight(
            isWindows: true, useVerticalTabs: false, anchorX: 2f, anchorWidth: 32f,
            viewportWidth: viewport1240, popupWidth: GroupPresetsPopupView.PopupWidth);
        Assert.Equal(924f, clampedLeftEdge);
        Assert.Equal(8f, viewport1240 - clampedLeftEdge - GroupPresetsPopupView.PopupWidth);

        // Right-edge clamp when anchorX would push popup past viewport right margin.
        var clampedRightEdge = MainShellView.ComputeTitleActionPopupRight(
            isWindows: true, useVerticalTabs: false, anchorX: 100f, anchorWidth: 32f,
            viewportWidth: 400f, popupWidth: PaneLayoutPopupView.PopupWidth);
        Assert.Equal(8f, clampedRightEdge);
        Assert.Equal(52f, 400f - clampedRightEdge - PaneLayoutPopupView.PopupWidth);

        // Narrow viewport smaller than popupWidth + 16 still clamps cleanly to >= 8.
        var narrowViewportRight = MainShellView.ComputeTitleActionPopupRight(
            isWindows: true, useVerticalTabs: false, anchorX: 10f, anchorWidth: 32f,
            viewportWidth: 300f, popupWidth: PaneLayoutPopupView.PopupWidth);
        Assert.Equal(8f, narrowViewportRight);

        // macOS horizontal keeps right-aligned anchor formula.
        var macRight = MainShellView.ComputeTitleActionPopupRight(
            isWindows: false, useVerticalTabs: false, anchorX: 1150f, anchorWidth: 28f,
            viewportWidth: viewport1240, popupWidth: GroupPresetsPopupView.PopupWidth);
        Assert.Equal(62f, macRight);

        var macNearEdge = MainShellView.ComputeTitleActionPopupRight(
            isWindows: false, useVerticalTabs: false, anchorX: 1220f, anchorWidth: 28f,
            viewportWidth: viewport1240, popupWidth: GroupPresetsPopupView.PopupWidth);
        Assert.Equal(8f, macNearEdge);

        // Windows vertical tabs keeps original right calculation.
        var winVerticalRight = MainShellView.ComputeTitleActionPopupRight(
            isWindows: true, useVerticalTabs: true, anchorX: 180f, anchorWidth: 28f,
            viewportWidth: viewport1240, popupWidth: PaneLayoutPopupView.PopupWidth);
        Assert.Equal(1032f, winVerticalRight);
    }

    [Fact]
    public void WindowsTitleBar_Interactions_ButtonsTabsAndBlankAreaDoNotInterfere()
    {
        var (shell, mainVm, _) = CreateShell(copilotEnabled: false, availableUpdateVersion: null, tabCount: 2);
        Assert.Equal(2, mainVm.Tabs.Count);
        var tab0 = mainVm.Tabs[0];
        var tab1 = mainVm.Tabs[1];
        tab0.Title = "FirstTab";
        tab1.Title = "SecondTab";
        Assert.Same(tab0, mainVm.SelectedTab);

        var dragCount = 0;
        var maximizeCount = 0;
        shell.TitleBarBlankActionOverrideForTests = isDouble =>
        {
            if (isDouble) maximizeCount++;
            else dragCount++;
        };

        var bar = Assert.IsType<Div>(shell.BuildTitleBarForTests(isWindows: true, dark: false, hasWallpaper: false));
        var leftActions = Assert.Single(FindElements(bar, el => TryGetAttribute(el, "name") == "WindowLayoutActions"));
        var presetsBtn = Assert.IsType<Div>(leftActions.Children[0]);
        var paneLayoutBtn = Assert.IsType<Div>(leftActions.Children[1]);
        var tabStrip = Assert.Single(bar.Children.OfType<ChromiumTabStripSurface>());
        var stripRoot = Assert.IsType<Div>(BuildNode(tabStrip));

        // 1. Clicking GroupPresets button stops pointerdown propagation (no window drag) and opens presets popup.
        Assert.True(DispatchPointerDownBubbling([presetsBtn, leftActions, bar], MakePointerDown(global::AwAUI.Platform.PointerButtons.Left)));
        presetsBtn.OnClick?.Invoke(new PointerEvent("click", false));
        Assert.Equal(0, dragCount);
        Assert.Equal(0, maximizeCount);
        Assert.True(shell.IsGroupPresetsPopupOpenForTests);
        Assert.False(shell.IsPaneLayoutPopupOpenForTests);
        Assert.Same(tab0, mainVm.SelectedTab);

        // 2. Clicking PaneLayout button stops pointerdown propagation, switches popover, and toggles closed on second click.
        Assert.True(DispatchPointerDownBubbling([paneLayoutBtn, leftActions, bar], MakePointerDown(global::AwAUI.Platform.PointerButtons.Left)));
        paneLayoutBtn.OnClick?.Invoke(new PointerEvent("click", false));
        Assert.Equal(0, dragCount);
        Assert.Equal(0, maximizeCount);
        Assert.False(shell.IsGroupPresetsPopupOpenForTests);
        Assert.True(shell.IsPaneLayoutPopupOpenForTests);
        Assert.Same(tab0, mainVm.SelectedTab);

        paneLayoutBtn.OnClick?.Invoke(new PointerEvent("click", false));
        Assert.False(shell.IsPaneLayoutPopupOpenForTests);

        // 3. PointerDown on left cluster (around buttons / divider) stops propagation and never drags the window.
        Assert.True(DispatchPointerDownBubbling([leftActions, bar], MakePointerDown(global::AwAUI.Platform.PointerButtons.Left)));
        Assert.Equal(0, dragCount);
        Assert.Equal(0, maximizeCount);

        // 4. Blank area inside tab strip bubbles to bar: single click drags, double click maximizes, no popup or tab switch.
        Assert.False(DispatchPointerDownBubbling([stripRoot, bar], MakePointerDown(global::AwAUI.Platform.PointerButtons.Left, clickCount: 1)));
        Assert.Equal(1, dragCount);
        Assert.Equal(0, maximizeCount);
        Assert.False(shell.IsGroupPresetsPopupOpenForTests);
        Assert.False(shell.IsPaneLayoutPopupOpenForTests);
        Assert.Same(tab0, mainVm.SelectedTab);

        Assert.False(DispatchPointerDownBubbling([stripRoot, bar], MakePointerDown(global::AwAUI.Platform.PointerButtons.Left, clickCount: 2)));
        Assert.Equal(1, dragCount);
        Assert.Equal(1, maximizeCount);

        // 5. Clicking Tab 2 stops pointerdown propagation (no drag), switches active tab, and does not open popups.
        Assert.Equal(2, tabStrip.Tabs.Count);
        var scroller = stripRoot.Children.OfType<Div>().First();
        var track = Assert.IsType<Div>(Assert.Single(scroller.Children));
        Assert.Equal(2, track.Children.Count);
        var secondTabEl = Assert.IsType<Div>(track.Children[1]);
        Assert.True(DispatchPointerDownBubbling([secondTabEl, stripRoot, bar], MakePointerDown(global::AwAUI.Platform.PointerButtons.Left)));
        secondTabEl.OnClick!.Invoke(new PointerEvent("click", false));
        Assert.Equal(1, dragCount);
        Assert.Equal(1, maximizeCount);
        Assert.Same(tab1, mainVm.SelectedTab);
        Assert.False(shell.IsGroupPresetsPopupOpenForTests);
        Assert.False(shell.IsPaneLayoutPopupOpenForTests);
    }

    // ── Test environment & DOM helpers ──

    private (MainShellView Shell, MainWindowViewModel MainVm, FakeSettingsService Settings) CreateShell(
        bool copilotEnabled,
        string? availableUpdateVersion,
        int tabCount = 1)
    {
        var settings = new FakeSettingsService();
        if (copilotEnabled)
            settings.Set(Copilot.CopilotSettings.EnabledKey, true);

        var fs = new LocalTestFileService(_tempDir);
        var sc = new ServiceCollection();
        sc.AddSingleton<ISettingsService>(settings);
        sc.AddSingleton<IFileService>(fs);
        sc.AddSingleton<PluginManager>();
        var sp = sc.BuildServiceProvider();
        _providers.Add(sp);

        var pm = sp.GetRequiredService<PluginManager>();
        FileListViewModel CreateFileList() => new(
            new NavigationViewModel(fs),
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            settings, null, null, null, null, null, null, null, null, null, null, null, null, pm);

        var mainVm = new MainWindowViewModel(CreateFileList());
        for (var i = 1; i < tabCount; i++)
            mainVm.AddTab(CreateFileList(), select: false);

        var shell = new MainShellView(
            mainVm,
            sp,
            captureDir: null,
            verifyInteractions: false,
            realTestIpcDir: null,
            initialPath: _tempDir,
            initialReveal: false,
            allowSessionRestore: false,
            explicitSession: null);
        _shells.Add(shell);

        if (availableUpdateVersion != null)
        {
            var updateField = typeof(MainShellView).GetField("_availableUpdateVersion", BindingFlags.Instance | BindingFlags.NonPublic)
                ?? throw new InvalidOperationException("_availableUpdateVersion field not found.");
            updateField.SetValue(shell, availableUpdateVersion);
        }

        return (shell, mainVm, settings);
    }

    private static Node BuildNode(Component component)
        => (Node)(ComponentBuildMethod.Invoke(component, null)
            ?? throw new InvalidOperationException($"{component.GetType().Name}.Build() returned null."));

    private static int FindDirectChildIndex(ElementNode parent, Func<Node, bool> predicate)
    {
        for (var i = 0; i < parent.Children.Count; i++)
        {
            if (predicate(parent.Children[i]))
                return i;
        }
        return -1;
    }

    private static List<ElementNode> FindElements(Node? root, Func<ElementNode, bool> predicate)
    {
        var results = new List<ElementNode>();
        Walk(root, predicate, results);
        return results;
    }

    private static void Walk(Node? node, Func<ElementNode, bool> predicate, List<ElementNode> results)
    {
        if (node is not ElementNode el)
            return;
        if (predicate(el))
            results.Add(el);
        foreach (var child in el.Children)
            Walk(child, predicate, results);
    }

    private static string GetStyle(ElementNode el) => el.Style.Text ?? "";

    private static string[] GetClasses(ElementNode el)
        => string.IsNullOrWhiteSpace(el.Class.Text)
            ? []
            : el.Class.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    private static string? TryGetAttribute(ElementNode el, string name)
    {
        try
        {
            return el.Attributes[name]?.ToString();
        }
        catch (KeyNotFoundException)
        {
            return null;
        }
    }

    private static PointerEvent MakePointerDown(global::AwAUI.Platform.PointerButtons button, int clickCount = 1)
    {
        var e = new PointerEvent("pointerdown");
        var t = typeof(PointerEvent);
        void Set(string name, object val)
        {
            var p = t.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (p?.CanWrite == true) { p.SetValue(e, val); return; }
            var f = t.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            f?.SetValue(e, val);
        }
        Set("Button", button);
        Set("Position", new global::AwAUI.Point(12f, 12f));
        Set("ClickCount", clickCount);
        return e;
    }

    private static bool DispatchPointerDownBubbling(IReadOnlyList<ElementNode> pathFromTargetToRoot, PointerEvent evt)
    {
        var isStopped = PropagationStoppedReader.Value;
        Assert.False(isStopped(evt));
        foreach (var node in pathFromTargetToRoot)
        {
            node.OnPointerDown?.Invoke(evt);
            if (isStopped(evt))
                return true;
        }
        return false;
    }

    private static Func<PointerEvent, bool> CreatePropagationStoppedReader()
    {
        var probe = new PointerEvent("pointerdown");
        var boolFields = new List<FieldInfo>();
        var boolProps = new List<PropertyInfo>();

        for (var type = typeof(PointerEvent); type != null && type != typeof(object); type = type.BaseType)
        {
            foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (f.FieldType == typeof(bool) && f.GetValue(probe) is false)
                    boolFields.Add(f);
            }
            foreach (var p in type.GetProperties(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (p.PropertyType != typeof(bool) || !p.CanRead || p.GetIndexParameters().Length != 0)
                    continue;
                try
                {
                    if (p.GetValue(probe) is false)
                        boolProps.Add(p);
                }
                catch { }
            }
        }

        probe.StopPropagation();

        var flippedField = boolFields.FirstOrDefault(f => f.GetValue(probe) is true);
        if (flippedField != null)
            return evt => flippedField.GetValue(evt) is true;

        var flippedProp = boolProps.FirstOrDefault(p =>
        {
            try { return p.GetValue(probe) is true; }
            catch { return false; }
        });
        if (flippedProp != null)
            return evt => flippedProp.GetValue(evt) is true;

        throw new InvalidOperationException("Unable to detect PointerEvent.StopPropagation() state flag.");
    }

    private sealed class FakeSettingsService : ISettingsService
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public event Action<string>? SettingChanged;
        public string? Get(string key) => _values.TryGetValue(key, out var v) ? v : null;
        public T Get<T>(string key, T defaultValue)
        {
            if (!_values.TryGetValue(key, out var v)) return defaultValue;
            if (typeof(T) == typeof(string)) return (T)(object)v;
            if (typeof(T) == typeof(bool) && bool.TryParse(v, out var b)) return (T)(object)b;
            if (typeof(T) == typeof(int) && int.TryParse(v, out var i)) return (T)(object)i;
            if (typeof(T) == typeof(double) && double.TryParse(v, NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
                return (T)(object)d;
            return defaultValue;
        }
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) { _values[key] = value?.ToString() ?? ""; SettingChanged?.Invoke(key); }
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class LocalTestFileService : IFileService
    {
        private readonly string _root;
        public LocalTestFileService(string root) => _root = root;

        public string HomeDirectory => _root;
        public string RootDirectory => _root;
        public string TrashDirectory => Path.Combine(_root, ".trash");

        public Task<IReadOnlyList<FileSystemEntry>> GetDirectoryContentsAsync(string path, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<FileSystemEntry>>([]);

        public async IAsyncEnumerable<IReadOnlyList<FileSystemEntry>> EnumerateDirectoryBatchesAsync(
            string path, int batchSize = 256, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            yield return await GetDirectoryContentsAsync(path, cancellationToken);
        }

        public Task<FileSystemEntry?> GetEntryAsync(string path) => Task.FromResult<FileSystemEntry?>(null);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(File.Exists(path) || Directory.Exists(path));
        public Task<string> CreateFolderAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileAsync(string parentPath, string name) => Task.FromResult(Path.Combine(parentPath, name));
        public Task<string> CreateFileWithContentAsync(string parentPath, string name, byte[] content) => Task.FromResult(Path.Combine(parentPath, name));
        public Task DeleteAsync(string path, bool moveToTrash = true) => Task.CompletedTask;
        public Task RenameAsync(string path, string newName) => Task.CompletedTask;
        public Task MoveAsync(string sourcePath, string destinationDirectory, bool overwrite = false) => Task.CompletedTask;
        public Task CopyAsync(string sourcePath, string destinationDirectory) => Task.CompletedTask;
        public string GetParentPath(string path) => Path.GetDirectoryName(path) ?? _root;
        public string CombinePath(string directory, string name) => Path.Combine(directory, name);
        public IReadOnlyList<string> GetVolumes() => [_root];
        public Task DeletePermanentlyAsync(string path) => Task.CompletedTask;
        public Task EmptyTrashAsync() => Task.CompletedTask;
        public Task ResolveAppIconsAsync(IEnumerable<FileSystemEntry> entries, Action? onBatchResolved = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public bool IsCrossVolume(string sourcePath, string destinationPath) => false;
        public Task MoveWithProgressAsync(IReadOnlyList<string> sourcePaths, string destinationDirectory, IProgress<FileOperationProgress>? progress = null, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public void TitleActionPopups_ToggleAndSwitch_WithoutDoubleToggleFromPreviewPointerDown()
    {
        var (shell, _, _) = CreateShell(copilotEnabled: false, availableUpdateVersion: null);
        var presetsField = typeof(MainShellView).GetField("_showGroupPresetsPopup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var layoutField = typeof(MainShellView).GetField("_showPaneLayoutPopup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var togglePresets = typeof(MainShellView).GetMethod("ToggleGroupPresetsPopup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var toggleLayout = typeof(MainShellView).GetMethod("TogglePaneLayoutPopup", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var trySwitch = typeof(MainShellView).GetMethod("TrySwitchLightPopoverAt", BindingFlags.Instance | BindingFlags.NonPublic)!;

        // Open presets -> click presets again -> closes
        togglePresets.Invoke(shell, null);
        Assert.True((bool)presetsField.GetValue(shell)!);
        Assert.False((bool)layoutField.GetValue(shell)!);

        togglePresets.Invoke(shell, null);
        Assert.False((bool)presetsField.GetValue(shell)!);

        // Open presets -> switch directly to pane layout in one click
        togglePresets.Invoke(shell, null);
        Assert.True((bool)presetsField.GetValue(shell)!);

        toggleLayout.Invoke(shell, null);
        Assert.False((bool)presetsField.GetValue(shell)!);
        Assert.True((bool)layoutField.GetValue(shell)!);

        // Switch back to presets in one click
        togglePresets.Invoke(shell, null);
        Assert.True((bool)presetsField.GetValue(shell)!);
        Assert.False((bool)layoutField.GetValue(shell)!);

        // Verify ThemeStylesheet gives titlebar action buttons breathing room so active shadows don't collide
        var css = ThemeStylesheet.BaseCss.Replace("\r\n", "\n");
        Assert.Contains(".title-actions {\n  display: flex;\n  flex-direction: row;\n  align-items: center;\n  gap: 6px;\n}", css);

        // With no mounted bounding rects, TrySwitchLightPopoverAt returns false and does not mutate popup flags
        Assert.False((bool)trySwitch.Invoke(shell, [new global::AwAUI.Point(0, 0), null])!);
        Assert.True((bool)presetsField.GetValue(shell)!);
        Assert.False((bool)layoutField.GetValue(shell)!);
    }
}
