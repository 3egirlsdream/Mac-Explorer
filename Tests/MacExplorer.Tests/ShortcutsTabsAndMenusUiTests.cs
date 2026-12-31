using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.Controls;
using MacExplorer.Models;
using MacExplorer.PluginSdk;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Services.Plugins;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using SkiaSharp;
using Xunit;
using AwFrostedFolderRenderer = MacExplorer.AwAUI.Controls.FrostedFolderRenderer;

namespace MacExplorer.AwAUI.Tests;

[Collection("AwAUIViewsAndDialogs")]
public sealed class ShortcutsTabsAndMenusUiTests : IDisposable
{
    private readonly string _tempRoot;

    public ShortcutsTabsAndMenusUiTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"MacExplorer.AwAUI.C1Menus.{Guid.NewGuid():N}");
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

    private class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => null;
    }

    private class EnabledProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod?.ReturnType == typeof(bool) ? true : null;
    }

    private static KeyModifiers PrimaryMod
        => OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control;

    private static Node InvokeBuild(global::AwAUI.UI.Component component)
    {
        var method = typeof(global::AwAUI.UI.Component).GetMethod("Build", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"Build method not found on {component.GetType().Name}.");
        return (Node)method.Invoke(component, null)!;
    }

    private static void CollectText(Node? node, List<string> output)
    {
        if (node == null) return;
        if (node is TextNode tn && !string.IsNullOrEmpty(tn.Text))
            output.Add(tn.Text);
        if (node is Text t && !string.IsNullOrEmpty(t.Content))
            output.Add(t.Content);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                CollectText(child, output);
        }
    }

    private static void CollectElements(Node? node, List<ElementNode> output)
    {
        if (node == null) return;
        if (node is ElementNode el)
        {
            output.Add(el);
            foreach (var child in el.Children)
                CollectElements(child, output);
        }
    }

    private static FileListViewModel CreateMinimalFileListVm(IServiceProvider services, string path)
    {
        var fileService = services.GetRequiredService<IFileService>();
        var settings = services.GetService<ISettingsService>();
        var pm = services.GetService<PluginManager>();
        var nav = new NavigationViewModel(fileService) { CurrentPath = path, IsHomePage = false };
        var vm = new FileListViewModel(
            nav,
            new FileOpsViewModel(fileService: fileService),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fileService, null, null, null, null, null, null, null,
            settings, null, null, null, null, null, null, null, null, null, null, null, null, pm);
        return vm;
    }

    // 1. Default bindings trigger all core callbacks
    [Fact]
    public void ShortcutDispatcher_DefaultBindings_TriggerAllCoreCallbacks()
    {
        var cmd = PrimaryMod;
        var dispatcher = new ShortcutDispatcher();
        var fired = new List<string>();
        ViewMode? selectedView = null;

        var cb = new ShortcutCallbacks
        {
            PageSearch = () => fired.Add(nameof(ShortcutCallbacks.PageSearch)),
            GlobalSearch = () => fired.Add(nameof(ShortcutCallbacks.GlobalSearch)),
            GitWorkspace = () => fired.Add(nameof(ShortcutCallbacks.GitWorkspace)),
            NewTab = () => fired.Add(nameof(ShortcutCallbacks.NewTab)),
            CloseTab = () => fired.Add(nameof(ShortcutCallbacks.CloseTab)),
            NextTab = () => fired.Add(nameof(ShortcutCallbacks.NextTab)),
            PreviousTab = () => fired.Add(nameof(ShortcutCallbacks.PreviousTab)),
            PathInput = () => fired.Add(nameof(ShortcutCallbacks.PathInput)),
            Home = () => fired.Add(nameof(ShortcutCallbacks.Home)),
            Up = () => fired.Add(nameof(ShortcutCallbacks.Up)),
            Back = () => fired.Add(nameof(ShortcutCallbacks.Back)),
            Forward = () => fired.Add(nameof(ShortcutCallbacks.Forward)),
            Refresh = () => fired.Add(nameof(ShortcutCallbacks.Refresh)),
            Copy = () => fired.Add(nameof(ShortcutCallbacks.Copy)),
            Cut = () => fired.Add(nameof(ShortcutCallbacks.Cut)),
            Paste = () => fired.Add(nameof(ShortcutCallbacks.Paste)),
            Duplicate = () => fired.Add(nameof(ShortcutCallbacks.Duplicate)),
            Rename = () => fired.Add(nameof(ShortcutCallbacks.Rename)),
            Delete = () => fired.Add(nameof(ShortcutCallbacks.Delete)),
            SelectAll = () => fired.Add(nameof(ShortcutCallbacks.SelectAll)),
            Undo = () => fired.Add(nameof(ShortcutCallbacks.Undo)),
            Open = () => fired.Add(nameof(ShortcutCallbacks.Open)),
            NewFolder = () => fired.Add(nameof(ShortcutCallbacks.NewFolder)),
            NewFile = () => fired.Add(nameof(ShortcutCallbacks.NewFile)),
            CopyPath = () => fired.Add(nameof(ShortcutCallbacks.CopyPath)),
            BatchRename = () => fired.Add(nameof(ShortcutCallbacks.BatchRename)),
            QuickPreview = () => fired.Add(nameof(ShortcutCallbacks.QuickPreview)),
            ToggleInfoPanel = () => fired.Add(nameof(ShortcutCallbacks.ToggleInfoPanel)),
            OpenSettings = () => fired.Add(nameof(ShortcutCallbacks.OpenSettings)),
            SetViewMode = m => selectedView = m
        };

        var cases = new (string Key, KeyModifiers Mods, string Expected)[]
        {
            ("f", cmd, nameof(ShortcutCallbacks.PageSearch)),
            ("k", cmd, nameof(ShortcutCallbacks.GlobalSearch)),
            ("g", cmd | KeyModifiers.Shift, nameof(ShortcutCallbacks.GitWorkspace)),
            ("t", cmd, nameof(ShortcutCallbacks.NewTab)),
            ("w", cmd, nameof(ShortcutCallbacks.CloseTab)),
            ("Tab", KeyModifiers.Control, nameof(ShortcutCallbacks.NextTab)),
            ("Tab", KeyModifiers.Control | KeyModifiers.Shift, nameof(ShortcutCallbacks.PreviousTab)),
            ("l", cmd, nameof(ShortcutCallbacks.PathInput)),
            ("h", cmd | KeyModifiers.Shift, nameof(ShortcutCallbacks.Home)),
            ("ArrowUp", OperatingSystem.IsMacOS() ? cmd : KeyModifiers.Alt, nameof(ShortcutCallbacks.Up)),
            (OperatingSystem.IsMacOS() ? "[" : "ArrowLeft", OperatingSystem.IsMacOS() ? cmd : KeyModifiers.Alt, nameof(ShortcutCallbacks.Back)),
            (OperatingSystem.IsMacOS() ? "]" : "ArrowRight", OperatingSystem.IsMacOS() ? cmd : KeyModifiers.Alt, nameof(ShortcutCallbacks.Forward)),
            ("r", cmd, nameof(ShortcutCallbacks.Refresh)),
            ("c", cmd, nameof(ShortcutCallbacks.Copy)),
            ("x", cmd, nameof(ShortcutCallbacks.Cut)),
            ("v", cmd, nameof(ShortcutCallbacks.Paste)),
            ("d", cmd, nameof(ShortcutCallbacks.Duplicate)),
            (OperatingSystem.IsMacOS() ? "Enter" : "F2", KeyModifiers.None, nameof(ShortcutCallbacks.Rename)),
            ("Delete", KeyModifiers.None, nameof(ShortcutCallbacks.Delete)),
            ("a", cmd, nameof(ShortcutCallbacks.SelectAll)),
            ("z", cmd, nameof(ShortcutCallbacks.Undo)),
            ("o", cmd, nameof(ShortcutCallbacks.Open)),
            ("n", cmd | KeyModifiers.Shift, nameof(ShortcutCallbacks.NewFolder)),
            ("n", cmd, nameof(ShortcutCallbacks.NewFile)),
            ("c", cmd | KeyModifiers.Shift, nameof(ShortcutCallbacks.CopyPath)),
            ("r", cmd | KeyModifiers.Shift, nameof(ShortcutCallbacks.BatchRename)),
            (" ", KeyModifiers.None, nameof(ShortcutCallbacks.QuickPreview)),
            ("i", cmd, nameof(ShortcutCallbacks.ToggleInfoPanel)),
            (",", cmd, nameof(ShortcutCallbacks.OpenSettings))
        };

        foreach (var (key, mods, expected) in cases)
        {
            fired.Clear();
            Assert.True(dispatcher.HandleKeyDown(key, mods, isTextInput: false, cb), $"Expected {expected} for {mods}+{key}");
            Assert.Equal([expected], fired);
        }

        // Cmd+1..5 => List, Grid, Tree, Column, Gallery
        var expectedModes = new[] { ViewMode.List, ViewMode.Grid, ViewMode.Tree, ViewMode.Column, ViewMode.Gallery };
        for (var i = 0; i < expectedModes.Length; i++)
        {
            selectedView = null;
            Assert.True(dispatcher.HandleKeyDown((i + 1).ToString(), cmd, isTextInput: false, cb));
            Assert.Equal(expectedModes[i], selectedView);
        }
    }

    [Fact]
    public async Task BlankMenu_PreservesConfiguredSubmenuEvenWhenNotDiscovered_AndHonorsRemappedOrClearedShortcuts()
    {
        var settings = new FakeSettingsService();
        using var shortcuts = new ShortcutService(settings);
        var newBinding = new ShortcutBinding(Avalonia.Input.Key.J, Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt);
        Assert.True(shortcuts.TrySet(ShortcutIds.Refresh, newBinding, out var error), error);
        var openWith = DispatchProxy.Create<IOpenWithAppService, OpenWithFakeProxy>();
        var contextService = DispatchProxy.Create<IContextMenuService, UnavailableAppProxy>();
        using var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IShortcutService>(shortcuts)
            .AddSingleton<IFileService>(DispatchProxy.Create<IFileService, NullProxy>())
            .AddSingleton<IApplicationLauncherService>(DispatchProxy.Create<IApplicationLauncherService, NullProxy>())
            .AddSingleton(openWith).AddSingleton(contextService).BuildServiceProvider();
        var vm = CreateMinimalFileListVm(services, _tempRoot);
        var ctx = new ContextMenuContext { FileList = vm, Services = services, SelectedEntries = [] };
        await AwContextMenuBuilder.HydrateContextAsync(ctx);
        Assert.True(ctx.OpenWithHydrated);
        var configured = Assert.Single(ctx.RecommendedOpenWithApps!, a => a.BundleId == "synthetic.app");
        Assert.Equal(new[] { _tempRoot }, configured.TargetPaths);
        var menu = AwContextMenuBuilder.BuildBlankMenu(ctx);
        var openMenu = Assert.Single(menu, a => a.Label == LocalizationText.Get("打开方式"));
        Assert.Contains(openMenu.SubMenuItems!, a => a.Label == "Synthetic editor");
        Assert.Equal(shortcuts.GetDisplay(ShortcutIds.Refresh), Assert.Single(menu, a => a.Label == LocalizationText.Get("刷新")).Shortcut);
        Assert.True(shortcuts.TryClear(ShortcutIds.Refresh, out error), error);
        Assert.Null(Assert.Single(AwContextMenuBuilder.BuildBlankMenu(ctx), a => a.Label == LocalizationText.Get("刷新")).Shortcut);
    }

    public class OpenWithFakeProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch
        {
            nameof(IOpenWithAppService.GetTopLevelAppsAsync) => Task.FromResult(new List<OpenWithApp>()),
            nameof(IOpenWithAppService.GetSubmenuAppsAsync) => Task.FromResult(new List<OpenWithApp> { new() { BundleId = "synthetic.app", Label = "Synthetic editor", IsTopLevel = false } }),
            nameof(IOpenWithAppService.GetAppIconBase64Async) => Task.FromResult<string?>(null),
            _ => throw new NotSupportedException(method?.Name)
        };
    }
    public class UnavailableAppProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name == nameof(IContextMenuService.IsAppInstalled) ? false : throw new NotSupportedException(method?.Name);
    }

    // 2. Remap, Clear, and Reset with real ShortcutService
    [Fact]
    public void ShortcutDispatcher_RemapClearAndReset_WithRealShortcutService()
    {
        var settings = new FakeSettingsService();
        var service = new ShortcutService(settings);
        var dispatcher = new ShortcutDispatcher(service);
        var cmd = PrimaryMod;
        var hits = 0;
        var cb = new ShortcutCallbacks { PageSearch = () => hits++ };

        // Default Cmd+F triggers PageSearch
        Assert.True(dispatcher.HandleKeyDown("f", cmd, isTextInput: false, cb));
        Assert.Equal(1, hits);

        // Remap PageSearch -> Cmd+Alt+J
        var newBinding = new ShortcutBinding(Avalonia.Input.Key.J,
            OperatingSystem.IsMacOS() ? Avalonia.Input.KeyModifiers.Meta | Avalonia.Input.KeyModifiers.Alt
                : Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Alt);
        Assert.True(service.TrySet(ShortcutIds.PageSearch, newBinding, out var setErr), setErr);

        // Old key rejected, new key fires
        Assert.False(dispatcher.HandleKeyDown("f", cmd, isTextInput: false, cb));
        Assert.True(dispatcher.HandleKeyDown("j", cmd | KeyModifiers.Alt, isTextInput: false, cb));
        Assert.Equal(2, hits);

        // Clear disables both
        Assert.True(service.TryClear(ShortcutIds.PageSearch, out var clearErr), clearErr);
        Assert.False(dispatcher.HandleKeyDown("f", cmd, isTextInput: false, cb));
        Assert.False(dispatcher.HandleKeyDown("j", cmd | KeyModifiers.Alt, isTextInput: false, cb));
        Assert.Equal(2, hits);

        // Reset restores default
        Assert.True(service.TryReset(ShortcutIds.PageSearch, out var resetErr), resetErr);
        Assert.True(dispatcher.HandleKeyDown("f", cmd, isTextInput: false, cb));
        Assert.False(dispatcher.HandleKeyDown("j", cmd | KeyModifiers.Alt, isTextInput: false, cb));
        Assert.Equal(3, hits);
    }

    [Fact]
    public void FullScreenShortcut_RespectsPlatformDefaultsRemapAndClear()
    {
        var service = new ShortcutService(new FakeSettingsService());
        var dispatcher = new ShortcutDispatcher(service);
        var mac = OperatingSystem.IsMacOS();
        var key = mac ? "F" : "F11";
        var mods = mac ? KeyModifiers.Control | KeyModifiers.Meta : KeyModifiers.None;
        Assert.True(dispatcher.MatchesFullScreen(key, mods, isTextInput: true));
        var binding = new ShortcutBinding(Avalonia.Input.Key.J, Avalonia.Input.KeyModifiers.Meta | Avalonia.Input.KeyModifiers.Alt);
        Assert.True(service.TrySet(ShortcutIds.FullScreen, binding, out var reason), reason);
        Assert.False(dispatcher.MatchesFullScreen(key, mods, isTextInput: false));
        Assert.True(dispatcher.MatchesFullScreen("j", KeyModifiers.Meta | KeyModifiers.Alt, isTextInput: true));
        Assert.True(service.TryClear(ShortcutIds.FullScreen, out reason), reason);
        Assert.False(dispatcher.MatchesFullScreen("j", KeyModifiers.Meta | KeyModifiers.Alt, isTextInput: false));
    }

    [Fact]
    public void Migration_HonorsExistingShortcutProfileAndReadsEarlyAwOverridesOnlyOnce()
    {
        var settings = new FakeSettingsService();
        settings.Set($"shortcut.{ShortcutIds.PageSearch}", "none");
        using var first = ShortcutMigration.Create(settings);
        Assert.Empty(first.GetBindings(ShortcutIds.PageSearch));
        Assert.Contains(first.Definitions, d => d.Id == ShortcutIds.GitStage);
        Assert.Contains(first.Definitions, d => d.Id == ShortcutIds.EditorFind);
        Assert.True(first.TryReset(ShortcutIds.PageSearch, out var reason), reason);
        using var reopened = ShortcutMigration.Create(settings);
        Assert.NotEmpty(reopened.GetBindings(ShortcutIds.PageSearch));
    }

    [Fact]
    public void Recording_PrecedesFileCommandsAndIgnoresStandaloneModifiers()
    {
        using var service = new ShortcutService(new FakeSettingsService());
        var dispatcher = new ShortcutDispatcher(service);
        var keys = new List<Avalonia.Input.Key>();
        using (service.BeginRecording((key, _) => keys.Add(key)))
        {
            Assert.True(dispatcher.CaptureRecording("Shift", KeyModifiers.Shift));
            Assert.Empty(keys);
            Assert.True(dispatcher.CaptureRecording("Delete", KeyModifiers.None));
            Assert.Equal(Avalonia.Input.Key.Delete, Assert.Single(keys));
        }
        Assert.False(dispatcher.CaptureRecording("Delete", KeyModifiers.None));
    }

    // 3. TextBox safety
    [Fact]
    public void ShortcutDispatcher_TextBoxSafety_DoesNotHijackBareKeysOrTextEditing()
    {
        var cmd = PrimaryMod;
        var dispatcher = new ShortcutDispatcher();
        var fired = new List<string>();
        var cb = new ShortcutCallbacks
        {
            Copy = () => fired.Add("Copy"),
            Cut = () => fired.Add("Cut"),
            Paste = () => fired.Add("Paste"),
            SelectAll = () => fired.Add("SelectAll"),
            Undo = () => fired.Add("Undo"),
            QuickPreview = () => fired.Add("QuickPreview"),
            Up = () => fired.Add("Up"),
            Delete = () => fired.Add("Delete"),
            Rename = () => fired.Add("Rename"),
            GlobalSearch = () => fired.Add("GlobalSearch"),
            NewTab = () => fired.Add("NewTab"),
            OpenSettings = () => fired.Add("OpenSettings"),
            DismissModal = () => { fired.Add("Escape"); return true; }
        };

        var blocked = new (string Key, KeyModifiers Mods)[]
        {
            ("a", KeyModifiers.None),
            ("A", KeyModifiers.Shift),
            ("ArrowLeft", KeyModifiers.None),
            ("ArrowRight", KeyModifiers.None),
            ("ArrowUp", KeyModifiers.None),
            ("ArrowDown", KeyModifiers.None),
            (" ", KeyModifiers.None),
            ("Backspace", KeyModifiers.None),
            ("Delete", KeyModifiers.None),
            ("Enter", KeyModifiers.None),
            ("a", cmd),
            ("c", cmd),
            ("x", cmd),
            ("v", cmd),
            ("z", cmd),
            ("z", cmd | KeyModifiers.Shift)
        };

        foreach (var (key, mods) in blocked)
        {
            Assert.False(dispatcher.HandleKeyDown(key, mods, isTextInput: true, cb), $"Should NOT hijack {mods}+{key} inside text input.");
        }
        Assert.Empty(fired);

        // Escape and global shortcuts still pass
        Assert.True(dispatcher.HandleKeyDown("Escape", KeyModifiers.None, isTextInput: true, cb));
        Assert.True(dispatcher.HandleKeyDown("k", cmd, isTextInput: true, cb));
        Assert.True(dispatcher.HandleKeyDown("t", cmd, isTextInput: true, cb));
        Assert.True(dispatcher.HandleKeyDown(",", cmd, isTextInput: true, cb));
        Assert.Equal(["Escape", "GlobalSearch", "NewTab", "OpenSettings"], fired);
    }

    // 4. Escape cascade stops at first handler
    [Fact]
    public void ShortcutDispatcher_EscapeCascade_StopsAtFirstHandler()
    {
        var dispatcher = new ShortcutDispatcher();
        var order = new[]
        {
            "DismissContextMenu",
            "DismissModal",
            "DismissSuperPreview",
            "DismissGlobalSearch",
            "DismissToolbarPopovers",
            "CancelInlineRename",
            "ClearSearch"
        };

        for (var activeIdx = 0; activeIdx < order.Length; activeIdx++)
        {
            var calls = new List<string>();
            bool Step(int i, string name)
            {
                calls.Add(name);
                return i == activeIdx;
            }

            var cb = new ShortcutCallbacks
            {
                DismissContextMenu = () => Step(0, order[0]),
                DismissModal = () => Step(1, order[1]),
                DismissSuperPreview = () => Step(2, order[2]),
                DismissGlobalSearch = () => Step(3, order[3]),
                DismissToolbarPopovers = () => Step(4, order[4]),
                CancelInlineRename = () => Step(5, order[5]),
                ClearSearch = () => Step(6, order[6])
            };

            Assert.True(dispatcher.HandleKeyDown("Escape", KeyModifiers.None, isTextInput: false, cb));
            Assert.Equal(order.Take(activeIdx + 1).ToArray(), calls);
        }
    }

    // 5. TabGroupCoordinator full lifecycle
    [Fact]
    public void TabGroupCoordinator_FullLifecycle_CreateCollapseRenameRecolorUngroup()
    {
        var coord = new TabGroupCoordinator();
        var changeEvents = 0;
        coord.Changed += () => changeEvents++;

        var g1 = coord.CreateGroup("开发", ["t1", "t2"]);
        var g2 = coord.CreateGroup("文档", ["t3"]);
        Assert.Equal(TabGroupCoordinator.Palette[0], g1.ColorHex);
        Assert.Equal(TabGroupCoordinator.Palette[1], g2.ColorHex);
        Assert.Equal(2, coord.Groups.Count);
        Assert.False(g1.IsCollapsed);

        Assert.True(coord.ToggleCollapse(g1.Id));
        Assert.True(coord.GetGroup(g1.Id)!.IsCollapsed);
        Assert.False(coord.ToggleCollapse(g1.Id));
        Assert.False(coord.GetGroup(g1.Id)!.IsCollapsed);

        Assert.True(coord.RenameGroup(g1.Id, "核心开发"));
        Assert.Equal("核心开发", coord.GetGroup(g1.Id)!.Name);

        Assert.True(coord.RecolorGroup(g1.Id, "#EC4899"));
        Assert.Equal("#EC4899", coord.GetGroup(g1.Id)!.ColorHex);

        Assert.True(coord.AddTabToGroup("t4", g1.Id));
        Assert.Equal(["t1", "t2", "t4"], coord.GetMemberTabIds(g1.Id));
        Assert.Equal(g1.Id, coord.GetGroupForTab("t4")!.Id);

        Assert.True(coord.RemoveTabFromGroup("t2"));
        Assert.Null(coord.GetGroupForTab("t2"));
        Assert.Equal(["t1", "t4"], coord.GetMemberTabIds(g1.Id));

        Assert.True(coord.Ungroup(g1.Id));
        Assert.Null(coord.GetGroup(g1.Id));
        Assert.Single(coord.Groups);
        Assert.True(changeEvents >= 8);
    }

    // 6. Save & restore multi-tab preset preserving view states with no duplicates
    [Fact]
    public void TabGroupCoordinator_SaveAndRestorePreset_PreservesMultiTabViewStates_NoDuplicate()
    {
        var dirA = Path.Combine(_tempRoot, "preset-a");
        var dirB = Path.Combine(_tempRoot, "preset-b");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        var settings = new FakeSettingsService();
        var coord = new TabGroupCoordinator();

        var stateA = new FolderTabViewState(
            ViewMode.Grid,
            GroupField.Type,
            new DirectoryPreferences(SortField.Modified, false, SortPriority.Folders, [240, 120], false, false, true, ViewMode: ViewMode.Grid, GroupField: GroupField.Type));
        var stateB = new FolderTabViewState(
            ViewMode.Tree,
            GroupField.Modified,
            new DirectoryPreferences(SortField.Size, true, SortPriority.None, [300, 110], true, false, false, ViewMode: ViewMode.Tree, GroupField: GroupField.Modified));

        var preset = coord.SavePreset(settings, "工作流", [(dirA, stateA), (dirB, stateB)]);
        Assert.NotNull(preset);
        Assert.Single(TabGroupPresets.Read(settings));

        // Simulate restoring when no matching group is open
        var opened = new List<(string Path, FolderTabViewState? State, string TabId)>();
        var activated = new List<string>();
        var restored = coord.ApplyPreset(
            preset!,
            openGroupIds: [],
            openTabWithState: (path, vs) =>
            {
                var id = $"tab-{opened.Count + 1}";
                opened.Add((path, vs, id));
                return id;
            },
            activateGroup: gid => activated.Add(gid));

        Assert.NotNull(restored);
        Assert.Equal(2, opened.Count);
        Assert.Equal(dirA, opened[0].Path);
        Assert.Equal(ViewMode.Grid, opened[0].State!.ViewMode);
        Assert.Equal(GroupField.Type, opened[0].State!.GroupField);
        Assert.Equal(dirB, opened[1].Path);
        Assert.Equal(ViewMode.Tree, opened[1].State!.ViewMode);
        Assert.Equal(GroupField.Modified, opened[1].State!.GroupField);
        Assert.Equal([restored!.Id], activated);

        // Collapse then re-apply preset while open: must NOT duplicate tabs, must expand & reactivate
        coord.ToggleCollapse(restored.Id);
        Assert.True(restored.IsCollapsed);

        var second = coord.ApplyPreset(
            preset!,
            openGroupIds: [restored.Id],
            openTabWithState: (path, vs) =>
            {
                var id = $"dup-{opened.Count + 1}";
                opened.Add((path, vs, id));
                return id;
            },
            activateGroup: gid => activated.Add(gid));

        Assert.Same(restored, second);
        Assert.False(restored.IsCollapsed);
        Assert.Equal(2, opened.Count); // zero duplicates
        Assert.Equal(2, activated.Count);
    }

    // 7. ChromiumTabStrip & VerticalTabBar render group pills, color lines & update pill
    [Fact]
    public void ChromiumTabStrip_And_VerticalTabBar_RenderGroupPillsColorLinesAndUpdatePill()
    {
        var groups = new TabGroupInfo[]
        {
            new("g-exp", "展开组", "#2463D4", IsCollapsed: false),
            new("g-col", "折叠组", "#10B981", IsCollapsed: true)
        };
        var tabs = new ChromiumTabItem[]
        {
            new("t1", "首页", "M0,0", IsActive: true, CanClose: false, GroupColor: "#2463D4", GroupId: "g-exp", GroupName: "展开组"),
            new("t2", "源码", "M0,0", IsActive: false, CanClose: true, GroupColor: "#2463D4", GroupId: "g-exp", GroupName: "展开组"),
            new("t3", "隐藏页签", "M0,0", IsActive: false, CanClose: true, GroupColor: "#10B981", GroupId: "g-col", GroupName: "折叠组", GroupCollapsed: true),
            new("t4", "自由页签", "M0,0", IsActive: false, CanClose: true)
        };

        var strip = new ChromiumTabStripSurface { Tabs = tabs, Groups = groups, OnNewTab = () => { } };
        var stripRoot = InvokeBuild(strip);
        var stripTexts = new List<string>();
        CollectText(stripRoot, stripTexts);
        Assert.Contains("展开组", stripTexts);
        Assert.Contains("折叠组", stripTexts);
        Assert.Contains("首页", stripTexts);
        Assert.Contains("源码", stripTexts);
        Assert.Contains("自由页签", stripTexts);
        Assert.DoesNotContain("隐藏页签", stripTexts);

        var stripElements = new List<ElementNode>();
        CollectElements(stripRoot, stripElements);
        Assert.Contains(stripElements, el => el.Style.Text?.Contains("#2463D4", StringComparison.OrdinalIgnoreCase) == true);
        Assert.Contains(stripElements, el => el.Style.Text?.Contains("#10B981", StringComparison.OrdinalIgnoreCase) == true);

        var vbar = new VerticalTabBar
        {
            Tabs = tabs,
            Groups = groups,
            UpdateVersion = "2.5.0",
            OnOpenUpdate = () => { },
            OnNewTab = () => { }
        };
        var vbarRoot = InvokeBuild(vbar);
        var vbarTexts = new List<string>();
        CollectText(vbarRoot, vbarTexts);
        Assert.Contains("展开组", vbarTexts);
        Assert.Contains("折叠组", vbarTexts);
        Assert.Contains("首页", vbarTexts);
        Assert.Contains("源码", vbarTexts);
        Assert.DoesNotContain("隐藏页签", vbarTexts);
        Assert.Contains(vbarTexts, t => t.Contains("2.5.0", StringComparison.Ordinal));

        var vbarElements = new List<ElementNode>();
        CollectElements(vbarRoot, vbarElements);
        Assert.Contains(vbarElements, el => el.Class.Text.Contains("title-update-button", StringComparison.Ordinal));
    }

    // 8. File menu: Open With, 7 color dots, Git submenu, Manage Collections, plugin grouping vs flat
    [Fact]
    public void ContextMenuBuilder_FileMenu_IncludesOpenWithTagsGitAndPluginGrouping()
    {
        var repoDir = Path.Combine(_tempRoot, "git-repo");
        Directory.CreateDirectory(repoDir);
        TryInitGitRepo(repoDir);

        var targetFile = Path.Combine(repoDir, "README.md");
        File.WriteAllText(targetFile, "# demo");

        var settings = new FakeSettingsService();
        var fileService = DispatchProxy.Create<IFileService, NullProxy>();
        var gitService = DispatchProxy.Create<IGitStatusService, NullProxy>();
        var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IFileService>(fileService)
            .AddSingleton<IGitStatusService>(gitService)
            .AddSingleton<PluginManager>()
            .BuildServiceProvider();

        var pm = services.GetRequiredService<PluginManager>();
        var testPlugin = new InstalledPlugin(
            new PluginManifest
            {
                Id = "test.markdown.tool",
                Name = "测试插件",
                Version = "1.0.0",
                ApiVersion = PluginProtocol.ApiVersion,
                Platform = "wasm",
                Architecture = "wasm32-wasip1",
                Entry = "plugin.wasm",
                Commands =
                [
                    new PluginCommand
                    {
                        Id = "format",
                        Title = "格式化 Markdown",
                        Match = new PluginMatch { Target = "files", Extensions = [".md"] }
                    }
                ]
            },
            Enabled: true,
            Running: false,
            LastError: null);
        var pluginsField = typeof(PluginManager).GetField("_plugins", BindingFlags.Instance | BindingFlags.NonPublic)!;
        pluginsField.SetValue(pm, new[] { testPlugin });

        var vm = CreateMinimalFileListVm(services, repoDir);
        var entry = new FileSystemEntry
        {
            Name = "README.md",
            FullPath = targetFile,
            IsDirectory = false,
            Extension = ".md",
            Size = 6
        };

        var ctx = new ContextMenuContext
        {
            FileList = vm,
            Services = services,
            TargetEntry = entry,
            SelectedEntries = [entry],
            OpenWithApps = [new OpenWithApp { BundleId = "com.example.editor", Label = "示例编辑器", SortOrder = 1 }],
            AllTags = [new FileTag("工作", "#007AFF", FileTagKind.Custom)],
            AppliedTagNames = new HashSet<string>(["工作"]),
            ActiveTagColors = ["#007AFF"],
            GitContext = new GitContext(
                repoDir,
                [targetFile],
                [new GitPathState("README.md", ' ', 'M')],
                Head: "main",
                FollowFile: true),
            OnOpenGitWorkspace = () => { }
        };

        // Flat plugin mode (default)
        settings.Set(PluginMenuPreferences.GroupInExtensionsKey, false);
        var flatMenu = AwContextMenuBuilder.BuildFileMenu(ctx);

        // Top-level inline 7 color dots row was removed for 1:1 Avalonia parity (tags live in submenu).
        Assert.DoesNotContain(flatMenu, m => m.IsTagDotsRow);
        var tagRowEntry = ContextMenuEntry.TagDotsRow([], _ => { });
        var menuUi = new AwContextMenuView { Items = [tagRowEntry] };
        var menuElements = new List<ElementNode>();
        CollectElements(InvokeBuild(menuUi), menuElements);
        Assert.Equal(7, menuElements.Count(el => el.Class.Text.Contains("ctx-tag-dot", StringComparison.Ordinal)));

        // Open With apps
        var openWith = Assert.Single(flatMenu, m => m.Label == "打开方式");
        Assert.Contains(openWith.SubMenuItems!, s => s.Label == "示例编辑器");

        // Tags submenu includes "管理收藏夹…"
        var tagsItem = Assert.Single(flatMenu, m => m.Label == "标签");
        Assert.Contains(tagsItem.SubMenuItems!, s => s.Label == "管理收藏夹…");

        // Git submenu
        var gitItem = Assert.Single(flatMenu, m => m.Label == "Git");
        Assert.Contains(gitItem.SubMenuItems!, s => s.Label == "暂存更改");
        Assert.Contains(gitItem.SubMenuItems!, s => s.Label == "打开 Git 工作区");

        var extLabel = LocalizationText.Get("plugins.menu.extensions");
        if (string.IsNullOrWhiteSpace(extLabel) || string.Equals(extLabel, "plugins.menu.extensions", StringComparison.Ordinal))
            extLabel = "扩展";

        // Plugin flat entry
        Assert.Contains(flatMenu, m => m.Label == "测试插件");
        Assert.DoesNotContain(flatMenu, m => m.Label == extLabel);

        // Grouped plugin mode
        settings.Set(PluginMenuPreferences.GroupInExtensionsKey, true);
        var groupedMenu = AwContextMenuBuilder.BuildFileMenu(ctx);
        Assert.DoesNotContain(groupedMenu, m => m.Label == "测试插件");
        var extItem = Assert.Single(groupedMenu, m => m.Label == extLabel);
        Assert.Contains(extItem.SubMenuItems!, s => s.Label == "测试插件");
    }

    private static void TryInitGitRepo(string repoDir)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo("git", "init")
            {
                WorkingDirectory = repoDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false
            });
            proc?.WaitForExit(3000);
        }
        catch
        {
            // Fallback: keep directory even if git binary is unavailable.
        }
    }

    // 9. Blank, Tab, Group, Sidebar & ColumnHeader menus
    [Fact]
    public void ContextMenuBuilder_BlankTabGroupSidebarHeaderMenus_Work()
    {
        var settings = new FakeSettingsService();
        var fileService = DispatchProxy.Create<IFileService, NullProxy>();
        var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(settings)
            .AddSingleton<IFileService>(fileService)
            .BuildServiceProvider();
        var vm = CreateMinimalFileListVm(services, _tempRoot);

        // Blank menu: Paste disabled when clipboard empty (1:1 NewItemDefinitions labels + colorful icons)
        var blankEmpty = AwContextMenuBuilder.BuildBlankMenu(new ContextMenuContext
        {
            FileList = vm,
            Services = services,
            HasClipboardItems = false,
            CanUndo = false,
            AvailableNewFileApps = new HashSet<string>(["com.microsoft.Word", "com.microsoft.Excel", "com.microsoft.Powerpoint"], StringComparer.OrdinalIgnoreCase)
        });
        Assert.True(blankEmpty.Single(m => m.Label == "粘贴").IsDisabled);
        var newSub = blankEmpty.Single(m => m.Label == "新建").SubMenuItems!;
        Assert.Contains(newSub, s => s.Label == "新建文件夹" && s.IconImageSource != null);
        Assert.Contains(newSub, s => s.Label == "新建文本文件" && s.IconImageSource != null);
        Assert.Contains(newSub, s => s.Label == "新建 Markdown" && s.IconImageSource != null);
        Assert.Contains(newSub, s => s.Label == "新建 JSON 文件" && s.IconImageSource != null);
        Assert.Contains(newSub, s => s.Label == "新建 Word 文稿" && s.IconImageSource != null);
        Assert.Contains(newSub, s => s.Label == "新建 Excel 表格" && s.IconImageSource != null);
        Assert.Contains(newSub, s => s.Label == "新建 PowerPoint 演示文稿" && s.IconImageSource != null);

        // Blank menu: Paste enabled when active (strict 1:1 with FileListViewModel.BuildBackgroundContextMenuAsync)
        var blankReady = AwContextMenuBuilder.BuildBlankMenu(new ContextMenuContext
        {
            FileList = vm,
            Services = services,
            HasClipboardItems = true,
            CanUndo = true
        });
        Assert.False(blankReady.Single(m => m.Label == "粘贴").IsDisabled);
        Assert.DoesNotContain(blankReady, m => m.Label == "撤销");

        // Tab menu
        var singleTabMenu = AwContextMenuBuilder.BuildTabMenu(0, 1, () => { }, () => { }, () => { }, () => { }, () => { });
        Assert.True(singleTabMenu.Single(m => m.Label == "关闭页签").IsDisabled);
        Assert.True(singleTabMenu.Single(m => m.Label == "关闭其他页签").IsDisabled);
        var multiTabMenu = AwContextMenuBuilder.BuildTabMenu(0, 3, () => { }, () => { }, () => { }, () => { }, () => { });
        Assert.False(multiTabMenu.Single(m => m.Label == "关闭页签").IsDisabled);
        Assert.False(multiTabMenu.Single(m => m.Label == "关闭右侧页签").IsDisabled);

        // Tab group menu
        var grpCollapsed = AwContextMenuBuilder.BuildTabGroupMenu("研发", isCollapsed: true, () => { }, () => { }, () => { }, () => { }, () => { });
        Assert.Contains(grpCollapsed, m => m.Label == "展开分组");
        var grpExpanded = AwContextMenuBuilder.BuildTabGroupMenu("研发", isCollapsed: false, () => { }, () => { }, () => { }, () => { }, () => { });
        Assert.Contains(grpExpanded, m => m.Label == "收起分组");

        // Sidebar menu
        var pinMenu = AwContextMenuBuilder.BuildSidebarMenu("pin", _tempRoot, _ => { }, onUnpin: _ => { });
        Assert.Contains(pinMenu, m => m.Label == "在新页签中打开");
        Assert.Contains(pinMenu, m => m.Label == "取消固定" && m.IsDanger);
        var mountMenu = AwContextMenuBuilder.BuildSidebarMenu("mount", "/Volumes/Test", _ => { }, onEject: _ => { });
        Assert.Contains(mountMenu, m => m.Label == "推出");
        var cgMenu = AwContextMenuBuilder.BuildSidebarMenu("custom_group", "g1", _ => { },
            onCreateCustomGroup: () => { }, onRenameCustomGroup: _ => { }, onDeleteCustomGroup: _ => { });
        Assert.Contains(cgMenu, m => m.Label == "新建自定义分组");
        Assert.Contains(cgMenu, m => m.Label == "删除分组" && m.IsDanger);

        // Column header menu
        string? toggledKey = null;
        bool? toggledVisible = null;
        SortField? sortedField = null;
        var headerMenu = AwContextMenuBuilder.BuildColumnHeaderMenu(
            hiddenColumns: new HashSet<string>(["Created"]),
            onToggleColumn: (k, v) => { toggledKey = k; toggledVisible = v; },
            currentSort: SortField.Name,
            sortAscending: true,
            onSortChanged: (f, _) => sortedField = f);
        Assert.False(headerMenu.Single(m => m.Label == "创建时间").IsChecked);
        Assert.True(headerMenu.Single(m => m.Label == "大小").IsChecked);
        headerMenu.Single(m => m.Label == "创建时间").OnClick();
        Assert.Equal("Created", toggledKey);
        Assert.True(toggledVisible);
        headerMenu.Single(m => m.Label == "按大小排序").OnClick();
        Assert.Equal(SortField.Size, sortedField);
    }

    [Fact]
    public void ContextMenuIcons_AndGalleryCardMargins_MatchOldAvalonia()
    {
        var tinyPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        var dummyIconFile = Path.Combine(_tempRoot, "plugin-icon.png");
        File.WriteAllBytes(dummyIconFile, Convert.FromBase64String(tinyPngBase64));

        // MenuHasAnyLeadingIcon recognizes all new icon carriers
        Assert.True(AwContextMenuView.MenuHasAnyLeadingIcon([new("b64", null, () => { }, IconBase64: tinyPngBase64)]));
        Assert.True(AwContextMenuView.MenuHasAnyLeadingIcon([new("grp", null, () => { }, IconBase64Group: [tinyPngBase64])]));
        Assert.True(AwContextMenuView.MenuHasAnyLeadingIcon([new("file", null, () => { }, IconFilePath: dummyIconFile)]));

        // EstimateMenuDimensions expands width for multi-app icon groups
        var singleW = AwContextMenuView.EstimateMenuDimensions([new("打开", MacExplorer.Assets.Icons.Open, () => { })]).Width;
        var multiW = AwContextMenuView.EstimateMenuDimensions([new("打开", MacExplorer.Assets.Icons.Open, () => { }, IconBase64Group: [tinyPngBase64, tinyPngBase64, tinyPngBase64], IconGroupHasMore: true)]).Width;
        Assert.True(multiW >= singleW);

        // Real Open With / Finder / Terminal / Default app icon group / Tag color / Git terminal icon wiring
        var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(new FakeSettingsService())
            .AddSingleton<IFileService>(DispatchProxy.Create<IFileService, NullProxy>())
            .AddSingleton<IApplicationLauncherService>(DispatchProxy.Create<IApplicationLauncherService, NullProxy>())
            .AddSingleton<IGitStatusService>(DispatchProxy.Create<IGitStatusService, NullProxy>())
            .BuildServiceProvider();
        var vm = CreateMinimalFileListVm(services, _tempRoot);
        var samplePath = Path.Combine(_tempRoot, "photo.png");
        File.WriteAllText(samplePath, "x");
        var entry = new FileSystemEntry
        {
            Name = "photo.png",
            FullPath = samplePath,
            Extension = ".png",
            IsDirectory = false
        };
        var menu = AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
        {
            FileList = vm,
            Services = services,
            TargetEntry = entry,
            SelectedEntries = [entry],
            OpenWithHydrated = true,
            BuiltInOpenWithStates = (true, true),
            DefaultAppIconGroup = new ContextMenuIconGroup([tinyPngBase64, tinyPngBase64], HasMore: true),
            FinderIconBase64 = tinyPngBase64,
            TerminalIconBase64 = tinyPngBase64,
            TopLevelOpenWithApps = [new ResolvedOpenWithItem("VS Code", "com.microsoft.VSCode", tinyPngBase64, [samplePath])],
            RecommendedOpenWithApps = [new ResolvedOpenWithItem("预览", "com.apple.Preview", tinyPngBase64, [samplePath])],
            AllTags = [new FileTag("红色", "#FF3B30", FileTagKind.FinderColor, ColorId: 6)],
            AppliedTagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            GitContext = new GitContext(_tempRoot, [samplePath], [], Head: "main", FollowFile: true)
        });

        var openItem = Assert.Single(menu, m => m.Label == "打开");
        Assert.Equal(2, openItem.IconBase64Group!.Count);
        Assert.True(openItem.IconGroupHasMore);

        var openWith = Assert.Single(menu, m => m.Label == "打开方式");
        Assert.Contains(openWith.SubMenuItems!, s => s.Label == "预览" && s.IconBase64 == tinyPngBase64);

        Assert.Contains(menu, m => m.Label == "在 Finder 中显示" && m.IconBase64 == tinyPngBase64);
        Assert.Contains(menu, m => m.Label == "在终端中打开" && m.IconBase64 == tinyPngBase64);
        Assert.Contains(menu, m => m.Label.Contains("VS Code") && m.IconBase64 == tinyPngBase64);

        var tags = Assert.Single(menu, m => m.Label == "标签");
        Assert.Contains(tags.SubMenuItems!, t => t.IconColor == "#FF3B30");
        var terminalIndex = menu.FindIndex(m => m.Label == "在终端中打开");
        var tagsIndex = menu.FindIndex(m => m.Label == "标签");
        Assert.True(terminalIndex >= 0 && tagsIndex > terminalIndex);
        Assert.DoesNotContain(
            menu.Skip(terminalIndex + 1).Take(tagsIndex - terminalIndex - 1),
            m => m.IsSeparator);

        var git = Assert.Single(menu, m => m.Label == "Git");
        Assert.Contains(git.SubMenuItems!, g => g.IconBase64 == tinyPngBase64);

        Assert.Equal(MacExplorer.Assets.Icons.Image, AwContextMenuBuilder.MapPluginIcon("image"));
        Assert.Equal(MacExplorer.Assets.Icons.FilePdf, AwContextMenuBuilder.MapPluginIcon("pdf"));
        Assert.Equal(MacExplorer.Assets.Icons.VideoClip, AwContextMenuBuilder.MapPluginIcon("video"));

        // Gallery stage margins match old Avalonia (sidebarOpen:4/8, infoOpen:6/4)
        var gallery = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry,
            IsSidebarOpen = false,
            IsInfoPanelOpen = true
        };
        var gNodes = new List<ElementNode>();
        CollectElements(InvokeBuild(gallery), gNodes);
        var stageHost = Assert.Single(gNodes, n => (string?)n.Key == "gallery-stage-host");
        Assert.Contains("margin:4px 6px 0px 8px", stageHost.Style.Text, StringComparison.Ordinal);
        Assert.Contains("border-radius:10px", stageHost.Style.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void RealFileMenuBuilder_Produces190x494_AndOpenWithWidthsAdaptToContent()
    {
        var tinyPngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
        var services = new ServiceCollection()
            .AddSingleton<ISettingsService>(new FakeSettingsService())
            .AddSingleton<IFileService>(DispatchProxy.Create<IFileService, NullProxy>())
            .AddSingleton<IApplicationLauncherService>(DispatchProxy.Create<IApplicationLauncherService, NullProxy>())
            .AddSingleton<IGitStatusService>(DispatchProxy.Create<IGitStatusService, NullProxy>())
            .AddSingleton<ILocalSendService>(DispatchProxy.Create<ILocalSendService, EnabledProxy>())
            .BuildServiceProvider();
        var vm = CreateMinimalFileListVm(services, _tempRoot);
        var pinnedDir = Path.Combine(_tempRoot, "pinned");
        Directory.CreateDirectory(pinnedDir);
        vm.PinnedFolders.Add(new PinnedFolder { Id = 1, FolderPath = pinnedDir, DisplayName = "Pinned" });
        var samplePath = Path.Combine(_tempRoot, "photo.png");
        File.WriteAllText(samplePath, "x");
        var entry = new FileSystemEntry
        {
            Name = "photo.png",
            FullPath = samplePath,
            Extension = ".png",
            IsDirectory = false
        };

        List<ContextMenuEntry> Build(string topLevelApp, string submenuApp)
            => AwContextMenuBuilder.BuildFileMenu(new ContextMenuContext
            {
                FileList = vm,
                Services = services,
                TargetEntry = entry,
                SelectedEntries = [entry],
                OpenWithHydrated = true,
                BuiltInOpenWithStates = (true, true),
                DefaultAppIconGroup = new ContextMenuIconGroup([tinyPngBase64, tinyPngBase64], HasMore: true),
                FinderIconBase64 = tinyPngBase64,
                TerminalIconBase64 = tinyPngBase64,
                TopLevelOpenWithApps = [new ResolvedOpenWithItem(topLevelApp, "com.microsoft.VSCode", tinyPngBase64, [samplePath])],
                RecommendedOpenWithApps = [new ResolvedOpenWithItem(submenuApp, "com.apple.Preview", tinyPngBase64, [samplePath])],
                AllTags = [new FileTag("红色", "#FF3B30", FileTagKind.FinderColor, ColorId: 6)],
                AppliedTagNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                GitContext = null
            });

        var standard = Build("VS Code", "预览");
        Assert.Equal(3, standard.Count(m => m.IsQuickAction && !m.IsSeparator));
        Assert.Equal(12, standard.Count(m => !m.IsQuickAction && !m.IsSeparator));
        Assert.Equal(5, standard.Count(m => m.IsSeparator));
        var (standardW, standardH) = AwContextMenuView.EstimateMenuDimensions(standard, isSubmenu: false);
        Assert.Equal(190f, standardW);
        Assert.Equal(494f, standardH);
        Assert.Equal(190f, AwContextMenuView.ComputeMenuMinWidth(standard, isSubmenu: false));

        var terminalIndex = standard.FindIndex(m => m.Label == "在终端中打开");
        var tagsIndex = standard.FindIndex(m => m.Label == "标签");
        Assert.True(terminalIndex >= 0 && tagsIndex > terminalIndex);
        Assert.DoesNotContain(
            standard.Skip(terminalIndex + 1).Take(tagsIndex - terminalIndex - 1),
            m => m.IsSeparator);

        var openWith = Assert.Single(standard, m => m.Label == "打开方式");
        Assert.NotNull(openWith.SubMenuItems);
        Assert.Contains(openWith.SubMenuItems!, s => s.Label == "预览");

        var longMenu = Build("Visual Studio Code", "Adobe Photoshop 2026");
        var (longRootW, longRootH) = AwContextMenuView.EstimateMenuDimensions(longMenu, isSubmenu: false);
        Assert.Equal(494f, longRootH);
        Assert.True(longRootW > 190f, $"real Open With root width should grow with content, got {longRootW}");
        Assert.True(AwContextMenuView.ComputeMenuMinWidth(longMenu, isSubmenu: false) > 190f);

        var longOpenWith = Assert.Single(longMenu, m => m.Label == "打开方式");
        var (subW, _) = AwContextMenuView.EstimateMenuDimensions(longOpenWith.SubMenuItems!, isSubmenu: true);
        Assert.True(subW > 190f, $"real Open With submenu width should grow with app names, got {subW}");
        Assert.Equal(subW, AwContextMenuView.ComputeMenuMinWidth(longOpenWith.SubMenuItems!, isSubmenu: true));

        var standardElements = new List<ElementNode>();
        CollectElements(InvokeBuild(new AwContextMenuView { Items = standard }), standardElements);
        var standardSurface = Assert.Single(standardElements, el => el.Class.Text.Contains("ctx-menu-surface", StringComparison.Ordinal));
        Assert.DoesNotContain("max-width:none", standardSurface.Style.Text, StringComparison.Ordinal);

        var longElements = new List<ElementNode>();
        CollectElements(InvokeBuild(new AwContextMenuView { Items = longMenu }), longElements);
        var longSurface = Assert.Single(longElements, el => el.Class.Text.Contains("ctx-menu-surface", StringComparison.Ordinal));
        Assert.Contains($"min-width:{longRootW:0.#}px;max-width:none;", longSurface.Style.Text, StringComparison.Ordinal);

        var subElements = new List<ElementNode>();
        CollectElements(InvokeBuild(new AwContextMenuView { Items = longOpenWith.SubMenuItems!, IsSubmenuWindow = true }), subElements);
        var subSurface = Assert.Single(subElements, el => el.Class.Text.Contains("ctx-menu-surface", StringComparison.Ordinal));
        Assert.Contains($"min-width:{subW:0.#}px;max-width:none;", subSurface.Style.Text, StringComparison.Ordinal);
    }

    // 10. 3D Frosted Folder live bleed pixels remain unclipped across all themes
    [Fact]
    public void FrostedFolder_LiveBleed_UnclippedAcrossStylesAndThemes()
    {
        const int iconPx = 128;
        var expectedW = (int)Math.Ceiling(iconPx * (1f + AwFrostedFolderRenderer.LiveBleedLeft + AwFrostedFolderRenderer.LiveBleedRight));
        var expectedH = (int)Math.Ceiling(iconPx * (1f + AwFrostedFolderRenderer.LiveBleedTop + AwFrostedFolderRenderer.LiveBleedBottom));
        var bleedLeft = (int)Math.Floor(iconPx * AwFrostedFolderRenderer.LiveBleedLeft);
        var bleedTop = (int)Math.Floor(iconPx * AwFrostedFolderRenderer.LiveBleedTop);
        var iconRight = bleedLeft + iconPx;
        var iconBottom = bleedTop + iconPx;

        var cards = FrostedFolderArtworks.CreateDemoFolders()[0].Cards;
        var expandedPose = new FrostedFolderPose(1f, 1f, 1f, 1f, 1f);

        foreach (var theme in Enum.GetValues<FrostedFolderTheme>())
        {
            using var restImg = AwFrostedFolderRenderer.RenderLiveIconImage(iconPx, cards, pose: default, theme: theme);
            using var expandedImg = AwFrostedFolderRenderer.RenderLiveIconImage(iconPx, cards, pose: expandedPose, theme: theme);

            Assert.Equal(expectedW, expandedImg.Width);
            Assert.Equal(expectedH, expandedImg.Height);
            Assert.True(expandedImg.Width > iconPx && expandedImg.Height > iconPx);

            using var expandedBmp = SKBitmap.FromImage(expandedImg);
            using var restBmp = SKBitmap.FromImage(restImg);

            var topBleedOpaque = CountNonTransparent(expandedBmp, 0, 0, expectedW, bleedTop);
            var rightBleedOpaque = CountNonTransparent(expandedBmp, iconRight, 0, expectedW, expectedH);
            var bottomBleedOpaque = CountNonTransparent(expandedBmp, 0, iconBottom, expectedW, expectedH);
            var totalOutsideIcon = CountNonTransparentOutside(expandedBmp, bleedLeft, bleedTop, iconRight, iconBottom);

            Assert.True(totalOutsideIcon > 0, $"Expected expanded bleed pixels outside central icon box for {theme}.");
            Assert.True(topBleedOpaque + rightBleedOpaque + bottomBleedOpaque > 50,
                $"Expected substantial fan-out/shadow bleed pixels for {theme}, got top={topBleedOpaque}, right={rightBleedOpaque}, bottom={bottomBleedOpaque}.");

            // Confirm expanded bleed surface differs significantly from resting pose
            var restOutsideIcon = CountNonTransparentOutside(restBmp, bleedLeft, bleedTop, iconRight, iconBottom);
            Assert.True(totalOutsideIcon > restOutsideIcon,
                $"Expanded pose ({totalOutsideIcon}) should spill more into bleed margins than rest ({restOutsideIcon}) for {theme}.");

            // Outer 1px rim should remain transparent (no hard clipping at canvas edges)
            var rimOpaque = CountOpaqueOnBorder(expandedBmp);
            Assert.True(rimOpaque == 0, $"Expected unclipped transparent outer border for {theme}, found {rimOpaque} opaque border pixels.");
        }
    }

    private static int CountNonTransparent(SKBitmap bmp, int x0, int y0, int x1, int y1)
    {
        var count = 0;
        for (var y = Math.Max(0, y0); y < Math.Min(bmp.Height, y1); y++)
        {
            for (var x = Math.Max(0, x0); x < Math.Min(bmp.Width, x1); x++)
            {
                if (bmp.GetPixel(x, y).Alpha > 8)
                    count++;
            }
        }
        return count;
    }

    private static int CountNonTransparentOutside(SKBitmap bmp, int innerL, int innerT, int innerR, int innerB)
    {
        var count = 0;
        for (var y = 0; y < bmp.Height; y++)
        {
            for (var x = 0; x < bmp.Width; x++)
            {
                if (x >= innerL && x < innerR && y >= innerT && y < innerB)
                    continue;
                if (bmp.GetPixel(x, y).Alpha > 8)
                    count++;
            }
        }
        return count;
    }

    private static int CountOpaqueOnBorder(SKBitmap bmp)
    {
        var count = 0;
        var w = bmp.Width;
        var h = bmp.Height;
        for (var x = 0; x < w; x++)
        {
            if (bmp.GetPixel(x, 0).Alpha > 20) count++;
            if (bmp.GetPixel(x, h - 1).Alpha > 20) count++;
        }
        for (var y = 1; y < h - 1; y++)
        {
            if (bmp.GetPixel(0, y).Alpha > 20) count++;
            if (bmp.GetPixel(w - 1, y).Alpha > 20) count++;
        }
        return count;
    }

    [Fact]
    public void ChromiumTabStrip_AdaptiveWidths_MatchAdaptiveTabPanelSpec()
    {
        var tabs = new List<ChromiumTabItem>
        {
            new("t1", "下载", MacExplorer.Assets.Icons.Down, true, true),
            new("t2", "文档", MacExplorer.Assets.Icons.NewFile, false, true),
            new("t3", "这是一个非常非常非常非常长的文件夹标题用于测试最大宽度截断上限", MacExplorer.Assets.Icons.Folder, false, true)
        };
        var groups = new Dictionary<string, TabGroupInfo>(StringComparer.Ordinal);

        // Spacious viewport: preferred widths clamped to [180, 280]
        var wide = ChromiumTabStripSurface.ComputeAdaptiveTabWidths(tabs, groups, viewportWidth: 1200f, out var wideOverflow);
        Assert.False(wideOverflow);
        Assert.All(wide, w => Assert.InRange(w, ChromiumTabStripSurface.MinPreferredTabWidth, ChromiumTabStripSurface.MaxPreferredTabWidth));
        Assert.Equal(ChromiumTabStripSurface.MaxPreferredTabWidth, wide[2]);

        // Crowded viewport: shrinks proportionally down to 112px floor and flags overflow when beyond ViewportWidth - 40
        var manyTabs = Enumerable.Range(0, 8)
            .Select(i => new ChromiumTabItem($"t{i}", $"目录 {i}", MacExplorer.Assets.Icons.Folder, i == 0, true))
            .ToList();
        var narrow = ChromiumTabStripSurface.ComputeAdaptiveTabWidths(manyTabs, groups, viewportWidth: 640f, out var narrowOverflow);
        Assert.True(narrowOverflow);
        Assert.All(narrow, w => Assert.Equal(ChromiumTabStripSurface.MinTabWidth, w, 3));
    }

    [Fact]
    public void TabGroupSlideMath_AndController_ReverseSmoothly()
    {
        // Duration scaling: 200ms collapse / 230ms expand, min factor 0.25
        Assert.Equal(200d, TabGroupSlideMath.DurationMs(1d, 0d), 3);
        Assert.Equal(230d, TabGroupSlideMath.DurationMs(0d, 1d), 3);
        Assert.Equal(50d, TabGroupSlideMath.DurationMs(0.1d, 0d), 3);
        Assert.Equal(57.5d, TabGroupSlideMath.DurationMs(0d, 0.1d), 3);

        // Quadratic ease-out: to + (from - to) * (1 - p)^2
        Assert.Equal(1d, TabGroupSlideMath.Evaluate(1d, 0d, 0d), 5);
        Assert.Equal(0.25d, TabGroupSlideMath.Evaluate(1d, 0d, 0.5d), 5);
        Assert.Equal(0d, TabGroupSlideMath.Evaluate(1d, 0d, 1d), 5);
        Assert.Equal(0.75d, TabGroupSlideMath.Evaluate(0d, 1d, 0.5d), 5);

        // Mid-flight reversal from live Expansion using deterministic fake clock
        long nowMs = 0;
        using var controller = new TabGroupSlideController(
            onFrame: () => { },
            isMounted: () => false, // keep clock deterministic without spawning background loop
            nowTimestamp: () => nowMs,
            ticksToMs: 1.0);

        controller.Sync(new Dictionary<string, bool> { ["g1"] = false });
        Assert.Equal(1d, controller.GetExpansion("g1"), 5);

        // Start collapse (200ms), advance to 100ms -> expansion = 0.25 (unless system reduced-motion is enabled)
        controller.Sync(new Dictionary<string, bool> { ["g1"] = true });
        if (!MotionHelpers.PrefersReducedMotion)
        {
            nowMs = 100;
            Assert.Equal(0.25d, controller.GetExpansion("g1"), 2);
            Assert.True(controller.IsAnimating("g1"));

            // Reverse to expand mid-flight: must start from 0.25 (NOT snap back to 0 or 1)
            controller.Sync(new Dictionary<string, bool> { ["g1"] = false });
            Assert.Equal(0.25d, controller.GetExpansion("g1"), 2);
            nowMs = 200; // > 50% of scaled duration 230 * 0.75 = 172.5ms
            Assert.True(controller.GetExpansion("g1") > 0.75d);
            nowMs = 400;
            Assert.Equal(1d, controller.GetExpansion("g1"), 5);
        }
        else
        {
            Assert.Equal(0d, controller.GetExpansion("g1"), 5);
            Assert.False(controller.IsAnimating("g1"));
        }
    }

    [Fact]
    public void TabGroupCoordinator_UsesAvaloniaPaletteAndAvoidsAdjacentColors()
    {
        string[] expected = ["#286BF5", "#D90083", "#287B59", "#884DB3", "#AF512C", "#7B652C", "#36747F", "#5E5DB9"];
        Assert.Equal(expected, TabGroupCoordinator.Palette);

        var coord = new TabGroupCoordinator();
        var g1 = coord.CreateGroup("组 1", ["t1"]);
        var g2 = coord.CreateGroup("组 2", ["t2"]);
        Assert.NotEqual(g1.ColorHex, g2.ColorHex);
    }
}
