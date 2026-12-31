using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;
using AwAUI.Platform;
using AwAUI.UI;
using MacExplorer.AwAUI.Controls;
using MacExplorer.AwAUI.Services;
using MacExplorer.AwAUI.Views;
using MacExplorer.Models;
using MacExplorer.Services;
using MacExplorer.Services.Impl;
using MacExplorer.Styles;
using MacExplorer.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MacExplorer.AwAUI.Tests;

public sealed class PermissionsClicksAndTabJumpTests
{
    private sealed class FakeBookmarkAccess : IBookmarkAccess
    {
        public readonly List<string> CreatedPaths = [];
        public string Create(string path, bool explicitScope)
        {
            CreatedPaths.Add(path);
            return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(path));
        }

        public (IntPtr Scope, string? Path, string? Refreshed, bool Stale) Open(string bookmark)
        {
            var path = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(bookmark));
            return (new IntPtr(1), path, null, false);
        }

        public void Close(IntPtr scope) { }
        public string RealPath(string path) => Path.GetFullPath(path);
    }

    private sealed class FakeStorageProvider : IStorageProvider
    {
        private readonly IReadOnlyList<IStorageFolder> _folders;
        public FakeStorageProvider(IReadOnlyList<IStorageFolder> folders) => _folders = folders;
        public bool CanOpen => true;
        public bool CanSave => true;
        public bool CanPickFolder => true;
        public Task<IReadOnlyList<IStorageFile>> OpenFilePickerAsync(FilePickerOpenOptions options) => Task.FromResult<IReadOnlyList<IStorageFile>>([]);
        public Task<IStorageFile?> SaveFilePickerAsync(FilePickerSaveOptions options) => Task.FromResult<IStorageFile?>(null);
        public Task<IReadOnlyList<IStorageFolder>> OpenFolderPickerAsync(FolderPickerOpenOptions options) => Task.FromResult(_folders);
        public Task<IStorageFolder?> TryGetFolderFromPathAsync(Uri folderPath) => Task.FromResult<IStorageFolder?>(null);
        public Task<IStorageFile?> TryGetFileFromPathAsync(Uri filePath) => Task.FromResult<IStorageFile?>(null);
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

    private static void CollectText(Node? node, List<string> texts)
    {
        if (node == null) return;
        if (node is TextNode t && !string.IsNullOrEmpty(t.Text))
            texts.Add(t.Text);
        if (node is ElementNode el)
        {
            foreach (var child in el.Children)
                CollectText(child, texts);
        }
    }

    private class NullProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.ReturnType == typeof(string))
            {
                if (targetMethod.Name.Contains("Home", StringComparison.OrdinalIgnoreCase))
                    return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (targetMethod.Name.Contains("Trash", StringComparison.OrdinalIgnoreCase))
                    return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash");
                return "";
            }
            if (targetMethod?.ReturnType == typeof(bool))
                return false;
            return null;
        }
    }

    private static void SetEventField<T>(T evt, string name, object? value) where T : notnull
    {
        var type = typeof(T);
        var prop = type.GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        if (prop?.CanWrite == true) { prop.SetValue(evt, value); return; }
        var backing = type.GetField($"<{name}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
        if (backing != null) { backing.SetValue(evt, value); return; }
        throw new InvalidOperationException($"Cannot set {name} on {type.Name}");
    }

    private static PointerEvent MakePointerEvent(
        PointerButtons button = PointerButtons.Left,
        PointerButtons buttons = PointerButtons.None,
        float x = 10,
        float y = 10,
        string type = "pointerdown")
    {
        var e = new PointerEvent(type);
        SetEventField(e, "Position", new global::AwAUI.Point(x, y));
        SetEventField(e, "Button", button);
        SetEventField(e, "Buttons", buttons);
        SetEventField(e, "Modifiers", KeyModifiers.None);
        SetEventField(e, "ClickCount", 1);
        return e;
    }

    private static ServiceProvider CreateMinimalSidebarServices()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISettingsService, FakeSettingsService>();
        services.AddSingleton<IFileService>(DispatchProxy.Create<IFileService, NullProxy>());
        return services.BuildServiceProvider();
    }

    private static FileListViewModel CreateMinimalFileList(IServiceProvider sp)
        => new(
            new NavigationViewModel(sp.GetRequiredService<IFileService>()),
            new FileOpsViewModel(null!, sp.GetRequiredService<IFileService>()),
            new SearchViewModel(),
            new ArchiveViewModel(),
            new AiViewModel(null, null, null, null, null, null, null),
            new PinnedFoldersViewModel(),
            new SortFilterViewModel(),
            fileService: sp.GetRequiredService<IFileService>(),
            settingsService: sp.GetService<ISettingsService>());

    private static bool HasClass(ElementNode el, string className)
        => (el.Class.ToString() ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Contains(className, StringComparer.Ordinal);

    private static string KeyText(ElementNode el) => el.Key?.ToString() ?? "";

    [Fact]
    public void DirectoryPermissionCoordinator_DetectsAndFormatsRawUnauthorizedAccessKey()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloads = Path.Combine(home, "Downloads");
        var raw = $"无法访问: UnauthorizedAccess_IODenied_Path, {downloads}";

        Assert.True(DirectoryPermissionCoordinator.IsAccessDenied(new UnauthorizedAccessException($"UnauthorizedAccess_IODenied_Path, {downloads}")));
        Assert.True(DirectoryPermissionCoordinator.IsAccessDenied(new Win32Exception(1)));
        Assert.True(DirectoryPermissionCoordinator.IsAccessDenied(new Win32Exception(13)));
        Assert.True(DirectoryPermissionCoordinator.IsAccessDenied(null, raw));
        Assert.Equal(downloads, DirectoryPermissionCoordinator.ExtractDeniedPath(null, raw));

        var sanitized = DirectoryPermissionCoordinator.SanitizeStatusText(raw, downloads);
        Assert.DoesNotContain("UnauthorizedAccess_IODenied", sanitized, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("下载", sanitized, StringComparison.Ordinal);
        Assert.Contains("权限", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectoryPermissionCoordinator_GrantedPicker_AutoRetriesWithoutSettingsModal()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var retried = false;
        var modalShown = false;

        using var _ = DirectoryPermissionCoordinator.OverrideForTests(
            folderPicker: (_, _) => Task.FromResult<IReadOnlyList<string>>([downloads]),
            readProbe: _ => true,
            settingsPrompt: _ =>
            {
                modalShown = true;
                return Task.FromResult(PermissionPromptOutcome.NeedsSystemSettings);
            });

        var outcome = await DirectoryPermissionCoordinator.RequestAccessAndRetryAsync(downloads, () =>
        {
            retried = true;
            return Task.CompletedTask;
        });

        Assert.Equal(PermissionPromptOutcome.GrantedAndRetried, outcome);
        Assert.True(retried);
        Assert.False(modalShown);
    }

    [Fact]
    public async Task DirectoryPermissionCoordinator_DeniedOrStillBlocked_OpensSystemSettingsPrompt()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var retried = false;
        PermissionDialogRequest? captured = null;

        using var _ = DirectoryPermissionCoordinator.OverrideForTests(
            folderPicker: (_, _) => Task.FromResult<IReadOnlyList<string>>([downloads]),
            readProbe: _ => false,
            settingsPrompt: req =>
            {
                captured = req;
                return Task.FromResult(PermissionPromptOutcome.NeedsSystemSettings);
            });

        var outcome = await DirectoryPermissionCoordinator.RequestAccessAndRetryAsync(downloads, () =>
        {
            retried = true;
            return Task.CompletedTask;
        });

        Assert.Equal(PermissionPromptOutcome.NeedsSystemSettings, outcome);
        Assert.False(retried);
        Assert.NotNull(captured);
        Assert.DoesNotContain("UnauthorizedAccess_IODenied", captured!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("下载", captured.FriendlyName, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DirectoryPermissionCoordinator_DeduplicatesConcurrentRequests()
    {
        var path = Path.Combine(Path.GetTempPath(), $"perm-dedup-{Guid.NewGuid():N}");
        var gate = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pickerCalls = 0;

        using var _ = DirectoryPermissionCoordinator.OverrideForTests(
            folderPicker: (_, _) =>
            {
                pickerCalls++;
                return gate.Task;
            },
            readProbe: _ => true);

        var first = DirectoryPermissionCoordinator.RequestAccessAndRetryAsync(path, () => Task.CompletedTask);
        var second = await DirectoryPermissionCoordinator.RequestAccessAndRetryAsync(path, () => Task.CompletedTask);

        Assert.Equal(PermissionPromptOutcome.AlreadyPending, second);
        Assert.Equal(1, pickerCalls);

        gate.SetResult([path]);
        Assert.Equal(PermissionPromptOutcome.GrantedAndRetried, await first);
    }

    [Fact]
    public void DirectoryPermissionCoordinator_InlineBanner_ContainsActionsAndFriendlyChineseCopy()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var banner = DirectoryPermissionCoordinator.CreateInlinePermissionBanner(
            downloads,
            $"UnauthorizedAccess_IODenied_Path, {downloads}",
            onRetry: () => { },
            onPickFolder: () => { });

        var texts = new List<string>();
        CollectText(banner, texts);
        var joined = string.Join(" ", texts);

        Assert.DoesNotContain("UnauthorizedAccess_IODenied", joined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("下载", joined, StringComparison.Ordinal);
        Assert.Contains("重试", joined, StringComparison.Ordinal);
        Assert.Contains("打开设置", joined, StringComparison.Ordinal);
        Assert.Contains("重新选择文件夹", joined, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StorageCompat_OpenAuthorizedFolderPickerAsync_PersistsBookmarkSelection()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"auth-picker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var storePath = Path.Combine(tempDir, "bookmarks.json");
            var fakeBackend = new FakeBookmarkAccess();
            using var access = new DirectoryAccess(storePath, restricted: true, backend: fakeBackend, internalRoots: []);
            using var scope = DirectoryAccess.UseForTests(access);

            var provider = new FakeStorageProvider([new LocalStorageFolder(tempDir)]);
            var picked = await provider.OpenAuthorizedFolderPickerAsync(new FolderPickerOpenOptions { Title = "授权" });

            Assert.Single(picked);
            Assert.Contains(Path.TrimEndingDirectorySeparator(Path.GetFullPath(tempDir)), fakeBackend.CreatedPaths);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void WorkspaceStatusBar_SanitizesRawUnauthorizedStatusText()
    {
        using var sp = CreateMinimalSidebarServices();
        var fl = CreateMinimalFileList(sp);
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        fl.StatusText = $"无法访问: UnauthorizedAccess_IODenied_Path, {downloads}";

        var bar = new WorkspaceStatusBarView(fl, null, null);
        var node = BuildNode(bar);
        var texts = new List<string>();
        CollectText(node, texts);
        var allNodes = new List<Node>();
        Walk(node, allNodes);

        Assert.DoesNotContain(texts, t => t.Contains("UnauthorizedAccess_IODenied", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(texts, t => t.Contains("下载", StringComparison.Ordinal) && t.Contains("权限", StringComparison.Ordinal));
        foreach (var el in allNodes.OfType<ElementNode>())
        {
            var title = el.Attributes["title"]?.ToString();
            if (!string.IsNullOrEmpty(title))
                Assert.DoesNotContain("UnauthorizedAccess_IODenied", title, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void FinderSidebarView_ClicksNeverSwallowedAfterDragOrZeroButtonMove_AndHeaderActionsStopPointerDown()
    {
        using var sp = CreateMinimalSidebarServices();
        var fl1 = CreateMinimalFileList(sp);
        var fl2 = CreateMinimalFileList(sp);
        var navigated = new List<string>();
        var sidebar = new FinderSidebarView(
            fl1,
            sp,
            "Files",
            onNavigatePath: path => navigated.Add(path),
            onOpenPage: _ => { },
            onOpenPluginSurface: (_, _) => { });

        // 1. CancelSidebarDrag must reset _suppressClickAfterDrag
        var suppressField = typeof(FinderSidebarView).GetField("_suppressClickAfterDrag", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var pressedSectionField = typeof(FinderSidebarView).GetField("_pressedSectionKey", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cancelMethod = typeof(FinderSidebarView).GetMethod("CancelSidebarDrag", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var moveMethod = typeof(FinderSidebarView).GetMethod("HandleRootPointerMove", BindingFlags.Instance | BindingFlags.NonPublic)!;

        suppressField.SetValue(sidebar, true);
        cancelMethod.Invoke(sidebar, [false, false]);
        Assert.False((bool)suppressField.GetValue(sidebar)!);

        // 2. Zero-button pointer move must cancel pending press instead of triggering phantom drag
        pressedSectionField.SetValue(sidebar, "favorites");
        moveMethod.Invoke(sidebar, [MakePointerEvent(PointerButtons.None, PointerButtons.None, 80, 80)]);
        Assert.Null(pressedSectionField.GetValue(sidebar));
        Assert.False((bool)suppressField.GetValue(sidebar)!);

        // An empty mounts group has no header or eject buttons. Exercise both actions without a real mount.
        fl1.ExternalVolumes.Add(new VolumeInfo
        {
            Path = Path.Combine(Path.GetTempPath(), "SidebarTestVolume"),
            DisplayName = "SidebarTestVolume",
            IsExternal = true,
            IsRemovable = true
        });

        // 3. Built header/item action buttons must stop PointerDown propagation and use CSS hover classes
        var root = BuildNode(sidebar);
        var all = new List<Node>();
        Walk(root, all);
        var actionButtons = all.OfType<ElementNode>()
            .Where(el => HasClass(el, "fsb-header-action") || HasClass(el, "fsb-item-action"))
            .ToList();
        Assert.NotEmpty(actionButtons);
        foreach (var btn in actionButtons)
        {
            Assert.NotNull(btn.OnPointerDown);
            var pe = MakePointerEvent(PointerButtons.Left, PointerButtons.Left);
            btn.OnPointerDown?.Invoke(pe);
            Assert.True(pe.IsPropagationStopped);
            Assert.DoesNotContain("pointer-events:none", btn.Style.Text, StringComparison.OrdinalIgnoreCase);
        }

        // 4. Even if _suppressClickAfterDrag was somehow true, left PointerDown + Click on a non-pin sidebar item must navigate
        var sidebarItems = all.OfType<ElementNode>()
            .Where(el => HasClass(el, "fsb-item") && el.OnClick != null)
            .ToList();
        Assert.NotEmpty(sidebarItems);
        suppressField.SetValue(sidebar, true);
        var firstItem = sidebarItems[0];
        firstItem.OnPointerDown?.Invoke(MakePointerEvent(PointerButtons.Left, PointerButtons.Left));
        firstItem.OnClick?.Invoke(MakePointerEvent(PointerButtons.Left, PointerButtons.None, type: "click"));
        Assert.NotEmpty(navigated);

        // 5. AdoptProps updates _fileList cleanly across Files tab switches
        var sidebarNext = new FinderSidebarView(
            fl2,
            sp,
            "Files",
            onNavigatePath: path => navigated.Add($"next:{path}"),
            onOpenPage: _ => { },
            onOpenPluginSurface: (_, _) => { });
        var adoptMethod = typeof(FinderSidebarView).GetMethod("AdoptProps", BindingFlags.Instance | BindingFlags.NonPublic)!;
        adoptMethod.Invoke(sidebar, [sidebarNext]);
        var flField = typeof(FinderSidebarView).GetField("_fileList", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.Same(fl2, flField.GetValue(sidebar));
    }

    [Fact]
    public void ChromiumTabStrip_ZeroVerticalJump_KeyedSlots_AndNoPhantomDrag()
    {
        var strip = new ChromiumTabStripSurface
        {
            Tabs =
            [
                new ChromiumTabItem("t1", "首页", "M0,0", IsActive: true, CanClose: true),
                new ChromiumTabItem("t2", "下载", "M0,0", IsActive: false, CanClose: true),
                new ChromiumTabItem("t3", "文稿", "M0,0", IsActive: false, CanClose: true)
            ]
        };

        var dragIndexField = typeof(ChromiumTabStripSurface).GetField("_dragIndex", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var beginDrag = typeof(ChromiumTabStripSurface).GetMethod("BeginDragMove", BindingFlags.Instance | BindingFlags.NonPublic)!;
        dragIndexField.SetValue(strip, 1);
        beginDrag.Invoke(strip, [MakePointerEvent(PointerButtons.None, PointerButtons.None, 200, 10, type: "pointermove")]);
        Assert.Equal(-1, (int)dragIndexField.GetValue(strip)!);

        void AssertStableTabGeometry(int activeIdx)
        {
            strip.Tabs =
            [
                new ChromiumTabItem("t1", "首页", "M0,0", IsActive: activeIdx == 0, CanClose: true),
                new ChromiumTabItem("t2", "下载", "M0,0", IsActive: activeIdx == 1, CanClose: true),
                new ChromiumTabItem("t3", "文稿", "M0,0", IsActive: activeIdx == 2, CanClose: true)
            ];
            var built = BuildNode(strip);
            var nodes = new List<Node>();
            Walk(built, nodes);

            var bgSlots = nodes.OfType<ElementNode>().Where(el => KeyText(el) == "tab-bg").ToList();
            var innerSlots = nodes.OfType<ElementNode>().Where(el => KeyText(el) == "tab-inner").ToList();
            var titles = nodes.OfType<ElementNode>().Where(el => KeyText(el) == "tab-title").ToList();

            Assert.Equal(3, bgSlots.Count);
            Assert.Equal(3, innerSlots.Count);
            Assert.Equal(3, titles.Count);

            foreach (var el in nodes.OfType<ElementNode>())
            {
                var style = el.Style.Text ?? "";
                Assert.DoesNotContain("translateY", style, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("animation:", style, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var title in titles)
                Assert.Contains("line-height:20px", title.Style.Text ?? "", StringComparison.OrdinalIgnoreCase);
        }

        AssertStableTabGeometry(0);
        AssertStableTabGeometry(1);
        AssertStableTabGeometry(2);
    }

    [Fact]
    public void VerticalTabBar_FileGallery_And_CopilotPanel_HaveNoVerticalJumpOrHoverRemount()
    {
        // VerticalTabBar: unpinned hover-expand keeps overlayHost/rail wrapper constant & no translateY
        var vbar = new VerticalTabBar
        {
            IsPinned = false,
            Tabs =
            [
                new ChromiumTabItem("t1", "首页", "M0,0", IsActive: true, CanClose: true),
                new ChromiumTabItem("t2", "下载", "M0,0", IsActive: false, CanClose: true)
            ]
        };
        var collapsedNode = (ElementNode)BuildNode(vbar);
        var hoverField = typeof(VerticalTabBar).GetField("_isHoverExpanded", BindingFlags.Instance | BindingFlags.NonPublic)!;
        hoverField.SetValue(vbar, true);
        var expandedNode = (ElementNode)BuildNode(vbar);

        Assert.Equal(collapsedNode.Children.Count, expandedNode.Children.Count);
        var vNodes = new List<Node>();
        Walk(expandedNode, vNodes);
        foreach (var el in vNodes.OfType<ElementNode>())
        {
            Assert.DoesNotContain("translateY", el.Style.Text ?? "", StringComparison.OrdinalIgnoreCase);
        }
        var vTitles = vNodes.OfType<ElementNode>().Where(el => el is Span && (el.Style.Text ?? "").Contains("text-overflow:ellipsis", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(vTitles);
        foreach (var t in vTitles)
            Assert.Contains("line-height:20px", t.Style.Text ?? "", StringComparison.OrdinalIgnoreCase);

        // FileGalleryView: zero translateY / immediate opacity:1 on initial mount
        var entry = new FileSystemEntry
        {
            Name = "demo.png",
            FullPath = "/tmp/demo.png",
            IsDirectory = false,
            Size = 1024,
            LastModified = DateTime.Now
        };
        var gallery = new FileGalleryView
        {
            Entries = [entry],
            SelectedEntry = entry
        };
        var gRoot = BuildNode(gallery);
        var gNodes = new List<Node>();
        Walk(gRoot, gNodes);
        foreach (var el in gNodes.OfType<ElementNode>())
        {
            var s = el.Style.Text ?? "";
            // GalleryStyles.axaml lifts only the selected thumbnail, never its label or the strip.
            if (KeyText(el) == $"gallery-tile-frame:{entry.FullPath}")
                Assert.Contains("translateY(-2px) scale(1.04)", s);
            else
                Assert.DoesNotContain("translateY", s, StringComparison.OrdinalIgnoreCase);
            if (KeyText(el) is "gallery-hero" or "gallery-strip-host")
            {
                Assert.DoesNotContain("opacity:0", s, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("scale(0.96)", s, StringComparison.OrdinalIgnoreCase);
            }
        }

        // CopilotPanelView: CSS contains no aw-task-open bounce animation
        var copilotCss = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../AwAUI/Views/CopilotPanelView.cs"));
        Assert.DoesNotContain("animation: aw-task-open", copilotCss, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("animation: none;", copilotCss, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FastFileListView_And_MillerColumnsView_ExposeOnAccessDenied_AndNoVerticalTranslateOnDirSwitch()
    {
        var list = new FastFileListView();
        var called = false;
        list.OnAccessDenied = (_, _) => called = true;
        list.OnAccessDenied("/tmp/denied", new UnauthorizedAccessException());
        Assert.True(called);

        var miller = new MillerColumnsView();
        var millerCalled = false;
        miller.OnAccessDenied = (_, _) => millerCalled = true;
        miller.OnAccessDenied("/tmp/denied", new UnauthorizedAccessException());
        Assert.True(millerCalled);

        var listSource = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../AwAUI/Controls/FastFileListView.cs"));
        Assert.DoesNotContain("dc.Translate(0f, (1f - eased) * 8f)", listSource, StringComparison.Ordinal);

        var shellSource = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "../../../../../AwAUI/Views/MainShellView.cs"));
        Assert.Contains("Key = \"sidebar-main\"", shellSource, StringComparison.Ordinal);
        Assert.Contains("Key = \"copilot-panel\"", shellSource, StringComparison.Ordinal);
        Assert.Contains("permission-banner-overlay", shellSource, StringComparison.Ordinal);
    }
}
