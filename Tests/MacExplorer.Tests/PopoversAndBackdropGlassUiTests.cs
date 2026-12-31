using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Controls.PluginUi;
using MacExplorer.AwAUI.Views;
using MacExplorer.Controls.PluginUi;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;
using AppIcons = MacExplorer.Assets.Icons;

namespace MacExplorer.AwAUI.Tests;

public sealed class PopoversAndBackdropGlassUiTests
{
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
            return defaultValue;
        }
        public void Set(string key, string value) { _values[key] = value; SettingChanged?.Invoke(key); }
        public void Set<T>(string key, T value) { _values[key] = value?.ToString() ?? ""; SettingChanged?.Invoke(key); }
        public Dictionary<string, string> GetAll() => new(_values, StringComparer.Ordinal);
    }

    private sealed class StubTaskManager : IBackgroundTaskManager
    {
        private readonly List<BackgroundTaskInfo> _tasks = [];
        public IReadOnlyList<BackgroundTaskInfo> Tasks => _tasks;
        public event Action? TasksChanged;
        public BackgroundTaskInfo AddTask(string label, Func<Task>? onCompleted = null)
            => AddTask(label, BackgroundTaskKind.Generic, onCompleted);
        public BackgroundTaskInfo AddTask(string label, BackgroundTaskKind kind, Func<Task>? onCompleted = null, Func<Task>? retryAction = null)
        {
            var info = new BackgroundTaskInfo { Id = Guid.NewGuid().ToString("N"), Label = label, Kind = kind, State = BackgroundTaskState.Running };
            _tasks.Add(info);
            TasksChanged?.Invoke();
            return info;
        }
        public void UpdateProgress(string taskId, double progress, string currentFile, string? label = null) { }
        public void CompleteTask(string taskId) { }
        public void FailTask(string taskId, string error, string? errorDetail = null) { }
        public void CancelTask(string taskId) { }
        public void RetryTask(string taskId) { }
        public void MinimizeTask(string taskId) { }
        public void RemoveTask(string taskId) { _tasks.RemoveAll(t => t.Id == taskId); TasksChanged?.Invoke(); }
    }

    private class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    private static Node BuildNode(global::AwAUI.UI.Component component)
    {
        var method = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Build not found on {component.GetType().Name}");
        return (Node)method.Invoke(component, null)!;
    }

    private static void Walk(Node? node, List<Node> all)
    {
        if (node == null) return;
        all.Add(node);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                Walk(child, all);
        }
        else if (node is AwBackdropGlassSurface glass && glass.Child != null)
        {
            Walk(glass.Child, all);
        }
    }

    private static List<ElementNode> AllElements(Node root)
    {
        var list = new List<Node>();
        Walk(root, list);
        return list.OfType<ElementNode>().ToList();
    }

    private static List<AwBackdropGlassSurface> AllGlass(Node root)
    {
        var list = new List<Node>();
        Walk(root, list);
        return list.OfType<AwBackdropGlassSurface>().ToList();
    }

    private static KeyEvent MakeEscapeKey()
    {
        var e = new KeyEvent("keydown");
        var backing = typeof(KeyEvent).GetField("<Key>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backing != null)
            backing.SetValue(e, "Escape");
        else
            typeof(KeyEvent).GetProperty("Key", BindingFlags.Instance | BindingFlags.Public)?.SetValue(e, "Escape");
        return e;
    }

    private static bool HasCloseTitle(ElementNode el)
    {
        var title = el.Attributes["title"]?.ToString();
        if (string.IsNullOrEmpty(title)) return false;
        return title.Contains("关闭", StringComparison.Ordinal) || string.Equals(title, "收起", StringComparison.Ordinal);
    }

    private static LightDismissWatcher? FindWatcher(Node root)
    {
        if (root is LightDismissWatcher w) return w;
        if (root is ElementNode el)
            foreach (var c in el.Children)
                if (FindWatcher(c) is { } found) return found;
        return null;
    }

    private static bool HasFullScreenBackdrop(Node root)
        => AllElements(root).Any(e =>
            e.Style.Text?.Contains("position:fixed", StringComparison.Ordinal) == true
            && e.Style.Text.Contains("inset:0", StringComparison.Ordinal));

    private static FileListViewModel CreateMinimalVm(IServiceProvider sp)
    {
        var fs = sp.GetRequiredService<IFileService>();
        return new FileListViewModel(
            new NavigationViewModel(fs) { CurrentPath = "/tmp" },
            new FileOpsViewModel(fileService: fs),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fs, null, null, null, null, null, null, null,
            sp.GetService<ISettingsService>());
    }

    private static ServiceProvider CreateServices()
        => new ServiceCollection()
            .AddSingleton<ISettingsService>(new FakeSettingsService())
            .AddSingleton<ILocalizationService>(s => new LocalizationService(s.GetRequiredService<ISettingsService>()))
            .AddSingleton<IFileService>(DispatchProxy.Create<IFileService, NullProxy>())
            .BuildServiceProvider();

    private static byte[] MakeTinyPngBytes(byte r, byte g, byte b)
    {
        using var bmp = new SKBitmap(16, 16, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var c = new SKCanvas(bmp))
            c.Clear(new SKColor(r, g, b, 255));
        using var img = SKImage.FromBitmap(bmp);
        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    [Fact]
    public void GroupPresetsPopup_HasNoHeaderCloseButton_NoAnimation_InstantGlass_DismissAndSwitch()
    {
        var dismissed = 0;
        var switchCalls = 0;
        var popup = new GroupPresetsPopupView
        {
            Presets = [],
            OnDismiss = () => dismissed++,
            OnTrySwitchTrigger = _ => { switchCalls++; return switchCalls == 1; }
        };

        var root = BuildNode(popup);
        var els = AllElements(root);
        var glass = AllGlass(root);

        Assert.DoesNotContain(els, HasCloseTitle);
        Assert.DoesNotContain(els, e => e.Style.Text?.Contains("aw-task-open", StringComparison.Ordinal) == true);
        Assert.Contains(glass, g => g.IsPopupGlass && g.ForceLiveBlur && g.RimThickness == 0.5f && g.OuterShadow == ShadowPreset.PopupGlass);

        Assert.False(HasFullScreenBackdrop(root));
        var watcher = FindWatcher(root);
        Assert.NotNull(watcher);

        // First click handled by trigger switch helper (no OnDismiss double-fire)
        watcher!.HandlePreviewPointerDown(new PointerEvent("pointerdown", false));
        Assert.Equal(1, switchCalls);
        Assert.Equal(0, dismissed);

        // Second click outside dismisses immediately without blocking propagation
        var outside = new PointerEvent("pointerdown", false);
        watcher.HandlePreviewPointerDown(outside);
        Assert.Equal(1, dismissed);
        Assert.False(IsPropagationStopped(outside));

        // Escape dismisses immediately
        watcher.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.Equal(2, dismissed);
    }

    [Fact]
    public void PaneLayoutPopup_HasNoCloseButton_NoAnimation_InstantGlass_DismissAndSwitch()
    {
        var dismissed = 0;
        var switched = 0;
        var popup = new PaneLayoutPopupView
        {
            ActiveLayout = PaneLayoutMode.Single,
            OnDismiss = () => dismissed++,
            OnTrySwitchTrigger = _ => { switched++; return switched == 1; }
        };

        var root = BuildNode(popup);
        var els = AllElements(root);
        var glass = AllGlass(root);

        Assert.DoesNotContain(els, HasCloseTitle);
        Assert.DoesNotContain(els, e => e.Style.Text?.Contains("aw-task-open", StringComparison.Ordinal) == true);
        Assert.Contains(glass, g => g.IsPopupGlass && g.ForceLiveBlur && g.RimThickness == 0.5f && g.OuterShadow == ShadowPreset.PopupGlass);

        Assert.False(HasFullScreenBackdrop(root));
        var watcher = FindWatcher(root);
        Assert.NotNull(watcher);
        watcher!.HandlePreviewPointerDown(new PointerEvent("pointerdown", false));
        Assert.Equal(1, switched);
        Assert.Equal(0, dismissed);

        watcher.HandlePreviewPointerDown(new PointerEvent("pointerdown", false));
        Assert.Equal(1, dismissed);

        watcher.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.Equal(2, dismissed);
    }

    [Fact]
    public void TaskOverlayPanel_HasNoHeaderCloseButton_NoAnimation_InstantGlass_DismissAndEscape()
    {
        var tasks = new StubTaskManager();
        tasks.AddTask("复制文件");
        var closed = 0;
        var switched = 0;
        var panel = new TaskOverlayPanelView(tasks, () => closed++)
        {
            OnTrySwitchTrigger = _ => { switched++; return switched == 1; }
        };

        var root = BuildNode(panel);
        var els = AllElements(root);
        var glass = AllGlass(root);

        Assert.DoesNotContain(els, HasCloseTitle);
        Assert.DoesNotContain(els, e => e.Class.Text.Contains("task-panel-enter", StringComparison.Ordinal));
        Assert.DoesNotContain(els, e => e.Style.Text?.Contains("aw-task-open", StringComparison.Ordinal) == true);
        Assert.Contains(glass, g => g.IsPopupGlass && g.ForceLiveBlur && g.RimThickness == 0.5f && g.OuterShadow == ShadowPreset.PopupGlass);

        Assert.False(HasFullScreenBackdrop(root));
        var watcher = FindWatcher(root);
        Assert.NotNull(watcher);
        watcher!.HandlePreviewPointerDown(new PointerEvent("pointerdown", false));
        Assert.Equal(1, switched);
        Assert.Equal(0, closed);

        watcher.HandlePreviewPointerDown(new PointerEvent("pointerdown", false));
        Assert.Equal(1, closed);

        watcher.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.Equal(2, closed);
    }

    private static PointerEvent MakeRightPointerDown(float x, float y)
    {
        var e = new PointerEvent("pointerdown");
        var btnProp = typeof(PointerEvent).GetProperty("Button", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        btnProp?.SetValue(e, global::AwAUI.Platform.PointerButtons.Right);
        var posProp = typeof(PointerEvent).GetProperty("Position", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        posProp?.SetValue(e, new global::AwAUI.Point(x, y));
        return e;
    }

    private static bool IsPropagationStopped(Event e)
    {
        var prop = typeof(Event).GetProperty("IsPropagationStopped", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?? typeof(Event).GetProperty("PropagationStopped", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop != null) return (bool)prop.GetValue(e)!;
        var field = typeof(Event).GetField("_propagationStopped", BindingFlags.Instance | BindingFlags.NonPublic);
        return field != null && (bool)field.GetValue(e)!;
    }

    [Fact]
    public void TaskOverlayPanel_RightClickOutside_ForwardsToCallback_AndInsidePanelDoesNotDismiss()
    {
        var tasks = new StubTaskManager();
        tasks.AddTask("下载 iCloud 文件 DSC08596.JPG");
        var closed = 0;
        global::AwAUI.Point? forwardedPos = null;
        var panel = new TaskOverlayPanelView(tasks, () => closed++)
        {
            OnRightClickOutside = pos => forwardedPos = pos
        };

        var root = BuildNode(panel);
        Assert.False(HasFullScreenBackdrop(root));
        var watcher = FindWatcher(root);
        Assert.NotNull(watcher);

        var rightClickOutside = MakeRightPointerDown(180f, 140f);
        watcher!.HandlePreviewPointerDown(rightClickOutside);
        Assert.Equal(new global::AwAUI.Point(180f, 140f), forwardedPos);

        // Right-clicking inside the floating host must stop propagation and not dismiss or forward.
        var host = Assert.IsType<Div>(root);
        var rightClickInside = MakeRightPointerDown(900f, 600f);
        host.OnPointerDown?.Invoke(rightClickInside);
        Assert.True(IsPropagationStopped(rightClickInside));
        Assert.Equal(0, closed);

        // Without OnRightClickOutside wired, right-click outside falls back to closing the panel.
        var fallbackPanel = new TaskOverlayPanelView(tasks, () => closed++);
        var fallbackWatcher = FindWatcher(BuildNode(fallbackPanel));
        Assert.NotNull(fallbackWatcher);
        fallbackWatcher!.HandlePreviewPointerDown(MakeRightPointerDown(120f, 120f));
        Assert.Equal(1, closed);
    }

    [Theory]
    [InlineData("new")]
    [InlineData("sort")]
    [InlineData("more")]
    public void FinderToolbarPopovers_HaveNoCloseButton_NoAnimation_InstantGlass_AndDismiss(string kind)
    {
        using var sp = CreateServices();
        var vm = CreateMinimalVm(sp);
        var toolbar = new FinderToolbarView(vm);
        toolbar.OpenDropdown(kind);

        Assert.True(toolbar.HasOpenDropdown);
        var root = BuildNode(toolbar);
        var els = AllElements(root);
        var glass = AllGlass(root);

        Assert.DoesNotContain(els, HasCloseTitle);
        Assert.DoesNotContain(els, e => e.Style.Text?.Contains("aw-task-open", StringComparison.Ordinal) == true);
        Assert.Contains(glass, g => g.IsPopupGlass && g.ForceLiveBlur && g.RimThickness == 0.5f && g.OuterShadow == ShadowPreset.PopupGlass);

        Assert.False(HasFullScreenBackdrop(root));
        var watcher = FindWatcher(root);
        Assert.NotNull(watcher);
        watcher!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.False(toolbar.HasOpenDropdown);
    }

    [Fact]
    public void StatusBar_Header_Breadcrumb_Home_PluginSelect_And_ContextMenu_Popovers_AllUseInstantGlassAndDismiss()
    {
        using var sp = CreateServices();
        var vm = CreateMinimalVm(sp);
        vm.SetViewMode(ViewMode.Grid);

        // WorkspaceStatusBarView display options popup
        var statusBar = new WorkspaceStatusBarView(vm);
        typeof(WorkspaceStatusBarView).GetField("_showDisplayPopup", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(statusBar, true);
        var sbRoot = BuildNode(statusBar);
        Assert.DoesNotContain(AllElements(sbRoot), HasCloseTitle);
        Assert.Contains(AllGlass(sbRoot), g => g.IsPopupGlass && g.ForceLiveBlur);
        Assert.False(HasFullScreenBackdrop(sbRoot));
        FindWatcher(sbRoot)!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.False(statusBar.HasOpenPopup);

        // FileListHeaderView filter popup
        var header = new FileListHeaderView(vm);
        typeof(FileListHeaderView).GetField("_openFilterKey", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(header, "Name");
        var hdrRoot = BuildNode(header);
        Assert.DoesNotContain(AllElements(hdrRoot), HasCloseTitle);
        Assert.Contains(AllGlass(hdrRoot), g => g.IsPopupGlass && g.ForceLiveBlur);
        Assert.False(HasFullScreenBackdrop(hdrRoot));
        FindWatcher(hdrRoot)!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.False(header.HasOpenPopup);

        // BreadcrumbBarView dropdown popup (use directory VM, not default Home page)
        var dirNav = new NavigationViewModel(sp.GetRequiredService<IFileService>()) { CurrentPath = "/tmp", IsHomePage = false };
        var dirVm = new FileListViewModel(
            dirNav,
            new FileOpsViewModel(fileService: sp.GetRequiredService<IFileService>()),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            sp.GetRequiredService<IFileService>(), null, null, null, null, null, null, null,
            sp.GetService<ISettingsService>());
        dirNav.IsHomePage = false;
        var bc = new BreadcrumbBarView(dirVm) { ForceOpenDropdownPath = "/tmp" };
        typeof(BreadcrumbBarView).GetField("_openDropdownPath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(bc, "/tmp");
        var bcRoot = BuildNode(bc);
        Assert.DoesNotContain(AllElements(bcRoot), HasCloseTitle);
        Assert.Contains(AllGlass(bcRoot), g => g.IsPopupGlass && g.ForceLiveBlur && g.RimThickness == 0.5f && g.OuterShadow == ShadowPreset.PopupGlass);
        Assert.False(HasFullScreenBackdrop(bcRoot));
        FindWatcher(bcRoot)!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.False(bc.HasOpenPopup);

        // HomeDashboardView customize popover
        var home = new HomeDashboardView(vm, sp, _ => { }, _ => { });
        typeof(HomeDashboardView).GetField("_showCustomizePopover", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(home, true);
        var homeRoot = BuildNode(home);
        Assert.DoesNotContain(AllElements(homeRoot), HasCloseTitle);
        Assert.Contains(AllGlass(homeRoot), g => g.IsPopupGlass && g.ForceLiveBlur);
        Assert.False(HasFullScreenBackdrop(homeRoot));
        FindWatcher(homeRoot)!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.False(home.HasOpenPopup);

        // ContextMenuView (in-window frosted glass)
        var ctxDismissed = 0;
        var ctx = new AwContextMenuView
        {
            Items = [new("打开", AppIcons.Open, () => { })],
            OnDismiss = () => ctxDismissed++
        };
        var ctxRoot = BuildNode(ctx);
        Assert.DoesNotContain(AllElements(ctxRoot), HasCloseTitle);
        Assert.Contains(AllGlass(ctxRoot), g => g.IsPopupGlass && g.ForceLiveBlur);
        Assert.False(HasFullScreenBackdrop(ctxRoot));
        FindWatcher(ctxRoot)!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.Equal(1, ctxDismissed);

        // PluginSurfaceRenderer select popover
        var dm = new PluginDataModel();
        dm.Set("mode", JsonSerializer.SerializeToElement("a", PluginJsonContext.Default.String));
        var rebuilds = 0;
        var renderer = new PluginSurfaceRenderer(dm, (_, _, _, _) => { }, () => rebuilds++);
        var selectNode = new PluginUiV2Node
        {
            Id = "sel1",
            Type = "select",
            Bindings = new() { ["value"] = new PluginUiV2Binding { Path = "mode" } },
            Props = new()
            {
                ["options"] = JsonSerializer.SerializeToElement(new[]
                {
                    new { label = "A", value = "a" },
                    new { label = "B", value = "b" }
                })
            }
        };
        var closedTree = renderer.Render(selectNode);
        var trigger = AllElements(closedTree).First(e => e.Class.Text.Contains("plugin-select-trigger", StringComparison.Ordinal));
        trigger.OnClick?.Invoke(new PointerEvent("click", false));
        Assert.Equal(1, rebuilds);

        var openTree = renderer.Render(selectNode);
        Assert.DoesNotContain(AllElements(openTree), HasCloseTitle);
        Assert.Contains(AllGlass(openTree), g => g.IsPopupGlass && g.ForceLiveBlur);
        Assert.False(HasFullScreenBackdrop(openTree));
        var pluginWatcher = FindWatcher(openTree);
        Assert.NotNull(pluginWatcher);
        pluginWatcher!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.Equal(2, rebuilds);
    }

    [Fact]
    public void BackdropGlassSurface_FirstFrameReady_WallpaperChangedFires_AndNoAnimatingTaskOrLaunchpadCss()
    {
        ThemeStylesheet.Apply(dark: false, themedBackdrop: false);
        Assert.DoesNotContain(".task-panel-enter {\n  animation: aw-task-open", ThemeStylesheet.BaseCss);
        Assert.DoesNotContain(".launchpad-sheet {\n  border-radius: var(--radius-xl);\n  border: 0.5px solid var(--home-glass-rim);\n  background: var(--home-glass-bg);\n  box-shadow: none;\n  backdrop-filter: blur(var(--home-expanded-glass-blur));\n  animation: aw-launchpad-open", ThemeStylesheet.BaseCss);

        // Launchpad overlay keeps full opacity and identity transform on frame 1
        var launchpad = new HomeFolderTransitionView { Title = "测试集合", Items = [] };
        var lpEls = AllElements(BuildNode(launchpad));
        Assert.Contains(lpEls, e => e.Style.Text?.Contains("backdrop-filter:blur(22px);opacity:1;", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(lpEls, e => e.Style.Text?.Contains("scale(0.88)", StringComparison.Ordinal) == true);

        // AwBackdropGlassSurface creates DrawingSurface with Draw & OnContentBoxChanged on frame 1
        var glass = new AwBackdropGlassSurface { CornerRadius = 12f, IsPopupGlass = true, ForceLiveBlur = true };
        var glassRoot = BuildNode(glass);
        var ds = AllElements(glassRoot).OfType<DrawingSurface>().FirstOrDefault();
        Assert.NotNull(ds);
        Assert.NotNull(ds!.Draw);
        Assert.NotNull(ds.OnContentBoxChanged);
        var initialVersion = ds.PaintVersion;

        var wpEvents = 0;
        Action handler = () => wpEvents++;
        AwBackdropGlassSurface.WallpaperChanged += handler;
        try
        {
            var png = MakeTinyPngBytes(120, 160, 240);
            AwBackdropGlassSurface.SetClampedWallpaper(png, version: 777, dark: false, opacity: 1f);
            Assert.Equal(1, wpEvents);

            // Same version/dark/opacity must not spam notifications
            AwBackdropGlassSurface.SetClampedWallpaper(png, version: 777, dark: false, opacity: 1f);
            Assert.Equal(1, wpEvents);

            var updatedDs = AllElements(BuildNode(glass)).OfType<DrawingSurface>().First();
            Assert.NotEqual(initialVersion, updatedDs.PaintVersion);

            AwBackdropGlassSurface.ClearClampedWallpaper();
            Assert.Equal(2, wpEvents);
        }
        finally
        {
            AwBackdropGlassSurface.WallpaperChanged -= handler;
            AwBackdropGlassSurface.ClearClampedWallpaper();
        }
    }

    [Fact]
    public void GlobalSearchOverlay_EscapeClosesScopeMenuBeforeClosingOverlay()
    {
        using var sp = CreateServices();
        var vm = CreateMinimalVm(sp);
        var closed = 0;
        var overlay = new GlobalSearchOverlayView(vm, _ => { }, () => closed++);
        typeof(GlobalSearchOverlayView).GetField("_scopeMenuOpen", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(overlay, true);

        var tree = BuildNode(overlay);
        Assert.Contains(AllGlass(tree), g => g.IsPopupGlass && g.ForceLiveBlur);

        var rootDiv = Assert.IsType<Div>(tree);
        rootDiv.OnKeyDown?.Invoke(MakeEscapeKey());
        Assert.Equal(0, closed);

        rootDiv.OnKeyDown?.Invoke(MakeEscapeKey());
        Assert.Equal(1, closed);
    }

    [Fact]
    public void DiskManagement_Network_Settings_And_FileDelivery_Popovers_CloseOnEscape()
    {
        using var sp = CreateServices();
        var vm = CreateMinimalVm(sp);

        // SettingsView dropdown uses AwBackdropGlassSurface and closes on Escape
        var settings = new AwSettingsView(vm, sp, () => { });
        typeof(AwSettingsView).GetField("_openDropdownId", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(settings, "general-lang");
        var sTree = BuildNode(settings);
        Assert.DoesNotContain(AllElements(sTree), HasCloseTitle);
        Assert.Contains(AllGlass(sTree), g => g.IsPopupGlass && g.ForceLiveBlur && g.RimThickness == 0.5f && g.OuterShadow == ShadowPreset.PopupGlass);
        Assert.False(HasFullScreenBackdrop(sTree));
        var sWatcher = FindWatcher(sTree);
        Assert.NotNull(sWatcher);
        sWatcher!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.Null(typeof(AwSettingsView).GetField("_openDropdownId", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(settings));

        // FileDeliveryView add & viewMode menus use non-blocking LightDismissWatcher
        var delivery = new FileDeliveryView(null, null, _ => { }, () => { });
        var addOverlay = (Node)typeof(FileDeliveryView).GetMethod("BuildAddMenuOverlay", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(delivery, [false])!;
        var vmOverlay = (Node)typeof(FileDeliveryView).GetMethod("BuildViewModeMenuOverlay", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(delivery, [false, vm])!;
        Assert.False(HasFullScreenBackdrop(addOverlay));
        Assert.False(HasFullScreenBackdrop(vmOverlay));
        Assert.NotNull(FindWatcher(addOverlay));
        Assert.NotNull(FindWatcher(vmOverlay));

        // DiskManagementView more menu closes on Escape and has no close button
        var diskView = new DiskManagementView(vm, _ => { });
        var sampleDisk = new DiskInfo { Identity = "test-root", Path = "/", Name = "Macintosh HD", TotalBytes = 1000, AvailableBytes = 500 };
        typeof(DiskManagementView).GetField("_disks", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(diskView, new List<DiskInfo> { sampleDisk });
        typeof(DiskManagementView).GetField("_selectedDisk", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(diskView, sampleDisk);
        typeof(DiskManagementView).GetField("_selectedIdentity", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(diskView, sampleDisk.Identity);
        typeof(DiskManagementView).GetField("_showMoreMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(diskView, true);
        var diskTree = BuildNode(diskView);
        Assert.DoesNotContain(AllElements(diskTree), HasCloseTitle);
        Assert.Contains(AllGlass(diskTree), g => g.IsPopupGlass && g.ForceLiveBlur);
        Assert.False(HasFullScreenBackdrop(diskTree));
        var diskWatcher = FindWatcher(diskTree);
        Assert.NotNull(diskWatcher);
        diskWatcher!.HandlePreviewKeyDown(MakeEscapeKey());
        Assert.False((bool)typeof(DiskManagementView).GetField("_showMoreMenu", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(diskView)!);

        // NetworkView row more menu closes on Escape and has no close button
        var netView = new NetworkView(sp, _ => { });
        var fakeRow = new RemoteServerInfo { Id = "srv1", Name = "NAS", Host = "nas.local", Port = 445, ServiceType = RemoteServiceType.Smb };
        typeof(NetworkView).GetField("_moreMenuIdentity", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(netView, $"server:{fakeRow.Id}");
        var netTree = BuildNode(netView);
        Assert.DoesNotContain(AllElements(netTree), HasCloseTitle);
        var netRoot = Assert.IsType<Div>(netTree);
        netRoot.OnKeyDown?.Invoke(MakeEscapeKey());
        Assert.Null(typeof(NetworkView).GetField("_moreMenuIdentity", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(netView));
    }
}
